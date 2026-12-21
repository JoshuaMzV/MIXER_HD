"""
Audio_HD - Equalizer APO Integration
"""
import os
from typing import Dict, Optional

class APOManager:
    DEFAULT_APO_PATHS = [
        r"C:\Program Files\EqualizerAPO\config\config.txt",
        r"C:\Program Files (x86)\EqualizerAPO\config\config.txt"
    ]

    def __init__(self, custom_path: Optional[str] = None):
        self.config_path = custom_path or self._detect_apo_path()

    def _detect_apo_path(self) -> Optional[str]:
        for path in self.DEFAULT_APO_PATHS:
            if os.path.exists(os.path.dirname(path)):
                return path
        return self.DEFAULT_APO_PATHS[0]

    def is_apo_installed(self) -> bool:
        return self.config_path is not None and os.path.exists(os.path.dirname(self.config_path))

    def generate_apo_config_text(self, profile: Dict) -> str:
        pname = profile.get("name", "Custom Profile")
        lines = [
            f"# ========================================================",
            f"# Audio_HD - Tactical Audio Profile: {pname}",
            f"# 100% Anti-Cheat Compliant (OS Level Audio Processing)",
            f"# ========================================================",
            ""
        ]
        max_boost = max([b.get("gain_db", 0) for b in profile.get("eq_bands", [])] + [0])
        preamp_val = -round(max(0.0, max_boost * 0.4), 1)
        lines.append(f"Preamp: {preamp_val} dB")
        lines.append("")
        lines.append("# --- Ecualización Táctica Multibanda ---")
        for i, band in enumerate(profile.get("eq_bands", []), start=1):
            freq = band.get("freq", 1000)
            gain = band.get("gain_db", 0.0)
            q = band.get("q", 1.0)
            btype = band.get("type", "peaking")
            label = band.get("label", f"Band {i}")
            if btype == "highpass":
                lines.append(f"# {label}")
                lines.append(f"Filter {i}: ON HP Fc {freq} Hz")
            elif btype == "highshelf":
                lines.append(f"# {label}")
                lines.append(f"Filter {i}: ON HSC 6 dB Fc {freq} Hz Gain {gain:+.1f} dB")
            elif btype == "lowshelf":
                lines.append(f"# {label}")
                lines.append(f"Filter {i}: ON LSC 6 dB Fc {freq} Hz Gain {gain:+.1f} dB")
            else:
                lines.append(f"# {label}")
                lines.append(f"Filter {i}: ON PK Fc {freq} Hz Gain {gain:+.1f} dB Q {q:.2f}")

        comp = profile.get("compressor", {})
        if comp.get("enabled", False):
            lines.append("")
            lines.append("# --- Compresor Dinámico Inteligente (Atenuador de Disparos) ---")
            lines.append(f"# Threshold: {comp.get('threshold_db')} dBFS | Ratio: {comp.get('ratio')}:1 | Attack: {comp.get('attack_ms')}ms | Release: {comp.get('release_ms')}ms")
        return "\n".join(lines) + "\n"

    def export_to_apo(self, profile: Dict) -> bool:
        if not self.config_path:
            return False
        try:
            config_text = self.generate_apo_config_text(profile)
            os.makedirs(os.path.dirname(self.config_path), exist_ok=True)
            with open(self.config_path, "w", encoding="utf-8") as f:
                f.write(config_text)
            return True
        except Exception as e:
            print(f"Error exportando a Equalizer APO: {e}")
            return False
