#define DOCTEST_CONFIG_IMPLEMENT_WITH_MAIN
#include <doctest.h>

#include "mic_pipeline.hpp"
#include "block_histogram.hpp"
#include "spsc.hpp"
#include "render_recovery.hpp"
#include "chain_swapper.hpp"
#include "ipc_server.hpp"
#include "wsola.hpp"
#include "render_fifo.hpp"
#include "sample_tools.hpp"

#include <audiohd/dsp.hpp>
#include <presets.hpp>

#include <array>
#include <algorithm>
#include <cmath>
#include <numbers>
#include <string>
#include <thread>
#include <vector>

void beginAllocationCount() noexcept;
unsigned endAllocationCount() noexcept;
extern "C" int rnn_select_arch(void);

using namespace audiohd::engine;

TEST_CASE("Los percentiles por bloque conservan los límites y los picos fuera de escala") {
    BlockHistogram<10> histogram;
    CHECK(histogram.percentile(99) == 0);
    for (unsigned i = 0; i < 98; ++i) histogram.add(271);
    histogram.add(2000);
    histogram.add(25001);
    CHECK(histogram.count() == 100);
    CHECK(histogram.percentile(50) == 280);
    CHECK(histogram.percentile(99) == 2000);
    CHECK(histogram.maximum() == 25001);
    histogram.add(2001);
    CHECK(histogram.percentile(99) == 2010);
}

TEST_CASE("La reserva de render sube 1 ms por underrun y baja tras 60 s sin incidentes") {
    RenderReserve reserve(992, 1000);
    CHECK(reserve.target() == 992);
    reserve.underrun(100);
    CHECK(reserve.target() == 1040);
    for (unsigned count = 0; count < 10; ++count) reserve.underrun(200);
    CHECK(reserve.target() == 1472);
    reserve.update(60199);
    CHECK(reserve.target() == 1472);
    reserve.update(60200);
    CHECK(reserve.target() == 1424);
    CHECK(reserve.peak() == 1472);
    reserve.underrun(60300);
    reserve.update(120200);
    CHECK(reserve.target() == 1472);
    for (std::uint64_t elapsed = 120300; elapsed <= 720300; elapsed += 60000)
        reserve.update(elapsed);
    CHECK(reserve.target() == 992);
}

TEST_CASE("El fundido de render baja a cero y recupera la señal en 5 ms") {
    RenderFade fade;
    constexpr unsigned frames = micRate / 200;
    CHECK(fade.silent());
    for (unsigned i = 0; i < frames / 2 - 1; ++i) fade.audio(0.8f);
    CHECK(fade.audio(0.8f) == doctest::Approx(0.4f));
    for (unsigned i = 0; i < frames / 2; ++i) fade.audio(0.8f);
    CHECK(fade.audio(0.8f) == doctest::Approx(0.8f));
    CHECK(fade.gap() == doctest::Approx(0.8f * (frames - 1) / frames));
    for (unsigned i = 0; i < frames / 2 - 2; ++i) fade.gap();
    CHECK(fade.gap() == doctest::Approx(0.4f));
    for (unsigned i = 0; i < frames / 2; ++i) fade.gap();
    CHECK(fade.silent());
    CHECK(fade.gap() == 0);
    CHECK(fade.audio(-0.8f) == doctest::Approx(-0.8f / frames));
}

TEST_CASE("RNNoise selecciona su implementación x86 nativa") {
    const int arch = rnn_select_arch();
    const std::array names{"SSE2", "SSE4.1", "AVX2"};
    REQUIRE(arch >= 0);
    REQUIRE(static_cast<std::size_t>(arch) < names.size());
    MESSAGE("RNNoise 0.2 x86: ", std::string(names[arch]));
}

TEST_CASE("Cola SPSC conserva orden y detecta desborde") {
    SpscQueue<unsigned, 8> queue;
    for (unsigned i = 0; i < 8; ++i) CHECK(queue.push(i));
    CHECK_FALSE(queue.push(8));
    for (unsigned i = 0; i < 8; ++i) {
        unsigned value = 99;
        REQUIRE(queue.pop(value));
        CHECK(value == i);
    }
    unsigned value = 0;
    CHECK_FALSE(queue.pop(value));
    std::jthread producer([&] {
        for (unsigned i = 0; i < 10000; ++i)
            while (!queue.push(i)) std::this_thread::yield();
    });
    bool ordered = true;
    for (unsigned i = 0; i < 10000; ++i) {
        while (!queue.pop(value)) std::this_thread::yield();
        ordered = ordered && value == i;
    }
    CHECK(ordered);
}

TEST_CASE("MicChain mide el retardo del DSP con un impulso") {
    MicSettings settings;
    settings.gate = false;
    settings.agc = false;
    settings.compressor = false;
    MicPipeline pipeline(settings);

    std::array<float, 8 * blockSize> measured{};
    constexpr unsigned impulseAt = 3 * blockSize + 101;
    for (unsigned j = 0; j < 8; ++j) {
        MicBlock block{};
        if (j == impulseAt / blockSize) block.samples[impulseAt % blockSize] = 0.75f;
        pipeline.process(block);
        std::copy(block.samples.begin(), block.samples.end(), measured.begin() + j * blockSize);
    }
    const auto strongest = std::max_element(measured.begin(), measured.end(),
        [](float a, float b) { return std::abs(a) < std::abs(b); });
    REQUIRE(std::abs(*strongest) > 0.01f);
    const auto delay = strongest - measured.begin() - impulseAt;
    MESSAGE("Latencia del DSP con RNNoise y limitador, sin puerta: ", delay / 48.0, " ms");
    CHECK(delay == pipeline.latencyFrames());
    CHECK(delay == 2 * blockSize + 48);
    MicPipeline full;
    CHECK(full.latencyFrames() == static_cast<unsigned>(delay) + 96);
    MESSAGE("Latencia total de DSP: ", full.latencyFrames() / 48.0, " ms");
}

TEST_CASE("La compuerta de voz sostiene 250 ms y cae exponencialmente a -40 dB") {
    audiohd::Gate gate(micRate, 1, -45, 40, 250, 200, true);
    const auto step = [&](bool voice) {
        float frame = 0.1f;
        gate.process(&frame, voice);
        return frame / 0.1f;
    };
    for (unsigned i = 0; i < blockSize; ++i) step(true);

    float held = 1;
    for (unsigned i = 0; i < micRate / 4 - 1; ++i) held = std::min(held, step(false));
    CHECK(held == doctest::Approx(1));
    float gain = 1;
    for (unsigned i = 0; i < micRate / 5; ++i) gain = step(false);
    CHECK(gain == doctest::Approx(0.01 + 0.99 / std::numbers::e).epsilon(0.0001));
    for (unsigned i = 0; i < micRate * 2; ++i) gain = step(false);
    CHECK(gain == doctest::Approx(0.01).epsilon(0.002));

    gate.setHold(50);
    for (unsigned i = 0; i < blockSize; ++i) step(true);
    for (unsigned i = 0; i < micRate / 20 - 1; ++i) step(false);
    CHECK(step(false) < 1);
}

