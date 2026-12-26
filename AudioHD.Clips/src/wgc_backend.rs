use std::collections::{HashMap, VecDeque};
use std::ffi::{c_char, c_int, c_void, CStr, CString};
use std::process::Command;
use std::os::windows::process::CommandExt;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const CREATE_NO_WINDOW: u32 = 0x08000000;
const MAX_CLIP_BYTES: u64 = 19_500_000;

/// Calidad de las pistas sueltas (sonido del PC y voz) que acompañan a la mezcla.
pub const TRACK_KBPS: u32 = 96;

pub struct RingPacket {
    pub is_video: bool,
    /// 0 mezcla, 1 video, 2 sonido del PC, 3 voz.
    pub kind: i32,
    pub is_keyframe: bool,
    pub pts_us: i64,
    pub dts_us: i64,
    pub data: Vec<u8>,
}

pub struct WgcRingState {
    pub packets: VecDeque<RingPacket>,
    pub max_duration_us: i64,
    pub total_bytes: usize,
}

impl WgcRingState {
    pub fn new(duration_s: u32) -> Self {
        Self {
            packets: VecDeque::new(),
            // Keep a 2-second margin so keyframe-aligned trim always covers full duration_s
            max_duration_us: (duration_s as i64 + 2) * 1_000_000,
            total_bytes: 0,
        }
    }

    pub fn push(&mut self, pkt: RingPacket) {
        let newest = pkt.pts_us;
        self.total_bytes += pkt.data.len();
        self.packets.push_back(pkt);
        while let Some(front) = self.packets.front() {
            if newest - front.pts_us > self.max_duration_us {
                if let Some(old) = self.packets.pop_front() {
                    self.total_bytes = self.total_bytes.saturating_sub(old.data.len());
                }
            } else {
                break;
            }
        }
    }
}

type StudioPacketCb = extern "C" fn(
    user: *mut c_void,
    is_video: c_int,
    is_keyframe: c_int,
    pts_us: i64,
    dts_us: i64,
    data: *const u8,
    size: c_int,
);

extern "C" fn on_ring_packet(
    user: *mut c_void,
    is_video: c_int,
    is_keyframe: c_int,
    pts_us: i64,
    dts_us: i64,
    data: *const u8,
    size: c_int,
) {
    if user.is_null() || data.is_null() || size <= 0 {
        return;
    }
    let ring = unsafe { &*(user as *const Mutex<WgcRingState>) };
    let slice = unsafe { std::slice::from_raw_parts(data, size as usize) };
    let pkt = RingPacket {
        is_video: is_video == 1,
        kind: is_video,
        is_keyframe: is_keyframe != 0,
        pts_us,
        dts_us,
        data: slice.to_vec(),
    };
    if let Ok(mut guard) = ring.lock() {
        guard.push(pkt);
    }
}

use windows::core::Interface;
use windows::Graphics::Capture::{Direct3D11CaptureFramePool, GraphicsCaptureItem, GraphicsCaptureSession};
use windows::Graphics::SizeInt32;
use windows::Graphics::DirectX::DirectXPixelFormat;
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Win32::Foundation::POINT;
use windows::Win32::Graphics::Direct3D::D3D_DRIVER_TYPE_UNKNOWN;
use windows::Win32::Graphics::Direct3D11::{
    D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext, ID3D11ShaderResourceView,
    ID3D11Texture2D, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_SDK_VERSION,
};
use windows::Win32::Graphics::Dxgi::{CreateDXGIFactory1, IDXGIAdapter1, IDXGIDevice, IDXGIFactory1};
use windows::Win32::Graphics::Gdi::{MonitorFromPoint, MONITOR_DEFAULTTOPRIMARY};
use windows::Win32::System::WinRT::Direct3D11::{
    CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess,
};
use windows::Win32::System::WinRT::Graphics::Capture::IGraphicsCaptureItemInterop;
use windows::Win32::System::WinRT::{RoInitialize, RO_INIT_MULTITHREADED};

use crate::audio;
use crate::stall::{StallAction, StallMonitor};
use crate::compositor::GpuCompositor;

extern "C" {
    fn studio_enc_open(
        d3d11_device: *mut c_void,
        out_path: *const c_char,
        width: c_int,
        height: c_int,
        fps: c_int,
        bitrate_kbps: c_int,
        err_buf: *mut c_char,
        err_len: c_int,
    ) -> *mut c_void;
    fn studio_enc_open_mem(
        d3d11_device: *mut c_void,
        width: c_int,
        height: c_int,
        fps: c_int,
        bitrate_kbps: c_int,
        audio_bitrate_kbps: c_int,
        cb: StudioPacketCb,
        user: *mut c_void,
        err_buf: *mut c_char,
        err_len: c_int,
    ) -> *mut c_void;
    fn studio_enc_get_frame(s: *mut c_void, out_tex: *mut *mut c_void, out_idx: *mut u32) -> c_int;
    fn studio_enc_send_frame(s: *mut c_void, pts: i64) -> c_int;
    fn studio_enc_send_audio_f32(s: *mut c_void, interleaved: *const f32, nb_samples: c_int) -> c_int;
    fn studio_enc_send_track_f32(s: *mut c_void, track: c_int, interleaved: *const f32, nb_samples: c_int) -> c_int;
    fn studio_enc_add_tracks(s: *mut c_void, kbps: c_int) -> c_int;
    fn studio_mux_open(enc: *mut c_void, out_path: *const c_char, err_buf: *mut c_char, err_len: c_int) -> *mut c_void;
    fn studio_mux_write_packet(
        mux: *mut c_void,
        is_video: c_int,
        is_keyframe: c_int,
        pts_us: i64,
        dts_us: i64,
        data: *const u8,
        size: c_int,
    ) -> c_int;
    fn studio_mux_close(mux: *mut c_void);
    fn studio_enc_close(s: *mut c_void);
}

