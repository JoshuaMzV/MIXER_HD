using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Audio_HD.Core.AudioSession;
using Audio_HD.Core.Engine;
using Audio_HD.Services;

namespace Audio_HD.Views;

/// <summary>
/// Rutas como un panel de conexiones: cada cable dibujado es un camino real del sonido.
/// Un canal apagado no tiene cable de salida, y un cable se ilumina cuando pasa sonido por él.
/// </summary>
public partial class RoutesView : UserControl
{
    private static readonly (string Key, string Name, string Brush)[] ChannelList =
    [
        ("game", "Juego", "ChGame"), ("chat", "Chat", "ChChat"), ("music", "Música", "ChMusic"),
        ("browser", "Navegador", "ChBrowser"), ("system", "Sistema", "ChSystem"), ("mic", "Tu voz", "ChMic")
    ];

    /// <summary>Un programa con audio: su canal real y las salidas por donde suena.</summary>
    internal sealed record Program(string Process, string Name, string Channel, IReadOnlyList<uint> Ids, IReadOnlyList<string> Devices, IReadOnlyList<CachedSessionTrack> Tracks, string Stuck);

    private sealed record Cable(Path Line, RoutePlug Source, string Channel);

    private readonly Dictionary<string, RoutePlug> _channels = [];
    private readonly Dictionary<string, RoutePlug> _programs = [];
    private readonly Dictionary<string, RoutePlug> _extra = [];
    private readonly RoutePlug _mic, _phones, _apps, _record;
    private readonly ComboBox _micBox, _phonesBox;
    private readonly List<Cable> _cables = [];
    private readonly Dictionary<string, (string Channel, long At)> _moved = [];
    private readonly Dictionary<string, double> _levels = [];
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _glow = new() { Interval = TimeSpan.FromMilliseconds(80) };

    private RouteControl? _routes;
    private WindowsAudioSessionManager? _sessions;
    private AudioStudioView? _mixer;
    private Func<(string Pc, string Voice)> _recorded = () => ("", "");
    private List<Program> _list = [];
    private Program? _selected;
    private Path? _loose;
    private Point _pressed;
    private string _message = "", _drawn = "";
    private long _messageUntil;
    private bool _loading, _busy, _reading, _dragging;

    public RoutesView()
    {
        InitializeComponent();
        var body = (Style)Resources["PlugBody"];
        var toggle = (Style)FindResource("ToggleSwitch");
        foreach (var (key, name, _) in ChannelList)
        {
            var plug = _channels[key] = new RoutePlug(key, body, true, true) { Title = name };
            plug.Body.Click += async (_, _) => await OnChannelAsync(key);
            if (key is "game" or "chat" or "mic") plug.AddSwitch(toggle, "Encender " + name, async (_, _) => await SwitchAsync(key));
            Channels.Children.Add(plug);
        }
        _mic = new RoutePlug("mic", body, false, true) { Title = "Tu micrófono" };
        _micBox = _mic.AddDevices("Tu micrófono", async (_, _) => await ChooseAsync("mic", _micBox!));
        Voice.Children.Add(_mic);
        _phones = new RoutePlug("phones", body, true, false) { Title = "Tus audífonos" };
        _phonesBox = _phones.AddDevices("Tus audífonos", async (_, _) => await ChooseAsync("game", _phonesBox!));
        _apps = new RoutePlug("apps", body, true, false) { Title = "Discord y juegos" };
        _record = new RoutePlug("record", body, true, false) { Title = "Clips" };
        foreach (var plug in (RoutePlug[])[_phones, _apps, _record]) Targets.Children.Add(plug);
        foreach (var plug in (RoutePlug[])[_mic, _phones, _apps, _record]) plug.Body.Focusable = false;

        _refresh.Tick += async (_, _) => await RefreshAsync();
        _glow.Tick += (_, _) => Glow();
        IsVisibleChanged += async (_, _) =>
        {
            _refresh.IsEnabled = _glow.IsEnabled = IsVisible;
            if (IsVisible) { await LoadDevicesAsync(); await RefreshAsync(); }
            else Select(null);
        };
        Board.SizeChanged += (_, _) => Dispatcher.BeginInvoke(DrawCables, DispatcherPriority.Loaded);
        KeyDown += (_, e) => { if (e.Key == Key.Escape && _selected != null) { Select(null); e.Handled = true; } };
        ShowHint();
    }

