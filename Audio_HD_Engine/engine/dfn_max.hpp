#pragma once

#include "mic_pipeline.hpp"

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
#include <intrin.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <memory>
#include <string>
#include <thread>
#include <vector>

namespace audiohd::engine {

class DfnMaxProcessor {
public:
    static constexpr size_t leadBlocks = 1;           // 10 ms colchón SPSC (R38)
    static constexpr size_t alignDelaySamples = 961;  // 1440 + 480 - 959 (R37)
    static constexpr size_t crossfadeSamples = 240;   // 5 ms @ 48 kHz (R37)

    static bool resolvePaths(std::filesystem::path& dllPath, std::filesystem::path& modelPath) {
        wchar_t exeBuf[MAX_PATH]{};
        GetModuleFileNameW(nullptr, exeBuf, MAX_PATH);
        const auto exeDir = std::filesystem::path(exeBuf).parent_path();

        dllPath = exeDir / "df.dll";
        modelPath = exeDir / "DeepFilterNet3_onnx.tar.gz";
        if (!std::filesystem::exists(modelPath)) {
            const auto devModel = exeDir / ".." / "build-f5" / "deps" / "dfn" / "models" / "DeepFilterNet3_onnx.tar.gz";
            if (std::filesystem::exists(devModel)) modelPath = std::filesystem::weakly_canonical(devModel);
        }
        return std::filesystem::exists(dllPath) && std::filesystem::exists(modelPath);
    }

    static bool checkFilesAvailable() noexcept {
        try {
            std::filesystem::path dllPath, modelPath;
            return resolvePaths(dllPath, modelPath);
        } catch (...) {
            return false;
        }
    }

    static std::unique_ptr<DfnMaxProcessor> createAndWarmup(MicSettings baseSettings) {
        auto proc = std::unique_ptr<DfnMaxProcessor>(new DfnMaxProcessor(baseSettings));
        if (!proc->waitReady()) return nullptr;
        return proc;
    }

    ~DfnMaxProcessor() {
        stopWorker_.store(true, std::memory_order_release);
        if (wakeEvent_) SetEvent(wakeEvent_);
        if (worker_.joinable()) worker_.join();
        if (wakeEvent_) CloseHandle(wakeEvent_);
        if (dfDll_) FreeLibrary(dfDll_);
    }

    DfnMaxProcessor(const DfnMaxProcessor&) = delete;
    DfnMaxProcessor& operator=(const DfnMaxProcessor&) = delete;

    bool isDfnReady() const noexcept { return workerReady_.load(std::memory_order_acquire); }
    float cpuPercent() const noexcept { return dfnCpuPct_.load(std::memory_order_relaxed); }

    void resetState() noexcept {
        std::fill(rnDelay_.begin(), rnDelay_.end(), 0.0f);
        rnWritePos_ = 0;
        probRing_.fill(0.0f);
        probIndex_ = 0;
        prevUsedDfn_ = false;
        lastOutSample_ = 0.0f;
        readyValid_.fill(false);
        epoch_.fetch_add(1, std::memory_order_acq_rel);
        Msg discard{};
        while (popMsg(fromWorker_, fromHead_, fromTail_, discard)) {}
        seq_ = 0;
    }

    void apply(Parameter parameter) noexcept { postChain_.apply(parameter); }

