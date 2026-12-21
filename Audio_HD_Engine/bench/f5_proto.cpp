#include "f5_proto.hpp"

#include "mic_pipeline.hpp"

extern "C" {
#include <rnnoise.h>
}

#define DR_WAV_IMPLEMENTATION
#include <dr_wav.h>
#include <onnxruntime_cxx_api.h>
#include <phonon.h>

#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <intrin.h>

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <iomanip>
#include <iostream>
#include <numeric>
#include <string>
#include <vector>

extern void beginAllocationCount() noexcept;
extern unsigned endAllocationCount() noexcept;

namespace audiohd::bench {
namespace {

using Clock = std::chrono::steady_clock;

// Gancho ligero sobre HeapAlloc/HeapReAlloc en IAT de las DLLs evaluadas para contar
// asignaciones reales de heap fuera del operador new de C++.
thread_local bool g_heapTrack = false;
thread_local uint64_t g_heapAllocs = 0;

using HeapAllocFn = LPVOID(WINAPI*)(HANDLE, DWORD, SIZE_T);
using HeapReAllocFn = LPVOID(WINAPI*)(HANDLE, DWORD, LPVOID, SIZE_T);
HeapAllocFn g_origHeapAlloc = nullptr;
HeapReAllocFn g_origHeapReAlloc = nullptr;

LPVOID WINAPI HookedHeapAlloc(HANDLE hHeap, DWORD dwFlags, SIZE_T dwBytes) {
    if (g_heapTrack) ++g_heapAllocs;
    return g_origHeapAlloc(hHeap, dwFlags, dwBytes);
}

LPVOID WINAPI HookedHeapReAlloc(HANDLE hHeap, DWORD dwFlags, LPVOID lpMem, SIZE_T dwBytes) {
    if (g_heapTrack) ++g_heapAllocs;
    return g_origHeapReAlloc(hHeap, dwFlags, lpMem, dwBytes);
}

bool patchModuleIat(HMODULE mod, const char* targetFn, void* replacement, void** originalOut) {
    if (!mod) return false;
    auto base = reinterpret_cast<uint8_t*>(mod);
    auto dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
    auto nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return false;
    auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress) return false;

    bool patched = false;
    auto imp = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress);
    for (; imp->Name; ++imp) {
        if (!imp->OriginalFirstThunk || !imp->FirstThunk) continue;
        auto origThunk = reinterpret_cast<IMAGE_THUNK_DATA*>(base + imp->OriginalFirstThunk);
        auto iatThunk = reinterpret_cast<IMAGE_THUNK_DATA*>(base + imp->FirstThunk);
        for (; origThunk->u1.AddressOfData; ++origThunk, ++iatThunk) {
            if (IMAGE_SNAP_BY_ORDINAL(origThunk->u1.Ordinal)) continue;
            auto importByName = reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(base + origThunk->u1.AddressOfData);
            if (std::strcmp(reinterpret_cast<const char*>(importByName->Name), targetFn) == 0) {
                DWORD oldProt = 0;
                if (VirtualProtect(&iatThunk->u1.Function, sizeof(ULONG_PTR), PAGE_READWRITE, &oldProt)) {
                    if (originalOut && !*originalOut) {
                        *originalOut = reinterpret_cast<void*>(iatThunk->u1.Function);
                    }
                    iatThunk->u1.Function = reinterpret_cast<ULONG_PTR>(replacement);
                    VirtualProtect(&iatThunk->u1.Function, sizeof(ULONG_PTR), oldProt, &oldProt);
                    patched = true;
                }
            }
        }
    }
    return patched;
}

void installHeapHooksForModule(HMODULE mod) {
    if (!mod) return;
    if (!g_origHeapAlloc) {
        g_origHeapAlloc = reinterpret_cast<HeapAllocFn>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "HeapAlloc"));
    }
    if (!g_origHeapReAlloc) {
        g_origHeapReAlloc = reinterpret_cast<HeapReAllocFn>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "HeapReAlloc"));
    }
    patchModuleIat(mod, "HeapAlloc", reinterpret_cast<void*>(&HookedHeapAlloc), nullptr);
    patchModuleIat(mod, "HeapReAlloc", reinterpret_cast<void*>(&HookedHeapReAlloc), nullptr);
}

struct AllocStats {
    unsigned cppNewCount = 0;
    uint64_t heapAllocCount = 0;
};

void startAllocScope() noexcept {
    beginAllocationCount();
    g_heapAllocs = 0;
    g_heapTrack = true;
}

AllocStats stopAllocScope() noexcept {
    g_heapTrack = false;
    AllocStats st;
    st.cppNewCount = endAllocationCount();
    st.heapAllocCount = g_heapAllocs;
    return st;
}

// API C oficial de libDF (cargada dinámicamente desde df.dll).
struct DFState;
using DfCreateFn = DFState* (*)(const char* path, float atten_lim);
using DfGetFrameLenFn = size_t (*)(DFState* st);
using DfProcessFrameFn = float (*)(DFState* st, float* input, float* output);
using DfFreeFn = void (*)(DFState* st);

struct LibDfApi {
    HMODULE dll = nullptr;
    DfCreateFn create = nullptr;
    DfGetFrameLenFn getFrameLength = nullptr;
    DfProcessFrameFn processFrame = nullptr;
    DfFreeFn free = nullptr;

    bool load(const std::filesystem::path& dllPath) {
        dll = LoadLibraryW(dllPath.c_str());
        if (!dll) return false;
        create = reinterpret_cast<DfCreateFn>(GetProcAddress(dll, "df_create"));
        getFrameLength = reinterpret_cast<DfGetFrameLenFn>(GetProcAddress(dll, "df_get_frame_length"));
        processFrame = reinterpret_cast<DfProcessFrameFn>(GetProcAddress(dll, "df_process_frame"));
        free = reinterpret_cast<DfFreeFn>(GetProcAddress(dll, "df_free"));
        if (!create || !getFrameLength || !processFrame || !free) return false;
        installHeapHooksForModule(dll);
        return true;
    }