    internal void Attach(RouteControl routes, WindowsAudioSessionManager sessions, AudioStudioView mixer, Func<(string, string)> recorded)
    {
        (_routes, _sessions, _mixer, _recorded) = (routes, sessions, mixer, recorded);
        if (IsVisible) _ = LoadDevicesAsync();
    }

    internal IReadOnlyList<Program> Shown => _list;
    internal string Hint => TxtHint.Text;
    internal ComboBox MicBox => _micBox;
    internal ComboBox PhonesBox => _phonesBox;
    internal RoutePlug ChannelPlug(string key) => _channels[key];
    internal IEnumerable<(string Channel, string Kind)> Drawn => _cables.Select(c => (c.Channel, (string)c.Line.Tag));

    // ---------------------------------------------------------------- dispositivos

    internal async Task LoadDevicesAsync()
    {
        if (_routes == null || !await _routes.RefreshDevicesAsync()) return;
        ShowDevices();
    }

    private void ShowDevices()
    {
        if (_routes == null) return;
        _loading = true;
        Fill(_micBox, _routes.Mics, _routes.MicInput);
        Fill(_phonesBox, _routes.Outputs, _routes.GameOutput);
        _loading = false;

        static void Fill(ComboBox box, IReadOnlyList<EngineDeviceInfo> all, EngineDeviceInfo? chosen)
        {
            if (box.IsDropDownOpen) return;
            if (box.ItemsSource is not IReadOnlyList<EngineDeviceInfo> old || !old.SequenceEqual(all)) box.ItemsSource = all;
            box.SelectedItem = all.FirstOrDefault(d => d.Id == chosen?.Id);
        }
    }

    private async Task ChooseAsync(string route, ComboBox box)
    {
        if (_loading || _busy || _routes == null || box.SelectedItem is not EngineDeviceInfo device) return;
        await WorkAsync(async () =>
        {
            // Si el chat sonaba en los mismos audífonos, se cambia con ellos.
            bool chatToo = route == "game" && _mixer?.ChatOutput?.Id == _routes.GameOutput?.Id;
            string error = route == "game" ? await _routes.ChooseAsync("game", null, device) : await _routes.ChooseAsync("mic", device, null);
            if (error == "" && chatToo) _mixer!.ChooseChatOutput(device.Id);
            return error;
        });
        ShowDevices();
    }

    // ---------------------------------------------------------------- encender, apagar y mover

    private bool IsOn(string channel) => channel switch
    {
        "game" => _routes?.State.GameRoute.Active == true,
        "mic" => _routes?.State.MicRoute.Active == true,
        "chat" => _mixer?.ChatActive == true,
        _ => true
    };

    internal async Task SwitchAsync(string channel)
    {
        if (_routes == null || _mixer == null || _busy) { ShowState(); return; }
        await WorkAsync(async () =>
        {
            bool on = !IsOn(channel);
            if (channel != "chat") return on ? await _routes.StartAsync(channel) : await _routes.StopAsync(channel);
            string error = await _mixer.ToggleChatAsync();
            // Los programas del chat entran y salen del cable con el canal: así nunca se quedan mudos.
            if (error == "")
                foreach (var p in _list.Where(p => p.Channel == "chat"))
                    await Task.Run(() => Send(p, on ? _routes.CableInput(RouteControl.ChatCable)?.Id ?? "" : "", !on));
            return error;
        });
    }

    private async Task WorkAsync(Func<Task<string>> work)
    {
        _busy = true;
        Channels.IsEnabled = false;
        try
        {
            string message = await work();
            if (message != "") Say(message);
        }
        finally { _busy = false; Channels.IsEnabled = true; }
        await RefreshAsync();
    }

    /// <summary>Cambia la salida del programa en Windows. Con <paramref name="onlyCables"/> respeta otra salida elegida a mano.</summary>
    private static bool Send(Program p, string device, bool onlyCables)
    {
        bool ok = true;
        foreach (uint id in p.Ids)
        {
            if (onlyCables && !IsCableId(AppOutput.Get(id))) continue;
            ok &= AppOutput.Set(id, device);
        }
        return ok;
    }

    private static volatile HashSet<string> _cableIds = [];
    private static bool IsCableId(string id) => _cableIds.Contains(id);

