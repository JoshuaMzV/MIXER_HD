#define DOCTEST_CONFIG_IMPLEMENT_WITH_MAIN
#include <doctest.h>

#include "peak.hpp"
#include "presets.hpp"
#include "signals.hpp"

#include <algorithm>
#include <bit>
#include <cmath>
#include <complex>
#include <cstring>
#include <iostream>
#include <numbers>
#include <vector>

void beginAllocationCount() noexcept;
unsigned endAllocationCount() noexcept;
void* operator new(std::size_t);

namespace {

constexpr double rate = 48000;
constexpr auto pi = std::numbers::pi;
using Complex = std::complex<double>;
using namespace audiohd;

double responseDb(const std::vector<double>& impulse, double frequency) {
    const auto step = std::polar(1.0, -2 * pi * frequency / rate);
    Complex sum{}, phase{1};
    for (auto sample : impulse) {
        sum += sample * phase;
        phase *= step;
    }
    return 20 * std::log10(std::abs(sum));
}

double analogReference(Band band, double frequency) {
    const auto s = Complex(0, std::tan(pi * frequency / rate) / std::tan(pi * band.frequency / rate));
    const auto s2 = s * s;
    const double a = std::pow(10.0, band.gainDb / 40);
    const auto shelf = s * std::sqrt(2 * a);
    Complex response;
    switch (band.type) {
    case FilterType::peak: response = (s2 + s * (a / band.q) + 1.0) / (s2 + s / (a * band.q) + 1.0); break;
    case FilterType::lowShelf: response = a * (s2 + shelf + a) / (a * s2 + shelf + 1.0); break;
    case FilterType::highShelf: response = a * (a * s2 + shelf + 1.0) / (s2 + shelf + a); break;
    case FilterType::lowPass: response = 1.0 / (s2 + s / band.q + 1.0); break;
    case FilterType::highPass: response = s2 / (s2 + s / band.q + 1.0); break;
    default: std::terminate();
    }
    return 20 * std::log10(std::abs(response));
}

double independentPeak(const std::vector<float>& samples, unsigned channels) {
    // Reconstrucción escalar de la salida ya limitada, separada del detector SIMD.
    double maximum = 0;
    const auto frames = samples.size() / channels;
    for (unsigned channel = 0; channel < channels; ++channel) {
        for (std::size_t frame = 0; frame < frames + 11; ++frame) {
            for (unsigned phase = 0; phase < 4; ++phase) {
                double value = 0;
                for (unsigned tap = 0; tap < 12; ++tap) {
                    if (frame >= tap && frame - tap < frames)
                        value += static_cast<double>(samples[(frame - tap) * channels + channel]) *
                            detail::peakTaps[11 - tap][phase];
                }
                maximum = std::max(maximum, std::abs(value));
            }
        }
    }
    for (float sample : samples) maximum = std::max(maximum, std::abs(static_cast<double>(sample)));
    return 20 * std::log10(maximum);
}

} // namespace

TEST_CASE("PEQ medido de 20 Hz a 20 kHz frente a RBJ predeformado") {
    double worst = 0;
    for (const auto band : {
        Band{FilterType::peak, 80, 2, 9}, Band{FilterType::peak, 3400, 3, -12},
        Band{FilterType::lowShelf, 180, 0.707, 6}, Band{FilterType::highShelf, 7300, 0.707, -8},
        Band{FilterType::highPass, 80}, Band{FilterType::lowPass, 4500}}) {
        Biquad filter(BiquadCoefficients::design(band, rate));
        std::vector<double> impulse(8192);
        for (std::size_t i = 0; i < impulse.size(); ++i) impulse[i] = filter.process(i == 0 ? 1 : 0);
        for (unsigned i = 0; i <= 240; ++i) {
            const double frequency = 20 * std::pow(1000.0, i / 240.0);
            worst = std::max(worst, std::abs(responseDb(impulse, frequency) - analogReference(band, frequency)));
        }
    }
    MESSAGE("PEQ: peor desviación = ", worst, " dB");
    CHECK(worst <= 0.1);
}