    ~LibDfApi() {
        if (dll) FreeLibrary(dll);
    }
};

struct PerfResult {
    double medianRealtimeX = 0;
    double bestRealtimeX = 0;
    double cpuPercent = 0;
    double medianCyclesPerSample = 0;
};

template <class Fn>
PerfResult benchmarkLoop(double audioSeconds, unsigned totalSamples, Fn&& fn) {
    for (int w = 0; w < 2; ++w) fn();
    std::vector<double> factors;
    std::vector<double> cycles;
    factors.reserve(7);
    cycles.reserve(7);
    for (int r = 0; r < 7; ++r) {
        const auto t0 = Clock::now();
        const uint64_t c0 = __rdtsc();
        fn();
        const uint64_t c1 = __rdtsc();
        const auto t1 = Clock::now();
        const double sec = std::chrono::duration<double>(t1 - t0).count();
        factors.push_back(audioSeconds / std::max(sec, 1e-9));
        cycles.push_back(static_cast<double>(c1 - c0) / totalSamples);
    }
    std::sort(factors.begin(), factors.end());
    std::sort(cycles.begin(), cycles.end());
    PerfResult res;
    res.bestRealtimeX = factors.back();
    res.medianRealtimeX = factors[factors.size() / 2];
    res.cpuPercent = 100.0 / std::max(res.medianRealtimeX, 1e-9);
    res.medianCyclesPerSample = cycles[cycles.size() / 2];
    return res;
}

std::vector<float> loadWavMono48k(const std::filesystem::path& path) {
    unsigned channels = 0, rate = 0;
    drwav_uint64 totalFrames = 0;
    float* raw = drwav_open_file_and_read_pcm_frames_f32(path.string().c_str(), &channels, &rate, &totalFrames, nullptr);
    if (!raw || channels == 0 || rate != 48000) {
        if (raw) drwav_free(raw, nullptr);
        return {};
    }
    std::vector<float> out(static_cast<size_t>(totalFrames));
    for (size_t i = 0; i < out.size(); ++i) {
        double sum = 0;
        for (unsigned c = 0; c < channels; ++c) sum += raw[i * channels + c];
        out[i] = static_cast<float>(sum / channels);
    }
    drwav_free(raw, nullptr);
    return out;
}

// Mide latencia algorítmica por correlación cruzada sobre un tramo con señal real
// (evita que un supresor neuronal atenúe un impulso aislado como si fuera un clic).
template <class ProcessBlockFn>
double measureCorrelationLatencyMs(unsigned blockLen, const std::vector<float>& refSignal,
                                   ProcessBlockFn&& processBlock) {
    const unsigned blocks = static_cast<unsigned>(std::min<size_t>(refSignal.size() / blockLen, 600)); // 6 s (incluye voz)
    const unsigned n = blocks * blockLen;
    std::vector<float> out(n, 0.0f);
    std::vector<float> workIn(blockLen, 0.0f);
    for (unsigned b = 0; b < blocks; ++b) {
        std::copy_n(refSignal.data() + b * blockLen, blockLen, workIn.data());
        processBlock(workIn.data(), out.data() + b * blockLen);
    }

    // Buscar el retardo lag in [0, 4800] (0..100 ms) que maximiza la correlación cruzada.
    const unsigned maxLag = std::min<unsigned>(4800, n / 4);
    double bestCorr = -1.0;
    unsigned bestLag = 0;
    for (unsigned lag = 0; lag <= maxLag; ++lag) {
        double corr = 0.0;
        for (unsigned i = 0; i + lag < n; ++i) {
            corr += static_cast<double>(refSignal[i]) * static_cast<double>(out[i + lag]);
        }
        if (corr > bestCorr) {
            bestCorr = corr;
            bestLag = lag;
        }
    }
    return static_cast<double>(bestLag) / 48.0;
}

struct NoiseFixtureMetrics {
    double silenceAttenuationDb = 0.0;
    double activeVoiceRetainedPct = 0.0;
};

// Réplica exacta de las métricas de tests/mic_fixture.py (ventanas de 960 muestras).
NoiseFixtureMetrics computeMicFixtureMetrics(const std::vector<float>& noisy,
                                             const std::vector<float>& processed,
                                             unsigned latencySamples) {
    constexpr size_t win = 960;
    const size_t windows = noisy.size() / win;
    auto windowRms = [&](const std::vector<float>& sig, size_t offset) {
        std::vector<double> levels(windows, 0.0);
        for (size_t w = 0; w < windows; ++w) {
            double s2 = 0.0;
            const size_t base = w * win + offset;
            for (size_t i = 0; i < win; ++i) {
                const size_t idx = base + i;
                const double v = idx < sig.size() ? static_cast<double>(sig[idx]) : 0.0;
                s2 += v * v;
            }
            levels[w] = std::sqrt(s2 / win);
        }
        return levels;
    };

    const auto inLevels = windowRms(noisy, 0);
    const auto outLevels = windowRms(processed, latencySamples);

    auto rmsOfIndices = [&](const std::vector<double>& lv, const std::vector<size_t>& idxs) {
        double s2 = 0.0;
        for (size_t k : idxs) s2 += lv[k] * lv[k];
        return std::max(std::sqrt(s2 / std::max<size_t>(idxs.size(), 1)), 1e-12);
    };

    std::vector<size_t> quiet;
    for (size_t k = 50; k < 140 && k < windows; ++k) quiet.push_back(k);
    for (size_t k = windows > 145 ? windows - 145 : 0; k + 5 < windows; ++k) quiet.push_back(k);

    NoiseFixtureMetrics m;
    m.silenceAttenuationDb = 20.0 * std::log10(rmsOfIndices(inLevels, quiet) / rmsOfIndices(outLevels, quiet));

    // Ventanas activas aproximadas sobre la entrada (> -32 dBFS).
    const double activeThresh = std::pow(10.0, -32.0 / 20.0);
    size_t activeTotal = 0, activeRetained = 0;
    for (size_t w = 0; w < windows; ++w) {
        if (inLevels[w] > activeThresh) {
            ++activeTotal;
            if (outLevels[w] >= inLevels[w] * 0.25) ++activeRetained;
        }
    }
    m.activeVoiceRetainedPct = activeTotal ? (100.0 * activeRetained / activeTotal) : 100.0;
    return m;
}

