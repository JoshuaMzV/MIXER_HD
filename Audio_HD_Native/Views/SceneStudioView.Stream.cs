using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Audio_HD.Services;

namespace Audio_HD.Views;

/// <summary>Transmisión en vivo: elegir servicios, empezar, seguir su estado y detener.</summary>
public partial class SceneStudioView
{
    private static readonly (string Name, int W, int H, int Fps, int Kbps)[] StreamQualities =
    {
        ("1080p a 60 fps, 6000 kbps", 1920, 1080, 60, 6000),
        ("1080p a 30 fps, 4500 kbps", 1920, 1080, 30, 4500),
        ("720p a 60 fps, 4500 kbps", 1280, 720, 60, 4500),
        ("720p a 30 fps, 3000 kbps", 1280, 720, 30, 3000),
        ("1080p a 60 fps, 8000 kbps (Kick o YouTube)", 1920, 1080, 60, 8000)
    };

    private sealed record StreamRow(StreamServiceInfo Info, CheckBox Check, PasswordBox Key, TextBox? Server, CheckBox? Test);

    public string StreamPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioHD", "stream.json");

    private readonly List<StreamRow> _streamRows = new();
    private StreamSettings _stream = new();
    private bool _streaming, _streamTest;

    private async void OnStreamClick(object sender, RoutedEventArgs e)
    {
        if (!_streaming)
        {
            OpenStreamPanel();
            return;
        }
        BtnStream.IsEnabled = false;
        try { await StopStreamAsync(); }
        finally { BtnStream.IsEnabled = true; }
    }

    private void OpenStreamPanel()
    {
        if (_streamRows.Count == 0) BuildStreamRows();
        _stream = StreamSettings.Load(StreamPath);
        foreach (var row in _streamRows)
        {
            var s = _stream.Get(row.Info);
            row.Check.IsChecked = s.Enabled;
            row.Key.Password = s.Key;
            if (row.Server != null) row.Server.Text = s.Server;
            if (row.Test != null) row.Test.IsChecked = false;
        }
        CmbStreamQuality.SelectedIndex = Math.Clamp(_stream.Quality, 0, StreamQualities.Length - 1);
        UpdateStreamHint();
        StreamPanel.Visibility = Visibility.Visible;
        BtnStreamStart.Focus();
    }

    private void BuildStreamRows()
    {
        foreach (var q in StreamQualities) CmbStreamQuality.Items.Add(q.Name);
        foreach (var info in StreamSettings.Known)
        {
            var check = new CheckBox { Content = info.Name, FontSize = 14, Margin = new Thickness(0, 0, 0, 6) };
            check.SetResourceReference(ForegroundProperty, "TextDark");
            var fields = new StackPanel { Margin = new Thickness(26, 0, 0, 12) };

            TextBox? server = null;
            if (info.ServerEditable)
            {
                fields.Children.Add(new TextBlock { Text = "Dirección del servidor", Style = (Style)Resources["FieldLabel"] });
                server = new TextBox { Style = (Style)Resources["DarkInput"], Margin = new Thickness(0, 0, 0, 8) };
                AutomationProperties.SetName(server, $"Dirección del servidor de {info.Name}");
                fields.Children.Add(server);
            }

            var head = new DockPanel();
            if (info.KeyPage != "")
            {
                var link = new Button { Content = "Abrir la página de mi clave", Style = (Style)Resources["FlatButton"], FontSize = 12, Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(0, -2, 0, 2) };
                link.SetResourceReference(ForegroundProperty, "AccentOrange");
                link.Click += (_, _) => OpenPage(info.KeyPage);
                DockPanel.SetDock(link, Dock.Right);
                head.Children.Add(link);
            }
            head.Children.Add(new TextBlock { Text = "Clave de transmisión", Style = (Style)Resources["FieldLabel"] });
            fields.Children.Add(head);
            var key = new PasswordBox { Style = (Style)Resources["DarkPassword"] };
            AutomationProperties.SetName(key, $"Clave de transmisión de {info.Name}");
            fields.Children.Add(key);

            CheckBox? test = null;
            if (info.Id == "twitch")
            {
                test = new CheckBox { Content = "Solo probar, sin salir en vivo", FontSize = 12, Margin = new Thickness(0, 8, 0, 0), ToolTip = "Twitch recibe la señal y la muestra en inspector.twitch.tv, pero tu canal no aparece en vivo" };
                test.SetResourceReference(ForegroundProperty, "TextDark");
                fields.Children.Add(test);
            }

            fields.Visibility = Visibility.Collapsed;
            check.Checked += (_, _) => { fields.Visibility = Visibility.Visible; UpdateStreamHint(); };
            check.Unchecked += (_, _) => { fields.Visibility = Visibility.Collapsed; UpdateStreamHint(); };
            StreamRows.Children.Add(check);
            StreamRows.Children.Add(fields);
            _streamRows.Add(new StreamRow(info, check, key, server, test));
        }
    }

