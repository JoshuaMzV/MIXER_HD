// Sonda independiente de R32: saltos en los empalmes del ocultamiento WSOLA.
#include "wsola.hpp"
#include <cstdio>
#include <cstring>
#include <fstream>
#include <random>
#include <vector>
using namespace audiohd::engine;

// Devuelve el salto máximo |x[n]-x[n-1]| en los empalmes, relativo al p99 del original.
static int run(const char* name, const std::vector<float>& sig) {
    constexpr unsigned B = 480;
    std::vector<float> d(sig.size() - 1);
    for (size_t i = 1; i < sig.size(); ++i) d[i - 1] = std::abs(sig[i] - sig[i - 1]);
    auto sorted = d; std::sort(sorted.begin(), sorted.end());
    const double p99 = sorted[size_t(sorted.size() * 0.99)];
    double worstStart = 0, worstEnd = 0;
    int events = 0;
    for (int trial = 0; trial < 40; ++trial) {
        WsolaConcealer<1> w;
        std::vector<float> out;
        const size_t gapAt = B * (20 + trial * 3);
        std::vector<float> blk(B);
        size_t pos = 0;
        while (pos + B <= gapAt) { std::copy_n(&sig[pos], B, blk.data()); w.finishReal(blk.data(), B); out.insert(out.end(), blk.begin(), blk.end()); pos += B; }
        // Hueco de 2 bloques (20 ms) ocultados; la señal real se salta (datos perdidos).
        for (int k = 0; k < 2; ++k) { w.conceal(blk.data(), B); out.insert(out.end(), blk.begin(), blk.end()); }
        pos += 2 * B;
        for (int k = 0; k < 3; ++k) { std::copy_n(&sig[pos], B, blk.data()); w.finishReal(blk.data(), B); out.insert(out.end(), blk.begin(), blk.end()); pos += B; }
        const size_t s = gapAt, e = gapAt + 2 * B;
        auto jump = [&](size_t a, size_t b) { double m = 0; for (size_t i = a; i < b; ++i) m = std::max(m, double(std::abs(out[i] - out[i - 1]))); return m; };
        worstStart = std::max(worstStart, jump(s, s + 3));
        worstEnd = std::max(worstEnd, jump(e, e + 3));
        ++events;
    }
    std::printf("%-26s salto al entrar %6.1fx p99 | al salir %6.1fx p99\n", name, worstStart / p99, worstEnd / p99);
    return (worstStart / p99 <= 3.0 && worstEnd / p99 <= 3.0) ? 0 : 1;
}

