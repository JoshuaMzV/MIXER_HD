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

namespace {
double measureToneDb(Chain& chain, double freqHz, double rate = 48000, double amp = 0.05) {
    const std::size_t warmup = static_cast<std::size_t>(rate * 0.25);
    const std::size_t measure = static_cast<std::size_t>(rate * 0.25);
    double outPower = 0.0;
    double inPower = 0.0;
    for (std::size_t i = 0; i < warmup + measure; ++i) {
        const float x = static_cast<float>(amp * std::sin(2.0 * std::numbers::pi * freqHz * i / rate));
        float y = 0.0f;
        chain.process(&x, &y, 1);
        if (i >= warmup) {
            inPower += static_cast<double>(x) * x;
            outPower += static_cast<double>(y) * y;
        }
    }
    return changeDb(outPower, inPower);
}
} // namespace

TEST_CASE("M1.1: respuesta en frecuencia de bass y clarity") {
    constexpr double rate = 48000.0;
    ChainSettings flat;
    flat.kind = ChainKind::game;
    flat.limiter = false;
    flat.bass = 0.0f;
    flat.clarity = 0.0f;

    // Ambos en 0: +-0.1 dB en 20 Hz - 20 kHz
    for (double hz : {20.0, 60.0, 400.0, 1000.0, 4000.0, 10000.0, 20000.0}) {
        Chain c(rate, 1, flat);
        const double db = measureToneDb(c, hz, rate);
        CHECK(std::abs(db) <= 0.1);
        MESSAGE("M1.1 flat @ ", hz, " Hz = ", db, " dB");
    }

    // bass = 100: -12 dB +-1 a 30 Hz, -4.5 dB +-0.5 a 400 Hz
    {
        ChainSettings s = flat;
        s.bass = 100.0f;
        Chain c30(rate, 1, s);
        const double db30 = measureToneDb(c30, 30.0, rate);
        Chain c400(rate, 1, s);
        const double db400 = measureToneDb(c400, 400.0, rate);
        MESSAGE("M1.1 bass=100 @ 30 Hz = ", db30, " dB; @ 400 Hz = ", db400, " dB");
        CHECK(db30 >= -13.0);
        CHECK(db30 <= -11.0);
        CHECK(db400 >= -5.0);
        CHECK(db400 <= -4.0);
    }

    // clarity = 100: +2.5 dB +-0.5 a 1 kHz, +4.5 dB +-0.5 a 4 kHz
    {
        ChainSettings s = flat;
        s.clarity = 100.0f;
        Chain c1k(rate, 1, s);
        const double db1k = measureToneDb(c1k, 1000.0, rate);
        Chain c4k(rate, 1, s);
        const double db4k = measureToneDb(c4k, 4000.0, rate);
        MESSAGE("M1.1 clarity=100 @ 1 kHz = ", db1k, " dB; @ 4 kHz = ", db4k, " dB");
        CHECK(db1k >= 2.0);
        CHECK(db1k <= 3.0);
        CHECK(db4k >= 4.0);
        CHECK(db4k <= 5.0);
    }
}