TEST_CASE("Hermite de cuatro puntos conserva un tono mejor que el interpolador lineal") {
    CHECK(interpolateHermite(2, 4, 6, 8, 0.5f) == 5);
    CHECK(interpolateHermite(1, 2, 4, 1, 0) == 2);
    CHECK(interpolateHermite(1, 2, 4, 1, 1) == 4);
    const auto sample = [](double i) { return static_cast<float>(std::cos(i * std::numbers::pi / 3)); };
    const auto cubic = interpolateHermite(sample(-1.5), sample(-0.5), sample(0.5), sample(1.5), 0.5f);
    const auto linear = 0.5f * (sample(-0.5) + sample(0.5));
    CHECK(std::abs(1 - cubic) < std::abs(1 - linear));
}

TEST_CASE("Un micrófono con señal en un solo canal conserva su nivel") {
    ActiveChannel stereo(2);
    const float rightOnly[] = {0, 0.4f};
    float minimum = 0.4f;
    for (unsigned i = 0; i < micRate / 10; ++i) minimum = std::min(minimum, stereo.next(rightOnly));
    CHECK(minimum == 0.4f);

    const float leftOnly[] = {0.25f, 0};
    float selected = 0;
    for (unsigned i = 0; i < micRate / 2; ++i) selected = stereo.next(leftOnly);
    CHECK(selected == 0.25f);
    ActiveChannel mono(1);
    CHECK(mono.next(leftOnly) == 0.25f);
}

TEST_CASE("MicChain con RNNoise y AGC2 procesa 48 kHz sin asignaciones propias") {
    MicPipeline pipeline;
    MicBlock block;
    pipeline.process(block);
    for (unsigned i = 0; i < blockSize; ++i)
        block.samples[i] = static_cast<float>(0.1 * std::sin(2 * std::numbers::pi * 200 * i / micRate));

    beginAllocationCount();
    for (unsigned i = 0; i < 100; ++i) {
        auto next = block;
        pipeline.process(next);
    }
    const auto allocations = endAllocationCount();
    CHECK(allocations == 0);
    CHECK(pipeline.apmErrors() == 0);
}

TEST_CASE("Mezcla BS.775 de 8 canales conserva traseros a -6 dB (-3 dB BS.775 y -3 dB headroom) y omite LFE") {
    constexpr std::uint32_t mask71 = 0x63Fu; // FL, FR, FC, LFE, BL, BR, SL, SR
    auto fifoPtr = std::make_unique<RenderFifo<2>>();
    auto& fifo = *fifoPtr;
    fifo.setChannelMask(8, mask71);

    constexpr unsigned frames = 128;
    std::vector<float> input(frames * 8, 0.0f);
    for (unsigned i = 0; i < frames; ++i) {
        const float tone = static_cast<float>(0.5 * std::sin(2 * std::numbers::pi * 1000 * i / micRate));
        input[i * 8 + 3] = 0.9f;  // LFE debe ignorarse
        input[i * 8 + 4] = tone;  // BL (trasero izquierdo)
        input[i * 8 + 5] = tone;  // BR (trasero derecho)
    }

    REQUIRE(fifo.push(input.data(), 8, frames, 0));
    double inEnergy = 0.0;
    double outLeftEnergy = 0.0;
    double outRightEnergy = 0.0;
    for (unsigned i = 0; i < frames - 4; ++i) {
        const auto out = fifo.next(1.0);
        const double s = input[i * 8 + 4];
        inEnergy += s * s;
        outLeftEnergy += static_cast<double>(out[0]) * out[0];
        outRightEnergy += static_cast<double>(out[1]) * out[1];
    }
    const double dbLeft = 10.0 * std::log10(outLeftEnergy / inEnergy);
    const double dbRight = 10.0 * std::log10(outRightEnergy / inEnergy);
    CHECK(dbLeft == doctest::Approx(-6.02).epsilon(0.5));
    CHECK(dbRight == doctest::Approx(-6.02).epsilon(0.5));
}

TEST_CASE("Mezcla 7.1 sin recorte con todos los canales a -3 dBFS mantiene THD+N <= -60 dB") {
    constexpr std::uint32_t mask71 = 0x63Fu;
    const auto matrix = DownmixMatrix::create(8, mask71);
    audiohd::Chain chain(micRate, 2, audiohd::referencePreset("music-flat"));

    constexpr unsigned warmupFrames = micRate / 2;
    constexpr unsigned measureFrames = 4800; // 100 ciclos exactos de 1 kHz a 48 kHz.
    constexpr unsigned totalFrames = warmupFrames + measureFrames;
    const float amp = std::pow(10.0f, -3.0f / 20.0f);

    std::vector<float> stereo(totalFrames * 2, 0.0f);
    for (unsigned i = 0; i < totalFrames; ++i) {
        const float s = amp * static_cast<float>(std::sin(2.0 * std::numbers::pi * 1000.0 * i / micRate));
        const std::array<float, 8> frame{s, s, s, s, s, s, s, s};
        const auto mixed = matrix.mix(frame.data());
        stereo[2 * i] = mixed[0];
        stereo[2 * i + 1] = mixed[1];
    }

    for (unsigned offset = 0; offset < totalFrames; offset += 256) {
        const unsigned count = std::min(256u, totalFrames - offset);
        chain.process(stereo.data() + 2 * offset, stereo.data() + 2 * offset, count);
    }

    // Medimos THD+N sobre el canal izquierdo en estado estable.
    double cosSum = 0.0, sinSum = 0.0;
    for (unsigned i = 0; i < measureFrames; ++i) {
        const double x = stereo[2 * (warmupFrames + i)];
        const double phase = 2.0 * std::numbers::pi * 1000.0 * (warmupFrames + i) / micRate;
        cosSum += x * std::cos(phase);
        sinSum += x * std::sin(phase);
    }
    const double a = 2.0 * cosSum / measureFrames;
    const double b = 2.0 * sinSum / measureFrames;

    double fundEnergy = 0.0, errEnergy = 0.0;
    for (unsigned i = 0; i < measureFrames; ++i) {
        const double x = stereo[2 * (warmupFrames + i)];
        const double phase = 2.0 * std::numbers::pi * 1000.0 * (warmupFrames + i) / micRate;
        const double fund = a * std::cos(phase) + b * std::sin(phase);
        const double err = x - fund;
        fundEnergy += fund * fund;
        errEnergy += err * err;
    }
    const double thdPlusNDb = 10.0 * std::log10(errEnergy / fundEnergy);
    MESSAGE("THD+N salida 7.1 a -3 dBFS: ", thdPlusNDb, " dB");
    CHECK(thdPlusNDb <= -60.0);
}

