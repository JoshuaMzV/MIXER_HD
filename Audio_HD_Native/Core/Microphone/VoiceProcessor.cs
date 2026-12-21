using NAudio.Dsp;

namespace Audio_HD.Core.Microphone;

internal sealed record VoiceEqSettings(float HighPassHz, float BodyDb, float PresenceDb)
{
    public const float BodyHz = 220;
    public const float BodyQ = 1;
    public const float PresenceHz = 2600;
    public const float PresenceQ = 0.9f;
    public static readonly VoiceEqSettings Default = new(85, 0, 3);
}

internal sealed record VoiceDynamicsSettings(float Threshold);

internal sealed class VoiceProcessor
{
    public const float DefaultGateThreshold = 0.005623413f; // −45 dBFS
    private const float HysteresisPowerRatio = 0.501187f; // 3 dB
    private const float AttenuatedGain = 0.126f; // −18 dB
    private const float LimiterCeiling = 0.8912509f; // −1 dBFS
    private const float MakeupGain = 1.4125375f; // +3 dB
    private readonly BiQuadFilter _highPass;
    private readonly BiQuadFilter _body;
    private readonly BiQuadFilter _presence;
    private readonly int _sampleRate;
    private readonly int _holdFrames;
    private readonly float _openStep;
    private readonly float _closeStep;
    private readonly float _compressorAttack;
    private readonly float _compressorRelease;
    private readonly float _limiterRelease;
    private int _holdRemaining;
    private float _voicePower;
    private readonly float _rmsSmoothing;
    private float _gain = AttenuatedGain;
    private bool _previousClarity;
    private VoiceEqSettings _eq = VoiceEqSettings.Default;
    private float _compressorGain = 1;
    private float _limiterGain = 1;

    private readonly BackgroundSuppressor _background;

    public VoiceProcessor(int sampleRate)
    {
        _sampleRate = sampleRate;
        _background = new BackgroundSuppressor(sampleRate);
        _highPass = BiQuadFilter.HighPassFilter(sampleRate, _eq.HighPassHz, 0.707f);
        _body = BiQuadFilter.PeakingEQ(sampleRate, VoiceEqSettings.BodyHz, VoiceEqSettings.BodyQ, _eq.BodyDb);
        _presence = BiQuadFilter.PeakingEQ(sampleRate, VoiceEqSettings.PresenceHz, VoiceEqSettings.PresenceQ, _eq.PresenceDb);
        _holdFrames = sampleRate / 8;
        _rmsSmoothing = 1 - MathF.Exp(-1 / (sampleRate * 0.012f));
        _openStep = (1 - AttenuatedGain) / (sampleRate * 0.002f);
        _closeStep = (1 - AttenuatedGain) / (sampleRate * 0.22f);
        _compressorAttack = 1 - MathF.Exp(-1 / (sampleRate * 0.005f));
        _compressorRelease = 1 - MathF.Exp(-1 / (sampleRate * 0.10f));
        _limiterRelease = 1 - MathF.Exp(-1 / (sampleRate * 0.05f));
    }

    public float GateAttenuationDb => -20 * MathF.Log10(_gain);
    public float DynamicsReductionDb { get; private set; }

