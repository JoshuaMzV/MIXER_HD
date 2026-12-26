using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Audio_HD.Core.Engine;
using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.Views;

/// <summary>Ajustes en una lista: cada fila cambia algo de verdad y se aplica al momento.</summary>
public partial class SettingsView : UserControl
{
    private readonly Dictionary<string, Action> _sections;
    private readonly List<Action> _sync = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    private EngineService _engine = null!;
    private SettingsService _settings = null!;
    private RouteControl _routes = null!;
    private AudioStudioView _mixer = null!;
    private ClipsView _clips = null!;
    private SceneStudioView _studio = null!;
    private bool _showing, _busy;

    public SettingsView()
    {
        InitializeComponent();
        _sections = new()
        {
            ["General"] = General, ["Audio"] = Audio, ["Clips"] = Clips, ["Studio"] = Studio, ["Atajos"] = Shortcuts, ["Cuentas"] = Accounts
        };
        foreach (string name in _sections.Keys)
        {
            var item = new RadioButton { Content = name, Style = (Style)Resources["Section"] };
            item.Checked += (_, _) => Open(name);
            Sections.Children.Add(item);
        }
        _timer.Tick += (_, _) => Sync();
        IsVisibleChanged += async (_, _) =>
        {
            _timer.IsEnabled = IsVisible;
            if (!IsVisible || _routes == null) return;
            var first = Sections.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true) ?? (RadioButton)Sections.Children[0];
            if (first.IsChecked == true) Open((string)first.Content);
            else first.IsChecked = true;
            if (await _routes.RefreshDevicesAsync()) Sync();
        };
    }

    /// <summary>Pide abrir otra sección de la app.</summary>
    public event EventHandler<ShellSection>? Go;
    public event EventHandler? EngineRestart;

    internal void Attach(EngineService engine, SettingsService settings, RouteControl routes, AudioStudioView mixer, ClipsView clips, SceneStudioView studio) =>
        (_engine, _settings, _routes, _mixer, _clips, _studio) = (engine, settings, routes, mixer, clips, studio);

    internal void Show(string section) => Sections.Children.OfType<RadioButton>().First(r => (string)r.Content == section).IsChecked = true;

    private void Open(string name)
    {
        _sync.Clear();
        Rows.Children.Clear();
        TxtTitle.Text = name;
        Fail("");
        Scroll.ScrollToTop();
        _sections[name]();
        Sync();
    }

    /// <summary>Pone cada control como está de verdad, también si se cambió en otra pantalla.</summary>
    private void Sync()
    {
        if (_busy) return;
        _showing = true;
        foreach (var update in _sync) update();
        _showing = false;
    }

    private void Fail(string text)
    {
        TxtError.Text = text;
        TxtError.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task RunAsync(Func<Task<string>> work)
    {
        if (_busy) return;
        _busy = true;
        Rows.IsEnabled = false;
        try { Fail(await work()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Fail("Windows no permitió el cambio: " + ex.Message); }
        finally { _busy = false; Rows.IsEnabled = true; Sync(); }
    }

    // ---------------------------------------------------------------- piezas

    private TextBlock Row(string name, string note, FrameworkElement control)
    {
        var title = new TextBlock { Text = name, FontSize = 15.5, TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextDark");
        var detail = new TextBlock { Text = note, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), Visibility = note == "" ? Visibility.Collapsed : Visibility.Visible };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        AutomationProperties.SetName(control, name);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(28, 0, 0, 0);
        DockPanel.SetDock(control, Dock.Right);
        var line = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 13, 0, 13),
            Child = new DockPanel { Children = { control, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, detail } } } }
        };
        line.SetResourceReference(Border.BorderBrushProperty, "BgCard");
        Rows.Children.Add(line);
        return detail;
    }

    private void Note(TextBlock detail, Func<string> text) => _sync.Add(() => { string now = text(); detail.Text = now; detail.Visibility = now == "" ? Visibility.Collapsed : Visibility.Visible; });

    private TextBlock Toggle(string name, string note, Func<bool> read, Func<bool, Task<string>> write)
    {
        var box = new ToggleButton { Style = (Style)FindResource("ToggleSwitch") };
        box.Click += async (_, _) => { bool on = box.IsChecked == true; await RunAsync(() => write(on)); };
        _sync.Add(() => box.IsChecked = read());
        return Row(name, note, box);
    }

    private TextBlock Choice<T>(string name, string note, IReadOnlyList<(T Value, string Text)> all, Func<T> read, Func<T, Task<string>> write)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (value, text) in all)
        {
            var item = new RadioButton { Content = text, Style = (Style)FindResource("SegmentedButton"), GroupName = "Set" + name, Margin = new Thickness(4, 0, 0, 0) };
            item.Click += async (_, _) => await RunAsync(() => write(value));
            _sync.Add(() => item.IsChecked = EqualityComparer<T>.Default.Equals(read(), value));
            panel.Children.Add(item);
        }
        return Row(name, note, panel);
    }

    private TextBlock Device(string name, string note, Func<IReadOnlyList<EngineDeviceInfo>> all, Func<EngineDeviceInfo?> read, Func<EngineDeviceInfo, Task<string>> write)
    {
        var box = new ComboBox { Width = 300, FontSize = 13.5, DisplayMemberPath = "Name" };
        _sync.Add(() =>
        {
            if (box.IsDropDownOpen) return;
            var now = all();
            if (box.ItemsSource is not IReadOnlyList<EngineDeviceInfo> old || !old.SequenceEqual(now)) box.ItemsSource = now;
            string? id = read()?.Id;
            box.SelectedItem = now.FirstOrDefault(d => d.Id == id);
        });
        box.SelectionChanged += async (_, _) => { if (!_showing && !_busy && box.SelectedItem is EngineDeviceInfo d) await RunAsync(() => write(d)); };
        return Row(name, note, box);
    }

    private TextBlock Command(string name, string note, string label, Action click, Func<bool>? enabled = null)
    {
        var button = new Button { Content = label, FontSize = 13.5, Padding = new Thickness(14, 6, 14, 6) };
        button.Click += (_, _) => click();
        if (enabled != null) _sync.Add(() => button.IsEnabled = enabled());
        return Row(name, note, button);
    }

    private void Keys(string name, string keys, string note = "")
    {
        var text = new TextBlock { Text = keys, FontSize = 13.5 };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextDark");
        var box = new Border { Child = text, Padding = new Thickness(12, 5, 12, 5), CornerRadius = new CornerRadius(2) };
        box.SetResourceReference(Border.BackgroundProperty, "BgDark");
        Row(name, note, box);
    }

    private static Func<T, Task<string>> Now<T>(Action<T> change) => value => { change(value); return Task.FromResult(""); };

    private Action<T> Save<T>(Action<UiSettingsModel, T> change) => value =>
    {
        var ui = _settings.Load();
        change(ui, value);
        _settings.Save(ui);
    };

    private static async Task<string> Sent(Task<bool> command) => await command ? "" : "El motor de audio no responde.";

    // ---------------------------------------------------------------- secciones

    private void General()
    {
        Toggle("Abrir con Windows", "Arranca junto al reloj, sin mostrar la ventana.", () => AutoStart.Enabled, Now<bool>(on => AutoStart.Enabled = on));
        Toggle("Seguir en segundo plano al cerrar", "Con esto apagado, cerrar la ventana también apaga el audio y Clips.",
            () => _settings.Load().CloseToTray, Now(Save<bool>((ui, on) => ui.CloseToTray = on)));
        Command("Carpeta de datos", "Tus ajustes y el registro de errores.", "Abrir", () => Process.Start(new ProcessStartInfo(_settings.Folder) { UseShellExecute = true }));
        var version = new TextBlock { FontSize = 14, Text = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "" };
        version.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        Row("Versión", "", version);
    }

    private void Audio()
    {
        Device("Tus audífonos", "Por donde oyes el juego y el chat.", () => _routes.Outputs, () => _routes.GameOutput, async d =>
        {
            bool chatToo = _mixer.ChatOutput?.Id == _routes.GameOutput?.Id;
            string error = await _routes.ChooseAsync("game", null, d);
            if (error == "" && chatToo) _mixer.ChooseChatOutput(d.Id);
            return error;
        });
        Device("Tu micrófono", "", () => _routes.Mics, () => _routes.MicInput, d => _routes.ChooseAsync("mic", d, null));
        var clean = Choice("Limpieza del micrófono", "", [("off", "Apagada"), ("standard", "Normal"), ("max", "Máxima")], () => _mixer.CleanMode,
            mode => Sent(_engine.SetStringParamAsync("mic", "mic_clean_mode", mode)));
        Note(clean, () => _mixer.CleanMode == "max" ? "Más calidad con ruido fuerte, unos 20 ms más de retardo." : _mixer.CleanMode == "off" ? "Se oye tu micrófono tal cual, con su ruido." : "Buena para casi todo.");
        Toggle("Efectos del juego", "Apágalos para oír el juego sin cambios.", () => !_routes.State.GameBypass, on => Sent(_engine.SetBypassAsync("game", !on)));
        Toggle("Efectos de tu voz", "Apágalos para enviar tu voz sin cambios.", () => !_routes.State.MicBypass, on => Sent(_engine.SetBypassAsync("mic", !on)));
        Toggle("Bajar la música cuando alguien habla", "La cantidad se elige en el Mixer, en Música.", () => _mixer.Duck.Music, Now<bool>(on => _mixer.Duck = (on, _mixer.Duck.Browser)));
        Toggle("Bajar el navegador cuando alguien habla", "", () => _mixer.Duck.Browser, Now<bool>(on => _mixer.Duck = (_mixer.Duck.Music, on)));
        Device("Cable del juego", "De dónde toma el sonido del juego. Lo normal es CABLE-A.", () => _routes.Capture, () => _routes.GameInput, d => _routes.ChooseAsync("game", d, null));
        Device("Cable de tu voz", "Por dónde sale tu voz limpia. Lo normal es CABLE.", () => _routes.Render, () => _routes.MicOutput, d => _routes.ChooseAsync("mic", null, d));
        Command("Motor de audio", "Reinícialo si el sonido se queda raro. Habrá un corte de unos segundos.", "Reiniciar", () => EngineRestart?.Invoke(this, EventArgs.Empty));
    }

    private void Clips()
    {
        Toggle("Clips encendido", "Tiene siempre listos los últimos segundos de tu pantalla.", () => _clips.Armed, async on =>
        {
            await _clips.SetArmedAsync(on);
            return _clips.Armed == on ? "" : "Clips no responde.";
        });
        Choice("Guardar los últimos", "", [(15, "15 s"), (30, "30 s"), (60, "60 s")], () => _clips.Seconds, Now<int>(s => _clips.Choose(_clips.Quality, s)));
        var quality = Choice("Calidad", "", [("discord", "Discord"), ("high", "Alta"), ("low", "Bajo consumo")], () => _clips.Quality, Now<string>(q => _clips.Choose(q, _clips.Seconds)));
        Note(quality, () => _clips.Quality switch { "high" => "1080p a 60 fps.", "low" => "720p a 30 fps.", _ => "720p a 60 fps, hasta 20 MB." });
        Command("Carpeta de clips", "", "Abrir", _clips.OpenFolder);
        Command("Cambiar carpeta de clips", "Por defecto: Vídeos\\AudioHD_Clips", "Cambiar...", () =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Elegir carpeta para guardar los clips" };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                _ = Task.Run(() => PipeClient.Send("audiohd_clips", System.Text.Json.JsonSerializer.Serialize(new { cmd = "set_config", output_dir = dlg.FolderName }), 1500));
            }
        });
        Command("Qué sonido se graba", "Salida del PC, tu voz y sus volúmenes.", "Ir a Clips", () => Go?.Invoke(this, ShellSection.Clips));
    }

    private void Studio()
    {
        var panels = Command("Paneles sueltos", "", "Devolver a su sitio", () => { _studio.DockAll(); Sync(); }, () => _studio.FloatingCount > 0);
        Note(panels, () => _studio.FloatingCount == 0 ? "Todos están en su sitio." : "Útil si uno quedó en un monitor que ya no está.");
        Command("Carpeta de grabaciones", "", "Abrir", _studio.OpenRecordings);
        Command("Escenas, calidad y transiciones", "Se cambian en Studio, donde se ve el resultado.", "Ir a Studio", () => Go?.Invoke(this, ShellSection.Studio));
    }

    private void Shortcuts()
    {
        Keys("Guardar un clip", "Alt+F10", "Funciona con el juego delante.");
        var box = new ComboBox { Width = 150, FontSize = 13.5, ItemsSource = ClipsView.HotkeyChoices };
        box.SelectionChanged += (_, _) => { if (!_showing && box.SelectedItem is string keys) { _clips.Hotkey = keys; Sync(); } };
        _sync.Add(() => { if (!box.IsDropDownOpen) box.SelectedItem = _clips.Hotkey; });
        Note(Row("Abrir la ventana sobre el juego", "", box), () => _clips.HotkeyNote);
        Keys("Reproducir o pausar un clip", "Espacio", "En Clips.");
        Keys("Preparar una escena", "1 a 9", "En Studio.");
        Keys("Sacar una escena al aire", "Doble clic", "Sobre la escena, en Studio.");
    }

    private void Accounts()
    {
        var saved = StreamSettings.Load(_studio.StreamPath);
        foreach (var info in StreamSettings.Known)
        {
            bool has = saved.Services.Any(s => s.Id == info.Id && s.ProtectedKey != "");
            Command(info.Name, has ? "Clave guardada y cifrada en este PC." : "Sin clave.", has ? "Cambiar" : "Añadir clave", () => { Go?.Invoke(this, ShellSection.Studio); _studio.OpenAccounts(); });
        }
        Command("Chat en directo", "Los canales de Twitch y Kick que lees en Studio.", "Ir a Studio", () => Go?.Invoke(this, ShellSection.Studio));
        Command("Actualizaciones", $"Versión actual: {GitHubUpdater.CurrentVersion}", "Buscar actualizaciones", () => _ = GitHubUpdater.CheckAndPromptAsync());
    }
}