fn process_ram_mb() -> f64 {
    use windows::Win32::System::ProcessStatus::{GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
    use windows::Win32::System::Threading::GetCurrentProcess;
    unsafe {
        let mut pmc = PROCESS_MEMORY_COUNTERS::default();
        if GetProcessMemoryInfo(
            GetCurrentProcess(),
            &mut pmc,
            std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32,
        )
        .is_ok()
        {
            return pmc.WorkingSetSize as f64 / (1024.0 * 1024.0);
        }
    }
    0.0
}

fn save_ring_to_mp4(
    enc: *mut c_void,
    ring: &Mutex<WgcRingState>,
    duration_s: u32,
    out_path: &str,
) -> Result<(usize, u64), String> {
    let guard = ring.lock().map_err(|_| "ring lock failed".to_string())?;
    let newest_pts = guard.packets.back().map(|p| p.pts_us).unwrap_or(0);
    let cutoff_us = newest_pts - (duration_s as i64 * 1_000_000);

    // Find the first video keyframe at or after cutoff_us; fallback to earliest keyframe
    let start_idx = guard
        .packets
        .iter()
        .position(|p| p.is_video && p.is_keyframe && p.pts_us >= cutoff_us)
        .or_else(|| guard.packets.iter().position(|p| p.is_video && p.is_keyframe))
        .ok_or_else(|| "No keyframe found in ring buffer".to_string())?;

    let base_pts_us = guard.packets[start_idx].pts_us;
    let c_out = CString::new(out_path).map_err(|_| "Invalid out_path".to_string())?;
    let mut err_buf = [0i8; 512];
    let mux = unsafe { studio_mux_open(enc, c_out.as_ptr(), err_buf.as_mut_ptr(), err_buf.len() as c_int) };
    if mux.is_null() {
        let msg = unsafe { CStr::from_ptr(err_buf.as_ptr()) }.to_string_lossy().to_string();
        return Err(msg);
    }

    let mut written = 0usize;
    for p in guard.packets.iter().skip(start_idx) {
        if p.pts_us < base_pts_us {
            continue;
        }
        let rel_pts = p.pts_us - base_pts_us;
        let rel_dts = (p.dts_us - base_pts_us).min(rel_pts).max(0);
        let rc = unsafe {
            studio_mux_write_packet(
                mux,
                p.kind,
                if p.is_keyframe { 1 } else { 0 },
                rel_pts,
                rel_dts,
                p.data.as_ptr(),
                p.data.len() as c_int,
            )
        };
        if rc >= 0 {
            written += 1;
        }
    }
    // Cerrar reordena el archivo entero: se suelta el anillo antes para no frenar la captura.
    drop(guard);
    unsafe { studio_mux_close(mux); }

    let final_size = std::fs::metadata(out_path).map(|m| m.len()).unwrap_or(0);
    Ok((written, final_size))
}

/// Recodifica si el clip excede el límite. Se ejecuta fuera del hilo de captura.
fn shrink_clip_if_needed(duration_s: u32, out_path: &str, log_fn: &dyn Fn(&str)) -> u64 {
    let mut final_size = std::fs::metadata(out_path).map(|m| m.len()).unwrap_or(0);
    if final_size > MAX_CLIP_BYTES {
        let tmp_path = format!("{out_path}.tmp.mp4");
        let target_kbps = (((MAX_CLIP_BYTES as f64 * 8.0) / (duration_s.max(1) as f64 * 1000.0)) - 160.0 - 2.0 * TRACK_KBPS as f64)
            .max(500.0) as u32;
        let br = format!("{target_kbps}k");
        let ffmpeg_exe = crate::find_ffmpeg_exe();
        let t0 = Instant::now();
        let status = Command::new(&ffmpeg_exe)
            .args([
                "-hide_banner", "-loglevel", "error", "-y", "-i", out_path,
                "-c:v", "h264_nvenc", "-preset", "p1", "-tune", "ll", "-rc", "cbr",
                "-b:v", &br, "-maxrate", &br, "-bufsize", &br,
                "-map", "0:v", "-map", "0:a", "-c:a", "copy", "-movflags", "+faststart", &tmp_path,
            ])
            .creation_flags(CREATE_NO_WINDOW)
            .status();
        if let Ok(s) = status {
            if s.success() {
                let _ = std::fs::rename(&tmp_path, out_path);
                final_size = std::fs::metadata(out_path).map(|m| m.len()).unwrap_or(0);
                log_fn(&format!(
                    "WGC ring re-encoded to fit Discord: {} bytes ({:.2} MB) in {} ms @ {}",
                    final_size,
                    final_size as f64 / (1024.0 * 1024.0),
                    t0.elapsed().as_millis(),
                    br
                ));
            }
        }
        let _ = std::fs::remove_file(&tmp_path);
    }

    final_size
}

struct CaptureSource {
    pool: Direct3D11CaptureFramePool,
    session: GraphicsCaptureSession,
    size: SizeInt32,
}

impl CaptureSource {
    /// Abre la captura del monitor principal. Windows entrega un fotograma inicial aunque la pantalla esté quieta.
    fn open(winrt_dev: &IDirect3DDevice) -> Result<Self, String> {
        let hmon = unsafe { MonitorFromPoint(POINT { x: 0, y: 0 }, MONITOR_DEFAULTTOPRIMARY) };
        let interop = windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>()
            .map_err(|e| format!("IGraphicsCaptureItemInterop: {e}"))?;
        let item: GraphicsCaptureItem = unsafe {
            interop.CreateForMonitor(hmon).map_err(|e| format!("CreateForMonitor: {e}"))?
        };
        let size = item.Size().map_err(|e| format!("item.Size: {e}"))?;
        let pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
            winrt_dev,
            DirectXPixelFormat::B8G8R8A8UIntNormalized,
            2,
            size,
        )
        .map_err(|e| format!("CreateFreeThreaded: {e}"))?;
        let session = pool.CreateCaptureSession(&item).map_err(|e| format!("CreateCaptureSession: {e}"))?;
        let _ = session.SetIsBorderRequired(false);
        session.StartCapture().map_err(|e| format!("StartCapture: {e}"))?;
        Ok(Self { pool, session, size })
    }

    fn close(&self) {
        let _ = self.session.Close();
        let _ = self.pool.Close();
    }
}

