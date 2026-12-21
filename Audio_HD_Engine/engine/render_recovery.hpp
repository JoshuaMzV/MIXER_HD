#pragma once

#include "mic_pipeline.hpp"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>

namespace audiohd::engine {

class RenderReserve {
public:
    RenderReserve(unsigned baseFrames, std::uint64_t clockFrequency) noexcept
        : target_(baseFrames), base_(baseFrames), peak_(baseFrames),
          recoveryInterval_(60 * clockFrequency) {}

    void underrun(std::uint64_t now) noexcept {
        target_ = std::min(target_ + millisecond, base_ + 10 * millisecond);
        peak_ = std::max(peak_, target_);
        reduceAt_ = now + recoveryInterval_;
    }

    void update(std::uint64_t now) noexcept {
        if (target_ > base_ && now >= reduceAt_) {
            target_ -= millisecond;
            reduceAt_ = now + recoveryInterval_;
        }
    }

    [[nodiscard]] unsigned target() const noexcept { return target_; }
    [[nodiscard]] unsigned peak() const noexcept { return peak_; }

private:
    static constexpr unsigned millisecond = micRate / 1000;
    unsigned target_, base_, peak_;
    const std::uint64_t recoveryInterval_;
    std::uint64_t reduceAt_ = 0;
};

class JitterReserve {
public:
    JitterReserve(unsigned baseFrames, std::uint64_t clockFrequency, bool minimumMode = false, unsigned initialFrames = 0) noexcept
        : target_(minimumMode ? baseFrames : std::clamp(initialFrames ? initialFrames : baseFrames, baseFrames, maxFrames)),
          base_(baseFrames), peak_(target_),
          clockFreq_(clockFrequency), minimumMode_(minimumMode) {}

    void observeCapture(double lateMs, std::uint64_t now) noexcept {
        if (minimumMode_ || lateMs <= 0.0) return;
        const unsigned needed = std::clamp(
            static_cast<unsigned>(std::ceil((lateMs + 1.0) * millisecond)),
            base_, maxFrames);
        if (needed > target_) {
            target_ = needed;
            peak_ = std::max(peak_, target_);
            lastHighTick_ = now;
            lastDecayTick_ = now;
        } else if (needed > base_ && needed >= target_ * 3 / 4) {
            lastHighTick_ = now;
        }
    }

    void underrun(std::uint64_t now) noexcept {
        if (minimumMode_) return;
        target_ = std::min(target_ + millisecond, maxFrames);
        peak_ = std::max(peak_, target_);
        lastHighTick_ = now;
        lastDecayTick_ = now;
    }

    void update(std::uint64_t now) noexcept {
        if (minimumMode_ || target_ <= base_) return;
        if (now - lastHighTick_ < 30 * clockFreq_) return;
        if (now - lastDecayTick_ >= clockFreq_) {
            const unsigned step = std::min(target_ - base_, millisecond / 2);
            target_ -= step;
            lastDecayTick_ = now;
        }
    }

    [[nodiscard]] unsigned target() const noexcept { return target_; }
    [[nodiscard]] unsigned peak() const noexcept { return peak_; }

private:
    static constexpr unsigned millisecond = micRate / 1000;
    static constexpr unsigned maxFrames = 25 * millisecond;
    unsigned target_, base_, peak_;
    const std::uint64_t clockFreq_;
    const bool minimumMode_;
    std::uint64_t lastHighTick_ = 0;
    std::uint64_t lastDecayTick_ = 0;
};

class LowWatermarkHold {
public:
    LowWatermarkHold(std::uint64_t clockFrequency, unsigned sampleRate) noexcept
        : clockFreq_(clockFrequency), decayStep_(std::max(1u, sampleRate / 2000)) {}

    void reset(unsigned level, std::uint64_t now) noexcept {
        low_ = level;
        lastDropTick_ = now;
        lastDecayTick_ = now;
        initialized_ = true;
    }

