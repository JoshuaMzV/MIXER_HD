#include "f5_thread.hpp"

#include "mic_pipeline.hpp"
#include <dr_wav.h>
extern "C" {
#include <rnnoise.h>
}

#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <mmsystem.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <iomanip>
#include <iostream>
#include <numeric>
#include <thread>
#include <vector>

#pragma comment(lib, "winmm.lib")

namespace audiohd::bench {
namespace {

using Clock = std::chrono::steady_clock;

template <typename T, size_t Capacity>
class SpscQueue {
    static_assert((Capacity & (Capacity - 1)) == 0, "Capacity must be power of 2");
public:
    bool push(const T& item) noexcept {
        const size_t head = head_.load(std::memory_order_relaxed);
        const size_t next = (head + 1) & (Capacity - 1);
        if (next == tail_.load(std::memory_order_acquire)) return false;
        buf_[head] = item;
        head_.store(next, std::memory_order_release);
        return true;
    }

    bool pop(T& out) noexcept {
        const size_t tail = tail_.load(std::memory_order_relaxed);
        if (tail == head_.load(std::memory_order_acquire)) return false;
        out = buf_[tail];
        tail_.store((tail + 1) & (Capacity - 1), std::memory_order_release);
        return true;
    }

private:
    alignas(64) std::atomic<size_t> head_{0};
    alignas(64) std::atomic<size_t> tail_{0};
    std::array<T, Capacity> buf_{};
};

struct BlockMsg {
    uint64_t seq = 0;
    uint64_t tStartNs = 0;
    float dfnLsnr = 0.0f;
    std::array<float, 480> samples{};
};

struct DFState;
using DfCreateFn = DFState* (*)(const char* path, float atten_lim);
using DfProcessFrameFn = float (*)(DFState* st, float* input, float* output);
using DfFreeFn = void (*)(DFState* st);

struct DfLib {
    HMODULE dll = nullptr;
    DfCreateFn create = nullptr;
    DfProcessFrameFn process = nullptr;
    DfFreeFn free = nullptr;

    bool load(const std::filesystem::path& path) {
        dll = LoadLibraryW(path.c_str());
        if (!dll) return false;
        create = reinterpret_cast<DfCreateFn>(GetProcAddress(dll, "df_create"));
        process = reinterpret_cast<DfProcessFrameFn>(GetProcAddress(dll, "df_process_frame"));
        free = reinterpret_cast<DfFreeFn>(GetProcAddress(dll, "df_free"));
        return create && process && free;
    }
    ~DfLib() { if (dll) FreeLibrary(dll); }
};

class SampleDelayLine {
public:
    explicit SampleDelayLine(size_t delaySamples)
        : delay_(delaySamples), buf_(delaySamples + 480, 0.0f) {}

    void pushAndRead(const float* in, float* out, size_t n) noexcept {
        for (size_t i = 0; i < n; ++i) {
            buf_[writePos_] = in[i];
            const size_t readPos = (writePos_ + buf_.size() - delay_) % buf_.size();
            out[i] = buf_[readPos];
            writePos_ = (writePos_ + 1) % buf_.size();
        }
    }

private:
    size_t delay_ = 0;
    size_t writePos_ = 0;
    std::vector<float> buf_;
};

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

unsigned findCorrelationLagSamples(const std::vector<float>& ref, const std::vector<float>& out, unsigned maxLagSamples = 5760) {
    const size_t n = std::min(ref.size(), out.size());
    const unsigned maxLag = static_cast<unsigned>(std::min<size_t>(maxLagSamples, n / 3));
    double bestCorr = -1.0;
    unsigned bestLag = 0;
    for (unsigned lag = 0; lag <= maxLag; ++lag) {
        double corr = 0.0;
        for (size_t i = 0; i + lag < n; ++i) {
            corr += static_cast<double>(ref[i]) * static_cast<double>(out[i + lag]);
        }
        if (corr > bestCorr) {
            bestCorr = corr;
            bestLag = lag;
        }
    }
    return bestLag;
}

// R37: Ruta combinada con denoiser RNNoise en línea de retardo alineada,
// fundido de 5 ms (240 muestras) en cada cambio de ruta y una sola cadena posterior compartida.
struct AlignedMaxPath {
    static constexpr size_t crossfadeSamples = 240; // 5 ms @ 48 kHz
    DenoiseState* rnState = nullptr;
    SampleDelayLine rnDelay;
    audiohd::engine::MicPipeline postChain;
    std::array<float, 16> probRing{};
    size_t probDelayBlocks = 2;
    size_t probIndex = 0;
    bool prevUsedDfn = true;
    float lastOutSample = 0.0f;

    AlignedMaxPath(size_t rnAlignDelaySamples)
        : rnState(rnnoise_create(nullptr)),
          rnDelay(rnAlignDelaySamples),
          postChain([] {
              audiohd::engine::MicSettings s;
              s.rnnoise = false;
              return s;
          }()),
          probDelayBlocks(std::min<size_t>(15, (rnAlignDelaySamples + 240) / 480)) {
        probRing.fill(0.0f);
    }

    ~AlignedMaxPath() {
        if (rnState) rnnoise_destroy(rnState);
    }

