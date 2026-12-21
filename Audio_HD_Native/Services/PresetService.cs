using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Audio_HD.Models;

namespace Audio_HD.Services;

public interface IPresetService
{
    IReadOnlyList<string> AvailableEnginePresets { get; }
    IReadOnlyList<PresetDefinition> Catalog { get; }
    string ActivePreset { get; }
    string GetDisplayName(string presetId);
    Task<bool> LoadEnginePresetAsync(string presetId);
}

public sealed class PresetService : IPresetService
{
    private static readonly PresetDefinition[] PresetCatalog =
    [
        new("competitive-fps", "Competitive FPS", "Realce de pasos y control de picos para juego competitivo."),
        new("immersive", "Immersive", "Balance amplio para historia y ambientación."),
        new("music-flat", "Music Flat", "Respuesta plana de referencia sin coloración.")
    ];

    private static readonly string[] EnginePresets = PresetCatalog.Select(p => p.Id).ToArray();
    private readonly IEngineService _engine;

    public PresetService(IEngineService engine)
    {
        _engine = engine;
    }

    public IReadOnlyList<string> AvailableEnginePresets => EnginePresets;
    public IReadOnlyList<PresetDefinition> Catalog => PresetCatalog;
    public string ActivePreset => _engine.CurrentState.Preset;

    public string GetDisplayName(string presetId)
    {
        var match = PresetCatalog.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        return match?.DisplayName ?? presetId;
    }

    public Task<bool> LoadEnginePresetAsync(string presetId) => _engine.LoadPresetAsync(presetId);
}