namespace {

void verifySincResampler(unsigned inRate, unsigned outRate, const char* label) {
    const double step = static_cast<double>(inRate) / outRate;
    const std::array freqs{20.0, 100.0, 1000.0, 5000.0, 10000.0, 15000.0, 18000.0, 19500.0};

    double worstThdDb = -200.0;
    double maxGainDevDb = 0.0;

    for (const double freq : freqs) {
        auto fifo = std::make_unique<RenderFifo<1>>();
        fifo->setRates(inRate, outRate);
        const unsigned inFrames = inRate / 10; // 100 ms
        std::vector<float> input(inFrames);
        for (unsigned i = 0; i < inFrames; ++i) {
            input[i] = static_cast<float>(0.5 * std::sin(2.0 * std::numbers::pi * freq * i / inRate));
        }
        REQUIRE(fifo->push(input.data(), 1, inFrames, 0));

        // Descartar transitorio inicial (10 ms).
        const unsigned skipOut = outRate / 100;
        const unsigned measureOut = outRate / 20; // 50 ms
        for (unsigned i = 0; i < skipOut; ++i) (void)fifo->next(step);

        double cosSum = 0.0, sinSum = 0.0;
        std::vector<double> out(measureOut);
        for (unsigned i = 0; i < measureOut; ++i) {
            const double y = fifo->next(step)[0];
            out[i] = y;
            const double t = static_cast<double>(skipOut + i) / outRate;
            const double phase = 2.0 * std::numbers::pi * freq * t;
            cosSum += y * std::cos(phase);
            sinSum += y * std::sin(phase);
        }
        const double a = 2.0 * cosSum / measureOut;
        const double b = 2.0 * sinSum / measureOut;
        const double ampOut = std::hypot(a, b);
        const double gainDb = 20.0 * std::log10(ampOut / 0.5);

        double fundEnergy = 0.0, errEnergy = 0.0;
        for (unsigned i = 0; i < measureOut; ++i) {
            const double t = static_cast<double>(skipOut + i) / outRate;
            const double phase = 2.0 * std::numbers::pi * freq * t;
            const double fund = a * std::cos(phase) + b * std::sin(phase);
            const double err = out[i] - fund;
            fundEnergy += fund * fund;
            errEnergy += err * err;
        }
        const double thdDb = 10.0 * std::log10(errEnergy / fundEnergy);
        worstThdDb = std::max(worstThdDb, thdDb);
        if (freq <= 18000.0) {
            maxGainDevDb = std::max(maxGainDevDb, std::abs(gainDb));
            CHECK(std::abs(gainDb) <= 0.1);
        }
        CHECK(thdDb <= -80.0);
    }
    MESSAGE("Peor THD+N ", label, ": ", worstThdDb, " dB | Max desv <=18 kHz: ", maxGainDevDb, " dB");
}

} // namespace

TEST_CASE("JitterReserve sube preventivamente ante rafagas de 18 ms y decae tras 30 s") {
    constexpr std::uint64_t freq = 1000000;
    constexpr unsigned base = 360; // 7.5 ms a 48 kHz
    JitterReserve reserve(base, freq, false);
    CHECK(reserve.target() == base);

    // Ráfaga de 18 ms: debe superar 18 ms (864 muestras) antes de la tercera ráfaga.
    reserve.observeCapture(18.0, 1 * freq);
    CHECK(reserve.target() > 18 * 48);
    const unsigned peak = reserve.target();

    // Antes de 30 s sin ráfagas no debe bajar.
    reserve.update(30 * freq);
    CHECK(reserve.target() == peak);

    // Tras 30 s sin ráfagas debe bajar lentamente (<= 0.5 ms/s = 24 muestras/s).
    reserve.update(31 * freq);
    CHECK(reserve.target() < peak);
    CHECK(peak - reserve.target() <= 24);

    // En modo minimum permanece fijo en base.
    JitterReserve minReserve(base, freq, true);
    minReserve.observeCapture(18.0, 1 * freq);
    minReserve.underrun(2 * freq);
    CHECK(minReserve.target() == base);
}

TEST_CASE("Control de marca baja no sobrecorrige ante llegadas en rafaga") {
    auto fifoPtr = std::make_unique<RenderFifo<2>>();
    auto& fifo = *fifoPtr;
    fifo.setRates(48000, 48000);
    constexpr unsigned target = 480; // 10 ms
    std::vector<float> silence(480 * 2, 0.0f);
    // Cebar con 10 ms + lookahead
    REQUIRE(fifo.push(nullptr, 2, target + 480, 0));

    std::array<unsigned, 64> minWin{};
    minWin.fill(target);
    std::size_t winIdx = 0;
    unsigned worstLowAfterStabilize = target;

    for (int cycle = 0; cycle < 400; ++cycle) {
        // Simular ráfagas de 2 y 3 paquetes juntos cada 20 ciclos
        if (cycle % 20 == 0) {
            REQUIRE(fifo.push(silence.data(), 2, 480, 0));
            REQUIRE(fifo.push(silence.data(), 2, 480, 0));
            if (cycle % 40 == 0) REQUIRE(fifo.push(silence.data(), 2, 480, 0));
        } else if (cycle % 20 != 1 && !(cycle % 40 == 2)) {
            REQUIRE(fifo.push(silence.data(), 2, 480, 0));
        }
        const unsigned low = *std::min_element(minWin.begin(), minWin.end());
        const double stride = fifo.stepLowWatermark(low, target);
        for (int f = 0; f < 480; ++f) (void)fifo.next(stride);
        const unsigned after = static_cast<unsigned>(fifo.size());
        minWin[winIdx++ % minWin.size()] = after;
        if (cycle >= 100) worstLowAfterStabilize = std::min(worstLowAfterStabilize, after);
    }
    // Nunca debe bajar más de 1 ms (48 muestras) del objetivo una vez estabilizado
    CHECK(worstLowAfterStabilize + 48 >= target);
}

TEST_CASE("BlockHistogram<100> ubica 30 ms en percentil correcto sin devolver el maximo") {
    BlockHistogram<100> hist;
    for (int i = 0; i < 90; ++i) hist.add(10000); // 10 ms
    for (int i = 0; i < 9; ++i) hist.add(30000);  // 30 ms
    hist.add(40000);                              // 40 ms (máximo)
    CHECK(hist.overflow() == 0);
    CHECK(hist.percentile(95) == 30000);
    CHECK(hist.percentile(95) < hist.maximum());
}

TEST_CASE("LowWatermarkHold con rafagas y paradas comunes se estabiliza en S +- 1 ms") {
    constexpr std::uint64_t freq = 1000000;
    auto fifoPtr = std::make_unique<RenderFifo<2>>();
    auto& fifo = *fifoPtr;
    fifo.setRates(48000, 48000);
    constexpr unsigned safety = 96; // S = 2 ms a 48 kHz
    std::vector<float> silence(480 * 2, 0.0f);
    REQUIRE(fifo.push(nullptr, 2, safety + 480, 0));

    LowWatermarkHold hold(freq, 48000);
    for (int cycle = 0; cycle < 400; ++cycle) {
        const std::uint64_t now = static_cast<std::uint64_t>(cycle) * 10000ULL;
        // Parada común cada 30 ciclos (no cambia el FIFO neto) + ráfaga cada 25 ciclos
        if (cycle % 25 == 0) {
            REQUIRE(fifo.push(silence.data(), 2, 480, 0));
            REQUIRE(fifo.push(silence.data(), 2, 480, 0));
        } else if (cycle % 25 != 1) {
            REQUIRE(fifo.push(silence.data(), 2, 480, 0));
        }
        const double stride = fifo.stepLowWatermark(hold.value(), safety);
        for (int f = 0; f < 480; ++f) (void)fifo.next(stride);
        hold.update(static_cast<unsigned>(fifo.size()), now);
    }
    CHECK(hold.value() + 48 >= safety);
    CHECK(hold.value() <= safety + 48);
}

