using System;
using System.IO;
using System.Text.Json;
using Audio_HD.Models;

namespace Audio_HD.Services;

/// <summary>
/// Persistencia ligera de preferencias de interfaz en %LOCALAPPDATA%\AudioHD\ui_settings.json.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _settingsPath;

    public SettingsService(string? customPath = null)
    {
        _settingsPath = customPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioHD", "ui_settings.json");
    }

    public string Folder => Path.GetDirectoryName(_settingsPath)!;

    public UiSettingsModel Load()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return new UiSettingsModel();
            var json = File.ReadAllText(_settingsPath);
            return JsonSerializer.Deserialize<UiSettingsModel>(json) ?? new UiSettingsModel();
        }
        catch
        {
            return new UiSettingsModel();
        }
    }

    public void Save(UiSettingsModel settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch { }
    }
}
