#include "ipc_server.hpp"
#include "wasapi.hpp"
#include "sample_tools.hpp"

#define DR_WAV_IMPLEMENTATION
#include <dr_wav.h>
#include <fcntl.h>
#include <io.h>
#include <windows.h>

#include <algorithm>
#include <array>
#include <filesystem>
#include <iostream>
#include <stdexcept>
#include <string_view>

namespace {

using namespace audiohd::engine;

struct WavReader {
    drwav wav{};
    explicit WavReader(const std::filesystem::path& path) {
        if (!drwav_init_file_w(&wav, path.c_str(), nullptr))
            throw std::runtime_error("No se pudo leer el WAV de entrada");
    }
    ~WavReader() { drwav_uninit(&wav); }
};

struct WavWriter {
    drwav wav{};
    bool open = false;
    WavWriter(const std::filesystem::path& path, drwav_uint64 frames) {
        const drwav_data_format format{drwav_container_riff, DR_WAVE_FORMAT_IEEE_FLOAT, 1, micRate, 32};
        if (!drwav_init_file_write_sequential_pcm_frames_w(&wav, path.c_str(), &format, frames, nullptr))
            throw std::runtime_error("No se pudo crear el WAV");
        open = true;
    }
    ~WavWriter() { if (open) drwav_uninit(&wav); }

    void finish() {
        open = false;
        if (drwav_uninit(&wav) != DRWAV_SUCCESS) throw std::runtime_error("No se pudo finalizar el WAV");
    }
};

void renderMic(const std::filesystem::path& input, const std::filesystem::path& output, MicSettings settings) {
    if (std::filesystem::weakly_canonical(input) == std::filesystem::weakly_canonical(output) ||
        (std::filesystem::exists(output) && std::filesystem::equivalent(input, output)))
        throw std::invalid_argument("La entrada y la salida deben ser distintas");

    WavReader reader(input);
    auto& wav = reader.wav;
    if (wav.sampleRate != micRate || wav.channels < 1 || wav.channels > 2)
        throw std::invalid_argument("--render requiere WAV mono o estéreo a 48 kHz");
    const auto frames = wav.totalPCMFrameCount;
    if (frames > (0xffffffffULL - 64) / sizeof(float))
        throw std::invalid_argument("La salida supera el límite de RIFF WAV");

    MicPipeline pipeline(settings);
    WavWriter writer(output, frames);
    ActiveChannel channelSelector(wav.channels);
    std::array<float, 2 * blockSize> samples{};
    drwav_uint64 read = 0, written = 0;
    unsigned skip = pipeline.latencyFrames();
    while (written < frames) {
        const auto toRead = std::min<drwav_uint64>(blockSize, frames - read);
        if (toRead && drwav_read_pcm_frames_f32(&wav, toRead, samples.data()) != toRead)
            throw std::runtime_error("WAV de entrada truncado");
        read += toRead;
        MicBlock block{};
        for (unsigned i = 0; i < toRead; ++i)
            block.samples[i] = channelSelector.next(samples.data() + i * wav.channels);
        pipeline.process(block);
        const auto discard = std::min(skip, blockSize);
        skip -= discard;
        const auto keep = std::min<drwav_uint64>(frames - written, blockSize - discard);
        if (drwav_write_pcm_frames(&writer.wav, keep, block.samples.data() + discard) != keep)
            throw std::runtime_error("No se pudo escribir el WAV");
        written += keep;
    }
    writer.finish();
    if (pipeline.apmErrors() != 0) throw std::runtime_error("Errores de WebRTC al procesar el WAV");
    std::wcout << L"Frames: " << frames << L", latencia DSP: "
               << pipeline.latencyFrames() * 1000.0 / micRate << L" ms (compensada en el archivo).\n";
}

void usage() {
    std::wcout << L"AudioHD.Engine --list\n"
        << L"AudioHD.Engine --run [--input ID|nombre] [--output ID|nombre] [--seconds N]\n"
        << L"AudioHD.Engine --game --input CABLE [--output AUDIFONOS] [--mic-output CABLE|--game-only]\n"
        << L"  [--preset competitive-fps|immersive|music-flat] [--bypass] [--record-input clip.wav] [--seconds N]\n"
        << L"AudioHD.Engine --render entrada.wav salida.wav\n"
        << L"--latency-reference omite el DSP durante la medición WASAPI\n"
        << L"Opciones DSP: --no-rnnoise --no-agc --no-gate --no-drc --no-limiter --gate-hold-ms N\n";
}

unsigned wholeNumber(std::wstring_view input, const char* error) {
    unsigned result = 0;
    if (input.empty() || input.size() > 5) throw std::invalid_argument(error);
    for (const auto c : input) {
        if (c < L'0' || c > L'9') throw std::invalid_argument(error);
        result = result * 10 + c - L'0';
    }
    return result;
}

unsigned secondsFrom(std::wstring_view input) {
    const auto result = wholeNumber(input, "--seconds requiere un entero");
    if (!result || result > 86400) throw std::invalid_argument("--seconds debe estar entre 1 y 86400");
    return result;
}

GameRouteOptions gameOptions(int argc, wchar_t** argv) {
    GameRouteOptions options;
    for (int i = 2; i < argc; ++i) {
        const std::wstring_view arg = argv[i];
        if (arg == L"--game-only") options.gameOnly = true;
        else if (arg == L"--bypass") options.bypass = true;
        else if (i + 1 < argc && arg == L"--input") options.input = argv[++i];
        else if (i + 1 < argc && arg == L"--output") options.output = argv[++i];
        else if (i + 1 < argc && arg == L"--mic-output") options.microphoneOutput = argv[++i];
        else if (i + 1 < argc && arg == L"--record-input") options.recordInput = argv[++i];
        else if (i + 1 < argc && arg == L"--trace-fifo") options.traceFifo = argv[++i];
        else if (i + 1 < argc && arg == L"--seconds") options.seconds = secondsFrom(argv[++i]);
        else if (i + 1 < argc && arg == L"--latency-mode") {
            const std::wstring_view mode = argv[++i];
            if (mode == L"stable") options.minimumLatency = false;
            else if (mode == L"minimum") options.minimumLatency = true;
            else throw std::invalid_argument("Modo de latencia inválido. Usa stable o minimum.");
        }
        else if (i + 1 < argc && arg == L"--preset") {
            const std::wstring_view id = argv[++i];
            if (id == L"competitive-fps") options.preset = "competitive-fps";
            else if (id == L"immersive") options.preset = "immersive";
            else if (id == L"music-flat") options.preset = "music-flat";
            else throw std::invalid_argument("Preset de juego inválido. Usa --help.");
        } else throw std::invalid_argument("Opción de juego inválida o incompleta. Usa --help.");
    }
    if (options.input.empty()) throw std::invalid_argument("--game requiere --input con el cable de juego.");
    if (options.gameOnly && !options.microphoneOutput.empty())
        throw std::invalid_argument("--game-only y --mic-output son opciones excluyentes.");
    return options;
}

} // namespace

