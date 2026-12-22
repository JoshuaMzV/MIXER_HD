#![windows_subsystem = "windows"]

mod compositor;
mod scenes;
mod window_cap;

use std::collections::HashMap;
use std::ffi::{c_char, c_int, c_void, CStr, CString};
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::PathBuf;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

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
    fn studio_enc_get_frame(s: *mut c_void, out_tex: *mut *mut c_void, out_idx: *mut u32) -> c_int;
    fn studio_enc_send_frame(s: *mut c_void, pts: i64) -> c_int;
    fn studio_enc_close(s: *mut c_void);
}

use windows::core::Interface;
use windows::Graphics::Capture::{Direct3D11CaptureFramePool, GraphicsCaptureItem};
use windows::Graphics::DirectX::DirectXPixelFormat;
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Win32::Foundation::{FILETIME, POINT};
use windows::Win32::Graphics::Direct3D::D3D_DRIVER_TYPE_UNKNOWN;
use windows::Win32::Graphics::Direct3D11::{
    D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext, ID3D11Texture2D,
    ID3D11VideoContext, ID3D11VideoDevice, ID3D11VideoProcessor,
    ID3D11VideoProcessorEnumerator, ID3D11VideoProcessorInputView,
    ID3D11VideoProcessorOutputView, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_SDK_VERSION,
    D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE, D3D11_VIDEO_PROCESSOR_CONTENT_DESC,
    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC, D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC,
    D3D11_VIDEO_PROCESSOR_STREAM, D3D11_VIDEO_USAGE_OPTIMAL_SPEED,
    D3D11_VPIV_DIMENSION_TEXTURE2D, D3D11_VPOV_DIMENSION_TEXTURE2D,
};
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory1, IDXGIAdapter1, IDXGIDevice, IDXGIFactory1,
};
use windows::Win32::Graphics::Gdi::{MonitorFromPoint, MONITOR_DEFAULTTOPRIMARY};
use windows::Win32::System::ProcessStatus::{GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
use windows::Win32::System::Threading::{GetCurrentProcess, GetProcessTimes};
use windows::Win32::System::WinRT::{
    Direct3D11::{CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess},
    Graphics::Capture::IGraphicsCaptureItemInterop,
    RoInitialize, RO_INIT_MULTITHREADED,
};

fn log_studio(msg: &str) {
    let dir = std::env::var("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|_| PathBuf::from("."))
        .join("AudioHD");
    let _ = fs::create_dir_all(&dir);
    if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(dir.join("studio.log")) {
        let ts = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
        let _ = writeln!(f, "[{ts}] {msg}");
    }
}

fn get_ram_mb() -> f64 {
    unsafe {
        let mut pmc = PROCESS_MEMORY_COUNTERS::default();
        if GetProcessMemoryInfo(
            GetCurrentProcess(),
            &mut pmc,
            std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32,
        )
        .is_ok()
        {
            pmc.WorkingSetSize as f64 / (1024.0 * 1024.0)
        } else {
            0.0
        }
    }
}

fn filetime_to_u64(ft: FILETIME) -> u64 {
    ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)
}

fn get_process_cpu_time_100ns() -> u64 {
    unsafe {
        let mut c = FILETIME::default();
        let mut e = FILETIME::default();
        let mut k = FILETIME::default();
        let mut u = FILETIME::default();
        if GetProcessTimes(GetCurrentProcess(), &mut c, &mut e, &mut k, &mut u).is_ok() {
            filetime_to_u64(k) + filetime_to_u64(u)
        } else {
            0
        }
    }
}

fn create_nvidia_d3d11_device() -> Result<(ID3D11Device, ID3D11DeviceContext), String> {
    unsafe {
        let factory: IDXGIFactory1 = CreateDXGIFactory1().map_err(|e| format!("DXGIFactory1: {e}"))?;
        let mut chosen: Option<IDXGIAdapter1> = None;
        let mut i = 0u32;
        while let Ok(adapter) = factory.EnumAdapters1(i) {
            if let Ok(desc) = adapter.GetDesc1() {
                if desc.VendorId == 0x10DE {
                    let name = String::from_utf16_lossy(&desc.Description);
                    log_studio(&format!("Adaptador NVIDIA elegido (VendorId=0x10DE): {}", name.trim_end_matches('\0')));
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
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | windows::Win32::Graphics::Direct3D11::D3D11_CREATE_DEVICE_FLAG(0x800),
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

fn main() {
    std::panic::set_hook(Box::new(|info| {
        log_studio(&format!("PANIC: {info}"));
    }));

    let args: Vec<String> = std::env::args().collect();
    let mut bench_secs: u64 = 10;
    let mut out_path = String::from("test.mp4");
    let mut out_h: u32 = 1080;
    let mut fps: u32 = 60;
    let mut s1_test_secs: Option<u64> = None;
    let mut out_dir = String::from(r"C:\Users\joshu\Videos\AudioHD_Tests");
    let mut target_window = String::from("Terraria.exe");

    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "--window" => {
                if let Some(v) = args.get(i + 1) {
                    target_window = v.clone();
                    i += 1;
                }
            }
            "--s1-test" => {
                if let Some(v) = args.get(i + 1).and_then(|s| s.parse::<u64>().ok()) {
                    s1_test_secs = Some(v);
                    i += 1;
                }
            }
            "--out-dir" => {
                if let Some(v) = args.get(i + 1) {
                    out_dir = v.clone();
                    i += 1;
                }
            }
            "--bench" => {
                if let Some(v) = args.get(i + 1).and_then(|s| s.parse::<u64>().ok()) {
                    bench_secs = v;
                    i += 1;
                }
            }
            "--out" => {
                if let Some(v) = args.get(i + 1) {
                    out_path = v.clone();
                    i += 1;
                }
            }
            "--res" => {
                if let Some(v) = args.get(i + 1).and_then(|s| s.parse::<u32>().ok()) {
                    out_h = if v == 720 { 720 } else { 1080 };
                    i += 1;
                }
            }
            "--fps" => {
                if let Some(v) = args.get(i + 1).and_then(|s| s.parse::<u32>().ok()) {
                    fps = v.clamp(15, 120);
                    i += 1;
                }
            }
            _ => {}
        }
        i += 1;
    }
    let out_w: u32 = if out_h == 720 { 1280 } else { 1920 };
    if let Some(s1_secs) = s1_test_secs {
        let _ = fs::create_dir_all(&out_dir);
        let p = PathBuf::from(&out_dir).join("s1_test.mp4");
        out_path = p.to_string_lossy().to_string();
        bench_secs = s1_secs;
    }

    if s1_test_secs.is_none() && !args.iter().any(|a| a == "--bench") {
        run_pipe_server();
        return;
    }

    if let Err(e) = run_bench(bench_secs, &out_path, out_w, out_h, fps, &target_window) {
        log_studio(&format!("FATAL: {e}"));
        std::process::exit(1);
    }
}

fn run_bench(secs: u64, out_path: &str, out_w: u32, out_h: u32, fps: u32, target_window: &str) -> Result<(), String> {
    unsafe {
        let _ = RoInitialize(RO_INIT_MULTITHREADED);
    }
    let (d3d_dev, _d3d_ctx) = create_nvidia_d3d11_device()?;
    let dxgi_dev: IDXGIDevice = d3d_dev.cast().map_err(|e| format!("cast IDXGIDevice: {e}"))?;
    let winrt_dev: IDirect3DDevice = unsafe {
        CreateDirect3D11DeviceFromDXGIDevice(&dxgi_dev)
            .map_err(|e| format!("CreateDirect3D11DeviceFromDXGIDevice: {e}"))?
            .cast()
            .map_err(|e| format!("cast IDirect3DDevice: {e}"))?
    };

    // WGC primary monitor
    let hmon = unsafe { MonitorFromPoint(POINT { x: 0, y: 0 }, MONITOR_DEFAULTTOPRIMARY) };
    let interop = windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>()
        .map_err(|e| format!("IGraphicsCaptureItemInterop: {e}"))?;
    let item: GraphicsCaptureItem = unsafe {
        interop
            .CreateForMonitor(hmon)
            .map_err(|e| format!("CreateForMonitor: {e}"))?
    };
    let item_size = item.Size().map_err(|e| format!("item.Size: {e}"))?;
    let src_w = item_size.Width as u32;
    let src_h = item_size.Height as u32;

    let frame_pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
        &winrt_dev,
        DirectXPixelFormat::B8G8R8A8UIntNormalized,
        2,
        item_size,
    )
    .map_err(|e| format!("CreateFreeThreaded: {e}"))?;
    let session = frame_pool
        .CreateCaptureSession(&item)
        .map_err(|e| format!("CreateCaptureSession: {e}"))?;
    session.StartCapture().map_err(|e| format!("StartCapture: {e}"))?;

    // D3D11 VideoProcessor (BGRA -> NV12)
    let video_dev: ID3D11VideoDevice = d3d_dev.cast().map_err(|e| format!("ID3D11VideoDevice: {e}"))?;
    let video_ctx: ID3D11VideoContext = _d3d_ctx.cast().map_err(|e| format!("ID3D11VideoContext: {e}"))?;
    let content_desc = D3D11_VIDEO_PROCESSOR_CONTENT_DESC {
        InputFrameFormat: D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
        InputWidth: src_w,
        InputHeight: src_h,
        OutputWidth: out_w,
        OutputHeight: out_h,
        Usage: D3D11_VIDEO_USAGE_OPTIMAL_SPEED,
        ..Default::default()
    };
    let vp_enum: ID3D11VideoProcessorEnumerator = unsafe {
        video_dev
            .CreateVideoProcessorEnumerator(&content_desc)
            .map_err(|e| format!("CreateVideoProcessorEnumerator: {e}"))?
    };
    let vp: ID3D11VideoProcessor = unsafe {
        video_dev
            .CreateVideoProcessor(&vp_enum, 0)
            .map_err(|e| format!("CreateVideoProcessor: {e}"))?
    };

    let c_out = CString::new(out_path).map_err(|_| "Invalid out_path".to_string())?;
    let mut err_buf = [0i8; 512];
    let enc = unsafe {
        studio_enc_open(
            d3d_dev.as_raw(),
            c_out.as_ptr(),
            out_w as c_int,
            out_h as c_int,
            fps as c_int,
            12000,
            err_buf.as_mut_ptr(),
            err_buf.len() as c_int,
        )
    };
    if enc.is_null() {
        let msg = unsafe { CStr::from_ptr(err_buf.as_ptr()) }.to_string_lossy().to_string();
        return Err(msg);
    }
    let comp = compositor::GpuCompositor::new(&d3d_dev, out_w, out_h)?;
    let mut gpu_timer = compositor::GpuTimer::new(&d3d_dev)?;
    let mut comp_gpu_ms: Vec<f64> = Vec::with_capacity(300);
    let mut win_cap = window_cap::WindowCapture::new(target_window.to_string());
    let mut prev_scene_b = false;
    log_studio(&format!(
        "Studio S1.1 iniciado: {src_w}x{src_h} -> {out_w}x{out_h} @{fps}fps path=compositor out={out_path} secs={secs}"
    ));

    // QPC bench loop (5s telemetry)
    let start = Instant::now();
    let mut last_log = Instant::now();
    let mut last_cpu = get_process_cpu_time_100ns();
    let mut last_tex: Option<ID3D11Texture2D> = None;
    let mut ov_cache: HashMap<u32, ID3D11VideoProcessorOutputView> = HashMap::new();
    // Intento B: textura NV12 propia con D3D11_BIND_RENDER_TARGET para VideoProcessorBlt + CopySubresourceRegion GPU->GPU
    let nv12_desc = windows::Win32::Graphics::Direct3D11::D3D11_TEXTURE2D_DESC {
        Width: out_w,
        Height: out_h,
        MipLevels: 1,
        ArraySize: 1,
        Format: windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_NV12,
        SampleDesc: windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Usage: windows::Win32::Graphics::Direct3D11::D3D11_USAGE_DEFAULT,
        BindFlags: windows::Win32::Graphics::Direct3D11::D3D11_BIND_RENDER_TARGET.0 as u32,
        CPUAccessFlags: 0,
        MiscFlags: 0,
    };
    let mut nv12_rt_opt: Option<ID3D11Texture2D> = None;
    unsafe { d3d_dev.CreateTexture2D(&nv12_desc, None, Some(&mut nv12_rt_opt)) }
        .map_err(|e| format!("CreateTexture2D NV12: {e}"))?;
    let nv12_rt_tex = nv12_rt_opt.unwrap();
    let mut nv12_ov_opt: Option<ID3D11VideoProcessorOutputView> = None;
    let mut ov_desc = D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC {
        ViewDimension: D3D11_VPOV_DIMENSION_TEXTURE2D,
        ..Default::default()
    };
    ov_desc.Anonymous.Texture2D.MipSlice = 0;
    unsafe { video_dev.CreateVideoProcessorOutputView(&nv12_rt_tex, &vp_enum, &ov_desc, Some(&mut nv12_ov_opt)) }
        .map_err(|e| format!("CreateVideoProcessorOutputView NV12: {e}"))?;
    let nv12_ov = nv12_ov_opt.unwrap();
    let mut frame_idx: u64 = 0;
    let mut dropped: u64 = 0;
    let mut comp_times_ms: Vec<f64> = Vec::with_capacity(300);
    let mut enc_times_ms: Vec<f64> = Vec::with_capacity(300);
    let mut layers_drawn: u32 = 0;

    // Capa 2: logo con transparencia en RGBA (#FF7A1A) -> create_rgba_srv convierte a BGRA premultiplicado
    let mut logo_px = vec![0u8; 64 * 64 * 4];
    for y in 0..64u32 {
        for x in 0..64u32 {
            let dx = x as f32 - 31.5;
            let dy = y as f32 - 31.5;
            let r = (dx * dx + dy * dy).sqrt();
            let idx = ((y * 64 + x) * 4) as usize;
            if r <= 28.0 {
                // Naranja #FF7A1A en RGBA
                logo_px[idx] = 0xFF;
                logo_px[idx + 1] = 0x7A;
                logo_px[idx + 2] = 0x1A;
                logo_px[idx + 3] = 230;
            }
        }
    }
    let logo_srv = compositor::GpuCompositor::create_rgba_srv(&d3d_dev, 64, 64, &logo_px)?;
    // Capa 3: texto Direct2D + DirectWrite ("Audio HD S1")
    let bar_srv = compositor::GpuCompositor::create_text_srv(&d3d_dev, 320, 44, "Audio HD S1", 22.0)?;

    while start.elapsed() < Duration::from_secs(secs) {
        let target_t = Duration::from_secs_f64(frame_idx as f64 / fps as f64);
        let now = start.elapsed();
        if now < target_t {
            let rem = (target_t - now).as_millis() as u64;
            if rem > 1 {
                std::thread::sleep(Duration::from_millis(rem - 1));
            } else {
                std::thread::sleep(Duration::from_millis(1));
            }
            continue;
        }

        if let Ok(frame) = frame_pool.TryGetNextFrame() {
            if let Ok(surf) = frame.Surface() {
                if let Ok(access) = surf.cast::<IDirect3DDxgiInterfaceAccess>() {
                    if let Ok(tex) = unsafe { access.GetInterface::<ID3D11Texture2D>() } {
                        last_tex = Some(tex);
                    }
                }
            }
        }

        if let Some(ref in_tex) = last_tex {
            let t0 = Instant::now();
            let mut out_tex_raw: *mut c_void = std::ptr::null_mut();
            let mut out_idx: u32 = 0;
            let rc = unsafe { studio_enc_get_frame(enc, &mut out_tex_raw, &mut out_idx) };
            if rc < 0 || out_tex_raw.is_null() {
                dropped += 1;
            } else {
                let out_tex: ID3D11Texture2D = unsafe { ID3D11Texture2D::from_raw_borrowed(&out_tex_raw).unwrap().clone() };
                if let Ok(in_srv) = unsafe {
                    let mut srv_opt: Option<windows::Win32::Graphics::Direct3D11::ID3D11ShaderResourceView> = None;
                    let _ = d3d_dev.CreateShaderResourceView(in_tex, None, Some(&mut srv_opt));
                    srv_opt.ok_or(())
                } {
                    let tc0 = Instant::now();
                    gpu_timer.begin(&_d3d_ctx);
                    comp.begin_frame(&_d3d_ctx);
                    let elapsed_s = start.elapsed().as_secs_f64();
                    let block = (elapsed_s / 10.0) as u64;
                    let in_scene_b = (block % 2) == 1;
                    if in_scene_b != prev_scene_b {
                        let mode = if (block % 2) == 1 { "fade" } else { "cut" };
                        log_studio(&format!("scene -> {} ({mode})", if in_scene_b { "B" } else { "A" }));
                        prev_scene_b = in_scene_b;
                    }
                    let block_t = elapsed_s - (block as f64 * 10.0);
                    let fade_alpha = if block > 0 && (block % 2 == 1) && block_t < 0.3 {
                        (block_t / 0.3) as f32
                    } else {
                        1.0
                    };
                    if !in_scene_b {
                        comp.draw_quad(&_d3d_ctx, Some(&in_srv), 0.0, 0.0, out_w as f32, out_h as f32, [1.0, 1.0, 1.0, 1.0]);
                        comp.draw_quad(&_d3d_ctx, Some(&logo_srv), 24.0, 24.0, 64.0, 64.0, [1.0, 1.0, 1.0, 1.0]);
                        comp.draw_quad(&_d3d_ctx, Some(&bar_srv), 100.0, 34.0, 320.0, 44.0, [1.0, 1.0, 1.0, 1.0]);
                        layers_drawn = 3;
                    } else {
                        // Escena B: fondo sólido + ventana capturada por proceso (transparente si minimizada/cerrada)
                        comp.draw_quad(&_d3d_ctx, None, 0.0, 0.0, out_w as f32, out_h as f32, [0.08, 0.09, 0.12, 1.0]);
                        if let Some(wtex) = win_cap.poll_texture(&winrt_dev, &|m| log_studio(m)) {
                            let mut wsrv_opt: Option<windows::Win32::Graphics::Direct3D11::ID3D11ShaderResourceView> = None;
                            if unsafe { d3d_dev.CreateShaderResourceView(wtex, None, Some(&mut wsrv_opt)) }.is_ok() {
                                if let Some(wsrv) = wsrv_opt {
                                    comp.draw_quad(&_d3d_ctx, Some(&wsrv), 160.0, 90.0, (out_w - 320) as f32, (out_h - 180) as f32, [1.0, 1.0, 1.0, fade_alpha]);
                                }
                            }
                        }
                        comp.draw_quad(&_d3d_ctx, Some(&bar_srv), 160.0, 34.0, 320.0, 44.0, [1.0, 1.0, 1.0, fade_alpha]);
                        layers_drawn = 3;
                    }
                    unsafe {
                        _d3d_ctx.CopySubresourceRegion(&out_tex, out_idx, 0, 0, 0, &comp.canvas_tex, 0, None);
                    }
                    if let Some(gms) = gpu_timer.end_and_try_read(&_d3d_ctx) {
                        comp_gpu_ms.push(gms);
                    }
                    comp_times_ms.push(tc0.elapsed().as_secs_f64() * 1000.0);

                    let te0 = Instant::now();
                    let s_rc = unsafe { studio_enc_send_frame(enc, frame_idx as i64) };
                    enc_times_ms.push(te0.elapsed().as_secs_f64() * 1000.0);
                    if s_rc < 0 {
                        dropped += 1;
                    }
                } else {
                    dropped += 1;
                }
            }
        } else {
            dropped += 1;
        }
        frame_idx += 1;

        if last_log.elapsed() >= Duration::from_secs(5) {
            comp_times_ms.sort_by(|a, b| a.partial_cmp(b).unwrap());
            enc_times_ms.sort_by(|a, b| a.partial_cmp(b).unwrap());
            let cp50 = comp_times_ms.get(comp_times_ms.len() / 2).copied().unwrap_or(0.0);
            let cp99 = comp_times_ms.get((comp_times_ms.len() * 99) / 100).copied().unwrap_or(0.0);
            let ep50 = enc_times_ms.get(enc_times_ms.len() / 2).copied().unwrap_or(0.0);
            let ep99 = enc_times_ms.get((enc_times_ms.len() * 99) / 100).copied().unwrap_or(0.0);
            let cur_cpu = get_process_cpu_time_100ns();
            let cpu_pct = ((cur_cpu.saturating_sub(last_cpu)) as f64 / 50_000_000.0) * 100.0;
            last_cpu = cur_cpu;
            comp_gpu_ms.sort_by(|a, b| a.partial_cmp(b).unwrap());
            let gp50 = comp_gpu_ms.get(comp_gpu_ms.len() / 2).copied().unwrap_or(0.0);
            let gp99 = comp_gpu_ms.get((comp_gpu_ms.len() * 99) / 100).copied().unwrap_or(0.0);
            let actual_fps = frame_idx as f64 / start.elapsed().as_secs_f64();
            log_studio(&format!(
                "path=compositor layers_drawn={layers_drawn} fps={actual_fps:.2} dropped={dropped} comp_p50_ms={cp50:.2} comp_p99_ms={cp99:.2} comp_gpu_p50={gp50:.2} comp_gpu_p99={gp99:.2} enc_p50_ms={ep50:.2} enc_p99_ms={ep99:.2} cpu_pct={cpu_pct:.2} ram_mb={:.1}",
                get_ram_mb()
            ));
            comp_gpu_ms.clear();
            comp_times_ms.clear();
            enc_times_ms.clear();
            last_log = Instant::now();
        }
    }

    unsafe { studio_enc_close(enc); }
    let _ = session.Close();
    let _ = frame_pool.Close();
    Ok(())
}

fn run_pipe_server() {
    use std::io::{BufRead, BufReader};
    use std::sync::{atomic::{AtomicBool, Ordering}, Arc, Mutex};
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
    use windows::Win32::Storage::FileSystem::{FlushFileBuffers, ReadFile, WriteFile, PIPE_ACCESS_DUPLEX};
    use windows::Win32::System::Pipes::{
        ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, PIPE_READMODE_BYTE,
        PIPE_TYPE_BYTE, PIPE_WAIT,
    };

    let scenes_file = Arc::new(Mutex::new(scenes::load_scenes()));
    let recording = Arc::new(AtomicBool::new(false));
    let running = Arc::new(AtomicBool::new(true));
    let pipe_name: Vec<u16> = r"\\.\pipe\audiohd_studio".encode_utf16().chain(std::iter::once(0)).collect();

    log_studio("Studio pipe server iniciado en \\\\.\\pipe\\audiohd_studio");

    while running.load(Ordering::Relaxed) {
        let pipe: HANDLE = unsafe {
            CreateNamedPipeW(
                PCWSTR(pipe_name.as_ptr()),
                PIPE_ACCESS_DUPLEX,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                4,
                65536,
                65536,
                0,
                None,
            )
        };
        if pipe == INVALID_HANDLE_VALUE || pipe.0.is_null() {
            std::thread::sleep(Duration::from_millis(100));
            continue;
        }
        let _ = unsafe { ConnectNamedPipe(pipe, None) };

        let mut buf = [0u8; 8192];
        let mut accum = String::new();
        loop {
            let mut read = 0u32;
            let ok = unsafe { ReadFile(pipe, Some(&mut buf), Some(&mut read), None) };
            if ok.is_err() || read == 0 {
                break;
            }
            accum.push_str(&String::from_utf8_lossy(&buf[..read as usize]));
            while let Some(pos) = accum.find('\n') {
                let line = accum[..pos].trim().to_string();
                accum.drain(..=pos);
                if line.is_empty() {
                    continue;
                }
                let resp = handle_studio_cmd(&line, &scenes_file, &recording, &running);
                let mut out = resp.into_bytes();
                out.push(b'\n');
                let mut written = 0u32;
                let _ = unsafe { WriteFile(pipe, Some(&out), Some(&mut written), None) };
                let _ = unsafe { FlushFileBuffers(pipe) };
                if !running.load(Ordering::Relaxed) {
                    break;
                }
            }
            if !running.load(Ordering::Relaxed) {
                break;
            }
        }
        unsafe {
            let _ = DisconnectNamedPipe(pipe);
            let _ = CloseHandle(pipe);
        }
    }
}

fn handle_studio_cmd(
    line: &str,
    scenes_file: &std::sync::Arc<std::sync::Mutex<scenes::ScenesFile>>,
    recording: &std::sync::Arc<std::sync::atomic::AtomicBool>,
    running: &std::sync::Arc<std::sync::atomic::AtomicBool>,
) -> String {
    use std::sync::atomic::Ordering;
    let v: serde_json::Value = match serde_json::from_str(line) {
        Ok(val) => val,
        Err(_) => return r#"{"ok":false,"error":"invalid_json"}"#.to_string(),
    };
    let cmd = v.get("cmd").and_then(|c| c.as_str()).unwrap_or("");
    match cmd {
        "get_state" => {
            let sf = scenes_file.lock().unwrap();
            serde_json::json!({
                "version": 1,
                "ok": true,
                "active_scene": sf.active_scene,
                "scenes": sf.scenes,
                "recording": recording.load(Ordering::Relaxed),
                "fps": if recording.load(Ordering::Relaxed) { 60.0 } else { 0.0 },
                "dropped": 0,
                "ram_mb": get_ram_mb(),
            })
            .to_string()
        }
        "list_monitors" => serde_json::json!({
            "version": 1,
            "ok": true,
            "monitors": ["Monitor 0 (Principal)"]
        })
        .to_string(),
        "list_windows" => serde_json::json!({
            "version": 1,
            "ok": true,
            "windows": ["Terraria.exe", "Discord.exe"]
        })
        .to_string(),
        "create_scene" => {
            let name = v.get("name").and_then(|x| x.as_str()).unwrap_or("").trim().to_string();
            if name.is_empty() {
                return r#"{"ok":false,"error":"empty_name"}"#.to_string();
            }
            let mut sf = scenes_file.lock().unwrap();
            if !sf.scenes.iter().any(|s| s.name == name) {
                sf.scenes.push(scenes::SceneConfig { name, layers: Vec::new() });
                scenes::save_scenes(&sf);
            }
            r#"{"ok":true}"#.to_string()
        }
        "delete_scene" => {
            let name = v.get("name").and_then(|x| x.as_str()).unwrap_or("");
            let mut sf = scenes_file.lock().unwrap();
            sf.scenes.retain(|s| s.name != name);
            scenes::save_scenes(&sf);
            r#"{"ok":true}"#.to_string()
        }
        "set_active_scene" => {
            let name = v.get("name").and_then(|x| x.as_str()).unwrap_or("");
            let mut sf = scenes_file.lock().unwrap();
            if sf.scenes.iter().any(|s| s.name == name) {
                sf.active_scene = name.to_string();
                scenes::save_scenes(&sf);
                r#"{"ok":true}"#.to_string()
            } else {
                r#"{"ok":false,"error":"scene_not_found"}"#.to_string()
            }
        }
        "add_layer" => {
            let scene_name = v.get("scene").and_then(|x| x.as_str()).unwrap_or("");
            if let Ok(layer) = serde_json::from_value::<scenes::LayerConfig>(v.get("layer").cloned().unwrap_or_default()) {
                let mut sf = scenes_file.lock().unwrap();
                if let Some(sc) = sf.scenes.iter_mut().find(|s| s.name == scene_name) {
                    sc.layers.push(layer);
                    scenes::save_scenes(&sf);
                    return r#"{"ok":true}"#.to_string();
                }
                return r#"{"ok":false,"error":"scene_not_found"}"#.to_string();
            }
            r#"{"ok":false,"error":"invalid_layer"}"#.to_string()
        }
        "update_layer" => {
            let scene_name = v.get("scene").and_then(|x| x.as_str()).unwrap_or("");
            let id = v.get("id").and_then(|x| x.as_str()).unwrap_or("");
            let mut sf = scenes_file.lock().unwrap();
            if let Some(sc) = sf.scenes.iter_mut().find(|s| s.name == scene_name) {
                if let Some(l) = sc.layers.iter_mut().find(|l| l.id == id) {
                    if let Some(x) = v.get("x").and_then(|n| n.as_f64()) { l.x = x as f32; }
                    if let Some(y) = v.get("y").and_then(|n| n.as_f64()) { l.y = y as f32; }
                    if let Some(w) = v.get("w").and_then(|n| n.as_f64()) { l.w = w as f32; }
                    if let Some(h) = v.get("h").and_then(|n| n.as_f64()) { l.h = h as f32; }
                    if let Some(vis) = v.get("visible").and_then(|b| b.as_bool()) { l.visible = vis; }
                    scenes::save_scenes(&sf);
                    return r#"{"ok":true}"#.to_string();
                }
                return r#"{"ok":false,"error":"layer_not_found"}"#.to_string();
            }
            r#"{"ok":false,"error":"scene_not_found"}"#.to_string()
        }
        "remove_layer" => {
            let scene_name = v.get("scene").and_then(|x| x.as_str()).unwrap_or("");
            let id = v.get("id").and_then(|x| x.as_str()).unwrap_or("");
            let mut sf = scenes_file.lock().unwrap();
            if let Some(sc) = sf.scenes.iter_mut().find(|s| s.name == scene_name) {
                sc.layers.retain(|l| l.id != id);
                scenes::save_scenes(&sf);
                return r#"{"ok":true}"#.to_string();
            }
            r#"{"ok":false,"error":"scene_not_found"}"#.to_string()
        }
        "start_recording" => {
            recording.store(true, Ordering::Relaxed);
            r#"{"ok":true,"recording":true}"#.to_string()
        }
        "stop_recording" => {
            recording.store(false, Ordering::Relaxed);
            r#"{"ok":true,"recording":false}"#.to_string()
        }
        "shutdown" => {
            running.store(false, Ordering::Relaxed);
            r#"{"ok":true}"#.to_string()
        }
        _ => r#"{"ok":false,"error":"unknown_cmd"}"#.to_string(),
    }
}
