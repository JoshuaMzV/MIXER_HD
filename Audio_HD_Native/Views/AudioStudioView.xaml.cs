using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Audio_HD.Controls;
using Audio_HD.Core.AudioSession;
using Audio_HD.Core.Engine;
using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.Views;

/// <summary>
/// Mixer y opciones de cada canal. Juego, micrófono y chat se controlan en el motor;
/// música, navegador, sistema y master, con el volumen que Windows da a cada programa.
/// </summary>
public partial class AudioStudioView : UserControl
{

    private static readonly Dictionary<string, (string Preset, string Note, (string Name, double Value)[] Values)> GamePresets = new()
    {
        ["steps"] = ("competitive-fps", "Pasos al frente. Buen punto de partida para shooters.",
            [("footsteps", 75), ("ambience", 45), ("direction", 40), ("clarity", 30), ("bass", 40), ("gunshots", 45), ("punch", 0), ("jumpscare", 45)]),
        ["focus"] = ("competitive-fps", "Vacío alrededor: queda lo que se mueve y de qué lado viene.",
            [("footsteps", 50), ("ambience", 80), ("direction", 45), ("clarity", 20), ("bass", 55), ("gunshots", 55), ("punch", 0), ("jumpscare", 60)]),
        ["cinema"] = ("immersive", "Ambiente y golpe, sin estruendos que asusten.",
            [("footsteps", 0), ("ambience", 0), ("direction", 15), ("clarity", 15), ("bass", 0), ("gunshots", 30), ("punch", 45), ("jumpscare", 30)]),
        ["flat"] = ("music-flat", "El sonido del juego como viene.",
            [("footsteps", 0), ("ambience", 0), ("direction", 0), ("clarity", 0), ("bass", 0), ("gunshots", 0), ("punch", 0), ("jumpscare", 0)])
    };

    private static readonly Dictionary<string, string> ChatNotes = new()
    {
        ["chat-natural"] = "Sin cambios: solo quita el retumbo por debajo de la voz.",
        ["chat-studio"] = "Voz más llena y pareja, como en un pódcast.",
        ["chat-radio"] = "Banda angosta y algo de saturación, como un intercomunicador."
    };

    private static readonly Dictionary<string, EqBand[]> VoiceCurves = new()
    {
        ["Plana"] = [],
        ["Cálida"] = [new() { Type = "ls", Frequency = 180, Gain = 3, Q = 0.7 }, new() { Frequency = 420, Gain = -2, Q = 1.1 }, new() { Type = "hs", Frequency = 9000, Gain = -1.5, Q = 0.7 }],
        ["Clara"] = [new() { Frequency = 320, Gain = -3, Q = 1 }, new() { Frequency = 3200, Gain = 3, Q = 0.9 }, new() { Type = "hs", Frequency = 9500, Gain = 3, Q = 0.7 }],
        ["Radio"] = [new() { Type = "hp", Frequency = 350, Q = 0.9 }, new() { Frequency = 1800, Gain = 6, Q = 0.9 }, new() { Type = "lp", Frequency = 3400, Q = 0.9 }]
    };
    private static readonly Dictionary<string, EqBand[]> GameCurves = new()
    {
        ["Plana"] = [],
        ["Pasos"] = [new() { Type = "ls", Frequency = 120, Gain = -6, Q = 0.7 }, new() { Frequency = 2600, Gain = 4, Q = 0.8 }, new() { Frequency = 6500, Gain = -2, Q = 1.4 }],
        ["Sin caja"] = [new() { Frequency = 380, Gain = -4, Q = 0.9 }, new() { Type = "hs", Frequency = 9000, Gain = 2.5, Q = 0.7 }],
        ["Suave"] = [new() { Frequency = 3800, Gain = -3, Q = 0.9 }, new() { Type = "hs", Frequency = 8000, Gain = -4, Q = 0.7 }]
    };

    private readonly ConcurrentDictionary<string, string> _outbox = new();
    private readonly Dictionary<string, long> _edited = [];
    private readonly List<IEngineParam> _params = [];
    private readonly List<(EqEditor Editor, Action<bool> Sync)> _eqs = [];
    private readonly VoiceProbe _probe = new();
    private EngineService? _engine;
    private WindowsAudioSessionManager? _sessions;
    private SettingsService? _settings;
    private UiSettingsModel _ui = new();
    private string _channel = "game", _appsKey = "", _cleanMode = "", _gameOutputId = "", _micInputId = "", _micCable = "", _chatPreset = "";
    private bool _chatActive, _micActive, _gameActive, _shutdown, _loadingOutputs;
    private int _sending, _tick, _statePending;
    private readonly AppChannels _apps = new();
    private VoiceDucker? _ducker;
    private readonly SpectrumProbe _spectrum = new();
    private Button? _held;

    public AudioStudioView()
    {
        InitializeComponent();
        foreach (var strip in Strips.Children.OfType<ChannelStripView>())
        {
            string key = (string)strip.Tag;
            strip.SelectCommand = new ViewModels.RelayCommand(() => SelectChannel(key));
            strip.PositionEdited += (_, position) => OnFader(key, position);
            strip.MuteToggled += (_, muted) => OnMute(key, muted);
        }
        PanelGame.Resources["ChannelBrush"] = FindResource("ChGame");
        PanelMic.Resources["ChannelBrush"] = FindResource("ChMic");
        PanelChat.Resources["ChannelBrush"] = FindResource("ChChat");
        PanelMaster.Resources["ChannelBrush"] = FindResource("ChMaster");
        StripSystem.Note = "Sin efectos";
        StripMaster.Note = "Suma de todo";
        IsVisibleChanged += (_, _) => { if (!IsVisible) _spectrum.Listen(""); };
        EqGameHost.Content = BuildEq("game", "game_eq", GameCurves);
        EqMicHost.Content = BuildEq("mic", "mic_eq", VoiceCurves);
        EqChatHost.Content = BuildEq("chat", "chat.eq", VoiceCurves.Where(c => c.Key != "Radio").ToDictionary());
        Collect(this);
        SldDuck.Edited += (_, _) => SaveDuck();
        SelectChannel("game");
        ShowSpatial(0, 0);
        ShowChat();
    }

