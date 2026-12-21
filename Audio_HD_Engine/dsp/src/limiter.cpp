#include <audiohd/dsp.hpp>
#include "peak.hpp"

#include <algorithm>
#include <cmath>
#include <immintrin.h>
#ifdef _MSC_VER
#include <intrin.h>
#endif

namespace audiohd {

bool supportsAvx2() noexcept {
#if defined(AUDIOHD_HAS_AVX2) && defined(_MSC_VER)
    int registers[4];
    __cpuid(registers, 0);
    if (registers[0] < 7) return false;
    __cpuid(registers, 1);
    constexpr int requirements = (1 << 27) | (1 << 28);
    if ((registers[2] & requirements) != requirements || (_xgetbv(0) & 6) != 6) return false;
    __cpuidex(registers, 7, 0);
    return (registers[1] & (1 << 5)) != 0;
#elif defined(AUDIOHD_HAS_AVX2)
    return __builtin_cpu_supports("avx2");
#else
    return false;
#endif
}

float detail::peakSse2(const float* history, float attackSpan, float releaseRatio) noexcept {
    auto sum = _mm_setzero_ps();
    auto absolute = _mm_setzero_ps();
    const auto sign = _mm_set1_ps(-0.0f);
    for (unsigned tap = 0; tap < 12; ++tap) {
        const auto mixed = _mm_mul_ps(_mm_load_ps(peakTaps[tap]), _mm_set1_ps(history[tap]));
        sum = _mm_add_ps(sum, mixed);
        absolute = _mm_add_ps(absolute, _mm_andnot_ps(sign, mixed));
    }
    const auto bound = boundedPhases(_mm_andnot_ps(sign, sum), absolute, attackSpan, releaseRatio);
    const auto pair = _mm_max_ps(bound, _mm_movehl_ps(bound, bound));
    return _mm_cvtss_f32(_mm_max_ss(pair, _mm_shuffle_ps(pair, pair, 0x55)));
}

Limiter::Limiter(double rate, unsigned channels, float lookaheadMs, float ceilingDb, PeakBackend backend, float holdMs)
    : channels_(channels),
      delayFrames_(static_cast<unsigned>(std::max(11.0, std::round(rate * lookaheadMs / 1000)))),
      peakLifetime_(delayFrames_ + static_cast<unsigned>(std::round(rate * std::clamp(holdMs, 0.0f, 500.0f) / 1000))),
      ceiling_(dbToGain(ceilingDb) * 0.99999f),
      quietCeiling_(ceiling_ / detail::peakAbsoluteBound()),
      release_(static_cast<float>(-std::expm1(-1 / (rate * 0.065)))),
      peaks_(peakLifetime_ + 2), attackWindow_(delayFrames_ + 1 - 11, 1),
      attackSum_(static_cast<double>(attackWindow_.size())),
      attackScale_(1.0f / static_cast<float>(attackWindow_.size())),
      attackSpan_(22 * attackScale_), releaseRatio_(11 * release_ / ceiling_),
      delay_(delayFrames_ * channels), detect_(detail::peakSse2) {
#ifdef AUDIOHD_HAS_AVX2
    if (backend == PeakBackend::automatic && supportsAvx2()) detect_ = detail::peakAvx2;
#else
    (void)backend;
#endif
}

void Limiter::process(float* frame) noexcept {
    float peak = 0;
    for (unsigned channel = 0; channel < channels_; ++channel) {
        auto& history = histories_[channel];
        // Histórico duplicado para mantener las 12 muestras contiguas al circular.
        history[historyPosition_] = history[historyPosition_ + 16] = frame[channel];
        const float magnitude = std::abs(frame[channel]);
        auto& pending = pendingPeak_[channel];
        if (magnitude > quietCeiling_) pending = 12;
        // Si las 12 muestras están por debajo de la cota de norma L1, ninguna fase puede superar el techo.
        if (pending) {
            peak = std::max({peak, magnitude, detect_(&history[historyPosition_ + 5], attackSpan_, releaseRatio_)});
            --pending;
        }
    }
    historyPosition_ = (historyPosition_ + 1) & 15;

    // La cola conserva la cota de todos los FIR que contienen la muestra de salida.
    const auto capacity = peaks_.size();
    // Se mantiene la cota tras emitir el pico para cubrir los valles entre semiciclos.
    if (count_ && frameIndex_ - peaks_[front_].frame > peakLifetime_) {
        if (++front_ == capacity) front_ = 0;
        --count_;
    }
    if (peak > ceiling_) {
        while (count_) {
            auto tail = front_ + count_ - 1;
            if (tail >= capacity) tail -= capacity;
            if (peaks_[tail].value > peak) break;
            --count_;
        }
        auto slot = front_ + count_;
        if (slot >= capacity) slot -= capacity;
        peaks_[slot] = {peak, frameIndex_};
        ++count_;
    }
    ++frameIndex_;

    // Una cota detectada en k afecta k-11..k. Se reserva ese soporte del FIR
    // para que toda la media móvil haya llegado a la cota antes de emitir k-11.
    // Promediar la raíz de la ganancia reduce el salto en dB al final de la rampa.
    const float target = count_ ? std::sqrt(ceiling_ / peaks_[front_].value) : 1;
    auto& previous = attackWindow_[attackPosition_];
    attackSum_ += static_cast<double>(target) - previous;
    previous = target;
    if (++attackPosition_ == attackWindow_.size()) attackPosition_ = 0;
    const float attack = static_cast<float>(attackSum_) * attackScale_;
    gain_ = std::min(attack * attack, gain_ + (1 - gain_) * release_);
    for (unsigned channel = 0; channel < channels_; ++channel) {
        auto& sample = delay_[delayPosition_ * channels_ + channel];
        const float delayed = sample;
        sample = frame[channel];
        frame[channel] = delayed * gain_;
    }
    if (++delayPosition_ == delayFrames_) delayPosition_ = 0;
}

} // namespace audiohd
