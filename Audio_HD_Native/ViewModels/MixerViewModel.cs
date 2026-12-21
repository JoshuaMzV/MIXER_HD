using System.Collections.Generic;
using Audio_HD.Models;

namespace Audio_HD.ViewModels;

/// <summary>
/// Mezclador honesto: identifica explícitamente qué canales tienen ruta nativa en AudioHD.Engine,
/// cuáles solo controlan volumen de sesión en Windows y cuáles requieren buses futuros.
/// </summary>
public sealed class MixerViewModel : ViewModelBase
{
    public IReadOnlyList<MixerChannelInfo> Channels { get; } =
    [
        new("game", "Juego", "Ruta nativa AudioHD.Engine (CABLE-A → audífonos).", true, true, true, "Ruta DSP independiente activa."),
        new("mic", "Voz / Micrófono", "Ruta nativa AudioHD.Engine (Mic físico → CABLE Input).", true, false, true, "Ruta DSP independiente activa."),
        new("chat", "Chat / Discord", "Controla únicamente volumen de sesión de Windows (sin bus DSP propio).", false, true, true, "Volumen Windows únicamente."),
        new("music", "Música", "Controla únicamente volumen de sesión de Windows (sin bus DSP propio).", false, true, true, "Volumen Windows únicamente."),
        new("browser", "Navegador", "Controla únicamente volumen de sesión de Windows (sin bus DSP propio).", false, true, true, "Volumen Windows únicamente."),
        new("aux", "Bus auxiliar / Clips", "Reservado para futuros buses independientes y Capture Studio.", false, false, false, "No disponible aún en el motor.")
    ];
}