void runDfn3Variant(LibDfApi& df, const char* label, const std::filesystem::path& modelPath,
                    const std::vector<float>& fixture) {
    if (!std::filesystem::exists(modelPath)) {
        std::cerr << "[F5-PROTO] Falta modelo: " << modelPath << '\n';
        return;
    }
    DFState* st = df.create(modelPath.string().c_str(), 100.0f);
    if (!st) {
        std::cerr << "[F5-PROTO] df_create falló para " << modelPath << '\n';
        return;
    }
    const unsigned frameLen = static_cast<unsigned>(df.getFrameLength(st));

    // Medir latencia algorítmica por correlación cruzada en instancia fresca.
    DFState* stLat = df.create(modelPath.string().c_str(), 100.0f);
    const double latencyMs = measureCorrelationLatencyMs(frameLen, fixture, [&](float* in, float* out) {
        df.processFrame(stLat, in, out);
    });
    df.free(stLat);

    // Calentamiento + medición de asignaciones por bloque (100 bloques).
    std::vector<float> workIn(frameLen, 0.01f), workOut(frameLen, 0.0f);
    for (int i = 0; i < 10; ++i) df.processFrame(st, workIn.data(), workOut.data());

    startAllocScope();
    for (int i = 0; i < 100; ++i) {
        std::copy_n(fixture.data() + ((i * frameLen) % (fixture.size() - frameLen)), frameLen, workIn.data());
        df.processFrame(st, workIn.data(), workOut.data());
    }
    const AllocStats allocs = stopAllocScope();

    // Procesar fixture completo y medir rendimiento.
    const unsigned blocks = static_cast<unsigned>(fixture.size() / frameLen);
    std::vector<float> processed(blocks * frameLen, 0.0f);
    const PerfResult perf = benchmarkLoop(
        static_cast<double>(blocks * frameLen) / 48000.0,
        blocks * frameLen,
        [&] {
            for (unsigned b = 0; b < blocks; ++b) {
                std::copy_n(fixture.data() + b * frameLen, frameLen, workIn.data());
                df.processFrame(st, workIn.data(), processed.data() + b * frameLen);
            }
        });

    const auto metrics = computeMicFixtureMetrics(
        fixture, processed, static_cast<unsigned>(std::llround(latencyMs * 48.0)));

    std::cout << std::fixed << std::setprecision(2)
              << label
              << " | frame=" << frameLen
              << " | mediana=" << perf.medianRealtimeX << "x (mejor " << perf.bestRealtimeX << "x)"
              << " | CPU=" << perf.cpuPercent << "%"
              << " | ciclos/m=" << perf.medianCyclesPerSample
              << " | latencia=" << latencyMs << " ms"
              << " | allocs/100blq(new/heap)=" << allocs.cppNewCount << "/" << allocs.heapAllocCount
              << " | sil_atten=" << metrics.silenceAttenuationDb << " dB"
              << " | voz_ret=" << metrics.activeVoiceRetainedPct << "%\n";

    df.free(st);
}

void runRnnoiseBaseline(const std::vector<float>& fixture) {
    using namespace audiohd::engine;
    MicPipeline pipe;
    const unsigned blocks = static_cast<unsigned>(fixture.size() / blockSize);
    std::vector<float> processed(blocks * blockSize, 0.0f);

    MicBlock blk{};
    startAllocScope();
    for (int i = 0; i < 100; ++i) {
        std::copy_n(fixture.data() + ((i * blockSize) % (fixture.size() - blockSize)), blockSize, blk.samples.data());
        pipe.process(blk);
    }
    const AllocStats allocs = stopAllocScope();

    const PerfResult perf = benchmarkLoop(
        static_cast<double>(blocks * blockSize) / 48000.0,
        blocks * blockSize,
        [&] {
            for (unsigned b = 0; b < blocks; ++b) {
                std::copy_n(fixture.data() + b * blockSize, blockSize, blk.samples.data());
                pipe.process(blk);
                std::copy_n(blk.samples.data(), blockSize, processed.data() + b * blockSize);
            }
        });

    MicPipeline pipeLat;
    const double latencyMs = measureCorrelationLatencyMs(blockSize, fixture, [&](float* in, float* out) {
        MicBlock b{};
        std::copy_n(in, blockSize, b.samples.data());
        pipeLat.process(b);
        std::copy_n(b.samples.data(), blockSize, out);
    });

    const auto metrics = computeMicFixtureMetrics(
        fixture, processed, static_cast<unsigned>(std::llround(latencyMs * 48.0)));

    std::cout << std::fixed << std::setprecision(2)
              << "RNNoise + AGC2 + DSP (actual)"
              << " | frame=" << blockSize
              << " | mediana=" << perf.medianRealtimeX << "x (mejor " << perf.bestRealtimeX << "x)"
              << " | CPU=" << perf.cpuPercent << "%"
              << " | ciclos/m=" << perf.medianCyclesPerSample
              << " | latencia=" << latencyMs << " ms"
              << " | allocs/100blq(new/heap)=" << allocs.cppNewCount << "/" << allocs.heapAllocCount
              << " | sil_atten=" << metrics.silenceAttenuationDb << " dB"
              << " | voz_ret=" << metrics.activeVoiceRetainedPct << "%\n";
}

