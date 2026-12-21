#pragma once

#include "mic_pipeline.hpp"
#include "sample_tools.hpp"
#include "sinc_resampler.hpp"

#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>

namespace audiohd::engine {

inline constexpr std::uint32_t defaultChannelMask(unsigned channels) noexcept {
    switch (channels) {
    case 1: return 0x004u;  // SPEAKER_FRONT_CENTER
    case 2: return 0x003u;  // FL | FR
    case 4: return 0x033u;  // FL | FR | BL | BR
    case 6: return 0x03Fu;  // 5.1: FL | FR | FC | LFE | BL | BR
    case 8: return 0x63Fu;  // 7.1: FL | FR | FC | LFE | BL | BR | SL | SR
    default: return channels >= 2 ? 0x003u : 0x004u;
    }
}

struct DownmixMatrix {
    static constexpr unsigned maxChannels = 8;
    static constexpr float invSqrt2 = 0.7071067811865475244f;

    std::array<float, maxChannels> left{};
    std::array<float, maxChannels> right{};
    unsigned channels = 0;

    static constexpr DownmixMatrix create(unsigned inputChannels, std::uint32_t channelMask) noexcept {
        DownmixMatrix matrix{};
        matrix.channels = std::min(inputChannels, maxChannels);
        std::uint32_t mask = channelMask;
        if (!mask || static_cast<unsigned>(std::popcount(mask)) < matrix.channels) {
            mask = defaultChannelMask(matrix.channels);
        }

        unsigned idx = 0;
        for (unsigned bit = 0; bit < 32 && idx < matrix.channels; ++bit) {
            const std::uint32_t flag = 1u << bit;
            if ((mask & flag) == 0) continue;
            switch (flag) {
            case 0x0001u: // SPEAKER_FRONT_LEFT
                matrix.left[idx] = 1.0f;
                break;
            case 0x0002u: // SPEAKER_FRONT_RIGHT
                matrix.right[idx] = 1.0f;
                break;
            case 0x0004u: // SPEAKER_FRONT_CENTER
                matrix.left[idx] = invSqrt2;
                matrix.right[idx] = invSqrt2;
                break;
            case 0x0008u: // SPEAKER_LOW_FREQUENCY (omitido por defecto en BS.775)
                break;
            case 0x0010u: // SPEAKER_BACK_LEFT
            case 0x0040u: // SPEAKER_FRONT_LEFT_OF_CENTER
            case 0x0200u: // SPEAKER_SIDE_LEFT
                matrix.left[idx] = invSqrt2;
                break;
            case 0x0020u: // SPEAKER_BACK_RIGHT
            case 0x0080u: // SPEAKER_FRONT_RIGHT_OF_CENTER
            case 0x0400u: // SPEAKER_SIDE_RIGHT
                matrix.right[idx] = invSqrt2;
                break;
            case 0x0100u: // SPEAKER_BACK_CENTER
                matrix.left[idx] = 0.5f;
                matrix.right[idx] = 0.5f;
                break;
            default:
                break;
            }
            ++idx;
        }
        // Para >2 canales aplicamos una ganancia fija de -3 dB para proteger el bypass sin recorte.
        if (matrix.channels > 2) {
            for (unsigned c = 0; c < matrix.channels; ++c) {
                matrix.left[c] *= invSqrt2;
                matrix.right[c] *= invSqrt2;
            }
        }
        return matrix;
    }

    [[nodiscard]] std::array<float, 2> mix(const float* frame) const noexcept {
        float l = 0.0f;
        float r = 0.0f;
        for (unsigned c = 0; c < channels; ++c) {
            const float s = frame[c];
            l += left[c] * s;
            r += right[c] * s;
        }
        return {l, r};
    }
};

template<unsigned channels>
class RenderFifo {
    using Frame = std::array<float, channels>;
    using Clock = std::uint64_t;
    struct Entry { Frame values{}; Clock timestamp = 0; };
    static constexpr std::size_t capacity = 8192;
    std::array<Entry, capacity> data_{};
    std::size_t head_ = 0, tail_ = 0;
    double fraction_ = 0, correction_ = 0;
    unsigned inputRate_ = micRate, outputRate_ = micRate;
    double baseStep_ = 1.0;
    Frame previous_{};
    DownmixMatrix matrix_{};
    SincTable sinc_{};

public:
    void setRates(unsigned inputRate, unsigned outputRate) noexcept {
        inputRate_ = inputRate ? inputRate : micRate;
        outputRate_ = outputRate ? outputRate : micRate;
        baseStep_ = static_cast<double>(inputRate_) / outputRate_;
        if (inputRate_ != outputRate_) sinc_.configure(baseStep_);
    }