    bool process(MicBlock& block) noexcept {
        bool usedFallback = false;
        std::array<float, blockSize> rnIn{}, rnOut{}, rnDelayed{};
        for (size_t i = 0; i < blockSize; ++i) rnIn[i] = block.samples[i] * 32768.0f;
        const float rnVad = rnState_ ? rnnoise_process_frame(rnState_.get(), rnOut.data(), rnIn.data()) : 1.0f;
        for (size_t i = 0; i < blockSize; ++i) rnOut[i] *= (1.0f / 32768.0f);

        for (size_t i = 0; i < blockSize; ++i) {
            rnDelay_[rnWritePos_] = rnOut[i];
            const size_t readPos = (rnWritePos_ + rnDelay_.size() - alignDelaySamples) % rnDelay_.size();
            rnDelayed[i] = rnDelay_[readPos];
            rnWritePos_ = (rnWritePos_ + 1) % rnDelay_.size();
        }

        probRing_[probIndex_ % probRing_.size()] = rnVad;
        const float delayedVad = probRing_[(probIndex_ + probRing_.size() - 2) % probRing_.size()];
        ++probIndex_;

        const float* dfnPtr = nullptr;
        float dfnLsnr = 0.0f;
        const uint64_t currentEpoch = epoch_.load(std::memory_order_acquire);
        if (workerReady_.load(std::memory_order_acquire)) {
            Msg inMsg;
            inMsg.epoch = currentEpoch;
            inMsg.seq = seq_;
            inMsg.samples = block.samples;
            pushMsg(toWorker_, toHead_, toTail_, inMsg);
            if (wakeEvent_) SetEvent(wakeEvent_);

            Msg outMsg;
            while (popMsg(fromWorker_, fromHead_, fromTail_, outMsg)) {
                if (outMsg.epoch != currentEpoch) continue;
                const size_t slot = static_cast<size_t>(outMsg.seq % readyRing_.size());
                readyRing_[slot] = outMsg;
                readyValid_[slot] = true;
            }

            if (seq_ >= leadBlocks) {
                const uint64_t targetSeq = seq_ - leadBlocks;
                const size_t slot = static_cast<size_t>(targetSeq % readyRing_.size());
                if (readyValid_[slot] && readyRing_[slot].epoch == currentEpoch && readyRing_[slot].seq == targetSeq) {
                    readyValid_[slot] = false;
                    dfnPtr = readyRing_[slot].samples.data();
                    dfnLsnr = readyRing_[slot].lsnr;
                } else {
                    usedFallback = true;
                }
            }
            ++seq_;
        } else {
            usedFallback = true;
        }

        const bool useDfn = (dfnPtr != nullptr);
        if (useDfn) {
            std::copy_n(dfnPtr, blockSize, block.samples.data());
            if (!prevUsedDfn_) {
                for (size_t i = 0; i < crossfadeSamples; ++i) {
                    const float a = static_cast<float>(i + 1) / static_cast<float>(crossfadeSamples);
                    block.samples[i] = (1.0f - a) * rnDelayed[i] + a * block.samples[i];
                }
            }
        } else {
            std::copy_n(rnDelayed.data(), blockSize, block.samples.data());
            if (prevUsedDfn_) {
                const float edgeDiff = lastOutSample_ - block.samples[0];
                for (size_t i = 0; i < crossfadeSamples; ++i) {
                    const float decay = 1.0f - static_cast<float>(i + 1) / static_cast<float>(crossfadeSamples);
                    block.samples[i] += edgeDiff * decay;
                }
            }
        }
        prevUsedDfn_ = useDfn;
        lastOutSample_ = block.samples[blockSize - 1];

        const float dfnVad = std::clamp((dfnLsnr + 5.0f) / 15.0f, 0.0f, 1.0f);
        postChain_.process(block, useDfn ? dfnVad : delayedVad);
        return usedFallback;
    }

private:
    explicit DfnMaxProcessor(MicSettings baseSettings)
        : rnState_(rnnoise_create(nullptr), rnnoise_destroy),
          rnDelay_(alignDelaySamples + 480, 0.0f),
          postChain_([&] {
              MicSettings s = baseSettings;
              s.rnnoise = false;
              return s;
          }()) {
        probRing_.fill(0.0f);
        // Precalentar postChain (AGC2 + gate + EQ) fuera del hilo de audio.
        for (int i = 0; i < 10; ++i) {
            MicBlock silence{};
            postChain_.process(silence, 0.0f);
        }
        loadAndStart();
    }

    bool waitReady() const noexcept {
        while (!initFinished_.load(std::memory_order_acquire)) {
            Sleep(5);
        }
        return workerReady_.load(std::memory_order_acquire);
    }

    struct DFState;
    using DfCreateFn = DFState* (*)(const char* path, float atten_lim);
    using DfProcessFrameFn = float (*)(DFState* st, float* input, float* output);
    using DfFreeFn = void (*)(DFState* st);

    struct Msg {
        uint64_t epoch = 0;
        uint64_t seq = 0;
        float lsnr = 0.0f;
        std::array<float, blockSize> samples{};
    };

    static bool pushMsg(std::array<Msg, 32>& ring, std::atomic<size_t>& head, const std::atomic<size_t>& tail, const Msg& m) noexcept {
        const size_t h = head.load(std::memory_order_relaxed);
        const size_t next = (h + 1) & 31u;
        if (next == tail.load(std::memory_order_acquire)) return false;
        ring[h] = m;
        head.store(next, std::memory_order_release);
        return true;
    }

    static bool popMsg(const std::array<Msg, 32>& ring, const std::atomic<size_t>& head, std::atomic<size_t>& tail, Msg& out) noexcept {
        const size_t t = tail.load(std::memory_order_relaxed);
        if (t == head.load(std::memory_order_acquire)) return false;
        out = ring[t];
        tail.store((t + 1) & 31u, std::memory_order_release);
        return true;
    }