    /// <summary>Lleva un programa a otro canal. Devuelve lo que haya que decirle al usuario.</summary>
    internal async Task<string> MoveAsync(Program p, string channel)
    {
        if (_routes == null || _mixer == null) return "";
        if (channel == "mic") return "En Tu voz solo entra tu micrófono.";
        if (p.Process == WindowsAudioSessionManager.SystemSounds) return "Los avisos de Windows siempre van en Sistema.";
        if (channel == p.Channel && p.Stuck == "") return "";
        string cable = channel == "game" ? RouteControl.GameCable : channel == "chat" && _mixer.ChatActive ? RouteControl.ChatCable : "";
        string device = "";
        if (cable != "")
        {
            if (_routes.Render.Count == 0) await _routes.RefreshDevicesAsync();
            device = _routes.CableInput(cable)?.Id ?? "";
            if (device == "") return $"No encuentro {cable}. Instala VB-CABLE A+B para usar este canal.";
        }
        // Primero el canal: un programa enviado a un cable sin nadie al otro lado se queda mudo.
        if (channel == "game" && !IsOn("game") && await _routes.StartAsync("game") is { Length: > 0 } error) return error;
        if (!await Task.Run(() => Send(p, device, device == ""))) return $"Windows no dejó mover {p.Name}. Cámbialo en Configuración, Sonido, Mezclador de volumen.";
        _mixer.AssignChannel(p.Process, channel);
        _moved[p.Process] = (channel, Environment.TickCount64);
        return $"{p.Name} ahora va a {NameOf(channel)}.";
    }

    private static string NameOf(string channel) => ChannelList.First(c => c.Key == channel).Name;

    private async Task OnChannelAsync(string channel)
    {
        if (_selected is not { } p) { Say("Primero toca un programa de la izquierda."); return; }
        Select(null);
        if (!_busy) await WorkAsync(() => MoveAsync(p, channel));
    }

    // ---------------------------------------------------------------- lectura

    /// <summary>Lee dónde suena de verdad cada programa. Se ejecuta fuera del hilo de la interfaz.</summary>
    private List<Program> Read()
    {
        var cables = _routes!.Render.Where(d => RouteControl.IsCable(d.Name)).ToList();
        _cableIds = cables.Select(d => d.Id).ToHashSet();
        var result = new List<Program>();
        foreach (var group in _sessions!.Sessions.GroupBy(s => s.ProcessName))
        {
            if (group.Key.StartsWith("audiohd", StringComparison.Ordinal) || group.Key.StartsWith("audio_hd", StringComparison.Ordinal)) continue;
            var ids = group.Select(s => s.ProcessId).Distinct().ToList();
            var live = group.Where(s => s.Active).ToList();
            var tracks = live.Count > 0 ? live : group.ToList();
            var devices = tracks.Select(s => s.DeviceName).Distinct().ToList();
            // Callado, un programa conserva sesiones viejas en varias salidas: cuenta la predeterminada.
            if (live.Count == 0 && devices.Count > 1) devices = [devices.Contains(_sessions.DefaultDevice) ? _sessions.DefaultDevice : devices[0]];
            string asked = group.Key == WindowsAudioSessionManager.SystemSounds ? "" : ids.Select(AppOutput.Get).FirstOrDefault(IsCableId) ?? "";
            string askedName = cables.FirstOrDefault(d => d.Id == asked)?.Name ?? "";
            string wire = askedName != "" ? askedName : devices.All(RouteControl.IsCable) ? devices[0] : "";
            string channel = ChannelOf(group.Key, wire);
            string stuck = "";
            if (_moved.TryGetValue(group.Key, out var move))
            {
                long age = Environment.TickCount64 - move.At;
                // El repaso de Windows tarda hasta 2 s; mientras, se muestra lo pedido.
                if (age < 5000) channel = move.Channel;
                else if (live.Count > 0 && (askedName != "" ? !devices.Contains(askedName) : devices.All(RouteControl.IsCable)))
                    stuck = askedName != "" ? "Ciérralo y ábrelo para que cambie" : "Sigue en el cable: ciérralo y ábrelo";
                else if (age > 60000) _moved.Remove(group.Key);
            }
            result.Add(new Program(group.Key, AudioStudioView.Nice(group.Key), channel, ids, devices, tracks, stuck));
        }
        return result.OrderBy(p => Array.FindIndex(ChannelList, c => c.Key == p.Channel)).ThenBy(p => p.Name).ToList();
    }

    private string ChannelOf(string process, string wire)
    {
        if (wire.StartsWith(RouteControl.GameCable, StringComparison.Ordinal)) return "game";
        if (wire.StartsWith(RouteControl.ChatCable, StringComparison.Ordinal)) return "chat";
        string own = _mixer!.Apps.Of(process);
        return own == "game" ? AppChannels.Automatic(process) : own;
    }

