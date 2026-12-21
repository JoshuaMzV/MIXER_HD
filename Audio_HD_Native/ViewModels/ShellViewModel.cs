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
        NavigateRoutesCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Routes));
        NavigateSettingsCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Settings));
        OpenDiagnosticsCommand = new RelayCommand(() => Navigation.NavigateTo(ShellSection.Settings));
        ToggleBypassCommand = new AsyncRelayCommand(() => _engine.SetBypassAsync("game", !_engine.CurrentState.GameBypass));

        Navigation.SectionChanged += (_, section) =>
        {
            OnPropertyChanged(nameof(CurrentSection));
            OnPropertyChanged(nameof(IsDashboardActive));
            OnPropertyChanged(nameof(IsMixerActive));
            OnPropertyChanged(nameof(IsClipsActive));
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
    public bool IsRoutesActive => CurrentSection == ShellSection.Routes;
    public bool IsSettingsActive => CurrentSection == ShellSection.Settings;

    public string CurrentSectionTitle => CurrentSection switch
    {
        ShellSection.Dashboard => "Inicio",
        ShellSection.Mixer => "Mixer",
        ShellSection.Clips => "Clips",
        ShellSection.Routes => "Rutas",
        ShellSection.Settings => "Configuración",
        _ => "Inicio"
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

    public RelayCommand NavigateDashboardCommand { get; }
    public RelayCommand NavigateMixerCommand { get; }
    public RelayCommand NavigateClipsCommand { get; }
    public RelayCommand NavigateRoutesCommand { get; }
    public RelayCommand NavigateSettingsCommand { get; }
    public RelayCommand OpenDiagnosticsCommand { get; }
    public AsyncRelayCommand ToggleBypassCommand { get; }

    public void ApplyEngineState(ConfirmedEngineState s)
    {
        ActivePresetName = _presets.GetDisplayName(s.Preset);
        BypassLabel = s.GameBypass ? "Bypass activo" : "Bypass";

        if (!s.Connected)
        {
            EngineStatusText = "Motor desconectado";
            EngineStatusBrush = IdleBrush;
            AudioSummaryText = "Motor sin conexión · las rutas se restaurarán al conectar";
            return;
        }

        if (s.GameRoute.HasError || s.MicRoute.HasError)
        {
            EngineStatusText = "Atención requerida";
            EngineStatusBrush = ErrBrush;
        }
        else if (s.GameRoute.HasWarning || s.MicRoute.HasWarning)
        {
            EngineStatusText = "Recuperando audio";
            EngineStatusBrush = WarnBrush;
        }
        else
        {
            EngineStatusText = "Motor activo";
            EngineStatusBrush = OkBrush;
        }

        AudioSummaryText = (s.GameRoute.Active, s.MicRoute.Active) switch
        {
            (true, true) => $"Juego {s.GameRoute.EngineP50Ms:0.0} ms · Mic {s.MicRoute.EngineP50Ms:0.0} ms · Sin cortes",
            (true, false) => $"Juego activo ({s.GameRoute.EngineP50Ms:0.0} ms) · Micrófono inactivo",
            (false, true) => $"Juego inactivo · Micrófono activo ({s.MicRoute.EngineP50Ms:0.0} ms)",
            _ => "Listo · configura o inicia tus rutas en Rutas"
        };
    }
}
