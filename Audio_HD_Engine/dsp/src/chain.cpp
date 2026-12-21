#include <audiohd/dsp.hpp>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <immintrin.h>
#include <numbers>
#include <stdexcept>

namespace audiohd {
namespace {

double validatedRate(double rate, unsigned channels) {
    if (!(rate >= 8000 && rate <= 192000) || channels < 1 || channels > 2)
        throw std::invalid_argument("Se requieren 1–2 canales y una frecuencia entre 8 y 192 kHz");
    return rate;
}

double limitedFrequency(double hz, double rate) noexcept { return std::min(hz, rate * 0.45); }

float lufs(double power) noexcept {
    return power > 0 ? static_cast<float>(-0.691 + 10 * std::log10(power)) : -INFINITY;
}

BiquadCoefficients kShelf(double rate) {
    const double k = std::tan(std::numbers::pi * 1681.974450955533 / rate);
    const double peak = std::pow(10.0, 3.999843853973347 / 20);
    const double middle = std::pow(peak, 0.4996667741545416);
    const double alpha = k / 0.7071752369554196;
    const double a0 = 1 + alpha + k * k;
    return {(peak + middle * alpha + k * k) / a0,
            2 * (k * k - peak) / a0,
            (peak - middle * alpha + k * k) / a0,
            2 * (k * k - 1) / a0, (1 - alpha + k * k) / a0};
}

BiquadCoefficients kHighPass(double rate) {
    const double k = std::tan(std::numbers::pi * 38.13547087602444 / rate);
    const double alpha = k / 0.5003270373238773;
    const double a0 = 1 + alpha + k * k;
    return {1, -2, 1, 2 * (k * k - 1) / a0, (1 - alpha + k * k) / a0};
}

} // namespace

LoudnessMeter::LoudnessMeter(double rate, unsigned channels)
    : channels_(channels), hop_(static_cast<unsigned>(std::round(validatedRate(rate, channels) / 10))) {
    shelf_.fill(Biquad(kShelf(rate)));
    highPass_.fill(Biquad(kHighPass(rate)));
}

void LoudnessMeter::process(const float* frame) noexcept {
    for (unsigned channel = 0; channel < channels_; ++channel) {
        const double weighted = highPass_[channel].process(shelf_[channel].process(frame[channel]));
        power_ += weighted * weighted;
    }
    if (++frames_ != hop_) return;
    const double interval = power_ / hop_;
    shortPower_ += interval - intervals_[position_];
    intervals_[position_] = interval;
    if (++position_ == intervals_.size()) position_ = 0;
    frames_ = 0;
    power_ = 0;
    if (++updates_ < 4) return;

    double block = 0;
    for (unsigned i = 0; i < 4; ++i)
        block += intervals_[(position_ + intervals_.size() - 1 - i) % intervals_.size()] * 0.25;
    const float level = lufs(block);
    if (level < -70) return;
    // El histograma aproxima el umbral relativo a 0,1 LU y conserva la energía de cada bloque.
    auto& bin = distribution_[static_cast<unsigned>(std::min(1600.0f, (level + 70) * 10))];
    bin.power += block;
    ++bin.blocks;
}

float LoudnessMeter::shortTermLufs() const noexcept {
    return updates_ < intervals_.size() ? -INFINITY : lufs(shortPower_ / intervals_.size());
}

float LoudnessMeter::integratedLufs() const noexcept {
    double power = 0;
    unsigned long long count = 0;
    for (const auto& bin : distribution_) {
        power += bin.power;
        count += bin.blocks;
    }
    if (!count) return -INFINITY;
    const auto threshold = static_cast<unsigned>(
        std::clamp(std::ceil((lufs(power / static_cast<double>(count)) + 60) * 10), 0.0f, 1600.0f));
    power = 0;
    count = 0;
    for (auto i = threshold; i < distribution_.size(); ++i) {
        power += distribution_[i].power;
        count += distribution_[i].blocks;
    }
    return count ? lufs(power / static_cast<double>(count)) : -INFINITY;
}

Chain::Chain(double rate, unsigned channels, const ChainSettings& settings, PeakBackend backend)
    : settings_(settings), channels_(channels),
      correlationSpeed_(static_cast<float>(-std::expm1(-1 / (validatedRate(rate, channels) * 0.015)))),
      bands_{Compressor(rate, settings.bands[0]),
             Compressor(rate, settings.bands[1]), Compressor(rate, settings.bands[2])},
      voice_(rate, settings.voice), gate_(rate, channels, settings.gateThresholdDb),
      dynamicEq_(rate, channels, settings.footsteps / 100, settings.footstepThresholds),
      limiter_(rate, channels, settings.kind == ChainKind::game ? 1.5f : 1.0f, -1, backend),
      inputMeter_(rate, channels), effectMeter_(rate, channels), outputMeter_(rate, channels),
      trim_(rate, 20, dbToGain(std::clamp(settings.trimDb, -12.0f, 12.0f))),
      matchGain_(rate, 250, 1), transientGain_(dbToGain(settings.transientDb) - 1),
      fastCoefficient_(static_cast<float>(-std::expm1(-1 / (rate * 0.002)))),
      slowCoefficient_(static_cast<float>(-std::expm1(-1 / (rate * 0.040)))) {
    dryDelay_.resize(static_cast<std::size_t>(latencyFrames()) * channels);
    const auto fadeFrames = static_cast<unsigned>(std::round(rate * 0.015));
    bypassWeights_.resize(fadeFrames + 1);
    for (unsigned i = 0; i <= fadeFrames; ++i) {
        const double phase = (std::numbers::pi / 2) * i / fadeFrames;
        bypassWeights_[i] = {static_cast<float>(std::cos(phase)), static_cast<float>(std::sin(phase))};
    }
    bypassWeights_.back() = {0, 1};
    if (settings.eqCount > settings.eq.size()) throw std::invalid_argument("Demasiadas bandas de EQ");
    for (unsigned bandIndex = 0; bandIndex < settings.eqCount; ++bandIndex) {
        auto band = settings.eq[bandIndex];
        if (band.frequency >= rate * 0.5) band.frequency = rate * 0.45;
        const bool pass = band.type == FilterType::lowPass || band.type == FilterType::highPass;
        if (band.sections != 1 && (!pass || (band.sections != 2 && band.sections != 4)))
            throw std::invalid_argument("Pendiente de EQ no válida");
        for (unsigned section = 0; section < band.sections; ++section) {
            if (band.sections > 1)
                band.q = 1 / (2 * std::cos(std::numbers::pi * (2 * section + 1) / (4 * band.sections)));
            const auto coefficients = BiquadCoefficients::design(band, rate);
            filters_[filterCount_++] = StereoBiquad(coefficients);
        }
    }
    const double upper = limitedFrequency(4000, rate);
    for (unsigned channel = 0; channel < channels_; ++channel) {
        lower_[channel] = Crossover(rate, 200);
        upper_[channel] = Crossover(rate, upper);
        alignment_[channel] = Biquad(Crossover::allPass(rate, upper));
        crossfeedFilter_[channel] = Biquad(BiquadCoefficients::design({FilterType::lowPass, 700}, rate));
    }
}

void Chain::setBypass(bool enabled) noexcept {
    if (bypass_ == enabled) return;
    bypass_ = enabled;
    if (!started_) {
        bypassPosition_ = enabled ? bypassWeights_.size() - 1 : 0;
        return;
    }
    // Si se invierte el fundido a medias, se conserva su normalización para evitar un salto.
    if (bypassPosition_ == 0 || bypassPosition_ == bypassWeights_.size() - 1) {
        const float power = dryPower_ * wetPower_;
        crossfadeCorrelation_ = power > 0 ? std::clamp(crossPower_ / std::sqrt(power), 0.0f, 1.0f) : 0;
    }
}

void Chain::setTrim(float db) noexcept {
    if (std::isfinite(db)) trim_.setTarget(dbToGain(std::clamp(db, -12.0f, 12.0f)));
}

void Chain::setFootsteps(float percent) noexcept {
    if (std::isfinite(percent)) dynamicEq_.setAmount(percent / 100);
}

unsigned Chain::latencyFrames() const noexcept {
    return (settings_.gate ? gate_.latencyFrames() : 0) +
        (settings_.limiter ? limiter_.latencyFrames() : 0);
}

void Chain::processGame(float* frame) noexcept {
    dynamicEq_.process(frame);
    if (settings_.multiband) {
        std::array<std::array<float, 3>, 2> split{};
        std::array<float, 3> power{};
        for (unsigned channel = 0; channel < channels_; ++channel) {
            const auto lower = lower_[channel].process(frame[channel]);
            const auto upper = upper_[channel].process(lower[1]);
            split[channel] = {static_cast<float>(alignment_[channel].process(lower[0])),
                              static_cast<float>(upper[0]), static_cast<float>(upper[1])};
            for (unsigned band = 0; band < power.size(); ++band)
                power[band] = std::max(power[band], split[channel][band] * split[channel][band]);
        }
        const float lowGain = bands_[0].gainFromPower(power[0]);
        const float midGain = bands_[1].gainFromPower(power[1]);
        const float highGain = bands_[2].gainFromPower(power[2]);
        fastEnvelope_ += fastCoefficient_ * (power[1] - fastEnvelope_);
        slowEnvelope_ += slowCoefficient_ * (power[1] - slowEnvelope_);
        const float transient = std::max(0.0f, fastEnvelope_ - slowEnvelope_) /
                                std::max(fastEnvelope_, 1e-12f);
        for (unsigned channel = 0; channel < channels_; ++channel)
            frame[channel] = split[channel][0] * lowGain +
                split[channel][1] * midGain * (1 + transientGain_ * transient) +
                split[channel][2] * highGain;
    }

    if (channels_ == 2 && settings_.crossfeed != 0) {
        const auto left = static_cast<float>(crossfeedFilter_[0].process(frame[0]));
        const auto right = static_cast<float>(crossfeedFilter_[1].process(frame[1]));
        frame[0] += settings_.crossfeed * (right - left);
        frame[1] += settings_.crossfeed * (left - right);
    }
}

void Chain::process(const float* input, float* output, std::size_t frames) noexcept {
    if (frames == 0) return;
    started_ = true;
    const auto fullyDry = bypassWeights_.size() - 1;
    // FTZ/DAZ por bloque. Se restaura el estado del llamador antes de devolver el control.
    const auto control = _mm_getcsr();
    _mm_setcsr(control | 0x8040u);
    for (std::size_t i = 0; i < frames; ++i) {
        const auto offset = i * channels_;
        const float gain = trim_.next();
        const std::array trimmed{input[offset] * gain, channels_ == 2 ? input[offset + 1] * gain : 0};
        if (settings_.loudnessMatch) inputMeter_.process(trimmed.data());
        auto filtered = _mm_cvtps_pd(_mm_setr_ps(trimmed[0], trimmed[1], 0, 0));
        for (unsigned band = 0; band < filterCount_; ++band)
            filtered = filters_[band].process(filtered);
        const auto sample = _mm_cvtpd_ps(filtered);
        std::array<float, 2> frame{_mm_cvtss_f32(sample), _mm_cvtss_f32(_mm_shuffle_ps(sample, sample, 0x55))};
        if (settings_.kind == ChainKind::game) processGame(frame.data());
        if (settings_.gate) gate_.process(frame.data());
        if (settings_.compressor) {
            float power = frame[0] * frame[0];
            if (channels_ == 2) power = std::max(power, frame[1] * frame[1]);
            const float compression = voice_.gainFromPower(power);
            for (unsigned channel = 0; channel < channels_; ++channel) frame[channel] *= compression;
        }
        if (settings_.loudnessMatch) {
            effectMeter_.process(frame.data());
            if (effectMeter_.updates() != matchedUpdates_) {
                matchedUpdates_ = effectMeter_.updates();
                const float dry = inputMeter_.shortTermLufs();
                const float wet = effectMeter_.shortTermLufs();
                if (dry > -55 && wet > -55)
                    matchGain_.setTarget(dbToGain(std::clamp(dry - wet, -6.0f, 6.0f)));
            }
            const float matching = matchGain_.next();
            for (unsigned channel = 0; channel < channels_; ++channel) frame[channel] *= matching;
        }
        if (settings_.limiter) limiter_.process(frame.data());
        std::array<float, 2> dry{};
        const auto frameBytes = channels_ * sizeof(float);
        if (dryDelay_.empty()) {
            std::memcpy(dry.data(), &input[offset], frameBytes);
        } else {
            auto* slot = dryDelay_.data() + dryPosition_;
            std::memcpy(dry.data(), slot, frameBytes);
            std::memcpy(slot, &input[offset], frameBytes);
            dryPosition_ += channels_;
            if (dryPosition_ == dryDelay_.size()) dryPosition_ = 0;
        }

        dryPower_ += correlationSpeed_ * (dry[0] * dry[0] + dry[1] * dry[1] - dryPower_);
        wetPower_ += correlationSpeed_ * (frame[0] * frame[0] + frame[1] * frame[1] - wetPower_);
        crossPower_ += correlationSpeed_ * (dry[0] * frame[0] + dry[1] * frame[1] - crossPower_);

        if (bypass_ && bypassPosition_ < fullyDry) ++bypassPosition_;
        if (!bypass_ && bypassPosition_ > 0) --bypassPosition_;
        if (bypassPosition_ == fullyDry) {
            std::memcpy(&output[offset], dry.data(), frameBytes);
        } else if (bypassPosition_ == 0) {
            std::memcpy(&output[offset], frame.data(), frameBytes);
        } else {
            const auto [wetWeight, dryWeight] = bypassWeights_[bypassPosition_];
            // El cruce seno/coseno mantiene potencia para señales independientes.
            // Se compensa la suma constructiva al comparar dos versiones de la misma fuente.
            const float correction = 1 / std::sqrt(1 + 2 * crossfadeCorrelation_ * wetWeight * dryWeight);
            for (unsigned channel = 0; channel < channels_; ++channel)
                output[offset + channel] = correction * (wetWeight * frame[channel] + dryWeight * dry[channel]);
        }
        outputMeter_.process(&output[offset]);
    }
    _mm_setcsr(control);
}

} // namespace audiohd
