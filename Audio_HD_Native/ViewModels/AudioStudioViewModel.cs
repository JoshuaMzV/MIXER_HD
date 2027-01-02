using System;
using System.Threading.Tasks;
using System.Windows.Media;
using Audio_HD.Core.Engine;
using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.ViewModels;

public enum StudioChannel
{
    Game,
    Microphone,
    Master
}

/// <summary>
/// ViewModel coordinador de SONDA Audio Studio (Entregable A).
/// Reutiliza HomeViewModel, GamingViewModel, VoiceViewModel y EngineService como fuente única de verdad.
/// </summary>
public sealed class AudioStudioViewModel : ViewModelBase
{
    private static readonly Brush OkBrush = Freeze(new SolidColorBrush(Color.FromRgb(65, 200, 110)));
    private static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(235, 175, 45)));
    private static readonly Brush ErrBrush = Freeze(new SolidColorBrush(Color.FromRgb(220, 60, 60)));
    private static readonly Brush IdleBrush = Freeze(new SolidColorBrush(Color.FromRgb(102, 102, 102)));
    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    private readonly IEngineService _engine;

    public AudioStudioViewModel(IEngineService engine, HomeViewModel home, GamingViewModel gaming, VoiceViewModel voice)
    {
        _engine = engine;
        Home = home;
        Gaming = gaming;
        Voice = voice;

        SelectGameCommand = new RelayCommand(() => SelectedChannel = StudioChannel.Game);
        SelectMicCommand = new RelayCommand(() => SelectedChannel = StudioChannel.Microphone);
        SelectMasterCommand = new RelayCommand(() => SelectedChannel = StudioChannel.Master);

        _engine.StateUpdated += (_, s) => ApplyState(s);
        ApplyState(_engine.CurrentState);
    }

    public HomeViewModel Home { get; }
    public GamingViewModel Gaming { get; }
    public VoiceViewModel Voice { get; }

    public RelayCommand SelectGameCommand { get; }
    public RelayCommand SelectMicCommand { get; }
    public RelayCommand SelectMasterCommand { get; }

    private StudioChannel _selectedChannel = StudioChannel.Game;
    public StudioChannel SelectedChannel
    {
        get => _selectedChannel;
        set
        {
            if (SetProperty(ref _selectedChannel, value))
            {
                OnPropertyChanged(nameof(IsGameSelected));
                OnPropertyChanged(nameof(IsMicSelected));
                OnPropertyChanged(nameof(IsMasterSelected));
                OnPropertyChanged(nameof(SelectedChannelTitle));
                OnPropertyChanged(nameof(SelectedLatencyText));
            }
        }
    }

    public bool IsGameSelected => _selectedChannel == StudioChannel.Game;
    public bool IsMicSelected => _selectedChannel == StudioChannel.Microphone;
    public bool IsMasterSelected => _selectedChannel == StudioChannel.Master;
    public string SelectedChannelTitle => _selectedChannel switch
    {
        StudioChannel.Game => "JUEGO · GameChain C++20",
        StudioChannel.Microphone => "MICRÓFONO · VoiceChain C++20",
        _ => "MASTER · Salida general"
    };

    // Barra superior
    private string _engineStatusLabel = "Desconectado";
    public string EngineStatusLabel { get => _engineStatusLabel; private set => SetProperty(ref _engineStatusLabel, value); }

    private Brush _engineStatusBrush = IdleBrush;
    public Brush EngineStatusBrush { get => _engineStatusBrush; private set => SetProperty(ref _engineStatusBrush, value); }

    private string _outputDeviceLabel = "Sin salida activa";
    public string OutputDeviceLabel { get => _outputDeviceLabel; private set => SetProperty(ref _outputDeviceLabel, value); }

    private string _micInputDeviceLabel = "Sin micrófono";
    public string MicInputDeviceLabel { get => _micInputDeviceLabel; private set => SetProperty(ref _micInputDeviceLabel, value); }

    private bool _isGameMuted;
    public bool IsGameMuted { get => _isGameMuted; set => SetProperty(ref _isGameMuted, value); }
    private float _gameTrimBeforeMute;

    private bool _isMicMuted;
    public bool IsMicMuted { get => _isMicMuted; set => SetProperty(ref _isMicMuted, value); }
    private float _micTrimBeforeMute;

    public Task<bool> ToggleGameMuteAsync(bool mute)
    {
        IsGameMuted = mute;
        if (mute)
        {
            _gameTrimBeforeMute = Home.VolumeTrimDb;
            return Home.CommitVolumeTrimAsync(-12f);
        }
        return Home.CommitVolumeTrimAsync(_gameTrimBeforeMute);
    }

    public Task<bool> ToggleMicMuteAsync(bool mute)
    {
        IsMicMuted = mute;
        if (mute)
        {
            _micTrimBeforeMute = _micTrimDb;
            return CommitMicTrimAsync(-12f);
        }
        return CommitMicTrimAsync(_micTrimBeforeMute);
    }

    private string _latencySummary = "— ms";
    public string LatencySummary { get => _latencySummary; private set => SetProperty(ref _latencySummary, value); }

    private string _errorBannerText = "";
    public string ErrorBannerText { get => _errorBannerText; private set => SetProperty(ref _errorBannerText, value); }

    private bool _hasErrorBanner;
    public bool HasErrorBanner { get => _hasErrorBanner; private set => SetProperty(ref _hasErrorBanner, value); }

    public string SelectedLatencyText => IsGameSelected
        ? (Home.GameActive ? $"p50 {Home.GameLatencyP50Ms:0.0} ms" : "Inactiva")
        : (Home.MicActive ? $"p50 {Home.MicLatencyP50Ms:0.0} ms · algo {Voice.AlgoLatencyMs:0.0} ms" : "Inactiva");

    // Trim de micrófono (mezclador inferior real)
    private float _micTrimDb;
    public float MicTrimDb
    {
        get => _micTrimDb;
        set
        {
            if (SetProperty(ref _micTrimDb, value))
                OnPropertyChanged(nameof(MicTrimDisplay));
        }
    }
    public string MicTrimDisplay => $"{_micTrimDb:+0.0;-0.0;0.0} dB";

    // Medidores en vivo desde memoria compartida (sin redibujo costoso)
    private double _gameInPeak;
    public double GameInPeak { get => _gameInPeak; private set => SetProperty(ref _gameInPeak, value); }

    private double _gameOutPeak;
    public double GameOutPeak { get => _gameOutPeak; private set => SetProperty(ref _gameOutPeak, value); }

    private double _gameGrDb;
    public double GameGrDb { get => _gameGrDb; private set => SetProperty(ref _gameGrDb, value); }

    private double _micInPeak;
    public double MicInPeak { get => _micInPeak; private set => SetProperty(ref _micInPeak, value); }

    private double _micOutPeak;
    public double MicOutPeak { get => _micOutPeak; private set => SetProperty(ref _micOutPeak, value); }

    private double _micGrDb;
    public double MicGrDb { get => _micGrDb; private set => SetProperty(ref _micGrDb, value); }

    public Task<bool> CommitMicTrimAsync(float db) => _engine.SetParamAsync("mic", "trim", db);

    public void UpdateMeters(in SharedMetersData m)
    {
        GameInPeak = Math.Clamp(Math.Max(m.GameInputPeakL, m.GameInputPeakR), 0f, 1f);
        GameOutPeak = Math.Clamp(Math.Max(m.GameOutputPeakL, m.GameOutputPeakR), 0f, 1f);
        GameGrDb = Math.Clamp(m.GameGainReductionDb, 0f, 24f);
        MicInPeak = Math.Clamp(m.MicInputPeak, 0f, 1f);
        MicOutPeak = Math.Clamp(m.MicOutputPeak, 0f, 1f);
        MicGrDb = Math.Clamp(m.MicGainReductionDb, 0f, 24f);
    }

    public void ApplyState(ConfirmedEngineState s)
    {
        _micTrimDb = s.MicTrimDb;
        OnPropertyChanged(nameof(MicTrimDb));
        OnPropertyChanged(nameof(MicTrimDisplay));

        if (!s.Connected)
        {
            EngineStatusLabel = "Motor desconectado";
            EngineStatusBrush = IdleBrush;
        }
        else if (s.GameRoute.HasError || s.MicRoute.HasError)
        {
            EngineStatusLabel = "Con advertencias";
            EngineStatusBrush = ErrBrush;
        }
        else if (s.GameRoute.HasWarning || s.MicRoute.HasWarning)
        {
            EngineStatusLabel = "Recuperando";
            EngineStatusBrush = WarnBrush;
        }
        else
        {
            EngineStatusLabel = "En línea";
            EngineStatusBrush = OkBrush;
        }

        OutputDeviceLabel = s.GameRoute.Active && !string.IsNullOrWhiteSpace(s.GameRoute.OutputName)
            ? s.GameRoute.OutputName
            : "Sin salida de juego";

        string micRaw = s.MicRoute.InputName ?? "";
        if (string.IsNullOrWhiteSpace(micRaw))
        {
            MicInputDeviceLabel = "Sin micrófono";
        }
        else
        {
            string cleaned = micRaw.Replace("Micrófono (", "").TrimEnd(')').Trim();
            MicInputDeviceLabel = cleaned.Length > 20 ? cleaned[..20] : cleaned;
        }

        LatencySummary = (s.GameRoute.Active, s.MicRoute.Active) switch
        {
            (true, true) => $"G {s.GameRoute.EngineP50Ms:0.0} ms · M {s.MicRoute.EngineP50Ms:0.0} ms",
            (true, false) => $"Juego {s.GameRoute.EngineP50Ms:0.0} ms",
            (false, true) => $"Mic {s.MicRoute.EngineP50Ms:0.0} ms",
            _ => "— ms"
        };

        string err = !string.IsNullOrEmpty(s.MicCleanError) ? s.MicCleanError
            : !string.IsNullOrEmpty(s.GameRoute.LastError) ? s.GameRoute.LastError
            : !string.IsNullOrEmpty(s.MicRoute.LastError) ? s.MicRoute.LastError
            : (s.GameRoute.RecentCuts > 0 || s.MicRoute.RecentCuts > 0)
                ? $"Juego: {s.GameRoute.CutsText} · Micrófono: {s.MicRoute.CutsText}"
                : "";
        ErrorBannerText = err;
        HasErrorBanner = !string.IsNullOrEmpty(err);

        OnPropertyChanged(nameof(SelectedLatencyText));
    }
}