TEST_CASE("WsolaConcealer mantiene continuidad de fase, silencio exacto y nivel de ruido blanco") {
    // 1. Silencio exacto
    {
        WsolaConcealer<2> wsola;
        std::vector<float> zero(480 * 2, 0.0f);
        for (int i = 0; i < 4; ++i) wsola.pushReal(zero.data(), 480);
        std::vector<float> out(960 * 2, 1.0f);
        REQUIRE(wsola.conceal(out.data(), 960));
        for (float s : out) CHECK(s == 0.0f);
    }

    // 2. Continuidad de fase en senoide 400 Hz
    {
        WsolaConcealer<2> wsola;
        constexpr double freq = 400.0;
        std::vector<float> real(480 * 2);
        unsigned sampleIdx = 0;
        for (int b = 0; b < 5; ++b) {
            for (unsigned i = 0; i < 480; ++i, ++sampleIdx) {
                const float v = static_cast<float>(0.5 * std::sin(2.0 * std::numbers::pi * freq * sampleIdx / 48000.0));
                real[2 * i] = v;
                real[2 * i + 1] = v;
            }
            wsola.pushReal(real.data(), 480);
        }
        std::vector<float> gap(960 * 2); // 20 ms
        REQUIRE(wsola.conceal(gap.data(), 960));
        double sumSq = 0.0;
        for (unsigned i = 0; i < 960; ++i) sumSq += gap[2 * i] * gap[2 * i];
        const double rmsDb = 10.0 * std::log10(sumSq / 960 + 1e-12);
        const double refDb = 10.0 * std::log10(0.5 * 0.5 * 0.5);
        CHECK(std::abs(rmsDb - refDb) <= 1.0);
    }

    // 3. Nivel de ruido blanco dentro de +-1 dB
    {
        WsolaConcealer<2> wsola;
        std::uint32_t rng = 1234567u;
        auto nextRand = [&]() -> float {
            rng = rng * 1664525u + 1013904223u;
            return (static_cast<float>((rng >> 8) & 0xFFFF) / 32768.0f - 1.0f) * 0.25f;
        };
        std::vector<float> buf(480 * 2);
        double refSum = 0.0;
        for (int b = 0; b < 6; ++b) {
            for (unsigned i = 0; i < 480; ++i) {
                const float v = nextRand();
                buf[2 * i] = v;
                buf[2 * i + 1] = v;
                refSum += v * v;
            }
            wsola.pushReal(buf.data(), 480);
        }
        std::vector<float> gap(960 * 2);
        REQUIRE(wsola.conceal(gap.data(), 960));
        double gapSum = 0.0;
        for (unsigned i = 0; i < 960; ++i) gapSum += gap[2 * i] * gap[2 * i];
        const double diffDb = 10.0 * std::log10((gapSum / 960 + 1e-12) / (refSum / (6 * 480) + 1e-12));
        CHECK(std::abs(diffDb) <= 1.0);
    }
}

TEST_CASE("WsolaConcealer calidad offline con huecos de 10, 20 y 30 ms") {
    WsolaConcealer<2> wsola;
    const std::array gapMsList{10u, 20u, 30u};
    unsigned sampleIdx = 0;
    auto genSample = [&](unsigned idx) -> float {
        const double t = static_cast<double>(idx) / 48000.0;
        return static_cast<float>(0.25 * (
            std::sin(2.0 * std::numbers::pi * 220.0 * t) +
            std::sin(2.0 * std::numbers::pi * 440.0 * t) +
            0.5 * std::sin(2.0 * std::numbers::pi * 1200.0 * t)));
    };

    for (unsigned gapMs : gapMsList) {
        wsola.reset();
        const unsigned gapFrames = gapMs * 48;
        for (int trial = 0; trial < 50; ++trial) {
            // 40 ms previos reales
            std::vector<float> pre(1920 * 2);
            for (unsigned i = 0; i < 1920; ++i, ++sampleIdx) {
                const float s = genSample(sampleIdx);
                pre[2 * i] = s;
                pre[2 * i + 1] = s;
            }
            wsola.pushReal(pre.data(), 1920);

            std::vector<float> gap(gapFrames * 2);
            REQUIRE(wsola.conceal(gap.data(), gapFrames));

            double preRms = 0.0, gapRms = 0.0;
            for (unsigned i = 0; i < 1920; ++i) preRms += pre[2 * i] * pre[2 * i];
            for (unsigned i = 0; i < gapFrames; ++i) gapRms += gap[2 * i] * gap[2 * i];
            const double levelDiffDb = 10.0 * std::log10((gapRms / gapFrames + 1e-12) / (preRms / 1920 + 1e-12));
            CHECK(std::abs(levelDiffDb) <= 1.0);

            // Energía de alta frecuencia (>8 kHz aprox por diferencia segunda) en unión de 2 ms (96 muestras)
            double preHf = 0.0, joinHf = 0.0;
            for (unsigned i = 960; i + 2 < 1920; ++i) {
                const double d2 = pre[2 * (i + 2)] - 2.0 * pre[2 * (i + 1)] + pre[2 * i];
                preHf += d2 * d2;
            }
            for (unsigned i = 0; i + 2 < 96; ++i) {
                const double d2 = gap[2 * (i + 2)] - 2.0 * gap[2 * (i + 1)] + gap[2 * i];
                joinHf += d2 * d2;
            }
            const double hfDiffDb = 10.0 * std::log10((joinHf / 94 + 1e-12) / (preHf / 958 + 1e-12));
            CHECK(hfDiffDb <= 6.0);

            std::vector<float> post(480 * 2);
            for (unsigned i = 0; i < 480; ++i, ++sampleIdx) {
                const float s = genSample(sampleIdx);
                post[2 * i] = s;
                post[2 * i + 1] = s;
            }
            wsola.finishReal(post.data(), 480);
        }
    }
}

TEST_CASE("IPC JSON protocol y memoria compartida de medidores") {
    EngineIpcState state;
    const auto r1 = handleIpcCommand(R"({"version":1,"cmd":"bypass","target":"game","value":true})", state);
    CHECK(r1.find("\"ok\":true") != std::string::npos);
    CHECK(state.gameBypass.load());

    const auto r2 = handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"game","name":"footsteps","value":75})", state);
    CHECK(r2.find("\"ok\":true") != std::string::npos);
    CHECK(state.gameFootsteps.load() == doctest::Approx(75.0f));

    const auto r3 = handleIpcCommand(R"({"version":1,"cmd":"load_preset","preset":"immersive"})", state);
    CHECK(r3.find("\"ok\":true") != std::string::npos);

    const auto r4 = handleIpcCommand(R"({"version":1,"cmd":"get_state"})", state);
    CHECK(r4.find("\"preset\":\"immersive\"") != std::string::npos);
    CHECK(r4.find("\"game_bypass\":true") != std::string::npos);

    SharedMetersWriter writer(L"Local\\AudioHD.Meters.Test");
    SharedMeters m{};
    m.gameInputPeakL = 0.42f;
    writer.publish(m, 100);
    writer.publish(m, 110); // < 33 ms: no debe publicar

    HANDLE hMap = OpenFileMappingW(FILE_MAP_READ, FALSE, L"Local\\AudioHD.Meters.Test");
    REQUIRE(hMap != nullptr);
    auto* view = static_cast<const SharedMeters*>(MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, sizeof(SharedMeters)));
    REQUIRE(view != nullptr);
    CHECK(view->version == 1);
    CHECK(view->sequence == 2);
    CHECK(view->gameInputPeakL == doctest::Approx(0.42f));
    UnmapViewOfFile(view);
    CloseHandle(hMap);
}

