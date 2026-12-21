#include <audiohd/dsp.hpp>

#include <algorithm>
#include <cmath>
#include <stdexcept>

namespace audiohd {
namespace {

unsigned samplesFor(double rate, float ms) noexcept {
    return static_cast<unsigned>(std::max(1.0, std::round(rate * ms / 1000)));
}

float coefficient(double rate, float ms) noexcept {
    return static_cast<float>(-std::expm1(-1000 / (rate * ms)));
}

float smoothStep(float position) noexcept {
    const float x = std::clamp(position, 0.0f, 1.0f);
    return x * x * (3 - 2 * x);
}

constexpr float upwardNoiseFloorDb = -70;
const float upwardNoiseFloorPower = dbToGain(2 * upwardNoiseFloorDb);

} // namespace

RmsDetector::RmsDetector(double rate, float ms)
    : window_(samplesFor(rate, ms)), reciprocal_(1.0f / static_cast<float>(window_.size())) {}

float RmsDetector::process(float power) noexcept {
    sum_ += static_cast<double>(power) - window_[position_];
    window_[position_] = power;
    if (++position_ == window_.size()) position_ = 0;
    return std::max(0.0f, static_cast<float>(sum_) * reciprocal_);
}

void RmsDetector::reset() noexcept {
    std::fill(window_.begin(), window_.end(), 0.0f);
    sum_ = 0;
    position_ = 0;
}

Compressor::Compressor(double rate, CompressorSettings settings)
    : settings_(settings), detector_(rate, settings.rmsMs),
      attack_(coefficient(rate, settings.attackMs)), release_(coefficient(rate, settings.releaseMs)),
      thresholdPower_(dbToGain((settings.thresholdDb - settings.kneeDb / 2) * 2)),
      upwardThresholdPower_(settings.upward.ratio > 1 && settings.upward.maxGainDb > 0
          ? dbToGain(2 * settings.upward.thresholdDb) : 0) {
    if (upwardThresholdPower_ > thresholdPower_)
        throw std::invalid_argument("La compresión hacia arriba debe quedar por debajo de la rodilla");
}

float Compressor::reductionDb(float level, const CompressorSettings& settings) noexcept {
    const float distance = level - settings.thresholdDb;
    const float halfKnee = settings.kneeDb / 2;
    const float slope = 1.0f / settings.ratio - 1;
    if (distance <= -halfKnee) return 0;
    if (distance >= halfKnee) return slope * distance;
    const float knee = distance + halfKnee;
    return slope * knee * knee / (2 * settings.kneeDb);
}

float Compressor::gainFromPower(float power) noexcept {
    const float rmsPower = detector_.process(power);
    // La envolvente y la ganancia avanzan muestra por muestra. La curva se evalúa cada 16.
    if ((counter_++ & 15) == 0) {
        target_ = 1;
        if (rmsPower > thresholdPower_) {
            target_ = dbToGain(reductionDb(10 * std::log10(rmsPower), settings_));
        } else if (rmsPower > upwardNoiseFloorPower && rmsPower < upwardThresholdPower_) {
            const float level = 10 * std::log10(rmsPower);
            const auto& upward = settings_.upward;
            const float boost = (upward.thresholdDb - level) * (1 - 1 / upward.ratio);
            const float aboveFloor = smoothStep((level - upwardNoiseFloorDb) / 10);
            target_ = dbToGain(std::min(boost, upward.maxGainDb) * aboveFloor);
        }
    }
    current_ += (target_ - current_) * (target_ < current_ ? attack_ : release_);
    return current_;
}

Gate::Gate(double rate, unsigned channels, float thresholdDb, float rangeDb,
           float holdMs, float releaseMs, bool exponentialRelease)
    : rate_(rate), channels_(channels), delayFrames_(samplesFor(rate, 2)),
      holdFrames_(samplesFor(rate, holdMs)), openPower_(0), closePower_(0), floor_(dbToGain(-rangeDb)),
      attackStep_((1 - floor_) / static_cast<float>(samplesFor(rate, 1))),
      releaseStep_((1 - floor_) / static_cast<float>(samplesFor(rate, releaseMs))),
      releaseCoefficient_(exponentialRelease ? coefficient(rate, releaseMs) : 0),
      gain_(floor_), detector_(rate, 2), delay_(delayFrames_ * channels) {
    setThreshold(thresholdDb);
}

void Gate::setHold(float ms) noexcept {
    holdFrames_ = samplesFor(rate_, ms);
    hold_ = std::min(hold_, holdFrames_);
}

void Gate::setThreshold(float db) noexcept {
    openPower_ = dbToGain(2 * db);
    closePower_ = dbToGain(2 * (db - 3));
}

void Gate::process(float* frame) noexcept { process(frame, true); }

void Gate::process(float* frame, bool voicePresent) noexcept {
    float power = frame[0] * frame[0];
    if (channels_ == 2) power = std::max(power, frame[1] * frame[1]);
    const float rms = detector_.process(power);
    if (voicePresent && rms >= (open_ ? closePower_ : openPower_)) {
        hold_ = holdFrames_;
        open_ = true;
    } else if (hold_ > 0 && --hold_ == 0) {
        open_ = false;
    }
    if (open_) gain_ = std::min(1.0f, gain_ + attackStep_);
    else if (releaseCoefficient_ > 0) gain_ += (floor_ - gain_) * releaseCoefficient_;
    else gain_ = std::max(floor_, gain_ - releaseStep_);
    for (unsigned channel = 0; channel < channels_; ++channel) {
        auto& slot = delay_[position_ * channels_ + channel];
        const float delayed = slot;
        slot = frame[channel];
        frame[channel] = delayed * gain_;
    }
    if (++position_ == delayFrames_) position_ = 0;
}

DynamicEq::DynamicEq(double rate, unsigned channels, float amount, FootstepThresholds thresholds)
    : attack_(coefficient(rate, 5)), release_(coefficient(rate, 120)),
      coefficient_(coefficient(rate, 10)), channels_(channels), amount_(rate, 20, amount),
      thresholds_(thresholds), floorPower_(dbToGain(2 * thresholds.floorDb)),
      ceilingPower_(dbToGain(2 * thresholds.ceilingDb)) {
    if (!(thresholds.floorDb < thresholds.fullFromDb &&
          thresholds.fullFromDb <= thresholds.fullThroughDb &&
          thresholds.fullThroughDb < thresholds.ceilingDb))
        throw std::invalid_argument("Umbrales de pasos fuera de orden");
    lowPass_.fill(Biquad(BiquadCoefficients::design({FilterType::lowPass, std::min(4500.0, rate * 0.45)}, rate)));
    highPass_.fill(Biquad(BiquadCoefficients::design({FilterType::highPass, 1500}, rate)));
}

void DynamicEq::setAmount(float amount) noexcept {
    amount_.setTarget(std::clamp(amount, 0.0f, 1.0f));
}

void DynamicEq::process(float* frame) noexcept {
    std::array<float, 2> filtered{};
    float power = 0;
    for (unsigned channel = 0; channel < channels_; ++channel) {
        const float value = static_cast<float>(lowPass_[channel].process(highPass_[channel].process(frame[channel])));
        filtered[channel] = value;
        power = std::max(power, value * value);
    }
    envelope_ += coefficient_ * (power - envelope_);
    const float amount = amount_.next();
    if ((counter_++ & 15) == 0) {
        targetBoost_ = 0;
        if (amount > 0 && envelope_ > floorPower_ && envelope_ < ceilingPower_) {
            const float level = 10 * std::log10(envelope_);
            const float fromFloor = smoothStep((level - thresholds_.floorDb) /
                (thresholds_.fullFromDb - thresholds_.floorDb));
            const float toCeiling = smoothStep((thresholds_.ceilingDb - level) /
                (thresholds_.ceilingDb - thresholds_.fullThroughDb));
            targetBoost_ = dbToGain(9 * amount * fromFloor * toCeiling) - 1;
        }
    }
    // Ante un transitorio se retira el realce rápidamente.
    boost_ += (targetBoost_ - boost_) * (targetBoost_ < boost_ ? attack_ : release_);
    for (unsigned channel = 0; channel < channels_; ++channel) frame[channel] += filtered[channel] * boost_;
}

} // namespace audiohd
