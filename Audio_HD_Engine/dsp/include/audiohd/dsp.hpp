#pragma once

#include <array>
#include <cstddef>
#include <emmintrin.h>
#include <vector>

namespace audiohd {

[[nodiscard]] float dbToGain(float db) noexcept;
[[nodiscard]] float gainToDb(float gain) noexcept;

enum class FilterType { peak, lowShelf, highShelf, highPass, lowPass, bandPass };
struct Band {
    FilterType type = FilterType::peak;
    double frequency = 1000;
    double q = 0.7071067811865476;
    double gainDb = 0;
    unsigned sections = 1;
};

struct BiquadCoefficients {
    double b0 = 1, b1 = 0, b2 = 0, a1 = 0, a2 = 0;
    [[nodiscard]] static BiquadCoefficients design(Band band, double sampleRate);
};

class Biquad {
public:
    Biquad() = default;
    explicit Biquad(BiquadCoefficients coefficients) noexcept : coefficients_(coefficients) {}
    double process(double sample) noexcept {
        const double result = coefficients_.b0 * sample + z1_;
        z1_ = coefficients_.b1 * sample - coefficients_.a1 * result + z2_;
        z2_ = coefficients_.b2 * sample - coefficients_.a2 * result;
        return result;
    }
    void setCoefficients(BiquadCoefficients coefficients) noexcept { coefficients_ = coefficients; }
    void reset() noexcept { z1_ = z2_ = 0; }

private:
    BiquadCoefficients coefficients_;
    double z1_ = 0, z2_ = 0;
};

class ParamSmoother {
public:
    ParamSmoother(double sampleRate, float milliseconds, float initial) noexcept;
    void setTarget(float target) noexcept;
    void reset(float value) noexcept;
    [[nodiscard]] float next() noexcept;

private:
    float value_, target_, step_ = 0;
    unsigned duration_, remaining_ = 0;
};

class Crossover {
public:
    Crossover() = default;
    Crossover(double sampleRate, double frequency);
    [[nodiscard]] std::array<double, 2> process(double sample) noexcept {
        return {low_[1].process(low_[0].process(sample)), high_[1].process(high_[0].process(sample))};
    }
    [[nodiscard]] static BiquadCoefficients allPass(double sampleRate, double frequency);

private:
    std::array<Biquad, 2> low_, high_;
};

class RmsDetector {
public:
    RmsDetector(double sampleRate, float milliseconds);
    [[nodiscard]] float process(float power) noexcept;
    void reset() noexcept;

private:
    std::vector<float> window_;
    std::size_t position_ = 0;
    double sum_ = 0;
    float reciprocal_;
};

struct UpwardCompression {
    float thresholdDb = -36, ratio = 1, maxGainDb = 0;
};

struct CompressorSettings {
    float thresholdDb = -20, ratio = 3, kneeDb = 6, attackMs = 5, releaseMs = 80, rmsMs = 10;
    UpwardCompression upward{};
};

class Compressor {
public:
    Compressor(double sampleRate, CompressorSettings settings);
    [[nodiscard]] static float reductionDb(float levelDb, const CompressorSettings& settings) noexcept;
    [[nodiscard]] float gain(float sample) noexcept { return gainFromPower(sample * sample); }
    [[nodiscard]] float gainFromPower(float power) noexcept;

private:
    CompressorSettings settings_;
    RmsDetector detector_;
    float attack_, release_, thresholdPower_, upwardThresholdPower_, current_ = 1, target_ = 1;
    unsigned counter_ = 0;
};

class Gate {
public:
    Gate(double sampleRate, unsigned channels, float thresholdDb, float rangeDb = 60,
         float holdMs = 150, float releaseMs = 120, bool exponentialRelease = false);
    void setHold(float ms) noexcept;
    void process(float* frame) noexcept;
    void setThreshold(float db) noexcept;
    void process(float* frame, bool voicePresent) noexcept;
    [[nodiscard]] unsigned latencyFrames() const noexcept { return delayFrames_; }

private:
    double rate_;
    unsigned channels_, delayFrames_, holdFrames_, hold_ = 0, position_ = 0;
    float openPower_, closePower_, floor_, attackStep_, releaseStep_, releaseCoefficient_, gain_;
    bool open_ = false;
    RmsDetector detector_;
    std::vector<float> delay_;
};

struct FootstepThresholds {
    float floorDb = -70, fullFromDb = -55, fullThroughDb = -40, ceilingDb = -20;
};

class DynamicEq {
public:
    DynamicEq(double sampleRate, unsigned channels, float amount, FootstepThresholds thresholds = {});
    void process(float* frame) noexcept;
    void setAmount(float amount) noexcept;

private:
    std::array<Biquad, 2> lowPass_, highPass_;
    float attack_, release_, coefficient_, envelope_ = 0, boost_ = 0, targetBoost_ = 0;
    unsigned channels_, counter_ = 0;
    ParamSmoother amount_;
    FootstepThresholds thresholds_;
    float floorPower_, ceilingPower_;
};

enum class PeakBackend { automatic, sse2 };
[[nodiscard]] bool supportsAvx2() noexcept;

class Limiter {
public:
    Limiter(double sampleRate, unsigned channels, float lookaheadMs = 1.5f,
            float ceilingDb = -1, PeakBackend backend = PeakBackend::automatic, float holdMs = 20);
    void process(float* frame) noexcept;
    [[nodiscard]] unsigned latencyFrames() const noexcept { return delayFrames_; }

private:
    using PeakFunction = float (*)(const float*, float, float) noexcept;
    struct Peak { float value; unsigned long long frame; };
    unsigned channels_, delayFrames_, peakLifetime_, delayPosition_ = 0, historyPosition_ = 0;
    float ceiling_, quietCeiling_, release_, gain_ = 1;
    std::array<unsigned, 2> pendingPeak_{};
    unsigned long long frameIndex_ = 0;
    std::size_t front_ = 0, count_ = 0;
    std::array<std::array<float, 32>, 2> histories_{};
    std::vector<Peak> peaks_;
    std::vector<float> attackWindow_;
    double attackSum_;
    float attackScale_, attackSpan_, releaseRatio_;
    std::size_t attackPosition_ = 0;
    std::vector<float> delay_;
    PeakFunction detect_;
};

class LoudnessMeter {
public:
    LoudnessMeter(double sampleRate, unsigned channels);
    void process(const float* frame) noexcept;
    [[nodiscard]] float shortTermLufs() const noexcept;
    [[nodiscard]] float integratedLufs() const noexcept;
    [[nodiscard]] unsigned updates() const noexcept { return updates_; }

private:
    struct Bin { double power = 0; unsigned long long blocks = 0; };
    std::array<Biquad, 2> shelf_, highPass_;
    std::array<double, 30> intervals_{};
    std::array<Bin, 1601> distribution_{};
    unsigned channels_, hop_, frames_ = 0, updates_ = 0, position_ = 0;
    double power_ = 0, shortPower_ = 0;
};

enum class ChainKind { game, microphone };

struct ChainSettings {
    ChainKind kind = ChainKind::game;
    float trimDb = 0;
    std::array<Band, 10> eq{};
    unsigned eqCount = 0;
    float footsteps = 0, transientDb = 0, crossfeed = 0;
    FootstepThresholds footstepThresholds{};
    bool multiband = false, loudnessMatch = false;
    std::array<CompressorSettings, 3> bands{};
    bool gate = false, compressor = false, limiter = true;
    float gateThresholdDb = -45;
    CompressorSettings voice{};
    float bass = 0, clarity = 0, gunshots = 0, jumpscare = 0;
};

class Chain {
public:
    Chain(double sampleRate, unsigned channels, const ChainSettings& settings,
          PeakBackend backend = PeakBackend::automatic);
    void process(const float* input, float* output, std::size_t frames) noexcept;
    void setBypass(bool enabled) noexcept;
    void setTrim(float db) noexcept;
    void setFootsteps(float percent) noexcept;
    void setBass(float percent) noexcept;
    void setClarity(float percent) noexcept;
    void setGunshots(float percent) noexcept;
    void setJumpscare(float percent) noexcept;
    [[nodiscard]] unsigned latencyFrames() const noexcept;
    [[nodiscard]] float outputLufs() const noexcept { return outputMeter_.integratedLufs(); }

private:
    void processGame(float* frame) noexcept;

