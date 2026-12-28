using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Audio_HD.Controls;
using Audio_HD.Core.Engine;
using Audio_HD.Services;
using Audio_HD.ViewModels;

namespace Audio_HD.Views;

/// <summary>Ver, recortar y compartir clips. También maneja AudioHD.Clips, el proceso que los graba.</summary>
public partial class ClipsView : UserControl
{
    /// <summary>Lo que se recuerda entre sesiones.</summary>
    public sealed class Saved
    {
        public string Quality { get; set; } = "discord";
        public int Duration { get; set; } = 30;
        public string GameDevice { get; set; } = "";
        public string MicDevice { get; set; } = "";
        public double GameVolume { get; set; } = 100;
        public double MicVolume { get; set; } = 100;
        public double PlayerVolume { get; set; } = 0.7;
        public string Hotkey { get; set; } = "Alt+G";
        public double? OverlayLeft { get; set; }
        public double? OverlayTop { get; set; }
        public bool OverlayPinned { get; set; } = true;
        public string? OutputFolder { get; set; }
    }

    private readonly DispatcherTimer _play = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer _saveSoon = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer _monitor = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly LevelFeed _levels;
    private EngineService? _engine;
    private ShellViewModel? _shell;
    private Process? _process;
    private CancellationTokenSource _clipStop = new(), _listStop = new();
    private ClipItem? _clip;
    private string _file = "", _lastSaved = "";
    private bool _loading = true, _playing, _busy, _polling;
    private TimeSpan? _resume;

    public ClipsView()
    {
        InitializeComponent();
        _levels = new LevelFeed(this, (CmbGameAudio, SldGame, MeterGame), (CmbMicAudio, SldMic, MeterMic));
        _play.Tick += (_, _) => FollowVideo();
        _saveSoon.Tick += (_, _) => { _saveSoon.Stop(); SaveSettings(); };
        _monitor.Tick += async (_, _) => await PollAsync();
        IsVisibleChanged += (_, _) => { if (IsVisible) OpenClip(_clip ?? LstClips.SelectedItem as ClipItem); else CloseVideo(); };
        KeyDown += OnKey;
        ShowClip(null);
        ShowState();
    }

    /// <summary>Archivo de ajustes de Clips; las pruebas usan otro.</summary>
    public static string SettingsPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioHD", "clips_ui.json");

    public Saved Settings { get; private set; } = new();
    public bool Running { get; private set; }
    public bool Armed { get; private set; }
    public IReadOnlyList<ClipItem> Clips { get; private set; } = [];
    public int Seconds => Rdo15.IsChecked == true ? 15 : Rdo60.IsChecked == true ? 60 : 30;

    /// <summary>Cambió el estado de la grabación o la lista de clips.</summary>
    public event EventHandler? Changed;
    public event EventHandler? OverlayRequested;
    public event EventHandler<string>? ClipSavedToast;
    public event EventHandler<string>? HotkeyChanged;

    public void Attach(EngineService engine, ShellViewModel shell)
    {
        _engine = engine;
        _shell = shell;
        LoadSettings();
        ClipFiles.ForgetCopies();
        StartProcess();
        _monitor.Start();
        _ = RefreshListAsync();
        _ = RefreshDevicesAsync();
    }