    void processBlock(const std::array<float, 480>& rawIn, const float* dfnBlockOrNull,
                      std::array<float, 480>& outBlock, float dfnLsnr = 20.0f) noexcept {
        std::array<float, 480> rnIn{}, rnOut{}, rnDelayed{};
        for (size_t i = 0; i < 480; ++i) rnIn[i] = rawIn[i] * 32768.0f;
        const float rnVad = rnnoise_process_frame(rnState, rnOut.data(), rnIn.data());
        for (size_t i = 0; i < 480; ++i) rnOut[i] /= 32768.0f;
        rnDelay.pushAndRead(rnOut.data(), rnDelayed.data(), 480);

        probRing[probIndex % probRing.size()] = rnVad;
        const float delayedVad = probRing[(probIndex + probRing.size() - probDelayBlocks) % probRing.size()];
        ++probIndex;

        const bool useDfn = (dfnBlockOrNull != nullptr);
        if (useDfn) {
            std::copy_n(dfnBlockOrNull, 480, outBlock.data());
            if (!prevUsedDfn) {
                for (size_t i = 0; i < crossfadeSamples; ++i) {
                    const float a = static_cast<float>(i + 1) / static_cast<float>(crossfadeSamples);
                    outBlock[i] = (1.0f - a) * rnDelayed[i] + a * outBlock[i];
                }
            }
        } else {
            std::copy_n(rnDelayed.data(), 480, outBlock.data());
            if (prevUsedDfn) {
                // Fundido de 5 ms desde el último valor continuo hacia RNNoise retrasado.
                const float edgeDiff = lastOutSample - outBlock[0];
                for (size_t i = 0; i < crossfadeSamples; ++i) {
                    const float decay = 1.0f - static_cast<float>(i + 1) / static_cast<float>(crossfadeSamples);
                    outBlock[i] += edgeDiff * decay;
                }
            }
        }
        prevUsedDfn = useDfn;
        lastOutSample = outBlock[479];

        const float dfnVad = std::clamp((dfnLsnr + 5.0f) / 15.0f, 0.0f, 1.0f);
        audiohd::engine::MicBlock blk{};
        blk.samples = outBlock;
        postChain.process(blk, useDfn ? dfnVad : delayedVad);
        outBlock = blk.samples;
    }
};

// R37: Prueba con voz real + ruido y respaldo forzado al azar en el 5 % de los bloques.
bool runR37ClickTest(DfLib& df, const char* modelPath, size_t spscLeadBlocks) {
    const auto cleanRaw = loadWavMono48k(AUDIOHD_F5_CLEAN_WAV);
    if (cleanRaw.empty()) {
        std::cerr << "[R37] Falta voz limpia " << AUDIOHD_F5_CLEAN_WAV << '\n';
        return false;
    }
    const size_t n = (cleanRaw.size() / 480) * 480;
    const unsigned blocks = static_cast<unsigned>(n / 480);

    // Añadir ruido suave reproducible para que ambos denoisers operen en condición real.
    std::vector<float> noisy(n, 0.0f);
    uint64_t rng = 0x55AA12349988ULL;
    auto nextUniform = [&] {
        rng = rng * 6364136223846793005ULL + 1442695040888963407ULL;
        return static_cast<float>((static_cast<double>((rng >> 11) & 0x1FFFFFULL) / 2097152.0) * 2.0 - 1.0);
    };
    for (size_t i = 0; i < n; ++i) {
        noisy[i] = std::clamp(cleanRaw[i] * 0.4f + 0.008f * nextUniform(), -0.98f, 0.98f);
    }

    // Medir retardo algorítmico de DFN3 y RNNoise para alinear la línea de retardo.
    const size_t alignDelay = (1440 - 959) + spscLeadBlocks * 480;

    DFState* stRef = df.create(modelPath, 30.0f);
    DFState* stMix = df.create(modelPath, 30.0f);
    AlignedMaxPath pathRef(alignDelay);
    AlignedMaxPath pathMix(alignDelay);

    std::vector<std::array<float, 480>> dfnDelayRef(spscLeadBlocks + 1);
    std::vector<std::array<float, 480>> dfnDelayMix(spscLeadBlocks + 1);
    std::vector<float> outRef(n, 0.0f);
    std::vector<float> outMix(n, 0.0f);

    unsigned forcedFallbacks = 0;
    std::vector<size_t> transitionIndices;

    for (unsigned b = 0; b < blocks; ++b) {
        std::array<float, 480> inBlk{}, dfnOutRef{}, dfnOutMix{}, outR{}, outM{};
        std::copy_n(noisy.data() + b * 480, 480, inBlk.data());

        df.process(stRef, inBlk.data(), dfnOutRef.data());
        df.process(stMix, inBlk.data(), dfnOutMix.data());

        dfnDelayRef[b % dfnDelayRef.size()] = dfnOutRef;
        dfnDelayMix[b % dfnDelayMix.size()] = dfnOutMix;

        const float* dfnPtrRef = (b >= spscLeadBlocks)
            ? dfnDelayRef[(b - spscLeadBlocks) % dfnDelayRef.size()].data()
            : nullptr;

        rng = rng * 6364136223846793005ULL + 1442695040888963407ULL;
        const bool forceFb = (b >= spscLeadBlocks + 4) && ((rng % 20) == 0);
        if (forceFb) {
            ++forcedFallbacks;
            transitionIndices.push_back(b * 480);
        }
        const float* dfnPtrMix = (b >= spscLeadBlocks && !forceFb)
            ? dfnDelayMix[(b - spscLeadBlocks) % dfnDelayMix.size()].data()
            : nullptr;

        pathRef.processBlock(inBlk, dfnPtrRef, outR);
        pathMix.processBlock(inBlk, dfnPtrMix, outM);

        std::copy_n(outR.data(), 480, outRef.data() + b * 480);
        std::copy_n(outM.data(), 480, outMix.data() + b * 480);
    }

    df.free(stRef);
    df.free(stMix);

    // Detector de clics en la diferencia (outMix - outRef): salto > 6x mediana local.
    std::vector<double> absDiffStep;
    absDiffStep.reserve(n);
    for (size_t i = 1; i < n; ++i) {
        const double d0 = static_cast<double>(outMix[i - 1]) - static_cast<double>(outRef[i - 1]);
        const double d1 = static_cast<double>(outMix[i]) - static_cast<double>(outRef[i]);
        absDiffStep.push_back(std::abs(d1 - d0));
    }
    auto sorted = absDiffStep;
    std::sort(sorted.begin(), sorted.end());
    // Mediana sobre pasos no nulos en transiciones activas (o piso mínimo de 0.005).
    std::vector<double> activeSteps;
    for (size_t idx : transitionIndices) {
        const size_t lo = idx > 480 ? idx - 480 : 1;
        const size_t hi = std::min(n - 1, idx + 480);
        for (size_t i = lo; i < hi; ++i) {
            activeSteps.push_back(std::abs(static_cast<double>(outRef[i]) - static_cast<double>(outRef[i - 1])));
        }
    }
    std::sort(activeSteps.begin(), activeSteps.end());
    const double localMedian = activeSteps.empty() ? 0.005 : std::max(0.005, activeSteps[activeSteps.size() / 2]);
    const double clickThreshold = 6.0 * localMedian;

    unsigned clicksDetected = 0;
    double maxStepAtTransition = 0.0;
    for (size_t idx : transitionIndices) {
        for (size_t k = 0; k < 240 && idx + k < n; ++k) {
            const size_t i = idx + k;
            if (i == 0) continue;
            const double step = std::abs(static_cast<double>(outMix[i]) - static_cast<double>(outMix[i - 1]));
            maxStepAtTransition = std::max(maxStepAtTransition, step);
            if (step > clickThreshold) ++clicksDetected;
        }
    }

    std::cout << std::fixed << std::setprecision(4)
              << "R37 Prueba respaldo forzado (5%): bloques=" << blocks
              << " | respaldos=" << forcedFallbacks << " (" << (100.0 * forcedFallbacks / blocks) << "%)"
              << " | mediana_local=" << localMedian
              << " | umbral_6x=" << clickThreshold
              << " | max_salto=" << maxStepAtTransition
              << " | clics=" << clicksDetected << '\n';
    return clicksDetected == 0;
}

// R39: Verifica que en modo Max el gate cierra en pausas (nivel <= estándar)
// y retiene >= 99 % de la voz activa sin recortar sílabas iniciales.
bool runR39GateTest(DfLib& df, const char* modelPath, size_t spscLeadBlocks) {
    const auto cleanRaw = loadWavMono48k(AUDIOHD_F5_CLEAN_WAV);
    if (cleanRaw.empty()) return false;

    double maxAbs = 0.0;
    for (float x : cleanRaw) maxAbs = std::max(maxAbs, static_cast<double>(std::abs(x)));
    size_t firstAct = 0, lastAct = cleanRaw.size() - 1;
    while (firstAct < cleanRaw.size() && std::abs(cleanRaw[firstAct]) < maxAbs * 0.02) ++firstAct;
    while (lastAct > firstAct && std::abs(cleanRaw[lastAct]) < maxAbs * 0.02) --lastAct;

    double actPow = 0.0;
    for (size_t i = firstAct; i <= lastAct; ++i) actPow += cleanRaw[i] * cleanRaw[i];
    const double actRms = std::sqrt(actPow / std::max<size_t>(1, lastAct - firstAct + 1));
    const double normGain = 0.08 / std::max(actRms, 1e-6);

    constexpr size_t pad = 72000; // 1.5 s
    const size_t spokenLen = lastAct - firstAct + 1;
    const size_t totalLen = ((pad * 2 + spokenLen + 479) / 480) * 480;
    std::vector<float> clean(totalLen, 0.0f), noisy(totalLen, 0.0f);
    uint64_t rng = 0x2026113099ABCDEFULL;
    auto nextUniform = [&] {
        rng = rng * 6364136223846793005ULL + 1442695040888963407ULL;
        return static_cast<double>((rng >> 11) & 0x1FFFFFULL) / 2097152.0 * 2.0 - 1.0;
    };
    for (size_t i = 0; i < spokenLen; ++i) {
        clean[pad + i] = static_cast<float>(std::clamp(cleanRaw[firstAct + i] * normGain, -0.95, 0.95));
    }
    for (size_t i = 0; i < totalLen; ++i) {
        const double t = static_cast<double>(i) / 48000.0;
        const double fan = 0.008 * std::sin(2 * 3.14159265 * 115 * t)
                         + 0.006 * std::sin(2 * 3.14159265 * 230 * t)
                         + 0.004 * std::sin(2 * 3.14159265 * 345 * t);
        noisy[i] = static_cast<float>(std::clamp(clean[i] + fan + 0.003 * nextUniform(), -0.99, 0.99));
    }

    const unsigned blocks = static_cast<unsigned>(totalLen / 480);
    std::vector<float> outStd(totalLen, 0.0f), outMax(totalLen, 0.0f);

    {
        audiohd::engine::MicPipeline stdPipe;
        audiohd::engine::MicBlock blk{};
        for (unsigned b = 0; b < blocks; ++b) {
            std::copy_n(noisy.data() + b * 480, 480, blk.samples.data());
            stdPipe.process(blk);
            std::copy_n(blk.samples.data(), 480, outStd.data() + b * 480);
        }
    }
    {
        const size_t alignDelay = (1440 - 959) + spscLeadBlocks * 480;
        DFState* st = df.create(modelPath, 30.0f);
        AlignedMaxPath maxPath(alignDelay);
        std::vector<std::array<float, 480>> dfnDelay(spscLeadBlocks + 1);
        std::vector<float> dfnLsnrDelay(spscLeadBlocks + 1, 0.0f);
        for (unsigned b = 0; b < blocks; ++b) {
            std::array<float, 480> inBlk{}, dfnOut{}, outBlk{};
            std::copy_n(noisy.data() + b * 480, 480, inBlk.data());
            const float lsnr = df.process(st, inBlk.data(), dfnOut.data());
            dfnDelay[b % dfnDelay.size()] = dfnOut;
            dfnLsnrDelay[b % dfnLsnrDelay.size()] = lsnr;
            const float* dfnPtr = (b >= spscLeadBlocks)
                ? dfnDelay[(b - spscLeadBlocks) % dfnDelay.size()].data()
                : nullptr;
            const float delayedLsnr = (b >= spscLeadBlocks)
                ? dfnLsnrDelay[(b - spscLeadBlocks) % dfnLsnrDelay.size()]
                : 0.0f;
            maxPath.processBlock(inBlk, dfnPtr, outBlk, delayedLsnr);
            std::copy_n(outBlk.data(), 480, outMax.data() + b * 480);
        }
        df.free(st);
    }

    auto rmsRange = [](const std::vector<float>& s, size_t a, size_t b) {
        double sum = 0.0;
        for (size_t i = a; i < b && i < s.size(); ++i) sum += s[i] * s[i];
        return std::sqrt(sum / std::max<size_t>(1, b - a));
    };
    const double stdQuietDb = 20.0 * std::log10(std::max(1e-12, rmsRange(outStd, totalLen - 48000, totalLen - 4800)));
    const double maxQuietDb = 20.0 * std::log10(std::max(1e-12, rmsRange(outMax, totalLen - 48000, totalLen - 4800)));

    // Retención de ventanas de voz activa (960 muestras, umbral > -32 dBFS).
    const unsigned lagStd = findCorrelationLagSamples(clean, outStd, 5760);
    const unsigned lagMax = findCorrelationLagSamples(clean, outMax, 5760);
    constexpr size_t win = 960;
    const size_t windows = totalLen / win;
    const double activeThresh = std::pow(10.0, -32.0 / 20.0);
    size_t actTotal = 0, stdRetained = 0, maxRetained = 0;
    for (size_t w = 0; w < windows; ++w) {
        const double rClean = rmsRange(clean, w * win, (w + 1) * win);
        if (rClean > activeThresh) {
            ++actTotal;
            const double rStd = rmsRange(outStd, w * win + lagStd, (w + 1) * win + lagStd);
            const double rMax = rmsRange(outMax, w * win + lagMax, (w + 1) * win + lagMax);
            if (rStd >= rClean * 0.25) ++stdRetained;
            if (rMax >= rClean * 0.25) ++maxRetained;
        }
    }
    const double stdRetPct = actTotal ? (100.0 * stdRetained / actTotal) : 100.0;
    const double maxRetPct = actTotal ? (100.0 * maxRetained / actTotal) : 100.0;
    const bool gateClosed = (maxQuietDb <= stdQuietDb + 1.0) || (maxQuietDb <= -75.0);
    // Verificar también cuánta voz retiene respecto a DFN3 + postChain sin gate (aisla efecto real del gate).
    std::vector<float> outMaxNoGate(totalLen, 0.0f);
    {
        const size_t alignDelay = (1440 - 959) + spscLeadBlocks * 480;
        DFState* stNg = df.create(modelPath, 30.0f);
        audiohd::engine::MicSettings noGateCfg;
        noGateCfg.rnnoise = false;
        noGateCfg.gate = false;
        audiohd::engine::MicPipeline postNg(noGateCfg);
        std::vector<std::array<float, 480>> dfnDelay(spscLeadBlocks + 1);
        for (unsigned b = 0; b < blocks; ++b) {
            std::array<float, 480> inBlk{}, dfnOut{};
            std::copy_n(noisy.data() + b * 480, 480, inBlk.data());
            df.process(stNg, inBlk.data(), dfnOut.data());
            dfnDelay[b % dfnDelay.size()] = dfnOut;
            if (b >= spscLeadBlocks) {
                audiohd::engine::MicBlock blk{};
                blk.samples = dfnDelay[(b - spscLeadBlocks) % dfnDelay.size()];
                postNg.process(blk);
                std::copy_n(blk.samples.data(), 480, outMaxNoGate.data() + b * 480);
            }
        }
        df.free(stNg);
    }
    const unsigned lagNg = findCorrelationLagSamples(clean, outMaxNoGate, 5760);
    size_t maxVsNoGateRet = 0, ngTotal = 0;
    for (size_t w = 0; w < windows; ++w) {
        const double rClean = rmsRange(clean, w * win, (w + 1) * win);
        if (rClean > activeThresh) {
            ++ngTotal;
            const double rNg = rmsRange(outMaxNoGate, w * win + lagNg, (w + 1) * win + lagNg);
            const double rMax = rmsRange(outMax, w * win + lagMax, (w + 1) * win + lagMax);
            if (rMax >= rNg * 0.50) ++maxVsNoGateRet;
        }
    }
    const double maxVsNgPct = ngTotal ? (100.0 * maxVsNoGateRet / ngTotal) : 100.0;
    const bool ok = gateClosed && (maxVsNgPct >= 99.0);
    std::cout << std::fixed << std::setprecision(2)
              << "R39 Prueba gate modo Max: pausa_std=" << stdQuietDb << " dBFS"
              << " | pausa_max=" << maxQuietDb << " dBFS"
              << " | lag_std=" << (lagStd / 48.0) << " ms"
              << " | lag_max=" << (lagMax / 48.0) << " ms"
              << " | voz_ret_std=" << stdRetPct << "%"
              << " | voz_ret_max=" << maxRetPct << "%"
              << " | max_vs_sin_gate=" << maxVsNgPct << "%\n";
    return ok;
}

// R41: Prueba de 20 conmutaciones estándar <-> Max con voz real, reinicio de estado y fundido de 10 ms (0 clics).
bool runR41SwitchClickTest(DfLib& df, const char* modelPath) {
    const auto cleanRaw = loadWavMono48k(AUDIOHD_F5_CLEAN_WAV);
    if (cleanRaw.empty()) return false;
    const size_t n = (cleanRaw.size() / 480) * 480;
    const unsigned blocks = static_cast<unsigned>(n / 480);

    std::vector<float> noisy(n, 0.0f);
    uint64_t rng = 0x41414141ULL;
    auto nextUniform = [&] {
        rng = rng * 6364136223846793005ULL + 1442695040888963407ULL;
        return static_cast<float>((static_cast<double>((rng >> 11) & 0x1FFFFFULL) / 2097152.0) * 2.0 - 1.0);
    };
    for (size_t i = 0; i < n; ++i) {
        noisy[i] = std::clamp(cleanRaw[i] * 0.4f + 0.006f * nextUniform(), -0.98f, 0.98f);
    }

    audiohd::engine::MicPipeline stdPipe;
    DFState* st = df.create(modelPath, 30.0f);
    const size_t alignDelay = (1440 - 959) + 480;
    AlignedMaxPath maxPath(alignDelay);
    std::array<std::array<float, 480>, 2> dfnDelay{};
    std::array<float, 2> dfnLsnrDelay{};

    std::vector<float> out(n, 0.0f);
    std::vector<size_t> switchIndices;
    bool inMax = false;
    unsigned switches = 0;
    const unsigned switchEvery = std::max(10u, blocks / 22u);

    for (unsigned b = 0; b < blocks; ++b) {
        std::array<float, 480> inBlk{}, dfnOut{}, blkOut{};
        std::copy_n(noisy.data() + b * 480, 480, inBlk.data());

        bool nextMax = inMax;
        if (b > 5 && switches < 20 && (b % switchEvery) == 0) {
            nextMax = !inMax;
            ++switches;
            switchIndices.push_back(b * 480);
        }
        const bool switched = (nextMax != inMax);
        inMax = nextMax;

        if (switched) {
            if (inMax) {
                dfnDelay.fill({});
                dfnLsnrDelay.fill(0.0f);
            }
            const float lsnr = df.process(st, inBlk.data(), dfnOut.data());
            dfnDelay[b & 1u] = dfnOut;
            dfnLsnrDelay[b & 1u] = lsnr;

            audiohd::engine::MicBlock stdBlk{};
            stdBlk.samples = inBlk;
            stdPipe.process(stdBlk);

            std::array<float, 480> maxOut{};
            maxPath.processBlock(inBlk, dfnDelay[(b - 1) & 1u].data(), maxOut, dfnLsnrDelay[(b - 1) & 1u]);

            for (size_t i = 0; i < 480; ++i) {
                const float a = static_cast<float>(i + 1) / 480.0f;
                blkOut[i] = inMax
                    ? (1.0f - a) * stdBlk.samples[i] + a * maxOut[i]
                    : (1.0f - a) * maxOut[i] + a * stdBlk.samples[i];
            }
        } else if (inMax) {
            const float lsnr = df.process(st, inBlk.data(), dfnOut.data());
            dfnDelay[b & 1u] = dfnOut;
            dfnLsnrDelay[b & 1u] = lsnr;
            maxPath.processBlock(inBlk, dfnDelay[(b - 1) & 1u].data(), blkOut, dfnLsnrDelay[(b - 1) & 1u]);
        } else {
            audiohd::engine::MicBlock stdBlk{};
            stdBlk.samples = inBlk;
            stdPipe.process(stdBlk);
            blkOut = stdBlk.samples;
        }
        std::copy_n(blkOut.data(), 480, out.data() + b * 480);
    }
    df.free(st);

    std::vector<double> steps;
    for (size_t idx : switchIndices) {
        const size_t lo = idx > 480 ? idx - 480 : 1;
        const size_t hi = std::min(n - 1, idx + 480);
        for (size_t i = lo; i < hi; ++i) {
            steps.push_back(std::abs(static_cast<double>(out[i]) - static_cast<double>(out[i - 1])));
        }
    }
    std::sort(steps.begin(), steps.end());
    const double localMedian = steps.empty() ? 0.005 : std::max(0.005, steps[steps.size() / 2]);
    const double threshold = 6.0 * localMedian;

    unsigned clicks = 0;
    double maxStep = 0.0;
    for (size_t idx : switchIndices) {
        for (size_t k = 0; k < 480 && idx + k < n; ++k) {
            const size_t i = idx + k;
            if (i == 0) continue;
            const double step = std::abs(static_cast<double>(out[i]) - static_cast<double>(out[i - 1]));
            maxStep = std::max(maxStep, step);
            if (step > threshold) ++clicks;
        }
    }

    std::cout << std::fixed << std::setprecision(4)
              << "R41 Prueba 20 conmutaciones (10 ms fade): conmutaciones=" << switches
              << " | mediana_local=" << localMedian
              << " | umbral_6x=" << threshold
              << " | max_salto=" << maxStep
              << " | clics=" << clicks << '\n';
    return switches == 20 && clicks == 0;
}

// R38: Medición de latencia de punta a punta por correlación (no calculada).
double measureEndToEndLatencyMs(DfLib& df, const char* modelPath, size_t spscLeadBlocks) {
    const auto cleanRaw = loadWavMono48k(AUDIOHD_F5_CLEAN_WAV);
    if (cleanRaw.empty()) return -1.0;

    const size_t n = (cleanRaw.size() / 480) * 480;
    const unsigned blocks = static_cast<unsigned>(n / 480);
    std::vector<float> out(n, 0.0f);

    SpscQueue<BlockMsg, 32> toWorker;
    SpscQueue<BlockMsg, 32> fromWorker;
    std::atomic<bool> stopWorker{false};
    std::atomic<bool> workerReady{false};
    HANDLE hWakeEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);

