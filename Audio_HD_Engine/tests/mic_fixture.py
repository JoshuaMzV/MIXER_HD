"""Mide voz y ruido en una mezcla reproducible y guarda su espectrograma."""
import argparse
from pathlib import Path
import struct
import subprocess
from tempfile import TemporaryDirectory
import wave

import numpy as np
from PIL import Image, ImageDraw

RATE = 48_000


def read_wave(path):
    raw = path.read_bytes()
    if raw[:4] != b"RIFF" or raw[8:12] != b"WAVE":
        raise ValueError("Se requiere WAV RIFF")
    fmt = None
    data = None
    pos = 12
    while pos + 8 <= len(raw):
        tag, size = struct.unpack_from("<4sI", raw, pos)
        start = pos + 8
        if tag == b"fmt ":
            fmt = struct.unpack_from("<HHIIHH", raw, start)
        if tag == b"data":
            data = raw[start:start + size]
        pos = start + size + (size & 1)
    if fmt is None or data is None:
        raise ValueError("WAV sin formato o muestras")
    encoding, channels, rate, _, _, bits = fmt
    if encoding == 1 and bits == 16:
        values = np.frombuffer(data, "<i2").astype(np.float32) / 32768
    elif encoding == 3 and bits == 32:
        values = np.frombuffer(data, "<f4")
    else:
        raise ValueError("Se requieren muestras PCM16 o float32")
    mono = values.reshape(-1, channels).mean(axis=1)
    if rate != RATE:
        mono = np.interp(np.arange(round(mono.size * RATE / rate)) * rate / RATE,
                         np.arange(mono.size), mono)
    return mono


def synthesize(path):
    command = r"""
param($Path)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech
$voice = New-Object System.Speech.Synthesis.SpeechSynthesizer
$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(
    48000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen,
    [System.Speech.AudioFormat.AudioChannel]::Mono)
$voice.SetOutputToWaveFile($Path, $format)
$voice.Speak('Set your microphone at a comfortable distance. A clear voice keeps its quiet syllables and the ends of words. Now compare this voice with the keyboard and the fan in the background.')
$voice.Dispose()
"""
    script = path.with_suffix(".ps1")
    script.write_text(command, encoding="utf-8")
    subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(script), str(path)],
                   check=True)


def rms(signal):
    return max(float(np.sqrt(np.mean(np.square(signal)))), 1e-12)


def build_mix(spoken):
    spoken = spoken.astype(np.float64)
    if not np.isfinite(spoken).all() or np.max(np.abs(spoken)) < 1e-4:
        raise ValueError("El archivo de voz está vacío")
    audible = np.flatnonzero(np.abs(spoken) > np.max(np.abs(spoken)) / 50)
    spoken = spoken[audible[0]:audible[-1] + 1]
    spoken *= min(0.076 / rms(spoken), 0.65 / np.max(np.abs(spoken)))
    voice = np.pad(spoken, (3 * RATE, 3 * RATE))
    time = np.arange(voice.size) / RATE
    generator = np.random.default_rng(20261126)
    noise = sum(gain * np.sin(2 * np.pi * frequency * time) for frequency, gain in
                ((115, 0.008), (230, 0.006), (345, 0.004), (891, 0.002)))
    noise += 0.003 * generator.normal(size=voice.size)
    key_length = RATE // 18
    key_time = np.arange(key_length)
    for start in np.linspace(RATE, voice.size - RATE, 35, dtype=int):
        noise[start:start + key_length] += (
            0.047 * generator.normal(size=key_length) * np.exp(-key_time / (RATE * 0.007)))
    return voice, np.clip(voice + noise, -0.99, 0.99)


def plot(noisy, processed, path):
    width, height, fft_size = 990, 194, 1024
    panels = Image.new("RGB", (width, height * 2 + 100), "#141b22")
    draw = ImageDraw.Draw(panels)
    palette = np.array(((17, 28, 41), (33, 104, 122), (126, 209, 174), (255, 218, 126)))
    for index, (label, signal) in enumerate((("Entrada / voz, ventilador y teclado",
                                              noisy), ("Salida / RNNoise, AGC2 y DSP", processed))):
        starts = np.linspace(0, signal.size - fft_size, width - 72, dtype=int)
        frames = signal[starts[:, None] + np.arange(fft_size)]
        magnitude = np.abs(np.fft.rfft(frames * np.hanning(fft_size))) / (fft_size / 2)
        limit = int(8000 * fft_size / RATE) + 1
        db = np.clip((20 * np.log10(np.maximum(magnitude[:, :limit], 1e-9)) + 90) / 75, 0, 1)
        colors = np.stack([np.interp(db, [0, .35, .7, 1], palette[:, band]) for band in range(3)], -1)
        image = Image.fromarray(colors.transpose(1, 0, 2)[::-1].astype(np.uint8))
        offset = 34 + index * (height + 47)
        panels.paste(image.resize((width - 72, height)), (55, offset))
        draw.text((55, offset - 23), label, fill="#e7edf3")
        for khz in (0, 2, 4, 6, 8):
            draw.text((10, offset + round((8 - khz) * (height - 12) / 8)), f"{khz} kHz", fill="#b3c2cf")
        for t in range(0, signal.size // RATE, 2):
            x = 55 + round((width - 72) * t * RATE / signal.size)
            draw.text((x, offset + height + 5), f"{t} s", fill="#b3c2cf")
    panels.save(path)


def write_pcm16(path, signal):
    with wave.open(str(path), "wb") as writer:
        writer.setparams((1, 2, RATE, 0, "NONE", "not compressed"))
        writer.writeframes(np.round(np.clip(signal, -1, 1) * 32767).astype("<i2").tobytes())


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("engine", type=Path)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--voice", type=Path)
    args = parser.parse_args()
    output = args.directory.resolve()
    output.mkdir(parents=True, exist_ok=True)
    voice_file = args.voice or output / "speech.wav"
    if args.voice is None:
        synthesize(voice_file)
    voice, noisy = build_mix(read_wave(voice_file))

    input_file, processed_file = output / "entrada.wav", output / "salida.wav"
    write_pcm16(input_file, noisy)
    with TemporaryDirectory(dir=output) as work:
        rendered = Path(work) / "render.wav"
        subprocess.run([str(args.engine.resolve()), "--render", str(input_file), str(rendered)], check=True)
        processed = read_wave(rendered)
    if processed.size != noisy.size or not np.isfinite(processed).all():
        raise AssertionError("La salida no tiene la duración o el formato esperado")
    write_pcm16(processed_file, processed)
    processed = read_wave(processed_file)
    windows = noisy.size // 960
    levels = lambda x: np.sqrt(np.mean(x[:windows * 960].reshape(windows, 960)**2, axis=1))
    # Las pausas externas tienen ruido realista pero ninguna muestra de voz.
    quiet = np.r_[np.arange(50, 140), np.arange(windows - 145, windows - 5)]
    attenuation = 20 * np.log10(rms(levels(noisy)[quiet]) / rms(levels(processed)[quiet]))
    reference = levels(voice)
    active = reference > 10**(-32 / 20)
    retention = np.mean(levels(processed)[active] >= reference[active] * 0.25)
    plot(noisy, processed, output / "mic_spectrogram.png")
    print(f"silence_attenuation_db={attenuation:.2f} active_voice_windows_retained={retention:.3%}")
    if attenuation < 20 or retention < 0.95:
        raise AssertionError("La prueba de ruido o continuidad de la voz no alcanza el objetivo")


if __name__ == "__main__":
    main()
