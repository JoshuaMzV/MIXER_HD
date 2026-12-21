using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Audio_HD.Core.Dsp;
using Audio_HD.Core.Microphone;
using Audio_HD.Core.Profiles;
using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.ViewModels;

/// <summary>
/// Estado y comandos de Voice Studio (única ruta procesada: Mic físico → AudioHD.Engine → CABLE Input).
/// </summary>
public sealed class VoiceViewModel : ViewModelBase
{
    private readonly IEngineService _engine;

    public VoiceViewModel(IEngineService engine)
    {
        _engine = engine;
        _engine.StateUpdated += (_, s) => ApplyConfirmedState(s);
        ToggleBypassCommand = new AsyncRelayCommand(() => _engine.SetBypassAsync("mic", !ConfirmedBypass));
        SetCleanStandardCommand = new AsyncRelayCommand(() => SetCleanModeAsync(false));
        SetCleanMaxCommand = new AsyncRelayCommand(() => SetCleanModeAsync(true));
        ApplyConfirmedState(_engine.CurrentState);
        RebuildCurve();
    }

    private bool _confirmedBypass;
    public bool ConfirmedBypass { get => _confirmedBypass; private set => SetProperty(ref _confirmedBypass, value); }

    private bool _confirmedEqEnabled = true;
    public bool ConfirmedEqEnabled { get => _confirmedEqEnabled; private set { if (SetProperty(ref _confirmedEqEnabled, value)) RebuildCurve(); } }

    private float _confirmedHighPassHz = 85f;
    private float _pendingHighPassHz = 85f;
    public float ConfirmedHighPassHz { get => _confirmedHighPassHz; private set => SetProperty(ref _confirmedHighPassHz, value); }
    public float PendingHighPassHz
    {
        get => _pendingHighPassHz;
        set
        {
            if (SetProperty(ref _pendingHighPassHz, value))
            {
                OnPropertyChanged(nameof(HighPassDisplay));
                OnPropertyChanged(nameof(IsEqPending));
                RebuildCurve();
            }
        }
    }
    public string HighPassDisplay => $"{_pendingHighPassHz:0} Hz";

    private float _confirmedBodyDb;
    private float _pendingBodyDb;
    public float ConfirmedBodyDb { get => _confirmedBodyDb; private set => SetProperty(ref _confirmedBodyDb, value); }
    public float PendingBodyDb
    {
        get => _pendingBodyDb;
        set
        {
            if (SetProperty(ref _pendingBodyDb, value))
            {
                OnPropertyChanged(nameof(BodyDisplay));
                OnPropertyChanged(nameof(IsEqPending));
                RebuildCurve();
            }
        }
    }
    public string BodyDisplay => $"{_pendingBodyDb:+0.#;-0.#;0} dB";

    private float _confirmedPresenceDb = 3f;
    private float _pendingPresenceDb = 3f;
    public float ConfirmedPresenceDb { get => _confirmedPresenceDb; private set => SetProperty(ref _confirmedPresenceDb, value); }
    public float PendingPresenceDb
    {
        get => _pendingPresenceDb;
        set
        {
            if (SetProperty(ref _pendingPresenceDb, value))
            {
                OnPropertyChanged(nameof(PresenceDisplay));
                OnPropertyChanged(nameof(IsEqPending));
                RebuildCurve();
            }
        }
    }
    public string PresenceDisplay => $"{_pendingPresenceDb:+0.#;-0.#;0} dB";

    public bool IsEqPending =>
        Math.Abs(_pendingHighPassHz - _confirmedHighPassHz) > 0.5f ||
        Math.Abs(_pendingBodyDb - _confirmedBodyDb) > 0.05f ||
        Math.Abs(_pendingPresenceDb - _confirmedPresenceDb) > 0.05f;

    private float _confirmedThresholdDb = -45f;
    private float _pendingThresholdDb = -45f;
    public float ConfirmedThresholdDb { get => _confirmedThresholdDb; private set => SetProperty(ref _confirmedThresholdDb, value); }
    public float PendingThresholdDb
    {
        get => _pendingThresholdDb;
        set
        {
            if (SetProperty(ref _pendingThresholdDb, value))
            {
                OnPropertyChanged(nameof(ThresholdDisplay));
                OnPropertyChanged(nameof(IsGatePending));
            }
        }
    }
    public bool IsGatePending => Math.Abs(_pendingThresholdDb - _confirmedThresholdDb) > 0.5f;
    public string ThresholdDisplay => $"{_pendingThresholdDb:0} dBFS";

    private MicCleanState _cleanState = MicCleanState.Standard;
    public MicCleanState CleanState
    {
        get => _cleanState;
        private set
        {
            if (SetProperty(ref _cleanState, value))
            {
                OnPropertyChanged(nameof(CleanStateDisplay));
                OnPropertyChanged(nameof(IsStandardCleanActive));
                OnPropertyChanged(nameof(IsMaxCleanActive));
            }
        }
    }

    public bool IsStandardCleanActive => _cleanState == MicCleanState.Standard || _cleanState == MicCleanState.Failed;
    public bool IsMaxCleanActive => _cleanState == MicCleanState.Max || _cleanState == MicCleanState.Loading;

    public string CleanStateDisplay => _cleanState switch
    {
        MicCleanState.Loading => "Cargando limpieza máxima…",
        MicCleanState.Max => "Limpieza máxima activa",
        MicCleanState.Failed => "Error al cargar limpieza máxima (usando normal)",
        _ => "Limpieza normal activa"
    };

