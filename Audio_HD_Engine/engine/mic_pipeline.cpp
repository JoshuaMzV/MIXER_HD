#include "mic_pipeline.hpp"

#include <audiohd/dsp.hpp>
#include <api/audio/audio_processing.h>
#include <api/audio/builtin_audio_processing_builder.h>
#include <api/environment/environment_factory.h>
extern "C" {
#include <rnnoise.h>
}

#include <algorithm>
#include <cmath>
#include <stdexcept>

namespace audiohd::engine {
namespace {

ChainSettings postSettings(const MicSettings& mic) {
    ChainSettings settings;
    settings.kind = ChainKind::microphone;
    // La EQ vocal (corte de graves, cuerpo 220 Hz, presencia 2.6 kHz) vive en MicPipeline::State
    // para poder actualizarse en vivo por IPC sin reconstruir Chain ni asignar memoria.
    settings.eqCount = 0;
    settings.compressor = mic.compressor;
    settings.limiter = mic.limiter;
    settings.voice = {-20, 3, 6, 5, 80, 10};
    return settings;
}

auto makeApm() {
    webrtc::AudioProcessing::Config config;
    config.pipeline.maximum_internal_processing_rate = micRate;
    config.gain_controller2.enabled = true;
    auto& agc = config.gain_controller2.adaptive_digital;
    agc.enabled = true;
    agc.headroom_db = 18;
    agc.initial_gain_db = 0;
    agc.max_gain_db = 12;
    agc.max_output_noise_level_dbfs = -55;
    config.gain_controller2.input_volume_controller.enabled = false;
    auto apm = webrtc::BuiltinAudioProcessingBuilder(config).Build(webrtc::CreateEnvironment());
    if (!apm) throw std::runtime_error("No se pudo inicializar WebRTC AGC2");
    return apm;
}

} // namespace

struct MicPipeline::State {
    explicit State(MicSettings config)
        : settings(config),
          highPass(BiquadCoefficients::design({FilterType::highPass, std::clamp(config.highPassHz, 60.0f, 160.0f)}, micRate)),
          eqBody(BiquadCoefficients::design({FilterType::peak, 220.0, 0.85, std::clamp(config.bodyDb, -6.0f, 6.0f)}, micRate)),
          eqPresence(BiquadCoefficients::design({FilterType::peak, 2600.0, 1.0, std::clamp(config.presenceDb, -6.0f, 6.0f)}, micRate)),
          gate(micRate, 1, config.threshold, 40, config.gateHoldMs, 200, true),
          post(micRate, 1, postSettings(config)),
          trim(micRate, 20, 1), denoiser(config.rnnoise ? rnnoise_create(nullptr) : nullptr, rnnoise_destroy),
          apm(config.agc ? makeApm() : nullptr) {
        if (config.rnnoise && !denoiser) throw std::runtime_error("No se pudo inicializar RNNoise");
        if (apm) {
            // El primer ProcessStream prepara la configuración de búferes fuera del bucle WASAPI.
            float* output = work.data();
            const float* input = work.data();
            if (apm->ProcessStream(&input, format, format, &output) != 0)
                throw std::runtime_error("WebRTC rechazó el formato de micrófono a 48 kHz mono");
        }
    }