void runSteamAudio71Proto() {
    if (HMODULE phononMod = GetModuleHandleW(L"phonon.dll")) {
        installHeapHooksForModule(phononMod);
    }

    IPLContextSettings ctxSettings{};
    ctxSettings.version = STEAMAUDIO_VERSION;
    IPLContext ctx = nullptr;
    if (iplContextCreate(&ctxSettings, &ctx) != IPL_STATUS_SUCCESS) {
        std::cerr << "[F5-PROTO] iplContextCreate falló\n";
        return;
    }

    constexpr int frameSize = 480;
    constexpr int sampleRate = 48000;
    IPLAudioSettings audioSettings{sampleRate, frameSize};

    IPLHRTFSettings hrtfSettings{};
    hrtfSettings.type = IPL_HRTFTYPE_DEFAULT;
    hrtfSettings.volume = 1.0f;
    IPLHRTF hrtf = nullptr;
    if (iplHRTFCreate(ctx, &audioSettings, &hrtfSettings, &hrtf) != IPL_STATUS_SUCCESS) {
        std::cerr << "[F5-PROTO] iplHRTFCreate falló\n";
        iplContextRelease(&ctx);
        return;
    }

    IPLVirtualSurroundEffectSettings vsSettings{};
    vsSettings.speakerLayout.type = IPL_SPEAKERLAYOUTTYPE_SURROUND_7_1;
    vsSettings.speakerLayout.numSpeakers = 8;
    vsSettings.hrtf = hrtf;
    IPLVirtualSurroundEffect effect = nullptr;
    if (iplVirtualSurroundEffectCreate(ctx, &audioSettings, &vsSettings, &effect) != IPL_STATUS_SUCCESS) {
        std::cerr << "[F5-PROTO] iplVirtualSurroundEffectCreate falló\n";
        iplHRTFRelease(&hrtf);
        iplContextRelease(&ctx);
        return;
    }

    IPLAudioBuffer inBuf{}, outBuf{};
    iplAudioBufferAllocate(ctx, 8, frameSize, &inBuf);
    iplAudioBufferAllocate(ctx, 2, frameSize, &outBuf);

    // Llenar señal sintética 7.1.
    for (int ch = 0; ch < 8; ++ch) {
        for (int i = 0; i < frameSize; ++i) {
            inBuf.data[ch][i] = 0.05f * std::sin(2.0f * 3.14159265f * (220.0f + ch * 55.0f) * i / sampleRate);
        }
    }

    IPLVirtualSurroundEffectParams params{};
    params.hrtf = hrtf;

    // Medir latencia añadida con impulso en canal frontal izquierdo (0).
    IPLAudioBuffer impIn{}, impOut{};
    iplAudioBufferAllocate(ctx, 8, frameSize, &impIn);
    iplAudioBufferAllocate(ctx, 2, frameSize, &impOut);
    constexpr int totalBlocks = 100; // 1 s
    constexpr int impulseBlock = 10;
    constexpr int impulseSampleInBlock = 0;
    double bestAbs = -1.0;
    int bestGlobalSample = 0;
    for (int b = 0; b < totalBlocks; ++b) {
        for (int ch = 0; ch < 8; ++ch) std::fill_n(impIn.data[ch], frameSize, 0.0f);
        if (b == impulseBlock) impIn.data[0][impulseSampleInBlock] = 0.8f;
        iplVirtualSurroundEffectApply(effect, &params, &impIn, &impOut);
        if (b >= impulseBlock) {
            for (int i = 0; i < frameSize; ++i) {
                const double a = std::max(std::abs(impOut.data[0][i]), std::abs(impOut.data[1][i]));
                if (a > bestAbs) {
                    bestAbs = a;
                    bestGlobalSample = b * frameSize + i;
                }
            }
        }
    }
    const double latencyMs = static_cast<double>(bestGlobalSample - (impulseBlock * frameSize + impulseSampleInBlock)) / 48.0;
    iplVirtualSurroundEffectReset(effect);

    // Medir asignaciones por bloque (100 bloques).
    for (int i = 0; i < 10; ++i) iplVirtualSurroundEffectApply(effect, &params, &inBuf, &outBuf);
    startAllocScope();
    for (int i = 0; i < 100; ++i) iplVirtualSurroundEffectApply(effect, &params, &inBuf, &outBuf);
    const AllocStats allocs = stopAllocScope();

    // Benchmark 4 s (400 bloques de 480 = 192,000 muestras).
    constexpr unsigned benchBlocks = 400;
    const PerfResult perf = benchmarkLoop(
        4.0,
        benchBlocks * frameSize,
        [&] {
            for (unsigned b = 0; b < benchBlocks; ++b) {
                iplVirtualSurroundEffectApply(effect, &params, &inBuf, &outBuf);
            }
        });

    std::cout << std::fixed << std::setprecision(2)
              << "Steam Audio Virtual Surround 7.1 -> binaural"
              << " | frame=" << frameSize
              << " | mediana=" << perf.medianRealtimeX << "x (mejor " << perf.bestRealtimeX << "x)"
              << " | CPU=" << perf.cpuPercent << "%"
              << " | ciclos/m=" << perf.medianCyclesPerSample
              << " | latencia=" << latencyMs << " ms"
              << " | allocs/100blq(new/heap)=" << allocs.cppNewCount << "/" << allocs.heapAllocCount << '\n';

    iplAudioBufferFree(ctx, &impIn);
    iplAudioBufferFree(ctx, &impOut);
    iplAudioBufferFree(ctx, &inBuf);
    iplAudioBufferFree(ctx, &outBuf);
    iplVirtualSurroundEffectRelease(&effect);
    iplHRTFRelease(&hrtf);
    iplContextRelease(&ctx);
}

struct OrtModelRunner {
    struct TensorBuf {
        std::string name;
        ONNXTensorElementDataType elemType = ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT;
        std::vector<int64_t> shape;
        std::vector<float> f32;
        std::vector<int64_t> i64;
        std::vector<int32_t> i32;
        std::vector<uint8_t> b8;
        Ort::Value value{nullptr};
    };

