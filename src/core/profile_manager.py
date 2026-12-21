"""
Audio_HD - Profile Manager
"""
import os
import json
from typing import Dict, List, Optional

class ProfileManager:
    def __init__(self, profiles_dir: str):
        self.profiles_dir = profiles_dir
        self.profiles: Dict[str, dict] = {}
        self.active_profile_id: str = "arena_breakout"
        self.load_all_profiles()

    def load_all_profiles(self):
        self.profiles.clear()
        if not os.path.exists(self.profiles_dir):
            os.makedirs(self.profiles_dir, exist_ok=True)
            return
        for fname in os.listdir(self.profiles_dir):
            if fname.endswith(".json"):
                fpath = os.path.join(self.profiles_dir, fname)
                try:
                    with open(fpath, "r", encoding="utf-8") as f:
                        data = json.load(f)
                        pid = data.get("id", os.path.splitext(fname)[0])
                        self.profiles[pid] = data
                except Exception as e:
                    print(f"Error cargando perfil {fname}: {e}")

    def get_profile(self, profile_id: str) -> Optional[dict]:
        return self.profiles.get(profile_id)

    def get_active_profile(self) -> dict:
        return self.profiles.get(self.active_profile_id, list(self.profiles.values())[0] if self.profiles else {})

    def set_active_profile(self, profile_id: str) -> bool:
        if profile_id in self.profiles:
            self.active_profile_id = profile_id
            return True
        return False

    def list_profiles(self) -> List[dict]:
        return list(self.profiles.values())

    def save_profile(self, profile_data: dict) -> bool:
        pid = profile_data.get("id")
        if not pid:
            return False
        self.profiles[pid] = profile_data
        fpath = os.path.join(self.profiles_dir, f"{pid}.json")
        try:
            with open(fpath, "w", encoding="utf-8") as f:
                json.dump(profile_data, f, indent=4, ensure_ascii=False)
            return True
        except Exception as e:
            print(f"Error guardando perfil {pid}: {e}")
            return False

    def apply_macro_controls(self, profile_id: str, footsteps: int, gunshot_limiter: int, bass_clean: int, clarity: int):
        prof = self.profiles.get(profile_id)
        if not prof:
            return
        prof["macro_controls"] = {
            "footsteps_boost": footsteps,
            "gunshot_limiter": gunshot_limiter,
            "bass_cleanup": bass_clean,
            "spatial_clarity": clarity
        }
        footsteps_gain = (footsteps / 100.0) * 7.0
        gunshot_cut = -(gunshot_limiter / 100.0) * 5.0
        comp_thresh = -10.0 - (gunshot_limiter / 100.0) * 14.0
        comp_ratio = 2.0 + (gunshot_limiter / 100.0) * 4.0
        makeup = 1.0 + (gunshot_limiter / 100.0) * 3.5

        sub_cut = -(bass_clean / 100.0) * 12.0
        mud_cut = -(bass_clean / 100.0) * 4.5
        clarity_1k = (clarity / 100.0) * 2.5
        clarity_4k = (clarity / 100.0) * 4.5

        for band in prof.get("eq_bands", []):
            freq = band.get("freq")
            if freq == 40:
                band["gain_db"] = round(sub_cut, 1)
            elif freq == 400:
                band["gain_db"] = round(mud_cut, 1)
            elif freq == 1000:
                band["gain_db"] = round(clarity_1k, 1)
            elif freq == 2800:
                band["gain_db"] = round(footsteps_gain, 1)
            elif freq == 4000:
                band["gain_db"] = round(clarity_4k, 1)
            elif freq == 6000:
                band["gain_db"] = round(gunshot_cut, 1)

        if "compressor" in prof:
            prof["compressor"]["threshold_db"] = round(comp_thresh, 1)
            prof["compressor"]["ratio"] = round(comp_ratio, 1)
            prof["compressor"]["makeup_gain_db"] = round(makeup, 1)
            prof["compressor"]["enabled"] = gunshot_limiter > 0
