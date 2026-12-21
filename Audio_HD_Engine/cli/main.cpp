#include "presets.hpp"

#define DR_WAV_IMPLEMENTATION
#include <dr_wav.h>

#include <algorithm>
#include <charconv>
#include <cmath>
#include <filesystem>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

namespace {

struct Reader {
    drwav wav{};
    explicit Reader(const std::filesystem::path& path) {
#ifdef _WIN32
        const bool opened = drwav_init_file_w(&wav, path.c_str(), nullptr);
#else
        const bool opened = drwav_init_file(&wav, path.c_str(), nullptr);
#endif
        if (!opened) throw std::runtime_error("No se pudo abrir el WAV de entrada");
    }
    ~Reader() { drwav_uninit(&wav); }
};

struct Writer {
    drwav wav{};
    Writer(const std::filesystem::path& path, unsigned channels, unsigned rate, drwav_uint64 frames) {
        const drwav_data_format format{drwav_container_riff, DR_WAVE_FORMAT_IEEE_FLOAT, channels, rate, 32};
#ifdef _WIN32
        const bool opened = drwav_init_file_write_sequential_pcm_frames_w(&wav, path.c_str(), &format, frames, nullptr);
#else
        const bool opened = drwav_init_file_write_sequential_pcm_frames(&wav, path.c_str(), &format, frames, nullptr);
#endif
        if (!opened) throw std::runtime_error("No se pudo crear el WAV de salida");
        open_ = true;
    }
    ~Writer() { if (open_) drwav_uninit(&wav); }

    void finish() {
        open_ = false;
        if (drwav_uninit(&wav) != DRWAV_SUCCESS) throw std::runtime_error("Error al finalizar la salida");
    }

private:
    bool open_ = false;
};

void render(const std::filesystem::path& input, const std::filesystem::path& output,
            std::string_view preset, bool bypass) {
    if (std::filesystem::weakly_canonical(input) == std::filesystem::weakly_canonical(output) ||
        (std::filesystem::exists(output) && std::filesystem::equivalent(input, output)))
        throw std::invalid_argument("La entrada y la salida deben ser archivos distintos");

    Reader reader(input);
    const unsigned channels = reader.wav.channels;
    audiohd::Chain chain(reader.wav.sampleRate, channels, audiohd::referencePreset(preset));
    chain.setBypass(bypass);
    const auto frames = reader.wav.totalPCMFrameCount;
    if (frames > (0xffffffffULL - 64) / (channels * sizeof(float)))
        throw std::invalid_argument("La salida supera el tamaño máximo del formato RIFF WAV");
    Writer writer(output, channels, reader.wav.sampleRate, frames);
    constexpr unsigned block = 512;
    std::vector<float> samples(block * channels);
    drwav_uint64 written = 0;
    unsigned skip = chain.latencyFrames();
    unsigned tail = skip;
    while (written < frames) {
        auto count = drwav_read_pcm_frames_f32(&reader.wav, block, samples.data());
        if (count == 0 && tail > 0) {
            count = std::min(block, tail);
            tail -= static_cast<unsigned>(count);
            std::fill_n(samples.begin(), count * channels, 0.0f);
        }
        if (count == 0) throw std::runtime_error("WAV de entrada truncado");
        chain.process(samples.data(), samples.data(), static_cast<std::size_t>(count));
        const auto discard = std::min<drwav_uint64>(skip, count);
        skip -= static_cast<unsigned>(discard);
        const auto keep = std::min(frames - written, count - discard);
        if (drwav_write_pcm_frames(&writer.wav, keep, samples.data() + discard * channels) != keep)
            throw std::runtime_error("Error al escribir el WAV de salida");
        written += keep;
    }
    writer.finish();
}

std::uint64_t milliseconds(std::string_view text) {
    std::uint64_t result = 0;
    const auto parsed = std::from_chars(text.data(), text.data() + text.size(), result);
    if (parsed.ec != std::errc{} || parsed.ptr != text.data() + text.size() || result > 86400000)
        throw std::invalid_argument("El tiempo debe expresarse como milisegundos enteros entre 0 y 86400000.");
    return result;
}

void printLoudness(const std::filesystem::path& path, std::uint64_t startMs, std::uint64_t endMs) {
    Reader reader(path);
    const auto channels = reader.wav.channels;
    const auto rate = reader.wav.sampleRate;
    audiohd::LoudnessMeter meter(rate, channels);
    const auto first = startMs * rate / 1000;
    const auto last = endMs ? endMs * rate / 1000 : reader.wav.totalPCMFrameCount;
    if (last <= first || last > reader.wav.totalPCMFrameCount || last - first < 4 * ((rate + 5) / 10))
        throw std::invalid_argument("Selecciona al menos 400 ms dentro del WAV.");
    if (!drwav_seek_to_pcm_frame(&reader.wav, first)) throw std::runtime_error("No se pudo buscar el inicio del segmento.");
    constexpr unsigned block = 512;
    std::vector<float> samples(block * channels);
    for (auto remaining = last - first; remaining > 0;) {
        const auto frames = std::min<drwav_uint64>(block, remaining);
        if (drwav_read_pcm_frames_f32(&reader.wav, frames, samples.data()) != frames)
            throw std::runtime_error("WAV truncado en el segmento indicado.");
        for (drwav_uint64 i = 0; i < frames; ++i) meter.process(samples.data() + i * channels);
        remaining -= frames;
    }
    const auto lufs = meter.integratedLufs();
    if (!std::isfinite(lufs)) throw std::runtime_error("El segmento no tiene señal suficiente para medir LUFS.");
    std::cout << lufs << '\n';
}

} // namespace

#ifdef _WIN32
int wmain(int argc, wchar_t** argv) {
    const auto argument = [&](int index) { return std::filesystem::path(argv[index]).string(); };
#else
int main(int argc, char** argv) {
    const auto argument = [&](int index) { return std::string(argv[index]); };
#endif
    try {
        if (argc >= 2 && argument(1) == "--lufs") {
            if (argc != 3 && argc != 5)
                throw std::invalid_argument("Uso: audiohd_cli --lufs entrada.wav [inicio_ms fin_ms]");
            const auto start = argc == 5 ? milliseconds(argument(3)) : 0;
            const auto end = argc == 5 ? milliseconds(argument(4)) : 0;
            if (argc == 5 && end <= start) throw std::invalid_argument("El final debe ser posterior al inicio.");
            printLoudness(argv[2], start, end);
            return 0;
        }
        std::string preset = "competitive-fps";
        bool bypass = false;
        if (argc < 3)
            throw std::invalid_argument("Uso: audiohd_cli entrada.wav salida.wav [--preset X] [--bypass]");
        for (int i = 3; i < argc; ++i) {
            if (argument(i) == "--preset" && i + 1 < argc) preset = argument(++i);
            else if (argument(i) == "--bypass") bypass = true;
            else throw std::invalid_argument("Opción desconocida o incompleta: " + argument(i));
        }
        render(argv[1], argv[2], preset, bypass);
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