    void loadAndStart() {
        std::filesystem::path dllPath, modelPath;
        if (!resolvePaths(dllPath, modelPath)) {
            initFinished_.store(true, std::memory_order_release);
            return;
        }
        dfDll_ = LoadLibraryW(dllPath.c_str());
        if (!dfDll_) {
            initFinished_.store(true, std::memory_order_release);
            return;
        }
        dfCreate_ = reinterpret_cast<DfCreateFn>(GetProcAddress(dfDll_, "df_create"));
        dfProcess_ = reinterpret_cast<DfProcessFrameFn>(GetProcAddress(dfDll_, "df_process_frame"));
        dfFree_ = reinterpret_cast<DfFreeFn>(GetProcAddress(dfDll_, "df_free"));
        if (!dfCreate_ || !dfProcess_ || !dfFree_) {
            initFinished_.store(true, std::memory_order_release);
            return;
        }

        wakeEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        const std::string modelStr = modelPath.string();
        worker_ = std::thread([this, modelStr] {
            SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
            DFState* st = nullptr;
            try {
                st = dfCreate_(modelStr.c_str(), 30.0f);
            } catch (...) {
                st = nullptr;
            }
            if (!st) {
                initFinished_.store(true, std::memory_order_release);
                return;
            }
            std::array<float, blockSize> silence{};
            for (int w = 0; w < 5; ++w) dfProcess_(st, silence.data(), silence.data());
            workerReady_.store(true, std::memory_order_release);
            initFinished_.store(true, std::memory_order_release);

            LARGE_INTEGER qpcFreq{}, lastWall{};
            QueryPerformanceFrequency(&qpcFreq);
            QueryPerformanceCounter(&lastWall);
            ULONG64 lastCycles = 0;
            QueryThreadCycleTime(GetCurrentThread(), &lastCycles);
            uint64_t lastTsc = __rdtsc();

            Msg m{};
            std::array<float, blockSize> out{};
            while (!stopWorker_.load(std::memory_order_relaxed)) {
                bool did = false;
                while (popMsg(toWorker_, toHead_, toTail_, m)) {
                    if (m.epoch != epoch_.load(std::memory_order_acquire)) continue;
                    did = true;
                    m.lsnr = dfProcess_(st, m.samples.data(), out.data());
                    m.samples = out;
                    while (!pushMsg(fromWorker_, fromHead_, fromTail_, m)) {
                        if (stopWorker_.load(std::memory_order_relaxed)) break;
                        std::this_thread::yield();
                    }
                }

                LARGE_INTEGER nowWall{};
                QueryPerformanceCounter(&nowWall);
                const double wallSec = static_cast<double>(nowWall.QuadPart - lastWall.QuadPart) /
                                       static_cast<double>(std::max<LONGLONG>(1, qpcFreq.QuadPart));
                if (wallSec >= 0.5) {
                    ULONG64 nowCycles = 0;
                    QueryThreadCycleTime(GetCurrentThread(), &nowCycles);
                    const uint64_t nowTsc = __rdtsc();
                    const uint64_t dThread = nowCycles >= lastCycles ? (nowCycles - lastCycles) : 0;
                    const uint64_t dTsc = nowTsc > lastTsc ? (nowTsc - lastTsc) : 1;
                    const double pct = 100.0 * static_cast<double>(dThread) / static_cast<double>(dTsc);
                    dfnCpuPct_.store(static_cast<float>(pct), std::memory_order_relaxed);
                    lastWall = nowWall;
                    lastCycles = nowCycles;
                    lastTsc = nowTsc;
                }

                if (!did && wakeEvent_) WaitForSingleObject(wakeEvent_, 2);
            }
            dfFree_(st);
        });
    }

    std::unique_ptr<DenoiseState, decltype(&rnnoise_destroy)> rnState_;
    std::vector<float> rnDelay_;
    size_t rnWritePos_ = 0;
    MicPipeline postChain_;
    std::array<float, 16> probRing_{};
    size_t probIndex_ = 0;
    bool prevUsedDfn_ = false;
    float lastOutSample_ = 0.0f;

    HMODULE dfDll_ = nullptr;
    DfCreateFn dfCreate_ = nullptr;
    DfProcessFrameFn dfProcess_ = nullptr;
    DfFreeFn dfFree_ = nullptr;
    HANDLE wakeEvent_ = nullptr;
    std::atomic<bool> stopWorker_{false};
    std::atomic<bool> workerReady_{false};
    std::atomic<bool> initFinished_{false};
    std::atomic<float> dfnCpuPct_{0.0f};
    std::thread worker_;

    alignas(64) std::atomic<size_t> toHead_{0};
    alignas(64) std::atomic<size_t> toTail_{0};
    alignas(64) std::atomic<size_t> fromHead_{0};
    alignas(64) std::atomic<size_t> fromTail_{0};
    std::array<Msg, 32> toWorker_{};
    std::array<Msg, 32> fromWorker_{};
    std::array<Msg, 32> readyRing_{};
    std::array<bool, 32> readyValid_{};
    std::atomic<uint64_t> epoch_{1};
    uint64_t seq_ = 0;
};

} // namespace audiohd::engine
