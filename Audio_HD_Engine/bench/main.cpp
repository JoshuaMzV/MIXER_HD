#include "presets.hpp"
#include "signals.hpp"
#ifdef AUDIOHD_BENCH_F5_PROTO
#include "f5_proto.hpp"
#include "f5_thread.hpp"
#endif
#ifdef AUDIOHD_BENCH_MIC
#include "mic_pipeline.hpp"
#endif

#include <json.hpp>

#include <algorithm>
#include <array>
#include <bit>
#include <chrono>
#include <cmath>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <numbers>
#include <string>
#include <string_view>
#include <vector>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#elif defined(__linux__)
#include <sched.h>
#endif

namespace {

void disablePowerThrottling() noexcept {
#ifdef _WIN32
    PROCESS_POWER_THROTTLING_STATE processPower{};
    processPower.Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION;
    processPower.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
    processPower.StateMask = 0;
    SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, &processPower, sizeof(processPower));

    THREAD_POWER_THROTTLING_STATE threadPower{};
    threadPower.Version = THREAD_POWER_THROTTLING_CURRENT_VERSION;
    threadPower.ControlMask = THREAD_POWER_THROTTLING_EXECUTION_SPEED;
    threadPower.StateMask = 0;
    SetThreadInformation(GetCurrentThread(), ThreadPowerThrottling, &threadPower, sizeof(threadPower));
#endif
}

int pinThreadToLastCpu() {
    disablePowerThrottling();
#ifdef _WIN32
    DWORD_PTR process, system;
    if (!GetProcessAffinityMask(GetCurrentProcess(), &process, &system) || !process) return -1;
    const auto cpu = std::bit_floor(process);
    if (!SetThreadAffinityMask(GetCurrentThread(), cpu)) return -1;
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);
    return std::countr_zero(cpu);
#elif defined(__linux__)
    cpu_set_t allowed;
    if (sched_getaffinity(0, sizeof(allowed), &allowed)) return -1;
    for (int cpu = CPU_SETSIZE - 1; cpu >= 0; --cpu) {
        if (!CPU_ISSET(cpu, &allowed)) continue;
        cpu_set_t chosen;
        CPU_ZERO(&chosen);
        CPU_SET(cpu, &chosen);
        return sched_setaffinity(0, sizeof(chosen), &chosen) == 0 ? cpu : -1;
    }
    return -1;
#else
    return -1;
#endif
}

std::filesystem::path defaultBaselinePath() {
#ifdef AUDIOHD_BENCH_BASELINE
    return std::filesystem::path(AUDIOHD_BENCH_BASELINE);
#else
    return std::filesystem::path("bench/baseline.json");
#endif
}

nlohmann::json loadBaseline(const std::filesystem::path& path) {
    if (!std::filesystem::exists(path)) return nlohmann::json::object();
    std::ifstream input(path);
    if (!input) throw std::runtime_error("No se pudo abrir " + path.string());
    nlohmann::json data;
    input >> data;
    return data;
}

void saveBaseline(const std::filesystem::path& path, const nlohmann::json& data) {
    if (path.has_parent_path()) std::filesystem::create_directories(path.parent_path());
    std::ofstream output(path);
    if (!output) throw std::runtime_error("No se pudo escribir " + path.string());
    output << std::setw(2) << data << '\n';
}

double runReferenceBiquadCycles(HANDLE currentThread, unsigned rounds) {
    // Carga fija de 4 biquads en cascada para normalizar cambios de frecuencia/EcoQoS.
    alignas(32) std::array<float, 256> buf{};
    for (std::size_t i = 0; i < buf.size(); ++i) buf[i] = 0.25f * static_cast<float>((i & 15) - 8);
    constexpr float b0 = 0.2929f, b1 = 0.5858f, b2 = 0.2929f, a1 = -0.0001f, a2 = 0.1716f;
    float s1[4]{}, s2[4]{};
    volatile float sink = 0.0f;

    ULONG64 before = 0, after = 0;
#ifdef _WIN32
    const BOOL ok = QueryThreadCycleTime(currentThread, &before);
#else
    (void)currentThread;
    const bool ok = false;
#endif
    for (unsigned r = 0; r < rounds; ++r) {
        for (int stage = 0; stage < 4; ++stage) {
            float z1 = s1[stage], z2 = s2[stage];
            for (std::size_t i = 0; i < buf.size(); ++i) {
                const float x = buf[i];
                const float y = b0 * x + z1;
                z1 = b1 * x - a1 * y + z2;
                z2 = b2 * x - a2 * y;
                buf[i] = y;
            }
            s1[stage] = z1;
            s2[stage] = z2;
        }
    }
    sink = buf[0];
    (void)sink;
#ifdef _WIN32
    if (ok && QueryThreadCycleTime(currentThread, &after) && after > before) {
        return static_cast<double>(after - before);
    }
#endif
    return 0.0;
}

