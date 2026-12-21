using Audio_HD.Models;
using Audio_HD.Services;

namespace Audio_HD.ViewModels;

/// <summary>
/// ViewModel principal que coordina navegación modular y la fuente única de estado del motor.
/// </summary>
public sealed class MainViewModel : ViewModelBase
{
    public MainViewModel(IEngineService engine, IDeviceService devices, IPresetService presets, SettingsService settings)
    {
        Engine = engine;
        Devices = devices;
        Presets = presets;
        SettingsStore = settings;

        Home = new HomeViewModel(engine, presets);
        Gaming = new GamingViewModel(engine, presets);
        Voice = new VoiceViewModel(engine);
        Mixer = new MixerViewModel();
        Capture = new CaptureViewModel();
        Settings = new SettingsViewModel(engine, devices, settings);
        Studio = new AudioStudioViewModel(engine, Home, Gaming, Voice);
        Navigation = new NavigationService();
        Capabilities = new FeatureCapabilityService();
        Shell = new ShellViewModel(Navigation, engine, presets, Capabilities);

        NavigateCommand = new RelayCommand(p =>
        {
            if (p is NavigationSection section) CurrentSection = section;
        });

        engine.StateUpdated += (_, s) =>
        {
            IsEngineConnected = s.Connected;
            OnPropertyChanged(nameof(CurrentState));
        };
    }

    public IEngineService Engine { get; }
    public IDeviceService Devices { get; }
    public IPresetService Presets { get; }
    public SettingsService SettingsStore { get; }

    public HomeViewModel Home { get; }
    public GamingViewModel Gaming { get; }
    public VoiceViewModel Voice { get; }
    public MixerViewModel Mixer { get; }
    public CaptureViewModel Capture { get; }
    public SettingsViewModel Settings { get; }
    public AudioStudioViewModel Studio { get; }
    public INavigationService Navigation { get; }
    public IFeatureCapabilityService Capabilities { get; }
    public ShellViewModel Shell { get; }

    public RelayCommand NavigateCommand { get; }
    public ConfirmedEngineState CurrentState => Engine.CurrentState;

    private NavigationSection _currentSection = NavigationSection.Signal;
    public NavigationSection CurrentSection
    {
        get => _currentSection;
        set => SetProperty(ref _currentSection, value);
    }

    private bool _isEngineConnected;
    public bool IsEngineConnected
    {
        get => _isEngineConnected;
        private set => SetProperty(ref _isEngineConnected, value);
    }
}
