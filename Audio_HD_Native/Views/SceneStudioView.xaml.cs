using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Audio_HD.Core.Engine;
using Audio_HD.Models;
using Audio_HD.Services;
using IOPath = System.IO.Path;

namespace Audio_HD.Views;

/// <summary>Estudio: escenas, fuentes, vista previa editable y grabación. El video lo compone AudioHD.Studio.exe.</summary>
public partial class SceneStudioView : UserControl
{
    private const float CanvasW = 1920, CanvasH = 1080;
    private static readonly string[] Palette = { "#EDF0F2", "#121316", "#FF7A1A", "#DC3C3C", "#EBAF2D", "#41C86E", "#2F80ED", "#8B5CF6" };
    private static readonly (string Name, int W, int H, int Fps, int Kbps)[] Qualities =
    {
        ("1080p a 60 fps", 1920, 1080, 60, 12000),
        ("1080p a 30 fps", 1920, 1080, 30, 8000),
        ("720p a 60 fps", 1280, 720, 60, 7000),
        ("720p a 30 fps", 1280, 720, 30, 4500),
        ("1440p a 60 fps", 2560, 1440, 60, 24000)
    };
    private static readonly (string Name, string Kind)[] Transitions =
    {
        ("Fundido", "fade"), ("Deslizar", "slide"), ("A negro", "black"), ("Corte", "cut")
    };

    private StudioScenesFile _file = new();
    private StudioScene _scene = new();
    private StudioLayer? _layer;
    private bool _sync;
    private bool _loaded;
    private Controls.LevelFeed? _levels;

