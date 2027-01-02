using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;

namespace Audio_HD.Services;

/// <summary>
/// Nivel en vivo de una salida y un micrófono, aunque no se esté grabando.
/// Lee el medidor de Windows; solo trabaja mientras una pantalla lo necesita.
/// </summary>
public sealed class LevelProbe : IDisposable
{
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _stop;
    private volatile float _output, _mic;
    private volatile string _outputId = "", _micId = "";

    /// <summary>Pico lineal, de 0 a 1.</summary>
    public float Output => _output;
    public float Mic => _mic;

    /// <summary>Id vacío: el dispositivo predeterminado de Windows. En el micrófono, null significa ninguno.</summary>
    public void Select(string? outputId, string? micId)
    {
        _outputId = outputId ?? "";
        _micId = micId ?? "-";
    }

    public void Run(bool on)
    {
        lock (_lock)
        {
            if (on == (_thread != null)) return;
            if (on)
            {
                _stop = false;
                _thread = new Thread(Loop) { IsBackground = true, Name = "LevelProbe" };
                _thread.Start();
                return;
            }
            _stop = true;
            _thread!.Join(1000);
            _thread = null;
            _output = _mic = 0;
        }
    }

    public void Dispose() => Run(false);

    private void Loop()
    {
        using var devices = new MMDeviceEnumerator();
        using var output = new Meter(devices, DataFlow.Render);
        using var mic = new Meter(devices, DataFlow.Capture);
        while (!_stop)
        {
            _output = output.Read(_outputId);
            _mic = _micId == "-" ? 0 : mic.Read(_micId);
            Thread.Sleep(33);
        }
    }

    /// <summary>De pico lineal a 0–1 en una escala de 60 dB.</summary>
    public static double Scale(double peak) => peak <= 0.001 ? 0 : Math.Clamp((20 * Math.Log10(peak) + 60) / 60, 0, 1);

    /// <summary>Sube al instante y baja poco a poco, para que se pueda leer.</summary>
    public static double Fall(double shown, double now) => now >= shown ? now : Math.Max(now, shown - 0.03);

    private sealed class Meter : IDisposable
    {
        private readonly MMDeviceEnumerator _devices;
        private readonly DataFlow _flow;
        private MMDevice? _device;
        private AudioClient? _keepAlive;
        private string _wanted = "\0";
        private long _checkAt;

        public Meter(MMDeviceEnumerator devices, DataFlow flow) => (_devices, _flow) = (devices, flow);

        public float Read(string id)
        {
            try
            {
                long now = Environment.TickCount64;
                // Cada segundo se vuelve a mirar por si cambió el predeterminado o se desconectó.
                if (id != _wanted || now >= _checkAt)
                {
                    _checkAt = now + 1000;
                    Open(id);
                }
                return _device?.AudioMeterInformation.MasterPeakValue ?? 0;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or UnauthorizedAccessException)
            {
                Close();
                return 0;
            }
        }

        private void Open(string id)
        {
            var next = id == "" ? _devices.GetDefaultAudioEndpoint(_flow, Role.Console) : _devices.GetDevice(id);
            if (id == _wanted && _device?.ID == next.ID)
            {
                next.Dispose();
                return;
            }
            Close();
            _wanted = id;
            _device = next;
            if (_flow != DataFlow.Capture) return;
            // Windows solo mide un micrófono si alguien lo tiene abierto. Se abre sin leer ni guardar el sonido.
            _keepAlive = _device.AudioClient;
            _keepAlive.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 1_000_000, 0, _keepAlive.MixFormat, Guid.Empty);
            _keepAlive.Start();
        }

        private void Close()
        {
            _wanted = "\0";
            try { _keepAlive?.Stop(); } catch (COMException) { }
            _keepAlive?.Dispose();
            _keepAlive = null;
            _device?.Dispose();
            _device = null;
        }

        public void Dispose() => Close();
    }
}
