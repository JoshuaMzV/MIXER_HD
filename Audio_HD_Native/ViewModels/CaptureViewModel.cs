namespace Audio_HD.ViewModels;

/// <summary>
/// Sección reservada para Capture Studio (grabación, replay buffer, clips y streaming con libobs).
/// Sin funciones simuladas ni botones activos hasta su implementación real.
/// </summary>
public sealed class CaptureViewModel : ViewModelBase
{
    public bool IsAvailable => false;
    public string Title => "Capture Studio (Próximamente)";
    public string Summary => "Sección reservada para grabación de pantalla y juego, clips instantáneos, audio multipista y streaming en un proceso independiente (Audio_HD.Capture.exe).";
    public string ArchitecturalNote => "El motor de audio (AudioHD.Engine.exe) seguirá funcionando de forma independiente aunque Capture Studio esté cerrado.";
}