    std::unique_ptr<Ort::Session> session;
    std::vector<TensorBuf> inputs;
    std::vector<TensorBuf> outputs;
    std::vector<const char*> inNames;
    std::vector<const char*> outNames;
    std::vector<Ort::Value> inVals;
    std::vector<Ort::Value> outVals;

    static void initTensorBuf(TensorBuf& tb, const Ort::MemoryInfo& mem) {
        size_t count = 1;
        for (auto& d : tb.shape) {
            if (d < 1) d = 1;
            count *= static_cast<size_t>(d);
        }
        if (tb.elemType == ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64) {
            tb.i64.assign(count, 0);
            tb.value = Ort::Value::CreateTensor<int64_t>(mem, tb.i64.data(), count, tb.shape.data(), tb.shape.size());
        } else if (tb.elemType == ONNX_TENSOR_ELEMENT_DATA_TYPE_INT32) {
            tb.i32.assign(count, 0);
            tb.value = Ort::Value::CreateTensor<int32_t>(mem, tb.i32.data(), count, tb.shape.data(), tb.shape.size());
        } else if (tb.elemType == ONNX_TENSOR_ELEMENT_DATA_TYPE_BOOL) {
            tb.b8.assign(count, 0);
            tb.value = Ort::Value::CreateTensor<bool>(mem, reinterpret_cast<bool*>(tb.b8.data()), count, tb.shape.data(), tb.shape.size());
        } else {
            tb.f32.assign(count, 0.01f);
            tb.value = Ort::Value::CreateTensor<float>(mem, tb.f32.data(), count, tb.shape.data(), tb.shape.size());
        }
    }

    bool load(Ort::Env& env, const Ort::SessionOptions& opts, const Ort::MemoryInfo& mem,
              const std::filesystem::path& onnxPath) {
        session = std::make_unique<Ort::Session>(env, onnxPath.c_str(), opts);
        Ort::AllocatorWithDefaultOptions alloc;
        const size_t nIn = session->GetInputCount();
        const size_t nOut = session->GetOutputCount();
        inputs.resize(nIn);
        outputs.resize(nOut);
        for (size_t i = 0; i < nIn; ++i) {
            auto nm = session->GetInputNameAllocated(i, alloc);
            inputs[i].name = nm.get();
            auto ti = session->GetInputTypeInfo(i).GetTensorTypeAndShapeInfo();
            inputs[i].elemType = ti.GetElementType();
            inputs[i].shape = ti.GetShape();
            initTensorBuf(inputs[i], mem);
        }
        for (size_t i = 0; i < nOut; ++i) {
            auto nm = session->GetOutputNameAllocated(i, alloc);
            outputs[i].name = nm.get();
            auto ti = session->GetOutputTypeInfo(i).GetTensorTypeAndShapeInfo();
            outputs[i].elemType = ti.GetElementType();
            outputs[i].shape = ti.GetShape();
            initTensorBuf(outputs[i], mem);
        }
        inNames.reserve(nIn);
        inVals.reserve(nIn);
        for (auto& tb : inputs) {
            inNames.push_back(tb.name.c_str());
            inVals.push_back(Ort::Value(nullptr));
            initTensorBufReuse(tb, mem, inVals.back());
        }
        outNames.reserve(nOut);
        outVals.reserve(nOut);
        for (auto& tb : outputs) {
            outNames.push_back(tb.name.c_str());
        }
        // Una corrida de descubrimiento para conocer las dimensiones exactas de salida
        // (p. ej. {1, 1, 512} en emb cuando GetShape reporta -1) y preasignarlas.
        auto discovered = session->Run(Ort::RunOptions{nullptr}, inNames.data(), inVals.data(), inVals.size(),
                                       outNames.data(), outNames.size());
        for (size_t i = 0; i < nOut; ++i) {
            auto ti = discovered[i].GetTensorTypeAndShapeInfo();
            outputs[i].elemType = ti.GetElementType();
            outputs[i].shape = ti.GetShape();
            initTensorBuf(outputs[i], mem);
            outVals.push_back(Ort::Value(nullptr));
            initTensorBufReuse(outputs[i], mem, outVals.back());
        }
        return true;
    }

    void run(const Ort::RunOptions& runOpts, const Ort::MemoryInfo& mem) {
        for (size_t i = 0; i < inputs.size(); ++i) {
            initTensorBufReuse(inputs[i], mem, inVals[i]);
        }
        for (size_t i = 0; i < outputs.size(); ++i) {
            initTensorBufReuse(outputs[i], mem, outVals[i]);
        }
        session->Run(runOpts, inNames.data(), inVals.data(), inVals.size(),
                     outNames.data(), outVals.data(), outVals.size());
    }

    static void initTensorBufReuse(TensorBuf& tb, const Ort::MemoryInfo& mem, Ort::Value& dst) {
        if (dst) return;
        if (tb.elemType == ONNX_TENSOR_ELEMENT_DATA_TYPE_INT64) {
            dst = Ort::Value::CreateTensor<int64_t>(mem, tb.i64.data(), tb.i64.size(), tb.shape.data(), tb.shape.size());
        } else if (tb.elemType == ONNX_TENSOR_ELEMENT_DATA_TYPE_INT32) {
            dst = Ort::Value::CreateTensor<int32_t>(mem, tb.i32.data(), tb.i32.size(), tb.shape.data(), tb.shape.size());
        } else if (tb.elemType == ONNX_TENSOR_ELEMENT_DATA_TYPE_BOOL) {
            dst = Ort::Value::CreateTensor<bool>(mem, reinterpret_cast<bool*>(tb.b8.data()), tb.b8.size(), tb.shape.data(), tb.shape.size());
        } else {
            dst = Ort::Value::CreateTensor<float>(mem, tb.f32.data(), tb.f32.size(), tb.shape.data(), tb.shape.size());
        }
    }
};

