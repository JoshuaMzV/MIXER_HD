using System.Collections.Generic;
using System.Linq;
using Audio_HD.Models;

namespace Audio_HD.Services;

public interface IFeatureCapabilityService
{
    IReadOnlyList<FeatureCapability> All { get; }
    FeatureCapability Get(string key);
    bool IsOperative(string key);
}

/// <summary>
/// Fuente única de capacidades reales del motor y la aplicación.
/// </summary>
public sealed class FeatureCapabilityService : IFeatureCapabilityService
{
    private static readonly FeatureCapability[] Capabilities =
    [
        new("game_processing", "Procesamiento de juego", CapabilityStatus.Operative, "EQ dinámica de pasos, presets, trim y bypass en AudioHD.Engine."),
        new("microphone_processing", "Procesamiento de micrófono", CapabilityStatus.Operative, "RNNoise, DFN3 opcional, gate, EQ vocal y compresor fijo."),
        new("multibus_mixer", "Mezclador multibús real", CapabilityStatus.Partial, "2 rutas DSP nativas (Juego, Mic); Chat/Música/Navegador controlan sesión de Windows."),
        new("channel_solo", "Solo por canal", CapabilityStatus.InDevelopment, "Requiere soporte adicional en el motor."),
        new("recording", "Grabación", CapabilityStatus.InDevelopment, "Se implementará en un proceso separado (Audio_HD.Capture.exe)."),
        new("replay_buffer", "Replay buffer", CapabilityStatus.InDevelopment, "Pendiente de backend de captura."),
        new("clips", "Clips", CapabilityStatus.InDevelopment, "Estructura reservada en UI-01."),
        new("streaming", "Streaming", CapabilityStatus.InDevelopment, "Fase futura."),
        new("spatial_hrtf", "Audio espacial HRTF", CapabilityStatus.InDevelopment, "Pendiente de integración Steam Audio 7.1 (fase F5).")
    ];

    public IReadOnlyList<FeatureCapability> All => Capabilities;

    public FeatureCapability Get(string key) =>
        Capabilities.FirstOrDefault(c => c.Key == key)
        ?? new FeatureCapability(key, key, CapabilityStatus.InDevelopment, "No definida.");

    public bool IsOperative(string key) => Get(key).Status == CapabilityStatus.Operative;
}