TEST_CASE("Suma LR4 plana en dos y tres vías") {
    Crossover lower(rate, 200), upper(rate, 4000);
    Biquad align(Crossover::allPass(rate, 4000));
    std::vector<double> two(4096), three(4096), low(4096), high(4096);
    for (std::size_t i = 0; i < two.size(); ++i) {
        const auto start = lower.process(i == 0 ? 1 : 0);
        const auto end = upper.process(start[1]);
        low[i] = start[0];
        high[i] = start[1];
        two[i] = start[0] + start[1];
        three[i] = align.process(start[0]) + end[0] + end[1];
    }
    double worst = 0;
    for (unsigned i = 0; i <= 180; ++i) {
        const double frequency = 20 * std::pow(1000.0, i / 180.0);
        worst = std::max({worst, std::abs(responseDb(two, frequency)), std::abs(responseDb(three, frequency))});
    }
    MESSAGE("LR4: peor desviación = ", worst, " dB");
    CHECK(worst <= 0.05);
    CHECK(responseDb(low, 200) == doctest::Approx(-6.0205999).epsilon(1e-6));
    CHECK(responseDb(high, 200) == doctest::Approx(-6.0205999).epsilon(1e-6));
}

TEST_CASE("Compresor con escalera ascendente de seno de 1 kHz y rodilla suave") {
    const CompressorSettings settings{-20, 4, 6, 5, 80, 10};
    Compressor compressor(rate, settings);
    double worst = 0;
    for (int level = -45; level <= -2; ++level) {
        const double amplitude = std::sqrt(2.0) * std::pow(10.0, level / 20.0);
        double outputPower = 0;
        for (unsigned frame = 0; frame < 24000; ++frame) {
            const float input = static_cast<float>(amplitude * std::sin(2 * pi * frame / 48));
            const float output = input * compressor.gain(input);
            if (frame >= 19200) outputPower += static_cast<double>(output) * output / 4800;
        }
        const double expected = level <= -23 ? level :
            level >= -17 ? -20 + (level + 20) / 4.0 :
            level - 0.75 * (level + 23) * (level + 23) / 12.0;
        worst = std::max(worst, std::abs(10 * std::log10(outputPower) - expected));
    }
    MESSAGE("Compresor: peor desviación = ", worst, " dB");
    CHECK(worst <= 0.25);
}

TEST_CASE("Limitador por debajo de −1 dBTP con ruido rosa a +12 dB y transitorios") {
    for (const auto backend : {PeakBackend::automatic, PeakBackend::sse2}) {
        Limiter limiter(rate, 2, 1.5f, -1, backend);
        PinkNoise pink;
        std::vector<float> samples(2 * (96000 + limiter.latencyFrames()));
        float peak = 0;
        for (std::size_t i = 0; i < 192000; ++i) {
            samples[i] = pink.next();
            peak = std::max(peak, std::abs(samples[i]));
        }
        for (auto& sample : samples) sample *= std::pow(10.0f, 12.0f / 20.0f) / peak;
        CHECK(independentPeak(samples, 2) >= 12);
        for (std::size_t pos = 0; pos < samples.size(); pos += 2) limiter.process(&samples[pos]);
        const double result = independentPeak(samples, 2);
        MESSAGE("Ruido rosa limitado: ", result, " dBTP");
        CHECK(result <= -1);
        CHECK(result >= -2);
    }

    Limiter intersample(rate, 1);
    std::vector<float> signal(48000 + intersample.latencyFrames());
    for (unsigned i = 0; i < 48000; ++i) signal[i] = i % 4 < 2 ? 0.78f : -0.78f;
    CHECK(independentPeak(signal, 1) > -0.5);
    for (auto& sample : signal) intersample.process(&sample);
    CHECK(independentPeak(signal, 1) <= -1);
}