    void setChannelMask(unsigned inputChannels, std::uint32_t channelMask) noexcept {
        matrix_ = DownmixMatrix::create(inputChannels, channelMask);
    }

    [[nodiscard]] const DownmixMatrix& matrix() const noexcept { return matrix_; }
    [[nodiscard]] std::size_t size() const noexcept { return head_ - tail_; }
    [[nodiscard]] unsigned inputRate() const noexcept { return inputRate_; }
    [[nodiscard]] unsigned outputRate() const noexcept { return outputRate_; }

    bool push(const float* samples, unsigned inputChannels, unsigned frames, Clock timestamp) noexcept {
        if (size() + frames > capacity - SincTable::taps) return false;
        if constexpr (channels == 2) {
            if (matrix_.channels != std::min(inputChannels, DownmixMatrix::maxChannels)) {
                matrix_ = DownmixMatrix::create(inputChannels, 0);
            }
        }
        for (unsigned i = 0; i < frames; ++i) {
            auto& entry = data_[(head_++) & (capacity - 1)];
            if (!samples) {
                entry.values.fill(0.0f);
            } else if constexpr (channels == 2) {
                entry.values = matrix_.mix(samples + i * inputChannels);
            } else {
                for (unsigned channel = 0; channel < channels; ++channel)
                    entry.values[channel] = samples[i * inputChannels + std::min(channel, inputChannels - 1)];
            }
            entry.timestamp = timestamp ? timestamp + i * 10000000ULL / inputRate_ : 0;
        }
        return true;
    }

    [[nodiscard]] Clock timestamp() const noexcept { return data_[tail_ & (capacity - 1)].timestamp; }

    unsigned prime(std::size_t target) noexcept {
        const auto excess = size() - target;
        if (excess > 0) {
            tail_ += excess;
            previous_ = data_[(tail_ - 1) & (capacity - 1)].values;
        }
        return static_cast<unsigned>(excess);
    }

    [[nodiscard]] double correction() const noexcept { return correction_; }

    double step(unsigned target) noexcept {
        const double error = static_cast<double>(size()) - target;
        correction_ += 0.005 * (std::clamp(error * 0.000015, -0.005, 0.005) - correction_);
        return baseStep_ * (1.0 + correction_);
    }

    double stepLowWatermark(unsigned lowWatermark, unsigned target) noexcept {
        const double error = static_cast<double>(lowWatermark) - target;
        correction_ += 0.1 * (std::clamp(error * 0.000015, -0.005, 0.005) - correction_);
        return baseStep_ * (1.0 + correction_);
    }

    [[nodiscard]] std::size_t needed(unsigned frames, double step) const noexcept {
        const std::size_t lookahead = inputRate_ == outputRate_ ? 3u : static_cast<std::size_t>(SincTable::halfTaps + 2);
        return static_cast<std::size_t>(std::ceil(fraction_ + (frames - 1) * step)) + lookahead;
    }

    [[nodiscard]] bool canRender(unsigned frames, double step) const noexcept {
        return size() >= needed(frames, step);
    }

    Frame next(double step) noexcept {
        const auto at = [this](std::size_t position) -> const Frame& {
            return data_[position & (capacity - 1)].values;
        };
        Frame values{};
        if (inputRate_ == outputRate_) {
            const auto& left = at(tail_);
            const auto& right = at(tail_ + 1);
            const auto& following = at(tail_ + 2);
            for (unsigned channel = 0; channel < channels; ++channel)
                values[channel] = interpolateHermite(tail_ ? previous_[channel] : left[channel],
                    left[channel], right[channel], following[channel], static_cast<float>(fraction_));
        } else {
            values = sinc_.template interpolate<channels>(fraction_, [&](int offset) -> const Frame& {
                const std::ptrdiff_t pos = static_cast<std::ptrdiff_t>(tail_) + offset;
                if (pos < 0) {
                    static const Frame zero{};
                    return zero;
                }
                return at(static_cast<std::size_t>(pos));
            });
        }
        fraction_ += step;
        const auto advance = static_cast<unsigned>(fraction_);
        if (advance > 0) previous_ = at(tail_ + advance - 1);
        tail_ += advance;
        fraction_ -= advance;
        return values;
    }
};

} // namespace audiohd::engine
