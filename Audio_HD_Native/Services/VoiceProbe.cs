using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Audio_HD.Services;

/// <summary>Graba unos segundos del micrófono original y del procesado a la vez para compararlos. Solo en memoria.</summary>
public sealed class VoiceProbe : IDisposable
{
    private byte[]? _raw, _clean;
    private WaveFormat? _rawFormat, _cleanFormat;
    private WasapiOut? _player;

    public bool HasRecording => _raw is { Length: > 0 } && _clean is { Length: > 0 };

    /// <param name="cable">Nombre de la salida de la ruta, por ejemplo "CABLE Input (VB-Audio Virtual Cable)".</param>
    public async Task RecordAsync(string microphoneId, string cable, int seconds)
    {
        Stop();
        using var devices = new MMDeviceEnumerator();
        var microphone = devices.GetDevice(microphoneId);
        string name = cable.Replace(" Input", " Output");
        var processed = devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).FirstOrDefault(d => d.FriendlyName == name)
            ?? throw new InvalidOperationException("No encuentro la salida del cable del micrófono.");
        var a = CaptureAsync(microphone, seconds);
        var b = CaptureAsync(processed, seconds);
        await Task.WhenAll(a, b);
        (_raw, _rawFormat) = a.Result;
        (_clean, _cleanFormat) = b.Result;
    }

    private static async Task<(byte[], WaveFormat)> CaptureAsync(MMDevice device, int seconds)
    {
        using var capture = new WasapiCapture(device);
        using var data = new MemoryStream();
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.DataAvailable += (_, e) => data.Write(e.Buffer, 0, e.BytesRecorded);
        capture.RecordingStopped += (_, e) => stopped.TrySetResult(e.Exception);
        capture.StartRecording();
        await Task.Delay(seconds * 1000);
        capture.StopRecording();
        if (await stopped.Task is { } error) throw error;
        return (data.ToArray(), capture.WaveFormat);
    }

    public void Play(bool processed, string? outputId)
    {
        Stop();
        if (!HasRecording) return;
        using var devices = new MMDeviceEnumerator();
        var output = string.IsNullOrEmpty(outputId)
            ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : devices.GetDevice(outputId);
        _player = new WasapiOut(output, AudioClientShareMode.Shared, true, 80);
        _player.Init(new RawSourceWaveStream(new MemoryStream(processed ? _clean! : _raw!), processed ? _cleanFormat! : _rawFormat!));
        _player.Play();
    }

    public void Stop()
    {
        _player?.Dispose();
        _player = null;
    }

    public void Dispose() => Stop();
}
