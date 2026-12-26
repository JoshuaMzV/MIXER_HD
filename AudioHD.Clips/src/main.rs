#![windows_subsystem = "windows"]

mod audio;
mod compositor;
mod stall;
mod wgc_backend;

use serde::{Deserialize, Serialize};
use std::collections::VecDeque;
use std::ffi::OsStr;
use std::fs::{self, OpenOptions};
use std::os::windows::ffi::OsStrExt;
use std::os::windows::process::CommandExt;
const CREATE_NO_WINDOW: u32 = 0x08000000;
use std::path::PathBuf;
use std::io::{Read, Write};
use std::process::{Child, Command, Stdio};
use std::sync::{
    atomic::{AtomicBool, AtomicU32, Ordering},
    mpsc, Arc, Mutex,
};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use windows::core::PCWSTR;
use windows::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
use windows::Win32::Storage::FileSystem::{
    FlushFileBuffers, ReadFile, WriteFile, PIPE_ACCESS_DUPLEX,
};
use windows::Win32::System::Pipes::{
    ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, PIPE_READMODE_BYTE, PIPE_TYPE_BYTE,
    PIPE_WAIT,
};
use windows::Win32::System::ProcessStatus::{GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
use windows::Win32::System::Threading::GetCurrentProcess;
use windows::Win32::UI::Input::KeyboardAndMouse::{RegisterHotKey, MOD_ALT};
use windows::Win32::UI::WindowsAndMessaging::{
    DispatchMessageW, PeekMessageW, TranslateMessage, MSG, PM_REMOVE, WM_HOTKEY,
};

const PIPE_NAME: &str = r"\\.\pipe\audiohd_clips";

/// Sufijo opcional para probar una segunda instancia sin tocar la que usa la app.
pub fn pipe_name(base: &str) -> String {
    format!("{base}{}", std::env::var("AUDIOHD_CLIPS_PIPE_SUFFIX").unwrap_or_default())
}

/// PID de video que asigna el muxer mpegts de FFmpeg a la primera pista.
const TS_VIDEO_PID: u16 = 0x100;
const VIDEO_STALL: Duration = Duration::from_secs(4);

fn ts_pid(pkt: &[u8]) -> u16 {
    (((pkt[1] & 0x1f) as u16) << 8) | pkt[2] as u16
}
const MAX_CLIP_BYTES: u64 = 19_500_000;

#[derive(Clone, Serialize, Deserialize)]
struct ClipsConfig {
    preset: String,
    duration_s: u32,
    width: u32,
    height: u32,
    fps: u32,
    bitrate_kbps: u32,
    output_dir: String,
    hotkey: String,
    game_audio_device: String,
    mic_audio_device: String,
    game_volume: f32,
    mic_volume: f32,
    #[serde(default = "default_backend")]
    backend: String,
    #[serde(default)]
    force_wgc_fail: bool,
    #[serde(default)]
    force_wgc_mid_fail_s: Option<u64>,
    #[serde(default)]
    force_wgc_stall_s: Option<u64>,
    #[serde(default)]
    force_dda_stall_s: Option<u64>,
}

fn default_backend() -> String {
    "wgc".to_string()
}

impl Default for ClipsConfig {
    fn default() -> Self {
        let mut dir = std::env::var("USERPROFILE")
            .map(PathBuf::from)
            .unwrap_or_else(|_| PathBuf::from("."));
        dir.push("Videos");
        dir.push("AudioHD_Clips");
        Self {
            preset: "discord_20mb".to_string(),
            duration_s: 30,
            width: 1280,
            height: 720,
            fps: 60,
            bitrate_kbps: 4800,
            output_dir: dir.to_string_lossy().to_string(),
            hotkey: "Alt+F10".to_string(),
            game_audio_device: String::new(),
            mic_audio_device: String::new(),
            game_volume: 1.0,
            mic_volume: 1.0,
            backend: default_backend(),
            force_wgc_fail: false,
            force_wgc_mid_fail_s: None,
            force_wgc_stall_s: None,
            force_dda_stall_s: None,
        }
    }
}

fn find_ffmpeg_exe() -> PathBuf {
    if let Ok(mut exe_dir) = std::env::current_exe() {
        exe_dir.pop();
        let local = exe_dir.join("ffmpeg.exe");
        if local.exists() {
            return local;
        }
    }
    if let Ok(path_var) = std::env::var("PATH") {
        for p in std::env::split_paths(&path_var) {
            let candidate = p.join("ffmpeg.exe");
            if candidate.exists() {
                return candidate;
            }
        }
    }
    PathBuf::from(r"D:\Dev\ffmpeg\bin\ffmpeg.exe")
}

fn get_log_path() -> PathBuf {
    let base = std::env::var("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|_| PathBuf::from("."));
    let dir = base.join("AudioHD");
    let _ = fs::create_dir_all(&dir);
    let log = dir.join("clips.log");
    if let Ok(meta) = fs::metadata(&log) {
        if meta.len() > 2 * 1024 * 1024 {
            let rotated = dir.join("clips.log.1");
            let _ = fs::remove_file(&rotated);
            let _ = fs::rename(&log, &rotated);
        }
    }
    log
}

fn append_log(msg: &str) {
    let log_path = get_log_path();
    if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(log_path) {
        let ts = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        let _ = writeln!(f, "[{ts}] {msg}");
    }
}

#[derive(Clone, Default, Serialize)]
struct AudioLevels {
    game: f32,
    mic: f32,
}

#[derive(Clone, Default, Serialize)]
struct LastClipInfo {
    path: String,
    size_bytes: u64,
}

#[derive(Clone, Serialize)]
struct ClipsStateResponse {
    version: u32,
    ok: bool,
    armed: bool,
    buffer_seconds: f64,
    actual_fps: f64,
    bitrate_kbps: u32,
    ram_mb: f64,
    audio_levels: AudioLevels,
    last_clip: LastClipInfo,
    error: String,
    backend: String,
    source_fps: u32,
    recoveries: u32,
}

struct CompressedPacket {
    pts_ms: u64,
    data: Vec<u8>,
}

struct SharedState {
    running: AtomicBool,
    armed: AtomicBool,
    config: Mutex<ClipsConfig>,
    ring: Mutex<VecDeque<CompressedPacket>>,
    actual_fps: Mutex<f64>,
    last_clip: Mutex<LastClipInfo>,
    error: Mutex<String>,
    active_backend: Mutex<String>,
    wgc_handle: Mutex<Option<wgc_backend::WgcLiveHandle>>,
    wgc_stats: Mutex<Option<Arc<wgc_backend::WgcStats>>>,
    wgc_volumes: Mutex<Option<Arc<audio::LiveVolumes>>>,
    dda_recoveries: AtomicU32,
}

impl SharedState {
    fn new() -> Self {
        Self {
            running: AtomicBool::new(true),
            armed: AtomicBool::new(false),
            config: Mutex::new(ClipsConfig::default()),
            ring: Mutex::new(VecDeque::with_capacity(1800)),
            actual_fps: Mutex::new(0.0),
            last_clip: Mutex::new(LastClipInfo::default()),
            error: Mutex::new(String::new()),
            active_backend: Mutex::new("ddagrab".to_string()),
            wgc_handle: Mutex::new(None),
            wgc_stats: Mutex::new(None),
            wgc_volumes: Mutex::new(None),
            dda_recoveries: AtomicU32::new(0),
        }
    }

    fn current_ram_mb() -> f64 {
        unsafe {
            let mut pmc = PROCESS_MEMORY_COUNTERS::default();
            pmc.cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
            if GetProcessMemoryInfo(GetCurrentProcess(), &mut pmc, pmc.cb).is_ok() {
                (pmc.WorkingSetSize as f64) / (1024.0 * 1024.0)
            } else {
                0.0
            }
        }
    }

    fn snapshot(&self) -> ClipsStateResponse {
        let cfg = self.config.lock().unwrap().clone();
        let ring = self.ring.lock().unwrap();
        let buffer_seconds = if ring.len() >= 2 {
            let first = ring.front().map(|p| p.pts_ms).unwrap_or(0);
            let last = ring.back().map(|p| p.pts_ms).unwrap_or(0);
            (last.saturating_sub(first) as f64) / 1000.0
        } else {
            0.0
        };
        let armed = self.armed.load(Ordering::Relaxed);
        let backend = self.active_backend.lock().unwrap().clone();
        let mut recoveries = self.dda_recoveries.load(Ordering::Relaxed);
        let (buffer_seconds, source_fps) = match self.wgc_stats.lock().unwrap().as_ref() {
            Some(s) => {
                recoveries += s.recoveries.load(Ordering::Relaxed);
                if armed && backend == "wgc" {
                    (s.buffer_ms.load(Ordering::Relaxed) as f64 / 1000.0, s.source_fps.load(Ordering::Relaxed))
                } else {
                    (buffer_seconds, 0)
                }
            }
            None => (buffer_seconds, 0),
        };
        let (game, mic) = match self.wgc_volumes.lock().unwrap().as_ref() {
            Some(v) if armed && backend == "wgc" => v.take_peaks(),
            _ => (0.0, 0.0),
        };
        ClipsStateResponse {
            version: 1,
            ok: true,
            armed,
            buffer_seconds,
            actual_fps: *self.actual_fps.lock().unwrap(),
            bitrate_kbps: cfg.bitrate_kbps,
            ram_mb: Self::current_ram_mb(),
            audio_levels: AudioLevels { game, mic },
            last_clip: self.last_clip.lock().unwrap().clone(),
            error: self.error.lock().unwrap().clone(),
            backend,
            source_fps,
            recoveries,
        }
    }
}

fn to_wide(s: &str) -> Vec<u16> {
    OsStr::new(s).encode_wide().chain(std::iter::once(0)).collect()
}

static AUDIO_RESTART_NEEDED: AtomicBool = AtomicBool::new(false);

fn handle_audio_test(secs: u64) {
    let cfg = ClipsConfig::default();
    let mut out_path = PathBuf::from(&cfg.output_dir);
    let _ = fs::create_dir_all(&out_path);
    out_path.push("audio_test.wav");

    let err_slot = Arc::new(Mutex::new(None));
    let peaks_slot = Arc::new(Mutex::new(audio::AudioPeakLevels::default()));
    let mut handle = audio::AudioMixerHandle::start(
        audio::AudioCaptureConfig {
            game_audio_device: cfg.game_audio_device.clone(),
            mic_audio_device: cfg.mic_audio_device.clone(),
            game_volume: 1.0,
            mic_volume: 1.0,
        },
        Arc::clone(&err_slot),
        Arc::clone(&peaks_slot),
    );

    // Conectar al pipe como cliente y grabar PCM s16le a WAV
    thread::sleep(Duration::from_millis(200));
    let mut pcm_data: Vec<u8> = Vec::with_capacity((secs as usize) * 48000 * 4);
    if let Ok(mut pipe_file) = fs::File::open(pipe_name(audio::AUDIO_PIPE_NAME)) {
        let start = Instant::now();
        let mut buf = [0u8; 4096];
        while start.elapsed() < Duration::from_secs(secs) {
            match pipe_file.read(&mut buf) {
                Ok(n) if n > 0 => pcm_data.extend_from_slice(&buf[..n]),
                _ => break,
            }
        }
    }
    handle.stop();

    let data_len = pcm_data.len() as u32;
    let riff_len = 36 + data_len;
    if let Ok(mut f) = fs::File::create(&out_path) {
        let _ = f.write_all(b"RIFF");
        let _ = f.write_all(&riff_len.to_le_bytes());
        let _ = f.write_all(b"WAVEfmt ");
        let _ = f.write_all(&16u32.to_le_bytes());
        let _ = f.write_all(&1u16.to_le_bytes()); // PCM
        let _ = f.write_all(&2u16.to_le_bytes()); // stereo
        let _ = f.write_all(&48000u32.to_le_bytes());
        let _ = f.write_all(&(48000u32 * 4).to_le_bytes());
        let _ = f.write_all(&4u16.to_le_bytes());
        let _ = f.write_all(&16u16.to_le_bytes());
        let _ = f.write_all(b"data");
        let _ = f.write_all(&data_len.to_le_bytes());
        let _ = f.write_all(&pcm_data);
    }

    let p = peaks_slot.lock().unwrap().clone();
    append_log(&format!(
        "audio_test ({}s) -> '{}' ({} bytes) peak_game_dbfs={:.1} peak_mic_dbfs={:.1}",
        secs,
        out_path.display(),
        data_len,
        p.game_dbfs,
        p.mic_dbfs
    ));
}

fn save_clip_now(state: &SharedState) -> Result<LastClipInfo, String> {
    let wgc_tx = state.wgc_handle.lock().unwrap().as_ref().map(|h| h.save_tx.clone());
    if let Some(tx) = wgc_tx {
        let cfg = state.config.lock().unwrap().clone();
        let _ = std::fs::create_dir_all(&cfg.output_dir);
        let ts_ms = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_millis()).unwrap_or(0);
        let out_path = PathBuf::from(&cfg.output_dir).join(format!("clip_{ts_ms}.mp4"));
        let out_str = out_path.to_string_lossy().to_string();
        let final_size = wgc_backend::save_clip(&tx, cfg.duration_s, out_str.clone(), cfg.preset == "discord_20mb", &|m| append_log(m))?;
        let info = LastClipInfo { path: out_str, size_bytes: final_size };
        *state.last_clip.lock().unwrap() = info.clone();
        return Ok(info);
    }
    let cfg = state.config.lock().unwrap().clone();
    std::fs::create_dir_all(&cfg.output_dir).map_err(|e| format!("mkdir failed: {e}"))?;
    let ts = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0);
    let mut out_path = PathBuf::from(&cfg.output_dir);
    out_path.push(format!("clip_{ts}.mp4"));

    // Volcado de paquetes comprimidos del anillo en memoria sin escribir antes al disco.
    let ts_bytes: Vec<u8> = {
        let ring = state.ring.lock().unwrap();
        let mut buf = Vec::with_capacity(ring.len() * 188);
        for p in ring.iter() {
            buf.extend_from_slice(&p.data);
        }
        buf
    };
    if ts_bytes.is_empty() {
        return Err("buffer_empty".to_string());
    }

    let ffmpeg_exe = find_ffmpeg_exe();
    // Remux rápido a MP4 (faststart) sin recodificar (-c copy).
    let mut remux = Command::new(&ffmpeg_exe)
        .args([
            "-y",
            "-hide_banner",
            "-loglevel",
            "error",
            "-f",
            "mpegts",
            "-i",
            "pipe:0",
            "-c",
            "copy",
            "-movflags",
            "+faststart",
            out_path.to_str().unwrap_or("clip.mp4"),
        ])
        .stdin(Stdio::piped())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
        .map_err(|e| format!("ffmpeg remux spawn failed: {e}"))?;

    if let Some(mut stdin) = remux.stdin.take() {
        let _ = stdin.write_all(&ts_bytes);
    }
    let status = remux.wait().map_err(|e| format!("ffmpeg remux wait failed: {e}"))?;
    if !status.success() {
        return Err("ffmpeg remux failed".to_string());
    }

    let size_bytes = std::fs::metadata(&out_path).map(|m| m.len()).unwrap_or(0);
    if cfg.preset == "discord_20mb" && size_bytes > MAX_CLIP_BYTES {
        // Si excede 19,500,000 bytes, recodificar a la tasa calculada.
        let target_kbps = ((19_000_000u64 * 8) / (cfg.duration_s.max(1) as u64) / 1000).saturating_sub(160).max(800);
        let tmp_path = out_path.with_extension("tmp.mp4");
        let _ = std::fs::rename(&out_path, &tmp_path);
        let re = Command::new(&ffmpeg_exe)
            .args([
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", tmp_path.to_str().unwrap_or(""),
                "-c:v", "h264_nvenc", "-b:v", &format!("{target_kbps}k"),
                "-maxrate", &format!("{target_kbps}k"), "-bufsize", &format!("{target_kbps}k"),
                "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart",
                out_path.to_str().unwrap_or("clip.mp4"),
            ])
            .creation_flags(CREATE_NO_WINDOW)
            .status();
        let _ = std::fs::remove_file(&tmp_path);
        if re.map(|s| !s.success()).unwrap_or(true) {
            return Err("reencode failed".to_string());
        }
    }

    let final_size = std::fs::metadata(&out_path).map(|m| m.len()).unwrap_or(0);
    let info = LastClipInfo {
        path: out_path.to_string_lossy().to_string(),
        size_bytes: final_size,
    };
    *state.last_clip.lock().unwrap() = info.clone();
    Ok(info)
}

