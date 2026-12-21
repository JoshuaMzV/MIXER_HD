"""Comprueba render WAV, duración, bypass y cadenas audibles con una entrada temporal."""
import math
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import wave


def float_samples(path):
    data = path.read_bytes()
    assert data[:4] == b"RIFF" and data[8:12] == b"WAVE"
    offset = 12
    while offset + 8 <= len(data):
        label, length = struct.unpack_from("<4sI", data, offset)
        body = offset + 8
        if label == b"data":
            return struct.unpack_from(f"<{length // 4}f", data, body)
        offset = body + length + (length & 1)
    raise AssertionError("Falta el bloque WAV data")


def check(cli):
    with tempfile.TemporaryDirectory() as temp:
        source = Path(temp) / "entrada é.wav"
        output = Path(temp) / "salida é.wav"
        samples = [round(12000 * math.sin(2 * math.pi * i / 48)) for i in range(24000)]
        with wave.open(str(source), "wb") as wav:
            wav.setparams((1, 2, 48000, 0, "NONE", "not compressed"))
            wav.writeframes(struct.pack(f"<{len(samples)}h", *samples))

        subprocess.run([cli, source, output, "--bypass"], check=True)
        dry = float_samples(output)
        assert dry == tuple(value / 32768 for value in samples)
        for preset in ("competitive-fps", "immersive", "music-flat", "voice-clean", "voice-broadcast"):
            subprocess.run([cli, source, output, "--preset", preset], check=True)
            wet = float_samples(output)
            assert len(wet) == len(dry)
            if preset == "music-flat":
                assert wet == dry
            else:
                assert sum((a - b) ** 2 for a, b in zip(dry, wet)) / len(dry) > 1e-6
        assert subprocess.run([cli, source, source], capture_output=True).returncode != 0


if __name__ == "__main__":
    check(sys.argv[1])