    private void OnStreamQualityChanged(object sender, SelectionChangedEventArgs e) => UpdateStreamHint();

    private void UpdateStreamHint()
    {
        if (CmbStreamQuality.SelectedIndex < 0) return;
        var q = StreamQualities[CmbStreamQuality.SelectedIndex];
        var chosen = _streamRows.Where(r => r.Check.IsChecked == true).ToList();
        // 160 kbps de audio, y un margen para que la subida no vaya justa.
        double mbps = (q.Kbps + 160) * 1.3 / 1000 * Math.Max(1, chosen.Count);
        string text = $"Necesitas unos {mbps:0} Mbps de subida.";
        var over = chosen.FirstOrDefault(r => r.Info.MaxKbps > 0 && q.Kbps > r.Info.MaxKbps);
        if (over != null) text += $" {over.Info.Name} recomienda como máximo {over.Info.MaxKbps} kbps.";
        ShowStreamHint(text, false);
        BtnStreamStart.IsEnabled = chosen.Count > 0;
    }

    private void ShowStreamHint(string text, bool error)
    {
        TxtStreamHint.Text = text;
        TxtStreamHint.SetResourceReference(TextBlock.ForegroundProperty, error ? "StatusError" : "TextMuted");
    }

    /// <summary>Pasa lo escrito a la configuración y la guarda.</summary>
    private bool SaveStreamPanel()
    {
        foreach (var row in _streamRows)
        {
            var s = _stream.Get(row.Info);
            s.Enabled = row.Check.IsChecked == true;
            s.Key = row.Key.Password.Trim();
            if (row.Server != null) s.Server = row.Server.Text.Trim();
        }
        _stream.Quality = CmbStreamQuality.SelectedIndex;
        try
        {
            _stream.Save(StreamPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStreamHint($"No se pudo guardar: {ex.Message}", true);
            return false;
        }
    }

    private void OnStreamCancelClick(object sender, RoutedEventArgs e)
    {
        if (!SaveStreamPanel()) return;
        CloseStreamPanel();
    }

    private void CloseStreamPanel()
    {
        StreamPanel.Visibility = Visibility.Collapsed;
        // No dejar las claves en los campos cuando el panel no se ve.
        foreach (var row in _streamRows) row.Key.Clear();
    }

    private void OnStreamPanelKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseStreamPanel();
        e.Handled = true;
    }

