use std::time::{Duration, Instant};
use windows::core::Interface;
use windows::Graphics::Capture::{
    Direct3D11CaptureFramePool, GraphicsCaptureItem, GraphicsCaptureSession,
};
use windows::Graphics::DirectX::DirectXPixelFormat;
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Win32::Foundation::{BOOL, HWND, LPARAM};
use windows::Win32::Graphics::Direct3D11::ID3D11Texture2D;
use windows::Win32::System::Threading::{
    OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION,
};
use windows::Win32::System::WinRT::Direct3D11::IDirect3DDxgiInterfaceAccess;
use windows::Win32::System::WinRT::Graphics::Capture::IGraphicsCaptureItemInterop;
use windows::Win32::UI::WindowsAndMessaging::{
    EnumWindows, GetWindow, GetWindowTextLengthW, GetWindowThreadProcessId, IsIconic, IsWindow,
    IsWindowVisible, GW_OWNER,
};

struct SearchCtx {
    target_lower: String,
    found: Option<HWND>,
}

unsafe extern "system" fn enum_win_cb(hwnd: HWND, lparam: LPARAM) -> BOOL {
    let ctx = &mut *(lparam.0 as *mut SearchCtx);
    if !IsWindowVisible(hwnd).as_bool() || IsIconic(hwnd).as_bool() {
        return true.into();
    }
    if GetWindow(hwnd, GW_OWNER).map(|o| !o.0.is_null()).unwrap_or(false) {
        return true.into();
    }
    if GetWindowTextLengthW(hwnd) <= 0 {
        return true.into();
    }
    let mut pid: u32 = 0;
    GetWindowThreadProcessId(hwnd, Some(&mut pid));
    if pid == 0 {
        return true.into();
    }
    if let Ok(proc_h) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) {
        let mut buf = [0u16; 512];
        let mut len = buf.len() as u32;
        if QueryFullProcessImageNameW(proc_h, PROCESS_NAME_WIN32, windows::core::PWSTR(buf.as_mut_ptr()), &mut len).is_ok() {
            let full = String::from_utf16_lossy(&buf[..len as usize]);
            let exe = full.rsplit('\\').next().unwrap_or(&full).to_lowercase();
            if exe == ctx.target_lower {
                ctx.found = Some(hwnd);
                return false.into();
            }
        }
    }
    true.into()
}

pub fn find_hwnd_by_process(proc_name: &str) -> Option<HWND> {
    let mut ctx = SearchCtx {
        target_lower: proc_name.to_lowercase(),
        found: None,
    };
    unsafe {
        let _ = EnumWindows(Some(enum_win_cb), LPARAM(&mut ctx as *mut _ as isize));
    }
    ctx.found
}

pub struct WindowCapture {
    pub proc_name: String,
    hwnd: Option<HWND>,
    item: Option<GraphicsCaptureItem>,
    pool: Option<Direct3D11CaptureFramePool>,
    session: Option<GraphicsCaptureSession>,
    last_tex: Option<ID3D11Texture2D>,
    last_size: (i32, i32),
    last_retry: Instant,
    was_connected: bool,
}

impl WindowCapture {
    pub fn new(proc_name: String) -> Self {
        Self {
            proc_name,
            hwnd: None,
            item: None,
            pool: None,
            session: None,
            last_tex: None,
            last_size: (0, 0),
            last_retry: Instant::now() - Duration::from_secs(1),
            was_connected: false,
        }
    }

    fn disconnect(&mut self, log_fn: &dyn Fn(&str)) {
        if self.was_connected {
            log_fn(&format!("window lost ({})", self.proc_name));
            self.was_connected = false;
        }
        if let Some(s) = self.session.take() {
            let _ = s.Close();
        }
        if let Some(p) = self.pool.take() {
            let _ = p.Close();
        }
        self.item = None;
        self.hwnd = None;
        self.last_tex = None;
        self.last_size = (0, 0);
    }

    pub fn poll_texture(
        &mut self,
        winrt_dev: &IDirect3DDevice,
        log_fn: &dyn Fn(&str),
    ) -> Option<&ID3D11Texture2D> {
        if let Some(h) = self.hwnd {
            let valid = unsafe { IsWindow(h).as_bool() && !IsIconic(h).as_bool() };
            if !valid {
                self.disconnect(log_fn);
            }
        }

        if self.hwnd.is_none() && self.last_retry.elapsed() >= Duration::from_millis(500) {
            self.last_retry = Instant::now();
            if let Some(h) = find_hwnd_by_process(&self.proc_name) {
                if let Ok(interop) = windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>() {
                    if let Ok(item) = unsafe { interop.CreateForWindow::<_, GraphicsCaptureItem>(h) } {
                        if let Ok(sz) = item.Size() {
                            if sz.Width > 0 && sz.Height > 0 {
                                if let Ok(pool) = Direct3D11CaptureFramePool::CreateFreeThreaded(
                                    winrt_dev,
                                    DirectXPixelFormat::B8G8R8A8UIntNormalized,
                                    2,
                                    sz,
                                ) {
                                    if let Ok(session) = pool.CreateCaptureSession(&item) {
                                        if session.StartCapture().is_ok() {
                                            self.hwnd = Some(h);
                                            self.item = Some(item);
                                            self.pool = Some(pool);
                                            self.session = Some(session);
                                            self.last_size = (sz.Width, sz.Height);
                                            self.was_connected = true;
                                            log_fn(&format!("window restored ({} {}x{})", self.proc_name, sz.Width, sz.Height));
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        if let (Some(ref item), Some(ref pool)) = (&self.item, &self.pool) {
            if let Ok(sz) = item.Size() {
                if sz.Width > 0 && sz.Height > 0 && (sz.Width, sz.Height) != self.last_size {
                    let _ = pool.Recreate(winrt_dev, DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, sz);
                    self.last_size = (sz.Width, sz.Height);
                    log_fn(&format!("window resized {}x{}", sz.Width, sz.Height));
                }
            }
            if let Ok(frame) = pool.TryGetNextFrame() {
                if let Ok(surf) = frame.Surface() {
                    if let Ok(access) = surf.cast::<IDirect3DDxgiInterfaceAccess>() {
                        if let Ok(tex) = unsafe { access.GetInterface::<ID3D11Texture2D>() } {
                            self.last_tex = Some(tex);
                        }
                    }
                }
            }
        }

        self.last_tex.as_ref()
    }
}