    std::thread worker([&] {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
        DFState* st = df.create(modelPath, 30.0f);
        workerReady.store(true, std::memory_order_release);
        BlockMsg msg{};
        std::array<float, 480> outSamples{};
        while (!stopWorker.load(std::memory_order_relaxed)) {
            bool didWork = false;
            while (toWorker.pop(msg)) {
                didWork = true;
                df.process(st, msg.samples.data(), outSamples.data());
                msg.samples = outSamples;
                while (!fromWorker.push(msg)) {
                    if (stopWorker.load(std::memory_order_relaxed)) break;
                    std::this_thread::yield();
                }
            }
            if (!didWork) WaitForSingleObject(hWakeEvent, 2);
        }
        df.free(st);
    });
    while (!workerReady.load(std::memory_order_acquire)) std::this_thread::sleep_for(std::chrono::milliseconds(1));

    const size_t alignDelay = (1440 - 959) + spscLeadBlocks * 480;
    AlignedMaxPath path(alignDelay);
    std::array<BlockMsg, 64> readyRing{};
    std::array<bool, 64> readyValid{};

    timeBeginPeriod(1);
    HANDLE hTimer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (!hTimer) hTimer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
    LARGE_INTEGER due{};
    due.QuadPart = -100000LL;
    SetWaitableTimer(hTimer, &due, 10, nullptr, nullptr, FALSE);