    public event EventHandler<string>? NavigationRequested;

    public void Attach(EngineService engine, WindowsAudioSessionManager sessions, SettingsService settings)
    {
        _engine = engine;
        _sessions = sessions;
        _settings = settings;
        _ui = settings.Load();
        SldDuck.Value = _ui.DuckMusicPercent;
        ChkDuckOwn.IsChecked = _ui.DuckOwnVoice;
        _apps.Load(_ui.AppChannels);
        _ducker = new VoiceDucker(engine, sessions, _apps, settings.Folder);
        ConfigureDuck();
        engine.RawStateReceived += json =>
        {
            // Basta con dibujar el último estado si llegan varios juntos.
            if (Interlocked.Exchange(ref _statePending, 1) == 1) return;
            Dispatcher.BeginInvoke(() => { _statePending = 0; ApplyState(json); });
        };
        _ = LoadOutputsAsync();
    }

    public void Shutdown()
    {
        _shutdown = true;
        _probe.Dispose();
        _spectrum.Dispose();
        _ducker?.Dispose();
    }

    // ---------------------------------------------------------------- envío al motor

    /// <summary>Guarda solo el último valor de cada control y lo envía en orden desde un hilo de trabajo.</summary>
    private void Queue(string key, string command)
    {
        _edited[key] = Environment.TickCount64;
        _outbox[key] = command;
        if (_engine == null || Interlocked.Exchange(ref _sending, 1) == 1) return;
        Task.Run(() =>
        {
            do
            {
                while (!_outbox.IsEmpty)
                    foreach (var k in _outbox.Keys)
                        if (_outbox.TryRemove(k, out var line)) _engine.Send(line);
                Volatile.Write(ref _sending, 0);
            } while (!_outbox.IsEmpty && Interlocked.Exchange(ref _sending, 1) == 0);
        });
    }

    private void SetParam(string param, string json)
    {
        var parts = param.Split(':');
        Queue(param, $"{{\"version\":1,\"cmd\":\"set_param\",\"target\":\"{parts[0]}\",\"name\":\"{parts[1]}\",\"value\":{json}}}");
    }

    private void SetParam(string param, double value) => SetParam(param, value.ToString("0.###", CultureInfo.InvariantCulture));
    private void SetParam(string param, bool value) => SetParam(param, value ? "true" : "false");

    /// <summary>Tras tocar un control se ignoran por un momento los estados pedidos antes del cambio.</summary>
    private bool Recent(string key) => _edited.TryGetValue(key, out long at) && Environment.TickCount64 - at < 1500;