    /// <summary>Se pueden sustituir en pruebas para no tocar las escenas ni el proceso de la app.</summary>
    public string ScenesPath { get; set; } = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioHD", "studio_scenes.json");
    public string RecordingsFolder { get; set; } = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "AudioHD_Estudio");
    public StudioClient Client { get; set; } = new();

    public SceneStudioView()
    {
        InitializeComponent();
        foreach (var q in Qualities) CmbQuality.Items.Add(q.Name);
        foreach (var t in Transitions)
        {
            var option = new RadioButton { Content = t.Name, Tag = t.Kind, GroupName = "StudioTransition", Margin = new Thickness(0, 0, 0, 4) };
            option.SetResourceReference(StyleProperty, "SegmentedButton");
            option.Checked += OnTransitionChanged;
            TransitionPanel.Children.Add(option);
        }
        foreach (string hex in Palette)
        {
            var swatch = new Button
            {
                Style = (Style)Resources["FlatButton"],
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
                Width = 22, Height = 22, FontSize = 1, Padding = new Thickness(0), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 5, 5), ToolTip = hex, Tag = hex
            };
            swatch.SetResourceReference(BorderBrushProperty, "BorderLight");
            swatch.Click += (_, _) => { SetColor(hex); Commit(); };
            Swatches.Children.Add(swatch);
        }
    }

    /// <summary>Llamar cada vez que se abre la pestaña.</summary>
    public void Activate(IEnumerable? gameDevices, int gameIndex, IEnumerable? micDevices, int micIndex)
    {
        if (CmbGameAudio.ItemsSource == null && gameDevices != null)
        {
            CmbGameAudio.ItemsSource = gameDevices;
            CmbGameAudio.SelectedIndex = gameIndex;
        }
        if (CmbMicAudio.ItemsSource == null && micDevices != null)
        {
            CmbMicAudio.ItemsSource = micDevices;
            CmbMicAudio.SelectedIndex = micIndex;
        }
        if (!_loaded)
        {
            _loaded = true;
            LoadScenes();
            StartPreviewTimers();
            LoadUi();
            _levels = new Controls.LevelFeed(PanelAudio, (CmbGameAudio, SldGame, MeterGame), (CmbMicAudio, SldMic, MeterMic));
        }
        _ = UpdatePreviewStateAsync();
    }

    private bool _closing;

    public void Shutdown()
    {
        if (_loaded && !_closing)
        {
            SaveUi();
            _closing = true;
            foreach (var w in _floating.Values.ToList()) w.Close();
            _chatTimer?.Stop();
            _chat.Stop();
        }
        _watchTimer?.Stop();
        _levels?.Stop();
        CompositionTarget.Rendering -= OnRendering;
        _statusTimer?.Stop();
        Client.Shutdown();
    }

    // ---------- Escenas ----------

    private void LoadScenes()
    {
        try
        {
            if (File.Exists(ScenesPath) && JsonSerializer.Deserialize<StudioScenesFile>(File.ReadAllText(ScenesPath)) is { } f) _file = f;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // No perder un archivo que no se pudo leer: se aparta antes de empezar de cero.
            try { File.Copy(ScenesPath, ScenesPath + ".bak", true); } catch { }
        }
        if (_file.scenes.Count == 0) _file.scenes.Add(new StudioScene { name = "Escena 1" });
        foreach (var s in _file.scenes) s.layers = s.layers.OrderBy(l => l.z).ToList();
        _file.active_scene = Air.name;
        _scene = _file.scenes.Find(s => s.name == _file.preview_scene) ?? Air;
        _file.preview_scene = _scene.name;

        _sync = true;
        CmbQuality.SelectedIndex = Math.Clamp(_file.quality, 0, Qualities.Length - 1);
        var chosen = TransitionPanel.Children.OfType<RadioButton>().ToList();
        (chosen.Find(r => (string)r.Tag == _file.transition) ?? chosen[0]).IsChecked = true;
        SldDuration.Value = Math.Clamp(_file.transition_ms, 100, 1500);
        SldGame.Value = Math.Clamp(_file.game_volume * 100, 0, 150);
        SldMic.Value = Math.Clamp(_file.mic_volume * 100, 0, 150);
        _sync = false;
        ShowValues();
        RefreshScenes();
    }

    /// <summary>Guarda en disco y aplica el cambio a la vista previa y a la grabación en curso.</summary>
    private void Commit()
    {
        if (!_loaded) return;
        for (int i = 0; i < _scene.layers.Count; i++) _scene.layers[i].z = i;
        try
        {
            Directory.CreateDirectory(IOPath.GetDirectoryName(ScenesPath)!);
            string tmp = ScenesPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_file, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, ScenesPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"No se pudieron guardar las escenas: {ex.Message}", _recording);
        }
        Push();
    }

    private bool _pushBusy, _pushAgain;

    /// <summary>Envía las escenas a Studio. Si hay un envío en curso, solo se manda después la última versión.</summary>
    private async void Push()
    {
        _pushAgain = true;
        if (_pushBusy) return;
        _pushBusy = true;
        try
        {
            while (_pushAgain && Client.IsRunning)
            {
                _pushAgain = false;
                var file = JsonSerializer.SerializeToElement(_file);
                await Task.Run(() => Client.Send(new { cmd = "set_scenes", file }));
            }
        }
        finally { _pushBusy = false; }
    }

    // ---------- Fuentes ----------

    private void RefreshLayers(StudioLayer? select)
    {
        _sync = true;
        LstLayers.ItemsSource = null;
        LstLayers.ItemsSource = Enumerable.Reverse(_scene.layers).ToList();
        LstLayers.SelectedItem = select;
        _sync = false;
        EmptyHint.Visibility = _scene.layers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectLayer(select);
    }

    private void SelectLayer(StudioLayer? layer)
    {
        _layer = layer;
        _sync = true;
        if (LstLayers.SelectedItem != layer) LstLayers.SelectedItem = layer;
        bool any = layer != null;
        Inspector.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        ColInspector.Width = any ? new GridLength(1.25, GridUnitType.Star) : new GridLength(0);
        if (layer != null)
        {
            TglLock.IsChecked = layer.locked;
            TxtLayerName.Text = layer.Title;
            PanelName.Visibility = layer.kind == "text" ? Visibility.Collapsed : Visibility.Visible;
            PanelText.Visibility = layer.kind == "text" ? Visibility.Visible : Visibility.Collapsed;
            PanelColor.Visibility = layer.kind is "text" or "color" ? Visibility.Visible : Visibility.Collapsed;
            TxtLayerText.Text = layer.kind == "text" ? layer.source : "";
            ChkTextBg.IsChecked = layer.bg;
            TxtColor.Text = layer.kind == "color" ? layer.source : layer.color;
            BtnChangeSource.Visibility = layer.kind is "window" or "image" or "monitor" ? Visibility.Visible : Visibility.Collapsed;
            BtnChangeSource.Content = layer.kind switch { "window" => "Otra ventana", "image" => "Otra imagen", _ => "Otra pantalla" };
            SldOpacity.Value = layer.opacity * 100;
            TxtOpacity.Text = $"Opacidad {layer.opacity * 100:0} %";
        }
        _sync = false;
        ShowBounds();
    }

    private void OnLayerSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_sync) SelectLayer(LstLayers.SelectedItem as StudioLayer);
    }

    private void AddLayer(StudioLayer layer)
    {
        _scene.layers.Add(layer);
        Commit();
        RefreshLayers(layer);
    }

    private void OnEyeClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not StudioLayer l) return;
        l.visible = !l.visible;
        l.Changed();
        Commit();
        ShowBounds();
    }

    private void OnLockClick(object sender, RoutedEventArgs e)
    {
        if (_layer is not { } l) return;
        l.locked = TglLock.IsChecked == true;
        l.Changed();
        Commit();
        ShowBounds();
    }

    private void MoveLayer(int step)
    {
        if (_layer is not { } l) return;
        int i = _scene.layers.IndexOf(l), j = i + step;
        if (j < 0 || j >= _scene.layers.Count) return;
        (_scene.layers[i], _scene.layers[j]) = (_scene.layers[j], _scene.layers[i]);
        Commit();
        RefreshLayers(l);
    }

    private void OnLayerUpClick(object sender, RoutedEventArgs e) => MoveLayer(1);
    private void OnLayerDownClick(object sender, RoutedEventArgs e) => MoveLayer(-1);

    private void OnDuplicateLayerClick(object sender, RoutedEventArgs e)
    {
        if (_layer == null) return;
        var copy = JsonSerializer.Deserialize<StudioLayer>(JsonSerializer.Serialize(_layer))!;
        copy.id = Guid.NewGuid().ToString("N")[..8];
        copy.locked = false;
        copy.x += 40;
        copy.y += 40;
        AddLayer(copy);
    }

    private void OnDeleteLayerClick(object sender, RoutedEventArgs e) => DeleteLayer();

    private void DeleteLayer()
    {
        if (_layer == null) return;
        _scene.layers.Remove(_layer);
        Commit();
        RefreshLayers(null);
    }

    private void OnLayerListKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete) return;
        DeleteLayer();
        e.Handled = true;
    }

    // ---------- Menú de fuentes ----------

    private StudioLayer? _replacing;
    private Action? _popupRefresh;

    private void OpenPopup(UIElement target, string title, Action fill, bool refreshable)
    {
        TxtPopupTitle.Text = title;
        BtnPopupRefresh.Visibility = refreshable ? Visibility.Visible : Visibility.Collapsed;
        _popupRefresh = fill;
        fill();
        AddPopup.PlacementTarget = target;
        AddPopup.IsOpen = true;
    }

    private void OnPopupRefreshClick(object sender, RoutedEventArgs e) => _popupRefresh?.Invoke();

    private void AddPopupItem(string title, string detail, Action action)
    {
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("TextDark") });
        text.Children.Add(new TextBlock { Text = detail, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("TextMuted") });
        var button = new Button { Style = (Style)Resources["FlatButton"], Content = text, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 7, 8, 7) };
        System.Windows.Automation.AutomationProperties.SetName(button, title);
        button.Click += (_, _) => action();
        PopupItems.Children.Add(button);
    }

    private void OnAddSourceClick(object sender, RoutedEventArgs e)
    {
        _replacing = null;
        OpenPopup((UIElement)sender, "Añadir fuente", () =>
        {
            PopupItems.Children.Clear();
            AddPopupItem("Pantalla", "Todo lo que se ve en un monitor", ChooseMonitor);
            AddPopupItem("Ventana", "Un juego o programa concreto", ChooseWindow);
            AddPopupItem("Texto", "Un título, tu nombre o un aviso", () => { AddPopup.IsOpen = false; AddText("Tu texto"); FocusText(); });
            AddPopupItem("Imagen", "Un logo, marco o fondo desde un archivo", ChooseImage);
            AddPopupItem("Color", "Un fondo o recuadro liso", () =>
            {
                AddPopup.IsOpen = false;
                AddLayer(new StudioLayer { kind = "color", source = "#2F80ED" });
            });
        }, false);
    }

    private void OnChangeSourceClick(object sender, RoutedEventArgs e)
    {
        _replacing = _layer;
        if (_layer?.kind == "image")
        {
            ChooseImage();
            return;
        }
        bool window = _layer?.kind == "window";
        OpenPopup(BtnChangeSource, window ? "Elegir ventana" : "Elegir pantalla", window ? FillWindows : FillMonitors, true);
    }

    private void ChooseWindow()
    {
        TxtPopupTitle.Text = "Elegir ventana";
        BtnPopupRefresh.Visibility = Visibility.Visible;
        _popupRefresh = FillWindows;
        FillWindows();
    }

    private void ChooseMonitor()
    {
        if (System.Windows.Forms.Screen.AllScreens.Length <= 1)
        {
            UseSource("monitor", "0", (int)CanvasW, (int)CanvasH);
            return;
        }
        TxtPopupTitle.Text = "Elegir pantalla";
        BtnPopupRefresh.Visibility = Visibility.Visible;
        _popupRefresh = FillMonitors;
        FillMonitors();
    }

    private void FillWindows()
    {
        PopupItems.Children.Clear();
        var windows = WindowCatalog.List();
        foreach (var w in windows)
            AddPopupItem(w.Title, $"{w.Program}, {w.Width}×{w.Height}", () => UseSource("window", w.Source, w.Width, w.Height));
        if (windows.Count == 0)
            PopupItems.Children.Add(new TextBlock { Text = "No hay ventanas abiertas. Las minimizadas no aparecen: ábrelas y actualiza la lista.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), Foreground = (Brush)FindResource("TextMuted") });
    }

    private void FillMonitors()
    {
        PopupItems.Children.Clear();
        // El mismo orden que usa Studio: primero la principal y luego de izquierda a derecha.
        var screens = System.Windows.Forms.Screen.AllScreens.OrderBy(s => !s.Primary).ThenBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top).ToList();
        for (int i = 0; i < screens.Count; i++)
        {
            var b = screens[i].Bounds;
            string source = i.ToString(CultureInfo.InvariantCulture);
            AddPopupItem(i == 0 ? "Pantalla principal" : $"Pantalla {i + 1}", $"{b.Width}×{b.Height}", () => UseSource("monitor", source, b.Width, b.Height));
        }
    }

    private void ChooseImage()
    {
        AddPopup.IsOpen = false;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Elegir imagen", Filter = "Imágenes|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|Todos los archivos|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) AddImage(dialog.FileName);
    }

    private void AddImage(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            UseSource("image", path, frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception ex)
        {
            SetStatus($"No se pudo abrir la imagen: {ex.Message}", _recording);
        }
    }

    /// <summary>Añade la fuente elegida, o la cambia en la capa que se está editando.</summary>
    private void UseSource(string kind, string source, int width, int height)
    {
        AddPopup.IsOpen = false;
        float w = Math.Max(1, width), h = Math.Max(1, height);
        // Pantallas y ventanas llenan el video; las imágenes conservan su tamaño si caben.
        float k = Math.Min(CanvasW / w, CanvasH / h);
        if (kind == "image") k = Math.Min(k, 1);
        if (_replacing is { } old && _scene.layers.Contains(old))
        {
            float fit = Math.Min(old.w / w, old.h / h);
            (float cx, float cy) = (old.x + old.w / 2, old.y + old.h / 2);
            old.source = source;
            (old.w, old.h) = (w * fit, h * fit);
            (old.x, old.y) = (cx - old.w / 2, cy - old.h / 2);
            _replacing = null;
            old.Changed();
            Commit();
            SelectLayer(old);
            return;
        }
        AddLayer(new StudioLayer { kind = kind, source = source, w = w * k, h = h * k, x = (CanvasW - w * k) / 2, y = (CanvasH - h * k) / 2 });
    }

    private void AddText(string text)
    {
        var layer = new StudioLayer { kind = "text", source = text, h = 96, bg = false };
        layer.w = TextWidth(text, layer.h);
        (layer.x, layer.y) = ((CanvasW - layer.w) / 2, CanvasH - layer.h - 80);
        AddLayer(layer);
    }

    private void FocusText() => Dispatcher.BeginInvoke(() =>
    {
        TxtLayerText.Focus();
        TxtLayerText.SelectAll();
    }, DispatcherPriority.Input);

    /// <summary>Ancho de la caja de un texto con la misma letra y proporción que dibuja Studio.</summary>
    private static float TextWidth(string text, float height)
    {
        var face = new Typeface(new FontFamily("Segoe UI Variable, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, height * 0.68, Brushes.White, 1.0);
        return (float)Math.Clamp(ft.WidthIncludingTrailingWhitespace * 1.04 + height * 0.5, height * 0.5, 8000);
    }

    // ---------- Propiedades ----------

    private void OnLayerNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_sync || _layer == null) return;
        _layer.name = TxtLayerName.Text.Trim();
        _layer.Changed();
    }

    private void OnLayerTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_sync || _layer is not { kind: "text" } l) return;
        float center = l.x + l.w / 2;
        l.source = TxtLayerText.Text;
        l.w = TextWidth(l.source, l.h);
        l.x = center - l.w / 2;
        if (l.name == "")
        {
            _sync = true;
            TxtLayerName.Text = l.Title;
            _sync = false;
        }
        l.Changed();
        Push();
        ShowBounds();
    }

    private void OnTextBgClick(object sender, RoutedEventArgs e)
    {
        if (_layer == null) return;
        _layer.bg = ChkTextBg.IsChecked == true;
        Commit();
    }

    private void SetColor(string hex)
    {
        if (_layer == null) return;
        if (_layer.kind == "color") _layer.source = hex;
        else _layer.color = hex;
        _sync = true;
        TxtColor.Text = hex;
        if (_layer.name == "") TxtLayerName.Text = _layer.Title;
        _sync = false;
        _layer.Changed();
    }

    private void OnColorTyped(object sender, TextChangedEventArgs e)
    {
        string hex = TxtColor.Text.Trim();
        if (_sync || _layer == null || !System.Text.RegularExpressions.Regex.IsMatch(hex, "^#[0-9A-Fa-f]{6}$")) return;
        if (_layer.kind == "color") _layer.source = hex;
        else _layer.color = hex;
        _layer.Changed();
        Push();
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _layer == null) return;
        _layer.opacity = (float)(e.NewValue / 100);
        TxtOpacity.Text = $"Opacidad {e.NewValue:0} %";
        Push();
        SaveSoon();
    }

    private void OnFieldCommitted(object sender, KeyboardFocusChangedEventArgs e) => Commit();

    private DispatcherTimer? _saveTimer;

    /// <summary>Guarda cuando se deja de mover un control, no en cada paso.</summary>
    private void SaveSoon()
    {
        if (_saveTimer == null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _saveTimer.Tick += (_, _) => { _saveTimer!.Stop(); Commit(); };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void OnBoundsKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyBounds();
    }

    private void OnBoundsCommitted(object sender, KeyboardFocusChangedEventArgs e) => ApplyBounds();

    private void ApplyBounds()
    {
        if (_layer is not { } l) return;
        static float Read(TextBox t, float old) => float.TryParse(t.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out float v) && float.IsFinite(v) ? Math.Clamp(v, -8000, 8000) : old;
        l.x = Read(TxtX, l.x);
        l.y = Read(TxtY, l.y);
        l.w = Math.Max(16, Read(TxtW, l.w));
        l.h = Math.Max(16, Read(TxtH, l.h));
        Commit();
        ShowBounds();
    }

    private void OnFillClick(object sender, RoutedEventArgs e)
    {
        if (_layer is not { } l) return;
        if (l.kind == "color") (l.w, l.h) = (CanvasW, CanvasH);
        else
        {
            float k = Math.Min(CanvasW / l.w, CanvasH / l.h);
            (l.w, l.h) = (l.w * k, l.h * k);
        }
        OnCenterClick(sender, e);
    }

    private void OnCenterClick(object sender, RoutedEventArgs e)
    {
        if (_layer is not { } l) return;
        (l.x, l.y) = ((CanvasW - l.w) / 2, (CanvasH - l.h) / 2);
        Commit();
        ShowBounds();
    }

    // ---------- Edición con el ratón ----------

    private enum Drag { None, Move, Resize }
    private Drag _drag;
    private Point _grab;
    private int _corner;
    private Rect _start;
    private bool _moved;

    /// <summary>Unidades del lienzo por píxel de pantalla: mantiene los tiradores del mismo tamaño.</summary>
    private double Unit => PreviewBox.ActualWidth > 1 ? CanvasW / PreviewBox.ActualWidth : 2;

    private void OnPreviewSizeChanged(object sender, SizeChangedEventArgs e) => ShowBounds();

    private static Point[] Corners(StudioLayer l) => new Point[] { new(l.x, l.y), new(l.x + l.w, l.y), new(l.x + l.w, l.y + l.h), new(l.x, l.y + l.h) };

    private void ShowBounds()
    {
        var handles = new[] { H0, H1, H2, H3 };
        bool show = _layer is { visible: true };
        SelBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        foreach (var h in handles) h.Visibility = show && !_layer!.locked ? Visibility.Visible : Visibility.Collapsed;
        if (_layer is not { } l) return;
        double u = Unit, size = 11 * u;
        SelBox.StrokeThickness = 2 * u;
        SelBox.Width = l.w;
        SelBox.Height = l.h;
        Canvas.SetLeft(SelBox, l.x);
        Canvas.SetTop(SelBox, l.y);
        var corners = Corners(l);
        for (int i = 0; i < 4; i++)
        {
            handles[i].Width = handles[i].Height = size;
            handles[i].StrokeThickness = 1.5 * u;
            // Dentro del lienzo, para poder agarrarlos aunque la fuente lo ocupe todo.
            Canvas.SetLeft(handles[i], Math.Clamp(corners[i].X - size / 2, 0, CanvasW - size));
            Canvas.SetTop(handles[i], Math.Clamp(corners[i].Y - size / 2, 0, CanvasH - size));
        }
        TxtX.Text = l.x.ToString("0");
        TxtY.Text = l.y.ToString("0");
        TxtW.Text = l.w.ToString("0");
        TxtH.Text = l.h.ToString("0");
    }

    private int HitHandle(Point p)
    {
        if (_layer is not { visible: true, locked: false } l) return -1;
        double reach = 12 * Unit;
        var corners = Corners(l);
        for (int i = 0; i < 4; i++)
            if (Math.Abs(p.X - Math.Clamp(corners[i].X, 0, CanvasW)) <= reach && Math.Abs(p.Y - Math.Clamp(corners[i].Y, 0, CanvasH)) <= reach) return i;
        return -1;
    }

    private void BeginDrag(Point p)
    {
        _corner = HitHandle(p);
        if (_corner >= 0) _drag = Drag.Resize;
        else
        {
            var hit = _scene.layers.LastOrDefault(l => l.visible && !l.locked && p.X >= l.x && p.X <= l.x + l.w && p.Y >= l.y && p.Y <= l.y + l.h);
            if (hit != _layer) SelectLayer(hit);
            _drag = hit == null ? Drag.None : Drag.Move;
        }
        if (_layer != null) _start = new Rect(_layer.x, _layer.y, _layer.w, _layer.h);
        _grab = p;
        _moved = false;
    }

    private void DragTo(Point p, bool free)
    {
        if (_drag == Drag.None || _layer is not { } l) return;
        double dx = p.X - _grab.X, dy = p.Y - _grab.Y;
        if (!_moved && Math.Abs(dx) < 3 * Unit && Math.Abs(dy) < 3 * Unit) return;
        _moved = true;
        double snap = free ? 0 : 8 * Unit;
        if (_drag == Drag.Move)
        {
            l.x = (float)Snap(_start.X + dx, l.w, CanvasW, snap, out double gx);
            l.y = (float)Snap(_start.Y + dy, l.h, CanvasH, snap, out double gy);
            ShowGuides(gx, gy);
        }
        else
        {
            bool left = _corner is 0 or 3, top = _corner is 0 or 1;
            double ax = left ? _start.Right : _start.Left, ay = top ? _start.Bottom : _start.Top;
            double px = (left ? _start.Left : _start.Right) + dx, py = (top ? _start.Top : _start.Bottom) + dy;
            if (Math.Abs(px) < snap) px = 0;
            if (Math.Abs(px - CanvasW) < snap) px = CanvasW;
            if (Math.Abs(py) < snap) py = 0;
            if (Math.Abs(py - CanvasH) < snap) py = CanvasH;
            double w = Math.Max(24, left ? ax - px : px - ax), h = Math.Max(24, top ? ay - py : py - ay);
            // Solo los colores cambian de proporción: lo demás se deformaría o dejaría huecos.
            if (l.kind != "color")
            {
                double k = Math.Max(w / _start.Width, h / _start.Height);
                (w, h) = (_start.Width * k, _start.Height * k);
            }
            (l.w, l.h) = ((float)w, (float)h);
            (l.x, l.y) = ((float)(left ? ax - w : ax), (float)(top ? ay - h : ay));
        }
        ShowBounds();
        Push();
    }

    private void EndDrag()
    {
        bool save = _drag != Drag.None && _moved;
        _drag = Drag.None;
        ShowGuides(double.NaN, double.NaN);
        if (save) Commit();
    }

    /// <summary>Atrae la posición a los bordes y al centro. <paramref name="guide"/> es la línea que se muestra.</summary>
    private static double Snap(double pos, double size, double total, double reach, out double guide)
    {
        (double At, double Line)[] targets = { (0, 0), ((total - size) / 2, total / 2), (total - size, total) };
        foreach (var (at, line) in targets)
            if (Math.Abs(pos - at) < reach)
            {
                guide = line;
                return at;
            }
        guide = double.NaN;
        return pos;
    }

    private void ShowGuides(double x, double y)
    {
        GuideX.Visibility = double.IsNaN(x) ? Visibility.Collapsed : Visibility.Visible;
        GuideY.Visibility = double.IsNaN(y) ? Visibility.Collapsed : Visibility.Visible;
        GuideX.StrokeThickness = GuideY.StrokeThickness = 1.5 * Unit;
        if (!double.IsNaN(x)) GuideX.X1 = GuideX.X2 = x;
        if (!double.IsNaN(y)) GuideY.Y1 = GuideY.Y2 = y;
    }

    private void OnEditorDown(object sender, MouseButtonEventArgs e)
    {
        Editor.Focus();
        BeginDrag(e.GetPosition(Editor));
        if (_drag != Drag.None) Editor.CaptureMouse();
        if (e.ClickCount == 2 && _layer?.kind == "text") FocusText();
    }

    private void OnEditorMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Editor);
        if (_drag == Drag.None)
        {
            int c = HitHandle(p);
            Editor.Cursor = c is 0 or 2 ? Cursors.SizeNWSE : c is 1 or 3 ? Cursors.SizeNESW
                : _scene.layers.Any(l => l.visible && !l.locked && p.X >= l.x && p.X <= l.x + l.w && p.Y >= l.y && p.Y <= l.y + l.h) ? Cursors.SizeAll : Cursors.Arrow;
            return;
        }
        DragTo(p, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    private void OnEditorUp(object sender, MouseButtonEventArgs e)
    {
        if (Editor.IsMouseCaptured) Editor.ReleaseMouseCapture();
        else EndDrag();
    }

    private void OnEditorLost(object sender, MouseEventArgs e) => EndDrag();

    private void OnEditorKey(object sender, KeyEventArgs e)
    {
        if (_layer is not { } l) return;
        if (e.Key == Key.Delete)
        {
            DeleteLayer();
            e.Handled = true;
            return;
        }
        float step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 20 : 2;
        (float dx, float dy) = e.Key switch { Key.Left => (-step, 0f), Key.Right => (step, 0f), Key.Up => (0f, -step), Key.Down => (0f, step), _ => (0f, 0f) };
        if ((dx, dy) == (0f, 0f)) return;
        e.Handled = true;
        if (l.locked) return;
        l.x += dx;
        l.y += dy;
        ShowBounds();
        Push();
        SaveSoon();
    }

    // ---------- Transición y audio ----------

    private void ShowValues()
    {
        PanelDuration.IsEnabled = _file.transition != "cut";
        PanelDuration.Opacity = PanelDuration.IsEnabled ? 1 : 0.4;
        TxtDuration.Text = $"Tarda {_file.transition_ms / 1000.0:0.00} s";
        TxtGameVolume.Text = $"{_file.game_volume * 100:0} %";
        TxtMicVolume.Text = $"{_file.mic_volume * 100:0} %";
    }

    private void OnTransitionChanged(object sender, RoutedEventArgs e)
    {
        if (_sync || !_loaded) return;
        _file.transition = (string)((RadioButton)sender).Tag;
        ShowValues();
        Commit();
    }

    private void OnDurationChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || !_loaded) return;
        _file.transition_ms = (int)e.NewValue;
        ShowValues();
        SaveSoon();
    }

    private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_sync || !_loaded || CmbQuality.SelectedIndex < 0) return;
        _file.quality = CmbQuality.SelectedIndex;
        Commit();
    }

    private bool _volumeBusy, _volumeAgain;

    private async void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || !_loaded) return;
        _file.game_volume = SldGame.Value / 100;
        _file.mic_volume = SldMic.Value / 100;
        ShowValues();
        SaveSoon();
        _volumeAgain = true;
        if (_volumeBusy) return;
        _volumeBusy = true;
        try
        {
            while (_volumeAgain && (_recording || _streaming))
            {
                _volumeAgain = false;
                var (game, mic) = (_file.game_volume, _file.mic_volume);
                await Task.Run(() => Client.Send(new { cmd = "set_volumes", game_volume = game, mic_volume = mic }));
            }
        }
        finally { _volumeBusy = false; }
    }

    private void OnVolumeCommitted(object sender, MouseButtonEventArgs e) => SaveSoon();

    // ---------- Vista previa ----------

    private DispatcherTimer? _watchTimer;
    private readonly SharedPicture _air = new(), _prepare = new();
    /// <summary>Qué imágenes se han pedido a Studio.</summary>
    private (bool Air, bool Prepare) _wanted;
    private bool _previewBusy;

    private void StartPreviewTimers()
    {
        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _watchTimer.Tick += async (_, _) =>
        {
            UpdateThumbs();
            await UpdatePreviewStateAsync();
        };
        _watchTimer.Start();
    }

    private static bool Shown(FrameworkElement panel) => panel.IsVisible && Window.GetWindow(panel) is { WindowState: not WindowState.Minimized } window
        && !WindowCatalog.IsCoveredByForeground(new WindowInteropHelper(window).Handle);

    /// <summary>Pide solo las imágenes que se ven, y las recupera si Studio deja de responder.</summary>
    private async Task UpdatePreviewStateAsync()
    {
        if (_previewBusy) return;
        bool prepareShown = Shown(PanelPrepare);
        // Si se prepara la misma escena que está al aire, una sola imagen sirve para los dos monitores.
        (bool Air, bool Prepare) want = (Shown(PanelAir) || (prepareShown && PreparingAir), prepareShown && !PreparingAir);
        bool any = want.Air || want.Prepare;
        bool Late(SharedPicture p) => (DateTime.UtcNow - p.LastFrame).TotalSeconds > 4;
        bool stalled = want == _wanted && ((want.Air && Late(_air)) || (want.Prepare && Late(_prepare)));
        if (want == _wanted && !stalled) return;
        _previewBusy = true;
        try
        {
            var file = JsonSerializer.SerializeToElement(_file);
            string? resp = await Task.Run(() =>
            {
                if (any ? !Client.EnsureStarted() : !Client.IsRunning) return null;
                // Por si Studio acaba de arrancar o se reinició tras un fallo.
                if (any) Client.Send(new { cmd = "set_scenes", file });
                return Client.Send(new { cmd = "preview", on = want.Air, prepare = want.Prepare });
            });
            bool ok = StudioClient.IsOk(resp, out var error);
            if (any && ok)
            {
                using var doc = JsonDocument.Parse(resp!);
                error = doc.RootElement.GetProperty("error").GetString() ?? "";
            }
            if (any && (stalled || !ok)) ShowHint(error == "" ? "Imagen no disponible" : $"Imagen no disponible: {error}");
            if (want.Air && (!_wanted.Air || stalled)) _air.Restart();
            if (want.Prepare && (!_wanted.Prepare || stalled)) _prepare.Restart();
            _wanted = want;
            // Al ritmo del monitor: un temporizador de 16 ms no coincide con él y se ve a tirones.
            CompositionTarget.Rendering -= OnRendering;
            if (any) CompositionTarget.Rendering += OnRendering;
        }
        finally { _previewBusy = false; }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        bool fresh = _wanted.Air && _air.Read(Client.PreviewMapName);
        fresh |= _wanted.Prepare && _prepare.Read(Client.PrepareMapName);
        if (_air.Ready && ImgAir.Source != _air.Bitmap) ImgAir.Source = _air.Bitmap;
        var shown = PreparingAir ? _air : _prepare;
        var picture = shown.Ready ? shown.Bitmap : null;
        if (ImgPrepare.Source != picture) ImgPrepare.Source = picture;
        if (fresh && shown.Ready) ShowHint("");
    }

    private void ShowHint(string text)
    {
        var vis = text == "" ? Visibility.Collapsed : Visibility.Visible;
        if (HintBox.Visibility != vis) HintBox.Visibility = vis;
        if (text != "") TxtHint.Text = text;
    }

    // ---------- Grabación ----------

    private DispatcherTimer? _statusTimer;
    private bool _recording;

    public bool Recording => _recording;
    public string StatusText => TxtStatus.Text;
    /// <summary>Carga escenas y dispositivos si aún no se abrió esta pantalla.</summary>
    public Action? BeforeRecording { get; set; }

    /// <summary>Empieza o termina la grabación desde fuera de esta pantalla. Devuelve qué pasó.</summary>
    public async Task<string> ToggleRecordingAsync()
    {
        if (!BtnRecord.IsEnabled) return TxtStatus.Text;
        BeforeRecording?.Invoke();
        BtnRecord.IsEnabled = false;
        try
        {
            if (_recording) await StopRecordingAsync();
            else await StartRecordingAsync();
        }
        finally { BtnRecord.IsEnabled = true; }
        return TxtStatus.Text;
    }

    private async void OnRecordClick(object sender, RoutedEventArgs e)
    {
        BtnRecord.IsEnabled = false;
        try
        {
            if (_recording) await StopRecordingAsync();
            else await StartRecordingAsync();
        }
        finally { BtnRecord.IsEnabled = true; }
    }

    private async Task StartRecordingAsync()
    {
        var q = Qualities[Math.Clamp(_file.quality, 0, Qualities.Length - 1)];
        if (!Air.layers.Any(l => l.visible))
        {
            SetStatus($"No hay nada al aire: «{Air.name}» está vacía. Añade tu juego o saca al aire otra escena.", false);
            return;
        }
        SetStatus("Preparando la grabación…", false);
        var command = new
        {
            cmd = "start_recording",
            path = IOPath.Combine(RecordingsFolder, $"Estudio {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mp4"),
            width = q.W,
            height = q.H,
            fps = q.Fps,
            bitrate_kbps = q.Kbps,
            game_audio_device = DeviceName(CmbGameAudio),
            mic_audio_device = DeviceName(CmbMicAudio),
            game_volume = _file.game_volume,
            mic_volume = _file.mic_volume
        };
        var file = JsonSerializer.SerializeToElement(_file);
        string? resp = await Task.Run(() =>
        {
            if (!Client.EnsureStarted()) return null;
            Client.Send(new { cmd = "set_scenes", file });
            return Client.Send(command);
        });
        if (!StudioClient.IsOk(resp, out var error))
        {
            SetStatus($"No se pudo grabar: {error}", false);
            return;
        }
        SetRecording(true);
        SetStatus("Grabando 00:00", true);
        StartStatusTimer();
    }

    private void StartStatusTimer()
    {
        _statusTimer ??= CreateStatusTimer();
        _statusTimer.Start();
    }

    /// <summary>Estos ajustes se fijan al empezar a grabar o transmitir.</summary>
    private void UpdateLocks()
    {
        CmbQuality.IsEnabled = !_recording;
        CmbGameAudio.IsEnabled = CmbMicAudio.IsEnabled = !_recording && !_streaming;
        if (_recording || _streaming) return;
        _statusTimer?.Stop();
    }

    private async Task StopRecordingAsync()
    {
        SetStatus("Guardando…", true);
        string? resp = await Task.Run(() => Client.Send(new { cmd = "stop_recording" }));
        SetRecording(false);
        if (!StudioClient.IsOk(resp, out var error))
        {
            SetStatus($"La grabación se interrumpió: {error}", false);
            return;
        }
        using var doc = JsonDocument.Parse(resp!);
        var r = doc.RootElement;
        string file = IOPath.GetFileName(r.GetProperty("path").GetString() ?? "");
        string warn = r.GetProperty("error").GetString() ?? "";
        SetStatus($"Guardado: {file}, {FormatTime(r.GetProperty("elapsed_s").GetDouble())}, {r.GetProperty("size_bytes").GetInt64() / 1048576.0:0.0} MB{(warn == "" ? "" : ", " + warn)}", false);
    }

    private void SetRecording(bool on)
    {
        _recording = on;
        BtnRecord.Content = on ? "Detener grabación" : "Grabar";
        ShowScenes();
        UpdateLocks();
    }

    private DispatcherTimer CreateStatusTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        bool busy = false;
        int misses = 0;
        timer.Tick += async (_, _) =>
        {
            if (busy) return;
            busy = true;
            try
            {
                string? resp = await Task.Run(() => Client.Send(new { cmd = "get_state" }));
                if (!timer.IsEnabled) return;
                if (!StudioClient.IsOk(resp, out _))
                {
                    if (++misses < 3) return;
                    misses = 0;
                    if (_recording) await StopRecordingAsync();
                    if (_streaming) await StopStreamAsync();
                    return;
                }
                misses = 0;
                using var doc = JsonDocument.Parse(resp!);
                var r = doc.RootElement;
                if (_streaming && r.TryGetProperty("stream", out var live))
                {
                    if (!UpdateLiveStatus(live))
                    {
                        await StopStreamAsync();
                        return;
                    }
                }
                if (!_recording) return;
                // El proceso puede terminar la grabación solo, por ejemplo si se llena el disco.
                if (!r.GetProperty("recording").GetBoolean())
                {
                    await StopRecordingAsync();
                    return;
                }
                string audio = r.TryGetProperty("audio_error", out var ae) && ae.ValueKind == JsonValueKind.String ? $", Audio: {ae.GetString()}" : "";
                SetStatus($"Grabando {FormatTime(r.GetProperty("elapsed_s").GetDouble())}, {r.GetProperty("size_bytes").GetInt64() / 1048576.0:0} MB{audio}", true);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
            finally { busy = false; }
        };
        return timer;
    }

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    private void SetStatus(string text, bool recording)
    {
        TxtStatus.Text = text;
        TxtStatus.ToolTip = text;
        StateDot.SetResourceReference(Shape.FillProperty, recording ? "StatusError" : "StatusOk");
    }

    /// <summary>Nombre para capturar, o vacío para seguir el dispositivo predeterminado de Windows.</summary>
    private static string DeviceName(ComboBox combo) => combo.SelectedItem is EngineDeviceInfo { Id: not "" } d ? d.Name : "";

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(RecordingsFolder);
            Process.Start(new ProcessStartInfo(RecordingsFolder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus($"No se pudo abrir la carpeta: {ex.Message}", _recording);
        }
    }
}