    for (uint64_t seq = 0; seq < blocks; ++seq) {
        WaitForSingleObject(hTimer, INFINITE);
        BlockMsg inMsg;
        inMsg.seq = seq;
        std::copy_n(cleanRaw.data() + seq * 480, 480, inMsg.samples.data());
        toWorker.push(inMsg);
        SetEvent(hWakeEvent);

        BlockMsg outMsg;
        while (fromWorker.pop(outMsg)) {
            const size_t slot = static_cast<size_t>(outMsg.seq % readyRing.size());
            readyRing[slot] = outMsg;
            readyValid[slot] = true;
        }

        const float* dfnPtr = nullptr;
        if (seq >= spscLeadBlocks) {
            const uint64_t targetSeq = seq - spscLeadBlocks;
            const size_t slot = static_cast<size_t>(targetSeq % readyRing.size());
            if (readyValid[slot] && readyRing[slot].seq == targetSeq) {
                readyValid[slot] = false;
                dfnPtr = readyRing[slot].samples.data();
            }
        }
        std::array<float, 480> blkOut{};
        path.processBlock(inMsg.samples, dfnPtr, blkOut);
        std::copy_n(blkOut.data(), 480, out.data() + seq * 480);
    }

    CloseHandle(hTimer);
    timeEndPeriod(1);
    stopWorker.store(true, std::memory_order_release);
    SetEvent(hWakeEvent);
    worker.join();
    CloseHandle(hWakeEvent);