    private string _cleanError = "";
    public string CleanError { get => _cleanError; private set => SetProperty(ref _cleanError, value); }

    private string _physicalInputName = "No iniciada";
    public string PhysicalInputName { get => _physicalInputName; private set => SetProperty(ref _physicalInputName, value); }

    private string _virtualOutputName = "CABLE Input (VB-Audio Virtual Cable)";
    public string VirtualOutputName { get => _virtualOutputName; private set => SetProperty(ref _virtualOutputName, value); }

    private string _discordDeviceName = "CABLE Output (VB-Audio Virtual Cable)";
    public string DiscordDeviceName { get => _discordDeviceName; private set => SetProperty(ref _discordDeviceName, value); }

    private float _algoLatencyMs = 23.0f;
    public float AlgoLatencyMs { get => _algoLatencyMs; private set => SetProperty(ref _algoLatencyMs, value); }

    private float _dfnCpuPct;
    public float DfnCpuPct { get => _dfnCpuPct; private set => SetProperty(ref _dfnCpuPct, value); }

    private PointCollection _eqCurvePoints = new();
    public PointCollection EqCurvePoints { get => _eqCurvePoints; private set => SetProperty(ref _eqCurvePoints, value); }

    // El compresor de MicPipeline aún usa valores fijos (-20 dB, 3:1)
    public bool IsCompressorThresholdConfigurable => false;

    public AsyncRelayCommand ToggleBypassCommand { get; }
    public AsyncRelayCommand SetCleanStandardCommand { get; }
    public AsyncRelayCommand SetCleanMaxCommand { get; }

    public Task<bool> SetEqEnabledAsync(bool enabled) => _engine.SetBoolParamAsync("mic", "eq_enabled", enabled);
    public Task<bool> SetHighPassHzAsync(float hz) => _engine.SetParamAsync("mic", "highpass_hz", hz);
    public Task<bool> SetBodyDbAsync(float db) => _engine.SetParamAsync("mic", "body_db", db);
    public Task<bool> SetPresenceDbAsync(float db) => _engine.SetParamAsync("mic", "presence_db", db);
    public Task<bool> SetGateThresholdDbAsync(float db) => _engine.SetParamAsync("mic", "threshold", db);
    public Task<bool> SetCleanModeAsync(bool max) => _engine.SetStringParamAsync("mic", "mic_clean_mode", max ? "max" : "standard");

    private void RebuildCurve()
    {
        const int segments = 64;
        var points = new PointCollection(segments + 1);
        for (int i = 0; i <= segments; i++)
        {
            double fraction = i / (double)segments;
            double frequency = 50 * Math.Pow(240, fraction);
            double db = _confirmedEqEnabled
                ? DspEngine.CalculateHighPassGain(frequency, _pendingHighPassHz)
                    + DspEngine.CalculatePeakingGain(frequency, VoiceEqSettings.BodyHz, _pendingBodyDb, VoiceEqSettings.BodyQ)
                    + DspEngine.CalculatePeakingGain(frequency, VoiceEqSettings.PresenceHz, _pendingPresenceDb, VoiceEqSettings.PresenceQ)
                : 0;
            points.Add(new Point(fraction * 400, 22 - db * 2.25));
        }
        points.Freeze();
        EqCurvePoints = points;
    }

    public void ApplyConfirmedState(ConfirmedEngineState s)
    {
        ConfirmedBypass = s.MicBypass;
        ConfirmedEqEnabled = s.MicEqEnabled;
        ConfirmedHighPassHz = s.MicHighPassHz;
        _pendingHighPassHz = s.MicHighPassHz;
        OnPropertyChanged(nameof(PendingHighPassHz));
        OnPropertyChanged(nameof(HighPassDisplay));
        ConfirmedBodyDb = s.MicBodyDb;
        _pendingBodyDb = s.MicBodyDb;
        OnPropertyChanged(nameof(PendingBodyDb));
        OnPropertyChanged(nameof(BodyDisplay));
        ConfirmedPresenceDb = s.MicPresenceDb;
        _pendingPresenceDb = s.MicPresenceDb;
        OnPropertyChanged(nameof(PendingPresenceDb));
        OnPropertyChanged(nameof(PresenceDisplay));
        OnPropertyChanged(nameof(IsEqPending));
        ConfirmedThresholdDb = s.MicThresholdDb;
        _pendingThresholdDb = s.MicThresholdDb;
        OnPropertyChanged(nameof(PendingThresholdDb));
        OnPropertyChanged(nameof(ThresholdDisplay));
        OnPropertyChanged(nameof(IsGatePending));
        RebuildCurve();
        CleanState = s.MicCleanState;
        CleanError = s.MicCleanError;
        AlgoLatencyMs = s.MicRoute.AlgoLatencyMs > 0 ? s.MicRoute.AlgoLatencyMs : s.MicModeLatencyMs;
        DfnCpuPct = s.MicDfnCpuPct;
        PhysicalInputName = s.MicRoute.Active && !string.IsNullOrWhiteSpace(s.MicRoute.InputName)
            ? s.MicRoute.InputName : "No iniciada (configurar en Rutas)";
        VirtualOutputName = s.MicRoute.Active && !string.IsNullOrWhiteSpace(s.MicRoute.OutputName)
            ? s.MicRoute.OutputName : "CABLE Input (VB-Audio Virtual Cable)";
        DiscordDeviceName = VirtualOutputName.Replace("Input", "Output", StringComparison.OrdinalIgnoreCase);
    }
}