    internal async Task RefreshAsync()
    {
        if (_routes == null || _sessions == null || _mixer == null || _reading) return;
        _reading = true;
        try { _list = await Task.Run(Read); }
        finally { _reading = false; }
        // El motor puede tardar en arrancar: se insiste hasta tener dispositivos.
        if (_phonesBox.ItemsSource == null) await LoadDevicesAsync();
        ShowState();
    }

    // ---------------------------------------------------------------- pantalla

    private void Say(string text) { _message = text; _messageUntil = Environment.TickCount64 + 7000; ShowHint(); }

    private void ShowHint()
    {
        if (_message != "" && Environment.TickCount64 > _messageUntil) _message = "";
        TxtHint.Text = _selected != null ? $"Toca el canal al que quieres llevar {_selected.Name}. Esc para cancelar."
            : _message != "" ? _message : "Toca un programa y luego un canal para cambiar el cable de sitio. También puedes arrastrarlo.";
    }

    private static string Join(IEnumerable<string> names) => string.Join(", ", names);

    private void ShowState()
    {
        if (_routes == null || _sessions == null || _mixer == null) return;
        var state = _routes.State;
        ShowPrograms();
        foreach (var (key, _, brush) in ChannelList)
        {
            var plug = _channels[key];
            var inside = _list.Where(p => p.Channel == key).ToList();
            bool on = IsOn(key), silent = !on && inside.Any(p => p.Devices.All(RouteControl.IsCable));
            string problem = key == "game" ? state.GameRoute.LastError : key == "mic" ? state.MicRoute.LastError : "";
            // Con color solo lo que está en uso.
            plug.SetColor(on && (plug.Switch != null || inside.Count > 0) ? brush : null, silent || problem != "");
            plug.SetJacks(brush);
            if (plug.Switch != null) plug.Switch.IsChecked = on;
            plug.Note = key switch
            {
                _ when silent => $"Apagado: {Join(inside.Select(p => p.Name))} no se oye",
                "game" or "mic" when !on && problem != "" => problem,
                "chat" when !on => "Sin mejora de voces",
                "game" or "mic" when !on => "Apagado",
                "game" => $"Retardo de {state.GameRoute.EngineP50Ms:0} ms",
                "mic" => $"Retardo de {state.MicRoute.EngineP50Ms + state.MicModeLatencyMs:0} ms",
                "chat" => "Voces mejoradas",
                _ => inside.Count == 0 ? "Ningún programa" : inside.Count == 1 ? "1 programa" : $"{inside.Count} programas"
            };
        }
        _mic.Note = "";
        _phones.Note = "";
        bool voice = IsOn("mic");
        string cable = _routes.MicOutput?.Name.Replace(" Input", " Output").Split(" (")[0] ?? "CABLE Output";
        _apps.Note = voice ? $"Reciben tu voz limpia. Elige {cable} como micrófono en cada uno." : "Sin tu voz: enciende el canal Tu voz.";
        var (pc, mic) = _recorded();
        _record.Note = "Graba " + (pc == "" ? "lo que oyes" : "lo que suena en " + AudioStudioView.Short(pc)) +
            (mic == "" ? ", sin tu voz." : RouteControl.IsCable(mic) ? " y tu voz limpia." : " y tu micrófono sin limpiar.");
        ShowExtra();
        ShowDevices();
        ShowHint();
        Dispatcher.BeginInvoke(DrawCables, DispatcherPriority.Loaded);
    }

    private void ShowPrograms()
    {
        TxtNoPrograms.Visibility = _list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (string gone in _programs.Keys.Except(_list.Select(p => p.Process)).ToList())
        {
            Programs.Children.Remove(_programs[gone]);
            _programs.Remove(gone);
            if (_selected?.Process == gone) Select(null);
        }
        for (int i = 0; i < _list.Count; ++i)
        {
            var p = _list[i];
            if (!_programs.TryGetValue(p.Process, out var plug))
            {
                plug = _programs[p.Process] = new RoutePlug(p.Process, (Style)Resources["PlugBody"], false, true) { Title = p.Name };
                plug.Body.MinHeight = 52;
                plug.Margin = new Thickness(0, 0, 0, 10);
                plug.Body.PreviewMouseLeftButtonDown += (_, e) => { _pressed = e.GetPosition(Board); };
                plug.Body.Click += (_, _) => Toggle(p.Process);
                plug.Body.PreviewMouseMove += (_, e) => TryDrag(p.Process, e);
            }
            plug.Note = p.Stuck != "" ? p.Stuck : p.Process == WindowsAudioSessionManager.SystemSounds ? "Sonidos de Windows" : "";
            plug.SetColor(null, p.Stuck != "");
            plug.SetJacks(ChannelList.First(c => c.Key == p.Channel).Brush);
            int at = Programs.Children.IndexOf(plug);
            if (at == i) continue;
            if (at >= 0) Programs.Children.RemoveAt(at);
            Programs.Children.Insert(i, plug);
        }
    }