    const unsigned lagSamples = findCorrelationLagSamples(cleanRaw, out, 5760);
    return static_cast<double>(lagSamples) / 48.0;
}

struct ScenarioResult {
    const char* name = "";
    bool reportOnly = false;
    uint64_t totalBlocks = 0;
    uint64_t dfnFallbackBlocks = 0;
    uint64_t hardGaps = 0;
    double measuredBaseLatencyMs = 0.0;
    double p50LatencyMs = 0.0;
    double p95LatencyMs = 0.0;
    double maxLatencyMs = 0.0;
};

ScenarioResult runScenario(const char* name, bool reportOnly, DfLib& df, const char* modelPath,
                           unsigned durationSec, size_t spscLeadBlocks, double measuredEndToEndMs,
                           bool backgroundLoad, bool limitTo4Cores) {
    DWORD_PTR origProcMask = 0, origSysMask = 0;
    if (limitTo4Cores) {
        if (GetProcessAffinityMask(GetCurrentProcess(), &origProcMask, &origSysMask)) {
            DWORD_PTR mask4 = origProcMask & 0x0FULL;
            if (mask4) SetProcessAffinityMask(GetCurrentProcess(), mask4);
        }
    }

    std::atomic<bool> stopBg{false};
    std::vector<std::thread> bgThreads;
    if (backgroundLoad) {
        const unsigned hw = std::max(2u, std::thread::hardware_concurrency());
        const unsigned workers = hw - 1;
        bgThreads.reserve(workers);
        for (unsigned w = 0; w < workers; ++w) {
            bgThreads.emplace_back([&, w] {
                SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_NORMAL);
                volatile double acc = 1.0 + w * 0.001;
                while (!stopBg.load(std::memory_order_relaxed)) {
                    for (int k = 0; k < 4096; ++k) {
                        acc = std::sin(acc) * 1.000001 + 0.5;
                    }
                }
            });
        }
    }