    private async void OnStreamStartClick(object sender, RoutedEventArgs e)
    {
        var rows = _streamRows.Where(r => r.Check.IsChecked == true).ToList();
        var missing = rows.FirstOrDefault(r => r.Key.Password.Trim() == "");
        if (missing != null)
        {
            ShowStreamHint($"Falta la clave de {missing.Info.Name}.", true);
            missing.Key.Focus();
            return;
        }
        var badServer = rows.FirstOrDefault(r => r.Server != null && !r.Server.Text.Trim().StartsWith("rtmp", StringComparison.OrdinalIgnoreCase));
        if (badServer != null)
        {
            ShowStreamHint("La dirección del servidor debe empezar por rtmp:// o rtmps://.", true);
            badServer.Server!.Focus();
            return;
        }
        if (!SaveStreamPanel()) return;

        bool test = rows.Any(r => r.Test?.IsChecked == true);
        var targets = rows.Select(r => new
        {
            name = r.Info.Id == "custom" ? "Otro" : r.Info.Name,
            server = _stream.Get(r.Info).Server,
            key = r.Key.Password.Trim() + (r.Test?.IsChecked == true ? "?bandwidthtest=true" : "")
        }).ToArray();
        var q = StreamQualities[CmbStreamQuality.SelectedIndex];
        var command = new
        {
            cmd = "start_stream",
            targets,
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
        BtnStreamStart.IsEnabled = false;
        ShowStreamHint("Conectando…", false);
        try
        {
            string? resp = await Task.Run(() =>
            {
                if (!Client.EnsureStarted()) return null;
                Client.Send(new { cmd = "set_scenes", file });
                return Client.Send(command);
            });
            if (!StudioClient.IsOk(resp, out var error))
            {
                ShowStreamHint($"No se pudo empezar: {error}", true);
                return;
            }
        }
        finally { BtnStreamStart.IsEnabled = true; }
        CloseStreamPanel();
        _streamTest = test && rows.Count == 1;
        SetStreaming(true);
        ShowLive("Conectando…", false);
        StartStatusTimer();
    }

    private async Task StopStreamAsync()
    {
        ShowLive("Terminando la transmisión…", false);
        string? resp = await Task.Run(() => Client.Send(new { cmd = "stop_stream" }));
        SetStreaming(false);
        if (!StudioClient.IsOk(resp, out var error))
        {
            ShowLive($"La transmisión se interrumpió: {error}", true);
            return;
        }
        using var doc = JsonDocument.Parse(resp!);
        error = doc.RootElement.GetProperty("error").GetString() ?? "";
        if (error != "") ShowLive($"La transmisión terminó. {error}", true);
        else ShowLive($"Transmisión terminada: {FormatTime(doc.RootElement.GetProperty("elapsed_s").GetDouble())}", false);
    }

    private void SetStreaming(bool on)
    {
        _streaming = on;
        BtnStream.Content = on ? "Terminar directo" : "Salir en vivo";
        ShowScenes();
        UpdateLocks();
    }

    private void ShowLive(string text, bool error)
    {
        TxtLive.Text = text;
        TxtLive.ToolTip = text;
        TxtLive.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
        TxtLive.SetResourceReference(TextBlock.ForegroundProperty, error ? "StatusError" : "TextMuted");
    }

    /// <summary>Actualiza el estado en vivo. Devuelve false si la transmisión terminó sola.</summary>
    private bool UpdateLiveStatus(JsonElement stream)
    {
        if (!stream.GetProperty("active").GetBoolean()) return false;
        bool problem = false, anyLive = false;
        var parts = new List<string>();
        foreach (var t in stream.GetProperty("targets").EnumerateArray())
        {
            string name = t.GetProperty("name").GetString() ?? "";
            string state = t.GetProperty("state").GetString() ?? "";
            string error = t.GetProperty("error").GetString() ?? "";
            anyLive |= state == "live";
            problem |= state is "failed" or "reconnecting";
            parts.Add(state switch
            {
                "live" => $"{name} {t.GetProperty("kbps").GetInt32() / 1000.0:0.0} Mbps{(t.GetProperty("dropped").GetInt64() is > 0 and var d ? $" ({d} cuadros perdidos)" : "")}",
                "reconnecting" => $"{name} reconectando",
                "failed" => $"{name}: {error}",
                _ => $"{name} conectando"
            });
        }
        string head = !anyLive ? "" : (_streamTest ? "Prueba " : "En vivo ") + FormatTime(stream.GetProperty("elapsed_s").GetDouble()) + ", ";
        ShowLive(head + string.Join(", ", parts), problem);
        return true;
    }

    private static void OpenPage(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