    /// <summary>Salidas que no son los audífonos elegidos y por las que también suena algo.</summary>
    private void ShowExtra()
    {
        var wanted = Paths().Where(p => p.Target != "phones").Select(p => p.Target).Distinct().ToList();
        foreach (string gone in _extra.Keys.Except(wanted).ToList()) { Targets.Children.Remove(_extra[gone]); _extra.Remove(gone); }
        foreach (string name in wanted.Except(_extra.Keys).ToList())
        {
            var plug = _extra[name] = new RoutePlug(name, (Style)Resources["PlugBody"], true, false) { Title = AudioStudioView.Short(name), Note = "También suena aquí" };
            plug.Body.Focusable = false;
            Targets.Children.Insert(1, plug);
        }
    }

    private string Phones => (_phonesBox.SelectedItem as EngineDeviceInfo)?.Name ?? _sessions?.DefaultDevice ?? "";

    /// <summary>Qué salida real alimenta cada canal encendido.</summary>
    private IEnumerable<(string Channel, string Target)> Paths()
    {
        foreach (var (key, _, _) in ChannelList)
        {
            if (key == "mic") continue;
            IEnumerable<string> devices;
            if (key == "game") devices = IsOn("game") ? [_routes!.State.GameRoute.OutputName] : [];
            else if (key == "chat" && IsOn("chat")) devices = [_mixer!.ChatOutput?.Name ?? Phones];
            else
            {
                devices = _list.Where(p => p.Channel == key).SelectMany(p => p.Devices).Where(d => !RouteControl.IsCable(d)).ToList();
            }
            foreach (string device in devices.Where(d => d != "" && !RouteControl.IsCable(d)).Distinct())
                yield return (key, device == Phones ? "phones" : device);
        }
    }

    // ---------------------------------------------------------------- cables

    private void DrawCables()
    {
        if (!IsVisible || _routes == null || _sessions == null || Board.ActualWidth < 10) return;
        var lines = new List<(Point A, Point B, string Channel, string Kind, RoutePlug Source)>();
        foreach (var p in _list)
            if (_programs.TryGetValue(p.Process, out var plug)) Add(plug, _channels[p.Channel], p.Channel, "in");
        Add(_mic, _channels["mic"], "mic", "in");
        foreach (var (channel, target) in Paths()) Add(_channels[channel], target == "phones" ? _phones : _extra.GetValueOrDefault(target), channel, "out");
        if (IsOn("mic"))
        {
            Add(_channels["mic"], _apps, "mic", "out");
            if (RouteControl.IsCable(_recorded().Voice)) Add(_channels["mic"], _record, "mic", "out");
        }

        // Solo se rehace si algo cambió de sitio.
        string shape = string.Join("|", lines.Select(l => $"{l.Channel}{l.Kind}{l.A.X:0},{l.A.Y:0},{l.B.X:0},{l.B.Y:0}"));
        if (shape == _drawn) return;
        _drawn = shape;
        Cables.Children.Clear();
        _cables.Clear();
        foreach (var l in lines)
        {
            var geometry = Curve(l.A, l.B);
            var shadow = new Path { Data = geometry, Stroke = Brushes.Black, StrokeThickness = 7, Opacity = 0.28, RenderTransform = new TranslateTransform(0, 4) };
            var line = Line(geometry, l.Channel);
            line.Tag = l.Kind;
            Cables.Children.Add(shadow);
            _cables.Add(new Cable(line, l.Source, l.Channel));
        }
        foreach (var c in _cables) Cables.Children.Add(c.Line);
        Glow();

        void Add(RoutePlug from, RoutePlug? to, string channel, string kind)
        {
            if (to == null || !from.IsVisible || !to.IsVisible || !to.IsDescendantOf(Board) || from.ActualWidth < 1 || to.ActualWidth < 1) return;
            lines.Add((from.RightJack(Board), to.LeftJack(Board), channel, kind, from));
        }
    }