TEST_CASE("Bypass bit a bit con retardo, también in-place y con denormales") {
    const auto settings = referencePreset("competitive-fps");
    Chain chain(rate, 2, settings);
    const std::array<float, 8> samples{0.0f, -0.0f, 0.1234f, -0.99f, 1.3f, -2.3f,
        std::bit_cast<float>(1u), std::bit_cast<float>(0x80000001u)};
    std::vector<float> input(2 * chain.latencyFrames() + samples.size()), output(input.size());
    std::copy(samples.begin(), samples.end(), input.begin());
    chain.setBypass(true);
    chain.process(input.data(), output.data(), input.size() / 2);
    CHECK(std::memcmp(samples.data(), output.data() + 2 * chain.latencyFrames(), sizeof(samples)) == 0);
    CHECK(std::all_of(output.begin(), output.begin() + 2 * chain.latencyFrames(),
                      [](float x) { return std::bit_cast<unsigned>(x) == 0; }));

    Chain inPlace(rate, 2, settings);
    inPlace.setBypass(true);
    inPlace.process(input.data(), input.data(), input.size() / 2);
    CHECK(std::memcmp(input.data(), output.data(), input.size() * sizeof(float)) == 0);
}

TEST_CASE("Cero asignaciones en process de ambos presets y backends") {
    beginAllocationCount();
    auto* probe = ::operator new(64);
    const auto hookCount = endAllocationCount();
    ::operator delete(probe);
    REQUIRE(hookCount == 1);

    std::vector<float> input(96000, 0.31f), output(input.size());
    for (const auto backend : {PeakBackend::automatic, PeakBackend::sse2}) {
        for (auto preset : {"competitive-fps", "voice-broadcast"}) {
            Chain chain(rate, 2, referencePreset(preset), backend);
            beginAllocationCount();
            chain.process(input.data(), output.data(), input.size() / 2);
            chain.setBypass(true);
            chain.process(input.data(), output.data(), input.size() / 2);
            const auto allocations = endAllocationCount();
            CHECK(allocations == 0);
        }
    }
}

TEST_CASE("Loudness BS.1770 con tono de referencia y estéreo correlacionado") {
    for (const auto sampleRate : {44100, 48000, 96000}) {
        LoudnessMeter mono(sampleRate, 1), stereo(sampleRate, 2);
        CHECK(std::isinf(mono.integratedLufs()));
        for (unsigned i = 0; i < 4u * sampleRate; ++i) {
            const float tone = static_cast<float>(std::sqrt(2.0) * 0.1 * std::sin(2 * pi * 1000 * i / sampleRate));
            const std::array signal{tone, tone};
            mono.process(signal.data());
            stereo.process(signal.data());
        }
        CHECK(mono.shortTermLufs() == doctest::Approx(-20).epsilon(0.005));
        CHECK(mono.integratedLufs() == doctest::Approx(-20).epsilon(0.005));
        CHECK(stereo.integratedLufs() - mono.integratedLufs() == doctest::Approx(3.0103).epsilon(0.001));
    }
}

TEST_CASE("Suavizado y puerta conservan transiciones y continuo de nivel") {
    ParamSmoother ramp(rate, 20, 0);
    ramp.setTarget(1);
    CHECK(ramp.next() < 0.01);
    float value = 0;
    for (int i = 1; i < 960; ++i) value = ramp.next();
    CHECK(value == 1);

    Gate gate(rate, 1, -45);
    CHECK(gate.latencyFrames() == 96);
    for (int i = 0; i < 12000; ++i) {
        float quiet = 0.001f;
        gate.process(&quiet);
        if (i >= 11990) CHECK(quiet == doctest::Approx(0.000001).epsilon(0.001));
    }
    float valueAfter = 0;
    for (int i = 0; i < 1200; ++i) {
        valueAfter = 0.1f;
        gate.process(&valueAfter);
    }
    CHECK(valueAfter == doctest::Approx(0.1));
}

TEST_CASE("Cadena in-place determinista independientemente del tamaño de bloque") {
    const auto settings = referencePreset("competitive-fps");
    Chain stream(rate, 2, settings), blocks(rate, 2, settings);
    PinkNoise pink;
    std::vector<float> input(32768), output(input.size());
    for (auto& sample : input) sample = pink.next() * 0.3f;
    auto split = input;
    stream.process(input.data(), output.data(), input.size() / 2);
    for (std::size_t offset = 0; offset < split.size() / 2; offset += 127)
        blocks.process(split.data() + 2 * offset, split.data() + 2 * offset,
                       std::min<std::size_t>(127, split.size() / 2 - offset));
    CHECK(split == output);
}

namespace {

float sine(unsigned frame, float frequency, float amplitude) {
    return static_cast<float>(amplitude * std::sin(2 * pi * frequency * frame / rate));
}

double changeDb(double after, double before) { return 10 * std::log10(after / before); }

} // namespace

