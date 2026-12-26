#![windows_subsystem = "windows"]

use std::fs::OpenOptions;
use std::io::{BufRead, BufReader, Write};
use std::sync::Mutex;
use windows::core::w;
use windows::Win32::Foundation::{COLORREF, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM};
use windows::Win32::Graphics::Gdi::{
    BeginPaint, CreateFontW, CreatePen, CreateSolidBrush, DeleteObject, DrawTextW, EndPaint,
    FillRect, InvalidateRect, RoundRect, ScreenToClient, SelectObject, SetBkMode, SetTextColor,
    DT_CENTER, DT_SINGLELINE, DT_VCENTER, FW_MEDIUM, FW_SEMIBOLD, HBRUSH, HGDIOBJ, PAINTSTRUCT,
    PS_SOLID, TRANSPARENT,
};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::Input::KeyboardAndMouse::{RegisterHotKey, UnregisterHotKey, MOD_ALT};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DispatchMessageW, GetCursorPos, GetMessageW,
    GetSystemMetrics, PostQuitMessage, RegisterClassW, SetLayeredWindowAttributes,
    SetWindowDisplayAffinity, ShowWindow, TranslateMessage, LWA_ALPHA, MSG, SM_CXSCREEN, SW_HIDE,
    SW_SHOWNOACTIVATE, WDA_EXCLUDEFROMCAPTURE, WM_CLOSE, WM_DESTROY, WM_HOTKEY, WM_LBUTTONDOWN,
    WM_PAINT, WNDCLASSW, WS_EX_LAYERED, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST,
    WS_POPUP,
};

const HOTKEY_TOGGLE: i32 = 1;
const WIN_W: i32 = 280;
const WIN_H: i32 = 212;

const PIPE_CLIPS: &str = r"\\.\pipe\audiohd_clips";
const PIPE_STUDIO: &str = r"\\.\pipe\audiohd_studio";
const PIPE_ENGINE: &str = r"\\.\pipe\audiohd_engine";

struct OverlayState {
    visible: bool,
    recording: bool,
    mic_muted: bool,
    status: String,
}

static STATE: Mutex<OverlayState> = Mutex::new(OverlayState {
    visible: true,
    recording: false,
    mic_muted: false,
    status: String::new(),
});

fn rgb(r: u8, g: u8, b: u8) -> COLORREF {
    COLORREF((r as u32) | ((g as u32) << 8) | ((b as u32) << 16))
}

fn send_pipe_cmd(pipe_name: &str, json_line: &str) -> Result<String, String> {
    let mut f = OpenOptions::new()
        .read(true)
        .write(true)
        .open(pipe_name)
        .map_err(|e| format!("no conectado ({e})"))?;
    writeln!(f, "{json_line}").map_err(|e| format!("error escritura: {e}"))?;
    let _ = f.flush();
    let mut reader = BufReader::new(f);
    let mut line = String::new();
    reader
        .read_line(&mut line)
        .map_err(|e| format!("error lectura: {e}"))?;
    Ok(line.trim().to_string())
}

fn btn_rect(index: i32) -> RECT {
    let top = 46 + index * 44;
    RECT {
        left: 16,
        top,
        right: WIN_W - 16,
        bottom: top + 36,
    }
}

fn point_in_rect(pt: POINT, r: RECT) -> bool {
    pt.x >= r.left && pt.x <= r.right && pt.y >= r.top && pt.y <= r.bottom
}

