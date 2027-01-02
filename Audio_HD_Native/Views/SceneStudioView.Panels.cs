using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Audio_HD.Services;

namespace Audio_HD.Views;

/// <summary>Paneles que se sacan a otra ventana y chat de la transmisión.</summary>
public partial class SceneStudioView
{
    public sealed class PanelPlace
    {
        public bool Out { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double H { get; set; }
    }

    public sealed class StudioUi
    {
        public Dictionary<string, PanelPlace> Panels { get; set; } = new();
        public string Twitch { get; set; } = "";
        public string Kick { get; set; } = "";
    }

    private sealed record PanelInfo(string Title, Border Slot, FrameworkElement Panel, Border Head, Button Button, ColumnDefinition Column, GridLength Width, double MinWidth);

    public string UiPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioHD", "studio_ui.json");

    private StudioUi _ui = new();
    private Dictionary<string, PanelInfo> _panels = new();
    private readonly Dictionary<string, StudioPanelWindow> _floating = new();

    private void LoadUi()
    {
        try { if (File.Exists(UiPath)) _ui = JsonSerializer.Deserialize<StudioUi>(File.ReadAllText(UiPath)) ?? new(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        _panels = new()
        {
            ["air"] = new("Al aire", SlotAir, PanelAir, HeadAir, BtnFloatAir, ColAir, ColAir.Width, 0),
            ["sources"] = new("Fuentes", SlotSources, PanelSources, HeadSources, BtnFloatSources, ColSources, ColSources.Width, 0),
            ["audio"] = new("Audio", SlotAudio, PanelAudio, HeadAudio, BtnFloatAudio, ColAudio, ColAudio.Width, 0),
            ["chat"] = new("Chat", SlotChat, PanelChat, HeadChat, BtnFloatChat, ColChat, ColChat.Width, 0)
        };
        foreach (var (id, place) in _ui.Panels.ToList())
            if (place.Out && _panels.ContainsKey(id)) Float(id);
        LoadChat();
    }

    private void SaveUi()
    {
        foreach (var (id, w) in _floating) Remember(id, w, true);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UiPath)!);
            File.WriteAllText(UiPath, JsonSerializer.Serialize(_ui));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Remember(string id, StudioPanelWindow w, bool isOut)
    {
        var r = w.RestoreBounds;
        if (r.IsEmpty) r = new Rect(w.Left, w.Top, w.Width, w.Height);
        _ui.Panels[id] = new PanelPlace { Out = isOut, X = r.X, Y = r.Y, W = r.Width, H = r.Height };
    }

    private void OnFloatClick(object sender, RoutedEventArgs e)
    {
        string id = (string)((Button)sender).Tag;
        if (_floating.TryGetValue(id, out var w)) w.Close();
        else
        {
            Float(id);
            SaveUi();
        }
    }

    private void Float(string id)
    {
        var p = _panels[id];
        var place = PlaceFor(id, p);
        p.Slot.Child = null;
        p.Column.Width = new GridLength(0);
        p.Slot.Visibility = Visibility.Collapsed;
        var window = new StudioPanelWindow(p.Panel, p.Head, $"{p.Title}, Audio HD", place) { CanFill = id == "air" };
        _floating[id] = window;
        window.Closed += (_, _) => Redock(id, window);
        // Las ventanas siguen abiertas con la app en segundo plano: cada una se ve aparte en la barra de tareas.
        window.Show();
        p.Button.Content = "Devolver a su sitio";
        if (id != "air") Highlight(p.Head, true);
        FitPanels();
        ShowScenes();
    }

    /// <summary>Devuelve a su sitio todos los paneles sueltos, por ejemplo si quedaron en un monitor que ya no está.</summary>
    public void DockAll()
    {
        foreach (var w in _floating.Values.ToList()) w.Close();
    }

    public int FloatingCount => _floating.Count;
    public void OpenRecordings() => OnOpenFolderClick(this, new RoutedEventArgs());

    /// <summary>Abre el panel donde se escriben las claves de cada servicio.</summary>
    public void OpenAccounts() { if (!_streaming) OpenStreamPanel(); }

    private void Redock(string id, StudioPanelWindow window)
    {
        if (_closing || !_floating.Remove(id)) return;
        var p = _panels[id];
        Remember(id, window, false);
        window.Content = null;
        p.Head.Visibility = Visibility.Visible;
        p.Slot.Child = p.Panel;
        p.Slot.Visibility = Visibility.Visible;
        p.Column.Width = p.Width;
        p.Button.Content = "Sacar a otra ventana";
        if (id != "air") Highlight(p.Head, false);
        FitPanels();
        ShowScenes();
        SaveUi();
    }

    private static void Highlight(Border head, bool on)
    {
        head.SetResourceReference(Border.BackgroundProperty, on ? "TextDark" : "BgElevated");
        if (on) System.Windows.Documents.TextElement.SetForeground(head, new SolidColorBrush(Color.FromRgb(0x1F, 0x20, 0x22)));
        else head.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextDark");
    }

    /// <summary>Si no queda ningún panel abajo, los monitores usan ese espacio.</summary>
    private void FitPanels()
    {
        bool any = new[] { "sources", "audio", "chat" }.Any(id => !_floating.ContainsKey(id));
        RowPanels.Height = any ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        RowPanels.MinHeight = any ? 150 : 0;
    }

    /// <summary>Donde se dejó la última vez, si ese monitor sigue conectado. Si no, junto a su sitio.</summary>
    private Rect PlaceFor(string id, PanelInfo p)
    {
        if (_ui.Panels.TryGetValue(id, out var s) && s.W >= 100 && s.H >= 100)
        {
            var saved = new Rect(s.X, s.Y, s.W, s.H);
            var screens = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            // La cabecera debe quedar a la vista para poder moverla.
            if (screens.Contains(new Point(saved.X + saved.Width / 2, saved.Y + 10))) return saved;
        }
        double w = Math.Max(p.Panel.ActualWidth, id == "air" ? 480 : 340), h = Math.Max(p.Panel.ActualHeight, 300);
        var owner = Window.GetWindow(this);
        var at = owner != null && p.Panel.IsVisible && PresentationSource.FromVisual(p.Panel) is { CompositionTarget: { } t }
            ? t.TransformFromDevice.Transform(p.Panel.PointToScreen(new Point(0, 0)))
            : new Point(120, 120);
        return new Rect(at.X, Math.Max(0, at.Y - 40), w, h);
    }

    // ---------------------------------------------------------------- chat

    private const int MaxChatLines = 200;
    private readonly LiveChat _chat = new();
    private readonly ObservableCollection<ChatLine> _chatLines = new();
    private DispatcherTimer? _chatTimer;

    private void LoadChat()
    {
        LstChat.ItemsSource = _chatLines;
        TxtTwitch.Text = _ui.Twitch;
        TxtKick.Text = _ui.Kick;
        _chatTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _chatTimer.Tick += (_, _) => PumpChat();
        ShowChat(_ui.Twitch != "" || _ui.Kick != "");
    }

    private void ShowChat(bool on)
    {
        ChatSetup.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        BtnChatSetup.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _chatLines.Clear();
        if (on)
        {
            _chat.Start(_ui.Twitch, _ui.Kick);
            _chatTimer!.Start();
        }
        else
        {
            _chat.Stop();
            _chatTimer!.Stop();
        }
        TxtChatState.Text = "";
    }

    private void OnChatSetupClick(object sender, RoutedEventArgs e) => ShowChat(false);

    private void OnChatKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnChatOpenClick(sender, e);
    }

