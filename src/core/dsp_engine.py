"""
Audio_HD - DSP Engine & Transfer Function Calculator
"""
import math
from typing import List, Dict, Tuple

class DSPEngine:
    @staticmethod
    def calculate_peaking_eq_gain(freq: float, center_freq: float, gain_db: float, q: float) -> float:
        if gain_db == 0 or freq <= 0 or center_freq <= 0:
            return 0.0
        octaves = math.log2(freq / center_freq)
        bandwidth = 1.0 / max(q, 0.1)
        attenuation = math.exp(-0.5 * (octaves / (bandwidth * 0.5)) ** 2)
        return gain_db * attenuation

    @staticmethod
    def calculate_highpass_gain(freq: float, cutoff_freq: float, slope_db_oct: float = 12.0) -> float:
        if freq >= cutoff_freq:
            return 0.0
        if freq <= 0:
            return -60.0
        octaves_below = math.log2(cutoff_freq / max(freq, 1.0))
        return -min(60.0, octaves_below * slope_db_oct)

    @staticmethod
    def calculate_frequency_curve(eq_bands: List[Dict], sample_points: int = 100) -> List[Tuple[float, float]]:
        min_freq = 20.0
        max_freq = 20000.0
        points = []
        for i in range(sample_points):
            factor = i / (sample_points - 1)
            freq = min_freq * math.pow(max_freq / min_freq, factor)
            total_gain = 0.0
            for band in eq_bands:
                f_center = band.get("freq", 1000)
                gain = band.get("gain_db", 0.0)
                q = band.get("q", 1.0)
                btype = band.get("type", "peaking")
                if btype == "highpass":
                    total_gain += DSPEngine.calculate_highpass_gain(freq, f_center)
                elif btype == "highshelf":
                    if freq >= f_center:
                        total_gain += gain
                    else:
                        transition = max(0.0, 1.0 - math.log2(f_center / max(freq, 1.0)))
                        total_gain += gain * transition
                else:
                    total_gain += DSPEngine.calculate_peaking_eq_gain(freq, f_center, gain, q)
            points.append((freq, total_gain))
        return points

    @staticmethod
    def compute_compressor_output(input_db: float, threshold_db: float, ratio: float, makeup_gain_db: float) -> Tuple[float, float]:
        if ratio <= 1.0 or input_db <= threshold_db:
            gain_reduction = 0.0
            output_db = input_db + makeup_gain_db
        else:
            overshoot = input_db - threshold_db
            compressed_overshoot = overshoot / ratio
            output_db = threshold_db + compressed_overshoot + makeup_gain_db
            gain_reduction = overshoot - compressed_overshoot
        return output_db, gain_reduction
