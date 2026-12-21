import os
import sys
import argparse
import tkinter as tk

sys.path.insert(0, os.path.abspath(os.path.join(os.path.dirname(__file__), "..")))

from src.core.profile_manager import ProfileManager
from src.core.apo_manager import APOManager
from src.detector.process_watcher import ProcessWatcher
from src.ui.main_window import AudioHDMainWindow

def main():
    parser = argparse.ArgumentParser(description="Audio_HD - Tactical Sound Optimizer")
    parser.add_argument("--daemon", action="store_true", help="Ejecutar en modo segundo plano sin interfaz gráfica")
    args = parser.parse_args()

    base_dir = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
    profiles_dir = os.path.join(base_dir, "profiles")
    settings_file = os.path.join(base_dir, "config", "settings.json")

    pm = ProfileManager(profiles_dir)
    apo = APOManager()
    watcher = ProcessWatcher(profile_manager=pm, scan_interval=1.5)
    watcher.start()

    if args.daemon:
        print("[Audio_HD] Iniciado en modo Demonio (Segundo Plano). Presiona Ctrl+C para salir.")
        try:
            import time
            while True:
                time.sleep(1)
        except KeyboardInterrupt:
            watcher.stop()
            print("[Audio_HD] Demonio detenido.")
            sys.exit(0)
    else:
        root = tk.Tk()
        app = AudioHDMainWindow(
            root=root,
            profile_manager=pm,
            apo_manager=apo,
            process_watcher=watcher,
            settings_path=settings_file
        )

        def on_closing():
            watcher.stop()
            root.destroy()

        root.protocol("WM_DELETE_WINDOW", on_closing)
        root.mainloop()

if __name__ == "__main__":
    main()