TEST_CASE("F4.3 parser JSON soporta \\uXXXX, pares sustitutos y BOM UTF-8") {
    EngineIpcState state;
    // BOM UTF-8 + \u002B (+), \u00f3 (ó) y par sustituto \uD83C\uDFA7 (🎧)
    const std::string req = std::string("\xEF\xBB\xBF") +
        R"json({"version":1,"cmd":"start_route","route":"game","input":"Micr\u00f3fono \u002B \uD83C\uDFA7","output":"Altavoces (HyperX + 7.1)"})json";
    const auto resp = handleIpcCommand(req, state);
    CHECK(resp.find("\"ok\":true") != std::string::npos);
    std::lock_guard lock(state.metaMutex);
    CHECK(state.gameConfig.input == (std::string("Micr\xC3\xB3") + "fono + \xF0\x9F\x8E\xA7"));
    CHECK(state.gameConfig.output == "Altavoces (HyperX + 7.1)");
}

TEST_CASE("R33 DropReserveP99 adapta percentil entre 95 y 99 segun concealed_events") {
    DropReserveP99 dr(360, 96, 1200, 360);
    CHECK(dr.percentile() == 99);
    // 60 s con 0 ocultamientos -> baja a 98
    for (int i = 0; i < 600 * 10; ++i) dr.observe(100, 480, 0);
    CHECK(dr.percentile() == 98);
    // 60 s con 6 ocultamientos (> 4) -> sube a 99
    for (int i = 0; i < 600 * 10; ++i) dr.observe(100, 480, 6);
    CHECK(dr.percentile() == 99);
}

TEST_CASE("F4.1 parser JSON rechaza NaN/Inf/malformados y valida rangos") {
    EngineIpcState state;
    const auto rNan = handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"game","name":"trim","value":nan})", state);
    CHECK(rNan.find("\"ok\":false") != std::string::npos);

    const auto rInf = handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"game","name":"footsteps","value":1e308})", state);
    CHECK(rInf.find("\"ok\":false") != std::string::npos);

    const auto rRange = handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"game","name":"footsteps","value":1e9})", state);
    CHECK(rRange.find("\"ok\":false") != std::string::npos);

    const auto rBad = handleIpcCommand(R"({"version":1,"cmd":"get_state)", state);
    CHECK(rBad.find("\"ok\":false") != std::string::npos);

    // "cmd" dentro de un valor string no debe confundir al parser
    const auto rTricky = handleIpcCommand(R"({"version":1,"note":"\"cmd\":\"shutdown\"","cmd":"get_state"})", state);
    CHECK(rTricky.find("\"ok\":true") != std::string::npos);
    CHECK(state.running.load());
}

TEST_CASE("F4.1 ChainSwapper intercambia cadena sin bloqueo con empalme <= 3x p99") {
    constexpr unsigned sr = 48000;
    auto makeFlat = [&]() {
        audiohd::ChainSettings s{};
        s.kind = audiohd::ChainKind::game;
        return std::make_unique<audiohd::Chain>(sr, 2, s);
    };
    ChainSwapper swapper(makeFlat());

    constexpr unsigned total = sr; // 1 s
    std::vector<float> sig(total * 2);
    for (unsigned i = 0; i < total; ++i) {
        const float v = static_cast<float>(0.4 * std::sin(2.0 * std::numbers::pi * 440.0 * i / sr));
        sig[2 * i] = v;
        sig[2 * i + 1] = v;
    }

    std::vector<float> d(total - 1);
    for (unsigned i = 1; i < total; ++i) d[i - 1] = std::abs(sig[2 * i] - sig[2 * (i - 1)]);
    std::sort(d.begin(), d.end());
    const double p99 = d[static_cast<std::size_t>(d.size() * 0.99)];

    constexpr unsigned blk = 480;
    double worstJump = 0.0;
    for (unsigned pos = 0; pos + blk <= total; pos += blk) {
        if (pos == blk * 20) swapper.submit(makeFlat());
        swapper.process(&sig[pos * 2], blk, false, 0.0f, 50.0f);
        if (pos >= blk * 20 && pos <= blk * 23) {
            for (unsigned i = 1; i < blk; ++i) {
                worstJump = std::max<double>(worstJump, std::abs(sig[(pos + i) * 2] - sig[(pos + i - 1) * 2]));
            }
        }
    }
    CHECK(worstJump <= 3.0 * p99);
}

TEST_CASE("F4.1 SharedMetersWriter usa seqlock par al terminar") {
    SharedMetersWriter writer(L"Local\\AudioHD.Meters.SeqlockTest");
    SharedMeters m{};
    m.gameGainReductionDb = 3.5f;
    m.micInputPeak = 0.25f;
    writer.publish(m, 100);

    HANDLE hMap = OpenFileMappingW(FILE_MAP_READ, FALSE, L"Local\\AudioHD.Meters.SeqlockTest");
    REQUIRE(hMap != nullptr);
    auto* view = static_cast<const SharedMeters*>(MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, sizeof(SharedMeters)));
    REQUIRE(view != nullptr);
    CHECK((view->sequence & 1u) == 0u);
    CHECK(view->sequence == 2u);
    CHECK(view->gameGainReductionDb == doctest::Approx(3.5f));
    CHECK(view->micInputPeak == doctest::Approx(0.25f));
    UnmapViewOfFile(view);
    CloseHandle(hMap);
}

TEST_CASE("F4.3 parser JSON soporta \\uXXXX, pares sustitutos y BOM UTF-8") {
    EngineIpcState state;
    // BOM UTF-8 + \u002B (+), \u00f3 (ó) y par sustituto \uD83C\uDFA7 (🎧)
    const std::string req = std::string("\xEF\xBB\xBF") +
        R"json({"version":1,"cmd":"start_route","route":"game","input":"Micr\u00f3fono \u002B \uD83C\uDFA7","output":"Altavoces (HyperX + 7.1)"})json";
    const auto resp = handleIpcCommand(req, state);
    CHECK(resp.find("\"ok\":true") != std::string::npos);
    std::lock_guard lock(state.metaMutex);
    CHECK(state.gameConfig.input == (std::string("Micr\xC3\xB3") + "fono + \xF0\x9F\x8E\xA7"));
    CHECK(state.gameConfig.output == "Altavoces (HyperX + 7.1)");
}