/// Parámetros que obligan a reabrir el codificador si cambian. El volumen no está aquí: se aplica en vivo.
#[derive(Clone, PartialEq)]
pub struct WgcParams {
    pub width: u32,
    pub height: u32,
    pub fps: u32,
    pub video_kbps: u32,
    pub audio_kbps: u32,
    pub duration_s: u32,
    pub game_device: String,
    pub mic_device: String,
}

#[derive(Default)]
pub struct WgcStats {
    pub buffer_ms: AtomicU64,
    pub source_fps: AtomicU32,
    pub recoveries: AtomicU32,
}

pub fn run_wgc_ring_test(
    arm_seconds: u64,
    clip_duration_s: u32,
    audio_cfg: audio::AudioCaptureConfig,
    audio_err: Arc<Mutex<Option<String>>>,
    log_fn: &dyn Fn(&str),
) -> Result<(), String> {
    unsafe {
        let _ = RoInitialize(RO_INIT_MULTITHREADED);
    }
    let out_w: u32 = 1280;
    let out_h: u32 = 720;
    let fps: u32 = 60;
    let bitrate_kbps: i32 = 4800;

    let ram_start = process_ram_mb();
    log_fn(&format!(
        "WGC RING test iniciado: arm={}s clip_duration={}s RAM_start={:.1} MB",
        arm_seconds, clip_duration_s, ram_start
    ));

    let (d3d_dev, d3d_ctx) = create_nvidia_d3d11()?;
    let dxgi_dev: IDXGIDevice = d3d_dev.cast().map_err(|e| format!("cast IDXGIDevice: {e}"))?;
    let winrt_dev: IDirect3DDevice = unsafe {
        CreateDirect3D11DeviceFromDXGIDevice(&dxgi_dev)
            .map_err(|e| format!("CreateDirect3D11DeviceFromDXGIDevice: {e}"))?
            .cast()
            .map_err(|e| format!("cast IDirect3DDevice: {e}"))?
    };

    let hmon = unsafe { MonitorFromPoint(POINT { x: 0, y: 0 }, MONITOR_DEFAULTTOPRIMARY) };
    let interop = windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>()
        .map_err(|e| format!("IGraphicsCaptureItemInterop: {e}"))?;
    let item: GraphicsCaptureItem = unsafe {
        interop
            .CreateForMonitor(hmon)
            .map_err(|e| format!("CreateForMonitor: {e}"))?
    };
    let sz = item.Size().map_err(|e| format!("item.Size: {e}"))?;
    let pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
        &winrt_dev,
        DirectXPixelFormat::B8G8R8A8UIntNormalized,
        2,
        sz,
    )
    .map_err(|e| format!("CreateFreeThreaded: {e}"))?;
    let session = pool.CreateCaptureSession(&item).map_err(|e| format!("CreateCaptureSession: {e}"))?;
    let _ = session.SetIsBorderRequired(false);
    session.StartCapture().map_err(|e| format!("StartCapture: {e}"))?;

    let comp = GpuCompositor::new(&d3d_dev, out_w, out_h)?;
    let ring = Arc::new(Mutex::new(WgcRingState::new(clip_duration_s)));
    let ring_ptr = Arc::as_ptr(&ring) as *mut c_void;

    let mut err_buf = [0i8; 512];
    let enc = unsafe {
        studio_enc_open_mem(
            d3d_dev.as_raw(),
            out_w as c_int,
            out_h as c_int,
            fps as c_int,
            bitrate_kbps,
            128,
            on_ring_packet,
            ring_ptr,
            err_buf.as_mut_ptr(),
            err_buf.len() as c_int,
        )
    };
    if enc.is_null() {
        let msg = unsafe { CStr::from_ptr(err_buf.as_ptr()) }.to_string_lossy().to_string();
        return Err(msg);
    }

    let mut direct_audio = audio::DirectAudioHandle::start(audio_cfg, audio_err);
    let start = Instant::now();
    let mut frame_idx: u64 = 0;
    let mut audio_samples_sent: u64 = 0;
    let mut audio_chunk = vec![0.0f32; 1024 * 2];
    let mut last_tex: Option<ID3D11Texture2D> = None;
    let mut srv_cache: HashMap<(usize, usize, u32, u32), ID3D11ShaderResourceView> = HashMap::new();
    let mut last_cache_res: (usize, u32, u32) = (0, 0, 0);
    let mut saved_clip_1 = false;
    let clip1_at = Duration::from_secs(arm_seconds);
    let clip2_at = Duration::from_secs(arm_seconds + 5);

    loop {
        let elapsed = start.elapsed();
        if !saved_clip_1 && elapsed >= clip1_at {
            let out1 = r"C:\Users\joshu\Videos\AudioHD_Clips\wgc_ring_clip1.mp4";
            let (pkts, _) = save_ring_to_mp4(enc, &ring, clip_duration_s, out1)?;
            let bytes = shrink_clip_if_needed(clip_duration_s, out1, log_fn);
            let rbytes = ring.lock().map(|g| g.total_bytes).unwrap_or(0);
            log_fn(&format!(
                "WGC RING clip1 guardado: {} pkts={} file={} bytes ({:.2} MB) ring_ram={:.2} MB proc_ram={:.1} MB",
                out1, pkts, bytes, bytes as f64 / (1024.0 * 1024.0), rbytes as f64 / (1024.0 * 1024.0), process_ram_mb()
            ));
            saved_clip_1 = true;
        }
        if saved_clip_1 && elapsed >= clip2_at {
            let out2 = r"C:\Users\joshu\Videos\AudioHD_Clips\wgc_ring_clip2.mp4";
            let (pkts, _) = save_ring_to_mp4(enc, &ring, clip_duration_s, out2)?;
            let bytes = shrink_clip_if_needed(clip_duration_s, out2, log_fn);
            let rbytes = ring.lock().map(|g| g.total_bytes).unwrap_or(0);
            log_fn(&format!(
                "WGC RING clip2 guardado: {} pkts={} file={} bytes ({:.2} MB) ring_ram={:.2} MB proc_ram={:.1} MB",
                out2, pkts, bytes, bytes as f64 / (1024.0 * 1024.0), rbytes as f64 / (1024.0 * 1024.0), process_ram_mb()
            ));
            break;
        }

        let target_t = Duration::from_secs_f64(frame_idx as f64 / fps as f64);
        if elapsed < target_t {
            let rem = (target_t - elapsed).as_millis() as u64;
            std::thread::sleep(Duration::from_millis(if rem > 1 { rem - 1 } else { 1 }));
            continue;
        }

        if let Ok(f) = pool.TryGetNextFrame() {
            if let Ok(surf) = f.Surface() {
                if let Ok(acc) = surf.cast::<IDirect3DDxgiInterfaceAccess>() {
                    if let Ok(tex) = unsafe { acc.GetInterface::<ID3D11Texture2D>() } {
                        last_tex = Some(tex);
                    }
                }
            }
        }

        if let Some(ref in_tex) = last_tex {
            let mut desc = windows::Win32::Graphics::Direct3D11::D3D11_TEXTURE2D_DESC::default();
            unsafe { in_tex.GetDesc(&mut desc); }
            let dev_key = d3d_dev.as_raw() as usize;
            if last_cache_res != (dev_key, desc.Width, desc.Height) {
                srv_cache.clear();
                last_cache_res = (dev_key, desc.Width, desc.Height);
            }
            let key = (dev_key, in_tex.as_raw() as usize, desc.Width, desc.Height);
            let srv_opt = if let Some(c) = srv_cache.get(&key) {
                Some(c.clone())
            } else {
                let mut s: Option<ID3D11ShaderResourceView> = None;
                let _ = unsafe { d3d_dev.CreateShaderResourceView(in_tex, None, Some(&mut s)) };
                if let Some(ref ok_s) = s {
                    if srv_cache.len() > 8 { srv_cache.clear(); }
                    srv_cache.insert(key, ok_s.clone());
                }
                s
            };
            if let Some(in_srv) = srv_opt {
                let mut out_tex_raw: *mut c_void = std::ptr::null_mut();
                let mut out_idx: u32 = 0;
                if unsafe { studio_enc_get_frame(enc, &mut out_tex_raw, &mut out_idx) } >= 0 && !out_tex_raw.is_null() {
                    let out_tex: ID3D11Texture2D = unsafe { ID3D11Texture2D::from_raw_borrowed(&out_tex_raw).unwrap().clone() };
                    comp.begin_frame(&d3d_ctx);
                    comp.draw_quad(&d3d_ctx, Some(&in_srv), 0.0, 0.0, out_w as f32, out_h as f32, [1.0, 1.0, 1.0, 1.0]);
                    unsafe {
                        d3d_ctx.CopySubresourceRegion(&out_tex, out_idx, 0, 0, 0, &comp.canvas_tex, 0, None);
                        let _ = studio_enc_send_frame(enc, frame_idx as i64);
                    }
                    let expected_audio = (start.elapsed().as_secs_f64() * 48000.0) as u64;
                    while audio_samples_sent + 1024 <= expected_audio {
                        direct_audio.drain_mixed(&mut audio_chunk);
                        unsafe {
                            let _ = studio_enc_send_audio_f32(enc, audio_chunk.as_ptr(), 1024);
                        }
                        audio_samples_sent += 1024;
                    }
                }
            }
        }
        frame_idx += 1;
    }

    direct_audio.stop();
    unsafe { studio_enc_close(enc); }
    let _ = session.Close();
    let _ = pool.Close();
    let ram_end = process_ram_mb();
    log_fn(&format!(
        "WGC RING test finalizado: frames={} RAM_start={:.1} MB RAM_end={:.1} MB",
        frame_idx, ram_start, ram_end
    ));
    Ok(())
}