    public void Shutdown()
    {
        _monitor.Stop();
        _levels.Stop();
        CloseVideo();
        if (_saveSoon.IsEnabled) SaveSettings();
        try
        {
            // Síncrono: al salir, una tarea en segundo plano moriría antes de enviar la orden.
            Send(new { cmd = "shutdown" });
            if (_process is { HasExited: false } && !_process.WaitForExit(1000)) _process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        ClipFiles.ForgetCopies();
    }

    // ---------------------------------------------------------------- proceso que graba

    /// <summary>Con sufijo es una instancia de prueba y no toca la de la app.</summary>
    private static readonly string TestSuffix = Environment.GetEnvironmentVariable("AUDIOHD_CLIPS_PIPE_SUFFIX") ?? "";

    private static string? Send(object command) => PipeClient.Send("audiohd_clips" + TestSuffix, JsonSerializer.Serialize(command), 400);

    private void StartProcess()
    {
        try
        {
            if (_process is { HasExited: false }) return;
            string exe = Path.Combine(AppContext.BaseDirectory, "AudioHD.Clips.exe");
            if (!File.Exists(exe)) return;
            // La app es de instancia única: un Clips previo quedó huérfano y puede ser de otra versión.
            var orphans = TestSuffix != "" ? [] : Process.GetProcessesByName("AudioHD.Clips");
            if (orphans.Length > 0) Send(new { cmd = "shutdown" });
            foreach (var p in orphans)
                using (p)
                    if (!p.WaitForExit(1000)) p.Kill();
            _process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            string? answer = await Task.Run(() => Send(new { cmd = "get_state" }));
            bool running = false, armed = false;
            double seconds = 0, fps = 0, ram = 0;
            string last = "";
            ulong bytes = 0;
            if (!string.IsNullOrWhiteSpace(answer))
            {
                using var doc = JsonDocument.Parse(answer);
                var r = doc.RootElement;
                running = true;
                armed = r.GetProperty("armed").GetBoolean();
                seconds = r.GetProperty("buffer_seconds").GetDouble();
                fps = r.GetProperty("actual_fps").GetDouble();
                ram = r.GetProperty("ram_mb").GetDouble();
                last = r.GetProperty("last_clip").GetProperty("path").GetString() ?? "";
                bytes = r.GetProperty("last_clip").GetProperty("size_bytes").GetUInt64();
            }
            bool wasRunning = Running;
            (Running, Armed) = (running, armed);
            _shell?.UpdateClipsState(running, armed, seconds, fps, ram, last, bytes);
            if (running && !wasRunning) await SendConfigAsync();
            ShowState();
            // Alt+F10 lo atiende el proceso: así aparece aquí el clip que guardó.
            if (last != "" && last != _lastSaved) { _lastSaved = last; ClipSavedToast?.Invoke(this, last); await RefreshListAsync(last); }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        finally { _polling = false; }
    }

    private void ShowState()
    {
        TglArmed.IsChecked = Armed;
        TglArmed.IsEnabled = Running;
        BtnSave.IsEnabled = Armed && !_busy;
        TxtState.Text = !Running ? "Clips no responde. Cierra y vuelve a abrir la app."
            : Armed ? $"Listo: guarda los últimos {Seconds} s con Alt+F10" : "Apagado. Enciéndelo para poder guardar lo último que pasó";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetArmedAsync(bool on)
    {
        string? answer = await Task.Run(() => Send(new { cmd = on ? "arm" : "disarm" }));
        if (answer != null) Armed = on;
        ShowState();
    }

    /// <summary>Guarda lo último que pasó. Devuelve el error, o vacío si salió bien.</summary>
    public async Task<string> SaveNowAsync()
    {
        _busy = true;
        ShowState();
        try
        {
            string? answer = await Task.Run(() => Send(new { cmd = "save_clip" }));
            if (answer == null) return "Clips no respondió";
            using var doc = JsonDocument.Parse(answer);
            var r = doc.RootElement;
            if (!r.GetProperty("ok").GetBoolean()) return "No se pudo guardar: " + r.GetProperty("error").GetString();
            _lastSaved = r.GetProperty("path").GetString() ?? "";
            await RefreshListAsync(_lastSaved);
            return "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException) { return "Clips dio una respuesta que no se entiende"; }
        finally { _busy = false; ShowState(); }
    }

    private async Task SendConfigAsync()
    {
        bool high = RdoHigh.IsChecked == true;
        var config = new
        {
            version = 1,
            cmd = "set_config",
            preset = high ? "alta" : "discord_20mb",
            duration_s = Seconds,
            width = high ? 1920 : 1280,
            height = high ? 1080 : 720,
            fps = RdoLow.IsChecked == true ? 30 : 60,
            bitrate_kbps = high ? 8000 : 4800,
            // Vacío: sigue al dispositivo predeterminado de Windows.
            game_audio_device = CmbGameAudio.SelectedItem is EngineDeviceInfo { Id: not "" } g ? g.Name : "",
            mic_audio_device = CmbMicAudio.SelectedItem is EngineDeviceInfo { Id: not "" } m ? m.Name : "",
            game_volume = SldGame.Value / 100,
            mic_volume = SldMic.Value / 100
        };
        await Task.Run(() => Send(config));
    }

    // ---------------------------------------------------------------- ajustes

    private static readonly string[] Hotkeys = ["Alt+G", "Alt+F9", "Ctrl+Alt+G", "Ninguno"];

    private void LoadSettings()
    {
        try { if (File.Exists(SettingsPath)) Settings = JsonSerializer.Deserialize<Saved>(File.ReadAllText(SettingsPath)) ?? new(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        (Settings.Quality switch { "high" => RdoHigh, "low" => RdoLow, _ => RdoDiscord }).IsChecked = true;
        (Settings.Duration switch { 15 => Rdo15, 60 => Rdo60, _ => Rdo30 }).IsChecked = true;
        if (!string.IsNullOrWhiteSpace(Settings.OutputFolder))
            ClipFiles.Folder = Settings.OutputFolder!;
        SldGame.Value = Settings.GameVolume;
        SldMic.Value = Settings.MicVolume;
        SldPlayer.Value = Settings.PlayerVolume;
        CmbHotkey.ItemsSource = Hotkeys;
        CmbHotkey.SelectedItem = Hotkeys.Contains(Settings.Hotkey) ? Settings.Hotkey : Hotkeys[0];
        _loading = false;
        ShowState();
    }

    public void SaveSettings()
    {
        Settings.Quality = Quality;
        Settings.Duration = Seconds;
        Settings.GameVolume = SldGame.Value;
        Settings.MicVolume = SldMic.Value;
        Settings.PlayerVolume = SldPlayer.Value;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void SaveSoon() { _saveSoon.Stop(); _saveSoon.Start(); }

    public async Task RefreshDevicesAsync()
    {
        if (_engine == null) return;
        var devices = await _engine.ListDevicesAsync();
        if (!devices.Ok) return;
        await Dispatcher.InvokeAsync(() =>
        {
            _loading = true;
            // Predeterminado: es donde suena el juego, salvo que se elija otra salida.
            var outputs = new List<EngineDeviceInfo> { new("", "Predeterminado de Windows") };
            outputs.AddRange(devices.Render);
            CmbGameAudio.ItemsSource = outputs;
            CmbGameAudio.SelectedIndex = Math.Max(0, outputs.FindIndex(d => d.Id == Settings.GameDevice));
            var mics = new List<EngineDeviceInfo> { new("", "Sin tu voz") };
            mics.AddRange(devices.Capture);
            int mic = Settings.MicDevice == "-" ? 0 : mics.FindIndex(d => d.Id != "" && d.Id == Settings.MicDevice);
            foreach (string wanted in (string[])["CABLE Output", "JBL"])
                if (mic < 0) mic = mics.FindIndex(d => d.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase));
            CmbMicAudio.ItemsSource = mics;
            CmbMicAudio.SelectedIndex = mic >= 0 ? mic : Math.Min(1, mics.Count - 1);
            _loading = false;
        });
        await SendConfigAsync();
    }

    private void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        Settings.GameDevice = (CmbGameAudio.SelectedItem as EngineDeviceInfo)?.Id ?? "";
        Settings.MicDevice = CmbMicAudio.SelectedItem is EngineDeviceInfo { Id: not "" } m ? m.Id : "-";
        SaveSoon();
        _ = SendConfigAsync();
    }

    private void OnConfigClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SaveSoon();
        ShowState();
        _ = SendConfigAsync();
    }

    /// <summary>Lo mismo que tocar los botones de esta pantalla, para Ajustes.</summary>
    public void Choose(string quality, int seconds)
    {
        (quality switch { "high" => RdoHigh, "low" => RdoLow, _ => RdoDiscord }).IsChecked = true;
        (seconds switch { 15 => Rdo15, 60 => Rdo60, _ => Rdo30 }).IsChecked = true;
        SaveSettings();
        ShowState();
        _ = SendConfigAsync();
    }

    public string Quality => RdoHigh.IsChecked == true ? "high" : RdoLow.IsChecked == true ? "low" : "discord";
    public static IReadOnlyList<string> HotkeyChoices => Hotkeys;
    public string Hotkey { get => Settings.Hotkey; set => CmbHotkey.SelectedItem = value; }
    public string HotkeyNote => TxtHotkey.Text;
    public void OpenFolder() => OnFolderClick(this, new RoutedEventArgs());

    public void SetOutputFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        ClipFiles.Folder = folder;
        Settings.OutputFolder = folder;
        SaveSettings();
        _ = Task.Run(() => PipeClient.Send("audiohd_clips", JsonSerializer.Serialize(new { cmd = "set_config", output_dir = folder }), 1500));
        _ = RefreshListAsync();
    }

    /// <summary>De dónde sale lo que se graba: salida del PC (vacío, la predeterminada) y micrófono (vacío, sin voz).</summary>
    public (string Pc, string Voice) Recorded => ((CmbGameAudio.SelectedItem as EngineDeviceInfo) is { Id: not "" } g ? g.Name : "", (CmbMicAudio.SelectedItem as EngineDeviceInfo) is { Id: not "" } m ? m.Name : "");

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        SaveSoon();
        _ = SendConfigAsync();
    }

    private void OnHotkeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CmbHotkey.SelectedItem is not string key) return;
        Settings.Hotkey = key;
        SaveSoon();
        HotkeyChanged?.Invoke(this, key);
    }