    // Los dos canales comparten coeficientes. Cada carril mantiene un estado double independiente.
    struct StereoBiquad {
        explicit StereoBiquad(BiquadCoefficients settings) noexcept
            : b0(_mm_set1_pd(settings.b0)), b1(_mm_set1_pd(settings.b1)), b2(_mm_set1_pd(settings.b2)),
              a1(_mm_set1_pd(settings.a1)), a2(_mm_set1_pd(settings.a2)) {}
        StereoBiquad() noexcept : StereoBiquad(BiquadCoefficients{}) {}
        __m128d process(__m128d sample) noexcept {
            const auto result = _mm_add_pd(_mm_mul_pd(b0, sample), z1);
            z1 = _mm_add_pd(_mm_sub_pd(_mm_mul_pd(b1, sample), _mm_mul_pd(a1, result)), z2);
            z2 = _mm_sub_pd(_mm_mul_pd(b2, sample), _mm_mul_pd(a2, result));
            return result;
        }
        void setCoefficients(BiquadCoefficients settings) noexcept {
            b0 = _mm_set1_pd(settings.b0);
            b1 = _mm_set1_pd(settings.b1);
            b2 = _mm_set1_pd(settings.b2);
            a1 = _mm_set1_pd(settings.a1);
            a2 = _mm_set1_pd(settings.a2);
        }
        __m128d b0, b1, b2, a1, a2;
        __m128d z1 = _mm_setzero_pd(), z2 = _mm_setzero_pd();
    };