pub struct WgcSaveRequest {
    pub duration_s: u32,
    pub out_path: String,
    pub reply: std::sync::mpsc::Sender<Result<(usize, u64), String>>,
}

pub struct WgcLiveHandle {
    pub save_tx: std::sync::mpsc::Sender<WgcSaveRequest>,
    pub stop_flag: Arc<AtomicBool>,
    pub alive_flag: Arc<AtomicBool>,
    pub params: WgcParams,
    pub stats: Arc<WgcStats>,
    pub volumes: Arc<audio::LiveVolumes>,
    pub worker: Option<std::thread::JoinHandle<()>>,
}

impl WgcLiveHandle {
    pub fn start(
        params: WgcParams,
        force_fail: bool,
        force_mid_fail_s: Option<u64>,
        force_stall_s: Option<u64>,
        audio_cfg: audio::AudioCaptureConfig,
        audio_err: Arc<Mutex<Option<String>>>,
        log_fn: Arc<dyn Fn(&str) + Send + Sync>,
    ) -> Result<Self, String> {
        if force_fail {
            return Err("forced WGC failure for fallback test".to_string());
        }
        let (save_tx, save_rx) = std::sync::mpsc::channel::<WgcSaveRequest>();
        let (init_tx, init_rx) = std::sync::mpsc::channel::<Result<Arc<audio::LiveVolumes>, String>>();
        let WgcParams { width, height, fps, duration_s, .. } = params;
        let bitrate_kbps = params.video_kbps as i32;
        let audio_bitrate_kbps = params.audio_kbps as i32;
        let has_mic = !params.mic_device.trim().is_empty();
        let stop_flag = Arc::new(AtomicBool::new(false));
        let alive_flag = Arc::new(AtomicBool::new(true));
        let stats = Arc::new(WgcStats::default());

        let stop2 = Arc::clone(&stop_flag);
        let alive2 = Arc::clone(&alive_flag);
        let stats2 = Arc::clone(&stats);
        let log2 = Arc::clone(&log_fn);

        let worker = std::thread::spawn(move || {
            unsafe { let _ = RoInitialize(RO_INIT_MULTITHREADED); }
            let setup = (|| -> Result<_, String> {
                let (d3d_dev, d3d_ctx) = create_nvidia_d3d11()?;
                let dxgi_dev: IDXGIDevice = d3d_dev.cast().map_err(|e| format!("cast IDXGIDevice: {e}"))?;
                let winrt_dev: IDirect3DDevice = unsafe {
                    CreateDirect3D11DeviceFromDXGIDevice(&dxgi_dev)
                        .map_err(|e| format!("CreateDirect3D11DeviceFromDXGIDevice: {e}"))?
                        .cast()
                        .map_err(|e| format!("cast IDirect3DDevice: {e}"))?
                };
                let source = CaptureSource::open(&winrt_dev)?;
                let comp = GpuCompositor::new(&d3d_dev, width, height)?;
                let ring = Arc::new(Mutex::new(WgcRingState::new(duration_s)));
                let ring_ptr = Arc::as_ptr(&ring) as *mut c_void;
                let mut err_buf = [0i8; 512];
                let enc = unsafe {
                    studio_enc_open_mem(
                        d3d_dev.as_raw(),
                        width as c_int,
                        height as c_int,
                        fps as c_int,
                        bitrate_kbps,
                        audio_bitrate_kbps,
                        on_ring_packet,
                        ring_ptr,
                        err_buf.as_mut_ptr(),
                        err_buf.len() as c_int,
                    )
                };
                if enc.is_null() {
                    let msg = unsafe { CStr::from_ptr(err_buf.as_ptr()) }.to_string_lossy().to_string();
                    return Err(msg);
                }
                // Sin micrófono las pistas sueltas repetirían la mezcla.
                if has_mic { unsafe { let _ = studio_enc_add_tracks(enc, TRACK_KBPS as c_int); } }
                Ok((d3d_dev, d3d_ctx, winrt_dev, source, comp, ring, enc))
            })();

            let (d3d_dev, d3d_ctx, winrt_dev, mut source, comp, ring, enc) = match setup {
                Ok(v) => v,
                Err(e) => {
                    alive2.store(false, Ordering::Relaxed);
                    let _ = init_tx.send(Err(e));
                    return;
                }
            };

            let mut direct_audio = audio::DirectAudioHandle::start(audio_cfg, audio_err);
            let _ = init_tx.send(Ok(direct_audio.volumes()));
            let start = Instant::now();
            let mut stall = StallMonitor::new();
            let mut stall_pending = force_stall_s;
            let mut size_changed = false;
            let mut source_frames: u32 = 0;
            let mut stats_at = Duration::ZERO;
            let mut frame_idx: u64 = 0;
            let mut audio_samples_sent: u64 = 0;
            let mut audio_chunk = vec![0.0f32; 1024 * 2];
            let mut game_chunk = audio_chunk.clone();
            let mut mic_chunk = audio_chunk.clone();
            let mut last_tex: Option<ID3D11Texture2D> = None;
            let mut srv_cache: HashMap<usize, ID3D11ShaderResourceView> = HashMap::new();

            while !stop2.load(Ordering::Relaxed) {
                if let Some(fail_at) = force_mid_fail_s {
                    if start.elapsed().as_secs() >= fail_at {
                        log2("WGC dejo de entregar video (fallo simulado a mitad de sesion) -> vuelta automatica a ddagrab");
                        alive2.store(false, Ordering::Relaxed);
                        break;
                    }
                }
                while let Ok(req) = save_rx.try_recv() {
                    let res = save_ring_to_mp4(enc, &ring, req.duration_s, &req.out_path);
                    let _ = req.reply.send(res);
                }

                let target_t = Duration::from_secs_f64(frame_idx as f64 / fps as f64);
                let elapsed = start.elapsed();
                if elapsed < target_t {
                    let rem = (target_t - elapsed).as_millis() as u64;
                    std::thread::sleep(Duration::from_millis(if rem > 1 { rem - 1 } else { 1 }));
                    continue;
                }

                if stall_pending.is_some_and(|s| elapsed.as_secs() >= s) {
                    stall_pending = None;
                    log2("WGC: congelamiento simulado");
                    source.close();
                }

                if let Ok(f) = source.pool.TryGetNextFrame() {
                    if let Ok(cs) = f.ContentSize() {
                        size_changed = cs.Width > 0 && cs.Height > 0
                            && (cs.Width != source.size.Width || cs.Height != source.size.Height);
                    }
                    if let Ok(surf) = f.Surface() {
                        if let Ok(acc) = surf.cast::<IDirect3DDxgiInterfaceAccess>() {
                            if let Ok(tex) = unsafe { acc.GetInterface::<ID3D11Texture2D>() } {
                                last_tex = Some(tex);
                                source_frames += 1;
                                stall.on_frame(elapsed);
                            }
                        }
                    }
                }

                let action = stall.check(elapsed);
                if action == StallAction::GiveUp {
                    log2("WGC no recupera la imagen -> vuelta automatica a ddagrab");
                    alive2.store(false, Ordering::Relaxed);
                    break;
                }
                if size_changed || action == StallAction::Reopen {
                    // Se conservan el codificador y el anillo: solo se renueva la fuente de imagen.
                    let was_active = stall.frames_since_open > 5;
                    source.close();
                    match CaptureSource::open(&winrt_dev) {
                        Ok(s) => {
                            if size_changed || was_active || stall.frames_since_open == 0 {
                                stats2.recoveries.fetch_add(1, Ordering::Relaxed);
                                log2(&format!("WGC: captura reabierta ({}x{})", s.size.Width, s.size.Height));
                            }
                            source = s;
                            srv_cache.clear();
                        }
                        Err(e) => log2(&format!("WGC: no se pudo reabrir la captura: {e}")),
                    }
                    stall.on_reopen(elapsed);
                    size_changed = false;
                }

                if elapsed.saturating_sub(stats_at) >= Duration::from_secs(1) {
                    let secs = (elapsed - stats_at).as_secs_f64();
                    stats2.source_fps.store((source_frames as f64 / secs).round() as u32, Ordering::Relaxed);
                    source_frames = 0;
                    stats_at = elapsed;
                    if let Ok(g) = ring.lock() {
                        let span = match (g.packets.front(), g.packets.back()) {
                            (Some(a), Some(b)) => (b.pts_us - a.pts_us).max(0) as u64 / 1000,
                            _ => 0,
                        };
                        stats2.buffer_ms.store(span.min(duration_s as u64 * 1000), Ordering::Relaxed);
                    }
                }

                if let Some(ref in_tex) = last_tex {
                    let key = in_tex.as_raw() as usize;
                    let srv_opt = if let Some(c) = srv_cache.get(&key) {
                        Some(c.clone())
                    } else {
                        let mut s: Option<ID3D11ShaderResourceView> = None;
                        let _ = unsafe { d3d_dev.CreateShaderResourceView(in_tex, None, Some(&mut s)) };
                        if let Some(ref ok_s) = s {
                            if srv_cache.len() > 8 { srv_cache.clear(); }
                            srv_cache.insert(key, ok_s.clone());
                        }
                        s
                    };
                    if let Some(in_srv) = srv_opt {
                        let mut out_tex_raw: *mut c_void = std::ptr::null_mut();
                        let mut out_idx: u32 = 0;
                        if unsafe { studio_enc_get_frame(enc, &mut out_tex_raw, &mut out_idx) } >= 0 && !out_tex_raw.is_null() {
                            let out_tex: ID3D11Texture2D = unsafe { ID3D11Texture2D::from_raw_borrowed(&out_tex_raw).unwrap().clone() };
                            comp.begin_frame(&d3d_ctx);
                            comp.draw_quad(&d3d_ctx, Some(&in_srv), 0.0, 0.0, width as f32, height as f32, [1.0, 1.0, 1.0, 1.0]);
                            unsafe {
                                d3d_ctx.CopySubresourceRegion(&out_tex, out_idx, 0, 0, 0, &comp.canvas_tex, 0, None);
                                let _ = studio_enc_send_frame(enc, frame_idx as i64);
                            }
                            let expected_audio = (start.elapsed().as_secs_f64() * 48000.0) as u64;
                            while audio_samples_sent + 1024 <= expected_audio {
                                direct_audio.drain_tracks(&mut audio_chunk, &mut game_chunk, &mut mic_chunk);
                                unsafe {
                                    let _ = studio_enc_send_audio_f32(enc, audio_chunk.as_ptr(), 1024);
                                    if has_mic {
                                        let _ = studio_enc_send_track_f32(enc, 0, game_chunk.as_ptr(), 1024);
                                        let _ = studio_enc_send_track_f32(enc, 1, mic_chunk.as_ptr(), 1024);
                                    }
                                }
                                audio_samples_sent += 1024;
                            }
                        }
                    }
                }
                frame_idx += 1;
            }

            direct_audio.stop();
            unsafe { studio_enc_close(enc); }
            source.close();
            alive2.store(false, Ordering::Relaxed);
        });

        match init_rx.recv_timeout(Duration::from_secs(5)) {
            Ok(Ok(volumes)) => Ok(Self {
                save_tx,
                stop_flag,
                alive_flag,
                params,
                stats,
                volumes,
                worker: Some(worker),
            }),
            Ok(Err(e)) => {
                stop_flag.store(true, Ordering::Relaxed);
                let _ = worker.join();
                Err(e)
            }
            Err(_) => {
                stop_flag.store(true, Ordering::Relaxed);
                Err("WGC init timeout".to_string())
            }
        }
    }