    private void OnChatOpenClick(object sender, RoutedEventArgs e)
    {
        string twitch = LiveChat.Channel(TxtTwitch.Text), kick = LiveChat.Channel(TxtKick.Text);
        bool wrong = (twitch == "" && TxtTwitch.Text.Trim() != "") || (kick == "" && TxtKick.Text.Trim() != "");
        if (wrong || (twitch == "" && kick == ""))
        {
            TxtChatState.Text = wrong ? "Ese nombre de canal no es válido." : "Escribe al menos un canal.";
            return;
        }
        (_ui.Twitch, _ui.Kick) = (twitch, kick);
        (TxtTwitch.Text, TxtKick.Text) = (twitch, kick);
        SaveUi();
        ShowChat(true);
    }

    private void PumpChat()
    {
        string state = string.Join(", ", new[] { _chat.TwitchState, _chat.KickState }.Where(s => s != ""));
        if (TxtChatState.Text != state) TxtChatState.Text = state;
        if (_chat.Pending.IsEmpty) return;
        var scroll = FindScroll(LstChat);
        // Si subiste a leer algo, la lista no se mueve sola.
        bool follow = scroll == null || scroll.VerticalOffset >= scroll.ScrollableHeight - 30;
        // En un chat muy rápido solo caben los últimos.
        while (_chat.Pending.Count > MaxChatLines) _chat.Pending.TryDequeue(out _);
        while (_chat.Pending.TryDequeue(out var line)) _chatLines.Add(line);
        if (!follow) return;
        while (_chatLines.Count > MaxChatLines) _chatLines.RemoveAt(0);
        LstChat.ScrollIntoView(_chatLines[^1]);
    }

    private static ScrollViewer? FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer s) return s;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScroll(VisualTreeHelper.GetChild(d, i)) is { } found) return found;
        return null;
    }
}