template<class Render>
bool measure(std::string_view key, std::string_view name, int cpu, double audioSeconds,
             unsigned sampleCount, double realtimeFallbackThreshold, bool updateBaseline,
             const std::filesystem::path& baselinePath, Render render) {
    using Clock = std::chrono::steady_clock;
    const auto warmupEnd = Clock::now() + std::chrono::seconds(1);
    do {
        render();
    } while (Clock::now() < warmupEnd);

    std::array<double, 7> factors{};
    std::array<double, 7> cyclesPerSample{};
    std::array<double, 7> normalizedRatios{};
    constexpr unsigned rendersPerRound = 16;
    constexpr unsigned refBiquadRounds = 4000;
    const double totalSamples = static_cast<double>(rendersPerRound) * sampleCount;
    bool hasCycles = false;
#ifdef _WIN32
    const HANDLE currentThread = GetCurrentThread();
#else
    void* currentThread = nullptr;
#endif
    // Calentamiento breve del bucle de referencia.
    (void)runReferenceBiquadCycles(currentThread, 200);

    for (std::size_t round = 0; round < factors.size(); ++round) {
#ifdef _WIN32
        ULONG64 cyclesBefore = 0, cyclesAfter = 0;
        const BOOL cycleOk = QueryThreadCycleTime(currentThread, &cyclesBefore);
#endif
        const auto start = Clock::now();
        for (unsigned i = 0; i < rendersPerRound; ++i) render();
        const auto seconds = std::chrono::duration<double>(Clock::now() - start).count();
#ifdef _WIN32
        if (cycleOk && QueryThreadCycleTime(currentThread, &cyclesAfter) && cyclesAfter >= cyclesBefore) {
            const double targetCycles = static_cast<double>(cyclesAfter - cyclesBefore);
            const double refCycles = runReferenceBiquadCycles(currentThread, refBiquadRounds);
            cyclesPerSample[round] = targetCycles / totalSamples;
            normalizedRatios[round] = refCycles > 0.0 ? (targetCycles / refCycles) : 0.0;
            hasCycles = refCycles > 0.0;
        }
#endif
        factors[round] = (rendersPerRound * audioSeconds) / seconds;
    }

    std::sort(factors.begin(), factors.end());
    std::sort(cyclesPerSample.begin(), cyclesPerSample.end());
    std::sort(normalizedRatios.begin(), normalizedRatios.end());
    const double bestFactor = factors.back();
    const double medianFactor = factors[factors.size() / 2];
    const double medianCycles = cyclesPerSample[cyclesPerSample.size() / 2];
    const double medianRatio = normalizedRatios[normalizedRatios.size() / 2];

    std::cout << std::fixed << std::setprecision(2)
              << name
              << " | afinidad: ";
    if (cpu >= 0) std::cout << "CPU lógica " << cpu;
    else std::cout << "sin fijar";
    std::cout << " | tiempo real (info): mejor " << bestFactor << "x, mediana " << medianFactor << "x\n";

    if (hasCycles) {
        std::cout << std::setprecision(4)
                  << "Ciclos/muestra (mediana): " << std::setprecision(2) << medianCycles
                  << " | razón normalizada (objetivo/biquad): " << std::setprecision(4) << medianRatio
                  << " | muestras:";
        for (const auto r : normalizedRatios) std::cout << ' ' << r;
        std::cout << '\n';

        if (updateBaseline) {
            auto data = loadBaseline(baselinePath);
            data["tolerance"] = 1.15;
            data["benchmarks"][std::string(key)] = {
                {"cycles_per_sample", medianCycles},
                {"normalized_ratio", medianRatio},
                {"realtime_median_x", medianFactor}
            };
            saveBaseline(baselinePath, data);
            std::cout << "Línea base actualizada en " << baselinePath.string() << " [" << key << "]\n";
            return cpu >= 0;
        }

        const auto data = loadBaseline(baselinePath);
        if (!data.contains("benchmarks") || !data["benchmarks"].contains(std::string(key)) ||
            !data["benchmarks"][std::string(key)].contains("normalized_ratio")) {
            std::cerr << "Falta la línea base normalizada '" << key << "' en " << baselinePath.string()
                      << ". Ejecuta con --update-baseline.\n";
            return false;
        }
        const double baselineRatio = data["benchmarks"][std::string(key)].at("normalized_ratio").get<double>();
        const double maxAllowed = baselineRatio * 1.15;
        std::cout << "Línea base: " << baselineRatio
                  << " | límite (1.15x): " << maxAllowed
                  << " | razón: " << std::setprecision(2) << (medianRatio / baselineRatio) << "x\n";
        return cpu >= 0 && medianRatio <= maxAllowed;
    }

    return cpu >= 0 && bestFactor >= realtimeFallbackThreshold;
}