    unsigned update(unsigned currentLevel, std::uint64_t now) noexcept {
        if (!initialized_) {
            reset(currentLevel, now);
            return low_;
        }
        if (currentLevel <= low_) {
            low_ = currentLevel;
            lastDropTick_ = now;
            lastDecayTick_ = now;
        } else if (now - lastDropTick_ >= 30 * clockFreq_ && now - lastDecayTick_ >= clockFreq_) {
            low_ = std::min(currentLevel, low_ + decayStep_);
            lastDecayTick_ = now;
        }
        return low_;
    }

    [[nodiscard]] unsigned value() const noexcept { return low_; }

private:
    const std::uint64_t clockFreq_;
    const unsigned decayStep_;
    unsigned low_ = 0;
    std::uint64_t lastDropTick_ = 0;
    std::uint64_t lastDecayTick_ = 0;
    bool initialized_ = false;
};

class DropReserveP99 {
public:
    DropReserveP99(unsigned baseFrames, unsigned safetyFrames, unsigned maxFrames, unsigned initialFrames) noexcept
        : base_(baseFrames), safety_(safetyFrames), max_(maxFrames),
          target_(std::clamp(initialFrames, baseFrames, maxFrames)) {}

    void observe(int marginAfterFrames, unsigned capturePeriodFrames, std::uint64_t totalConcealedEvents = 0) noexcept {
        // Nivel máximo reciente (cuando llega captura): referencia para medir la caída
        const int ref = std::max<int>(static_cast<int>(target_), static_cast<int>(capturePeriodFrames));
        const int drop = std::max(0, ref - marginAfterFrames);
        bucketMax_ = std::max(bucketMax_, static_cast<unsigned>(drop));
        if (++subCount_ >= 10) { // cada ~100 ms -> 300 buckets = 30 s
            buckets_[bucketIdx_] = bucketMax_;
            bucketIdx_ = (bucketIdx_ + 1) % buckets_.size();
            if (bucketCount_ < buckets_.size()) ++bucketCount_;
            bucketMax_ = 0;
            subCount_ = 0;

            if (++adaptTicks_ >= 600) { // cada 60 s adaptar percentil (R33)
                adaptTicks_ = 0;
                const std::uint64_t delta = totalConcealedEvents >= lastConcealEvents_
                    ? (totalConcealedEvents - lastConcealEvents_) : 0;
                lastConcealEvents_ = totalConcealedEvents;
                if (delta < 2 && percentile_ > 95) --percentile_;
                else if (delta > 4 && percentile_ < 99) ++percentile_;
            }

            std::array<unsigned, 300> sorted{};
            std::copy_n(buckets_.begin(), bucketCount_, sorted.begin());
            const std::size_t rank = (bucketCount_ * percentile_) / 100;
            std::nth_element(sorted.begin(), sorted.begin() + rank, sorted.begin() + bucketCount_);
            const unsigned pDrop = sorted[rank];
            target_ = std::clamp(pDrop + safety_, base_, max_);
        }
    }

    [[nodiscard]] unsigned target() const noexcept { return target_; }
    [[nodiscard]] unsigned percentile() const noexcept { return percentile_; }

private:
    unsigned base_, safety_, max_, target_;
    unsigned percentile_ = 99;
    unsigned adaptTicks_ = 0;
    std::uint64_t lastConcealEvents_ = 0;
    std::array<unsigned, 300> buckets_{};
    std::size_t bucketIdx_ = 0;
    std::size_t bucketCount_ = 0;
    unsigned bucketMax_ = 0;
    unsigned subCount_ = 0;
};

class RenderFade {
public:
    [[nodiscard]] bool silent() const noexcept { return level_ == 0; }
    [[nodiscard]] bool atFullLevel() const noexcept { return level_ == fadeFrames; }

    float audio(float sample) noexcept {
        last_ = sample;
        if (level_ == fadeFrames) return sample;
        return sample * (++level_ * gainStep);
    }

    float gap() noexcept {
        if (silent()) return 0;
        return last_ * (--level_ * gainStep);
    }

private:
    static constexpr unsigned fadeFrames = 5 * micRate / 1000;
    static constexpr float gainStep = 1.0f / fadeFrames;
    unsigned level_ = 0;
    float last_ = 0;
};

} // namespace audiohd::engine