void runDfn3OnnxProto() {
    try {
    const std::filesystem::path ortDir = AUDIOHD_F5_ORT_DIR;
    if (!std::filesystem::exists(ortDir / "enc.onnx")) {
        std::cerr << "[F5-PROTO] Falta enc.onnx en " << ortDir << '\n';
        return;
    }
    if (HMODULE ortMod = GetModuleHandleW(L"onnxruntime.dll")) {
        installHeapHooksForModule(ortMod);
    }

    Ort::Env env(ORT_LOGGING_LEVEL_ERROR, "AudioHD_F5_ORT");
    Ort::SessionOptions opts;
    opts.SetIntraOpNumThreads(1);
    opts.SetInterOpNumThreads(1);
    opts.SetGraphOptimizationLevel(GraphOptimizationLevel::ORT_ENABLE_ALL);
    auto mem = Ort::MemoryInfo::CreateCpu(OrtArenaAllocator, OrtMemTypeDefault);
    Ort::RunOptions runOpts;

    OrtModelRunner enc, erbDec, dfDec;
    enc.load(env, opts, mem, ortDir / "enc.onnx");
    erbDec.load(env, opts, mem, ortDir / "erb_dec.onnx");
    dfDec.load(env, opts, mem, ortDir / "df_dec.onnx");

    auto runOneFrame = [&] {
        enc.run(runOpts, mem);
        // Enlazar salidas del encoder hacia entradas compatibles de erb_dec / df_dec.
        for (size_t i = 0; i < erbDec.inputs.size() && i < enc.outputs.size(); ++i) {
            const size_t n = std::min(erbDec.inputs[i].f32.size(), enc.outputs[i].f32.size());
            if (n) std::copy_n(enc.outputs[i].f32.data(), n, erbDec.inputs[i].f32.data());
        }
        erbDec.run(runOpts, mem);
        for (size_t i = 0; i < dfDec.inputs.size() && i < enc.outputs.size(); ++i) {
            const size_t n = std::min(dfDec.inputs[i].f32.size(), enc.outputs[i].f32.size());
            if (n) std::copy_n(enc.outputs[i].f32.data(), n, dfDec.inputs[i].f32.data());
        }
        dfDec.run(runOpts, mem);
    };

    for (int i = 0; i < 20; ++i) runOneFrame();

    startAllocScope();
    for (int i = 0; i < 100; ++i) runOneFrame();
    const AllocStats allocs = stopAllocScope();

    constexpr unsigned benchBlocks = 400; // 4 s @ 10 ms/bloque
    const PerfResult perf = benchmarkLoop(
        4.0,
        benchBlocks * 480,
        [&] {
            for (unsigned b = 0; b < benchBlocks; ++b) runOneFrame();
        });

    std::cout << std::fixed << std::setprecision(2)
              << "DFN3 ONNX Runtime (EP CPU 1 hilo, arena)"
              << " | frame=480"
              << " | mediana=" << perf.medianRealtimeX << "x (mejor " << perf.bestRealtimeX << "x)"
              << " | CPU=" << perf.cpuPercent << "%"
              << " | ciclos/m=" << perf.medianCyclesPerSample
              << " | allocs/100blq(new/heap)=" << allocs.cppNewCount << "/" << allocs.heapAllocCount << '\n'
              << std::flush;
    } catch (const std::exception& ex) {
        std::cerr << "[F5-PROTO ORT] Excepcion: " << ex.what() << '\n';
    }
}

bool writeWavMono16(const std::filesystem::path& path, const std::vector<float>& samples) {
    drwav_data_format fmt{};
    fmt.container = drwav_container_riff;
    fmt.format = DR_WAVE_FORMAT_PCM;
    fmt.channels = 1;
    fmt.sampleRate = 48000;
    fmt.bitsPerSample = 16;
    drwav wav;
    if (!drwav_init_file_write(&wav, path.string().c_str(), &fmt, nullptr)) return false;
    std::vector<int16_t> pcm(samples.size());
    for (size_t i = 0; i < samples.size(); ++i) {
        const float s = std::clamp(samples[i], -1.0f, 1.0f);
        pcm[i] = static_cast<int16_t>(std::llround(s * 32767.0f));
    }
    drwav_write_pcm_frames(&wav, pcm.size(), pcm.data());
    drwav_uninit(&wav);
    return true;
}

double computeSegmentalSnrDb(const std::vector<float>& clean, const std::vector<float>& test,
                             unsigned latencySamples, bool scaleAlign) {
    constexpr size_t win = 960; // 20 ms
    const size_t windows = clean.size() / win;
    const double activeThresh = std::pow(10.0, -32.0 / 20.0);

    // Alineamiento opcional de ganancia constante (para cadenas con AGC2).
    double scale = 1.0;
    if (scaleAlign) {
        double num = 0.0, den = 0.0;
        for (size_t w = 0; w < windows; ++w) {
            double s2 = 0.0;
            for (size_t i = 0; i < win; ++i) s2 += clean[w * win + i] * clean[w * win + i];
            if (std::sqrt(s2 / win) <= activeThresh) continue;
            for (size_t i = 0; i < win; ++i) {
                const size_t idx = w * win + i;
                const double s = clean[idx];
                const double y = (idx + latencySamples < test.size()) ? test[idx + latencySamples] : 0.0;
                num += s * y;
                den += y * y;
            }
        }
        if (den > 1e-12 && num > 0.0) scale = num / den;
    }

    double sumSegSnr = 0.0;
    size_t activeCount = 0;
    for (size_t w = 0; w < windows; ++w) {
        double sigPow = 0.0;
        double errPow = 0.0;
        for (size_t i = 0; i < win; ++i) {
            const size_t idx = w * win + i;
            const double s = clean[idx];
            const double y = ((idx + latencySamples < test.size()) ? test[idx + latencySamples] : 0.0) * scale;
            const double e = y - s;
            sigPow += s * s;
            errPow += e * e;
        }
        if (std::sqrt(sigPow / win) <= activeThresh) continue;
        const double snr = 10.0 * std::log10((sigPow + 1e-12) / (errPow + 1e-12));
        sumSegSnr += std::clamp(snr, -10.0, 35.0);
        ++activeCount;
    }
    return activeCount ? (sumSegSnr / activeCount) : 0.0;
}

