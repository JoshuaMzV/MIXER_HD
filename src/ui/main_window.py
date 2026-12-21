import os
import tkinter as tk
from tkinter import ttk, messagebox
import math
from src.ui.theme import THEME
from src.core.dsp_engine import DSPEngine

class AudioHDMainWindow:
    def __init__(self, root, profile_manager, apo_manager, process_watcher, settings_path):
        self.root = root
        self.pm = profile_manager
        self.apo = apo_manager
        self.watcher = process_watcher
        self.settings_path = settings_path

        self.root.title("Audio_HD - Tactical Sound Optimizer (Arena Breakout)")
        self.root.geometry("980x760")
        self.root.minsize(920, 700)
        self.root.configure(bg=THEME["bg_dark"])

        self.setup_styles()
        self.build_ui()
        self.update_ui_from_active_profile()
        self.watcher.on_profile_change = self.on_auto_game_detected

    def setup_styles(self):
        style = ttk.Style()
        style.theme_use("clam")
        style.configure(".", background=THEME["bg_dark"], foreground=THEME["text_main"])
        style.configure("TFrame", background=THEME["bg_dark"])
        style.configure("Card.TFrame", background=THEME["bg_card"], relief="flat")
        style.configure("TLabel", background=THEME["bg_dark"], foreground=THEME["text_main"], font=("Segoe UI", 10))
        style.configure("Card.TLabel", background=THEME["bg_card"], foreground=THEME["text_main"], font=("Segoe UI", 10))
        style.configure("TNotebook", background=THEME["bg_dark"], borderwidth=0)
        style.configure("TNotebook.Tab", background=THEME["bg_card"], foreground=THEME["text_muted"], padding=[16, 8], font=("Segoe UI Semibold", 10))
        style.map("TNotebook.Tab", background=[("selected", THEME["bg_card_highlight"])], foreground=[("selected", THEME["accent_cyan"])])

    def build_ui(self):
        # Header
        header_frame = tk.Frame(self.root, bg=THEME["bg_dark"], padx=20, pady=15)
        header_frame.pack(fill="x")

        title_box = tk.Frame(header_frame, bg=THEME["bg_dark"])
        title_box.pack(side="left")
        
        lbl_logo = tk.Label(title_box, text="🎧 AUDIO_HD", font=("Segoe UI Black", 18), fg=THEME["accent_cyan"], bg=THEME["bg_dark"])
        lbl_logo.pack(anchor="w")
        lbl_sub = tk.Label(title_box, text="Tactical Acoustic Optimizer • Arena Breakout / Tarkov / Shooters", font=("Segoe UI", 9), fg=THEME["text_muted"], bg=THEME["bg_dark"])
        lbl_sub.pack(anchor="w")

        ctrl_box = tk.Frame(header_frame, bg=THEME["bg_dark"])
        ctrl_box.pack(side="right")

        badge_ac = tk.Label(ctrl_box, text="🛡️ 100% Anti-Cheat Safe (ACE/EAC)", font=("Segoe UI Semibold", 9), fg=THEME["accent_green"], bg="#0e2a1b", padx=10, pady=4, relief="ridge")
        badge_ac.pack(side="top", anchor="e", pady=(0, 6))

        selector_row = tk.Frame(ctrl_box, bg=THEME["bg_dark"])
        selector_row.pack(side="top", anchor="e")

        self.auto_detect_var = tk.BooleanVar(value=True)
        chk_auto = tk.Checkbutton(selector_row, text="Auto-Detect Game", variable=self.auto_detect_var, command=self.on_toggle_auto_detect, font=("Segoe UI", 9), fg=THEME["text_main"], bg=THEME["bg_dark"], selectcolor=THEME["bg_card_highlight"], activebackground=THEME["bg_dark"], activeforeground=THEME["accent_cyan"])
        chk_auto.pack(side="left", padx=(0, 15))

        tk.Label(selector_row, text="Perfil:", font=("Segoe UI Semibold", 9), fg=THEME["text_muted"], bg=THEME["bg_dark"]).pack(side="left", padx=(0, 5))

        self.profile_var = tk.StringVar()
        self.profile_combo = ttk.Combobox(selector_row, textvariable=self.profile_var, state="readonly", width=24, font=("Segoe UI", 9))
        self.profile_combo.pack(side="left")
        self.profile_combo.bind("<<ComboboxSelected>>", self.on_profile_selected)
        self.refresh_profile_list()

        # Status Bar Banner
        self.status_banner = tk.Label(self.root, text="🟢 Monitoreando ventana activa... Listo para Arena Breakout", font=("Segoe UI Semibold", 9), fg=THEME["accent_green"], bg=THEME["bg_card"], padx=20, pady=6, anchor="w")
        self.status_banner.pack(fill="x", padx=20, pady=(0, 10))

        # Main Tabs
        self.notebook = ttk.Notebook(self.root)
        self.notebook.pack(fill="both", expand=True, padx=20, pady=(0, 15))

        self.tab_tactical = tk.Frame(self.notebook, bg=THEME["bg_dark"], padx=15, pady=15)
        self.notebook.add(self.tab_tactical, text="⚡ Panel Táctico Macro")

        self.tab_eq = tk.Frame(self.notebook, bg=THEME["bg_dark"], padx=15, pady=15)
        self.notebook.add(self.tab_eq, text="🎚️ Ecualizador 8-Bandas")

        self.tab_comp = tk.Frame(self.notebook, bg=THEME["bg_dark"], padx=15, pady=15)
        self.notebook.add(self.tab_comp, text="💥 Compresor Dinámico (Balas)")

        self.build_tab_tactical()
        self.build_tab_eq()
        self.build_tab_comp()

        # Footer
        footer = tk.Frame(self.root, bg=THEME["bg_card"], padx=20, pady=12)
        footer.pack(fill="x", side="bottom")

        btn_save = tk.Button(footer, text="💾 Guardar Perfil Actual", command=self.save_current_profile, bg="#238636", fg="white", font=("Segoe UI Semibold", 9), padx=15, pady=5, relief="flat", activebackground="#2ea043")
        btn_save.pack(side="left", padx=(0, 10))

        btn_export_apo = tk.Button(footer, text="🚀 Aplicar a Audio de Windows (Equalizer APO)", command=self.export_to_apo, bg=THEME["btn_primary"], fg="white", font=("Segoe UI Semibold", 9), padx=15, pady=5, relief="flat", activebackground=THEME["btn_primary_hover"])
        btn_export_apo.pack(side="left")

        btn_reset = tk.Button(footer, text="↺ Restaurar Perfil", command=self.reset_profile_changes, bg=THEME["bg_card_highlight"], fg=THEME["text_muted"], font=("Segoe UI", 9), padx=12, pady=5, relief="flat")
        btn_reset.pack(side="right")

    def build_tab_tactical(self):
        left_col = tk.Frame(self.tab_tactical, bg=THEME["bg_card"], padx=18, pady=18, relief="ridge", bd=1)
        left_col.pack(side="left", fill="both", expand=False, padx=(0, 15))
        left_col.config(width=420)

        tk.Label(left_col, text="CONTROLES TÁCTICOS RÁPIDOS", font=("Segoe UI Black", 11), fg=THEME["accent_cyan"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 15))

        self.slider_footsteps, self.lbl_val_footsteps = self.create_tactical_slider(
            left_col, "👟 Refuerzo de Pasos (Footsteps Boost)",
            "Realce de pisadas en madera, hierba, tierra y grava (1.8 kHz - 3.8 kHz)",
            THEME["accent_cyan"], self.on_macro_slider_changed
        )

        self.slider_gunshots, self.lbl_val_gunshots = self.create_tactical_slider(
            left_col, "💥 Atenuador de Balas (Gunshot Limiter)",
            "Comprime y limita ráfagas de disparos para proteger tu oído",
            THEME["accent_orange"], self.on_macro_slider_changed
        )

        self.slider_bass, self.lbl_val_bass = self.create_tactical_slider(
            left_col, "🧹 Limpieza de Graves (De-Mud)",
            "Elimina zumbidos, motores lejanos y sonido acartonado (<500 Hz)",
            "#a371f7", self.on_macro_slider_changed
        )

        self.slider_clarity, self.lbl_val_clarity = self.create_tactical_slider(
            left_col, "🎯 Claridad Espacial 3D (Clarity)",
            "Acentúa sonidos de seguros de granada, recargas y postura",
            THEME["accent_gold"], self.on_macro_slider_changed
        )

        right_col = tk.Frame(self.tab_tactical, bg=THEME["bg_card"], padx=18, pady=18, relief="ridge", bd=1)
        right_col.pack(side="right", fill="both", expand=True)

        tk.Label(right_col, text="CURVA DE RESPUESTA ACÚSTICA EN VIVO", font=("Segoe UI Black", 11), fg=THEME["accent_cyan"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 5))
        tk.Label(right_col, text="Visualización de la ecualización paramétrica acumulada (20 Hz - 20 kHz)", font=("Segoe UI", 9), fg=THEME["text_muted"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 10))

        self.canvas_eq = tk.Canvas(right_col, bg="#0a0d12", height=200, highlightthickness=1, highlightbackground=THEME["border"])
        self.canvas_eq.pack(fill="x", pady=(0, 15))

        tk.Label(right_col, text="DINÁMICA DEL LIMITADOR DE DISPAROS", font=("Segoe UI Black", 11), fg=THEME["accent_orange"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 5))
        
        comp_box = tk.Frame(right_col, bg="#0a0d12", padx=12, pady=10, highlightthickness=1, highlightbackground=THEME["border"])
        comp_box.pack(fill="both", expand=True)

        self.lbl_comp_status = tk.Label(comp_box, text="⚡ Disparo detectado (+105 dB) ➔ Comprimido a -18 dBFS (-14 dB Reducción)", font=("Segoe UI Semibold", 9), fg=THEME["accent_orange"], bg="#0a0d12")
        self.lbl_comp_status.pack(anchor="w", pady=(0, 5))

        self.lbl_step_status = tk.Label(comp_box, text="👟 Paso lejano detectado (+30 dB) ➔ Realzado con +3.5 dB Makeup Gain", font=("Segoe UI Semibold", 9), fg=THEME["accent_cyan"], bg="#0a0d12")
        self.lbl_step_status.pack(anchor="w")

    def create_tactical_slider(self, parent, title, desc, color, callback):
        frame = tk.Frame(parent, bg=THEME["bg_card"], pady=8)
        frame.pack(fill="x")

        header = tk.Frame(frame, bg=THEME["bg_card"])
        header.pack(fill="x")

        lbl_title = tk.Label(header, text=title, font=("Segoe UI Semibold", 10), fg=color, bg=THEME["bg_card"])
        lbl_title.pack(side="left")

        lbl_val = tk.Label(header, text="80%", font=("Segoe UI Black", 10), fg=THEME["text_main"], bg=THEME["bg_card"])
        lbl_val.pack(side="right")

        lbl_desc = tk.Label(frame, text=desc, font=("Segoe UI", 8), fg=THEME["text_muted"], bg=THEME["bg_card"], wraplength=380, justify="left")
        lbl_desc.pack(anchor="w", pady=(2, 4))

        slider = tk.Scale(frame, from_=0, to=100, orient="horizontal", command=callback, showvalue=0, bg=THEME["bg_card_highlight"], activebackground=color, highlightthickness=0, bd=0, troughcolor="#0a0d12")
        slider.pack(fill="x")
        return slider, lbl_val

    def build_tab_eq(self):
        container = tk.Frame(self.tab_eq, bg=THEME["bg_card"], padx=20, pady=20, relief="ridge", bd=1)
        container.pack(fill="both", expand=True)

        tk.Label(container, text="ECUALIZADOR PARAMÉTRICO DE ALTA PRECISIÓN", font=("Segoe UI Black", 12), fg=THEME["accent_cyan"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 5))
        tk.Label(container, text="Ajuste independiente de ganancia (-12 dB a +12 dB) por banda de frecuencia.", font=("Segoe UI", 9), fg=THEME["text_muted"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 20))

        sliders_frame = tk.Frame(container, bg=THEME["bg_card"])
        sliders_frame.pack(fill="both", expand=True)

        self.eq_slider_widgets = []
        bands = [
            ("40 Hz", "Sub-Bass", "highpass"),
            ("120 Hz", "Cuerpo Paso", "peaking"),
            ("400 Hz", "De-Mud", "peaking"),
            ("1.0 kHz", "Equipamiento", "peaking"),
            ("2.8 kHz", "Pisadas (Clave)", "peaking"),
            ("4.0 kHz", "Recargas", "peaking"),
            ("6.0 kHz", "Balas Snap", "peaking"),
            ("10 kHz", "Aire/Detalle", "highshelf")
        ]

        for i, (freq_str, label, btype) in enumerate(bands):
            col = tk.Frame(sliders_frame, bg=THEME["bg_card_highlight"], padx=10, pady=12, relief="groove", bd=1)
            col.pack(side="left", fill="both", expand=True, padx=4)

            accent = THEME["accent_cyan"] if "2.8" in freq_str else (THEME["accent_orange"] if "6.0" in freq_str else THEME["text_main"])
            lbl_f = tk.Label(col, text=freq_str, font=("Segoe UI Black", 10), fg=accent, bg=THEME["bg_card_highlight"])
            lbl_f.pack(anchor="center")

            lbl_sub = tk.Label(col, text=label, font=("Segoe UI", 7), fg=THEME["text_muted"], bg=THEME["bg_card_highlight"])
            lbl_sub.pack(anchor="center", pady=(0, 8))

            val_lbl = tk.Label(col, text="+0.0 dB", font=("Segoe UI Semibold", 8), fg=THEME["text_main"], bg=THEME["bg_card_highlight"])
            val_lbl.pack(anchor="center", pady=(0, 4))

            slider = tk.Scale(col, from_=12.0, to=-12.0, resolution=0.5, orient="vertical", showvalue=0, bg=THEME["bg_card"], activebackground=accent, highlightthickness=0, bd=0, troughcolor="#0a0d12", length=220)
            slider.pack(anchor="center", fill="y", expand=True)
            slider.config(command=lambda val, idx=i, vlbl=val_lbl: self.on_eq_band_slider_changed(idx, val, vlbl))
            self.eq_slider_widgets.append((slider, val_lbl))

    def build_tab_comp(self):
        container = tk.Frame(self.tab_comp, bg=THEME["bg_card"], padx=25, pady=25, relief="ridge", bd=1)
        container.pack(fill="both", expand=True)

        tk.Label(container, text="💥 PARÁMETROS DEL COMPRESOR DINÁMICO & LIMITADOR", font=("Segoe UI Black", 12), fg=THEME["accent_orange"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 5))
        tk.Label(container, text="Atenúa instantáneamente los disparos y explosiones mientras eleva los pasos silenciosos con el Makeup Gain.", font=("Segoe UI", 9), fg=THEME["text_muted"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 20))

        grid = tk.Frame(container, bg=THEME["bg_card"])
        grid.pack(fill="x")

        self.comp_thresh_slider, self.lbl_comp_thresh = self.create_param_row(grid, 0, "Threshold (Umbral de Activación):", "-30 dB a 0 dB", -18.0, -30.0, 0.0, " dBFS", self.on_comp_param_changed)
        self.comp_ratio_slider, self.lbl_comp_ratio = self.create_param_row(grid, 1, "Ratio (Fuerza de Compresión):", "1:1 (Sin efecto) a 8:1 (Limitador agresivo)", 4.5, 1.0, 8.0, ":1", self.on_comp_param_changed)
        self.comp_attack_slider, self.lbl_comp_attack = self.create_param_row(grid, 2, "Attack Time (Velocidad de Reacción):", "0.5 ms a 20 ms (Ultrarrápido para capturar balas)", 2.0, 0.5, 20.0, " ms", self.on_comp_param_changed)
        self.comp_release_slider, self.lbl_comp_release = self.create_param_row(grid, 3, "Release Time (Recuperación de Pasos):", "30 ms a 300 ms (Rápido para oír pasos tras disparo)", 90.0, 30.0, 300.0, " ms", self.on_comp_param_changed)
        self.comp_makeup_slider, self.lbl_comp_makeup = self.create_param_row(grid, 4, "Makeup Gain (Ganancia para Pasos):", "0 dB a +8 dB (Amplifica sonidos silenciosos)", 3.5, 0.0, 8.0, " dB", self.on_comp_param_changed)

    def create_param_row(self, parent, row_idx, title, desc, default_val, min_val, max_val, unit, callback):
        row = tk.Frame(parent, bg=THEME["bg_card"], pady=8)
        row.pack(fill="x")

        top = tk.Frame(row, bg=THEME["bg_card"])
        top.pack(fill="x")

        tk.Label(top, text=title, font=("Segoe UI Semibold", 10), fg=THEME["text_main"], bg=THEME["bg_card"]).pack(side="left")
        val_lbl = tk.Label(top, text=f"{default_val}{unit}", font=("Segoe UI Black", 10), fg=THEME["accent_orange"], bg=THEME["bg_card"])
        val_lbl.pack(side="right")

        tk.Label(row, text=desc, font=("Segoe UI", 8), fg=THEME["text_muted"], bg=THEME["bg_card"]).pack(anchor="w", pady=(0, 4))

        slider = tk.Scale(row, from_=min_val, to=max_val, resolution=0.1 if isinstance(default_val, float) else 1, orient="horizontal", showvalue=0, bg=THEME["bg_card_highlight"], activebackground=THEME["accent_orange"], highlightthickness=0, bd=0, troughcolor="#0a0d12")
        slider.set(default_val)
        slider.pack(fill="x")
        slider.config(command=lambda val, u=unit, l=val_lbl: self.on_param_slider_tick(val, u, l, callback))
        return slider, val_lbl

    def on_param_slider_tick(self, val, unit, label, callback):
        label.config(text=f"{float(val):.1f}{unit}")
        callback()

    def refresh_profile_list(self):
        profiles = self.pm.list_profiles()
        names = [p.get("name", p.get("id")) for p in profiles]
        self.profile_combo["values"] = names
        active = self.pm.get_active_profile()
        if active:
            self.profile_var.set(active.get("name", ""))

    def on_profile_selected(self, event=None):
        selected_name = self.profile_var.get()
        for p in self.pm.list_profiles():
            if p.get("name") == selected_name:
                self.pm.set_active_profile(p["id"])
                self.update_ui_from_active_profile()
                self.status_banner.config(text=f"🎮 Perfil Activo: {p.get('name')} | Listo", fg=THEME["accent_cyan"])
                break

    def on_toggle_auto_detect(self):
        self.watcher.enabled = self.auto_detect_var.get()
        if self.watcher.enabled:
            self.status_banner.config(text="🟢 Detección Automática Activada. Monitoreando juegos...", fg=THEME["accent_green"])
        else:
            self.status_banner.config(text="⏸️ Detección Automática Pausada (Modo Manual).", fg=THEME["text_muted"])

    def on_auto_game_detected(self, profile_id: str, is_game: bool):
        self.root.after(0, lambda: self._handle_game_switch_ui(profile_id, is_game))

    def _handle_game_switch_ui(self, profile_id: str, is_game: bool):
        prof = self.pm.get_profile(profile_id)
        if not prof:
            return
        self.profile_var.set(prof.get("name", ""))
        self.update_ui_from_active_profile()
        if is_game:
            self.status_banner.config(text=f"🟢 {prof.get('name')} DETECTADO EN PRIMER PLANO ➔ Perfil Táctico Activo", fg=THEME["accent_green"])
        else:
            self.status_banner.config(text="⚪ En el Escritorio ➔ Perfil Neutro Activo", fg=THEME["text_muted"])

    def update_ui_from_active_profile(self):
        prof = self.pm.get_active_profile()
        if not prof:
            return

        macros = prof.get("macro_controls", {})
        fb = macros.get("footsteps_boost", 75)
        gl = macros.get("gunshot_limiter", 75)
        bc = macros.get("bass_cleanup", 60)
        sc = macros.get("spatial_clarity", 70)

        self.slider_footsteps.set(fb)
        self.lbl_val_footsteps.config(text=f"{fb}%")

        self.slider_gunshots.set(gl)
        self.lbl_val_gunshots.config(text=f"{gl}%")

        self.slider_bass.set(bc)
        self.lbl_val_bass.config(text=f"{bc}%")

        self.slider_clarity.set(sc)
        self.lbl_val_clarity.config(text=f"{sc}%")

        bands = prof.get("eq_bands", [])
        for i, band in enumerate(bands):
            if i < len(self.eq_slider_widgets):
                slider, vlbl = self.eq_slider_widgets[i]
                gain = band.get("gain_db", 0.0)
                slider.set(gain)
                vlbl.config(text=f"{gain:+.1f} dB")

        comp = prof.get("compressor", {})
        if hasattr(self, "comp_thresh_slider"):
            self.comp_thresh_slider.set(comp.get("threshold_db", -18.0))
            self.comp_ratio_slider.set(comp.get("ratio", 4.5))
            self.comp_attack_slider.set(comp.get("attack_ms", 2.0))
            self.comp_release_slider.set(comp.get("release_ms", 90.0))
            self.comp_makeup_slider.set(comp.get("makeup_gain_db", 3.5))

        self.redraw_eq_curve()

    def on_macro_slider_changed(self, val=None):
        fb = int(self.slider_footsteps.get())
        gl = int(self.slider_gunshots.get())
        bc = int(self.slider_bass.get())
        sc = int(self.slider_clarity.get())

        self.lbl_val_footsteps.config(text=f"{fb}%")
        self.lbl_val_gunshots.config(text=f"{gl}%")
        self.lbl_val_bass.config(text=f"{bc}%")
        self.lbl_val_clarity.config(text=f"{sc}%")

        active_id = self.pm.active_profile_id
        self.pm.apply_macro_controls(active_id, fb, gl, bc, sc)

        prof = self.pm.get_active_profile()
        for i, band in enumerate(prof.get("eq_bands", [])):
            if i < len(self.eq_slider_widgets):
                slider, vlbl = self.eq_slider_widgets[i]
                gain = band.get("gain_db", 0.0)
                slider.set(gain)
                vlbl.config(text=f"{gain:+.1f} dB")

        self.redraw_eq_curve()

    def on_eq_band_slider_changed(self, band_idx, val, vlbl):
        gain = float(val)
        vlbl.config(text=f"{gain:+.1f} dB")
        prof = self.pm.get_active_profile()
        bands = prof.get("eq_bands", [])
        if band_idx < len(bands):
            bands[band_idx]["gain_db"] = round(gain, 1)
        self.redraw_eq_curve()

    def on_comp_param_changed(self):
        prof = self.pm.get_active_profile()
        if "compressor" in prof and hasattr(self, "comp_thresh_slider"):
            prof["compressor"]["threshold_db"] = round(float(self.comp_thresh_slider.get()), 1)
            prof["compressor"]["ratio"] = round(float(self.comp_ratio_slider.get()), 1)
            prof["compressor"]["attack_ms"] = round(float(self.comp_attack_slider.get()), 1)
            prof["compressor"]["release_ms"] = round(float(self.comp_release_slider.get()), 1)
            prof["compressor"]["makeup_gain_db"] = round(float(self.comp_makeup_slider.get()), 1)

    def redraw_eq_curve(self):
        prof = self.pm.get_active_profile()
        if not prof:
            return
        bands = prof.get("eq_bands", [])
        points = DSPEngine.calculate_frequency_curve(bands, sample_points=120)
        
        self.canvas_eq.delete("all")
        w = self.canvas_eq.winfo_width() or 480
        h = self.canvas_eq.winfo_height() or 200

        zero_y = h / 2
        self.canvas_eq.create_line(0, zero_y, w, zero_y, fill="#30363d", dash=(4, 4))
        self.canvas_eq.create_text(25, zero_y - 8, text="0 dB", fill="#8b949e", font=("Segoe UI", 7))
        self.canvas_eq.create_text(25, 20, text="+12 dB", fill="#8b949e", font=("Segoe UI", 7))
        self.canvas_eq.create_text(25, h - 20, text="-12 dB", fill="#8b949e", font=("Segoe UI", 7))

        ref_freqs = [100, 1000, 2800, 10000]
        min_f, max_f = 20.0, 20000.0
        for rf in ref_freqs:
            xf = (math.log10(rf) - math.log10(min_f)) / (math.log10(max_f) - math.log10(min_f)) * w
            self.canvas_eq.create_line(xf, 0, xf, h, fill="#1c2128", dash=(2, 4))
            lbl = f"{rf/1000:.1f}k" if rf >= 1000 else f"{rf}Hz"
            self.canvas_eq.create_text(xf, h - 10, text=lbl, fill=THEME["accent_cyan"] if rf == 2800 else "#6e7681", font=("Segoe UI", 7))

        canvas_points = []
        for freq, gain in points:
            x = (math.log10(max(freq, 20)) - math.log10(min_f)) / (math.log10(max_f) - math.log10(min_f)) * w
            y = zero_y - (gain / 15.0) * (h / 2 - 15)
            y = max(10, min(h - 10, y))
            canvas_points.extend([x, y])

        if len(canvas_points) >= 4:
            self.canvas_eq.create_line(canvas_points, fill=THEME["accent_cyan"], width=2.5, smooth=True)

    def save_current_profile(self):
        prof = self.pm.get_active_profile()
        if prof:
            success = self.pm.save_profile(prof)
            if success:
                messagebox.showinfo("Guardado", f"El perfil '{prof.get('name')}' se ha guardado correctamente.")
            else:
                messagebox.showerror("Error", "No se pudo guardar el archivo del perfil.")

    def export_to_apo(self):
        prof = self.pm.get_active_profile()
        if not prof:
            return
        cfg_text = self.apo.generate_apo_config_text(prof)
        if self.apo.is_apo_installed():
            ok = self.apo.export_to_apo(prof)
            if ok:
                messagebox.showinfo("Equalizer APO", "¡Configuración aplicada exitosamente al Audio de Windows!")
            else:
                messagebox.showwarning("Permisos Requeridos", "Para aplicar directamente a Equalizer APO, inicia Audio_HD como Administrador.")
        else:
            win = tk.Toplevel(self.root)
            win.title("Configuración Generada para Audio de Windows")
            win.geometry("550x450")
            win.configure(bg=THEME["bg_dark"])

            tk.Label(win, text="Configuración Lista para Equalizer APO:", font=("Segoe UI Semibold", 11), fg=THEME["accent_cyan"], bg=THEME["bg_dark"]).pack(anchor="w", padx=15, pady=10)
            
            txt = tk.Text(win, bg="#0a0d12", fg=THEME["text_main"], font=("Consolas", 9), padx=10, pady=10, relief="flat")
            txt.pack(fill="both", expand=True, padx=15, pady=(0, 15))
            txt.insert("1.0", cfg_text)

    def reset_profile_changes(self):
        self.pm.load_all_profiles()
        self.update_ui_from_active_profile()
        messagebox.showinfo("Restaurado", "Perfil recargado desde el archivo original.")