/// Video y mezcla. Con el límite de Discord queda sitio para las dos pistas sueltas.
fn effective_bitrates(cfg: &ClipsConfig) -> (u32, u32) {
    if cfg.preset == "discord_20mb" {
        if cfg.duration_s >= 60 {
            (2200, 128)
        } else if cfg.duration_s <= 30 {
            (4700, 160)
        } else {
            let v = (((19_000_000.0 * 8.0) / (cfg.duration_s as f64 * 1000.0)) - 128.0 - 2.0 * wgc_backend::TRACK_KBPS as f64)
                .clamp(1000.0, 4700.0) as u32;
            (v, 128)
        }
    } else {
        (cfg.bitrate_kbps, 160)
    }
}

fn wgc_params(cfg: &ClipsConfig) -> wgc_backend::WgcParams {
    let (video_kbps, audio_kbps) = effective_bitrates(cfg);
    wgc_backend::WgcParams {
        width: cfg.width,
        height: cfg.height,
        fps: cfg.fps,
        video_kbps,
        audio_kbps,
        duration_s: cfg.duration_s,
        game_device: cfg.game_audio_device.clone(),
        mic_device: cfg.mic_audio_device.clone(),
    }
}

fn handle_command(state: &SharedState, line: &str) -> String {
    let v: serde_json::Value = match serde_json::from_str(line) {
        Ok(val) => val,
        Err(_) => return r#"{"version":1,"ok":false,"error":"invalid_json"}"#.to_string(),
    };
    let cmd = v.get("cmd").and_then(|c| c.as_str()).unwrap_or("");
    match cmd {
        "get_state" => serde_json::to_string(&state.snapshot()).unwrap_or_default(),
        "arm" => {
            {
                let mut cfg = state.config.lock().unwrap();
                let (v_kbps, a_kbps) = effective_bitrates(&cfg);
                cfg.bitrate_kbps = v_kbps;
                append_log(&format!(
                    "arm: preset={} duration={}s video={}kbps audio={}kbps",
                    cfg.preset, cfg.duration_s, v_kbps, a_kbps
                ));
            }
            state.armed.store(true, Ordering::Relaxed);
            r#"{"version":1,"ok":true,"armed":true}"#.to_string()
        }
        "disarm" => {
            state.armed.store(false, Ordering::Relaxed);
            if let Some(mut wh) = state.wgc_handle.lock().unwrap().take() {
                wh.stop();
            }
            state.ring.lock().unwrap().clear();
            *state.actual_fps.lock().unwrap() = 0.0;
            r#"{"version":1,"ok":true,"armed":false}"#.to_string()
        }
        "set_config" => {
            let mut cfg = state.config.lock().unwrap();
            let mut restart_needed = false;
            if let Some(p) = v.get("preset").and_then(|x| x.as_str()) {
                cfg.preset = p.to_string();
            }
            if let Some(d) = v.get("duration_s").and_then(|x| x.as_u64()) {
                cfg.duration_s = d.clamp(5, 120) as u32;
            }
            if let Some(w) = v.get("width").and_then(|x| x.as_u64()) {
                let nw = (w as u32).clamp(320, 3840) & !1;
                if cfg.width != nw { cfg.width = nw; restart_needed = true; }
            }
            if let Some(h) = v.get("height").and_then(|x| x.as_u64()) {
                let nh = (h as u32).clamp(240, 2160) & !1;
                if cfg.height != nh { cfg.height = nh; restart_needed = true; }
            }
            if let Some(b) = v.get("bitrate_kbps").and_then(|x| x.as_u64()) {
                let nb = b.clamp(1000, 12000) as u32;
                if cfg.bitrate_kbps != nb { cfg.bitrate_kbps = nb; restart_needed = true; }
            }
            if let Some(f) = v.get("fps").and_then(|x| x.as_u64()) {
                let nf = f.clamp(15, 120) as u32;
                if cfg.fps != nf { cfg.fps = nf; restart_needed = true; }
            }
            if let Some(g) = v.get("game_audio_device").and_then(|x| x.as_str()) {
                if cfg.game_audio_device != g {
                    cfg.game_audio_device = g.to_string();
                    restart_needed = true;
                }
            }
            if let Some(m) = v.get("mic_audio_device").and_then(|x| x.as_str()) {
                if cfg.mic_audio_device != m {
                    cfg.mic_audio_device = m.to_string();
                    restart_needed = true;
                }
            }
            if let Some(gv) = v.get("game_volume").and_then(|x| x.as_f64()) {
                let gv_f = (gv as f32).clamp(0.0, 2.0);
                if (cfg.game_volume - gv_f).abs() > 0.01 {
                    cfg.game_volume = gv_f;
                    restart_needed = true;
                }
            }
            if let Some(mv) = v.get("mic_volume").and_then(|x| x.as_f64()) {
                let mv_f = (mv as f32).clamp(0.0, 2.0);
                if (cfg.mic_volume - mv_f).abs() > 0.01 {
                    cfg.mic_volume = mv_f;
                    restart_needed = true;
                }
            }
            if let Some(b) = v.get("backend").and_then(|x| x.as_str()) {
                let nb = if b == "wgc" { "wgc".to_string() } else { "ddagrab".to_string() };
                if cfg.backend != nb { cfg.backend = nb; restart_needed = true; }
            }
            if let Some(ff) = v.get("force_wgc_fail").and_then(|x| x.as_bool()) {
                cfg.force_wgc_fail = ff;
            }
            if let Some(mf) = v.get("force_wgc_mid_fail_s").and_then(|x| x.as_u64()) {
                cfg.force_wgc_mid_fail_s = if mf > 0 { Some(mf) } else { None };
            }
            if let Some(od) = v.get("output_dir").and_then(|x| x.as_str()) {
                if !od.trim().is_empty() {
                    cfg.output_dir = od.trim().to_string();
                }
            }
            if let Some(s) = v.get("force_wgc_stall_s").and_then(|x| x.as_u64()) {
                cfg.force_wgc_stall_s = if s > 0 { Some(s) } else { None };
            }
            if let Some(s) = v.get("force_dda_stall_s").and_then(|x| x.as_u64()) {
                cfg.force_dda_stall_s = if s > 0 { Some(s) } else { None };
            }
            if restart_needed && state.armed.load(Ordering::Relaxed) {
                AUDIO_RESTART_NEEDED.store(true, Ordering::Relaxed);
            }
            r#"{"version":1,"ok":true}"#.to_string()
        }
        "save_clip" => match save_clip_now(state) {
            Ok(info) => serde_json::json!({
                "version": 1,
                "ok": true,
                "path": info.path,
                "size_bytes": info.size_bytes
            })
            .to_string(),
            Err(e) => {
                *state.error.lock().unwrap() = e.clone();
                serde_json::json!({"version": 1, "ok": false, "error": e}).to_string()
            }
        },
        "shutdown" => {
            state.running.store(false, Ordering::Relaxed);
            r#"{"version":1,"ok":true}"#.to_string()
        }
        _ => r#"{"version":1,"ok":false,"error":"unknown_cmd"}"#.to_string(),
    }
}