void runQualityBenchmark(LibDfApi& df, const std::filesystem::path& modelPath) {
    const auto cleanRaw = loadWavMono48k(AUDIOHD_F5_CLEAN_WAV);
    if (cleanRaw.empty()) {
        std::cerr << "[F5-PROTO] Falta voz limpia: " << AUDIOHD_F5_CLEAN_WAV << '\n';
        return;
    }

    // Normalizar voz limpia en zona activa a RMS 0.08 y añadir 1.5 s de silencio antes/después.
    double maxAbs = 0.0;
    for (float x : cleanRaw) maxAbs = std::max(maxAbs, static_cast<double>(std::abs(x)));
    size_t firstAct = 0, lastAct = cleanRaw.size() - 1;
    while (firstAct < cleanRaw.size() && std::abs(cleanRaw[firstAct]) < maxAbs * 0.02) ++firstAct;
    while (lastAct > firstAct && std::abs(cleanRaw[lastAct]) < maxAbs * 0.02) --lastAct;

    double actPow = 0.0;
    for (size_t i = firstAct; i <= lastAct; ++i) actPow += cleanRaw[i] * cleanRaw[i];
    const double actRms = std::sqrt(actPow / std::max<size_t>(1, lastAct - firstAct + 1));
    const double normGain = 0.08 / std::max(actRms, 1e-6);

    constexpr size_t pad = 48000 + 24000; // 1.5 s
    const size_t spokenLen = lastAct - firstAct + 1;
    const size_t totalLen = ((pad * 2 + spokenLen + 479) / 480) * 480;
    std::vector<float> clean(totalLen, 0.0f);
    for (size_t i = 0; i < spokenLen; ++i) {
        clean[pad + i] = static_cast<float>(std::clamp(cleanRaw[firstAct + i] * normGain, -0.95, 0.95));
    }

    // Ruido no estacionario reproducible: ventilador + teclado mecánico + calle/babble modulado.
    std::vector<float> noise(totalLen, 0.0f);
    uint64_t rng = 0x2026113099ABCDEFULL;
    auto nextUniform = [&] {
        rng = rng * 6364136223846793005ULL + 1442695040888963407ULL;
        return static_cast<double>((rng >> 11) & 0x1FFFFFULL) / static_cast<double>(0x200000ULL) * 2.0 - 1.0;
    };
    double lp = 0.0;
    for (size_t i = 0; i < totalLen; ++i) {
        const double t = static_cast<double>(i) / 48000.0;
        const double fan = 0.009 * std::sin(2 * 3.14159265 * 115 * t)
                         + 0.006 * std::sin(2 * 3.14159265 * 230 * t)
                         + 0.003 * std::sin(2 * 3.14159265 * 345 * t);
        const double envStreet = 0.35 + 0.65 * std::abs(std::sin(2 * 3.14159265 * 0.45 * t));
        lp = 0.85 * lp + 0.15 * nextUniform();
        noise[i] = static_cast<float>(fan + envStreet * 0.014 * lp);
    }
    // Ráfagas de teclado mecánico cada 0.32 s.
    for (size_t start = 24000; start + 2400 < totalLen; start += 15360) {
        for (size_t k = 0; k < 2400; ++k) {
            const double decay = std::exp(-static_cast<double>(k) / (48000.0 * 0.008));
            noise[start + k] += static_cast<float>(0.055 * nextUniform() * decay);
        }
    }

    // Escalar ruido para obtener exactamente SNR = 5.0 dB sobre la zona activa de voz.
    double voiceActE = 0.0, noiseActE = 0.0;
    for (size_t i = pad; i < pad + spokenLen; ++i) {
        voiceActE += clean[i] * clean[i];
        noiseActE += noise[i] * noise[i];
    }
    const double targetSnrDb = 5.0;
    const double curSnrDb = 10.0 * std::log10(voiceActE / std::max(noiseActE, 1e-12));
    const double noiseScale = std::pow(10.0, (curSnrDb - targetSnrDb) / 20.0);

    std::vector<float> noisy(totalLen, 0.0f);
    for (size_t i = 0; i < totalLen; ++i) {
        noisy[i] = std::clamp(clean[i] + static_cast<float>(noise[i] * noiseScale), -0.99f, 0.99f);
    }

    const unsigned blocks = static_cast<unsigned>(totalLen / 480);

    // 1) RNNoise solo (sin AGC2/EQ/gate/compresor)
    std::vector<float> outRnnoiseOnly(totalLen, 0.0f);
    {
        DenoiseState* st = rnnoise_create(nullptr);
        std::array<float, 480> inScaled{}, outScaled{};
        for (unsigned b = 0; b < blocks; ++b) {
            for (size_t i = 0; i < 480; ++i) inScaled[i] = noisy[b * 480 + i] * 32768.0f;
            rnnoise_process_frame(st, outScaled.data(), inScaled.data());
            for (size_t i = 0; i < 480; ++i) outRnnoiseOnly[b * 480 + i] = outScaled[i] / 32768.0f;
        }
        rnnoise_destroy(st);
    }

    // 2) DFN3 solo (atten_lim = 30 dB)
    auto runDfnAtten = [&](float attenDb) {
        std::vector<float> out(totalLen, 0.0f);
        DFState* st = df.create(modelPath.string().c_str(), attenDb);
        std::vector<float> inBlk(480, 0.0f);
        for (unsigned b = 0; b < blocks; ++b) {
            std::copy_n(noisy.data() + b * 480, 480, inBlk.data());
            df.processFrame(st, inBlk.data(), out.data() + b * 480);
        }
        df.free(st);
        return out;
    };
    const auto outDfn30 = runDfnAtten(30.0f);

    // 3) Cadena completa con RNNoise delante (MicPipeline estándar)
    std::vector<float> outChainRnnoise(totalLen, 0.0f);
    {
        using namespace audiohd::engine;
        MicPipeline pipe;
        MicBlock blk{};
        for (unsigned b = 0; b < blocks; ++b) {
            std::copy_n(noisy.data() + b * 480, 480, blk.samples.data());
            pipe.process(blk);
            std::copy_n(blk.samples.data(), 480, outChainRnnoise.data() + b * 480);
        }
    }

    // 4) Cadena completa con DFN3 delante (DFN3 30 dB -> AGC2 + gate + post)
    std::vector<float> outChainDfn(totalLen, 0.0f);
    {
        using namespace audiohd::engine;
        MicSettings postOnly;
        postOnly.rnnoise = false;
        MicPipeline pipe(postOnly);
        MicBlock blk{};
        for (unsigned b = 0; b < blocks; ++b) {
            std::copy_n(outDfn30.data() + b * 480, 480, blk.samples.data());
            pipe.process(blk);
            std::copy_n(blk.samples.data(), 480, outChainDfn.data() + b * 480);
        }
    }

    auto findCorrelationLagSamples = [&](const std::vector<float>& out) -> unsigned {
        const unsigned maxLag = static_cast<unsigned>(std::min<size_t>(4800, clean.size() / 4));
        const size_t n = std::min(clean.size(), out.size());
        double bestCorr = -1.0;
        unsigned bestLag = 0;
        for (unsigned lag = 0; lag <= maxLag; ++lag) {
            double corr = 0.0;
            for (size_t i = 0; i + lag < n; ++i) {
                corr += static_cast<double>(clean[i]) * static_cast<double>(out[i + lag]);
            }
            if (corr > bestCorr) {
                bestCorr = corr;
                bestLag = lag;
            }
        }
        return bestLag;
    };

    const unsigned rnOnlyLag = findCorrelationLagSamples(outRnnoiseOnly);
    const unsigned dfnOnlyLag = findCorrelationLagSamples(outDfn30);
    const unsigned chainRnLag = findCorrelationLagSamples(outChainRnnoise);
    const unsigned chainDfnLag = findCorrelationLagSamples(outChainDfn);

    const double baseSegSnr = computeSegmentalSnrDb(clean, noisy, 0, false);
    const double rnOnlySegSnr = computeSegmentalSnrDb(clean, outRnnoiseOnly, rnOnlyLag, false);
    const double dfnOnlySegSnr = computeSegmentalSnrDb(clean, outDfn30, dfnOnlyLag, false);
    const double chainRnSegSnr = computeSegmentalSnrDb(clean, outChainRnnoise, chainRnLag, true);
    const double chainDfnSegSnr = computeSegmentalSnrDb(clean, outChainDfn, chainDfnLag, true);

    const std::filesystem::path fixDir = AUDIOHD_F5_FIXTURES_DIR;
    std::filesystem::create_directories(fixDir);
    writeWavMono16(fixDir / "f5_listen_noisy_5db.wav", noisy);
    writeWavMono16(fixDir / "f5_listen_rnnoise_only.wav", outRnnoiseOnly);
    writeWavMono16(fixDir / "f5_listen_dfn3_only.wav", outDfn30);
    writeWavMono16(fixDir / "f5_listen_chain_rnnoise.wav", outChainRnnoise);
    writeWavMono16(fixDir / "f5_listen_chain_dfn3.wav", outChainDfn);

    std::cout << std::fixed << std::setprecision(2)
              << "=== Calidad (ruido no estacionario a SNR=5.00 dB) ===\n"
              << "Entrada ruidosa               | retardo=0.00 ms | segSNR=" << baseSegSnr << " dB\n"
              << "RNNoise solo                  | retardo=" << (rnOnlyLag / 48.0) << " ms | segSNR=" << rnOnlySegSnr << " dB | delta=" << (rnOnlySegSnr - baseSegSnr) << " dB\n"
              << "DFN3 solo (atten_lim=30 dB)   | retardo=" << (dfnOnlyLag / 48.0) << " ms | segSNR=" << dfnOnlySegSnr << " dB | delta=" << (dfnOnlySegSnr - baseSegSnr) << " dB\n"
              << "Cadena completa + RNNoise     | retardo=" << (chainRnLag / 48.0) << " ms | segSNR=" << chainRnSegSnr << " dB | delta=" << (chainRnSegSnr - baseSegSnr) << " dB\n"
              << "Cadena completa + DFN3 (30dB) | retardo=" << (chainDfnLag / 48.0) << " ms | segSNR=" << chainDfnSegSnr << " dB | delta=" << (chainDfnSegSnr - baseSegSnr) << " dB\n"
              << "WAVs guardados en " << fixDir.string() << "\\f5_listen_*.wav\n";
}

} // namespace