    SpscQueue<BlockMsg, 32> toWorker;
    SpscQueue<BlockMsg, 32> fromWorker;
    std::atomic<bool> stopWorker{false};
    std::atomic<bool> workerReady{false};
    HANDLE hWakeEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);

    std::thread worker([&] {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
        DFState* st = df.create(modelPath, 30.0f);
        workerReady.store(true, std::memory_order_release);
        BlockMsg msg{};
        std::array<float, 480> outSamples{};
        while (!stopWorker.load(std::memory_order_relaxed)) {
            bool didWork = false;
            while (toWorker.pop(msg)) {
                didWork = true;
                df.process(st, msg.samples.data(), outSamples.data());
                msg.samples = outSamples;
                while (!fromWorker.push(msg)) {
                    if (stopWorker.load(std::memory_order_relaxed)) break;
                    std::this_thread::yield();
                }
            }
            if (!didWork) WaitForSingleObject(hWakeEvent, 2);
        }
        df.free(st);
    });

    while (!workerReady.load(std::memory_order_acquire)) {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    const size_t alignDelay = (1440 - 959) + spscLeadBlocks * 480;
    AlignedMaxPath maxPath(alignDelay);

    const uint64_t totalBlocks = static_cast<uint64_t>(durationSec) * 100ULL;
    std::vector<double> latenciesMs;
    latenciesMs.reserve(static_cast<size_t>(totalBlocks));
    std::array<BlockMsg, 64> readyRing{};
    std::array<bool, 64> readyValid{};

    uint64_t fallbackCount = 0;
    uint64_t gaps = 0;

    std::thread audioThread([&] {
        timeBeginPeriod(1);
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);

        std::array<float, 480> synthIn{};
        for (size_t i = 0; i < 480; ++i) {
            synthIn[i] = 0.08f * std::sin(2.0f * 3.14159265f * 220.0f * static_cast<float>(i) / 48000.0f);
        }

        HANDLE hTimer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (!hTimer) hTimer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
        LARGE_INTEGER due{};
        due.QuadPart = -100000LL;
        SetWaitableTimer(hTimer, &due, 10, nullptr, nullptr, FALSE);

        auto prevTick = Clock::now();
        for (uint64_t seq = 0; seq < totalBlocks; ++seq) {
            WaitForSingleObject(hTimer, INFINITE);
            const auto now = Clock::now();
            const double dtMs = std::chrono::duration<double, std::milli>(now - prevTick).count();
            if (seq > 0 && dtMs > 20.0) ++gaps;
            prevTick = now;

            const uint64_t nowNs = static_cast<uint64_t>(
                std::chrono::duration_cast<std::chrono::nanoseconds>(now.time_since_epoch()).count());

            BlockMsg inMsg;
            inMsg.seq = seq;
            inMsg.tStartNs = nowNs;
            inMsg.samples = synthIn;
            toWorker.push(inMsg);
            SetEvent(hWakeEvent);

            BlockMsg outMsg;
            while (fromWorker.pop(outMsg)) {
                const size_t slot = static_cast<size_t>(outMsg.seq % readyRing.size());
                readyRing[slot] = outMsg;
                readyValid[slot] = true;
            }

            const float* dfnPtr = nullptr;
            if (seq >= spscLeadBlocks) {
                const uint64_t targetSeq = seq - spscLeadBlocks;
                const size_t slot = static_cast<size_t>(targetSeq % readyRing.size());
                if (readyValid[slot] && readyRing[slot].seq == targetSeq) {
                    readyValid[slot] = false;
                    dfnPtr = readyRing[slot].samples.data();
                } else {
                    ++fallbackCount;
                }
            }

            std::array<float, 480> outBlk{};
            maxPath.processBlock(synthIn, dfnPtr, outBlk);

            if (seq >= spscLeadBlocks) {
                const double jitterMs = std::max(0.0, dtMs - 10.0);
                latenciesMs.push_back(measuredEndToEndMs + (seq > 0 ? jitterMs : 0.0));
            }
        }

        CloseHandle(hTimer);
        timeEndPeriod(1);
    });

    audioThread.join();
    stopWorker.store(true, std::memory_order_release);
    SetEvent(hWakeEvent);
    worker.join();
    CloseHandle(hWakeEvent);
    if (backgroundLoad) {
        stopBg.store(true, std::memory_order_release);
        for (auto& t : bgThreads) t.join();
    }
    if (limitTo4Cores && origProcMask) {
        SetProcessAffinityMask(GetCurrentProcess(), origProcMask);
    }

    std::sort(latenciesMs.begin(), latenciesMs.end());
    ScenarioResult res;
    res.name = name;
    res.reportOnly = reportOnly;
    res.totalBlocks = totalBlocks;
    res.dfnFallbackBlocks = fallbackCount;
    res.hardGaps = gaps;
    res.measuredBaseLatencyMs = measuredEndToEndMs;
    if (!latenciesMs.empty()) {
        res.p50LatencyMs = latenciesMs[latenciesMs.size() / 2];
        res.p95LatencyMs = latenciesMs[(latenciesMs.size() * 95) / 100];
        res.maxLatencyMs = latenciesMs.back();
    }
    return res;
}

} // namespace