TEST_CASE("M1.1: cero asignaciones, sin clics y sin saturación") {
    constexpr double rate = 48000.0;
    ChainSettings s;
    s.kind = ChainKind::game;
    s.limiter = true;
    s.bass = 0.0f;
    s.clarity = 0.0f;
    Chain chain(rate, 1, s);

    // 2. Cero asignaciones moviendo bass y clarity
    std::array<float, 128> in{}, out{};
    for (std::size_t i = 0; i < in.size(); ++i) in[i] = sine(i, 1000, 0.2f);
    beginAllocationCount();
    for (int block = 0; block < 40; ++block) {
        chain.setBass(block % 2 == 0 ? 100.0f : 0.0f);
        chain.setClarity(block % 2 == 0 ? 0.0f : 100.0f);
        chain.process(in.data(), out.data(), in.size());
    }
    const unsigned allocs = endAllocationCount();
    MESSAGE("M1.1 allocs = ", allocs);
    CHECK(allocs == 0);

    // 3. Sin clics: 0 -> 100 y 100 -> 0 de golpe en seno de 1 kHz
    Chain steady(rate, 1, s);
    Chain jumped(rate, 1, s);
    float prevSteady = 0.0f, prevJumped = 0.0f;
    float maxDiffSteady = 0.0f, maxDiffUp = 0.0f, maxDiffDown = 0.0f;
    for (unsigned i = 0; i < 18000; ++i) {
        const float x = sine(i, 1000, 0.2f);
        if (i == 6000) {
            jumped.setBass(100.0f);
            jumped.setClarity(100.0f);
        }
        if (i == 12000) {
            jumped.setBass(0.0f);
            jumped.setClarity(0.0f);
        }
        float ys = 0.0f, yj = 0.0f;
        steady.process(&x, &ys, 1);
        jumped.process(&x, &yj, 1);
        if (i >= 4000) {
            maxDiffSteady = std::max(maxDiffSteady, std::abs(ys - prevSteady));
            if (i < 12000) maxDiffUp = std::max(maxDiffUp, std::abs(yj - prevJumped));
            else maxDiffDown = std::max(maxDiffDown, std::abs(yj - prevJumped));
        }
        prevSteady = ys;
        prevJumped = yj;
    }
    const double diffUpDb = gainToDb(maxDiffUp / std::max(maxDiffSteady, 1e-6f));
    const double diffDownDb = gainToDb(maxDiffDown / std::max(maxDiffSteady, 1e-6f));
    MESSAGE("M1.1a click check: steady=", maxDiffSteady, " up=", maxDiffUp, " (", diffUpDb, " dB) down=", maxDiffDown, " (", diffDownDb, " dB)");
    CHECK(diffUpDb <= 3.0);
    CHECK(diffDownDb <= 3.0);

    // 4. Sin saturación: ruido rosa aproximado a -6 dBFS con bass=0 y clarity=100
    ChainSettings cs = s;
    cs.bass = 0.0f;
    cs.clarity = 100.0f;
    Chain pinkChain(rate, 1, cs);
    unsigned rng = 0x12345678u;
    float b0 = 0, b1 = 0, b2 = 0;
    float maxPeak = 0.0f;
    const float pinkScale = dbToGain(-6.0f);
    for (unsigned i = 0; i < 48000; ++i) {
        rng = rng * 1664525u + 1013904223u;
        const float white = (static_cast<float>(rng >> 8) / 8388608.0f) - 1.0f;
        b0 = 0.99765f * b0 + white * 0.0990460f;
        b1 = 0.96300f * b1 + white * 0.2965164f;
        b2 = 0.57000f * b2 + white * 1.0526913f;
        const float pink = std::clamp((b0 + b1 + b2 + white * 0.1848f) * 0.15f, -1.0f, 1.0f) * pinkScale;
        float y = 0.0f;
        pinkChain.process(&pink, &y, 1);
        maxPeak = std::max(maxPeak, std::abs(y));
    }
    MESSAGE("M1.1 pink noise maxPeak = ", maxPeak, " (", gainToDb(maxPeak), " dBFS)");
    CHECK(maxPeak <= 1.0f);
}

