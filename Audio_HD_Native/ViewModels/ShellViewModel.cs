using System.Windows.Media;
using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.ViewModels;

/// <summary>
/// ViewModel del Shell principal UI-01: exactamente 5 secciones, barra superior,
/// barra lateral con estado y perfil activo, y barra inferior de estado.
/// </summary>
public sealed class ShellViewModel : ViewModelBase
{
    private static readonly Brush OkBrush = Freeze(new SolidColorBrush(Color.FromRgb(65, 200, 110)));
    private static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(235, 175, 45)));
    private static readonly Brush ErrBrush = Freeze(new SolidColorBrush(Color.FromRgb(220, 60, 60)));
    private static readonly Brush IdleBrush = Freeze(new SolidColorBrush(Color.FromRgb(102, 112, 124)));
    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    private readonly IEngineService _engine;
    private readonly IPresetService _presets;

    public ShellViewModel(
        INavigationService navigation,
        IEngineService engine,
        IPresetService presets,
        IFeatureCapabilityService capabilities)
    {
        Navigation = navigation;
        _engine = engine;
        _presets = presets;
        Capabilities = capabilities;

        NavigateDashboardCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Dashboard));
        NavigateMixerCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Mixer));
        NavigateClipsCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Clips));
        NavigateStudioCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Studio));
        NavigateRoutesCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Routes));
        NavigateSettingsCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Settings));
        OpenDiagnosticsCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Settings));
        ToggleBypassCommand = new AsyncRelayCommand(() => _engine.SetBypassAsync("game", !_engine.CurrentState.GameBypass));
        ClipsArmCommand = new RelayCommand(() => ClipsActionRequested?.Invoke(this, "arm"));
        ClipsDisarmCommand = new RelayCommand(() => ClipsActionRequested?.Invoke(this, "disarm"));
        ClipsSaveCommand = new RelayCommand(() => ClipsActionRequested?.Invoke(this, "save_clip"));

        Navigation.SectionChanged += (_, section) =>
        {
            OnPropertyChanged(nameof(CurrentSection));
            OnPropertyChanged(nameof(IsDashboardActive));
            OnPropertyChanged(nameof(IsMixerActive));
            OnPropertyChanged(nameof(IsClipsActive));
            OnPropertyChanged(nameof(IsStudioActive));
            OnPropertyChanged(nameof(IsRoutesActive));
            OnPropertyChanged(nameof(IsSettingsActive));
            OnPropertyChanged(nameof(CurrentSectionTitle));
        };

        _engine.StateUpdated += (_, s) => ApplyEngineState(s);
        ApplyEngineState(_engine.CurrentState);
    }

    public INavigationService Navigation { get; }
    public IFeatureCapabilityService Capabilities { get; }

    public ShellSection CurrentSection => Navigation.CurrentSection;
    public bool IsDashboardActive => CurrentSection == ShellSection.Dashboard;
    public bool IsMixerActive => CurrentSection == ShellSection.Mixer;
    public bool IsClipsActive => CurrentSection == ShellSection.Clips;
    public bool IsStudioActive => CurrentSection == ShellSection.Studio;
    public bool IsRoutesActive => CurrentSection == ShellSection.Routes;
    public bool IsSettingsActive => CurrentSection == ShellSection.Settings;

    public string CurrentSectionTitle => CurrentSection switch
    {
        ShellSection.Dashboard => "Mixer",
        ShellSection.Mixer => "Mixer",
        ShellSection.Clips => "Clips",
        ShellSection.Studio => "Estudio",
        ShellSection.Routes => "Rutas",
        ShellSection.Settings => "Configuración",
        _ => "Mixer"
    };

    public string AppVersion => "v1.0.0";

    private string _engineStatusText = "Motor desconectado";
    public string EngineStatusText { get => _engineStatusText; private set => SetProperty(ref _engineStatusText, value); }

    private Brush _engineStatusBrush = IdleBrush;
    public Brush EngineStatusBrush { get => _engineStatusBrush; private set => SetProperty(ref _engineStatusBrush, value); }

    private string _activePresetName = "Competitive FPS";
    public string ActivePresetName { get => _activePresetName; private set => SetProperty(ref _activePresetName, value); }

    private string _audioSummaryText = "Sin rutas activas";
    public string AudioSummaryText { get => _audioSummaryText; private set => SetProperty(ref _audioSummaryText, value); }

    private string _bypassLabel = "Bypass desactivado";
    public string BypassLabel { get => _bypassLabel; private set => SetProperty(ref _bypassLabel, value); }

    public event System.EventHandler<string>? ClipsActionRequested;

    private string _clipsStatusText = "Clips detenido";
    public string ClipsStatusText { get => _clipsStatusText; private set => SetProperty(ref _clipsStatusText, value); }

    private bool _clipsStopped = true;
    public bool ClipsStopped { get => _clipsStopped; private set => SetProperty(ref _clipsStopped, value); }

    private bool _clipsArmed;
    public bool ClipsArmed { get => _clipsArmed; private set => SetProperty(ref _clipsArmed, value); }

    private string _clipsTelemetryText = "Buffer: 0.0 s · 0 fps · 0.0 MB RAM";
    public string ClipsTelemetryText { get => _clipsTelemetryText; private set => SetProperty(ref _clipsTelemetryText, value); }

    private string _lastClipText = "Sin clips guardados todavía.";
    public string LastClipText { get => _lastClipText; private set => SetProperty(ref _lastClipText, value); }

    public RelayCommand ClipsArmCommand { get; }
    public RelayCommand ClipsDisarmCommand { get; }
    public RelayCommand ClipsSaveCommand { get; }

    private string _clipsBadgeText = "Clips apagado";
    public string ClipsBadgeText { get => _clipsBadgeText; private set => SetProperty(ref _clipsBadgeText, value); }

    private Brush _clipsBadgeBrush = IdleBrush;
    public Brush ClipsBadgeBrush { get => _clipsBadgeBrush; private set => SetProperty(ref _clipsBadgeBrush, value); }

    public void UpdateClipsState(bool running, bool armed, double bufferSec, double fps, double ramMb, string? lastPath, ulong lastBytes)
    {
        ClipsStopped = !running;
        ClipsArmed = running && armed;
        ClipsStatusText = !running ? "Clips detenido" : (armed ? "Clips encendido" : "Clips apagado");
        ClipsBadgeText = !running ? "Clips no responde" : (armed ? "Clips encendido" : "Clips apagado");
        ClipsBadgeBrush = !running ? WarnBrush : (armed ? OkBrush : IdleBrush);
        ClipsTelemetryText = $"Buffer: {bufferSec:0.0} s · {fps:0} fps · {ramMb:0.0} MB RAM";
        if (!string.IsNullOrWhiteSpace(lastPath))
        {
            LastClipText = $"{lastPath} ({lastBytes / 1024.0:0.0} KB)";
        }
    }

    public RelayCommand NavigateDashboardCommand { get; }
    public RelayCommand NavigateMixerCommand { get; }
    public RelayCommand NavigateClipsCommand { get; }
    public RelayCommand NavigateStudioCommand { get; }
    public RelayCommand NavigateRoutesCommand { get; }
    public RelayCommand NavigateSettingsCommand { get; }
    public RelayCommand OpenDiagnosticsCommand { get; }
    public AsyncRelayCommand ToggleBypassCommand { get; }

    private ulong _lastConcealedCount;
    private DateTime _lastConcealedSampleUtc = DateTime.MinValue;
    private double _concealedPerMin;

    public void ApplyEngineState(ConfirmedEngineState s)
    {
        ActivePresetName = _presets.GetDisplayName(s.Preset);
        BypassLabel = s.GameBypass ? "Bypass activo" : "Bypass";

        if (!s.Connected)
        {
            EngineStatusText = "Motor desconectado";
            EngineStatusBrush = IdleBrush;
            AudioSummaryText = "Motor sin respuesta";
            return;
        }

        // La luz mira solo el último minuto: un corte aislado avisa en amarillo y luego se apaga.
        var now = DateTime.UtcNow;
        ulong totalConcealed = s.GameRoute.ConcealedEvents + s.MicRoute.ConcealedEvents;
        if (_lastConcealedSampleUtc != DateTime.MinValue)
        {
            double dtMin = (now - _lastConcealedSampleUtc).TotalMinutes;
            if (dtMin >= (1.0 / 60.0)) // actualizar tasa al menos cada 1 s
            {
                double delta = totalConcealed >= _lastConcealedCount ? (totalConcealed - _lastConcealedCount) : 0;
                _concealedPerMin = delta / dtMin;
                _lastConcealedCount = totalConcealed;
                _lastConcealedSampleUtc = now;
            }
        }
        else
        {
            _lastConcealedCount = totalConcealed;
            _lastConcealedSampleUtc = now;
        }

        bool recentFault = s.GameRoute.HasWarning || s.MicRoute.HasWarning;
        bool highConcealRate = _concealedPerMin > 3.0;

        if (s.GameRoute.HasError || s.MicRoute.HasError)
        {
            EngineStatusText = "Atención requerida";
            EngineStatusBrush = ErrBrush;
        }
        else if (recentFault || highConcealRate)
        {
            EngineStatusText = "Recuperando audio";
            EngineStatusBrush = WarnBrush;
        }
        else
        {
            EngineStatusText = "Motor conectado";
            EngineStatusBrush = OkBrush;
        }

        int gameCuts = s.GameRoute.RecentCuts, micCuts = s.MicRoute.RecentCuts;
        string cutsText = gameCuts + micCuts == 0 ? "sin cortes"
            : gameCuts == 0 ? $"micrófono {s.MicRoute.CutsText}"
            : micCuts == 0 ? $"juego {s.GameRoute.CutsText}"
            : $"Juego {gameCuts} y micrófono {micCuts} cortes en el último minuto";

        AudioSummaryText = (s.GameRoute.Active, s.MicRoute.Active) switch
        {
            (true, true) => $"Juego {s.GameRoute.EngineP50Ms:0} ms, micrófono {s.MicRoute.EngineP50Ms:0} ms, {cutsText}",
            (true, false) => $"Juego {s.GameRoute.EngineP50Ms:0} ms, micrófono apagado, {cutsText}",
            (false, true) => $"Juego apagado, micrófono {s.MicRoute.EngineP50Ms:0} ms, {cutsText}",
            _ => (gameCuts == 0 && micCuts == 0) ? "Canales apagados, enciéndelos en Rutas" : $"Canales apagados, {cutsText}"
        };
    }
}