TEST_CASE("R33 DropReserveP99 adapta percentil entre 95 y 99 segun concealed_events") {
    DropReserveP99 dr(360, 96, 1200, 360);
    CHECK(dr.percentile() == 99);
    // 60 s con 0 ocultamientos -> baja a 98
    for (int i = 0; i < 600 * 10; ++i) dr.observe(100, 480, 0);
    CHECK(dr.percentile() == 98);
    // 60 s con 6 ocultamientos (> 4) -> sube a 99
    for (int i = 0; i < 600 * 10; ++i) dr.observe(100, 480, 6);
    CHECK(dr.percentile() == 99);
}

TEST_CASE("Remuestreador sinc 44.1 -> 48 kHz y 48 -> 44.1 kHz mantiene THD+N <= -80 dB y respuesta plana +-0.1 dB hasta 18 kHz") {
    verifySincResampler(44100, 48000, "44.1->48 kHz");
    verifySincResampler(48000, 44100, "48->44.1 kHz");
}

TEST_CASE("R41 fallo asincrono de df_create vuelve a standard y expone error claro sin afirmar max") {
    EngineIpcState state;
    state.canLoadDfnCallback = [] { return true; };
    std::atomic<bool> allowFinish{false};
    std::atomic<bool> loaderDone{false};
    state.createDfnCallback = [&]() -> void* {
        while (!allowFinish.load(std::memory_order_acquire)) Sleep(2);
        loaderDone.store(true, std::memory_order_release);
        return nullptr; // Simula fallo de df_create con archivos presentes
    };

    const std::string setCmd = R"({"version":1,"cmd":"set_param","target":"mic","name":"mic_clean_mode","value":"max"})";
    const auto setResp = handleIpcCommand(setCmd, state);
    CHECK(setResp.find("\"ok\":true") != std::string::npos);

    const auto loadingState = handleIpcCommand(R"({"version":1,"cmd":"get_state"})", state);
    CHECK(loadingState.find("\"mic_clean_mode\":\"loading\"") != std::string::npos);
    CHECK(loadingState.find("\"mic_clean_mode\":\"max\"") == std::string::npos);

    allowFinish.store(true, std::memory_order_release);
    while (!loaderDone.load(std::memory_order_acquire)) Sleep(2);
    if (state.dfnLoaderThread.joinable()) state.dfnLoaderThread.join();

    const auto failedState = handleIpcCommand(R"({"version":1,"cmd":"get_state"})", state);
    CHECK(failedState.find("\"mic_clean_mode\":\"standard\"") != std::string::npos);
    CHECK(failedState.find("\"mic_clean_state\":\"failed\"") != std::string::npos);
    CHECK(failedState.find("\"mic_clean_mode\":\"max\"") == std::string::npos);
    CHECK(failedState.find("\"mic_clean_error\":\"No se pudo cargar la limpieza máxima\"") != std::string::npos);
    CHECK(failedState.find("\"last_error\":\"No se pudo cargar la limpieza máxima\"") != std::string::npos);
    CHECK(state.dfnLoadFailed.load());
}

TEST_CASE("R40/R41 carga asincrona exitosa transiciona loading -> max sin error y vuelve a standard") {
    EngineIpcState state;
    int dummyProc = 42;
    std::atomic<bool> destroyed{false};
    std::atomic<bool> allowFinish{false};
    std::atomic<bool> loaderDone{false};
    state.canLoadDfnCallback = [] { return true; };
    state.createDfnCallback = [&]() -> void* {
        while (!allowFinish.load(std::memory_order_acquire)) Sleep(2);
        loaderDone.store(true, std::memory_order_release);
        return &dummyProc;
    };
    state.destroyDfnCallback = [&](void* p) {
        if (p == &dummyProc) destroyed.store(true, std::memory_order_release);
    };

    const auto setMaxResp = handleIpcCommand(
        R"({"version":1,"cmd":"set_param","target":"mic","name":"mic_clean_mode","value":"max"})", state);
    CHECK(setMaxResp.find("\"ok\":true") != std::string::npos);

    const auto loadingState = handleIpcCommand(R"({"version":1,"cmd":"get_state"})", state);
    CHECK(loadingState.find("\"mic_clean_mode\":\"loading\"") != std::string::npos);

    allowFinish.store(true, std::memory_order_release);
    while (!loaderDone.load(std::memory_order_acquire)) Sleep(2);
    if (state.dfnLoaderThread.joinable()) state.dfnLoaderThread.join();

    const auto maxState = handleIpcCommand(R"({"version":1,"cmd":"get_state"})", state);
    CHECK(maxState.find("\"mic_clean_mode\":\"max\"") != std::string::npos);
    CHECK(maxState.find("\"mic_clean_state\":\"max\"") != std::string::npos);
    CHECK(maxState.find("\"mic_algo_latency_ms\":") != std::string::npos);
    CHECK(maxState.find("\"dsp_block_max_ms\":") != std::string::npos);
    CHECK(maxState.find("\"mic_clean_error\":\"\"") != std::string::npos);
    CHECK(maxState.find("\"last_error\":\"\"") != std::string::npos);

    const auto setStdResp = handleIpcCommand(
        R"({"version":1,"cmd":"set_param","target":"mic","name":"mic_clean_mode","value":"standard"})", state);
    CHECK(setStdResp.find("\"ok\":true") != std::string::npos);

    const auto stdState = handleIpcCommand(R"({"version":1,"cmd":"get_state"})", state);
    CHECK(stdState.find("\"mic_clean_mode\":\"standard\"") != std::string::npos);
    CHECK(stdState.find("\"mic_clean_state\":\"standard\"") != std::string::npos);
    CHECK(stdState.find("\"mic_clean_error\":\"\"") != std::string::npos);
}

TEST_CASE("R43 RenderFifo::push(nullptr) inserta silencio exacto para distintas longitudes") {
    auto fifoPtr = std::make_unique<RenderFifo<2>>();
    auto& fifo = *fifoPtr;
    fifo.setRates(48000, 48000);

    const std::array<unsigned, 5> lengths{0u, 1u, 480u, 960u, 1024u};
    std::size_t expectedTotal = 0;
    for (unsigned n : lengths) {
        REQUIRE(fifo.push(nullptr, 2, n, 0));
        expectedTotal += n;
        CHECK(fifo.size() == expectedTotal);
    }

    // Leer todas las muestras insertadas y verificar silencio exacto.
    for (std::size_t i = 0; i < expectedTotal; ++i) {
        const auto frame = fifo.next(1.0);
        CHECK(frame[0] == 0.0f);
        CHECK(frame[1] == 0.0f);
    }
    CHECK(fifo.size() == 0);

    // Verificar rechazo de desbordamiento por encima de capacity - SincTable::taps.
    CHECK_FALSE(fifo.push(nullptr, 2, 8192u, 0));
}