    ChainSettings settings_;
    unsigned channels_, filterCount_ = 0;
    bool started_ = false, bypass_ = false;
    std::vector<float> dryDelay_;
    std::vector<std::array<float, 2>> bypassWeights_;
    std::size_t dryPosition_ = 0, bypassPosition_ = 0;
    float crossfadeCorrelation_ = 0;
    float correlationSpeed_;
    float dryPower_ = 0, wetPower_ = 0, crossPower_ = 0;
    std::array<StereoBiquad, 40> filters_;
    StereoBiquad bassLowShelf_, bassMudPeak_, clarityLowPeak_, clarityHighPeak_;
    std::array<BiquadCoefficients, 101> bassLowShelfTable_{}, bassMudPeakTable_{};
    std::array<BiquadCoefficients, 101> clarityLowPeakTable_{}, clarityHighPeakTable_{};
    int bassIndex_ = 0, clarityIndex_ = 0;
    unsigned toneSubblockCounter_ = 0;
    // M1.2 gunshots (6 kHz dynamic band)
    Biquad gunshotDetect_;
    StereoBiquad gunshotFilter_;
    std::array<BiquadCoefficients, 101> gunshotTable_{};
    float gunshotAmount_ = 0.0f, gunshotEnv_ = 0.0f, gunshotAttack_, gunshotRelease_;
    int gunshotIndex_ = 0;
    unsigned gunshotCounter_ = 0;
    // M1.2 jumpscare (broadband transient control before limiter)
    float jumpscareAmount_ = 0.0f, jumpscareEnv_ = 0.0f;
    float jumpscareAttack_, jumpscareRelease_;
    unsigned jumpscareHoldFrames_ = 0, jumpscareHold_ = 0, jumpscareCounter_ = 0;
    float jumpscareGain_ = 1.0f, jumpscareGainStep_ = 0.0f;
    std::array<Crossover, 2> lower_, upper_;
    std::array<Biquad, 2> alignment_, crossfeedFilter_;
    std::array<Compressor, 3> bands_;
    Compressor voice_;
    Gate gate_;
    DynamicEq dynamicEq_;
    Limiter limiter_;
    LoudnessMeter inputMeter_, effectMeter_, outputMeter_;
    ParamSmoother trim_, matchGain_, bassSmoother_, claritySmoother_;
    float transientGain_, fastCoefficient_, slowCoefficient_, fastEnvelope_ = 0, slowEnvelope_ = 0;
    unsigned matchedUpdates_ = 0;
};

} // namespace audiohd