unsafe fn draw_button(
    hdc: windows::Win32::Graphics::Gdi::HDC,
    r: RECT,
    label: &str,
    fill: COLORREF,
    border: COLORREF,
    text_color: COLORREF,
    font: HGDIOBJ,
) {
    let brush: HBRUSH = CreateSolidBrush(fill);
    let pen = CreatePen(PS_SOLID, 1, border);
    let old_b = SelectObject(hdc, brush);
    let old_p = SelectObject(hdc, pen);
    let _ = RoundRect(hdc, r.left, r.top, r.right, r.bottom, 8, 8);
    SelectObject(hdc, old_b);
    SelectObject(hdc, old_p);
    let _ = DeleteObject(brush);
    let _ = DeleteObject(pen);

    let old_f = SelectObject(hdc, font);
    SetTextColor(hdc, text_color);
    let mut wide: Vec<u16> = label.encode_utf16().collect();
    let mut rc = r;
    DrawTextW(hdc, &mut wide, &mut rc, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
    SelectObject(hdc, old_f);
}

unsafe extern "system" fn wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match msg {
        WM_HOTKEY => {
            if wparam.0 as i32 == HOTKEY_TOGGLE {
                let show = {
                    let mut st = STATE.lock().unwrap();
                    st.visible = !st.visible;
                    st.visible
                };
                let _ = ShowWindow(hwnd, if show { SW_SHOWNOACTIVATE } else { SW_HIDE });
                if show {
                    let _ = InvalidateRect(hwnd, None, true);
                }
            }
            LRESULT(0)
        }
        WM_LBUTTONDOWN => {
            let mut pt = POINT::default();
            if GetCursorPos(&mut pt).is_ok() && ScreenToClient(hwnd, &mut pt).as_bool() {
                if point_in_rect(pt, btn_rect(0)) {
                    let msg_txt = match send_pipe_cmd(PIPE_CLIPS, r#"{"cmd":"save_clip"}"#) {
                        Ok(resp) if resp.contains("\"ok\":true") => "Clip guardado".to_string(),
                        Ok(_) => "Clips: error al guardar".to_string(),
                        Err(_) => "Clips no conectado".to_string(),
                    };
                    STATE.lock().unwrap().status = msg_txt;
                    let _ = InvalidateRect(hwnd, None, true);
                } else if point_in_rect(pt, btn_rect(1)) {
                    let was_rec = STATE.lock().unwrap().recording;
                    let cmd = if was_rec {
                        r#"{"cmd":"stop_recording"}"#
                    } else {
                        r#"{"cmd":"start_recording"}"#
                    };
                    let msg_txt = match send_pipe_cmd(PIPE_STUDIO, cmd) {
                        Ok(resp) if resp.contains("\"ok\":true") => {
                            let mut st = STATE.lock().unwrap();
                            st.recording = !was_rec;
                            if st.recording {
                                "Grabando...".to_string()
                            } else {
                                "Grabacion detenida".to_string()
                            }
                        }
                        Ok(_) => "Estudio: error".to_string(),
                        Err(_) => "Estudio no conectado".to_string(),
                    };
                    STATE.lock().unwrap().status = msg_txt;
                    let _ = InvalidateRect(hwnd, None, true);
                } else if point_in_rect(pt, btn_rect(2)) {
                    let was_muted = STATE.lock().unwrap().mic_muted;
                    let next = !was_muted;
                    let cmd = format!(
                        r#"{{"cmd":"set_param","target":"mic","name":"mute","value":{}}}"#,
                        if next { 1 } else { 0 }
                    );
                    let msg_txt = match send_pipe_cmd(PIPE_ENGINE, &cmd) {
                        Ok(_) => {
                            STATE.lock().unwrap().mic_muted = next;
                            if next {
                                "Mic silenciado".to_string()
                            } else {
                                "Mic activo".to_string()
                            }
                        }
                        Err(_) => "Motor no conectado".to_string(),
                    };
                    STATE.lock().unwrap().status = msg_txt;
                    let _ = InvalidateRect(hwnd, None, true);
                }
            }
            LRESULT(0)
        }
        WM_PAINT => {
            let mut ps = PAINTSTRUCT::default();
            let hdc = BeginPaint(hwnd, &mut ps);
            SetBkMode(hdc, TRANSPARENT);

            let bg_rect = RECT {
                left: 0,
                top: 0,
                right: WIN_W,
                bottom: WIN_H,
            };
            let bg = CreateSolidBrush(rgb(18, 19, 22));
            FillRect(hdc, &bg_rect, bg);
            let _ = DeleteObject(bg);

            let title_font = CreateFontW(
                -15,
                0,
                0,
                0,
                FW_SEMIBOLD.0 as i32,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                w!("Segoe UI"),
            );
            let btn_font = CreateFontW(
                -13,
                0,
                0,
                0,
                FW_MEDIUM.0 as i32,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                w!("Segoe UI"),
            );

            let old_f = SelectObject(hdc, title_font);
            SetTextColor(hdc, rgb(230, 230, 230));
            let mut title: Vec<u16> = "Audio HD · Alt+Z".encode_utf16().collect();
            let mut tr = RECT {
                left: 16,
                top: 12,
                right: WIN_W - 16,
                bottom: 38,
            };
            DrawTextW(hdc, &mut title, &mut tr, DT_VCENTER | DT_SINGLELINE);
            SelectObject(hdc, old_f);

            let (recording, mic_muted, status) = {
                let st = STATE.lock().unwrap();
                (st.recording, st.mic_muted, st.status.clone())
            };

            draw_button(
                hdc,
                btn_rect(0),
                "Guardar clip",
                rgb(255, 122, 26),
                rgb(255, 122, 26),
                rgb(18, 19, 22),
                btn_font.into(),
            );
            draw_button(
                hdc,
                btn_rect(1),
                if recording {
                    "Detener grabacion"
                } else {
                    "Iniciar grabacion"
                },
                if recording {
                    rgb(229, 72, 77)
                } else {
                    rgb(26, 28, 32)
                },
                rgb(46, 49, 56),
                rgb(230, 230, 230),
                btn_font.into(),
            );
            draw_button(
                hdc,
                btn_rect(2),
                if mic_muted {
                    "Activar microfono"
                } else {
                    "Silenciar microfono"
                },
                if mic_muted {
                    rgb(229, 72, 77)
                } else {
                    rgb(26, 28, 32)
                },
                rgb(46, 49, 56),
                rgb(230, 230, 230),
                btn_font.into(),
            );

            let old_s = SelectObject(hdc, btn_font);
            SetTextColor(hdc, rgb(160, 164, 171));
            let mut st_wide: Vec<u16> = (if status.is_empty() {
                "Excluido de capturas (WDA)"
            } else {
                &status
            })
            .encode_utf16()
            .collect();
            let mut sr = RECT {
                left: 16,
                top: 178,
                right: WIN_W - 16,
                bottom: 204,
            };
            DrawTextW(hdc, &mut st_wide, &mut sr, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
            SelectObject(hdc, old_s);

            let _ = DeleteObject(title_font);
            let _ = DeleteObject(btn_font);
            let _ = EndPaint(hwnd, &ps);
            LRESULT(0)
        }
        WM_CLOSE | WM_DESTROY => {
            let _ = UnregisterHotKey(hwnd, HOTKEY_TOGGLE);
            PostQuitMessage(0);
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

fn main() {
    unsafe {
        let hinst = GetModuleHandleW(None).unwrap();
        let class_name = w!("AudioHD_Overlay_Wnd");
        let wc = WNDCLASSW {
            lpfnWndProc: Some(wnd_proc),
            hInstance: hinst.into(),
            lpszClassName: class_name,
            ..Default::default()
        };
        RegisterClassW(&wc);

        let screen_w = GetSystemMetrics(SM_CXSCREEN);
        let x = screen_w - WIN_W - 24;
        let y = 24;

        let hwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED,
            class_name,
            w!("Audio HD Overlay"),
            WS_POPUP,
            x,
            y,
            WIN_W,
            WIN_H,
            None,
            None,
            hinst,
            None,
        )
        .expect("CreateWindowExW failed");

        let _ = SetLayeredWindowAttributes(hwnd, COLORREF(0), 240, LWA_ALPHA);
        let _ = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        let _ = RegisterHotKey(hwnd, HOTKEY_TOGGLE, MOD_ALT, b'Z' as u32);
        let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        let mut msg = MSG::default();
        while GetMessageW(&mut msg, None, 0, 0).as_bool() {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}