static void writeListenWav(const char* path) {
    constexpr unsigned sr = 48000;
    constexpr unsigned totalFrames = sr * 30;
    std::vector<float> src(totalFrames * 2);
    for (unsigned i = 0; i < totalFrames; ++i) {
        const double t = double(i) / sr;
        const double beat = std::fmod(t, 0.5);
        const double env = std::exp(-beat * 4.0);
        // Acorde + melodía tonal para evaluar tanto música como tonos sostenidos
        const double chord = 0.15 * (std::sin(2 * std::numbers::pi * 220.0 * t)
            + std::sin(2 * std::numbers::pi * 277.18 * t)
            + std::sin(2 * std::numbers::pi * 329.63 * t)) * (0.4 + 0.6 * env);
        const double tone = 0.15 * std::sin(2 * std::numbers::pi * 440.0 * t);
        src[2 * i] = float(chord + tone);
        src[2 * i + 1] = float(chord + 0.9 * tone);
    }

    std::vector<float> out = src;
    constexpr unsigned gapFrames = 26 * 48; // 26 ms
    constexpr unsigned fadeFrames = 5 * 48; // 5 ms
    // Tramo 10-20s: huecos en 12s y 17s rellenados con silencio y fundido
    for (unsigned sec : {12u, 17u}) {
        const unsigned start = sec * sr;
        for (unsigned i = 0; i < gapFrames; ++i) {
            float g = 0.0f;
            if (i < fadeFrames) g = 1.0f - float(i) / fadeFrames;
            else if (i >= gapFrames - fadeFrames) g = 1.0f - float(gapFrames - 1 - i) / fadeFrames;
            out[2 * (start + i)] *= g;
            out[2 * (start + i) + 1] *= g;
        }
    }

    // Tramo 20-30s: mismos huecos en 22s y 27s ocultados con WsolaConcealer<2>
    WsolaConcealer<2> wsola;
    constexpr unsigned blk = 480;
    for (unsigned f = 20 * sr; f + blk <= totalFrames; f += blk) {
        const bool inGap22 = (f >= 22 * sr && f < 22 * sr + gapFrames);
        const bool inGap27 = (f >= 27 * sr && f < 27 * sr + gapFrames);
        if (inGap22 || inGap27) {
            wsola.conceal(&out[2 * f], blk);
        } else {
            wsola.finishReal(&out[2 * f], blk);
        }
    }

    std::ofstream f(path, std::ios::binary);
    if (!f) return;
    const std::uint32_t dataBytes = totalFrames * 2 * 2;
    const std::uint32_t riffSize = 36 + dataBytes;
    const std::uint16_t audioFmt = 1, ch = 2, blockAlign = 4, bits = 16;
    const std::uint32_t byteRate = sr * blockAlign, fmtSize = 16, sampleRate = sr;
    f.write("RIFF", 4); f.write(reinterpret_cast<const char*>(&riffSize), 4);
    f.write("WAVEfmt ", 8); f.write(reinterpret_cast<const char*>(&fmtSize), 4);
    f.write(reinterpret_cast<const char*>(&audioFmt), 2); f.write(reinterpret_cast<const char*>(&ch), 2);
    f.write(reinterpret_cast<const char*>(&sampleRate), 4); f.write(reinterpret_cast<const char*>(&byteRate), 4);
    f.write(reinterpret_cast<const char*>(&blockAlign), 2); f.write(reinterpret_cast<const char*>(&bits), 2);
    f.write("data", 4); f.write(reinterpret_cast<const char*>(&dataBytes), 4);
    for (float s : out) {
        const float clamped = std::clamp(s, -1.0f, 1.0f);
        const auto pcm = static_cast<std::int16_t>(clamped * 32767.0f);
        f.write(reinterpret_cast<const char*>(&pcm), 2);
    }
}

int main(int argc, char** argv) {
    if (argc >= 3 && std::strcmp(argv[1], "--write-listen") == 0) {
        writeListenWav(argv[2]);
        return 0;
    }
    const unsigned n = 48000 * 2;
    std::mt19937 rng(7); std::normal_distribution<float> g(0, 1);
    std::vector<float> sine(n), tones(n), noise(n), pink(n);
    float b0 = 0, b1 = 0, b2 = 0;
    for (unsigned i = 0; i < n; ++i) {
        const double t = double(i) / 48000;
        sine[i] = float(0.5 * std::sin(2 * std::numbers::pi * 440 * t));
        tones[i] = float(0.2 * (std::sin(2 * std::numbers::pi * 311.1 * t) + std::sin(2 * std::numbers::pi * 523.7 * t) + std::sin(2 * std::numbers::pi * 1977.3 * t)));
        const float w = g(rng);
        noise[i] = 0.1f * w;
        b0 = 0.99765f * b0 + w * 0.0990460f; b1 = 0.96300f * b1 + w * 0.2965164f; b2 = 0.57000f * b2 + w * 1.0526913f;
        pink[i] = 0.05f * (b0 + b1 + b2 + w * 0.1848f);
    }
    int fail = 0;
    fail |= run("seno 440 Hz", sine);
    fail |= run("tres tonos inarmonicos", tones);
    fail |= run("ruido rosa (efectos)", pink);
    fail |= run("ruido blanco", noise);
    return fail;
}