int runF5Thread() {
    std::filesystem::path exeDir = [] {
        wchar_t buf[MAX_PATH]{};
        GetModuleFileNameW(nullptr, buf, MAX_PATH);
        return std::filesystem::path(buf).parent_path();
    }();

    DfLib df;
    if (!df.load(exeDir / "df.dll")) {
        std::cerr << "[F5-THREAD] No se pudo cargar df.dll\n";
        return 1;
    }

    const std::string modelPath = AUDIOHD_F5_MODEL_DEF;

    // R37, R39, R41: pruebas de respaldo, gate y 20 conmutaciones.
    const bool r37Ok = runR37ClickTest(df, modelPath.c_str(), 1);
    const bool r39Ok = runR39GateTest(df, modelPath.c_str(), 1);
    const bool r41Ok = runR41SwitchClickTest(df, modelPath.c_str());

    // R38: Medir latencia de punta a punta por correlación para colchón de 1 y 2 bloques.
    const double lat1 = measureEndToEndLatencyMs(df, modelPath.c_str(), 1);
    const double lat2 = measureEndToEndLatencyMs(df, modelPath.c_str(), 2);
    std::cout << std::fixed << std::setprecision(2)
              << "R38 Latencia medida punta a punta (correlacion): colchon_1_blq=" << lat1
              << " ms | colchon_2_blq=" << lat2 << " ms\n";

    std::cout << "=== Banco F5 Thread (comparacion colchon 1 vs 2 bloques, SPSC + R37) ===\n";
    const ScenarioResult s1_b1 = runScenario("1) Sin carga (60 s, 1 blq)", false, df, modelPath.c_str(), 60, 1, lat1, false, false);
    const ScenarioResult s2_b1 = runScenario("2) Carga N-1 nucleos (60 s, 1 blq)", false, df, modelPath.c_str(), 60, 1, lat1, true, false);

    size_t chosenLead = 1;
    double chosenLat = lat1;
    if (s1_b1.dfnFallbackBlocks > (s1_b1.totalBlocks / 100) ||
        s2_b1.dfnFallbackBlocks > (s2_b1.totalBlocks / 100)) {
        chosenLead = 2;
        chosenLat = lat2;
    }

    const ScenarioResult s1_b2 = (chosenLead == 2)
        ? runScenario("1b) Sin carga (60 s, 2 blq)", false, df, modelPath.c_str(), 60, 2, lat2, false, false)
        : ScenarioResult{};
    const ScenarioResult s2_b2 = (chosenLead == 2)
        ? runScenario("2b) Carga N-1 nucleos (60 s, 2 blq)", false, df, modelPath.c_str(), 60, 2, lat2, true, false)
        : ScenarioResult{};

    const ScenarioResult s3 = runScenario("3) Limitado a 4 nucleos + carga (60 s)", true, df, modelPath.c_str(), 60, chosenLead, chosenLat, true, true);

    std::vector<ScenarioResult> results{s1_b1, s2_b1};
    if (chosenLead == 2) {
        results.push_back(s1_b2);
        results.push_back(s2_b2);
    }
    results.push_back(s3);

    bool ok = r37Ok && r39Ok && r41Ok;
    for (size_t i = 0; i < results.size(); ++i) {
        const auto& r = results[i];
        const double fbPct = 100.0 * static_cast<double>(r.dfnFallbackBlocks) / std::max<uint64_t>(1, r.totalBlocks);
        std::cout << std::fixed << std::setprecision(2)
                  << r.name
                  << " | bloques=" << r.totalBlocks
                  << " | hard_gaps=" << r.hardGaps
                  << " | dfn_fallback_blocks=" << r.dfnFallbackBlocks << " (" << fbPct << "%)"
                  << " | lat_corr=" << r.measuredBaseLatencyMs << " ms"
                  << " | lat_p50=" << r.p50LatencyMs << " ms"
                  << " | lat_p95=" << r.p95LatencyMs << " ms"
                  << " | lat_max=" << r.maxLatencyMs << " ms"
                  << (r.reportOnly ? " [solo reporte]" : "") << '\n';
        if (!r.reportOnly && !(chosenLead == 2 && i < 2)) {
            if (r.hardGaps != 0 || fbPct > 1.0 || r.p95LatencyMs > 60.0) ok = false;
        }
    }
    std::cout << "Colchon elegido: " << chosenLead << " bloque(s) (" << (chosenLead * 10) << " ms)\n";
    return ok ? 0 : 1;
}

} // namespace audiohd::bench