#ifdef AUDIOHD_BENCH_MIC
bool measureMic(int cpu, bool updateBaseline, const std::filesystem::path& baselinePath) {
    using namespace audiohd::engine;
    MicPipeline chain;
    std::array<MicBlock, micRate / blockSize> input{};
    PinkNoise noise;
    for (unsigned j = 0; j < input.size(); ++j) {
        for (unsigned i = 0; i < blockSize; ++i) {
            const double phase = 2 * std::numbers::pi * (j * blockSize + i) / micRate;
            const double envelope = 0.55 + 0.45 * std::cos(4 * phase);
            input[j].samples[i] = static_cast<float>(envelope * (0.14 * std::sin(160 * phase)
                + 0.025 * std::sin(450 * phase)) + 0.015 * noise.next());
        }
    }
    const auto render = [&] {
        // La cadena trabaja in situ y cada vuelta recibe la misma entrada original.
        for (auto block : input) chain.process(block);
    };
    const unsigned samples = static_cast<unsigned>(input.size() * blockSize);
    const bool passed = measure("micchain", "MicChain RNNoise + AGC2 + gate + post 48 kHz mono",
                                cpu, static_cast<double>(samples) / micRate, samples, 40,
                                updateBaseline, baselinePath, render);
    if (chain.apmErrors()) std::cerr << "Errores de AGC2: " << chain.apmErrors() << '\n';
    return passed && !chain.apmErrors();
}
#endif

} // namespace

int main(int argc, char** argv) {
    bool sse2 = false, regression = false, mic = false, updateBaseline = false, f5Proto = false, f5Thread = false;
    std::filesystem::path baselinePath = defaultBaselinePath();

    for (int i = 1; i < argc; ++i) {
        const std::string_view arg = argv[i];
        if (arg == "--sse2" && !sse2) sse2 = true;
        else if (arg == "--regression" && !regression) regression = true;
        else if (arg == "--update-baseline" && !updateBaseline) updateBaseline = true;
        else if (arg == "--baseline" && i + 1 < argc) baselinePath = argv[++i];
#ifdef AUDIOHD_BENCH_MIC
        else if (arg == "--mic" && !mic) mic = true;
#endif
#ifdef AUDIOHD_BENCH_F5_PROTO
        else if (arg == "--f5-proto" && !f5Proto) f5Proto = true;
        else if (arg == "--f5-thread" && !f5Thread) f5Thread = true;
#endif
        else {
#ifdef AUDIOHD_BENCH_MIC
            std::cerr << "Uso: audiohd_bench [--sse2] [--regression] [--update-baseline] [--baseline ruta] | audiohd_bench --mic [--update-baseline] | audiohd_bench --f5-proto | audiohd_bench --f5-thread\n";
#else
            std::cerr << "Uso: audiohd_bench [--sse2] [--regression] [--update-baseline] [--baseline ruta]\n";
#endif
            return 2;
        }
    }

    const int cpu = pinThreadToLastCpu();
#ifdef AUDIOHD_BENCH_F5_PROTO
    if (f5Proto) return audiohd::bench::runF5Proto();
    if (f5Thread) return audiohd::bench::runF5Thread();
#endif
#ifdef AUDIOHD_BENCH_MIC
    if (mic) return measureMic(cpu, updateBaseline, baselinePath) ? 0 : 1;
#endif

    const auto backend = sse2 ? audiohd::PeakBackend::sse2 : audiohd::PeakBackend::automatic;
    audiohd::Chain chain(48000, 2, audiohd::referencePreset("competitive-fps"), backend);
    constexpr unsigned frameCount = 48000 * 4;
    std::vector<float> input(2 * frameCount), output(input.size());
    PinkNoise left, right{0xA314CD};
    for (unsigned frame = 0; frame < frameCount; ++frame) {
        const float gain = frame % 96000 < 48000 ? 0.045f : 0.35f;
        input[2 * frame] = left.next() * gain;
        input[2 * frame + 1] = right.next() * gain;
    }
    auto render = [&] {
        for (unsigned offset = 0; offset < frameCount; offset += 256) {
            const auto count = std::min(256u, frameCount - offset);
            chain.process(input.data() + 2 * offset, output.data() + 2 * offset, count);
        }
    };
    const bool usingAvx2 = !sse2 && audiohd::supportsAvx2();
    const auto key = usingAvx2 ? "gamechain_avx2" : "gamechain_sse2";
    const auto name = usingAvx2
        ? "GameChain Competitive FPS 48 kHz estéreo | AVX2"
        : "GameChain Competitive FPS 48 kHz estéreo | SSE2";
    const bool passed = measure(key, name, cpu, frameCount / 48000.0, frameCount,
                                regression ? 85 : 100, updateBaseline, baselinePath, render);
    std::cout << "Salida: " << chain.outputLufs() << " LUFS\n";
    return passed ? 0 : 1;
}
