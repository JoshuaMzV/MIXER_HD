using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Audio_HD.Models;

namespace Audio_HD.Views;

/// <summary>Escenas: la que se prepara, la que está al aire y el paso de una a otra.</summary>
public partial class SceneStudioView
{
    /// <summary>Una escena en la tira, con su miniatura.</summary>
    public sealed class SceneTile : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public StudioScene Scene { get; init; } = new();
        public int Number { get; init; }
        public string Name => Scene.name;
        public string State { get; private set; } = "";
        public ImageSource? Thumb { get; private set; }

        public void Set(string state)
        {
            if (State == state) return;
            State = state;
            PropertyChanged?.Invoke(this, new(nameof(State)));
        }

        public void Set(ImageSource thumb)
        {
            Thumb = thumb;
            PropertyChanged?.Invoke(this, new(nameof(Thumb)));
        }
    }

    private List<SceneTile> _tiles = new();
    /// <summary>Última imagen real de cada escena.</summary>
    private readonly Dictionary<StudioScene, ImageSource> _thumbs = new();
    private DateTime _sceneChanged, _lastThumb;

    /// <summary>La que sale en la grabación y la transmisión.</summary>
    private StudioScene Air => _file.scenes.Find(s => s.name == _file.active_scene) ?? _file.scenes[0];
    private bool PreparingAir => _scene == Air;

    /// <summary>Vuelve a armar la tira de escenas.</summary>
    private void RefreshScenes()
    {
        _tiles = _file.scenes.Select((s, i) => new SceneTile { Scene = s, Number = i + 1 }).ToList();
        foreach (var old in _thumbs.Keys.Where(k => !_file.scenes.Contains(k)).ToList()) _thumbs.Remove(old);
        foreach (var t in _tiles) t.Set(_thumbs.TryGetValue(t.Scene, out var real) ? real : Sketch(t.Scene));
        Tiles.ItemsSource = _tiles;
        ShowScenes();
        RefreshLayers(null);
    }

    /// <summary>Colores y nombres: verde lo que se prepara, rojo solo si de verdad está saliendo.</summary>
    private void ShowScenes()
    {
        if (!_loaded) return;
        bool live = _recording || _streaming;
        var air = Air;
        foreach (var t in _tiles) t.Set(t.Scene == air ? (live ? "live" : "air") : t.Scene == _scene ? "prep" : "");
        string Label(StudioScene s) => $"{_file.scenes.IndexOf(s) + 1}  {s.name}";
        TxtPrepare.Text = PreparingAir ? $"{Label(_scene)}, {(live ? "lo que cambies se ve al aire" : "es la misma que está al aire")}" : Label(_scene);
        TxtAir.Text = Label(air);
        TxtSources.Text = $"Fuentes de {_scene.name}";
        BtnTake.IsEnabled = !PreparingAir;
        if (live) HeadAir.SetResourceReference(Border.BackgroundProperty, "StatusError");
        else HeadAir.Background = new SolidColorBrush(Color.FromRgb(0x5A, 0x5E, 0x63));
    }

    /// <summary>Pone una escena en el monitor de preparar.</summary>
    private void Prepare(StudioScene scene)
    {
        _scene = scene;
        _file.preview_scene = scene.name;
        _sceneChanged = DateTime.UtcNow;
        Commit();
        ShowScenes();
        RefreshLayers(null);
        _ = UpdatePreviewStateAsync();
    }

    /// <summary>Saca al aire lo que se preparó. Lo que estaba al aire queda en preparar.</summary>
    private void Take()
    {
        if (PreparingAir) return;
        var old = Air;
        _file.active_scene = _scene.name;
        Prepare(old);
    }

    private void OnTakeClick(object sender, RoutedEventArgs e) => Take();

    private static StudioScene? SceneOf(object sender) => ((sender as FrameworkElement)?.DataContext as SceneTile)?.Scene;

    private void OnTileClick(object sender, RoutedEventArgs e)
    {
        if (SceneOf(sender) is { } s && s != _scene) Prepare(s);
    }

    private void OnTileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        // El primer clic ya la puso en preparar.
        if (SceneOf(sender) is { } s && s == _scene) Take();
        e.Handled = true;
    }

    private void OnTileMenu(object sender, ContextMenuEventArgs e)
    {
        if (SceneOf(sender) is not { } s || (sender as Button)?.ContextMenu is not { } menu) return;
        int i = _file.scenes.IndexOf(s);
        var items = menu.Items.OfType<MenuItem>().ToList();
        items[2].IsEnabled = i > 0;
        items[3].IsEnabled = i < _file.scenes.Count - 1;
        // Lo que se está viendo en vivo no se borra por accidente.
        items[4].IsEnabled = _file.scenes.Count > 1 && !(s == Air && (_recording || _streaming));
    }

    private void OnScenesWheel(object sender, MouseWheelEventArgs e)
    {
        ScenesScroll.ScrollToHorizontalOffset(ScenesScroll.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    /// <summary>Del 1 al 9: prepara esa escena.</summary>
    private void OnViewKey(object sender, KeyEventArgs e)
    {
        if (StreamPanel.IsVisible || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.OriginalSource is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox or ComboBox or ComboBoxItem) return;
        int n = e.Key is >= Key.D1 and <= Key.D9 ? e.Key - Key.D1 : e.Key is >= Key.NumPad1 and <= Key.NumPad9 ? e.Key - Key.NumPad1 : -1;
        if (n < 0 || n >= _file.scenes.Count) return;
        if (_file.scenes[n] != _scene) Prepare(_file.scenes[n]);
        e.Handled = true;
    }

    private string UniqueSceneName(string wanted, StudioScene? except = null)
    {
        string name = wanted;
        for (int i = 2; _file.scenes.Any(s => s != except && s.name == name); i++) name = $"{wanted} ({i})";
        return name;
    }

    private void OnAddSceneClick(object sender, RoutedEventArgs e)
    {
        int n = _file.scenes.Count + 1;
        while (_file.scenes.Any(s => s.name == $"Escena {n}")) n++;
        AddScene(new StudioScene { name = $"Escena {n}" }, _file.scenes.Count);
        ScenesScroll.ScrollToRightEnd();
    }

    private void OnDuplicateSceneClick(object sender, RoutedEventArgs e)
    {
        if (SceneOf(sender) is not { } s) return;
        var copy = JsonSerializer.Deserialize<StudioScene>(JsonSerializer.Serialize(s))!;
        copy.name = UniqueSceneName(s.name + " copia");
        foreach (var l in copy.layers) l.id = Guid.NewGuid().ToString("N")[..8];
        AddScene(copy, _file.scenes.IndexOf(s) + 1);
    }

    private void AddScene(StudioScene scene, int at)
    {
        _file.scenes.Insert(at, scene);
        Prepare(scene);
        RefreshScenes();
    }

    private void OnMoveSceneClick(object sender, RoutedEventArgs e)
    {
        if (SceneOf(sender) is not { } s) return;
        int i = _file.scenes.IndexOf(s), j = i + int.Parse((string)((MenuItem)sender).Tag, CultureInfo.InvariantCulture);
        if (j < 0 || j >= _file.scenes.Count) return;
        (_file.scenes[i], _file.scenes[j]) = (_file.scenes[j], _file.scenes[i]);
        Commit();
        RefreshScenes();
    }

    private void OnDeleteSceneClick(object sender, RoutedEventArgs e)
    {
        if (SceneOf(sender) is not { } s || _file.scenes.Count <= 1) return;
        if (s.layers.Count > 0 && MessageBox.Show($"¿Eliminar «{s.name}» y sus {s.layers.Count} fuentes?", "Audio HD",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        DeleteScene(s);
    }

    private void DeleteScene(StudioScene s)
    {
        bool air = s == Air;
        if (air && (_recording || _streaming)) return;
        int i = _file.scenes.IndexOf(s);
        _file.scenes.RemoveAt(i);
        var next = _file.scenes[Math.Min(i, _file.scenes.Count - 1)];
        if (air) _file.active_scene = next.name;
        Prepare(_scene == s ? next : _scene);
        RefreshScenes();
    }

    private StudioScene? _renaming;

    private void OnRenameSceneClick(object sender, RoutedEventArgs e)
    {
        if (SceneOf(sender) is not { } s) return;
        _renaming = s;
        TxtSceneName.Text = s.name;
        RenamePopup.PlacementTarget = Tiles.ItemContainerGenerator.ContainerFromIndex(_file.scenes.IndexOf(s)) as UIElement ?? Tiles;
        // Después de que se cierre el menú, que si no se queda con el teclado.
        Dispatcher.BeginInvoke(() =>
        {
            RenamePopup.IsOpen = true;
            TxtSceneName.Focus();
            TxtSceneName.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnSceneNameKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) _renaming = null;
        if (e.Key is Key.Enter or Key.Escape) FinishRename();
    }

    private void OnSceneNameLostFocus(object sender, KeyboardFocusChangedEventArgs e) => FinishRename();

    private void FinishRename()
    {
        RenamePopup.IsOpen = false;
        if (_renaming is not { } s) return;
        _renaming = null;
        string name = TxtSceneName.Text.Trim();
        if (name == "" || name == s.name) return;
        bool air = s == Air;
        s.name = UniqueSceneName(name, s);
        if (air) _file.active_scene = s.name;
        _file.preview_scene = _scene.name;
        Commit();
        RefreshScenes();
    }

    // ---------- Miniaturas ----------

    /// <summary>Guarda una imagen pequeña de lo que se ve en cada monitor, cada dos segundos.</summary>
    private void UpdateThumbs()
    {
        var now = DateTime.UtcNow;
        // Tras cambiar de escena los monitores pueden seguir mostrando la anterior un momento.
        if ((now - _lastThumb).TotalSeconds < 2 || (now - _sceneChanged).TotalSeconds < 2.5) return;
        _lastThumb = now;
        if (_wanted.Air && _air.Ready) Keep(Air, _air.Bitmap!);
        if (_wanted.Prepare && _prepare.Ready) Keep(_scene, _prepare.Bitmap!);
    }

    private void Keep(StudioScene scene, BitmapSource picture)
    {
        var small = new WriteableBitmap(new TransformedBitmap(picture, new ScaleTransform(0.125, 0.125)));
        small.Freeze();
        _thumbs[scene] = small;
        _tiles.Find(t => t.Scene == scene)?.Set(small);
    }

    /// <summary>Dibujo de una escena que aún no se ha visto: dónde está cada fuente y cómo se llama.</summary>
    private static ImageSource Sketch(StudioScene scene)
    {
        var group = new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, CanvasW, CanvasH)) };
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, CanvasW, CanvasH));
            foreach (var l in scene.layers.Where(l => l.visible && l.w > 0 && l.h > 0))
            {
                var box = new Rect(l.x, l.y, l.w, l.h);
                dc.PushOpacity(Math.Clamp(l.opacity, 0, 1));
                if (l.kind == "color") dc.DrawRectangle(BrushOf(l.source), null, box);
                else if (l.kind == "image" && LoadSmall(l.source) is { } image) dc.DrawImage(image, box);
                else if (l.kind == "text")
                {
                    if (l.bg) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x15, 0x17, 0x1C)), null, box);
                    Write(dc, l.source, box, l.h * 0.68, BrushOf(l.color));
                }
                else
                {
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x38, 0x3B, 0x3F)), new Pen(new SolidColorBrush(Color.FromRgb(0x5A, 0x5F, 0x65)), 10), box);
                    Write(dc, l.Title, box, 130, new SolidColorBrush(Color.FromRgb(0xB9, 0xB9, 0xB3)));
                }
                dc.Pop();
            }
        }
        var drawing = new DrawingImage(group);
        drawing.Freeze();
        return drawing;
    }

    private static void Write(DrawingContext dc, string text, Rect box, double size, Brush brush)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), Math.Max(1, size), brush, 1)
            { MaxTextWidth = Math.Max(1, box.Width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center };
        dc.DrawText(ft, new Point(box.X, box.Y + (box.Height - ft.Height) / 2));
    }

    private static Brush BrushOf(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch (FormatException) { return Brushes.Gray; }
    }

    private static BitmapSource? LoadSmall(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 320;
            image.StreamSource = file;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }
}