TEST_CASE("M1.1a: linealidad en dB (25/50/75) y barrido 1/12 de octava") {
    constexpr double rate = 48000.0;
    ChainSettings flat;
    flat.kind = ChainKind::game;
    flat.limiter = false;

    for (float pct : {25.0f, 50.0f, 75.0f}) {
        const double k = pct / 100.0;
        // bass
        ChainSettings bs = flat;
        bs.bass = pct;
        Chain b30(rate, 1, bs);
        Chain b400(rate, 1, bs);
        const double db30 = measureToneDb(b30, 30.0, rate);
        const double db400 = measureToneDb(b400, 400.0, rate);
        const double exp30 = -12.0 * k;
        const double exp400 = -4.5 * k;
        MESSAGE("M1.1a bass=", pct, " @ 30 Hz = ", db30, " dB (esp ~", exp30, "); @ 400 Hz = ", db400, " dB (esp ", exp400, ")");
        CHECK(std::abs(db30 - exp30) <= 1.0);
        CHECK(std::abs(db400 - exp400) <= 0.3);

        // clarity
        ChainSettings cs = flat;
        cs.clarity = pct;
        Chain c1k(rate, 1, cs);
        Chain c4k(rate, 1, cs);
        const double db1k = measureToneDb(c1k, 1000.0, rate);
        const double db4k = measureToneDb(c4k, 4000.0, rate);
        const double exp1k = 2.5 * k;
        const double exp4k = 4.5 * k;
        MESSAGE("M1.1a clarity=", pct, " @ 1 kHz = ", db1k, " dB (esp ", exp1k, "); @ 4 kHz = ", db4k, " dB (esp ", exp4k, ")");
        CHECK(std::abs(db1k - exp1k) <= 0.3);
        CHECK(std::abs(db4k - exp4k) <= 0.3);
    }

    // Barrido 1/12 octava 20 Hz - 20 kHz para bass=50 y clarity=50
    double worstBassOvershoot = 0.0;
    double worstClarityOvershoot = 0.0;
    for (int step = 0; ; ++step) {
        const double hz = 20.0 * std::pow(2.0, step / 12.0);
        if (hz > 20000.0) break;

        ChainSettings b100 = flat; b100.bass = 100.0f;
        ChainSettings b50 = flat; b50.bass = 50.0f;
        Chain cb100(rate, 1, b100), cb50(rate, 1, b50);
        const double rB100 = measureToneDb(cb100, hz, rate);
        const double rB50 = measureToneDb(cb50, hz, rate);
        const double loB = std::min(0.0, rB100) - 0.3;
        const double hiB = std::max(0.0, rB100) + 0.3;
        if (rB50 < loB) worstBassOvershoot = std::max(worstBassOvershoot, loB - rB50);
        if (rB50 > hiB) worstBassOvershoot = std::max(worstBassOvershoot, rB50 - hiB);

        ChainSettings c100 = flat; c100.clarity = 100.0f;
        ChainSettings c50 = flat; c50.clarity = 50.0f;
        Chain cc100(rate, 1, c100), cc50(rate, 1, c50);
        const double rC100 = measureToneDb(cc100, hz, rate);
        const double rC50 = measureToneDb(cc50, hz, rate);
        const double loC = std::min(0.0, rC100) - 0.3;
        const double hiC = std::max(0.0, rC100) + 0.3;
        if (rC50 < loC) worstClarityOvershoot = std::max(worstClarityOvershoot, loC - rC50);
        if (rC50 > hiC) worstClarityOvershoot = std::max(worstClarityOvershoot, rC50 - hiC);
    }
    MESSAGE("M1.1a sweep overshoot >0.3 dB: bass=", worstBassOvershoot, " dB; clarity=", worstClarityOvershoot, " dB");
    CHECK(worstBassOvershoot == 0.0);
    CHECK(worstClarityOvershoot == 0.0);
}

