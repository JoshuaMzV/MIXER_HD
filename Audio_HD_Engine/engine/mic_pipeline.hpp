#pragma once

#include <array>
#include <memory>
#include <cstdint>

namespace audiohd::engine {

constexpr unsigned micRate = 48000;
constexpr unsigned blockSize = 480;

struct MicBlock {
    std::array<float, blockSize> samples{};
    std::uint64_t qpc100ns = 0;
    std::uint64_t arrivalTick = 0;
};

enum class ParameterId { trim, threshold, bypass, gateHold, eqEnabled, highPassHz, bodyDb, presenceDb };
struct Parameter { ParameterId id; float value; };

struct MicSettings {
    bool rnnoise = true;
    bool agc = true;
    bool gate = true;
    bool limiter = true;
    bool compressor = true;
    bool eqEnabled = true;
    float threshold = -45;
    float gateHoldMs = 250;
    float highPassHz = 85;
    float bodyDb = 0;
    float presenceDb = 3;
};

class MicPipeline {
public:
    explicit MicPipeline(MicSettings settings = {});
    ~MicPipeline();
    MicPipeline(const MicPipeline&) = delete;
    MicPipeline& operator=(const MicPipeline&) = delete;

    void process(MicBlock& block, float externalVoiceProb = -1.0f) noexcept;
    void apply(Parameter parameter) noexcept;
    unsigned latencyFrames() const noexcept;
    unsigned apmErrors() const noexcept;

private:
    struct State;
    std::unique_ptr<State> state_;
};

} // namespace audiohd::engine
