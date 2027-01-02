using System;
using System.Linq;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace Audio_HD.Services;

/// <summary>
/// Espectro de lo que pasa por un cable, para dibujarlo detrás del ecualizador.
/// Solo escucha mientras el ecualizador está a la vista y no guarda el sonido.
/// </summary>
public sealed class SpectrumProbe : IDisposable
{
    public const int Bands = 96;
    private const int Order = 12, Size = 1 << Order;
    private readonly object _lock = new();
    private WasapiCapture? _capture;
    private string _device = "";
    private int _generation;
    private volatile float[]? _latest;

    public float[]? Latest => _latest;

    /// <param name="device">Principio del nombre de la salida del cable; vacío para dejar de escuchar.</param>
    public void Listen(string device)
    {
        if (device == _device) return;
        _device = device;
        _latest = null;
        int generation = ++_generation;
        // Abrir o cerrar un dispositivo puede tardar: nunca en el hilo de la interfaz.
        Task.Run(() =>
        {
            lock (_lock)
            {
                Close();
                if (device.Length == 0 || generation != _generation) return;
                try { Open(device, generation); }
                catch { Close(); /* Sin espectro el ecualizador funciona igual. */ }
            }
        });
    }

    private void Open(string name, int generation)
    {
        using var devices = new MMDeviceEnumerator();
        var device = devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .FirstOrDefault(d => d.FriendlyName.StartsWith(name, StringComparison.Ordinal));
        if (device == null) return;
        var capture = _capture = new WasapiCapture(device, false, 50);
        var format = capture.WaveFormat;
        if (format.BitsPerSample is not (16 or 32)) { Close(); return; }
        var ring = new float[Size];
        var smooth = new float[Bands];
        int next = 0, fresh = 0;
        capture.DataAvailable += (_, e) =>
        {
            int width = format.BitsPerSample / 8, frame = format.BlockAlign;
            for (int at = 0; at + frame <= e.BytesRecorded; at += frame)
            {
                float sum = 0;
                for (int c = 0; c < format.Channels; c++)
                    sum += width == 4 ? BitConverter.ToSingle(e.Buffer, at + c * 4) : BitConverter.ToInt16(e.Buffer, at + c * 2) / 32768f;
                ring[next] = sum / Math.Min(format.Channels, 2);
                next = (next + 1) % Size;
                fresh++;
            }
            if (fresh < format.SampleRate / 25 || generation != _generation) return;
            fresh = 0;
            _latest = Analyze(ring, next, format.SampleRate, smooth);
        };
        capture.StartRecording();
    }

    internal static float[] Analyze(float[] ring, int start, int rate, float[] smooth)
    {
        var data = new Complex[Size];
        for (int i = 0; i < Size; i++) data[i].X = ring[(start + i) % Size] * (float)FastFourierTransform.HannWindow(i, Size);
        FastFourierTransform.FFT(true, Order, data);
        double hz = (double)rate / Size;
        for (int b = 0; b < Bands; b++)
        {
            double low = 20 * Math.Pow(1000, (b - 0.5) / (Bands - 1)), high = 20 * Math.Pow(1000, (b + 0.5) / (Bands - 1));
            int from = Math.Clamp((int)Math.Round(low / hz), 1, Size / 2 - 1), to = Math.Clamp((int)Math.Round(high / hz), from, Size / 2 - 1);
            float power = 0;
            for (int k = from; k <= to; k++) power = Math.Max(power, data[k].X * data[k].X + data[k].Y * data[k].Y);
            // Los agudos llevan menos energía: 3 dB por octava los deja a la vista. El fondo queda en -84 dB.
            double db = 10 * Math.Log10(power * 16 + 1e-12) + 3 * Math.Log2(Math.Max(low, 20) / 1000);
            float level = (float)Math.Clamp((db + 84) / 84, 0, 1);
            smooth[b] = level > smooth[b] ? level : Math.Max(level, smooth[b] - 0.03f);
        }
        return (float[])smooth.Clone();
    }

    private void Close()
    {
        var old = _capture;
        _capture = null;
        try { old?.Dispose(); } catch { }
    }

    public void Dispose() => Listen("");
}