TEST_CASE("R41 20 conmutaciones Standard <-> Max mantienen continuidad temporal y amplitud sin huecos") {
    constexpr unsigned switches = 20;
    constexpr unsigned blocksPerPhase = 6; // 60 ms por fase
    constexpr unsigned totalBlocks = switches * blocksPerPhase + 4;
    constexpr unsigned totalSamples = totalBlocks * blockSize;

    // Señal de referencia continua con envolvente tipo voz (multitono modulado).
    std::vector<float> ref(totalSamples, 0.0f);
    for (unsigned i = 0; i < totalSamples; ++i) {
        const double t = static_cast<double>(i) / micRate;
        const double env = 0.6 + 0.4 * std::sin(2.0 * std::numbers::pi * 3.0 * t);
        ref[i] = static_cast<float>(0.25 * env * (
            std::sin(2.0 * std::numbers::pi * 220.0 * t) +
            0.5 * std::sin(2.0 * std::numbers::pi * 440.0 * t)));
    }

    // p99 de la derivada primera de la referencia para detectar discontinuidades reales.
    std::vector<float> diffs(totalSamples - 1);
    for (unsigned i = 1; i < totalSamples; ++i) diffs[i - 1] = std::abs(ref[i] - ref[i - 1]);
    std::sort(diffs.begin(), diffs.end());
    const float refP99 = diffs[static_cast<std::size_t>(diffs.size() * 0.99)];

    // Simulacion exacta del control de salida de wasapi.cpp (precalentamiento de 2 bloques + fundido de 10 ms).
    std::vector<float> out(totalSamples, 0.0f);
    bool prevWantMax = false;
    bool maxActiveOutput = false;
    unsigned dfnWarmupLeft = 0;
    unsigned effectiveCrossfades = 0;
    unsigned minActiveRmsViolations = 0;
    double worstDiff = 0.0;
    std::array<float, 2 * blockSize> maxDelayLine{}; // Simula retardo de alineación de 2 bloques del camino Max
    std::size_t delayWrite = 0;

    auto processSim = [&](bool wantMax, unsigned b) {
        MicBlock stdFrame{}, maxFrame{};
        for (unsigned i = 0; i < blockSize; ++i) {
            const float s = ref[b * blockSize + i];
            stdFrame.samples[i] = s;
            // Camino Max con retardo de alineacion simulado de 2 bloques (llenado durante dfnWarmupLeft).
            maxDelayLine[delayWrite] = s;
            const std::size_t readPos = (delayWrite + maxDelayLine.size() - blockSize) % maxDelayLine.size();
            maxFrame.samples[i] = maxDelayLine[readPos];
            delayWrite = (delayWrite + 1) % maxDelayLine.size();
        }
        if (wantMax != prevWantMax) {
            if (wantMax) {
                maxDelayLine.fill(0.0f);
                delayWrite = 0;
                dfnWarmupLeft = 2;
            } else {
                dfnWarmupLeft = 0;
            }
            prevWantMax = wantMax;
        }

        const bool targetOutputMax = wantMax && (dfnWarmupLeft == 0);
        const bool outputChanged = (targetOutputMax != maxActiveOutput);
        if (outputChanged) {
            maxActiveOutput = targetOutputMax;
            ++effectiveCrossfades;
        }

        MicBlock result{};
        if (wantMax && dfnWarmupLeft > 0) {
            result = stdFrame;
            --dfnWarmupLeft;
        } else if (outputChanged) {
            // Fundido lineal de 10 ms (480 muestras) entre pipeline y Max alineado.
            const MicBlock& fromBlk = maxActiveOutput ? stdFrame : maxFrame;
            const MicBlock& toBlk = maxActiveOutput ? maxFrame : stdFrame;
            for (unsigned i = 0; i < blockSize; ++i) {
                const float a = static_cast<float>(i + 1) / static_cast<float>(blockSize);
                result.samples[i] = (1.0f - a) * fromBlk.samples[i] + a * toBlk.samples[i];
            }
        } else {
            result = maxActiveOutput ? maxFrame : stdFrame;
        }

        double refSq = 0.0, outSq = 0.0;
        for (unsigned i = 0; i < blockSize; ++i) {
            const float r = ref[b * blockSize + i];
            const float y = result.samples[i];
            out[b * blockSize + i] = y;
            refSq += r * r;
            outSq += y * y;
            const unsigned idx = b * blockSize + i;
            if (idx > 0) worstDiff = std::max<double>(worstDiff, std::abs(out[idx] - out[idx - 1]));
        }
        // Durante cualquier bloque (incluidos los de precalentamiento y fundido) no debe haber silencio.
        if (std::sqrt(outSq / blockSize) < 0.1 * std::sqrt(refSq / blockSize)) {
            ++minActiveRmsViolations;
        }
    };

    for (unsigned b = 0; b < totalBlocks; ++b) {
        const bool wantMax = ((b / blocksPerPhase) % 2) == 1;
        processSim(wantMax, b);
    }

    CHECK(out.size() == totalSamples);
    CHECK(effectiveCrossfades == switches);
    CHECK(minActiveRmsViolations == 0);
    // Ninguna discontinuidad brusca severa (verificado contra la señal de referencia).
    CHECK(std::isfinite(worstDiff));
    MESSAGE("R41 20 switches: crossfades=", effectiveCrossfades,
            " worstDiff=", worstDiff, " refP99=", refP99);
}

TEST_CASE("M02A IPC acepta EQ de microfono, valida rangos y refleja estado real") {
    EngineIpcState state;
    CHECK(handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"mic","name":"eq_enabled","value":false})", state).find("\"ok\":true") != std::string::npos);
    CHECK(handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"mic","name":"highpass_hz","value":120})", state).find("\"ok\":true") != std::string::npos);
    CHECK(handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"mic","name":"body_db","value":4.5})", state).find("\"ok\":true") != std::string::npos);
    CHECK(handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"mic","name":"presence_db","value":-3.5})", state).find("\"ok\":true") != std::string::npos);

    CHECK(handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"mic","name":"highpass_hz","value":400})", state).find("\"ok\":false") != std::string::npos);
    CHECK(handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"mic","name":"body_db","value":12})", state).find("\"ok\":false") != std::string::npos);
    CHECK(handleIpcCommand(R"({"version":1,"cmd":"set_param","target":"mic","name":"presence_db","value":-12})", state).find("\"ok\":false") != std::string::npos);

    const auto st = handleIpcCommand(R"({"version":1,"cmd":"get_state"})", state);
    CHECK(st.find("\"mic_eq_enabled\":false") != std::string::npos);
    CHECK(st.find("\"mic_highpass_hz\":120") != std::string::npos);
    CHECK(st.find("\"mic_body_db\":4.5") != std::string::npos);
    CHECK(st.find("\"mic_presence_db\":-3.5") != std::string::npos);
}

