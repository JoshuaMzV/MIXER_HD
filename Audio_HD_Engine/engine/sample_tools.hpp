#pragma once

#include <array>
#include <cmath>

namespace audiohd::engine {

inline float interpolateHermite(float previous, float left, float right, float following, float t) noexcept {
    const float startSlope = 0.5f * (right - previous);
    const float endSlope = 0.5f * (following - left);
    const float difference = right - left;
    return left + t * (startSlope + t * (3 * difference - 2 * startSlope - endSlope
        + t * (startSlope + endSlope - 2 * difference)));
}

class ActiveChannel {
public:
    explicit ActiveChannel(unsigned channels) noexcept : channels_(channels) {}

    float next(const float* samples) noexcept {
        if (channels_ == 1) return samples[0];

        // Promedia potencia durante unos 80 ms. Evita alternar por diferencias
        // pequeñas entre canales y cruza al nuevo canal durante unos 2 ms.
        unsigned strongest = selected_;
        for (unsigned i = 0; i < channels_; ++i) {
            const float value = std::isfinite(samples[i]) ? samples[i] : 0;
            powers_[i] += (value * value - powers_[i]) * (1.0f / 3840.0f);
            if (powers_[i] > powers_[strongest]) strongest = i;
        }
        if (strongest != selected_ && ramp_ == 0 && powers_[strongest] > 2 * powers_[selected_]) {
            previous_ = selected_;
            selected_ = strongest;
            if (powers_[previous_] > 0) ramp_ = rampLength;
        }
        if (ramp_ == 0) return samples[selected_];
        const float mix = static_cast<float>(ramp_--) / rampLength;
        return samples[selected_] * (1 - mix) + samples[previous_] * mix;
    }

private:
    static constexpr unsigned rampLength = 96;
    const unsigned channels_;
    std::array<float, 8> powers_{};
    unsigned selected_ = 0, previous_ = 0, ramp_ = 0;
};

} // namespace audiohd::engine
