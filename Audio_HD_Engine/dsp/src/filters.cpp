#include <audiohd/dsp.hpp>

#include <algorithm>
#include <cmath>
#include <numbers>
#include <stdexcept>

namespace audiohd {

float dbToGain(float db) noexcept { return std::pow(10.0f, db * 0.05f); }
float gainToDb(float gain) noexcept { return 20.0f * std::log10(std::max(gain, 1e-20f)); }

BiquadCoefficients BiquadCoefficients::design(Band band, double sampleRate) {
    if (!(band.frequency > 0 && band.frequency < sampleRate / 2 && band.q > 0 &&
          std::isfinite(band.gainDb) && std::abs(band.gainDb) <= 48))
        throw std::invalid_argument("Banda de EQ fuera de rango");

    const double w = 2 * std::numbers::pi * band.frequency / sampleRate;
    const double c = std::cos(w);
    const double s = std::sin(w);
    const double alpha = s / (2 * band.q);
    const double a = std::pow(10.0, band.gainDb / 40);
    double b0, b1, b2, a0 = 1 + alpha, a1 = -2 * c, a2 = 1 - alpha;
    switch (band.type) {
    case FilterType::peak:
        b0 = 1 + alpha * a; b1 = -2 * c; b2 = 1 - alpha * a;
        a0 = 1 + alpha / a; a2 = 1 - alpha / a;
        break;
    case FilterType::lowPass:
        b0 = (1 - c) / 2; b1 = 1 - c; b2 = b0;
        break;
    case FilterType::highPass:
        b0 = (1 + c) / 2; b1 = -(1 + c); b2 = b0;
        break;
    case FilterType::bandPass:
        b0 = alpha; b1 = 0; b2 = -alpha;
        break;
    case FilterType::lowShelf:
    case FilterType::highShelf: {
        // RBJ con pendiente de estante S = 1.
        const double rootTerm = std::sqrt(2 * a) * s;
        const double plus = a + 1;
        const double minus = a - 1;
        if (band.type == FilterType::lowShelf) {
            b0 = a * (plus - minus * c + rootTerm);
            b1 = 2 * a * (minus - plus * c);
            b2 = a * (plus - minus * c - rootTerm);
            a0 = plus + minus * c + rootTerm;
            a1 = -2 * (minus + plus * c);
            a2 = plus + minus * c - rootTerm;
        } else {
            b0 = a * (plus + minus * c + rootTerm);
            b1 = -2 * a * (minus + plus * c);
            b2 = a * (plus + minus * c - rootTerm);
            a0 = plus - minus * c + rootTerm;
            a1 = 2 * (minus - plus * c);
            a2 = plus - minus * c - rootTerm;
        }
        break;
    }
    default: throw std::invalid_argument("Tipo de filtro desconocido");
    }
    return {b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0};
}

ParamSmoother::ParamSmoother(double sampleRate, float milliseconds, float initial) noexcept
    : value_(initial), target_(initial),
      duration_(static_cast<unsigned>(std::max(1.0, std::round(sampleRate * milliseconds / 1000)))) {}

void ParamSmoother::setTarget(float target) noexcept {
    if (target == target_) return;
    target_ = target;
    remaining_ = duration_;
    step_ = (target - value_) / static_cast<float>(duration_);
}

void ParamSmoother::reset(float value) noexcept {
    value_ = target_ = value;
    remaining_ = 0;
}

float ParamSmoother::next() noexcept {
    if (remaining_ != 0) value_ = --remaining_ == 0 ? target_ : value_ + step_;
    return value_;
}

Crossover::Crossover(double sampleRate, double frequency) {
    const auto low = BiquadCoefficients::design({FilterType::lowPass, frequency}, sampleRate);
    const auto high = BiquadCoefficients::design({FilterType::highPass, frequency}, sampleRate);
    low_.fill(Biquad(low));
    high_.fill(Biquad(high));
}

BiquadCoefficients Crossover::allPass(double sampleRate, double frequency) {
    const auto low = BiquadCoefficients::design({FilterType::lowPass, frequency}, sampleRate);
    return {low.a2, low.a1, 1, low.a1, low.a2};
}

} // namespace audiohd
