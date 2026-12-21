using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Audio_HD.Core.Microphone;

public sealed record MicrophoneDevice(string Id, string Name);

public sealed class MicrophoneCaptureService : IDisposable
{
    public const int MaxRecordingSeconds = 8;
    private const int SampleRate = 48000;
    private static readonly WaveFormat TrialFormat = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1);

    private readonly object _transition = new();
    private volatile Take? _take;
    private volatile WasapiRecorder? _recorder;
    private MMDevice? _inputDevice;
    private Timer? _captureTimeout;
    private volatile WasapiPlayer? _player;
    private MMDevice? _outputDevice;
    private volatile MonitorPlayback? _monitor;
    private volatile float _monitorGain = 0.12589254f; // −18 dB
    private volatile string? _lastError;
    private volatile int _backgroundLevel;
    public void SetBackgroundLevel(int level) => _backgroundLevel = Math.Clamp(level, 0, 3);

    private volatile bool _reduceNoise = true;
    private volatile float _gateThreshold = VoiceProcessor.DefaultGateThreshold;
    private volatile bool _clarity = true;
    private volatile VoiceEqSettings _equalizer = VoiceEqSettings.Default;
    private volatile VoiceDynamicsSettings? _dynamics;
    private bool _disposed;

    public bool NoiseReductionEnabled { get => _reduceNoise; set => _reduceNoise = value; }
    public void SetGateThreshold(int db) => _gateThreshold = MathF.Pow(10, Math.Clamp(db, -65, -20) / 20f);
    public float GateAttenuationDb => _monitor?.GateAttenuationDb ?? _take?.GateAttenuationDb ?? 0;
    public float DynamicsReductionDb => _monitor?.DynamicsReductionDb ?? _take?.DynamicsReductionDb ?? 0;
    public bool DynamicsEnabled => _dynamics != null;
    public void SetDynamics(bool enabled, int thresholdDb) =>
        _dynamics = enabled ? new VoiceDynamicsSettings(MathF.Pow(10, Math.Clamp(thresholdDb, -30, -8) / 20f)) : null;
    public bool IsMonitoring => _monitor != null;
    public bool IsRouting => _monitor?.ToApps == true;
    public string? MonitorOutput => _monitor?.OutputName;
    public string? VirtualMicrophoneName => _monitor?.AppInputName;
    public void SetMonitorLevel(int db)
    {
        _monitorGain = MathF.Pow(10, Math.Clamp(db, -36, -6) / 20f);
        if (_monitor is { ToApps: false } monitor) monitor.Gain = _monitorGain;
    }
    public bool ClarityEnabled { get => _clarity; set => _clarity = value; }
    internal VoiceEqSettings Equalizer { get => _equalizer; set => _equalizer = value; }
    public bool IsRecording => _recorder != null && !IsMonitoring;
    public bool IsPlaying => _player != null && !IsMonitoring;
    public bool HasRecording => _take is { Count: > 0 };
    public double CapturedSeconds => (_take?.Count ?? 0) / (double)SampleRate;
    public float InputPeak => _monitor is { } monitor ? monitor.Peak : _take?.InputPeak ?? 0;
    public float OutputPeak => _monitor?.OutputPeak ?? _take?.OutputPeak ?? 0;
    public bool InputClipped => _monitor is { } monitor ? monitor.Peak >= 0.999f : _take?.InputClipped ?? false;
    public string? LastError => _lastError;

    public static IReadOnlyList<MicrophoneDevice> GetDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        using var preferred = enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications, out var communications)
            ? communications
            : enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia, out var multimedia) ? multimedia : null;
        string? preferredId = preferred?.ID;
        var devices = new List<MicrophoneDevice>(endpoints.Count);

        foreach (var endpoint in endpoints)
        {
            using (endpoint)
            {
                var device = new MicrophoneDevice(endpoint.ID, endpoint.FriendlyName);
                if (device.Id == preferredId) devices.Insert(0, device);
                else devices.Add(device);
            }
        }

        return devices;
    }

    public void Start(string deviceId)
    {
        lock (_transition)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_recorder != null) return;
            ReleasePlayback();
            _lastError = null;

            using var enumerator = new MMDeviceEnumerator();
            var previousTake = _take;
            var take = new Take();
            try
            {
                _take = take;
                var recorder = OpenRecorder(enumerator, deviceId);
                recorder.StartRecording();
                _captureTimeout = new Timer(StopTimedOutCapture, recorder,
                    TimeSpan.FromSeconds(MaxRecordingSeconds + 1), Timeout.InfiniteTimeSpan);
            }
            catch
            {
                ReleaseCapture();
                _take = previousTake;
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_transition) CompleteCapture(null);
    }

    public void StartMonitor(string deviceId, bool toApps = false)
    {
        lock (_transition)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_recorder != null || _player != null) return;
            _lastError = null;
            using var enumerator = new MMDeviceEnumerator();
            try
            {
                string? appInputName = null;
                _outputDevice = toApps ? OpenVirtualCable(enumerator, deviceId, out appInputName)
                    : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var monitor = new MonitorPlayback(this, _outputDevice.FriendlyName, appInputName)
                    { Gain = toApps ? 1 : _monitorGain };
                _monitor = monitor;
                var recorder = OpenRecorder(enumerator, deviceId);
                _player = new WasapiPlayerBuilder()
                    .WithDevice(_outputDevice)
                    .WithSharedMode()
                    .WithEventSync()
                    .WithLatency(30)
                    .Build();
                _player.PlaybackStopped += OnPlaybackStopped;
                _player.Init(monitor);
                recorder.StartRecording();
                _player.Play();
            }
            catch
            {
                ReleaseCapture();
                ReleasePlayback();
                throw;
            }
        }
    }

    private static bool IsVoicemeeter(MMDevice device) =>
        device.DeviceFriendlyName.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase);

    private static bool IsVbCable(MMDevice device) =>
        device.DeviceFriendlyName.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);

    private static MMDevice OpenVirtualCable(MMDeviceEnumerator enumerator, string sourceId, out string? captureName)
    {
        using var source = enumerator.GetDevice(sourceId);
        if (IsVoicemeeter(source) || IsVbCable(source))
            throw new InvalidOperationException("Selecciona tu micrófono físico para evitar un bucle de audio.");

        using var outputs = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        string? voicemeeterId = null;
        string? cableId = null;
        foreach (var device in outputs)
        {
            using (device)
            {
                if (IsVoicemeeter(device) &&
                    device.FriendlyName.StartsWith("Voicemeeter Input", StringComparison.OrdinalIgnoreCase))
                    voicemeeterId ??= device.ID;
                else if (IsVbCable(device) &&
                    device.FriendlyName.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase))
                    cableId ??= device.ID;
            }
        }

        string? outputId = voicemeeterId ?? cableId;
        if (outputId == null)
            throw new InvalidOperationException("Windows no detecta Voicemeeter Input ni CABLE Input. Habilita uno de esos dispositivos de reproducción.");

        foreach (var role in new[] { Role.Multimedia, Role.Communications, Role.Console })
        {
            if (!enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, role, out var output)) continue;
            using (output)
                if (output.ID == outputId)
                    throw new InvalidOperationException("Elige otra salida para Windows y reserva esta entrada virtual para tu voz.");
        }

        captureName = voicemeeterId != null ? "Voicemeeter Out B1 (Voicemeeter Output)" : "CABLE Output";
        return enumerator.GetDevice(outputId);
    }

    private WasapiRecorder OpenRecorder(MMDeviceEnumerator enumerator, string deviceId)
    {
        _inputDevice = enumerator.GetDevice(deviceId);
        if (_inputDevice.DataFlow != DataFlow.Capture || _inputDevice.State != DeviceState.Active)
            throw new InvalidOperationException("El dispositivo de entrada ya no está disponible.");

        var builder = new WasapiRecorderBuilder()
            .WithDevice(_inputDevice)
            .WithSharedMode()
            .WithEventSync()
            .WithFormat(TrialFormat);
        if (IsMonitoring) builder.WithBufferLength(30);
        var recorder = builder.Build();
        _recorder = recorder;
        recorder.DataAvailable += OnCaptureData;
        recorder.RecordingStopped += OnRecordingStopped;
        return recorder;
    }

    public void PlayRecording(bool processed)
    {
        lock (_transition)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_recorder != null) throw new InvalidOperationException("Detén la captura para escuchar la prueba.");
            var take = _take;
            if (take == null || take.Count == 0) throw new InvalidOperationException("Primero graba una prueba.");

            ReleasePlayback();
            _lastError = null;
            using var enumerator = new MMDeviceEnumerator();
            try
            {
                _outputDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var player = new WasapiPlayerBuilder()
                    .WithDevice(_outputDevice)
                    .WithSharedMode()
                    .WithEventSync()
                    .Build();

                _player = player;
                player.PlaybackStopped += OnPlaybackStopped;
                if (processed)
                {
                    var processor = new VoiceProcessor(SampleRate);
                    processor.Process(take.Original.AsSpan(0, take.Count), take.Processed, NoiseReductionEnabled, ClarityEnabled, _equalizer, _gateThreshold, _dynamics, _backgroundLevel);
                }

                player.Init(new TrialPlayback(processed ? take.Processed : take.Original, take.Count));
                player.Play();
            }
            catch
            {
                ReleasePlayback();
                throw;
            }
        }
    }

    public void StopPlayback()
    {
        lock (_transition)
        {
            if (IsMonitoring) CompleteCapture(null);
            else ReleasePlayback();
        }
    }

    private void OnCaptureData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        if (_monitor is { } monitor)
        {
            monitor.Add(buffer);
            return;
        }

        var recorder = _recorder;
        var take = _take;
        if (recorder == null || take == null) return;

        var input = MemoryMarshal.Cast<byte, float>(buffer);
        int offset = take.Count;
        int length = Math.Min(input.Length, take.Original.Length - offset);
        if (length == 0) return;
        var original = take.Original.AsSpan(offset, length);
        var processed = take.Processed.AsSpan(offset, length);

        float inputPeak = 0;
        if ((flags & AudioClientBufferFlags.Silent) == 0)
        {
            for (int i = 0; i < length; i++)
            {
                float sample = input[i];
                sample = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
                original[i] = sample;
                inputPeak = Math.Max(inputPeak, Math.Abs(sample));
            }
        }

        take.Processor.Process(original, processed, NoiseReductionEnabled, ClarityEnabled, _equalizer, _gateThreshold, _dynamics, _backgroundLevel);
        take.GateAttenuationDb = take.Processor.GateAttenuationDb;
        take.DynamicsReductionDb = take.Processor.DynamicsReductionDb;
        float outputPeak = 0;
        foreach (float sample in processed) outputPeak = Math.Max(outputPeak, Math.Abs(sample));

        take.InputPeak = inputPeak;
        take.OutputPeak = outputPeak;
        if (inputPeak >= 0.999f) take.InputClipped = true;
        take.Count = offset + length;
        if (take.Count == take.Original.Length) recorder.StopRecording();
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs args)
    {
        // La liberación espera al hilo WASAPI. Se agenda fuera de su callback.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_transition)
            {
                if (sender == null || !ReferenceEquals(sender, _recorder)) return;
                CompleteCapture(args.Exception?.Message);
            }
        });
    }

    private void StopTimedOutCapture(object? recorder)
    {
        lock (_transition)
        {
            if (!ReferenceEquals(recorder, _recorder)) return;
            // El reloj también limita una entrada que deje de entregar bloques.
            string? error = _take?.Count == SampleRate * MaxRecordingSeconds
                ? null : "La entrada dejó de entregar señal a tiempo.";
            CompleteCapture(error);
        }
    }

    private void CompleteCapture(string? error)
    {
        if (error != null) _lastError = $"Se interrumpió la captura. {error}";
        bool monitoring = IsMonitoring;
        ReleaseCapture();
        if (monitoring) ReleasePlayback();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs args)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_transition)
            {
                if (sender == null || !ReferenceEquals(sender, _player)) return;
                if (args.Exception != null) _lastError = $"Se interrumpió la reproducción. {args.Exception.Message}";
                if (IsMonitoring) CompleteCapture(null);
                else ReleasePlayback();
            }
        });
    }

    private void ReleaseCapture()
    {
        _captureTimeout?.Dispose();
        _captureTimeout = null;
        var recorder = _recorder;
        var device = _inputDevice;
        _inputDevice = null;
        try
        {
            using (device)
            {
                if (recorder != null)
                {
                    recorder.DataAvailable -= OnCaptureData;
                    recorder.RecordingStopped -= OnRecordingStopped;
                    recorder.Dispose();
                }
            }
        }
        catch (Exception ex) { _lastError ??= $"No se pudo liberar la entrada. {ex.Message}"; }
        finally
        {
            _recorder = null;
            _monitor = null;
        }
    }

    private void ReleasePlayback()
    {
        var player = _player;
        var device = _outputDevice;
        _outputDevice = null;
        try
        {
            using (device)
            {
                if (player != null)
                {
                    player.PlaybackStopped -= OnPlaybackStopped;
                    player.Dispose();
                }
            }
        }
        catch (Exception ex) { _lastError ??= $"No se pudo liberar la salida. {ex.Message}"; }
        finally
        {
            _player = null;
        }
    }

    public void Dispose()
    {
        lock (_transition)
        {
            if (_disposed) return;
            _disposed = true;
            try { ReleaseCapture(); }
            finally
            {
                _take = null;
                ReleasePlayback();
            }
        }
    }

    private sealed class Take
    {
        public readonly float[] Original = new float[SampleRate * MaxRecordingSeconds];
        public readonly float[] Processed = new float[SampleRate * MaxRecordingSeconds];
        public readonly VoiceProcessor Processor = new(SampleRate);
        public volatile int Count;
        public volatile float InputPeak;
        public volatile float OutputPeak;
        public volatile bool InputClipped;
        public volatile float GateAttenuationDb;
        public volatile float DynamicsReductionDb;
    }

    private sealed class MonitorPlayback(MicrophoneCaptureService owner, string outputName, string? appInputName) : IWaveProvider
    {
        public volatile float Gain;
        public volatile float Peak;
        public volatile float OutputPeak;
        public volatile float GateAttenuationDb;
        public volatile float DynamicsReductionDb;
        private readonly VoiceProcessor _processor = new(SampleRate);
        private readonly BufferedWaveProvider _buffer = new(TrialFormat, TimeSpan.FromMilliseconds(100))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };

        public string OutputName { get; } = outputName;
        public string? AppInputName { get; } = appInputName;
        public bool ToApps => AppInputName != null;
        public WaveFormat WaveFormat => TrialFormat;

        public void Add(ReadOnlySpan<byte> buffer) => _buffer.AddSamples(buffer);

        public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public int Read(Span<byte> buffer)
        {
            int count = _buffer.Read(buffer);
            var samples = MemoryMarshal.Cast<byte, float>(buffer[..count]);
            float peak = 0;
            foreach (ref float sample in samples)
            {
                sample = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
                peak = Math.Max(peak, Math.Abs(sample));
            }

            // F4: el DSP de micrófono se ejecuta en el motor nativo C++ (AudioHD.Engine); aquí solo se mide pico.
            float gain = Gain;
            float outputPeak = 0;
            foreach (ref float sample in samples)
            {
                sample *= gain;
                outputPeak = Math.Max(outputPeak, Math.Abs(sample));
            }

            Peak = peak;
            OutputPeak = outputPeak;
            GateAttenuationDb = 0f;
            DynamicsReductionDb = 0f;
            return count;
        }
    }

    private sealed class TrialPlayback(float[] samples, int sampleCount) : IWaveProvider
    {
        private int _position;

        public WaveFormat WaveFormat => TrialFormat;

        public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public int Read(Span<byte> buffer)
        {
            var source = MemoryMarshal.AsBytes(samples.AsSpan(0, sampleCount))[_position..];
            int length = Math.Min(buffer.Length, source.Length);
            source[..length].CopyTo(buffer);
            _position += length;
            return length;
        }
    }
}