fn main() {
    // Mantiene vivo el apartamento COM durante todo el proceso. Si solo lo usan los hilos de captura,
    // al desarmar Windows descarga la DLL de WGC y las fábricas en caché quedan colgando (0xc0000005 al rearmar).
    unsafe {
        let _ = windows::Win32::System::WinRT::RoInitialize(windows::Win32::System::WinRT::RO_INIT_MULTITHREADED);
    }

    let args_cli: Vec<String> = std::env::args().collect();
    if let Some(pos) = args_cli.iter().position(|a| a == "--audio-test") {
        let secs = args_cli.get(pos + 1).and_then(|s| s.parse::<u64>().ok()).unwrap_or(10);
        handle_audio_test(secs);
        return;
    }
    if args_cli.iter().any(|a| a == "--wgc-ring") {
        let arm_secs = args_cli
            .iter()
            .position(|a| a == "--seconds")
            .and_then(|pos| args_cli.get(pos + 1))
            .and_then(|s| s.parse::<u64>().ok())
            .filter(|&n| n > 0)
            .unwrap_or(180);
        let clip_dur = args_cli
            .iter()
            .position(|a| a == "--duration")
            .and_then(|pos| args_cli.get(pos + 1))
            .and_then(|s| s.parse::<u32>().ok())
            .filter(|&n| n == 15 || n == 30 || n == 60)
            .unwrap_or(60);
        let cfg = ClipsConfig::default();
        let err_slot = Arc::new(Mutex::new(None));
        if let Err(e) = wgc_backend::run_wgc_ring_test(
            arm_secs,
            clip_dur,
            audio::AudioCaptureConfig {
                game_audio_device: cfg.game_audio_device,
                mic_audio_device: cfg.mic_audio_device,
                game_volume: cfg.game_volume,
                mic_volume: cfg.mic_volume,
            },
            err_slot,
            &|m| append_log(m),
        ) {
            append_log(&format!("WGC RING ERROR: {e}"));
        }
        return;
    }
    let use_wgc = args_cli.iter().any(|a| a == "--wgc");
    if use_wgc {
        let secs = args_cli
            .iter()
            .position(|a| a == "--seconds")
            .and_then(|pos| args_cli.get(pos + 1))
            .and_then(|s| s.parse::<u64>().ok())
            .filter(|&n| n > 0)
            .unwrap_or(60);
        let wgc_fps = args_cli
            .iter()
            .position(|a| a == "--fps")
            .and_then(|pos| args_cli.get(pos + 1))
            .and_then(|s| s.parse::<u32>().ok())
            .filter(|&n| n == 30 || n == 60)
            .unwrap_or(60);
        let running = Arc::new(AtomicBool::new(true));
        let armed = Arc::new(AtomicBool::new(true));
        let cfg = ClipsConfig::default();
        let err_slot = Arc::new(Mutex::new(None));
        let peaks_slot = Arc::new(Mutex::new(audio::AudioPeakLevels::default()));
        let r2 = Arc::clone(&running);
        let a2 = Arc::clone(&armed);
        append_log(&format!("WGC --seconds {secs} --fps {wgc_fps}"));
        std::thread::spawn(move || {
            std::thread::sleep(Duration::from_secs(secs));
            a2.store(false, Ordering::Relaxed);
            r2.store(false, Ordering::Relaxed);
        });
        let _ = wgc_backend::run_wgc_smoke(
            running,
            armed,
            wgc_fps,
            audio::AudioCaptureConfig {
                game_audio_device: cfg.game_audio_device,
                mic_audio_device: cfg.mic_audio_device,
                game_volume: cfg.game_volume,
                mic_volume: cfg.mic_volume,
            },
            err_slot,
            peaks_slot,
            &|m| append_log(m),
        );
        return;
    }

    let state = Arc::new(SharedState::new());

    // Hilo de captura NVENC H.264 + anillo en memoria (0 escrituras a disco mientras está armado).
    let ring_state = Arc::clone(&state);
    thread::spawn(move || {
        let mut child: Option<Child> = None;
        let mut audio_handle: Option<audio::AudioMixerHandle> = None;
        let mut start = Instant::now();
        let mut ts_carry: Vec<u8> = Vec::with_capacity(188);
        let mut wgc_failed_this_arm = false;
        let mut last_video = Instant::now();
        let audio_err_slot: Arc<Mutex<Option<String>>> = Arc::new(Mutex::new(None));
        let peaks_slot: Arc<Mutex<audio::AudioPeakLevels>> = Arc::new(Mutex::new(audio::AudioPeakLevels::default()));

        while ring_state.running.load(Ordering::Relaxed) {
            if let Ok(mut ae) = audio_err_slot.lock() {
                if let Some(msg) = ae.take() {
                    *ring_state.error.lock().unwrap() = msg;
                }
            }

            // WGC compara sus propios parámetros más abajo; este reinicio es solo para ffmpeg.
            if AUDIO_RESTART_NEEDED.swap(false, Ordering::Relaxed) && child.is_some() {
                if let Some(mut c) = child.take() {
                    let _ = c.kill();
                    let _ = c.wait();
                }
                audio_handle = None;
                ring_state.ring.lock().unwrap().clear();
                let cfg = ring_state.config.lock().unwrap();
                append_log(&format!(
                    "audio reiniciado: salida='{}' mic='{}'",
                    cfg.game_audio_device, cfg.mic_audio_device
                ));
            }

            if ring_state.armed.load(Ordering::Relaxed) {
                let cfg_now = ring_state.config.lock().unwrap().clone();
                if cfg_now.backend == "wgc" && !wgc_failed_this_arm && child.is_none() {
                    let (had_handle, wgc_alive) = {
                        let guard = ring_state.wgc_handle.lock().unwrap();
                        (guard.is_some(), guard.as_ref().map(|h| h.alive_flag.load(Ordering::Relaxed)).unwrap_or(false))
                    };
                    if had_handle && !wgc_alive {
                        if let Some(mut old) = ring_state.wgc_handle.lock().unwrap().take() {
                            old.stop();
                        }
                        wgc_failed_this_arm = true;
                        *ring_state.active_backend.lock().unwrap() = "ddagrab".to_string();
                        append_log("backend activo: ddagrab");
                    } else if !wgc_alive {
                        match wgc_backend::WgcLiveHandle::start(
                            wgc_params(&cfg_now),
                            cfg_now.force_wgc_fail,
                            cfg_now.force_wgc_mid_fail_s,
                            cfg_now.force_wgc_stall_s,
                            audio::AudioCaptureConfig {
                                game_audio_device: cfg_now.game_audio_device.clone(),
                                mic_audio_device: cfg_now.mic_audio_device.clone(),
                                game_volume: cfg_now.game_volume,
                                mic_volume: cfg_now.mic_volume,
                            },
                            Arc::clone(&audio_err_slot),
                            Arc::new(|m: &str| append_log(m)),
                        ) {
                            Ok(h) => {
                                *ring_state.active_backend.lock().unwrap() = "wgc".to_string();
                                *ring_state.actual_fps.lock().unwrap() = cfg_now.fps as f64;
                                *ring_state.wgc_volumes.lock().unwrap() = Some(Arc::clone(&h.volumes));
                                *ring_state.wgc_stats.lock().unwrap() = Some(Arc::clone(&h.stats));
                                *ring_state.wgc_handle.lock().unwrap() = Some(h);
                                append_log("backend activo: wgc (anillo en RAM)");
                                thread::sleep(Duration::from_millis(50));
                                continue;
                            }
                            Err(e) => {
                                append_log(&format!("WGC fallo al iniciar ({e}) -> vuelta automatica a ddagrab"));
                                wgc_failed_this_arm = true;
                                *ring_state.active_backend.lock().unwrap() = "ddagrab".to_string();
                                append_log("backend activo: ddagrab");
                            }
                        }
                    } else {
                        let stale = {
                            let mut guard = ring_state.wgc_handle.lock().unwrap();
                            if let Some(h) = guard.as_ref() {
                                h.volumes.set(cfg_now.game_volume, cfg_now.mic_volume);
                            }
                            if guard.as_ref().is_some_and(|h| h.params != wgc_params(&cfg_now)) { guard.take() } else { None }
                        };
                        if let Some(mut old) = stale {
                            append_log("WGC: configuracion cambiada, reiniciando captura");
                            old.stop();
                            continue;
                        }
                        thread::sleep(Duration::from_millis(50));
                        continue;
                    }
                }
                if child.is_none() {
                    // Vaciar el anillo al iniciar/reiniciar ffmpeg para no mezclar sesiones.
                    ring_state.ring.lock().unwrap().clear();
                    ts_carry.clear();
                    *ring_state.error.lock().unwrap() = String::new();

                    let cfg = ring_state.config.lock().unwrap().clone();
                    start = Instant::now();
                    last_video = start;

                    // Iniciar captura WASAPI loopback + micrófono en Rust -> Named Pipe.
                    audio_handle = Some(audio::AudioMixerHandle::start(
                        audio::AudioCaptureConfig {
                            game_audio_device: cfg.game_audio_device.clone(),
                            mic_audio_device: cfg.mic_audio_device.clone(),
                            game_volume: cfg.game_volume,
                            mic_volume: cfg.mic_volume,
                        },
                        Arc::clone(&audio_err_slot),
                        Arc::clone(&peaks_slot),
                    ));

                    let (v_kbps, a_kbps) = effective_bitrates(&cfg);
                    let br = format!("{}k", v_kbps);
                    let abr = format!("{}k", a_kbps);
                    let gop = cfg.fps.max(1).to_string(); // GOP 1 s para cortes limpios en keyframe
                    let fps_s = cfg.fps.to_string();
                    let mut args: Vec<String> = vec![
                        "-hide_banner".into(), "-loglevel".into(), "warning".into(),
                        "-stats".into(), "-stats_period".into(), "5".into(),
                        "-f".into(), "lavfi".into(), "-i".into(), format!("ddagrab=output_idx=0:framerate={}:dup_frames=1", cfg.fps),
                        "-f".into(), "s16le".into(), "-ar".into(), "48000".into(), "-ac".into(), "2".into(),
                        "-i".into(), pipe_name(audio::AUDIO_PIPE_NAME),
                        "-map".into(), "0:v".into(), "-map".into(), "1:a".into(),
                        "-fps_mode".into(), "cfr".into(), "-r".into(), fps_s,
                        "-c:v".into(), "h264_nvenc".into(), "-preset".into(), "p1".into(), "-tune".into(), "ll".into(), "-profile:v".into(), "high".into(),
                        "-rc".into(), "cbr".into(), "-b:v".into(), br.clone(), "-maxrate".into(), br.clone(), "-bufsize".into(), br,
                        "-g".into(), gop, "-bf".into(), "0".into(),
                        "-c:a".into(), "aac".into(), "-b:a".into(), abr, "-ar".into(), "48000".into(),
                        // Sin video, el muxer retiene el audio 10 s por defecto y retrasa la deteccion.
                        "-max_interleave_delta".into(), "1000000".into(),
                        "-f".into(), "mpegts".into(), "-flush_packets".into(), "1".into(), "pipe:1".into(),
                    ];

                    if let Some(s) = cfg.force_dda_stall_s {
                        // Prueba: el video termina y el audio sigue, como al perder el acceso a la pantalla.
                        let at = args.iter().position(|a| a == "-f").unwrap_or(0);
                        args.splice(at..at, ["-t".to_string(), s.to_string()]);
                    }

                    let log_stdio = OpenOptions::new()
                        .create(true)
                        .append(true)
                        .open(get_log_path())
                        .map(Stdio::from)
                        .unwrap_or_else(|_| Stdio::null());

                    let ffmpeg_exe = find_ffmpeg_exe();
                    match Command::new(&ffmpeg_exe)
                        .args(&args)
                        .stdout(Stdio::piped())
                        .stderr(log_stdio)
                        .creation_flags(CREATE_NO_WINDOW)
                        .spawn()
                    {
                        Ok(c) => {
                            append_log(&format!("ffmpeg iniciado: ddagrab nativa @{}fps {}kbps (audio {}kbps)", cfg.fps, v_kbps, a_kbps));
                            child = Some(c);
                            *ring_state.actual_fps.lock().unwrap() = cfg.fps as f64;
                        }
                        Err(e) => {
                            let msg = format!("Error iniciando ffmpeg ({}): {e}", ffmpeg_exe.display());
                            append_log(&msg);
                            *ring_state.error.lock().unwrap() = msg;
                            audio_handle = None;
                            thread::sleep(Duration::from_millis(500));
                        }
                    }
                }
                if let Some(ref mut c) = child {
                    if let Some(ref mut out) = c.stdout {
                        let mut buf = [0u8; 188 * 64];
                        match out.read(&mut buf) {
                            Ok(n) if n > 0 => {
                                let pts_ms = start.elapsed().as_millis() as u64;
                                let max_ms = (ring_state.config.lock().unwrap().duration_s as u64) * 1000;
                                ts_carry.extend_from_slice(&buf[..n]);
                                let mut ring = ring_state.ring.lock().unwrap();
                                while ts_carry.len() >= 188 {
                                    if ts_carry[0] != 0x47 {
                                        if let Some(pos) = ts_carry.iter().position(|&b| b == 0x47) {
                                            ts_carry.drain(..pos);
                                        } else {
                                            ts_carry.clear();
                                            break;
                                        }
                                        if ts_carry.len() < 188 {
                                            break;
                                        }
                                    }
                                    let pkt: Vec<u8> = ts_carry.drain(..188).collect();
                                    if ts_pid(&pkt) == TS_VIDEO_PID {
                                        last_video = Instant::now();
                                    }
                                    ring.push_back(CompressedPacket {
                                        pts_ms,
                                        data: pkt,
                                    });
                                }
                                while let Some(front) = ring.front() {
                                    if pts_ms.saturating_sub(front.pts_ms) > max_ms {
                                        ring.pop_front();
                                    } else {
                                        break;
                                    }
                                }
                            }
                            _ => {
                                append_log("ffmpeg stdout cerrado, reiniciando captura");
                                let _ = c.kill();
                                let _ = c.wait();
                                child = None;
                                audio_handle = None;
                                thread::sleep(Duration::from_millis(100));
                            }
                        }
                    }
                }
                // ffmpeg sigue enviando audio aunque pierda el video: sin esto el anillo queda sin imagen.
                if child.is_some() && last_video.elapsed() > VIDEO_STALL {
                    append_log("ddagrab sin video: reiniciando captura");
                    ring_state.dda_recoveries.fetch_add(1, Ordering::Relaxed);
                    if let Some(mut c) = child.take() {
                        let _ = c.kill();
                        let _ = c.wait();
                    }
                    audio_handle = None;
                }
            } else {
                wgc_failed_this_arm = false;
                if let Some(mut wh) = ring_state.wgc_handle.lock().unwrap().take() {
                    wh.stop();
                }
                if let Some(mut c) = child.take() {
                    let _ = c.kill();
                    let _ = c.wait();
                }
                audio_handle = None;
                thread::sleep(Duration::from_millis(50));
            }
        }
        if let Some(mut c) = child.take() {
            let _ = c.kill();
            let _ = c.wait();
        }
        drop(audio_handle);
    });

    // Hilo de atajo global (Alt+F10) sin ventana.
    let hk_state = Arc::clone(&state);
    thread::spawn(move || unsafe {
        let _ = RegisterHotKey(None, 1, MOD_ALT, 0x79); // VK_F10
        let mut msg = MSG::default();
        while hk_state.running.load(Ordering::Relaxed) {
            if PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE).as_bool() {
                if msg.message == WM_HOTKEY && msg.wParam.0 == 1 {
                    let _ = save_clip_now(&hk_state);
                }
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            } else {
                thread::sleep(Duration::from_millis(20));
            }
        }
    });

    // Servidor Named Pipe \\.\pipe\audiohd_clips
    let pipe_wide = to_wide(&pipe_name(PIPE_NAME));
    while state.running.load(Ordering::Relaxed) {
        unsafe {
            let pipe: HANDLE = CreateNamedPipeW(
                PCWSTR(pipe_wide.as_ptr()),
                PIPE_ACCESS_DUPLEX,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                4,
                8192,
                8192,
                0,
                None,
            );
            if pipe == INVALID_HANDLE_VALUE {
                thread::sleep(Duration::from_millis(100));
                continue;
            }
            if ConnectNamedPipe(pipe, None).is_ok() {
                let mut buf = [0u8; 4096];
                let mut read = 0u32;
                if ReadFile(pipe, Some(&mut buf), Some(&mut read), None).is_ok() && read > 0 {
                    let req = String::from_utf8_lossy(&buf[..read as usize]);
                    for line in req.lines() {
                        if line.trim().is_empty() {
                            continue;
                        }
                        let mut resp = handle_command(&state, line.trim());
                        resp.push('\n');
                        let mut written = 0u32;
                        let _ = WriteFile(pipe, Some(resp.as_bytes()), Some(&mut written), None);
                    }
                    let _ = FlushFileBuffers(pipe);
                }
                let _ = DisconnectNamedPipe(pipe);
            }
            let _ = CloseHandle(pipe);
        }
    }
}
