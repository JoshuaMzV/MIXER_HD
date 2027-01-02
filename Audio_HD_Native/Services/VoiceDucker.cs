using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Audio_HD.Core.AudioSession;

namespace Audio_HD.Services;

/// <summary>
/// Baja la música o el navegador mientras alguien habla. Corre en su propio hilo, así que sigue
/// funcionando con la ventana minimizada o en otra pantalla.
/// </summary>
public sealed class VoiceDucker : IDisposable
{
    private const int PeriodMs = 33, HoldMs = 900, VoiceTicks = 3;
    private readonly EngineService _engine;
    private readonly WindowsAudioSessionManager _sessions;
    private readonly AppChannels _channels;
    private readonly Timer _timer;
    private readonly object _lock = new();
    // Volumen elegido por el usuario para cada programa que está bajado. Windows recuerda el volumen de
    // cada programa: si se cerrara a medias, volvería bajito. Por eso también se guarda en disco.
    private readonly Dictionary<string, float> _wanted = [];
    private readonly string _file;
    private bool _music, _browser, _ownVoice, _disposed;
    private float _level = 0.4f, _gain = 1;
    private int _heard;
    private long _holdUntil;

    public VoiceDucker(EngineService engine, WindowsAudioSessionManager sessions, AppChannels channels, string folder)
    {
        (_engine, _sessions, _channels) = (engine, sessions, channels);
        _file = Path.Combine(folder, "duck.json");
        try
        {
            if (File.Exists(_file))
                foreach (var (name, volume) in JsonSerializer.Deserialize<Dictionary<string, float>>(File.ReadAllText(_file)) ?? [])
                    _wanted[name] = volume;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        _timer = new Timer(_ => Tick());
    }

    public bool ChatRouteActive { get; set; }
    public bool Ducking { get { lock (_lock) return _gain < 1; } }

    public void Configure(bool music, bool browser, bool ownVoice, double percent)
    {
        lock (_lock)
        {
            if (_disposed) return;
            (_music, _browser, _ownVoice, _level) = (music, browser, ownVoice, (float)Math.Clamp(percent / 100, 0, 1));
            Schedule();
        }
    }

    /// <summary>El volumen que el usuario eligió, aunque ahora esté bajado.</summary>
    public float Volume(CachedSessionTrack s)
    {
        lock (_lock) if (_wanted.TryGetValue(s.ProcessName, out float wanted)) return wanted;
        return s.VolumeControl?.Volume ?? -1;
    }

    public void SetVolume(CachedSessionTrack s, float volume)
    {
        lock (_lock)
        {
            if (s.VolumeControl == null) return;
            if (_wanted.ContainsKey(s.ProcessName))
            {
                _wanted[s.ProcessName] = volume;
                volume *= GainFor(s.ProcessName);
            }
            s.VolumeControl.Volume = volume;
        }
    }

    private float GainFor(string process) => _channels.Of(process) switch
    {
        "music" when _music => _gain,
        "browser" when _browser => _gain,
        _ => 1
    };

    private void Schedule()
    {
        if (_disposed) return;
        // Apagado no gasta nada; con un volumen pendiente de devolver basta mirar de vez en cuando.
        int next = _music || _browser || _gain < 1 ? PeriodMs : _wanted.Count > 0 ? 1000 : Timeout.Infinite;
        _timer.Change(next, Timeout.Infinite);
    }

    private bool SomeoneTalks(IReadOnlyList<CachedSessionTrack> sessions)
    {
        bool meters = _engine.TryReadMeters(out var m);
        if (meters && _ownVoice && _engine.CurrentState.MicRoute.Active && m.MicVoice > 0.6f && m.MicOutputDb > -45) return true;
        if (meters && ChatRouteActive) return m.ChatOutputPeak > 0.03f;
        // Sin el canal Chat se escucha directamente a Discord y similares.
        foreach (var s in _channels.Pick(sessions, "chat"))
            try { if (s.MeterControl?.MasterPeakValue > 0.03f) return true; } catch { }
        return false;
    }

    private void Tick()
    {
        lock (_lock)
        {
            if (_disposed) return;
            try { Update(); }
            catch { /* Un programa cerró su audio entre dos repasos: se reintenta en el siguiente. */ }
            Schedule();
        }
    }

    private void Update()
    {
        var sessions = _sessions.Sessions;
        long now = Environment.TickCount64;
        // Unos cuantos repasos seguidos: una tecla o un aviso corto no baja la música.
        _heard = (_music || _browser) && SomeoneTalks(sessions) ? _heard + 1 : 0;
        if (_heard >= VoiceTicks) _holdUntil = now + HoldMs;
        float target = now < _holdUntil && (_music || _browser) ? _level : 1;
        // Baja en un cuarto de segundo y vuelve en poco más de uno.
        _gain = target < _gain ? Math.Max(target, _gain - 0.12f) : Math.Min(target, _gain + 0.02f);
        if (_gain >= 1 && _wanted.Count == 0) return;

        bool changed = false;
        foreach (var app in sessions.Where(s => s.VolumeControl != null).GroupBy(s => s.ProcessName))
        {
            float gain = GainFor(app.Key);
            if (!_wanted.TryGetValue(app.Key, out float wanted))
            {
                if (gain >= 1) continue;
                wanted = -1;
                foreach (var s in app) try { wanted = Math.Max(wanted, s.VolumeControl!.Volume); } catch { }
                if (wanted < 0) continue;
                _wanted[app.Key] = wanted;
                changed = true;
            }
            bool applied = false;
            foreach (var s in app)
                try
                {
                    if (Math.Abs(s.VolumeControl!.Volume - wanted * gain) > 0.001f) s.VolumeControl.Volume = wanted * gain;
                    applied = true;
                }
                catch { }
            if (gain >= 1 && applied) changed |= _wanted.Remove(app.Key);
        }
        if (changed) Save();
    }

    private void Save()
    {
        try
        {
            if (_wanted.Count == 0) File.Delete(_file);
            else File.WriteAllText(_file, JsonSerializer.Serialize(_wanted));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _music = _browser = false;
            _gain = 1;
            try { Update(); } catch { }
            _disposed = true;
        }
        _timer.Dispose();
    }
}