int runF5Proto() {
    std::filesystem::path exeDir = [] {
        wchar_t buf[MAX_PATH]{};
        GetModuleFileNameW(nullptr, buf, MAX_PATH);
        return std::filesystem::path(buf).parent_path();
    }();

    const std::filesystem::path fixturePath = AUDIOHD_F5_FIXTURE_WAV;
    const auto fixture = loadWavMono48k(fixturePath);
    if (fixture.empty()) {
        std::cerr << "[F5-PROTO] No se pudo cargar " << fixturePath << '\n';
        return 1;
    }

    std::cout << "=== Banco F5 Proto (48 kHz, bloques de 480 = 10 ms) ===\n";
    runRnnoiseBaseline(fixture);

    LibDfApi df;
    const auto dfDllPath = exeDir / "df.dll";
    if (!df.load(dfDllPath)) {
        std::cerr << "[F5-PROTO] No se pudo cargar " << dfDllPath << '\n';
        return 1;
    }

    runDfn3Variant(df, "DFN3 libDF (lookahead defecto)", AUDIOHD_F5_MODEL_DEF, fixture);
    runDfn3OnnxProto();
    runSteamAudio71Proto();
    runQualityBenchmark(df, AUDIOHD_F5_MODEL_DEF);
    return 0;
}

} // namespace audiohd::bench