    pub fn stop(&mut self) {
        self.stop_flag.store(true, Ordering::Relaxed);
        if let Some(w) = self.worker.take() {
            let _ = w.join();
        }
    }
}

/// Guarda el clip. Recibe solo el canal para no retener el candado de WgcLiveHandle mientras recodifica.
pub fn save_clip(
    save_tx: &std::sync::mpsc::Sender<WgcSaveRequest>,
    duration_s: u32,
    out_path: String,
    limit_size: bool,
    log_fn: &dyn Fn(&str),
) -> Result<u64, String> {
    let (reply_tx, reply_rx) = std::sync::mpsc::channel();
    save_tx
        .send(WgcSaveRequest { duration_s, out_path: out_path.clone(), reply: reply_tx })
        .map_err(|_| "WGC worker not running".to_string())?;
    reply_rx
        .recv_timeout(Duration::from_secs(30))
        .map_err(|_| "WGC save_clip timeout".to_string())??;
    if limit_size {
        return Ok(shrink_clip_if_needed(duration_s, &out_path, log_fn));
    }
    Ok(std::fs::metadata(&out_path).map(|m| m.len()).unwrap_or(0))
}

pub fn create_nvidia_d3d11() -> Result<(ID3D11Device, ID3D11DeviceContext), String> {
    unsafe {
        let factory: IDXGIFactory1 = CreateDXGIFactory1().map_err(|e| format!("DXGIFactory1: {e}"))?;
        let mut chosen: Option<IDXGIAdapter1> = None;
        let mut i = 0u32;
        while let Ok(adapter) = factory.EnumAdapters1(i) {
            if let Ok(desc) = adapter.GetDesc1() {
                if desc.VendorId == 0x10DE {
                    chosen = Some(adapter);
                    break;
                }
            }
            i += 1;
        }
        let adapter = chosen.ok_or_else(|| "No NVIDIA DXGI adapter found".to_string())?;
        let mut dev: Option<ID3D11Device> = None;
        let mut ctx: Option<ID3D11DeviceContext> = None;
        D3D11CreateDevice(
            &adapter,
            D3D_DRIVER_TYPE_UNKNOWN,
            None,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            None,
            D3D11_SDK_VERSION,
            Some(&mut dev),
            None,
            Some(&mut ctx),
        )
        .map_err(|e| format!("D3D11CreateDevice: {e}"))?;
        Ok((dev.unwrap(), ctx.unwrap()))
    }
}