    /// <summary>Dice si Windows aceptó el atajo.</summary>
    public void ShowHotkey(bool ok)
    {
        bool none = Settings.Hotkey == "Ninguno";
        TxtHotkey.Text = none ? "Ábrela con el botón de abajo o desde el icono junto al reloj." : ok ? "Funciona con el juego delante." : $"Otro programa ya usa {Settings.Hotkey}. Elige otro atajo.";
        BtnOverlay.ToolTip = none || !ok ? null : Settings.Hotkey;
    }

    private void OnSetupClick(object sender, RoutedEventArgs e)
    {
        bool open = Setup.Visibility != Visibility.Visible;
        Setup.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Library.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        if (open) _ = RefreshDevicesAsync();
    }

    private void OnOverlayClick(object sender, RoutedEventArgs e) => OverlayRequested?.Invoke(this, EventArgs.Empty);
    private async void OnArmedClick(object sender, RoutedEventArgs e) => await SetArmedAsync(TglArmed.IsChecked == true);

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        TxtState.Text = "Guardando…";
        string error = await SaveNowAsync();
        if (error != "") TxtState.Text = error;
    }

    // ---------------------------------------------------------------- biblioteca

    public async Task RefreshListAsync(string select = "")
    {
        _listStop.Cancel();
        var stop = _listStop = new CancellationTokenSource();
        var list = await Task.Run(() => ClipFiles.List(stop.Token));
        if (stop.IsCancellationRequested) return;
        Clips = list;
        string keep = select != "" ? select : _clip?.Path ?? "";
        // Un clip nuevo no interrumpe lo que se está viendo o recortando.
        if (select != "" && _clip != null && IsVisible && (_playing || Line.Start > 0 || Line.End < _clip.Seconds - 0.05)) keep = _clip.Path;
        LstClips.ItemsSource = list;
        LstClips.SelectedItem = list.Find(c => string.Equals(c.Path, keep, StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault();
        TxtCount.Text = list.Count == 1 ? "1 clip" : $"{list.Count} clips";
        if (list.Count == 0) ShowClip(null);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Abre un clip elegido desde la ventana sobre el juego.</summary>
    public void Select(ClipItem clip) => LstClips.SelectedItem = Clips.FirstOrDefault(c => c.Path == clip.Path);

    private void OnClipSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LstClips.SelectedItem is not ClipItem clip) return;
        if (_clip?.Path == clip.Path) { _clip = clip; return; }
        ShowClip(clip);
    }

    private void ShowClip(ClipItem? clip)
    {
        _clipStop.Cancel();
        _clipStop = new CancellationTokenSource();
        CloseVideo();
        _clip = clip;
        _resume = null;
        Editor.Visibility = clip != null ? Visibility.Visible : Visibility.Collapsed;
        TxtEmpty.Visibility = clip == null ? Visibility.Visible : Visibility.Collapsed;
        TxtEmpty.Text = "Aquí verás tus clips. Enciende Clips abajo y, cuando pase algo bueno, pulsa Alt+F10.";
        if (clip == null) return;
        TxtTitle.Text = clip.Title;
        BtnDelete.Content = "Borrar";
        TglPc.IsChecked = TglVoice.IsChecked = false;
        TglPc.Content = clip.Split ? "Silenciar el PC" : "Silenciar";
        TglVoice.Visibility = LblVoice.Visibility = clip.Split ? Visibility.Visible : Visibility.Collapsed;
        LblPc.Text = clip.Split ? "Sonido del PC" : "Sonido";
        TglPc.Visibility = LblPc.Visibility = clip.AudioTracks > 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtNote.Text = clip.AudioTracks == 1 ? "En este clip tu voz y el PC van juntos. Los nuevos los guardan por separado." : "";
        TxtNote.Visibility = TxtNote.Text != "" ? Visibility.Visible : Visibility.Collapsed;
        Line.Load(clip.Seconds, clip.Split ? 2 : Math.Min(clip.AudioTracks, 1));
        OnRangeChanged(this, EventArgs.Empty);
        if (!IsVisible) return;
        OpenClip(clip);
    }

    private void OpenClip(ClipItem? clip)
    {
        if (clip == null || !File.Exists(clip.Path)) return;
        _ = OpenTrackAsync();
        _ = DrawAsync(clip, _clipStop.Token);
    }

    private async Task DrawAsync(ClipItem clip, CancellationToken stop)
    {
        try
        {
            async Task Film()
            {
                if (await Task.Run(() => ClipFiles.FilmAsync(clip, stop), stop) is not { } file || stop.IsCancellationRequested) return;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(file);
                image.EndInit();
                image.Freeze();
                Line.Film = image;
            }
            async Task Wave(int row, int track)
            {
                var wave = await Task.Run(() => ClipFiles.WaveAsync(clip.Path, track, stop), stop);
                if (!stop.IsCancellationRequested) Line.SetWave(row, wave);
            }
            var work = new List<Task> { Film() };
            if (clip.Split) { work.Add(Wave(0, 1)); work.Add(Wave(1, 2)); }
            else if (clip.AudioTracks > 0) work.Add(Wave(0, 0));
            await Task.WhenAll(work);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or NotSupportedException) { }
    }

    private void OnFolderClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ClipFiles.Folder);
        Process.Start(new ProcessStartInfo(ClipFiles.Folder) { UseShellExecute = true });
    }

    // ---------------------------------------------------------------- reproductor

    private ClipCut Cut(ClipItem clip) => new(clip.Path, Line.Start, Line.End, clip.Seconds, clip.Split, TglPc.IsChecked != true, TglVoice.IsChecked != true);

    /// <summary>Abre el video con las pistas elegidas y vuelve al mismo punto.</summary>
    private async Task OpenTrackAsync()
    {
        if (_clip is not { } clip) return;
        var stop = _clipStop.Token;
        int track = Cut(clip).Track;
        string? file = clip.Path;
        try { if (track > 0 || (track == 0 && clip.Split)) file = await Task.Run(() => ClipFiles.ListenAsync(clip.Path, track, stop), stop); }
        catch (OperationCanceledException) { return; }
        if (file == null || stop.IsCancellationRequested || !IsVisible || Cut(clip).Track != track) return;
        Player.IsMuted = track < 0;
        Player.Volume = Math.Clamp(SldPlayer.Value, 0.0, 1.0);
        Player.SpeedRatio = 1.0;
        if (_file == file) return;
        bool again = _playing;
        _resume = TimeSpan.FromSeconds(Math.Max(Line.Playhead, Line.Start));
        _file = file;
        Player.Source = new Uri(file);
        // Reproducir y pausar enseguida deja a la vista el primer cuadro.
        Player.Play();
        if (!again) Player.Pause();
    }

    private void CloseVideo()
    {
        SetPlaying(false);
        if (_file == "") return;
        _file = "";
        Player.Stop();
        Player.Close();
        Player.Source = null;
    }

    private void SetPlaying(bool on)
    {
        _playing = on;
        BtnPlay.Content = on ? "Pausar" : "Reproducir";
        if (on) _play.Start(); else _play.Stop();
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (_resume is { } at) Player.Position = at;
        _resume = null;
        if (_clip is { } clip)
            Player.IsMuted = Cut(clip).Track < 0;
        Player.Volume = Math.Clamp(SldPlayer.Value, 0.0, 1.0);
        Player.SpeedRatio = 1.0;
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e) => Rewind();

    private void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        CloseVideo();
        TxtNote.Text = "Windows no pudo reproducir este video: " + e.ErrorException.Message;
        TxtNote.Visibility = Visibility.Visible;
    }

    private void FollowVideo()
    {
        if (Line.Dragging || _resume != null) return;
        double at = Player.Position.TotalSeconds;
        if (at >= Line.End) { Rewind(); return; }
        Line.Playhead = at;
    }

    private void Rewind()
    {
        Player.Pause();
        SetPlaying(false);
        Player.Position = TimeSpan.FromSeconds(Line.Start);
        Line.Playhead = Line.Start;
    }

    private void TogglePlay()
    {
        if (_file == "") return;
        if (_playing) { Player.Pause(); SetPlaying(false); return; }
        if (Line.Playhead < Line.Start || Line.Playhead >= Line.End - 0.05) { Player.Position = TimeSpan.FromSeconds(Line.Start); Line.Playhead = Line.Start; }
        Player.Play();
        SetPlaying(true);
    }

    private void OnPlayClick(object sender, RoutedEventArgs e) => TogglePlay();
    private void OnVideoClick(object sender, MouseButtonEventArgs e) { Focus(); TogglePlay(); }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is ComboBox or Slider or ListBoxItem && e.Key != Key.Space || _clip == null) return;
        if (e.Key == Key.Space && e.OriginalSource is not System.Windows.Controls.Primitives.ButtonBase) TogglePlay();
        else if (e.Key is Key.Left or Key.Right) SeekTo(Math.Clamp(Line.Playhead + (e.Key == Key.Left ? -1 : 1), Line.Start, Line.End));
        else return;
        e.Handled = true;
    }

    private void SeekTo(double seconds)
    {
        Line.Playhead = seconds;
        if (_file != "") Player.Position = TimeSpan.FromSeconds(seconds);
    }

    private void OnSeeked(object? sender, double seconds) => SeekTo(seconds);

    private void OnRangeChanged(object? sender, EventArgs e)
    {
        if (_clip is not { } clip) return;
        var cut = Cut(clip);
        TxtCut.Text = $"{(cut.Trimmed ? "Recorte" : "Clip")} de {cut.Length:0.0} s, unos {ClipFiles.Megas(ClipFiles.Estimate(cut, clip.Bytes))}";
        BtnSaveCut.IsEnabled = !_exporting && (cut.Trimmed || cut.Track != 0);
    }

    private void OnTrackClick(object sender, RoutedEventArgs e)
    {
        Line.SetOn(0, TglPc.IsChecked != true);
        Line.SetOn(1, TglVoice.IsChecked != true);
        OnRangeChanged(this, EventArgs.Empty);
        _ = OpenTrackAsync();
    }

    private void OnPlayerVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Player.Volume = e.NewValue;
        SaveSoon();
    }

    // ---------------------------------------------------------------- guardar y compartir

    private bool _exporting;

    private async Task ExportAsync(Button button, string working, Func<Task<string>> work)
    {
        if (_exporting) return;
        _exporting = true;
        object label = button.Content;
        BtnCopy.IsEnabled = BtnSaveCut.IsEnabled = BtnDelete.IsEnabled = false;
        button.Content = working;
        string done;
        try { done = await work(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException) { done = "No se pudo: " + ex.Message; }
        _exporting = false;
        button.Content = label;
        BtnCopy.IsEnabled = BtnDelete.IsEnabled = true;
        OnRangeChanged(this, EventArgs.Empty);
        TxtNote.Text = done;
        TxtNote.Visibility = Visibility.Visible;
    }

    private async void OnSaveCutClick(object sender, RoutedEventArgs e)
    {
        if (_clip is not { } clip) return;
        var cut = Cut(clip);
        await ExportAsync(BtnSaveCut, "Guardando…", async () =>
        {
            await Task.Run(() => ClipFiles.OverwriteAsync(cut, () => Dispatcher.InvokeAsync(CloseVideo).Task));
            if (_clip == clip) _clip = null;
            await RefreshListAsync(clip.Path);
            return $"Guardado: ahora dura {ClipFiles.Seconds(cut.Length)} y pesa {ClipFiles.Megas(new FileInfo(clip.Path).Length)}.";
        });
    }

    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_clip is not { } clip) return;
        var cut = Cut(clip);
        await ExportAsync(BtnCopy, "Preparando…", () => CopyAsync(cut));
    }

    /// <summary>Copia el clip entero, listo para pegar en Discord.</summary>
    public static Task<string> CopyAsync(ClipItem clip) => CopyAsync(new ClipCut(clip.Path, 0, clip.Seconds, clip.Seconds, clip.Split, true, true));

    private static async Task<string> CopyAsync(ClipCut cut)
    {
        string file = await Task.Run(() => ClipFiles.ForDiscordAsync(cut));
        for (int attempt = 0; ; attempt++)
        {
            try { Clipboard.SetFileDropList(new StringCollection { file }); break; }
            // Otro programa puede tener el portapapeles abierto por un instante.
            catch (System.Runtime.InteropServices.COMException) when (attempt < 4) { await Task.Delay(120); }
        }
        return $"Copiado, {ClipFiles.Megas(new FileInfo(file).Length)}. Pégalo en Discord con Ctrl+V.";
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_clip is not { } clip) return;
        if (BtnDelete.Content as string != "Sí, borrar")
        {
            BtnDelete.Content = "Sí, borrar";
            await Task.Delay(3000);
            if (!_exporting && _clip == clip) BtnDelete.Content = "Borrar";
            return;
        }
        CloseVideo();
        int at = LstClips.SelectedIndex;
        string next = at + 1 < Clips.Count ? Clips[at + 1].Path : at > 0 ? Clips[at - 1].Path : "";
        try
        {
            await Task.Run(() => Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(clip.Path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin));
            _clip = null;
            await RefreshListAsync(next);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            BtnDelete.Content = "Borrar";
            TxtNote.Text = "No se pudo borrar: " + ex.Message;
            TxtNote.Visibility = Visibility.Visible;
            OpenClip(clip);
        }
    }
}
