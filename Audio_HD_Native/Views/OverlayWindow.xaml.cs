using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Audio_HD.Controls;
using Audio_HD.Services;

namespace Audio_HD.Views;

/// <summary>
/// Ventana siempre encima, para usar sin salir del juego. Es una ventana normal: no toca el proceso del juego.
/// Cerrada no trabaja; abierta solo lee los medidores que ya existen.
/// </summary>
public partial class OverlayWindow : Window
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr window, int index, int value);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private const int HOTKEY_ID = 0xA172;
    private const uint MOD_ALT = 0x0001;
    private const uint VK_Z = 0x5A;
    private const int WM_HOTKEY = 0x0312;

    private readonly ClipsView _clips;
    private readonly AudioStudioView _mixer;
    private readonly SceneStudioView _studio;
    private readonly Action _readMeters;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<(ChannelStripView Strip, Slider Fader, StripMeterBar Meter, TextBlock Value, Action<double> Set)> _rows = [];
    private IntPtr _handle, _game;
    private bool _working, _leaving;
    private DateTime _noteUntil;

    public OverlayWindow(ClipsView clips, AudioStudioView mixer, SceneStudioView studio, Action readMeters)
    {
        (_clips, _mixer, _studio, _readMeters) = (clips, mixer, studio, readMeters);
        InitializeComponent();
        foreach (var (key, name, color) in ((string, string, string)[])[("game", "Juego", "ChGame"), ("mic", "Micrófono", "ChMic"), ("chat", "Chat", "ChChat"), ("music", "Música", "ChMusic")])
            AddRow(key, name, (Brush)FindResource(color));
        TglPin.IsChecked = clips.Settings.OverlayPinned;
        _timer.Tick += (_, _) => Follow();
        _clips.Changed += OnClipsChanged;
        _clips.ClipSavedToast += (_, _) => ClipToastWindow.ShowClipSaved($"Guardado · últimos {_clips.Seconds} s");
        IsVisibleChanged += (_, _) => { if (IsVisible) { ShowClips(); Follow(); _timer.Start(); } else _timer.Stop(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Leave(TglPin.IsChecked != true); } };
    }

    public event EventHandler<ClipItem>? ClipOpened;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        // Fuera de Alt+Tab (WS_EX_TOOLWINDOW) y siempre encima (WS_EX_TOPMOST).
        SetWindowLong(_handle, -20, GetWindowLong(_handle, -20) | 0x80 | 0x08);
        int square = 1;
        DwmSetWindowAttribute(_handle, 33, ref square, 4);
        // Tú la ves, pero no sale en los clips ni en lo que transmitas (WDA_EXCLUDEFROMCAPTURE).
        SetWindowDisplayAffinity(_handle, 0x11);
        SetWindowPos(_handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
        HwndSource.FromHwnd(_handle)?.AddHook(WndProc);
        RegisterHotKey(_handle, HOTKEY_ID, MOD_ALT, VK_Z);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            Dispatcher.BeginInvoke(Toggle);
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>El atajo la abre, le da el mouse si el juego lo tenía, o la cierra y vuelve al juego.</summary>
    public void Toggle()
    {
        if (IsVisible && IsActive) { Leave(true); return; }
        var front = GetForegroundWindow();
        if (front != _handle) _game = front;
        if (!IsVisible) { Show(); Place(); }
        SetWindowPos(_handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
        Activate();
        SetForegroundWindow(_handle);
    }

    private void Leave(bool hide)
    {
        _leaving = true;
        if (hide) Hide();
        if (_game != IntPtr.Zero) SetForegroundWindow(_game);
        _leaving = false;
    }

    private void Place()
    {
        UpdateLayout();
        var s = _clips.Settings;
        var work = SystemParameters.WorkArea;
        double left = s.OverlayLeft ?? work.Right - ActualWidth - 24, top = s.OverlayTop ?? work.Top + 24;
        // Si el monitor donde estaba ya no existe, vuelve a quedar a la vista.
        double x0 = SystemParameters.VirtualScreenLeft, y0 = SystemParameters.VirtualScreenTop;
        Left = Math.Clamp(left, x0, Math.Max(x0, x0 + SystemParameters.VirtualScreenWidth - ActualWidth));
        Top = Math.Clamp(top, y0, Math.Max(y0, y0 + SystemParameters.VirtualScreenHeight - ActualHeight));
    }

    private void AddRow(string key, string name, Brush color)
    {
        var strip = _mixer.Channel(key);
        var fader = new Slider { Maximum = 100, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        fader.Resources["ChannelBrush"] = color;
        System.Windows.Automation.AutomationProperties.SetName(fader, "Volumen de " + name);
        var meter = new StripMeterBar { Fill = color, Height = 4, Margin = new Thickness(0, 2, 10, 0) };
        var value = new TextBlock { FontSize = 12, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        value.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        var middle = new StackPanel { Children = { fader, meter } };
        var row = new Grid { Height = 36, Children = { label, middle, value } };
        foreach (double w in (double[])[78, 0, 58]) row.ColumnDefinitions.Add(new ColumnDefinition { Width = w > 0 ? new GridLength(w) : new GridLength(1, GridUnitType.Star) });
        middle.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(middle, 1);
        Grid.SetColumn(value, 2);
        Rows.Children.Add(row);
        bool setting = false;
        fader.ValueChanged += (_, e) => { if (!setting) _mixer.MoveFader(key, e.NewValue); };
        fader.MouseWheel += (_, e) => fader.Value += e.Delta > 0 ? 2 : -2;
        _rows.Add((strip, fader, meter, value, v => { setting = true; fader.Value = v; setting = false; }));
    }

    /// <summary>Copia el Mixer unas 30 veces por segundo, solo mientras está abierta.</summary>
    private void Follow()
    {
        _readMeters();
        foreach (var (strip, fader, meter, value, set) in _rows)
        {
            if (!fader.IsMouseCaptureWithin && Math.Abs(fader.Value - strip.Position) > 0.05) set(strip.Position);
            meter.Value = strip.MeterValue;
            string text = strip.IsMuted ? "Silencio" : strip.DbText;
            if (value.Text != text) value.Text = text;
            fader.IsEnabled = strip.DbText != "—";
        }
        bool muted = _mixer.Channel("mic").IsMuted;
        if (TglMic.IsChecked != muted) TglMic.IsChecked = muted;
        TglMic.Content = muted ? "Micro silenciado" : "Silenciar micro";
        if (TglRecord.IsChecked != _studio.Recording) TglRecord.IsChecked = _studio.Recording;
        TglRecord.Content = _studio.Recording ? "Detener" : "Grabar";
        bool active = _clips.Armed || _studio.Recording;
        RecDot.Fill = active ? (Brush)FindResource("StatusError") : new SolidColorBrush(Color.FromRgb(0x5F, 0x63, 0x68));
        RecDot.ToolTip = active ? "Activo (Clips o grabación encendidos)" : "Inactivo";
        if (_noteUntil < DateTime.UtcNow) ShowInfo();
    }

    private void ShowInfo()
    {
        string text = _studio.Recording ? _studio.StatusText : !_clips.Running ? "Clips no responde." : _clips.Armed ? "" : "Clips está apagado.";
        if (TxtInfo.Text == text) return;
        TxtInfo.Text = text;
        TxtInfo.Visibility = text != "" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Note(string text)
    {
        TxtInfo.Text = text;
        TxtInfo.Visibility = Visibility.Visible;
        _noteUntil = DateTime.UtcNow.AddSeconds(5);
    }

    private void ShowSavedToast()
    {
        bool wasVisible = IsVisible;
        Note("✓ Clip sacado");
        Opacity = 0.0;
        if (!wasVisible)
        {
            Show();
            Place();
            SetWindowPos(_handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
        }
        var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220));
        BeginAnimation(OpacityProperty, fadeIn);
        var hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        hideTimer.Tick += (_, _) =>
        {
            hideTimer.Stop();
            var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(350));
            fadeOut.Completed += (_, _) =>
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 1.0;
                if (!wasVisible && TglPin.IsChecked != true) Hide();
            };
            BeginAnimation(OpacityProperty, fadeOut);
        };
        hideTimer.Start();
    }

    // ---------------------------------------------------------------- clips

    private void OnClipsChanged(object? sender, EventArgs e) { if (IsVisible) ShowClips(); }

    private void ShowClips()
    {
        BtnSave.Content = _clips.Armed ? $"Guardar últimos {_clips.Seconds} s   Alt+F10" : "Encender Clips";
        BtnSave.IsEnabled = _clips.Running && !_working;
        var latest = _clips.Clips.Take(3).ToList();
        if (Recent.Tag is string shown && shown == string.Join("|", latest.Select(c => c.Path))) return;
        Recent.Tag = string.Join("|", latest.Select(c => c.Path));
        Recent.Children.Clear();
        foreach (var clip in latest) Recent.Children.Add(ClipRow(clip));
    }

    private Grid ClipRow(ClipItem clip)
    {
        var picture = new Image { Stretch = Stretch.UniformToFill, Width = 71, Height = 40 };
        if (clip.Thumb != null && File.Exists(clip.Thumb))
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 142;
            image.UriSource = new Uri(clip.Thumb);
            image.EndInit();
            picture.Source = image;
        }
        var detail = new TextBlock { Text = clip.Detail, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        var text = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = clip.Title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis }, detail } };
        var open = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = "Verlo y recortarlo en Audio HD", Children = { picture, text } };
        open.MouseLeftButtonUp += (_, _) => { _leaving = true; Hide(); _leaving = false; ClipOpened?.Invoke(this, clip); };
        var copy = new Button { Content = "Copiar", FontSize = 12, Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Listo para pegar en Discord" };
        copy.Click += async (_, _) =>
        {
            copy.IsEnabled = false;
            Note("Preparando el clip…");
            try { Note(await ClipsView.CopyAsync(clip)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException) { Note("No se pudo copiar: " + ex.Message); }
            copy.IsEnabled = true;
        };
        var row = new Grid { Margin = new Thickness(0, 6, 0, 0), Children = { open, copy } };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(copy, 1);
        return row;
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!_clips.Armed) { await _clips.SetArmedAsync(true); Note(_clips.Armed ? "Clips encendido. Ya está guardando lo que pasa." : "Clips no respondió."); return; }
        _working = true;
        Note("Guardando…");
        string error = await _clips.SaveNowAsync();
        _working = false;
        ShowClips();
        Note(error == "" ? "Clip guardado." : error);
    }

    // ---------------------------------------------------------------- botones

    private void OnMicClick(object sender, RoutedEventArgs e) => _mixer.SetMute("mic", TglMic.IsChecked == true);

    private async void OnRecordClick(object sender, RoutedEventArgs e)
    {
        TglRecord.IsEnabled = false;
        Note(_studio.Recording ? "Guardando la grabación…" : "Preparando la grabación…");
        string text = await _studio.ToggleRecordingAsync();
        TglRecord.IsEnabled = true;
        Note(text);
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        _clips.Settings.OverlayPinned = TglPin.IsChecked == true;
        _clips.SaveSettings();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Leave(true);

    private void OnHeaderDown(object sender, MouseButtonEventArgs e)
    {
        DragMove();
        (_clips.Settings.OverlayLeft, _clips.Settings.OverlayTop) = (Left, Top);
        _clips.SaveSettings();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_handle != IntPtr.Zero) UnregisterHotKey(_handle, HOTKEY_ID);
        _timer.Stop();
        _clips.Changed -= OnClipsChanged;
        base.OnClosed(e);
    }
}

/// <summary>Medidor horizontal fino, sin plantilla ni animaciones.</summary>
public sealed class StripMeterBar : FrameworkElement
{
    private double _value = -1;
    public Brush? Fill { get; set; }
    public double Value { get => _value; set { if (Math.Abs(_value - value) > 0.003) { _value = value; InvalidateVisual(); } } }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle((Brush)FindResource("BgDark"), null, new Rect(RenderSize));
        dc.DrawRectangle(_value > 0.97 ? (Brush)FindResource("StatusError") : Fill, null, new Rect(0, 0, Math.Clamp(_value, 0, 1) * ActualWidth, ActualHeight));
    }
}