TEST_CASE("R1/R7: ruido rosa con onset a +6 y +12 dBFS y ataque sin saltos") {
    for (const float onsetDb : {6.0f, 12.0f}) {
        for (const auto backend : {PeakBackend::automatic, PeakBackend::sse2}) {
            Limiter limiter(rate, 2, 1.5f, -1, backend);
            constexpr unsigned lead = 512, noiseFrames = 12000;
            constexpr float pilot = 0.01f;
            std::vector<float> output(2 * (lead + noiseFrames + limiter.latencyFrames()), 0);
            PinkNoise noise;
            float peak = 0;
            for (unsigned i = lead; i < lead + noiseFrames; ++i) {
                output[2 * i] = noise.next();
                peak = std::max(peak, std::abs(output[2 * i]));
            }
            const float boost = dbToGain(onsetDb) / peak;
            for (unsigned i = lead; i < lead + noiseFrames; ++i) output[2 * i] *= boost;
            for (std::size_t i = 0; i < output.size(); i += 2) {
                output[i + 1] = pilot;
                limiter.process(&output[i]);
            }
            double maxJump = 0;
            float minimumGain = 1;
            for (std::size_t i = 2 * (limiter.latencyFrames() + 1) + 1; i < output.size(); i += 2) {
                minimumGain = std::min(minimumGain, output[i] / pilot);
                maxJump = std::max(maxJump, std::abs(20 * std::log10(
                    static_cast<double>(output[i]) / output[i - 2])));
            }
            const double peakDb = independentPeak(output, 2);
            MESSAGE("R1/R7: onset ", onsetDb, " dBFS; salto de ganancia = ", maxJump, " dB; pico de salida = ", peakDb, " dBTP");
            CHECK(maxJump <= 0.5);
            CHECK(peakDb <= -1);
            CHECK(minimumGain < 0.5f);
        }
    }
}

TEST_CASE("R7: THD+N del limitador en graves y a 1 kHz") {
    for (const unsigned hz : {50u, 100u, 1000u}) {
        const unsigned period = 48000 / hz;
        Limiter limiter(rate, 1);
        std::vector<float> output(48000);
        for (unsigned i = 0; i < output.size(); ++i) {
            output[i] = sine(i, static_cast<float>(hz), dbToGain(9));
            limiter.process(&output[i]);
        }

        constexpr unsigned start = 24000, count = 24000;
        double inPhase = 0, quadrature = 0;
        for (unsigned i = start; i < start + count; ++i) {
            const double phase = 2 * pi * (i % period) / period;
            inPhase += output[i] * std::sin(phase) * 2 / count;
            quadrature += output[i] * std::cos(phase) * 2 / count;
        }
        double residual = 0, fundamental = 0;
        for (unsigned i = start; i < start + count; ++i) {
            const double phase = 2 * pi * (i % period) / period;
            const double expected = inPhase * std::sin(phase) + quadrature * std::cos(phase);
            residual += std::pow(output[i] - expected, 2);
            fundamental += expected * expected;
        }
        const double thdn = changeDb(residual, fundamental);
        MESSAGE("R7: THD+N a ", hz, " Hz = ", thdn, " dB");
        CHECK(thdn <= (hz == 1000 ? -60 : -40));
        CHECK(independentPeak(output, 1) <= -1);
    }
}

TEST_CASE("R2: Loudness Match no deshace un trim de −10 dB") {
    const auto settings = referencePreset("competitive-fps");
    REQUIRE(settings.loudnessMatch);
    Chain reference(rate, 1, settings), trimmed(rate, 1, settings);
    constexpr unsigned total = 8 * 48000, change = 4 * 48000;
    double dryPower = 0, trimmedPower = 0;
    for (unsigned i = 0; i < total; ++i) {
        if (i == change) trimmed.setTrim(-10);
        const float input = sine(i, 440, 0.18f);
        float dry, wet;
        reference.process(&input, &dry, 1);
        trimmed.process(&input, &wet, 1);
        if (i >= total - 48000) {
            dryPower += dry * dry;
            trimmedPower += wet * wet;
        }
    }
    const double difference = changeDb(trimmedPower, dryPower);
    MESSAGE("R2: diferencia tras aplicar trim = ", difference, " dB");
    CHECK(std::abs(difference + 10) <= 0.5);
}