    MicSettings settings;
    Biquad highPass;
    Biquad eqBody;
    Biquad eqPresence;
    Gate gate;
    Chain post;
    ParamSmoother trim;
    std::unique_ptr<DenoiseState, decltype(&rnnoise_destroy)> denoiser;
    decltype(makeApm()) apm;
    const webrtc::StreamConfig format{micRate, 1};
    std::array<float, blockSize> work{};
    unsigned errors = 0;
    float noiseFloor = 0;
};

MicPipeline::MicPipeline(MicSettings settings) : state_(std::make_unique<State>(settings)) {}
MicPipeline::~MicPipeline() = default;

void MicPipeline::process(MicBlock& block, float externalVoiceProb) noexcept {
    const auto control = _mm_getcsr();
    _mm_setcsr(control | 0x8040u);
    auto& s = *state_;
    for (auto& x : block.samples) {
        const auto finite = std::isfinite(x) ? std::clamp(x, -1.0f, 1.0f) : 0.0f;
        const double filtered = s.settings.eqEnabled ? s.highPass.process(finite) : finite;
        x = std::clamp(static_cast<float>(filtered) * s.trim.next(), -1.0f, 1.0f);
    }
    if (s.settings.gate && s.noiseFloor == 0) {
        // El primer bloque del denoiser todavía contiene su relleno de arranque.
        // Se estima el nivel inicial con muestras reales para no tomar ese cero como fondo.
        float initialPower = 0;
        for (float x : block.samples) initialPower += x * x;
        s.noiseFloor = initialPower * (0.18f / blockSize);
    }
    float voiceProbability = 1;
    if (s.denoiser) {
        for (unsigned i = 0; i < blockSize; ++i) s.work[i] = block.samples[i] * 32768.0f;
        voiceProbability = rnnoise_process_frame(s.denoiser.get(), s.work.data(), s.work.data());
        for (unsigned i = 0; i < blockSize; ++i) block.samples[i] = s.work[i] * (1.0f / 32768.0f);
    } else if (externalVoiceProb >= 0.0f) {
        voiceProbability = externalVoiceProb;
    }
    bool voice = true;
    if (s.settings.gate && (s.denoiser || externalVoiceProb >= 0.0f)) {
        float power = 0;
        for (float x : block.samples) power += x * x;
        power /= blockSize;
        // El VAD puede confundir un ventilador tonal con voz. Exigir contraste con
        // el fondo lento evita volver a abrir el gate en ese ruido estacionario.
        const auto adaptation = power < s.noiseFloor ? 0.2f :
            (power <= 8 * s.noiseFloor ? 0.035f : 0.0006f);
        s.noiseFloor += adaptation * (power - s.noiseFloor);
        if (externalVoiceProb >= 0.0f) {
            voice = (voiceProbability >= 0.35f) || (power > 8 * s.noiseFloor);
        } else {
            voice = power > 4 * s.noiseFloor && (voiceProbability >= 0.40f || power > 8 * s.noiseFloor);
        }
    }
    if (s.apm) {
        const float* input = block.samples.data();
        float* output = s.work.data();
        if (s.apm->ProcessStream(&input, s.format, s.format, &output) == 0)
            block.samples = s.work;
        else
            ++s.errors;
    }
    if (s.settings.gate)
        for (auto& x : block.samples) s.gate.process(&x, voice);
    if (s.settings.eqEnabled) {
        for (auto& x : block.samples) {
            x = static_cast<float>(s.eqPresence.process(s.eqBody.process(x)));
        }
    }
    s.post.process(block.samples.data(), block.samples.data(), block.samples.size());
    if (block.qpc100ns) {
        const auto delay = static_cast<std::uint64_t>(latencyFrames()) * 10000000 / micRate;
        block.qpc100ns = block.qpc100ns > delay ? block.qpc100ns - delay : 0;
    }
    _mm_setcsr(control);
}

void MicPipeline::apply(Parameter parameter) noexcept {
    if (!std::isfinite(parameter.value)) return;
    auto& s = *state_;
    switch (parameter.id) {
    case ParameterId::threshold: s.gate.setThreshold(std::clamp(parameter.value, -70.0f, -15.0f)); break;
    case ParameterId::trim: s.trim.setTarget(dbToGain(std::clamp(parameter.value, -12.0f, 12.0f))); break;
    case ParameterId::gateHold: s.gate.setHold(std::clamp(parameter.value, 0.0f, 1000.0f)); break;
    case ParameterId::bypass: s.post.setBypass(parameter.value != 0); break;
    case ParameterId::eqEnabled: s.settings.eqEnabled = (parameter.value != 0); break;
    case ParameterId::highPassHz: {
        const float hz = std::clamp(parameter.value, 60.0f, 160.0f);
        s.settings.highPassHz = hz;
        s.highPass.setCoefficients(BiquadCoefficients::design({FilterType::highPass, hz}, micRate));
        break;
    }
    case ParameterId::bodyDb: {
        const float db = std::clamp(parameter.value, -6.0f, 6.0f);
        s.settings.bodyDb = db;
        s.eqBody.setCoefficients(BiquadCoefficients::design({FilterType::peak, 220.0, 0.85, db}, micRate));
        break;
    }
    case ParameterId::presenceDb: {
        const float db = std::clamp(parameter.value, -6.0f, 6.0f);
        s.settings.presenceDb = db;
        s.eqPresence.setCoefficients(BiquadCoefficients::design({FilterType::peak, 2600.0, 1.0, db}, micRate));
        break;
    }
    }
}

unsigned MicPipeline::latencyFrames() const noexcept {
    const auto& s = *state_;
    return (s.denoiser ? 2 * blockSize : 0) + (s.settings.gate ? s.gate.latencyFrames() : 0) + s.post.latencyFrames();
}

unsigned MicPipeline::apmErrors() const noexcept { return state_->errors; }

} // namespace audiohd::engine
