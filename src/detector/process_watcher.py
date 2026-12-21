"""
Audio_HD - Process & Active Game Watcher
Monitor pasivo de juegos en ejecución 100% seguro contra Anti-Cheats (ACE, EAC, BattlEye, Vanguard).
"""
import ctypes
import ctypes.wintypes
import threading
import time
from typing import Callable, Optional, Dict

class ProcessWatcher:
    def __init__(self, profile_manager, scan_interval: float = 1.5, on_profile_change: Optional[Callable] = None):
        self.profile_manager = profile_manager
        self.scan_interval = scan_interval
        self.on_profile_change = on_profile_change
        self.running = False
        self.thread: Optional[threading.Thread] = None
        self.current_detected_game: Optional[str] = None
        self.enabled = True
        self.user32 = ctypes.windll.user32
        self.kernel32 = ctypes.windll.kernel32

    def get_active_window_info(self) -> Dict[str, str]:
        hwnd = self.user32.GetForegroundWindow()
        if not hwnd:
            return {"title": "", "process_name": ""}
        length = self.user32.GetWindowTextLengthW(hwnd)
        buff = ctypes.create_unicode_buffer(length + 1)
        self.user32.GetWindowTextW(hwnd, buff, length + 1)
        window_title = buff.value

        pid = ctypes.wintypes.DWORD()
        self.user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))

        PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
        process_handle = self.kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid.value)
        process_name = ""
        if process_handle:
            try:
                exe_buffer = ctypes.create_unicode_buffer(1024)
                size = ctypes.wintypes.DWORD(1024)
                if self.kernel32.QueryFullProcessImageNameW(process_handle, 0, exe_buffer, ctypes.byref(size)):
                    full_path = exe_buffer.value
                    process_name = full_path.split("\\")[-1]
            finally:
                self.kernel32.CloseHandle(process_handle)

        return {"title": window_title, "process_name": process_name}

    def scan_once(self):
        if not self.enabled:
            return
        info = self.get_active_window_info()
        title = info["title"].lower()
        proc_name = info["process_name"].lower()

        matched_profile_id = None
        for prof in self.profile_manager.list_profiles():
            for target_proc in prof.get("target_processes", []):
                if target_proc.lower() == proc_name or (target_proc.lower() in proc_name and proc_name != ""):
                    matched_profile_id = prof["id"]
                    break
            if matched_profile_id:
                break
            for target_title in prof.get("window_titles", []):
                if target_title.lower() in title and title != "":
                    matched_profile_id = prof["id"]
                    break
            if matched_profile_id:
                break

        if matched_profile_id:
            if self.current_detected_game != matched_profile_id:
                self.current_detected_game = matched_profile_id
                self.profile_manager.set_active_profile(matched_profile_id)
                if self.on_profile_change:
                    self.on_profile_change(matched_profile_id, is_game=True)
        else:
            if self.current_detected_game is not None:
                self.current_detected_game = None
                default_prof = "flat_default"
                self.profile_manager.set_active_profile(default_prof)
                if self.on_profile_change:
                    self.on_profile_change(default_prof, is_game=False)

    def _loop(self):
        while self.running:
            try:
                self.scan_once()
            except Exception as e:
                pass
            time.sleep(self.scan_interval)

    def start(self):
        if not self.running:
            self.running = True
            self.thread = threading.Thread(target=self._loop, daemon=True)
            self.thread.start()

    def stop(self):
        self.running = False
        if self.thread and self.thread.is_alive():
            self.thread.join(timeout=1.0)