    public void Process(ReadOnlySpan<float> input, Span<float> output, bool reduceNoise, bool clarity,
        VoiceEqSettings? eq = null, float gateThreshold = DefaultGateThreshold, VoiceDynamicsSettings? dynamics = null, int backgroundLevel = 0)
    {
        eq ??= VoiceEqSettings.Default;
        if (clarity && _eq != eq)
        {
            _highPass.SetHighPassFilter(_sampleRate, eq.HighPassHz, 0.707f);
            _body.SetPeakingEq(_sampleRate, VoiceEqSettings.BodyHz, VoiceEqSettings.BodyQ, eq.BodyDb);
            _presence.SetPeakingEq(_sampleRate, VoiceEqSettings.PresenceHz, VoiceEqSettings.PresenceQ, eq.PresenceDb);
            if (_eq.BodyDb == 0) _body.ResetState();
            if (_eq.PresenceDb == 0) _presence.ResetState();
            _eq = eq;
        }

        if (clarity && !_previousClarity)
        {
            _highPass.ResetState();
            _body.ResetState();
            _presence.ResetState();
        }
        _previousClarity = clarity;

        if (!reduceNoise)
        {
            _holdRemaining = 0;
            _voicePower = 0;
            _gain = 1;
        }

        if (dynamics == null)
        {
            _compressorGain = 1;
            _limiterGain = 1;
            DynamicsReductionDb = 0;
        }

        if (backgroundLevel == 0) _background.Reset();
        float minimumGain = backgroundLevel switch { 1 => 0.63f, 2 => 0.40f, 3 => 0.25f, _ => 1 };

        if (!reduceNoise && !clarity && dynamics == null && backgroundLevel == 0)
        {
            input.CopyTo(output);
            return;
        }

        bool applyBody = clarity && eq.BodyDb != 0;
        bool applyPresence = clarity && eq.PresenceDb != 0;
        float thresholdPower = gateThreshold * gateThreshold;
        float lowestDynamicGain = 1;
        for (int i = 0; i < input.Length; i++)
        {
            float sample = input[i];
            if (clarity) sample = _highPass.Transform(sample);

            if (backgroundLevel > 0) sample = _background.Process(sample, minimumGain);

            if (reduceNoise)
            {
                // La envolvente RMS distingue un pico aislado de una señal sostenida.
                _voicePower += _rmsSmoothing * (sample * sample - _voicePower);
                if (_voicePower >= thresholdPower)
                    _holdRemaining = _holdFrames;
                else if (_holdRemaining > 0 && _voicePower < thresholdPower * HysteresisPowerRatio)
                    _holdRemaining--;

                // Por debajo del umbral, la ganancia cae gradualmente hasta −18 dB.
                float targetGain = _holdRemaining > 0 ? 1 : Math.Clamp(_voicePower / thresholdPower, AttenuatedGain, 1);
                _gain += Math.Clamp(targetGain - _gain, -_closeStep, _openStep);

                sample *= _gain;
            }

            if (applyBody) sample = _body.Transform(sample);
            if (applyPresence) sample = _presence.Transform(sample);
            if (dynamics != null)
            {
                sample = ApplyDynamics(sample, dynamics.Threshold);
                lowestDynamicGain = Math.Min(lowestDynamicGain, _compressorGain * _limiterGain);
            }
            output[i] = Math.Clamp(sample, -1, 1);
        }
        if (dynamics != null) DynamicsReductionDb = -20 * MathF.Log10(lowestDynamicGain);
    }

    private float ApplyDynamics(float sample, float threshold)
    {
        float peak = Math.Abs(sample);
        // Curva por amplitud con ataque y salida suaves, sin potencias por muestra.
        float desired = peak > threshold ? (threshold + (peak - threshold) / 3) / peak : 1;
        float speed = desired < _compressorGain ? _compressorAttack : _compressorRelease;
        _compressorGain += (desired - _compressorGain) * speed;
        sample *= _compressorGain * MakeupGain;

        peak = Math.Abs(sample);
        float limitGain = peak > LimiterCeiling ? LimiterCeiling / peak : 1;
        _limiterGain = Math.Min(limitGain, _limiterGain + (1 - _limiterGain) * _limiterRelease);
        return sample * _limiterGain;
    }
}

// Estima el fondo estable por bandas y conserva un piso de ganancia para evitar cortes.
internal sealed class BackgroundSuppressor(int sampleRate)
{
    private readonly float _bassCoefficient = Coefficient(sampleRate, 1 / (2 * MathF.PI * 250));
    private readonly float _trebleCoefficient = Coefficient(sampleRate, 1 / (2 * MathF.PI * 2800));
    private readonly float _powerCoefficient = Coefficient(sampleRate, 0.025f);
    private readonly float _floorRise = Coefficient(sampleRate, 12);
    private readonly float _floorFall = Coefficient(sampleRate, 0.18f);
    private readonly float _gainCoefficient = Coefficient(sampleRate, 0.04f);
    private float _bass, _lowMid;
    private Band _low, _mid, _high;

    private static float Coefficient(int rate, float seconds) => 1 - MathF.Exp(-1 / (rate * seconds));

    public void Reset()
    {
        _bass = _lowMid = 0;
        _low = _mid = _high = default;
    }

    public float Process(float sample, float minimumGain)
    {
        _bass += _bassCoefficient * (sample - _bass);
        _lowMid += _trebleCoefficient * (sample - _lowMid);
        return ProcessBand(_bass, ref _low, minimumGain)
            + ProcessBand(_lowMid - _bass, ref _mid, minimumGain)
            + ProcessBand(sample - _lowMid, ref _high, minimumGain);
    }

    private float ProcessBand(float sample, ref Band band, float minimumGain)
    {
        band.Power += _powerCoefficient * (sample * sample - band.Power);
        float delta = band.Power - band.Floor;
        band.Floor += (delta > 0 ? _floorRise : _floorFall) * delta;
        float noiseFraction = Math.Clamp(band.Floor / Math.Max(band.Power, 1e-10f), 0, 1);
        float targetReduction = (1 - minimumGain) * noiseFraction;
        band.Reduction += _gainCoefficient * (targetReduction - band.Reduction);
        return sample * (1 - band.Reduction);
    }

    private struct Band
    {
        public float Power;
        public float Floor;
        public float Reduction;
    }
}