    private static Geometry Curve(Point a, Point b)
    {
        // Cuelga un poco, como un cable de verdad.
        double reach = Math.Max(50, Math.Abs(b.X - a.X) * 0.45), sag = 14 + Math.Abs(b.Y - a.Y) * 0.05;
        var figure = new PathFigure { StartPoint = a, IsFilled = false };
        figure.Segments.Add(new BezierSegment(new Point(a.X + reach, a.Y + sag), new Point(b.X - reach, b.Y + sag), b, true));
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        return geometry;
    }

    private static Path Line(Geometry? data, string channel)
    {
        var line = new Path { Data = data, StrokeThickness = 5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        line.SetResourceReference(Shape.StrokeProperty, ChannelList.First(c => c.Key == channel).Brush);
        return line;
    }

    /// <summary>Ilumina los cables por los que pasa sonido ahora.</summary>
    private void Glow()
    {
        if (_routes == null || Window.GetWindow(this)?.WindowState == WindowState.Minimized) return;
        var heard = new Dictionary<string, double>();
        foreach (var p in _list)
        {
            double peak = 0;
            foreach (var t in p.Tracks)
                try { peak = Math.Max(peak, t.MeterControl?.MasterPeakValue ?? 0); } catch { /* La sesión se cerró entre dos repasos. */ }
            heard["in:" + p.Process] = peak;
            heard["out:" + p.Channel] = Math.Max(peak, heard.GetValueOrDefault("out:" + p.Channel));
        }
        heard["in:mic"] = Voiced.In;
        heard["out:mic"] = Voiced.Out;
        // Se enciende al instante y se apaga despacio: sin parpadeo entre palabras.
        foreach (var (key, peak) in heard) _levels[key] = peak > 0.003 ? 1 : Math.Max(0, _levels.GetValueOrDefault(key) - 0.04);
        foreach (var c in _cables)
        {
            bool enters = (string)c.Line.Tag == "in";
            bool leaving = _selected != null && enters && c.Source.Key == _selected.Process;
            c.Line.Opacity = leaving ? 0.25 : 0.55 + 0.45 * _levels.GetValueOrDefault(enters ? "in:" + c.Source.Key : "out:" + c.Channel);
        }
    }

    /// <summary>Nivel del micrófono antes y después de limpiarlo; lo pone la ventana principal.</summary>
    internal (float In, float Out) Voiced { get; set; }

    // ---------------------------------------------------------------- elegir y arrastrar

    private void Toggle(string process)
    {
        if (_dragging) return;
        Select(_selected?.Process == process ? null : _list.FirstOrDefault(p => p.Process == process));
    }

    internal void Select(Program? program)
    {
        if (_selected != null && _programs.TryGetValue(_selected.Process, out var old)) old.Selected = false;
        _selected = program;
        Loose.Children.Clear();
        _loose = null;
        _dragging = false;
        if (program != null && _programs.TryGetValue(program.Process, out var plug))
        {
            plug.Selected = true;
            Loose.Children.Add(_loose = Line(null, program.Channel));
        }
        foreach (var c in _channels.Values) c.Selected = false;
        ShowHint();
    }

    private void TryDrag(string process, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragging) return;
        var move = e.GetPosition(Board) - _pressed;
        if (move.Length < 8) return;
        Select(_list.FirstOrDefault(p => p.Process == process));
        if (_selected == null) return;
        _dragging = true;
        Mouse.Capture(Board);
        e.Handled = true;
    }

    private RoutePlug? ChannelAt(Point p) => _channels.Values.FirstOrDefault(c => new Rect(c.TranslatePoint(default, Board), c.RenderSize) is var r && r.Contains(p));

    private void OnBoardMove(object sender, MouseEventArgs e)
    {
        if (_selected == null || _loose == null || !_programs.TryGetValue(_selected.Process, out var plug)) return;
        var at = e.GetPosition(Board);
        var over = ChannelAt(at);
        foreach (var c in _channels.Values) c.Selected = c == over;
        _loose.Data = Curve(plug.RightJack(Board), over?.LeftJack(Board) ?? at);
        _loose.SetResourceReference(Shape.StrokeProperty, ChannelList.First(c => c.Key == (over?.Key ?? _selected.Channel)).Brush);
    }

    private async void OnBoardUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        Mouse.Capture(null);
        var over = ChannelAt(e.GetPosition(Board));
        if (over != null) await OnChannelAsync(over.Key);
        else Select(null);
    }

    private void OnBoardDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == Board) Select(null);
    }
}