pub fn run_wgc_smoke(
    running: Arc<AtomicBool>,
    armed: Arc<AtomicBool>,
    fps: u32,
    audio_cfg: audio::AudioCaptureConfig,
    audio_err: Arc<Mutex<Option<String>>>,
    _peaks: Arc<Mutex<audio::AudioPeakLevels>>,
    log_fn: &dyn Fn(&str),
) -> Result<(), String> {
    unsafe {
        let _ = RoInitialize(RO_INIT_MULTITHREADED);
    }
    let out_w: u32 = 1280;
    let out_h: u32 = 720;
    let fps: u32 = fps.clamp(15, 60);
    let bitrate_kbps: i32 = 4800;
    let out_path = r"C:\Users\joshu\Videos\AudioHD_Clips\wgc_test_720p60.mp4";

    let (d3d_dev, d3d_ctx) = create_nvidia_d3d11()?;
    let dxgi_dev: IDXGIDevice = d3d_dev.cast().map_err(|e| format!("cast IDXGIDevice: {e}"))?;
    let winrt_dev: IDirect3DDevice = unsafe {
        CreateDirect3D11DeviceFromDXGIDevice(&dxgi_dev)
            .map_err(|e| format!("CreateDirect3D11DeviceFromDXGIDevice: {e}"))?
            .cast()
            .map_err(|e| format!("cast IDirect3DDevice: {e}"))?
    };

    let hmon = unsafe { MonitorFromPoint(POINT { x: 0, y: 0 }, MONITOR_DEFAULTTOPRIMARY) };
    let interop = windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>()
        .map_err(|e| format!("IGraphicsCaptureItemInterop: {e}"))?;
    let item: GraphicsCaptureItem = unsafe {
        interop
            .CreateForMonitor(hmon)
            .map_err(|e| format!("CreateForMonitor: {e}"))?
    };
    let sz = item.Size().map_err(|e| format!("item.Size: {e}"))?;
    let pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
        &winrt_dev,
        DirectXPixelFormat::B8G8R8A8UIntNormalized,
        2,
        sz,
    )
    .map_err(|e| format!("CreateFreeThreaded: {e}"))?;
    let session = pool.CreateCaptureSession(&item).map_err(|e| format!("CreateCaptureSession: {e}"))?;
    let _ = session.SetIsBorderRequired(false);
    session.StartCapture().map_err(|e| format!("StartCapture: {e}"))?;

    let comp = GpuCompositor::new(&d3d_dev, out_w, out_h)?;
    let c_out = CString::new(out_path).map_err(|_| "Invalid out_path".to_string())?;
    let mut err_buf = [0i8; 512];
    let enc = unsafe {
        studio_enc_open(
            d3d_dev.as_raw(),
            c_out.as_ptr(),
            out_w as c_int,
            out_h as c_int,
            fps as c_int,
            bitrate_kbps,
            err_buf.as_mut_ptr(),
            err_buf.len() as c_int,
        )
    };
    if enc.is_null() {
        let msg = unsafe { CStr::from_ptr(err_buf.as_ptr()) }.to_string_lossy().to_string();
        return Err(msg);
    }

    log_fn(&format!(
        "WGC+GPU iniciado: {}x{} -> {}x{} @{}fps {}kbps (p1/ll) -> {}",
        sz.Width, sz.Height, out_w, out_h, fps, bitrate_kbps, out_path
    ));

    let mut direct_audio = audio::DirectAudioHandle::start(audio_cfg, audio_err);
    let start = Instant::now();
    let mut frame_idx: u64 = 0;
    let mut audio_samples_sent: u64 = 0;
    let mut audio_chunk = vec![0.0f32; 1024 * 2];
    let mut last_tex: Option<ID3D11Texture2D> = None;
    let mut srv_cache: HashMap<(usize, usize, u32, u32), ID3D11ShaderResourceView> = HashMap::new();
    let mut last_cache_res: (usize, u32, u32) = (0, 0, 0);

    while running.load(Ordering::Relaxed) && armed.load(Ordering::Relaxed) {
        let target_t = Duration::from_secs_f64(frame_idx as f64 / fps as f64);
        let now = start.elapsed();
        if now < target_t {
            let rem = (target_t - now).as_millis() as u64;
            std::thread::sleep(Duration::from_millis(if rem > 1 { rem - 1 } else { 1 }));
            continue;
        }

        if let Ok(f) = pool.TryGetNextFrame() {
            if let Ok(surf) = f.Surface() {
                if let Ok(acc) = surf.cast::<IDirect3DDxgiInterfaceAccess>() {
                    if let Ok(tex) = unsafe { acc.GetInterface::<ID3D11Texture2D>() } {
                        last_tex = Some(tex);
                    }
                }
            }
        }

        if let Some(ref in_tex) = last_tex {
            let mut desc = windows::Win32::Graphics::Direct3D11::D3D11_TEXTURE2D_DESC::default();
            unsafe { in_tex.GetDesc(&mut desc); }
            let dev_key = d3d_dev.as_raw() as usize;
            if last_cache_res != (dev_key, desc.Width, desc.Height) {
                srv_cache.clear();
                last_cache_res = (dev_key, desc.Width, desc.Height);
            }
            let key = (dev_key, in_tex.as_raw() as usize, desc.Width, desc.Height);
            let srv_opt = if let Some(c) = srv_cache.get(&key) {
                Some(c.clone())
            } else {
                let mut s: Option<ID3D11ShaderResourceView> = None;
                let _ = unsafe { d3d_dev.CreateShaderResourceView(in_tex, None, Some(&mut s)) };
                if let Some(ref ok_s) = s {
                    if srv_cache.len() > 8 { srv_cache.clear(); }
                    srv_cache.insert(key, ok_s.clone());
                }
                s
            };
            if let Some(in_srv) = srv_opt {
                let mut out_tex_raw: *mut c_void = std::ptr::null_mut();
                let mut out_idx: u32 = 0;
                if unsafe { studio_enc_get_frame(enc, &mut out_tex_raw, &mut out_idx) } >= 0 && !out_tex_raw.is_null() {
                    let out_tex: ID3D11Texture2D = unsafe { ID3D11Texture2D::from_raw_borrowed(&out_tex_raw).unwrap().clone() };
                    comp.begin_frame(&d3d_ctx);
                    comp.draw_quad(&d3d_ctx, Some(&in_srv), 0.0, 0.0, out_w as f32, out_h as f32, [1.0, 1.0, 1.0, 1.0]);
                    unsafe {
                        d3d_ctx.CopySubresourceRegion(&out_tex, out_idx, 0, 0, 0, &comp.canvas_tex, 0, None);
                        let _ = studio_enc_send_frame(enc, frame_idx as i64);
                    }
                    let expected_audio = (start.elapsed().as_secs_f64() * 48000.0) as u64;
                    while audio_samples_sent + 1024 <= expected_audio {
                        direct_audio.drain_mixed(&mut audio_chunk);
                        unsafe {
                            let _ = studio_enc_send_audio_f32(enc, audio_chunk.as_ptr(), 1024);
                        }
                        audio_samples_sent += 1024;
                    }
                }
            }
        }
        frame_idx += 1;
    }

    direct_audio.stop();
    unsafe { studio_enc_close(enc); }
    let _ = session.Close();
    let _ = pool.Close();
    log_fn(&format!("WGC+GPU detenido: frames={frame_idx} out={out_path}"));
    Ok(())
}
