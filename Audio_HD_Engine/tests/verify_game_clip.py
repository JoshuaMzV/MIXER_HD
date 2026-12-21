"""Mide F3 en una grabación estéreo con múltiples segmentos de pasos y disparos."""

import argparse
import math
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory


def segment(text):
    try:
        start, end = (int(value) for value in text.split(":"))
        if start >= 0 and end - start >= 400:
            return start, end
    except ValueError:
        pass
    raise argparse.ArgumentTypeError("Usa inicio_ms:fin_ms con al menos 400 ms de audio.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("clip", type=Path)
    parser.add_argument("--pasos", type=segment, action="append", required=True, help="Segmento inicio_ms:fin_ms (mínimo 3)")
    parser.add_argument("--disparos", type=segment, action="append", required=True, help="Segmento inicio_ms:fin_ms (mínimo 3)")
    args = parser.parse_args()

    if len(args.pasos) < 3 or len(args.disparos) < 3:
        parser.error("Se requieren al menos 3 segmentos de --pasos y 3 de --disparos.")
    for s_start, s_end in args.pasos:
        for d_start, d_end in args.disparos:
            if max(s_start, d_start) < min(s_end, d_end):
                parser.error("Los segmentos de pasos y disparos no deben solaparse.")

    cli = str(args.cli.resolve())
    clip = str(args.clip.resolve())

    def lufs(path, span=()):
        span_args = [str(span[0]), str(span[1])] if span else []
        return float(subprocess.check_output([cli, "--lufs", str(path), *span_args], text=True))

    def group_lufs(path, spans):
        total_duration = 0
        total_energy = 0.0
        for start, end in spans:
            duration = end - start
            val = lufs(path, (start, end))
            total_duration += duration
            total_energy += duration * math.pow(10.0, val / 10.0)
        return 10.0 * math.log10(total_energy / total_duration)

    with TemporaryDirectory() as temp:
        wet = Path(temp) / "procesado.wav"
        dry = Path(temp) / "bypass.wav"
        subprocess.run([cli, clip, str(wet), "--preset", "competitive-fps"], check=True)
        subprocess.run([cli, clip, str(dry), "--preset", "competitive-fps", "--bypass"], check=True)
        step_gain = group_lufs(wet, args.pasos) - group_lufs(dry, args.pasos)
        shot_gain = group_lufs(wet, args.disparos) - group_lufs(dry, args.disparos)
        relative_gain = step_gain - shot_gain
        loudness_difference = lufs(wet) - lufs(dry)
        print(f"n_pasos={len(args.pasos)} n_disparos={len(args.disparos)}")
        print(f"pasos={step_gain:+.2f} LU disparos={shot_gain:+.2f} LU")
        print(f"realce_relativo={relative_gain:+.2f} dB delta_ab={loudness_difference:+.2f} LU")
        return 0 if relative_gain >= 6.0 and abs(loudness_difference) <= 0.5 else 1


if __name__ == "__main__":
    raise SystemExit(main())