TEST_CASE("M1.2: gunshots (1-5, 10) y jumpscare (6-9, 11)") {
    constexpr double rate = 48000.0;
    ChainSettings base;
    base.kind = ChainKind::game;
    base.limiter = false;
    base.footsteps = 0.0f;
    base.bass = 0.0f;
    base.clarity = 0.0f;
    base.gunshots = 0.0f;
    base.jumpscare = 0.0f;

    // 1. Inactivo: salida bit a bit igual con gunshots=0, jumpscare=0 vs chain por defecto
    {
        Chain a(rate, 2, base), b(rate, 2, base);
        std::array<float, 256> in{}, outA{}, outB{};
        for (std::size_t i = 0; i < 128; ++i) {
            in[2 * i] = sine(i, 6000, 0.3f);
            in[2 * i + 1] = sine(i, 1000, 0.3f);
        }
        a.process(in.data(), outA.data(), 128);
        b.setGunshots(0.0f);
        b.setJumpscare(0.0f);
        b.process(in.data(), outB.data(), 128);
        bool identical = std::memcmp(outA.data(), outB.data(), sizeof(outA)) == 0;
        MESSAGE("M1.2 (1) inactive bit-exact = ", identical);
        CHECK(identical);
    }

    // 2. Bajo umbral: 6 kHz a -40 dBFS con gunshots=100 -> cambio <= 0.1 dB
    {
        ChainSettings gs = base; gs.gunshots = 100.0f;
        Chain c(rate, 1, gs);
        const double db = measureToneDb(c, 6000.0, rate, dbToGain(-40.0f));
        MESSAGE("M1.2 (2) gunshots=100 @ 6 kHz -40 dBFS = ", db, " dB");
        CHECK(std::abs(db) <= 0.1);
    }

    // 3. Disparo: rafaga 6 kHz a -6 dBFS con gunshots=100 (-6 dB +-1) y gunshots=50 (-3 dB +-1)
    {
        ChainSettings g100 = base; g100.gunshots = 100.0f;
        ChainSettings g50 = base; g50.gunshots = 50.0f;
        Chain c100(rate, 1, g100), c50(rate, 1, g50);
        const double db100 = measureToneDb(c100, 6000.0, rate, dbToGain(-6.0f));
        const double db50 = measureToneDb(c50, 6000.0, rate, dbToGain(-6.0f));
        MESSAGE("M1.2 (3) gunshots=100 @ 6 kHz -6 dBFS = ", db100, " dB; gunshots=50 = ", db50, " dB");
        CHECK(db100 >= -7.0);
        CHECK(db100 <= -5.0);
        CHECK(db50 >= -4.0);
        CHECK(db50 <= -2.0);
    }

    // 4. Selectividad: 2.5 kHz a -6 dBFS con gunshots=100 -> <= 0.5 dB
    {
        ChainSettings gs = base; gs.gunshots = 100.0f;
        Chain c(rate, 1, gs);
        const double db = measureToneDb(c, 2500.0, rate, dbToGain(-6.0f));
        MESSAGE("M1.2 (4) selectivity 2.5 kHz -6 dBFS = ", db, " dB");
        CHECK(std::abs(db) <= 0.5);
    }

    // 5. Liberacion sin llegar al tope: -18 dBFS (esp 4.5 dB +-1), pendiente 0.072 dB/ms +-20% (tau=90 ms)
    //    y registro de -6 dBFS sin criterio
    {
        auto runRelease = [&](float burstDb, bool checkSlope) {
            ChainSettings gs = base; gs.gunshots = 100.0f;
            Chain c(rate, 1, gs);
            const float hiAmp = dbToGain(burstDb);
            const float loAmp = dbToGain(-40.0f);
            for (unsigned i = 0; i < 4800; ++i) {
                const float x = sine(i, 6000, hiAmp);
                float y = 0.0f;
                c.process(&x, &y, 1);
            }
            double peakRedDb = 0.0;
            std::vector<double> redHistory;
            unsigned fullMs = 0;
            for (unsigned ms = 0; ms < 350; ++ms) {
                double inP = 0, outP = 0;
                for (unsigned i = 0; i < 48; ++i) {
                    const float x = sine(ms * 48 + i, 6000, loAmp);
                    float y = 0.0f;
                    c.process(&x, &y, 1);
                    inP += x * x;
                    outP += y * y;
                }
                const double redDb = -changeDb(outP, inP);
                redHistory.push_back(redDb);
                if (ms < 5 && redDb > peakRedDb) peakRedDb = redDb;
                if (redDb > 0.5) fullMs = ms + 1;
            }
            // Pendiente lineal en tramo entre 10 ms y 40 ms
            double slopeDbMs = 0.0;
            if (redHistory.size() > 40) {
                slopeDbMs = (redHistory[10] - redHistory[40]) / 30.0;
            }
            MESSAGE("M1.2 (5) gunshots burst=", burstDb, " dBFS: peakRed=", peakRedDb,
                    " dB, slope=", slopeDbMs, " dB/ms, full(<0.5dB)=", fullMs, " ms");
            if (checkSlope) {
                CHECK(peakRedDb >= 3.5);
                CHECK(peakRedDb <= 5.5);
                CHECK(slopeDbMs >= 0.0576);
                CHECK(slopeDbMs <= 0.0864);
            }
        };
        runRelease(-18.0f, true);
        runRelease(-6.0f, false);
    }

    // 6. Sustos sin llegar al tope: escalon a -9 dBFS (esp 6.75 dB +-1), hold 20 ms +-3 ms,
    //    pendiente 0.054 dB/ms +-20% (tau=120 ms). Registro de -3 dBFS sin criterio.
    {
        auto runJumpscare = [&](float stepDb, bool checkLimits) {
            ChainSettings js = base; js.jumpscare = 100.0f;
            Chain c(rate, 1, js);
            const float lo = dbToGain(-40.0f), hi = dbToGain(stepDb), rec = dbToGain(-35.0f);
            for (unsigned i = 0; i < 2400; ++i) {
                const float x = sine(i, 1000, lo);
                float y = 0.0f; c.process(&x, &y, 1);
            }
            float outPower = 0.0f, inPower = 0.0f;
            unsigned attackFrames = 0;
            for (unsigned i = 0; i < 4800; ++i) {
                const float x = sine(i, 1000, hi);
                float y = 0.0f; c.process(&x, &y, 1);
                if (attackFrames == 0 && std::abs(x) > hi * 0.8f && std::abs(y) < std::abs(x) * 0.7f) attackFrames = i;
                if (i >= 2400) { inPower += x * x; outPower += y * y; }
            }
            const double steadyGrDb = changeDb(outPower, inPower);
            const double initRedDb = -steadyGrDb;
            unsigned holdMs = 0, totalRecMs = 0;
            std::vector<double> redHistory;
            for (unsigned ms = 0; ms < 350; ++ms) {
                double inP = 0, outP = 0;
                for (unsigned i = 0; i < 48; ++i) {
                    const float x = sine(ms * 48 + i, 1000, rec);
                    float y = 0.0f; c.process(&x, &y, 1);
                    inP += x * x; outP += y * y;
                }
                const double redDb = -changeDb(outP, inP);
                redHistory.push_back(redDb);
                if (holdMs == 0 && ms > 2 && redDb < initRedDb - 0.15) holdMs = ms;
                if (redDb > 0.5) totalRecMs = ms + 1;
            }
            double slopeDbMs = 0.0;
            if (holdMs > 0 && holdMs + 40 < redHistory.size()) {
                slopeDbMs = (redHistory[holdMs + 5] - redHistory[holdMs + 35]) / 30.0;
            }
            const double attackMs = attackFrames * 1000.0 / rate;
            MESSAGE("M1.2 (6) jumpscare step=", stepDb, " dBFS: attack=", attackMs, " ms, steadyGR=", steadyGrDb,
                    " dB, hold=", holdMs, " ms, slope=", slopeDbMs, " dB/ms, totalRec(<0.5dB)=", totalRecMs, " ms");
            if (checkLimits) {
                CHECK(initRedDb >= 5.75);
                CHECK(initRedDb <= 7.75);
                CHECK(holdMs >= 17);
                CHECK(holdMs <= 23);
                CHECK(slopeDbMs >= 0.0432);
                CHECK(slopeDbMs <= 0.0648);
            }
        };
        runJumpscare(-9.0f, true);
        runJumpscare(-3.0f, false);
    }

    // 7. Pasos protegidos: -30 dBFS con jumpscare=100 -> cambio <= 0.2 dB
    {
        ChainSettings js = base; js.jumpscare = 100.0f;
        Chain c(rate, 1, js);
        const double db = measureToneDb(c, 2500.0, rate, dbToGain(-30.0f));
        MESSAGE("M1.2 (7) steps -30 dBFS jumpscare=100 = ", db, " dB");
        CHECK(std::abs(db) <= 0.2);
    }

    // 8. Latencia: retardo de un impulso igual con y sin M1.2
    {
        ChainSettings sOn = base; sOn.limiter = true; sOn.gunshots = 100.0f; sOn.jumpscare = 100.0f;
        ChainSettings sOff = base; sOff.limiter = true;
        Chain cOn(rate, 1, sOn), cOff(rate, 1, sOff);
        unsigned peakOn = 0, peakOff = 0;
        float maxOn = 0, maxOff = 0;
        for (unsigned i = 0; i < 512; ++i) {
            const float x = (i == 0) ? 0.5f : 0.0f;
            float yOn = 0, yOff = 0;
            cOn.process(&x, &yOn, 1);
            cOff.process(&x, &yOff, 1);
            if (std::abs(yOn) > maxOn) { maxOn = std::abs(yOn); peakOn = i; }
            if (std::abs(yOff) > maxOff) { maxOff = std::abs(yOff); peakOff = i; }
        }
        MESSAGE("M1.2 (8) impulse delay: off=", peakOff, " on=", peakOn);
        CHECK(peakOn == peakOff);
    }

    // 9. Asignaciones en 0 y sin clics (0 -> 100 -> 0)
    {
        Chain c(rate, 2, base);
        std::array<float, 256> in{}, out{};
        for (std::size_t i = 0; i < 128; ++i) { in[2 * i] = sine(i, 1000, 0.2f); in[2 * i + 1] = in[2 * i]; }
        beginAllocationCount();
        for (int b = 0; b < 40; ++b) {
            c.setGunshots(b % 2 == 0 ? 100.0f : 0.0f);
            c.setJumpscare(b % 2 == 0 ? 100.0f : 0.0f);
            c.process(in.data(), out.data(), 128);
        }
        const unsigned allocs = endAllocationCount();
        MESSAGE("M1.2 (9) allocs = ", allocs);
        CHECK(allocs == 0);
    }

    // 10. Interaccion footsteps=100 + gunshots=100
    {
        ChainSettings s0 = base; s0.footsteps = 100.0f; s0.gunshots = 0.0f;
        ChainSettings s1 = base; s1.footsteps = 100.0f; s1.gunshots = 100.0f;
        Chain c0(rate, 1, s0), c1(rate, 1, s1);
        double p0 = 0, p1 = 0;
        for (unsigned i = 0; i < 24000; ++i) {
            const float x = sine(i, 2500, dbToGain(-30.0f)) + ((i >= 8000 && i < 10000) ? sine(i, 6000, dbToGain(-6.0f)) : 0.0f);
            float y0 = 0, y1 = 0;
            c0.process(&x, &y0, 1);
            c1.process(&x, &y1, 1);
            if (i >= 18000) { p0 += y0 * y0; p1 += y1 * y1; }
        }
        const double diffDb = changeDb(p1, p0);
        MESSAGE("M1.2 (10) footsteps interaction diff = ", diffDb, " dB");
        CHECK(std::abs(diffDb) <= 0.5);
    }
}