int wmain(int argc, wchar_t** argv) {
    _setmode(_fileno(stdout), _O_U8TEXT);
    {
        PROCESS_POWER_THROTTLING_STATE powerState{};
        powerState.Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION;
        powerState.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
        powerState.StateMask = 0;
        SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, &powerState, sizeof(powerState));
    }
    try {
        if (argc == 1 || std::wstring_view(argv[1]) == L"--help") {
            usage();
            return 0;
        }
        const std::wstring_view command = argv[1];
        if (command == L"--list" && argc == 2) {
            listDevices();
            return 0;
        }
        if (command == L"--serve") return runServeMode();
        if (command == L"--game") return runGameRoute(gameOptions(argc, argv));
        const bool offline = command == L"--render";
        if ((!offline && command != L"--run") || (offline && argc < 4))
            throw std::invalid_argument("Comando inválido. Usa --help.");

        RouteOptions options;
        for (int i = offline ? 4 : 2; i < argc; ++i) {
            const std::wstring_view arg = argv[i];
            if (arg == L"--no-rnnoise") options.microphone.rnnoise = false;
            else if (arg == L"--no-agc") options.microphone.agc = false;
            else if (arg == L"--no-gate") options.microphone.gate = false;
            else if (arg == L"--no-drc") options.microphone.compressor = false;
            else if (arg == L"--no-limiter") options.microphone.limiter = false;
            else if (i + 1 < argc && arg == L"--gate-hold-ms") {
                constexpr auto error = "--gate-hold-ms requiere un entero entre 0 y 1000";
                const auto hold = wholeNumber(argv[++i], error);
                if (hold > 1000) throw std::invalid_argument(error);
                options.microphone.gateHoldMs = static_cast<float>(hold);
            }
            else if (!offline && arg == L"--latency-reference") options.latencyReference = true;
            else if (!offline && i + 1 < argc && arg == L"--input") options.input = argv[++i];
            else if (!offline && i + 1 < argc && arg == L"--output") options.output = argv[++i];
            else if (!offline && i + 1 < argc && arg == L"--seconds") options.seconds = secondsFrom(argv[++i]);
            else throw std::invalid_argument("Opción inválida o incompleta. Usa --help.");
        }

        if (offline) {
            renderMic(argv[2], argv[3], options.microphone);
            return 0;
        }
        return runRoute(options);
    } catch (const std::exception& e) {
        std::cerr << e.what() << '\n';
        return 1;
    }
}