TEST_CASE("R3: realce de pasos útil entre silencio y señal fuerte") {
    const auto settings = referencePreset("competitive-fps");
    for (const float level : {-75.0f, -45.0f, -15.0f}) {
        DynamicEq effect(rate, 1, 0.85f, settings.footstepThresholds);
        double before = 0, after = 0;
        for (unsigned i = 0; i < 48000; ++i) {
            const float input = sine(i, 2600, dbToGain(level));
            float output = input;
            effect.process(&output);
            if (i >= 24000) {
                before += input * input;
                after += output * output;
            }
        }
        const double difference = changeDb(after, before);
        MESSAGE("R3: entrada ", level, " dBFS pico; realce ", difference, " dB");
        if (level == -45) CHECK(difference >= 6.5);
        else CHECK(difference <= 0.5);
    }
}

TEST_CASE("R4: A/B alineado y sin clic en ambos sentidos con seno de 440 Hz") {
    Chain chain(rate, 1, referencePreset("competitive-fps"));
    constexpr unsigned firstSwitch = 5 * 48000, secondSwitch = firstSwitch + 48000;
    constexpr unsigned thirdSwitch = secondSwitch + 48000, reversal = thirdSwitch + 359;
    constexpr unsigned total = thirdSwitch + 48000, window = 960;
    const unsigned delay = chain.latencyFrames();
    REQUIRE(delay > 0);
    std::vector<float> input(total), output(total);
    for (unsigned i = 0; i < total; ++i) input[i] = sine(i, 440, 0.1f);
    chain.process(input.data(), output.data(), firstSwitch);
    chain.setBypass(true);
    chain.process(input.data() + firstSwitch, output.data() + firstSwitch, secondSwitch - firstSwitch);
    chain.setBypass(false);
    chain.process(input.data() + secondSwitch, output.data() + secondSwitch, thirdSwitch - secondSwitch);
    chain.setBypass(true);
    chain.process(input.data() + thirdSwitch, output.data() + thirdSwitch, reversal - thirdSwitch);
    chain.setBypass(false);
    chain.process(input.data() + reversal, output.data() + reversal, total - reversal);

    const double naturalStep = 2 * 0.1 * std::sin(pi * 440 / rate);
    for (const auto start : {firstSwitch, secondSwitch, thirdSwitch}) {
        double largest = 0;
        for (unsigned i = start; i < start + window; ++i)
            largest = std::max(largest, std::abs(static_cast<double>(output[i]) - output[i - 1]));
        MESSAGE("R4: salto relativo al seno = ", largest / naturalStep);
        CHECK(largest <= 1.1 * naturalStep);
    }
    CHECK(std::memcmp(output.data() + firstSwitch + window, input.data() + firstSwitch + window - delay,
        (secondSwitch - firstSwitch - window) * sizeof(float)) == 0);
}

TEST_CASE("R5: compresión hacia arriba solo en medios y sobre el piso de ruido") {
    auto settings = referencePreset("competitive-fps");
    settings.footsteps = settings.transientDb = 0;
    settings.loudnessMatch = false;
    auto referenceSettings = settings;
    referenceSettings.bands[1].upward = {};
    REQUIRE(settings.bands[1].upward.ratio > 1);
    for (const float level : {-75.0f, -50.0f}) {
        Chain reference(rate, 1, referenceSettings), upward(rate, 1, settings);
        double before = 0, after = 0;
        for (unsigned i = 0; i < 48000; ++i) {
            const float input = sine(i, 1000, std::sqrt(2.0f) * dbToGain(level));
            float dry, wet;
            reference.process(&input, &dry, 1);
            upward.process(&input, &wet, 1);
            if (i >= 24000) {
                before += dry * dry;
                after += wet * wet;
            }
        }
        const double difference = changeDb(after, before);
        MESSAGE("R5: entrada ", level, " dBFS RMS; realce ", difference, " dB");
        if (level == -50) CHECK(difference >= 3);
        else CHECK(std::abs(difference) <= 0.001);
        CHECK(difference <= 6);
    }
}