    private void Collect(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is IEngineParam { Param.Length: > 0 } p)
            {
                _params.Add(p);
                if (child is ParamSlider slider) slider.Edited += (_, value) => { SetParam(p.Param, value); if (p.Param.StartsWith("game:")) TxtGameMode.Text = "Ajuste propio"; };
                if (child is ParamToggle toggle) toggle.Click += (_, _) => SetParam(p.Param, toggle.IsChecked == true);
            }
            Collect(child);
        }
    }

    // ---------------------------------------------------------------- estado confirmado

    private static bool Find(JsonElement root, string path, out JsonElement value)
    {
        value = root;
        foreach (var part in path.Split('.'))
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part, out value)) return false;
        return true;
    }

    private static string Text(JsonElement root, string path) => Find(root, path, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static double Number(JsonElement root, string path, double missing = 0) => Find(root, path, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : missing;
    private static bool Flag(JsonElement root, string path) => Find(root, path, out var v) && v.ValueKind == JsonValueKind.True;

    internal void ApplyState(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!Flag(root, "ok") || !Find(root, "game_route", out _)) return;
        foreach (var p in _params)
        {
            if (Recent(p.Param) || !Find(root, p.State, out var value)) continue;
            if (p is ParamSlider slider && value.ValueKind == JsonValueKind.Number) slider.Value = value.GetDouble();
            if (p is ParamToggle toggle) toggle.IsChecked = value.ValueKind == JsonValueKind.True;
        }
        foreach (var (editor, sync) in _eqs)
        {
            if (editor.Dragging || Recent(editor.Target + ":eq") || !Find(root, editor.State, out var eq)) continue;
            editor.Load(eq);
            sync(editor.EqEnabled);
            ShowCurve(editor);
        }

        _gameActive = Flag(root, "game_route.active");
        _micActive = Flag(root, "mic_route.active");
        _chatActive = Flag(root, "chat.active");
        if (_ducker != null) _ducker.ChatRouteActive = _chatActive;
        _gameOutputId = Text(root, "game_route.output_id");
        _micInputId = Text(root, "mic_route.input_id");
        _micCable = Text(root, "mic_route.output");
        if (_sessions != null && _gameOutputId.Length > 0) _sessions.SelectedDeviceId = _gameOutputId;

        ShowEngineStrip(StripGame, "game", Number(root, "game_trim_db"), Flag(root, "game_mute"), _gameActive, Text(root, "game_route.output"));
        ShowEngineStrip(StripMic, "mic", Number(root, "mic_trim_db"), Flag(root, "mic_mute"), _micActive, "Discord · OBS");
        if (_chatActive) ShowEngineStrip(StripChat, "chat", Number(root, "chat.trim_db"), Flag(root, "chat.mute"), true, Text(root, "chat.output"));
        StripMic.SourceTag = _micActive ? Short(Text(root, "mic_route.input")) : "Inactivo";
        StripGame.SourceTag = _gameActive ? GameName() : "Inactivo";

        TxtGameOutput.Text = _gameActive ? Text(root, "game_route.output") : "Ruta de juego apagada";
        TxtGameLatency.Text = _gameActive ? $"Retardo: {Number(root, "game_route.engine_p50_ms"):0} ms" : "";
        TxtMicInput.Text = _micActive ? Text(root, "mic_route.input") : "Micrófono apagado";
        TxtMicOutput.Text = _micActive ? _micCable.Replace(" Input", " Output") : "—";
        TxtMicLatency.Text = _micActive ? $"Retardo: {Number(root, "mic_route.engine_p50_ms") + Number(root, "mic_mode_latency_ms"):0} ms" : "";
        TxtMasterDevice.Text = _gameActive ? Text(root, "game_route.output") : "Dispositivo predeterminado de Windows";
        StripMaster.SourceTag = _gameActive ? Short(TxtMasterDevice.Text) : "Salida de Windows";

        if (!Recent("mic:mic_clean_mode"))
        {
            _cleanMode = Text(root, "mic_clean_state");
            Highlight(CleanModes, _cleanMode is "loading" or "max" ? "max" : _cleanMode == "off" ? "off" : "standard");
            string error = Text(root, "mic_clean_error");
            TxtClean.Text = _cleanMode switch
            {
                "off" => "Se oye tu micrófono tal cual, con su ruido.",
                "loading" => "Cargando la limpieza máxima…",
                "max" => "Red neuronal profunda. Más calidad con ruido fuerte, unos 20 ms más de retardo.",
                "failed" => "No se pudo cargar la limpieza máxima: " + error,
                _ => "Limpia sin borrar tu voz. Bueno para casi todo."
            };
        }
        TxtCleanCpu.Text = _cleanMode == "max" ? $"Uso de procesador de la limpieza: {Number(root, "mic_dfn_cpu_pct"):0.0} % de un núcleo" : "";
        Level.TargetDb = SldTarget.Value;
        ShowStages(root);
        ShowSpatial((int)Number(root, "game_spatial_state"), (int)Number(root, "game_input_channels"));
        if (!Recent("chat:preset")) _chatPreset = Text(root, "chat.preset");
        ShowChat(Text(root, "chat.last_error"));
        if (!Recent("game:mode")) ShowGameMode(root);
    }

    /// <summary>Marca en la lista de etapas las que están cambiando el sonido.</summary>
    private void ShowStages(JsonElement root)
    {
        Mark(StageGameEq, Working("game"));
        Mark(StageMicEq, Working("mic"));
        Mark(StageGameFx, _params.OfType<ParamSlider>().Any(p => p.Param.StartsWith("game:") && p.Value > 0.5));
        Mark(StageSpatial, Number(root, "game_spatial_state") == 1);
        Mark(StageClean, _cleanMode is not ("off" or "failed" or ""));
        Mark(StageTone, TglTone.IsChecked == true);
        Mark(StageLevel, TglAgc.IsChecked == true);
        Mark(StageChatVoice, _chatActive);
        bool Working(string target) => _eqs.Any(e => e.Editor.Target == target && e.Editor.EqEnabled && e.Editor.Bands.Any(b => b.On));
    }

    private static void Mark(TabItem stage, bool on) => stage.Tag = on ? "activo" : "";

    private void ShowCurve(EqEditor editor) => Strip(editor.Target).ShowCurve(editor.Bands, editor.EqEnabled);

    /// <summary>Programas que suenan por el cable del juego.</summary>
    private string GameName()
    {
        var names = (_sessions?.Sessions ?? []).Where(s => s.DeviceName.StartsWith("CABLE-A", StringComparison.Ordinal) && s.ProcessName != WindowsAudioSessionManager.SystemSounds)
            .Select(s => Nice(s.ProcessName)).Distinct().ToList();
        return names.Count > 0 ? string.Join(", ", names) : "Esperando un juego";
    }

    internal static string Short(string device)
    {
        int open = device.IndexOf('('), close = device.LastIndexOf(')');
        return device.StartsWith("CABLE", StringComparison.Ordinal) ? device.Split(' ')[0] : open >= 0 && close > open ? device[(open + 1)..close] : device;
    }

    private void ShowEngineStrip(ChannelStripView strip, string key, double db, bool muted, bool active, string output)
    {
        if (!Recent(key + ":trim")) { strip.Position = DbToPosition(db); strip.DbText = DbLabel(db); }
        if (!Recent(key + ":mute")) strip.IsMuted = muted;
        strip.ToolTip = active ? output : "Actívalo en Rutas";
    }

    private void ShowSpatial(int state, int channels) => TxtSpatial.Text = state switch
    {
        1 => $"Activo: recibe {(channels == 8 ? "7.1" : "5.1")} y lo coloca alrededor de tu cabeza.",
        2 => "Encendido, pero el cable entrega estéreo. Sigue los pasos de abajo para que Windows envíe 7.1.",
        3 => "No disponible: falta phonon.dll junto al programa.",
        _ => "Apagado. Toma los 8 canales del juego y los ubica alrededor de ti, aunque tus audífonos tengan dos."
    };

    private void ShowGameMode(JsonElement root)
    {
        string? found = GamePresets.FirstOrDefault(m => m.Value.Preset == Text(root, "preset") &&
            m.Value.Values.All(v => Math.Abs(Number(root, "game_" + v.Name, -1) - v.Value) < 0.5)).Key;
        Highlight(GameModes, found);
        TxtGameMode.Text = found != null ? GamePresets[found].Note : "Ajuste propio";
    }

    private void Highlight(Panel panel, string? tag)
    {
        foreach (var button in panel.Children.OfType<Button>())
        {
            bool on = (string)button.Tag == tag;
            button.SetResourceReference(BackgroundProperty, on ? "ChannelBrush" : "BgElevated");
            button.SetResourceReference(ForegroundProperty, on ? "OnChannel" : "TextDark");
        }
    }

    // ---------------------------------------------------------------- mixer

    /// <summary>75 es 0 dB; por debajo la curva sigue al oído y en 0 hay silencio total.</summary>
    internal static double PositionToDb(double position) =>
        position <= 0.5 ? -60 : position >= 75 ? (position - 75) / 25 * 12 : Math.Max(-59, 40 * Math.Log10(position / 75));
    internal static double DbToPosition(double db) => db <= -60 ? 0 : db >= 0 ? 75 + db / 12 * 25 : 75 * Math.Pow(10, db / 40);
    private static string DbLabel(double db) => db <= -60 ? "Silencio" : $"{db:+0.0;-0.0;0.0} dB";

    private void SelectChannel(string key)
    {
        _channel = key;
        foreach (var strip in Strips.Children.OfType<ChannelStripView>()) strip.IsSelected = (string)strip.Tag == key;
        PanelGame.Visibility = Show(key == "game");
        PanelMic.Visibility = Show(key == "mic");
        PanelChat.Visibility = Show(key == "chat");
        PanelMaster.Visibility = Show(key == "master");
        PanelApps.Visibility = Show(key is "music" or "browser" or "system");
        SongBox.Visibility = Show(key == "music");
        StageDuck.Visibility = Show(key is "music" or "browser");
        if (key == "system") AppTabs.SelectedIndex = 0;
        if (key is "music" or "browser" or "system")
        {
            AppTabs.Tag = Strip(key).ChannelName;
            PanelApps.Resources["ChannelBrush"] = FindResource(key == "music" ? "ChMusic" : key == "browser" ? "ChBrowser" : "ChSystem");
        }
        ChkDuck.Content = key == "browser" ? "Bajar el navegador cuando alguien habla" : "Bajar la música cuando alguien habla";
        ChkDuck.IsChecked = key == "browser" ? _ui.DuckBrowser : _ui.DuckMusic;
        Mark(StageDuck, ChkDuck.IsChecked == true);
        _appsKey = "";
        RefreshApps();
        static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnFader(string key, double position)
    {
        var strip = Strip(key);
        if (key is "game" or "mic" || key == "chat" && _chatActive)
        {
            double db = PositionToDb(position);
            strip.DbText = DbLabel(db);
            SetParam(key + ":trim", db);
            return;
        }
        _edited[key + ":trim"] = Environment.TickCount64;
        strip.DbText = $"{position:0} %";
        float volume = (float)(position / 100);
        if (key == "master") _sessions?.SetMasterVolume(volume);
        else SetGroupVolume(key, volume);
    }

    private void OnMute(string key, bool muted)
    {
        if (key is "game" or "mic" || key == "chat" && _chatActive) { SetParam(key + ":mute", muted); return; }
        _edited[key + ":mute"] = Environment.TickCount64;
        if (key == "master") { _sessions?.SetMasterMute(muted); return; }
        foreach (var s in Group(key)) Try(() => { if (s.VolumeControl != null) s.VolumeControl.Mute = muted; });
    }

    // Lo usa la ventana sobre el juego: mismos faders, mismas reglas.
    public ChannelStripView Channel(string key) => Strip(key);
    public void MoveFader(string key, double position) { Strip(key).Position = position; OnFader(key, position); }
    public void SetMute(string key, bool muted) { Strip(key).IsMuted = muted; OnMute(key, muted); }

    private ChannelStripView Strip(string key) => Strips.Children.OfType<ChannelStripView>().First(s => (string)s.Tag == key);

    private IEnumerable<CachedSessionTrack> Group(string key) => _apps.Pick(_sessions?.Sessions ?? [], key);

    private float VolumeOf(CachedSessionTrack s) => _ducker?.Volume(s) ?? s.VolumeControl?.Volume ?? -1;

    private void SetGroupVolume(string key, float volume)
    {
        foreach (var s in Group(key)) Try(() => _ducker?.SetVolume(s, volume));
    }

    private static void Try(Action action) { try { action(); } catch { /* La sesión se cerró entre dos repasos. */ } }

    /// <summary>Se llama unas 30 veces por segundo mientras se ve esta pantalla.</summary>
    public void UpdateMeters(in SharedMetersData m)
    {
        Meter(StripGame, _gameActive ? Math.Max(m.GameOutputPeakL, m.GameOutputPeakR) : 0);
        Meter(StripMic, _micActive ? m.MicOutputPeak : 0);
        Meter(StripMaster, _sessions?.GetMasterPeak() ?? 0);
        if (_chatActive) { StripChat.Percent = false; Meter(StripChat, m.ChatOutputPeak); }
        else ShowWindowsStrip(StripChat, "chat");
        ShowWindowsStrip(StripMusic, "music");
        ShowWindowsStrip(StripBrowser, "browser");
        ShowWindowsStrip(StripSystem, "system");
        if (_sessions != null)
        {
            double master = Math.Round(_sessions.GetMasterVolume() * 100);
            if (!Recent("master:trim")) { StripMaster.Position = master; StripMaster.DbText = $"{master:0} %"; }
            if (!Recent("master:mute")) StripMaster.IsMuted = _sessions.GetMasterMute();
        }
        if (_channel == "mic" && (Level.IsVisible || Curve.IsVisible)) ShowLevel(m);
        ShowSpectrum();
        StripMic.Note = _micActive && Math.Abs(m.MicAgcDb) >= 1 ? $"Auto {m.MicAgcDb:+0;−0} dB" : "";
        StripMusic.Note = DuckNote(_ui.DuckMusic);
        StripBrowser.Note = DuckNote(_ui.DuckBrowser);
        string DuckNote(bool on) => !on ? "Volumen fijo" : _ducker?.Ducking == true ? "Bajado: hablan" : "Baja si hablan";
        if (++_tick % 30 == 0)
        {
            RefreshApps();
            TxtDuckState.Text = ChkDuck.IsChecked != true ? "" : _ducker?.Ducking == true ? "Alguien habla: volumen bajado" : "En espera";
            if (_channel == "music") _ = RefreshSongAsync();
        }
    }

    /// <summary>Dibuja lo que suena detrás del ecualizador abierto; sin ecualizador a la vista no se escucha nada.</summary>
    private void ShowSpectrum()
    {
        var editor = _eqs.Select(e => e.Editor).FirstOrDefault(e => e.IsVisible);
        bool active = editor?.Target switch { "game" => _gameActive, "mic" => _micActive, "chat" => _chatActive, _ => false };
        if (active && Window.GetWindow(this)?.WindowState == WindowState.Minimized) active = false;
        _spectrum.Listen(!active ? "" : editor!.Target switch { "game" => "CABLE-A Output", "chat" => "CABLE-B Output", _ => _micCable.Replace(" Input", " Output") });
        if (editor != null) editor.Spectrum = active ? _spectrum.Latest : null;
    }

    private static void Meter(ChannelStripView strip, float peak)
    {
        // Escala en dB, como los medidores de estudio: en lineal una voz normal casi no se vería.
        double level = peak > 0.001f ? Math.Clamp(1 + 20 * Math.Log10(peak) / 60, 0, 1) : 0;
        strip.MeterValue = level > strip.MeterValue ? level : Math.Max(level, strip.MeterValue - 0.035);
    }

    private void ShowWindowsStrip(ChannelStripView strip, string key)
    {
        float peak = 0, volume = -1, heard = 0;
        bool muted = true;
        string names = "";
        foreach (var s in Group(key))
            Try(() =>
            {
                if (s.VolumeControl == null) return;
                volume = Math.Max(volume, VolumeOf(s));
                heard = Math.Max(heard, s.VolumeControl.Volume);
                muted &= s.VolumeControl.Mute;
                peak = Math.Max(peak, s.MeterControl?.MasterPeakValue ?? 0);
                if (!names.Contains(Nice(s.ProcessName))) names += (names.Length > 0 ? ", " : "") + Nice(s.ProcessName);
            });
        bool found = volume >= 0;
        Meter(strip, muted ? 0 : peak * heard);
        strip.SourceTag = found ? names : "Sin programas";
        strip.ToolTip = found ? names : "Aparecerá cuando un programa de este tipo use audio. Si no lo reconoce, búscalo en Sistema y cámbialo de canal";
        strip.Percent = true;
        if (!found) { strip.DbText = "—"; return; }
        if (!Recent(key + ":trim")) { strip.Position = Math.Round(volume * 100); strip.DbText = $"{volume * 100:0} %"; }
        if (!Recent(key + ":mute")) strip.IsMuted = muted;
    }

    internal static string Nice(string process) => process switch
    {
        "msedge" => "Edge",
        "microsoft.media.player" => "Reproductor",
        "freetube" => "FreeTube",
        "vlc" => "VLC",
        WindowsAudioSessionManager.SystemSounds => "Avisos",
        _ => process.Length > 1 ? char.ToUpperInvariant(process[0]) + process[1..] : process
    };

    // ---------------------------------------------------------------- música y programas

    private void RefreshApps()
    {
        if (PanelApps.Visibility != Visibility.Visible) return;
        var apps = Group(_channel).GroupBy(s => s.ProcessName).ToList();
        TxtAppsEmpty.Text = apps.Count > 0 ? "Volumen de cada programa" : "Ningún programa de este tipo está usando audio ahora. Ábrelo y aparecerá solo. Si ya suena y no está aquí, búscalo en Sistema y cámbialo de canal.";
        string key = _channel + string.Join(",", apps.Select(a => a.Key));
        if (key == _appsKey)
        {
            foreach (var (slider, app) in AppList.Children.OfType<Panel>().Select(p => p.Children.OfType<ParamSlider>().First()).Zip(apps))
                Try(() => { if (!Recent("app:" + app.Key)) slider.Value = app.Max(VolumeOf) * 100; });
            return;
        }
        _appsKey = key;
        AppList.Children.Clear();
        foreach (var app in apps)
        {
            string name = app.Key, group = _channel;
            var slider = new ParamSlider { Title = Nice(name), Format = "0' %'", Margin = new Thickness(0, 0, 0, 6) };
            Try(() => slider.Value = app.Max(VolumeOf) * 100);
            slider.Edited += (_, value) =>
            {
                _edited["app:" + name] = Environment.TickCount64;
                foreach (var s in Group(group).Where(s => s.ProcessName == name))
                    Try(() => _ducker?.SetVolume(s, (float)(value / 100)));
            };
            var cell = new StackPanel { Margin = new Thickness(0, 0, 24, 14), Children = { slider } };
            if (name != WindowsAudioSessionManager.SystemSounds) cell.Children.Add(ChannelPicker(name));
            AppList.Children.Add(cell);
        }
    }

    private static readonly (string Key, string Name)[] ChannelNames = [("music", "Música"), ("browser", "Navegador"), ("chat", "Chat"), ("system", "Sistema")];

    public AppChannels Apps => _apps;
    public bool ChatActive => _chatActive;
    /// <summary>Limpieza elegida: off, standard o max.</summary>
    public string CleanMode => _cleanMode is "loading" or "max" ? "max" : _cleanMode == "off" ? "off" : "standard";
    public EngineDeviceInfo? ChatOutput => CmbChatOutput.SelectedItem as EngineDeviceInfo;

    /// <summary>Recuerda el canal que el usuario eligió para un programa.</summary>
    public void AssignChannel(string process, string channel)
    {
        if (_settings == null) return;
        _ui = _settings.Load();
        _ui.AppChannels ??= [];
        if (channel == AppChannels.Automatic(process)) _ui.AppChannels.Remove(process);
        else _ui.AppChannels[process] = channel;
        _settings.Save(_ui);
        _apps.Load(_ui.AppChannels);
        Dispatcher.BeginInvoke(RefreshApps);
    }

    /// <summary>Enciende o apaga el canal de chat. Devuelve el error, o vacío si salió bien.</summary>
    public async Task<string> ToggleChatAsync()
    {
        bool wanted = !_chatActive;
        await SwitchChatAsync();
        return _chatActive == wanted ? "" : TxtChatState.Text;
    }

    public void ChooseChatOutput(string id)
    {
        if (CmbChatOutput.ItemsSource is IEnumerable<EngineDeviceInfo> all && all.FirstOrDefault(d => d.Id == id) is { } output) CmbChatOutput.SelectedItem = output;
    }

    /// <summary>Bajar la música o el navegador cuando alguien habla; se cambia aquí o en Ajustes.</summary>
    public (bool Music, bool Browser) Duck
    {
        get => (_ui.DuckMusic, _ui.DuckBrowser);
        set
        {
            if (_settings == null) return;
            _ui = _settings.Load();
            (_ui.DuckMusic, _ui.DuckBrowser) = value;
            _settings.Save(_ui);
            if (_channel is "music" or "browser") SelectChannel(_channel);
            ConfigureDuck();
        }
    }

    private FrameworkElement ChannelPicker(string process)
    {
        var box = new ComboBox { ItemsSource = ChannelNames.Select(c => c.Name).ToList(), Width = 140, FontSize = 13 };
        System.Windows.Automation.AutomationProperties.SetName(box, "Canal de " + Nice(process));
        box.SelectedIndex = Array.FindIndex(ChannelNames, c => c.Key == _apps.Of(process));
        box.SelectionChanged += (_, _) =>
        {
            if (_settings == null || box.SelectedIndex < 0) return;
            AssignChannel(process, ChannelNames[box.SelectedIndex].Key);
        };
        var label = new TextBlock { Text = "Canal", VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Margin = new Thickness(0, 0, 8, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { label, box } };
    }

    private static readonly string[] SongSeparators = [" - ", " – ", " — ", " • ", " · "];

    private async Task RefreshSongAsync()
    {
        // Casi todos los reproductores ponen la canción en el título de su ventana.
        var names = Group("music").Select(s => s.ProcessName).Distinct().ToList();
        bool playing = false;
        foreach (var s in Group("music")) Try(() => playing |= s.MeterControl?.MasterPeakValue > 0.0001f);
        string? title = await Task.Run(() =>
        {
            foreach (var name in names)
                foreach (var p in Process.GetProcessesByName(name))
                    using (p)
                        try { if (SongSeparators.Any(x => p.MainWindowTitle.Contains(x, StringComparison.Ordinal))) return p.MainWindowTitle; } catch { }
            return null;
        });
        if (title == null && playing && names.Count > 0) title = string.Join(", ", names.Select(Nice));
        TxtSong.Text = title ?? "Nada por ahora";
    }

    private void OnDuckChanged(object sender, RoutedEventArgs e) => SaveDuck();

    private void SaveDuck()
    {
        if (_settings == null) return;
        _ui = _settings.Load();
        if (_channel == "browser") _ui.DuckBrowser = ChkDuck.IsChecked == true;
        else if (_channel == "music") _ui.DuckMusic = ChkDuck.IsChecked == true;
        _ui.DuckOwnVoice = ChkDuckOwn.IsChecked == true;
        _ui.DuckMusicPercent = SldDuck.Value;
        _settings.Save(_ui);
        Mark(StageDuck, ChkDuck.IsChecked == true);
        ConfigureDuck();
    }

    private void ConfigureDuck() => _ducker?.Configure(_ui.DuckMusic, _ui.DuckBrowser, _ui.DuckOwnVoice, _ui.DuckMusicPercent);

    // ---------------------------------------------------------------- juego

    private void OnGameMode(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var mode = GamePresets[tag];
        Queue("game:mode", $"{{\"version\":1,\"cmd\":\"load_preset\",\"preset\":\"{mode.Preset}\"}}");
        foreach (var (name, value) in mode.Values)
            _params.OfType<ParamSlider>().First(p => p.Param == "game:" + name).Edit(value);
        Highlight(GameModes, tag);
        TxtGameMode.Text = mode.Note;
    }

    private void OnSoundPanel(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("control.exe", "mmsys.cpl,,0") { UseShellExecute = true });

    private void OnOriginalDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button button) return;
        _held = button;
        button.CaptureMouse();
        SetParam(button.Tag + ":bypass", true);
        button.SetResourceReference(BackgroundProperty, "StatusError");
        e.Handled = true;
    }

    private void OnOriginalUp(object sender, RoutedEventArgs e)
    {
        if (_held is not { } button) return;
        _held = null;
        button.ReleaseMouseCapture();
        SetParam(button.Tag + ":bypass", false);
        button.ClearValue(BackgroundProperty);
    }

    // ---------------------------------------------------------------- micrófono

    private void OnCleanMode(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mode }) return;
        SetParam("mic:mic_clean_mode", $"\"{mode}\"");
        Highlight(CleanModes, mode);
        TxtClean.Text = mode == "max" ? "Cargando la limpieza máxima…" : mode == "off" ? "Se oye tu micrófono tal cual, con su ruido." : "Limpia sin borrar tu voz. Bueno para casi todo.";
    }

    private void ShowLevel(in SharedMetersData m)
    {
        float gain = m.MicAgcDb + m.MicCompressorDb + m.MicLimiterDb;
        Level.TargetDb = SldTarget.Value;
        Level.Push(_micActive ? m.MicInputDb : -100, _micActive ? m.MicOutputDb : -100, _micActive ? gain : 0);
        Curve.Update(SldCompThreshold.Value, SldCompRatio.Value, _micActive ? m.MicInputDb + m.MicAgcDb : -100);
        if (_tick % 8 != 0) return;
        TxtLevel.Text = !_micActive ? "Inicia el micrófono en Rutas para verlo trabajar."
            : m.MicVoice < 0.5f || m.MicInputDb < -60 ? "Habla para ver cómo trabaja."
            : $"Tu voz entra a {m.MicInputDb:0} dB. " + (m.MicAgcDb >= 0.5f ? $"Volumen automático la sube {m.MicAgcDb:0} dB" : "No necesita ayuda") +
              (m.MicCompressorDb < -0.5f ? $", el compresor baja {-m.MicCompressorDb:0} dB los picos" : "") + $" y sale a {m.MicOutputDb:0} dB.";
    }

    private async void OnProbeRecord(object sender, RoutedEventArgs e)
    {
        if (!_micActive) { TxtProbe.Text = "Primero inicia el micrófono en Rutas."; return; }
        BtnProbe.IsEnabled = BtnProbeRaw.IsEnabled = BtnProbeClean.IsEnabled = false;
        TxtProbe.Text = "Grabando… habla con normalidad.";
        try
        {
            string id = _micInputId, cable = _micCable;
            await Task.Run(() => _probe.RecordAsync(id, cable, 5));
            TxtProbe.Text = "Listo. Compara las dos versiones con tus audífonos.";
        }
        catch (Exception ex)
        {
            TxtProbe.Text = "No se pudo grabar: " + ex.Message;
        }
        BtnProbe.IsEnabled = true;
        BtnProbeRaw.IsEnabled = BtnProbeClean.IsEnabled = _probe.HasRecording;
    }

    private void OnProbePlay(object sender, RoutedEventArgs e)
    {
        try { _probe.Play((string)((Button)sender).Tag == "clean", _gameOutputId); }
        catch (Exception ex) { TxtProbe.Text = "No se pudo reproducir: " + ex.Message; }
    }

    // ---------------------------------------------------------------- chat

    private async Task LoadOutputsAsync()
    {
        if (_engine == null) return;
        for (int attempt = 0; attempt < 10 && !_shutdown; attempt++)
        {
            var (ok, _, render) = await _engine.ListDevicesAsync();
            if (ok)
            {
                _loadingOutputs = true;
                var outputs = render.Where(d => !d.Name.StartsWith("CABLE", StringComparison.Ordinal)).ToList();
                CmbChatOutput.ItemsSource = outputs;
                string wanted = _ui.ChatOutputId.Length > 0 ? _ui.ChatOutputId : _gameOutputId.Length > 0 ? _gameOutputId : _ui.GameOutputId;
                CmbChatOutput.SelectedItem = outputs.FirstOrDefault(d => d.Id == wanted) ?? outputs.FirstOrDefault();
                _loadingOutputs = false;
                return;
            }
            await Task.Delay(1500);
        }
    }

    private async void OnChatOutputChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingOutputs || _settings == null || CmbChatOutput.SelectedItem is not EngineDeviceInfo output) return;
        _ui = _settings.Load();
        _ui.ChatOutputId = output.Id;
        _settings.Save(_ui);
        if (_chatActive) await StartChatAsync();
    }

    private async void OnChatToggle(object sender, RoutedEventArgs e) => await SwitchChatAsync();

    private async Task SwitchChatAsync()
    {
        if (_engine == null) return;
        BtnChat.IsEnabled = false;
        if (_chatActive)
        {
            await _engine.StopRouteAsync("chat");
            _chatActive = false;
            ShowChat();
        }
        else await StartChatAsync();
        BtnChat.IsEnabled = true;
    }

    private async Task StartChatAsync()
    {
        var (ok, capture, _) = await _engine!.ListDevicesAsync();
        var input = capture.FirstOrDefault(d => d.Name.StartsWith("CABLE-B Output", StringComparison.Ordinal));
        if (!ok || input == null) { TxtChatState.Text = ok ? "No encuentro CABLE-B. Instala VB-CABLE A+B para usar el chat." : "El motor no responde."; return; }
        if (CmbChatOutput.SelectedItem is not EngineDeviceInfo output) { TxtChatState.Text = "Elige por dónde escuchar el chat."; return; }
        var (started, error) = await _engine.StartRouteAsync("chat", input.Name, output.Name, input.Id, output.Id,
            _chatPreset.Length > 0 ? _chatPreset : "chat-natural");
        if (started) { _chatActive = true; ShowChat(); }
        else TxtChatState.Text = "No se pudo activar: " + error;
    }

    private void ShowChat(string error = "")
    {
        BtnChat.Content = _chatActive ? "Desactivar" : "Activar";
        TxtChatState.Text = _chatActive ? "Activo: lo que entre por CABLE-B suena en tus audífonos con su propio volumen y tono."
            : error.Length > 0 ? "Apagado. Último aviso: " + error
            : "Apagado. El control del mixer cambia el volumen de Discord en Windows; para ecualizar voces hay que activarlo.";
        if (_chatActive) StripChat.SourceTag = "Activo";
        Highlight(ChatModes, _chatPreset);
        TxtChatMode.Text = ChatNotes.GetValueOrDefault(_chatPreset, "");
    }

    private void OnChatMode(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string preset }) return;
        _chatPreset = preset;
        Queue("chat:preset", $"{{\"version\":1,\"cmd\":\"load_preset\",\"target\":\"chat\",\"preset\":\"{preset}\"}}");
        ShowChat();
    }

    // ---------------------------------------------------------------- ecualizador

    private UIElement BuildEq(string target, string state, Dictionary<string, EqBand[]> curves)
    {
        var editor = new EqEditor { Target = target, State = state };
        var enabled = new CheckBox { Content = "Activo", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 18, 8), VerticalAlignment = VerticalAlignment.Center };
        enabled.SetResourceReference(ForegroundProperty, "TextDark");
        var top = new WrapPanel();
        top.Children.Add(enabled);
        foreach (var (name, bands) in curves)
        {
            var b = Chip(name);
            b.Click += (_, _) => editor.Apply(bands);
            top.Children.Add(b);
        }

        var hint = new TextBlock { FontSize = 13, LineHeight = 20, TextWrapping = TextWrapping.Wrap,
            Text = "Doble clic: crear un punto\nArrastrar: moverlo\nRueda: cambiar el ancho\nClic derecho: quitarlo\n\nDetrás de la curva se ve lo que suena ahora." };
        hint.SetResourceReference(ForegroundProperty, "TextMuted");

        var detail = new StackPanel();
        var type = new ComboBox { Width = 150, Margin = new Thickness(0, 0, 8, 6) };
        foreach (var (tag, text) in new[] { ("pk", "Campana"), ("ls", "Graves (repisa)"), ("hs", "Agudos (repisa)"), ("hp", "Corta graves"), ("lp", "Corta agudos") })
            type.Items.Add(new ComboBoxItem { Tag = tag, Content = text });
        var on = new CheckBox { Content = "Punto activo", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 6) };
        on.SetResourceReference(ForegroundProperty, "TextDark");
        var remove = Chip("Quitar");
        var row = new WrapPanel();
        row.Children.Add(type);
        row.Children.Add(on);
        row.Children.Add(remove);
        var frequency = new ParamSlider { Title = "Frecuencia", Minimum = 0, Maximum = 1000, Format = "' '" };
        var gain = new ParamSlider { Title = "Ganancia", Minimum = -18, Maximum = 18, Format = "+0.0 dB;-0.0 dB;0 dB" };
        var width = new ParamSlider { Title = "Ancho", ToolTip = "A la izquierda abarca más; a la derecha es más preciso", Minimum = 0.2, Maximum = 12, Format = "'Q '0.0" };
        detail.Children.Add(row);
        detail.Children.Add(frequency);
        detail.Children.Add(gain);
        detail.Children.Add(width);
        bool syncing = false;

        void ShowSelected()
        {
            syncing = true;
            enabled.IsChecked = editor.EqEnabled;
            detail.Visibility = editor.Current != null ? Visibility.Visible : Visibility.Collapsed;
            hint.Visibility = editor.Current == null ? Visibility.Visible : Visibility.Collapsed;
            if (editor.Current is { } b)
            {
                type.SelectedItem = type.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == b.Type);
                on.IsChecked = b.On;
                frequency.Title = $"Frecuencia: {b.Frequency:0} Hz";
                frequency.Value = 1000 * Math.Log(b.Frequency / 20) / Math.Log(1000);
                gain.Value = b.Gain;
                gain.Visibility = b.Type is "hp" or "lp" ? Visibility.Collapsed : Visibility.Visible;
                width.Value = b.Q;
            }
            syncing = false;
        }

        void Edit(Action<EqBand> change)
        {
            if (syncing || editor.Current is not { } b) return;
            change(b);
            editor.Notify();
        }

        editor.SelectionChanged += (_, _) => ShowSelected();
        editor.Changed += (_, _) => { Queue(target + ":eq", editor.Command()); ShowCurve(editor); };
        enabled.Click += (_, _) => { editor.EqEnabled = enabled.IsChecked == true; editor.Notify(); };
        type.SelectionChanged += (_, _) => Edit(b => b.Type = (string)((ComboBoxItem)type.SelectedItem).Tag);
        on.Click += (_, _) => Edit(b => b.On = on.IsChecked == true);
        remove.Click += (_, _) => editor.RemoveSelected();
        frequency.Edited += (_, v) => Edit(b => b.Frequency = Math.Round(20 * Math.Pow(1000, v / 1000)));
        gain.Edited += (_, v) => Edit(b => b.Gain = Math.Round(v, 1));
        width.Edited += (_, v) => Edit(b => b.Q = Math.Round(v, 2));
        _eqs.Add((editor, value => enabled.IsChecked = value));

        var side = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(24, 0, 0, 0),
            Content = new StackPanel { Children = { hint, detail } } };
        var panel = new Grid();
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(270) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow(editor, 1);
        Grid.SetColumn(side, 1);
        Grid.SetRowSpan(side, 2);
        panel.Children.Add(top);
        panel.Children.Add(editor);
        panel.Children.Add(side);
        ShowSelected();
        return panel;
    }

    private Button Chip(string text) => new() { Content = text, Style = (Style)Resources["Chip"] };

    // ---------------------------------------------------------------- navegación

    private void OnNavigateClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) NavigationRequested?.Invoke(this, tag);
    }
}
