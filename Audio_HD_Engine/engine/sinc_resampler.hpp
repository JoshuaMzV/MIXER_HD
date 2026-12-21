#pragma once

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <numbers>

namespace audiohd::engine {

class SincTable {
public:
    static constexpr int halfTaps = 32;
    static constexpr int taps = halfTaps * 2; // 64 taps (-31 .. +32)
    static constexpr int numPhases = 512;
    static constexpr double kaiserBeta = 9.0;

    explicit SincTable(double nominalRatio = 1.0) noexcept {
        configure(nominalRatio);
    }

    void configure(double nominalRatio) noexcept {
        // Para upsampling (ratio <= 1) el corte en 0.455*Fs_in (~20.06 kHz a 44.1 kHz)
        // mantiene respuesta plana < ±0.05 dB hasta 18 kHz y rechazo > 85 dB.
        const double fc = nominalRatio > 1.0 ? (0.455 / nominalRatio) : 0.455;
        const double invI0Beta = 1.0 / besselI0(kaiserBeta);

        for (int p = 0; p <= numPhases; ++p) {
            const double frac = static_cast<double>(p) / numPhases;
            double sum = 0.0;
            for (int i = 0; i < taps; ++i) {
                const int k = i - (halfTaps - 1); // -31 .. +32
                const double d = static_cast<double>(k) - frac;
                double w = 0.0;
                const double norm = d / halfTaps;
                const double arg = 1.0 - norm * norm;
                if (arg > 0.0) {
                    w = besselI0(kaiserBeta * std::sqrt(arg)) * invI0Beta;
                }
                const double x = 2.0 * fc * d;
                const double sinc = std::abs(x) < 1e-9
                    ? 1.0
                    : std::sin(std::numbers::pi * x) / (std::numbers::pi * x);
                const double coeff = 2.0 * fc * sinc * w;
                table_[p][i] = static_cast<float>(coeff);
                sum += coeff;
            }
            const double invSum = sum != 0.0 ? 1.0 / sum : 1.0;
            for (int i = 0; i < taps; ++i) {
                table_[p][i] = static_cast<float>(table_[p][i] * invSum);
            }
        }
    }

    template<unsigned channels, class ReadFrame>
    [[nodiscard]] std::array<float, channels> interpolate(double frac, ReadFrame&& readFrame) const noexcept {
        const double scaled = frac * numPhases;
        const int p0 = std::clamp(static_cast<int>(scaled), 0, numPhases - 1);
        const float alpha = static_cast<float>(scaled - p0);
        const auto& c0 = table_[p0];
        const auto& c1 = table_[p0 + 1];

        std::array<float, channels> out{};
        for (int i = 0; i < taps; ++i) {
            const float w = c0[i] + alpha * (c1[i] - c0[i]);
            const int offset = i - (halfTaps - 1);
            const auto& frame = readFrame(offset);
            for (unsigned ch = 0; ch < channels; ++ch) {
                out[ch] += w * frame[ch];
            }
        }
        return out;
    }

private:
    static double besselI0(double x) noexcept {
        double sum = 1.0;
        double term = 1.0;
        const double halfX = 0.5 * x;
        for (int k = 1; k <= 28; ++k) {
            term *= (halfX / k) * (halfX / k);
            sum += term;
            if (term < sum * 1e-13) break;
        }
        return sum;
    }

    std::array<std::array<float, taps>, numPhases + 1> table_{};
};

} // namespace audiohd::engine