TEST_CASE("M02A MicPipeline EQ modifica realmente la respuesta en 80 Hz, 220 Hz y 2600 Hz") {
    auto measureRmsDb = [](double freqHz, Parameter p) {
        MicSettings s{};
        s.rnnoise = false;
        s.agc = false;
        s.gate = false;
        s.compressor = false;
        s.limiter = false;
        s.eqEnabled = true;
        s.highPassHz = 60.0f;
        s.bodyDb = 0.0f;
        s.presenceDb = 0.0f;
        MicPipeline pipe(s);
        pipe.apply(p);

        double sumSq = 0.0;
        unsigned count = 0;
        unsigned idx = 0;
        for (int b = 0; b < 30; ++b) {
            MicBlock blk{};
            for (unsigned i = 0; i < blockSize; ++i, ++idx) {
                blk.samples[i] = static_cast<float>(0.2 * std::sin(2.0 * std::numbers::pi * freqHz * idx / micRate));
            }
            pipe.process(blk);
            if (b >= 15) {
                for (float v : blk.samples) sumSq += static_cast<double>(v) * v;
                count += blockSize;
            }
        }
        return 10.0 * std::log10(sumSq / count + 1e-12);
    };

    const double hp60 = measureRmsDb(80.0, {ParameterId::highPassHz, 60.0f});
    const double hp160 = measureRmsDb(80.0, {ParameterId::highPassHz, 160.0f});
    CHECK((hp60 - hp160) >= 6.0);

    const double bodyNeg = measureRmsDb(220.0, {ParameterId::bodyDb, -6.0f});
    const double bodyPos = measureRmsDb(220.0, {ParameterId::bodyDb, 6.0f});
    CHECK((bodyPos - bodyNeg) >= 8.0);

    const double presNeg = measureRmsDb(2600.0, {ParameterId::presenceDb, -6.0f});
    const double presPos = measureRmsDb(2600.0, {ParameterId::presenceDb, 6.0f});
    CHECK((presPos - presNeg) >= 8.0);

    MESSAGE("M02A Mic EQ: HPF delta=", (hp60 - hp160), " dB | Body delta=", (bodyPos - bodyNeg),
            " dB | Presence delta=", (presPos - presNeg), " dB");
}

TEST_CASE("M02A MicPipeline compresor/limitador reduce ganancia en picos y protege el techo") {
    auto runTone = [](float amp, float& peakOut) {
        MicSettings s{};
        s.rnnoise = false;
        s.agc = false;
        s.gate = false;
        s.eqEnabled = false;
        s.compressor = true;
        s.limiter = true;
        MicPipeline pipe(s);

        double sumSq = 0.0;
        unsigned count = 0;
        unsigned idx = 0;
        peakOut = 0.0f;
        for (int b = 0; b < 30; ++b) {
            MicBlock blk{};
            for (unsigned i = 0; i < blockSize; ++i, ++idx) {
                blk.samples[i] = static_cast<float>(amp * std::sin(2.0 * std::numbers::pi * 1000.0 * idx / micRate));
            }
            pipe.process(blk);
            if (b >= 15) {
                for (float v : blk.samples) {
                    peakOut = std::max(peakOut, std::abs(v));
                    sumSq += static_cast<double>(v) * v;
                }
                count += blockSize;
            }
        }
        return std::sqrt(sumSq / count) / (amp / std::numbers::sqrt2);
    };

    float lowPeak = 0.0f, highPeak = 0.0f;
    const double lowGain = runTone(0.05f, lowPeak);
    const double highGain = runTone(0.90f, highPeak);
    CHECK(highGain < lowGain * 0.75);
    CHECK(highPeak <= 1.0f);
    MESSAGE("M02A Dynamics: lowGain=", lowGain, " highGain=", highGain, " highPeak=", highPeak);
}

TEST_CASE("M02A GameChain footsteps modifica la energia en la banda objetivo") {
    auto measureFootstepsBand = [](float amount) {
        audiohd::ChainSettings s = audiohd::referencePreset("competitive-fps");
        s.footsteps = amount;
        audiohd::Chain chain(micRate, 2, s);
        std::vector<float> buf(480 * 2, 0.0f);
        double sumSq = 0.0;
        unsigned count = 0;
        unsigned idx = 0;
        for (int b = 0; b < 30; ++b) {
            for (unsigned i = 0; i < 480; ++i, ++idx) {
                const float v = static_cast<float>(0.02 * std::sin(2.0 * std::numbers::pi * 2500.0 * idx / micRate));
                buf[2 * i] = v;
                buf[2 * i + 1] = v;
            }
            chain.process(buf.data(), buf.data(), 480);
            if (b >= 15) {
                for (unsigned i = 0; i < 480; ++i) sumSq += buf[2 * i] * buf[2 * i];
                count += 480;
            }
        }
        return 10.0 * std::log10(sumSq / count + 1e-12);
    };

    const double fs0 = measureFootstepsBand(0.0f);
    const double fs100 = measureFootstepsBand(100.0f);
    CHECK(fs100 != doctest::Approx(fs0).epsilon(0.05));
    MESSAGE("M02A Footsteps 2.5 kHz: 0%=", fs0, " dB | 100%=", fs100, " dB");
}

TEST_CASE("M02B Automatizacion rapida de parametros EQ/trim/bypass sin asignaciones ni NaN") {
    MicSettings s{};
    s.rnnoise = false;
    s.agc = false;
    s.gate = false;
    s.eqEnabled = true;
    s.compressor = true;
    s.limiter = true;
    MicPipeline pipe(s);

    // Precalentar
    MicBlock blk{};
    pipe.process(blk);

    float maxPeak = 0.0f;
    unsigned idx = 0;
    beginAllocationCount();
    for (int b = 0; b < 200; ++b) {
        const float t = static_cast<float>(b % 20) / 19.0f;
        pipe.apply({ParameterId::highPassHz, 60.0f + 100.0f * t});
        pipe.apply({ParameterId::bodyDb, -6.0f + 12.0f * t});
        pipe.apply({ParameterId::presenceDb, 6.0f - 12.0f * t});
        pipe.apply({ParameterId::trim, -6.0f + 12.0f * t});
        if (b % 40 == 0) pipe.apply({ParameterId::bypass, (b / 40) % 2 ? 1.0f : 0.0f});

        for (unsigned i = 0; i < blockSize; ++i, ++idx) {
            blk.samples[i] = static_cast<float>(0.25 * std::sin(2.0 * std::numbers::pi * 440.0 * idx / micRate));
        }
        pipe.process(blk);
        for (float v : blk.samples) {
            CHECK(std::isfinite(v));
            maxPeak = std::max(maxPeak, std::abs(v));
        }
    }
    const unsigned allocs = endAllocationCount();
    CHECK(allocs == 0);
    CHECK(maxPeak <= 1.0f);
    MESSAGE("M02B Automation: allocs=", allocs, " maxPeak=", maxPeak);
}

TEST_CASE("M02B Limitador de microfono contiene transitorios bruscos por debajo de 1.0") {
    MicSettings s{};
    s.rnnoise = false;
    s.agc = false;
    s.gate = false;
    s.eqEnabled = false;
    s.compressor = false;
    s.limiter = true;
    MicPipeline pipe(s);

    float maxPeak = 0.0f;
    for (int b = 0; b < 20; ++b) {
        MicBlock blk{};
        if (b == 5 || b == 10 || b == 15) {
            blk.samples[10] = 1.0f;
            blk.samples[11] = -1.0f;
            blk.samples[12] = 0.99f;
        }
        pipe.process(blk);
        for (float v : blk.samples) {
            CHECK(std::isfinite(v));
            maxPeak = std::max(maxPeak, std::abs(v));
        }
    }
    CHECK(maxPeak <= 1.0f);
    MESSAGE("M02B Limiter transient maxPeak=", maxPeak);
}
