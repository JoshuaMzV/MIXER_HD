using System.Collections.Generic;
using System.Threading.Tasks;
using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.ViewModels;

/// <summary>
/// Estado y comandos de Gaming Audio. Separa controles conectados al motor C++
/// de los controles todavía no disponibles en el DSP (sin cambios falsos).
/// </summary>
public sealed class GamingViewModel : ViewModelBase
{
    private readonly IEngineService _engine;
    private readonly IPresetService _presets;

    public GamingViewModel(IEngineService engine, IPresetService presets)
    {
        _engine = engine;
        _presets = presets;
        _engine.StateUpdated += (_, s) => ApplyConfirmedState(s);
        ApplyPresetCommand = new AsyncRelayCommand(p => p is string name ? _presets.LoadEnginePresetAsync(name) : Task.FromResult(false));
        ToggleBypassCommand = new AsyncRelayCommand(() => _engine.SetBypassAsync("game", !ConfirmedBypass));
        ApplyConfirmedState(_engine.CurrentState);
    }

    public IReadOnlyList<string> AvailablePresets => _presets.AvailableEnginePresets;

    // Controles reales conectados al motor C++
    private string _confirmedPreset = "competitive-fps";
    public string ConfirmedPreset
    {
        get => _confirmedPreset;
        private set
        {
            if (SetProperty(ref _confirmedPreset, value))
            {
                OnPropertyChanged(nameof(ConfirmedPresetDisplayName));
                OnPropertyChanged(nameof(IsCompetitiveActive));
                OnPropertyChanged(nameof(IsImmersiveActive));
                OnPropertyChanged(nameof(IsMusicFlatActive));
            }
        }
    }
    public string ConfirmedPresetDisplayName => _presets.GetDisplayName(_confirmedPreset);
    public bool IsCompetitiveActive => string.Equals(_confirmedPreset, "competitive-fps", StringComparison.OrdinalIgnoreCase);
    public bool IsImmersiveActive => string.Equals(_confirmedPreset, "immersive", StringComparison.OrdinalIgnoreCase);
    public bool IsMusicFlatActive => string.Equals(_confirmedPreset, "music-flat", StringComparison.OrdinalIgnoreCase);

    private bool _confirmedBypass;
    public bool ConfirmedBypass { get => _confirmedBypass; private set => SetProperty(ref _confirmedBypass, value); }

    private float _confirmedFootsteps = 50f;
    public float ConfirmedFootsteps { get => _confirmedFootsteps; private set => SetProperty(ref _confirmedFootsteps, value); }

    private float _pendingFootsteps = 50f;
    public float PendingFootsteps
    {
        get => _pendingFootsteps;
        set
        {
            if (SetProperty(ref _pendingFootsteps, value))
                OnPropertyChanged(nameof(IsFootstepsPending));
        }
    }

    public bool IsFootstepsPending => System.Math.Abs(_pendingFootsteps - _confirmedFootsteps) > 0.05f;

    // Controles aún no conectados al DSP nativo (se declaran honestamente como no disponibles)
    public bool IsGunshotsControlAvailable => false;
    public bool IsLowCutControlAvailable => false;
    public bool IsSpatialHrtfAvailable => false;
    public string SpatialAvailabilityNote => "Pendiente de integración HRTF (F5). Estéreo se mantiene sin virtualización falsa.";

    public AsyncRelayCommand ApplyPresetCommand { get; }
    public AsyncRelayCommand ToggleBypassCommand { get; }

    public async Task<bool> CommitFootstepsAsync(float value)
    {
        PendingFootsteps = value;
        return await _engine.SetParamAsync("game", "footsteps", value).ConfigureAwait(false);
    }

    public void ApplyConfirmedState(ConfirmedEngineState s)
    {
        ConfirmedPreset = s.Preset;
        ConfirmedBypass = s.GameBypass;
        ConfirmedFootsteps = s.GameFootsteps;
        _pendingFootsteps = s.GameFootsteps;
        OnPropertyChanged(nameof(PendingFootsteps));
        OnPropertyChanged(nameof(IsFootstepsPending));
    }
}
