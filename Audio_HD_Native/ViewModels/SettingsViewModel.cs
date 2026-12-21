using System.Collections.Generic;
using System.Threading.Tasks;
using Audio_HD.Core.Engine;
using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.ViewModels;

/// <summary>
/// Configuración de dispositivos, rutas virtuales, diagnóstico y latencia.
/// </summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private readonly IEngineService _engine;
    private readonly IDeviceService _devices;
    private readonly SettingsService _settings;

    public SettingsViewModel(IEngineService engine, IDeviceService devices, SettingsService settings)
    {
        _engine = engine;
        _devices = devices;
        _settings = settings;
        _engine.StateUpdated += (_, s) => ApplyConfirmedState(s);
        _devices.DevicesChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CaptureDevices));
            OnPropertyChanged(nameof(RenderDevices));
        };
        RefreshDevicesCommand = new AsyncRelayCommand(() => _devices.RefreshAsync());
        ApplyConfirmedState(_engine.CurrentState);
    }

    public IReadOnlyList<EngineDeviceInfo> CaptureDevices => _devices.CaptureDevices;
    public IReadOnlyList<EngineDeviceInfo> RenderDevices => _devices.RenderDevices;
    public AsyncRelayCommand RefreshDevicesCommand { get; }

    private string _gameHealthText = "Inactiva";
    public string GameHealthText { get => _gameHealthText; private set => SetProperty(ref _gameHealthText, value); }

    private string _micHealthText = "Inactiva";
    public string MicHealthText { get => _micHealthText; private set => SetProperty(ref _micHealthText, value); }

    private uint _physicalCpuCores;
    public uint PhysicalCpuCores { get => _physicalCpuCores; private set => SetProperty(ref _physicalCpuCores, value); }

    public Task<bool> RefreshDevicesAsync() => _devices.RefreshAsync();

    public void SaveUiSettings(UiSettingsModel model) => _settings.Save(model);
    public UiSettingsModel LoadUiSettings() => _settings.Load();

    public void ApplyConfirmedState(ConfirmedEngineState s)
    {
        PhysicalCpuCores = s.PhysicalCpuCores;
        GameHealthText = s.GameRoute.Active
            ? $"{s.GameRoute.DeviceState} · p50 {s.GameRoute.EngineP50Ms:0.0} ms · ocult {s.GameRoute.ConcealedEvents} · cortes {s.GameRoute.HardGaps}"
            : (string.IsNullOrEmpty(s.GameRoute.LastError) ? "Inactiva" : s.GameRoute.LastError);
        MicHealthText = s.MicRoute.Active
            ? $"{s.MicRoute.DeviceState} · p50 {s.MicRoute.EngineP50Ms:0.0} / p95 {s.MicRoute.EngineP95Ms:0.0} ms · underruns {s.MicRoute.Underruns}"
            : (string.IsNullOrEmpty(s.MicRoute.LastError) ? "Inactiva" : s.MicRoute.LastError);
    }
}
