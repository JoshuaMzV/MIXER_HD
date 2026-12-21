using System;
using System.Threading.Tasks;
using System.Windows.Media;
using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.ViewModels;

/// <summary>
/// Resumen de estado, dispositivos, controles rápidos y telemetría discreta de la vista Inicio.
/// </summary>
public sealed class HomeViewModel : ViewModelBase
{
    private static readonly Brush OkBrush = Freeze(new SolidColorBrush(Color.FromRgb(65, 200, 110)));
    private static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(235, 175, 45)));
    private static readonly Brush ErrBrush = Freeze(new SolidColorBrush(Color.FromRgb(220, 60, 60)));
    private static readonly Brush IdleBrush = Freeze(new SolidColorBrush(Color.FromRgb(102, 102, 102)));

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    private readonly IEngineService _engine;
    private readonly IPresetService _presets;

    public HomeViewModel(IEngineService engine, IPresetService presets)
    {
        _engine = engine;
        _presets = presets;
        _engine.StateUpdated += (_, s) => ApplyConfirmedState(s);
        ToggleGameBypassCommand = new AsyncRelayCommand(() =>
            _engine.SetBypassAsync("game", !_engine.CurrentState.GameBypass));
        ToggleMicBypassCommand = new AsyncRelayCommand(() =>
            _engine.SetBypassAsync("mic", !_engine.CurrentState.MicBypass));
        SetCleanStandardCommand = new AsyncRelayCommand(() =>
            _engine.SetStringParamAsync("mic", "mic_clean_mode", "standard"));
        SetCleanMaxCommand = new AsyncRelayCommand(() =>
            _engine.SetStringParamAsync("mic", "mic_clean_mode", "max"));
        ApplyConfirmedState(_engine.CurrentState);
    }

    private bool _engineConnected;
    public bool EngineConnected { get => _engineConnected; private set => SetProperty(ref _engineConnected, value); }

    private bool _gameActive;
    public bool GameActive { get => _gameActive; private set => SetProperty(ref _gameActive, value); }

    private bool _micActive;
    public bool MicActive { get => _micActive; private set => SetProperty(ref _micActive, value); }

    private bool _gameBypass;
    public bool GameBypass { get => _gameBypass; private set => SetProperty(ref _gameBypass, value); }

    private bool _micBypass;
    public bool MicBypass { get => _micBypass; private set => SetProperty(ref _micBypass, value); }

    private string _activePreset = "competitive-fps";
    public string ActivePreset
    {
        get => _activePreset;
        private set
        {
            if (SetProperty(ref _activePreset, value))
            {
                OnPropertyChanged(nameof(ActivePresetDisplayName));
                OnPropertyChanged(nameof(IsCompetitiveActive));
                OnPropertyChanged(nameof(IsImmersiveActive));
                OnPropertyChanged(nameof(IsMusicFlatActive));
            }
        }
    }
    public string ActivePresetDisplayName => _presets.GetDisplayName(_activePreset);
    public bool IsCompetitiveActive => string.Equals(_activePreset, "competitive-fps", StringComparison.OrdinalIgnoreCase);
    public bool IsImmersiveActive => string.Equals(_activePreset, "immersive", StringComparison.OrdinalIgnoreCase);
    public bool IsMusicFlatActive => string.Equals(_activePreset, "music-flat", StringComparison.OrdinalIgnoreCase);

    private float _footsteps = 50f;
    public float Footsteps
    {
        get => _footsteps;
        set
        {
            if (SetProperty(ref _footsteps, value))
                OnPropertyChanged(nameof(FootstepsDisplay));
        }
    }
    public string FootstepsDisplay => $"{_footsteps:0} %";

    private float _volumeTrimDb;
    public float VolumeTrimDb
    {
        get => _volumeTrimDb;
        set
        {
            if (SetProperty(ref _volumeTrimDb, value))
                OnPropertyChanged(nameof(VolumeTrimDisplay));
        }
    }
    public string VolumeTrimDisplay => $"{_volumeTrimDb:+0.0;-0.0;0.0} dB";

    private string _statusSummary = "Esperando conexión con AudioHD.Engine…";
    public string StatusSummary { get => _statusSummary; private set => SetProperty(ref _statusSummary, value); }

    private string _gameStatusText = "Inactiva";
    public string GameStatusText { get => _gameStatusText; private set => SetProperty(ref _gameStatusText, value); }

    private string _gameDevicesText = "Sin ruta configurada";
    public string GameDevicesText { get => _gameDevicesText; private set => SetProperty(ref _gameDevicesText, value); }

    private string _micStatusText = "Inactiva";
    public string MicStatusText { get => _micStatusText; private set => SetProperty(ref _micStatusText, value); }

    private string _micDevicesText = "Sin ruta configurada";
    public string MicDevicesText { get => _micDevicesText; private set => SetProperty(ref _micDevicesText, value); }

    private string _cleanModeLabel = "Estándar (RNNoise)";
    public string CleanModeLabel { get => _cleanModeLabel; private set => SetProperty(ref _cleanModeLabel, value); }

    private string _alertsText = "Sin errores ni advertencias.";
    public string AlertsText { get => _alertsText; private set => SetProperty(ref _alertsText, value); }

    private float _gameLatencyP50Ms;
    public float GameLatencyP50Ms { get => _gameLatencyP50Ms; private set => SetProperty(ref _gameLatencyP50Ms, value); }

    private float _micLatencyP50Ms;
    public float MicLatencyP50Ms { get => _micLatencyP50Ms; private set => SetProperty(ref _micLatencyP50Ms, value); }

    private float _micDfnCpuPct;
    public float MicDfnCpuPct { get => _micDfnCpuPct; private set => SetProperty(ref _micDfnCpuPct, value); }

    private string _engineRamText = "— MB";
    public string EngineRamText { get => _engineRamText; private set => SetProperty(ref _engineRamText, value); }

    private string _engineCpuText = "— %";
    public string EngineCpuText { get => _engineCpuText; private set => SetProperty(ref _engineCpuText, value); }

    private Brush _gameBrush = IdleBrush;
    public Brush GameBrush { get => _gameBrush; private set => SetProperty(ref _gameBrush, value); }

    private Brush _micBrush = IdleBrush;
    public Brush MicBrush { get => _micBrush; private set => SetProperty(ref _micBrush, value); }

    private Brush _engineBrush = IdleBrush;
    public Brush EngineBrush { get => _engineBrush; private set => SetProperty(ref _engineBrush, value); }

    public AsyncRelayCommand ToggleGameBypassCommand { get; }
    public AsyncRelayCommand ToggleMicBypassCommand { get; }
    public AsyncRelayCommand SetCleanStandardCommand { get; }
    public AsyncRelayCommand SetCleanMaxCommand { get; }

    public Task<bool> SelectPresetAsync(string preset) => _presets.LoadEnginePresetAsync(preset);
    public Task<bool> CommitFootstepsAsync(float val) => _engine.SetParamAsync("game", "footsteps", val);
    public Task<bool> CommitVolumeTrimAsync(float db) => _engine.SetParamAsync("game", "trim", db);

    public void UpdateProcessMetrics(double engineRamMb, double dfnCpuPct, double engineTotalCpuPct = -1)
    {
        EngineRamText = engineRamMb > 0 ? $"{engineRamMb:0.0} MB" : "— MB";
        EngineCpuText = engineTotalCpuPct >= 0
            ? $"{engineTotalCpuPct:0.0} %"
            : (dfnCpuPct > 0 ? $"DFN {dfnCpuPct:0.0} %" : "Bajo");
    }

    public void ApplyConfirmedState(ConfirmedEngineState s)
    {
        EngineConnected = s.Connected;
        GameActive = s.GameRoute.Active;
        MicActive = s.MicRoute.Active;
        GameBypass = s.GameBypass;
        MicBypass = s.MicBypass;
        ActivePreset = s.Preset;
        OnPropertyChanged(nameof(ActivePresetDisplayName));
        OnPropertyChanged(nameof(IsCompetitiveActive));
        OnPropertyChanged(nameof(IsImmersiveActive));
        OnPropertyChanged(nameof(IsMusicFlatActive));
        _footsteps = s.GameFootsteps;
        OnPropertyChanged(nameof(Footsteps));
        OnPropertyChanged(nameof(FootstepsDisplay));
        _volumeTrimDb = s.GameTrimDb;
        OnPropertyChanged(nameof(VolumeTrimDb));
        OnPropertyChanged(nameof(VolumeTrimDisplay));
        GameLatencyP50Ms = s.GameRoute.EngineP50Ms;
        MicLatencyP50Ms = s.MicRoute.EngineP50Ms;
        MicDfnCpuPct = s.MicDfnCpuPct;

        EngineBrush = !s.Connected ? IdleBrush : ((s.GameRoute.HasError || s.MicRoute.HasError) ? ErrBrush : OkBrush);
        GameBrush = !s.GameRoute.Active ? (string.IsNullOrEmpty(s.GameRoute.LastError) ? IdleBrush : ErrBrush)
            : (s.GameRoute.HasError ? ErrBrush : (s.GameRoute.HasWarning ? WarnBrush : OkBrush));
        MicBrush = !s.MicRoute.Active ? (string.IsNullOrEmpty(s.MicRoute.LastError) ? IdleBrush : ErrBrush)
            : (s.MicRoute.HasError ? ErrBrush : (s.MicRoute.HasWarning ? WarnBrush : OkBrush));

        GameStatusText = s.GameRoute.Active
            ? (s.GameBypass ? "Activa (Bypass · sin efectos)" : $"Activa · p50 {s.GameRoute.EngineP50Ms:0.0} ms")
            : "Inactiva";
        GameDevicesText = s.GameRoute.Active
            ? $"{s.GameRoute.InputName} → {s.GameRoute.OutputName}"
            : "Ve a Ajustes / Rutas para elegir CABLE-A → Audífonos.";

        MicStatusText = s.MicRoute.Active
            ? (s.MicBypass ? "Activa (Bypass · sin efectos)" : $"Activa · p50 {s.MicRoute.EngineP50Ms:0.0} / p95 {s.MicRoute.EngineP95Ms:0.0} ms")
            : "Inactiva";
        MicDevicesText = s.MicRoute.Active
            ? $"{s.MicRoute.InputName} → {s.MicRoute.OutputName}"
            : "Ve a Ajustes / Rutas para elegir Mic físico → CABLE Input.";

        CleanModeLabel = s.MicCleanState switch
        {
            MicCleanState.Loading => "Cargando DFN3…",
            MicCleanState.Max => "Máxima (DeepFilterNet3)",
            MicCleanState.Failed => "Error al cargar DFN3 (en Estándar)",
            _ => "Estándar (RNNoise)"
        };

        if (!s.Connected)
            StatusSummary = "Motor desconectado";
        else if (s.GameRoute.HasError || s.MicRoute.HasError)
            StatusSummary = "Incidentes detectados";
        else if (s.GameRoute.Active && s.MicRoute.Active)
            StatusSummary = "Juego y voz operativos";
        else if (s.GameRoute.Active)
            StatusSummary = "Solo ruta de juego activa";
        else if (s.MicRoute.Active)
            StatusSummary = "Solo ruta de voz activa";
        else
            StatusSummary = "Motor listo · sin rutas activas";

        if (!string.IsNullOrEmpty(s.MicCleanError))
            AlertsText = s.MicCleanError;
        else if (!string.IsNullOrEmpty(s.GameRoute.LastError))
            AlertsText = $"Juego: {s.GameRoute.LastError}";
        else if (!string.IsNullOrEmpty(s.MicRoute.LastError))
            AlertsText = $"Voz: {s.MicRoute.LastError}";
        else if (s.GameRoute.HardGaps > 0 || s.MicRoute.Underruns > 0)
            AlertsText = $"Juego cortes: {s.GameRoute.HardGaps} · Voz underruns: {s.MicRoute.Underruns}";
        else
            AlertsText = "Sin errores ni advertencias.";
    }
}
