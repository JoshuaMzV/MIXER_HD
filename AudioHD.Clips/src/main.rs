#![windows_subsystem = "windows"]

mod audio;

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
    atomic::{AtomicBool, Ordering},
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
        ClipsStateResponse {
            version: 1,
            ok: true,
            armed: self.armed.load(Ordering::Relaxed),
            buffer_seconds,
            actual_fps: *self.actual_fps.lock().unwrap(),
            bitrate_kbps: cfg.bitrate_kbps,
            ram_mb: Self::current_ram_mb(),
            audio_levels: AudioLevels::default(),
            last_clip: self.last_clip.lock().unwrap().clone(),
            error: self.error.lock().unwrap().clone(),
        }
    }
}

fn to_wide(s: &str) -> Vec<u16> {
    OsStr::new(s).encode_wide().chain(std::iter::once(0)).collect()
}

fn save_clip_now(state: &SharedState) -> Result<LastClipInfo, String> {
    let cfg = state.config.lock().unwrap().clone();
    std::fs::create_dir_all(&cfg.output_dir).map_err(|e| format!("mkdir failed: {e}"))?;
    let ts = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs())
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
    if size_bytes > MAX_CLIP_BYTES {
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

fn handle_command(state: &SharedState, line: &str) -> String {
    let v: serde_json::Value = match serde_json::from_str(line) {
        Ok(val) => val,
        Err(_) => return r#"{"version":1,"ok":false,"error":"invalid_json"}"#.to_string(),
    };
    let cmd = v.get("cmd").and_then(|c| c.as_str()).unwrap_or("");
    match cmd {
        "get_state" => serde_json::to_string(&state.snapshot()).unwrap_or_default(),
        "arm" => {
            state.armed.store(true, Ordering::Relaxed);
            r#"{"version":1,"ok":true,"armed":true}"#.to_string()
        }
        "disarm" => {
            state.armed.store(false, Ordering::Relaxed);
            state.ring.lock().unwrap().clear();
            *state.actual_fps.lock().unwrap() = 0.0;
            r#"{"version":1,"ok":true,"armed":false}"#.to_string()
        }
        "set_config" => {
            let mut cfg = state.config.lock().unwrap();
            if let Some(p) = v.get("preset").and_then(|x| x.as_str()) {
                cfg.preset = p.to_string();
            }
            if let Some(d) = v.get("duration_s").and_then(|x| x.as_u64()) {
                cfg.duration_s = d.clamp(5, 120) as u32;
            }
            if let Some(b) = v.get("bitrate_kbps").and_then(|x| x.as_u64()) {
                cfg.bitrate_kbps = b.clamp(1000, 12000) as u32;
            }
            if let Some(f) = v.get("fps").and_then(|x| x.as_u64()) {
                cfg.fps = f.clamp(15, 120) as u32;
            }
            if let Some(g) = v.get("game_audio_device").and_then(|x| x.as_str()) {
                cfg.game_audio_device = g.to_string();
            }
            if let Some(m) = v.get("mic_audio_device").and_then(|x| x.as_str()) {
                cfg.mic_audio_device = m.to_string();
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
    let state = Arc::new(SharedState::new());

    // Hilo de captura NVENC H.264 + anillo en memoria (0 escrituras a disco mientras está armado).
    let ring_state = Arc::clone(&state);
    thread::spawn(move || {
        let mut child: Option<Child> = None;
        let mut audio_handle: Option<audio::AudioMixerHandle> = None;
        let mut start = Instant::now();
        let mut ts_carry: Vec<u8> = Vec::with_capacity(188);
        let audio_err_slot: Arc<Mutex<Option<String>>> = Arc::new(Mutex::new(None));

        while ring_state.running.load(Ordering::Relaxed) {
            if let Ok(mut ae) = audio_err_slot.lock() {
                if let Some(msg) = ae.take() {
                    *ring_state.error.lock().unwrap() = msg;
                }
            }

            if ring_state.armed.load(Ordering::Relaxed) {
                if child.is_none() {
                    // Vaciar el anillo al iniciar/reiniciar ffmpeg para no mezclar sesiones.
                    ring_state.ring.lock().unwrap().clear();
                    ts_carry.clear();
                    *ring_state.error.lock().unwrap() = String::new();

                    let cfg = ring_state.config.lock().unwrap().clone();
                    start = Instant::now();

                    // Iniciar captura WASAPI loopback + micrófono en Rust -> Named Pipe.
                    audio_handle = Some(audio::AudioMixerHandle::start(
                        audio::AudioCaptureConfig {
                            game_audio_device: cfg.game_audio_device.clone(),
                            mic_audio_device: cfg.mic_audio_device.clone(),
                            game_volume: cfg.game_volume,
                            mic_volume: cfg.mic_volume,
                        },
                        Arc::clone(&audio_err_slot),
                    ));

                    let br = format!("{}k", cfg.bitrate_kbps);
                    let gop = cfg.fps.max(1).to_string(); // GOP 1 s para cortes limpios en keyframe
                    let fps_s = cfg.fps.to_string();
                    let vf = format!("hwdownload,format=bgra,scale={}:{}", cfg.width, cfg.height);
                    let args: Vec<String> = vec![
                        "-hide_banner".into(), "-loglevel".into(), "warning".into(),
                        "-stats".into(), "-stats_period".into(), "5".into(),
                        "-f".into(), "lavfi".into(), "-i".into(), format!("ddagrab=output_idx=0:framerate={}:dup_frames=1", cfg.fps),
                        "-f".into(), "s16le".into(), "-ar".into(), "48000".into(), "-ac".into(), "2".into(),
                        "-i".into(), audio::AUDIO_PIPE_NAME.into(),
                        "-map".into(), "0:v".into(), "-map".into(), "1:a".into(),
                        "-vf".into(), vf,
                        "-fps_mode".into(), "cfr".into(), "-r".into(), fps_s,
                        "-c:v".into(), "h264_nvenc".into(), "-preset".into(), "p5".into(), "-tune".into(), "hq".into(), "-spatial-aq".into(), "1".into(), "-profile:v".into(), "high".into(),
                        "-rc".into(), "cbr".into(), "-b:v".into(), br.clone(), "-maxrate".into(), br.clone(), "-bufsize".into(), br,
                        "-g".into(), gop, "-bf".into(), "0".into(),
                        "-c:a".into(), "aac".into(), "-b:a".into(), "160k".into(), "-ar".into(), "48000".into(),
                        "-f".into(), "mpegts".into(), "-flush_packets".into(), "1".into(), "pipe:1".into(),
                    ];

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
                            append_log(&format!("ffmpeg iniciado: {}x{} @{}fps {}kbps", cfg.width, cfg.height, cfg.fps, cfg.bitrate_kbps));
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
            } else {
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
    let pipe_wide = to_wide(PIPE_NAME);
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