TEST_CASE("M1.2: THD (11)") {
    constexpr double rate = 48000.0;
    ChainSettings base;
    base.kind = ChainKind::game;
    base.limiter = false;
    base.footsteps = 0.0f;
    base.bass = 0.0f;
    base.clarity = 0.0f;
    base.gunshots = 0.0f;
    base.jumpscare = 0.0f;
    // 11. THD: 50 Hz -3 dBFS, 30 Hz -3 dBFS (THD <= 1%) y 50 Hz +2 dBFS (limitador activo)
    {
        auto measureThdPct = [&](Chain& ch, double hz, float ampDb) -> double {
            const std::size_t warm = 24000, n = 48000;
            double re = 0, im = 0, total = 0;
            const float amp = dbToGain(ampDb);
            for (std::size_t i = 0; i < warm + n; ++i) {
                const float x = static_cast<float>(amp * std::sin(2.0 * std::numbers::pi * hz * i / rate));
                float y = 0;
                ch.process(&x, &y, 1);
                if (i >= warm) {
                    const double ph = 2.0 * std::numbers::pi * hz * (i - warm) / rate;
                    re += y * std::cos(ph);
                    im -= y * std::sin(ph);
                    total += static_cast<double>(y) * y;
                }
            }
            const double fund = 2.0 * (re * re + im * im) / (static_cast<double>(n) * n);
            const double tot = total / static_cast<double>(n);
            const double harm = std::max(0.0, tot - fund);
            return 100.0 * std::sqrt(harm / std::max(fund, 1e-12));
        };
        ChainSettings sLim = base; sLim.limiter = true;
        ChainSettings sJmp = base; sJmp.limiter = true; sJmp.jumpscare = 100.0f;

        auto cLim50 = std::make_unique<Chain>(rate, 1, sLim);
        auto cJmp50 = std::make_unique<Chain>(rate, 1, sJmp);
        const double thdLim50 = measureThdPct(*cLim50, 50.0, -3.0f);
        const double thdJmp50 = measureThdPct(*cJmp50, 50.0, -3.0f);
        MESSAGE("M1.2 (11a) THD 50 Hz -3 dBFS: limiter=", thdLim50, "%, jumpscare+limiter=", thdJmp50, "%");
        CHECK(thdJmp50 <= thdLim50 + 1.0);

        auto cJmp30 = std::make_unique<Chain>(rate, 1, sJmp);
        const double thdJmp30 = measureThdPct(*cJmp30, 30.0, -3.0f);
        MESSAGE("M1.2 (11b) THD 30 Hz -3 dBFS: jumpscare+limiter=", thdJmp30, "%");
        CHECK(thdJmp30 <= 1.0);

        auto cLim50p2 = std::make_unique<Chain>(rate, 1, sLim);
        auto cJmp50p2 = std::make_unique<Chain>(rate, 1, sJmp);
        const double thdLim50p2 = measureThdPct(*cLim50p2, 50.0, 2.0f);
        const double thdJmp50p2 = measureThdPct(*cJmp50p2, 50.0, 2.0f);
        MESSAGE("M1.2 (11c) THD 50 Hz +2 dBFS: limiter=", thdLim50p2, "%, jumpscare+limiter=", thdJmp50p2, "%");
        CHECK(thdJmp50p2 <= thdLim50p2 + 1.0);
    }
}
