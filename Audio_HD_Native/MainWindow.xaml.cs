using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Audio_HD.Core.Apo;
using Audio_HD.Core.AudioSession;
using Audio_HD.Core.Detector;
using Audio_HD.Core.Dsp;
using Audio_HD.Core.Engine;
using Audio_HD.Core.Microphone;
using Audio_HD.Core.Native;
using Audio_HD.Core.Profiles;
using Audio_HD.Models;
using Audio_HD.Services;
using Audio_HD.ViewModels;
using WinForms = System.Windows.Forms;

namespace Audio_HD
{
    public partial class MainWindow : Window
    {
        private ProfileManager? _profileManager;
        private ApoManager? _apoManager;
        private EngineClient? _engineClient;
        private readonly EngineService _engineService = new();
        private readonly DeviceService _deviceService;
        private readonly PresetService _presetService;
        private readonly SettingsService _settingsService = new();
        internal MainViewModel ViewModel { get; }
        private WinForms.NotifyIcon? _trayIcon;
        private bool _allowExit = false;
        private GameProcessWatcher? _watcher;
        private readonly WindowsAudioSessionManager _sessionManager = new();
        private readonly RealtimeRtaAnalyzer _rtaAnalyzer = new();
        private readonly float[] _rtaBands64 = new float[RealtimeRtaAnalyzer.BandCount];
        private readonly float[] _rtaBands24 = new float[24];

        private List<AudioDeviceItem> _audioDevices = new();
        private bool _isUpdatingUi = true;
        private bool _isBypassed = false;
        private string _currentSelectedDeviceId = "all";
        private string _currentTab = "01_SEÑAL";
        private const string MicrophoneTab = "04_MICROFONO";
        private MicrophoneCaptureService? _microphone;
        private DispatcherTimer? _microphoneTimer;
        private int _quantumRequest;
        private string? _microphoneCommandError;
        private bool _microphonePlayingProcessed;

        // Manual Game Process Override: null = Auto-Detect
        private string? _manualSelectedProcessName = null;

        // Mixer Channel Volumes (0-100) & Mute
        private readonly Dictionary<string, int> _channelVolumes = new();
        private readonly Dictionary<string, bool> _channelMuted = new();
        private readonly Dictionary<string, double> _channelSmoothedPeaks = new();

        // Macro Dials State
        private readonly Dictionary<string, int> _macroValues = new();
        private readonly Dictionary<string, bool> _macroEnabled = new()
        {
            { "Footsteps", true },
            { "Gunshots", true },
            { "Jumpscare", true },
            { "Bass", true },
            { "Spatial", true }
        };
        private Canvas? _activeDraggingDial = null;
        private Point _dialDragStartPos;
        private int _dialDragStartVal;

        // Mixer X-Touch Knobs Dragging State
        private Canvas? _activeDraggingMixerKnob = null;
        private Point _mixerKnobDragStartPos;
        private int _mixerKnobDragStartVal;

        // 3D Spatial Sphere Angles & Dragging State
        private double _sphereRotX = 22.0;
        private double _sphereRotY = 38.0;
        private bool _isDraggingSphere = false;
        private Point _sphereDragStartPos;
        private double _sphereDragStartX;
        private double _sphereDragStartY;

        // Real-Time Timers
        private DispatcherTimer? _vuTimer;
        private DispatcherTimer? _clockTimer;
        private DateTime _sessionStartTime = DateTime.Now;

        // Frozen Brushes (Zero allocation in hot path)
        private static readonly SolidColorBrush BrushBgDark = (SolidColorBrush)Application.Current.FindResource("BgDark");
        private static readonly SolidColorBrush BrushBgMain = (SolidColorBrush)Application.Current.FindResource("BgMain");
        private static readonly SolidColorBrush BrushBorderDark = (SolidColorBrush)Application.Current.FindResource("BorderDark");
        private static readonly SolidColorBrush BrushBorderLight = (SolidColorBrush)Application.Current.FindResource("BorderLight");
        private static readonly SolidColorBrush BrushAccentOrange = (SolidColorBrush)Application.Current.FindResource("AccentOrange");
        private static readonly SolidColorBrush BrushAccentOrangeGlow = new(Color.FromArgb(140, 255, 152, 104));
        private static readonly SolidColorBrush BrushTextDark = (SolidColorBrush)Application.Current.FindResource("TextDark");
        private static readonly SolidColorBrush BrushTextMuted = (SolidColorBrush)Application.Current.FindResource("TextMuted");
        private static readonly SolidColorBrush BrushTextDim = (SolidColorBrush)Application.Current.FindResource("TextDim");
        private static readonly SolidColorBrush BrushTextWhite = (SolidColorBrush)Application.Current.FindResource("TextWhite");
        private static readonly SolidColorBrush BrushLedOff = new(Color.FromRgb(40, 40, 36));
        private static readonly SolidColorBrush BrushLedOnComp = new(Color.FromRgb(0, 200, 255));
        private static readonly SolidColorBrush BrushLedOnPeak = new(Color.FromRgb(255, 170, 0));
        private static readonly SolidColorBrush BrushLedOnClip = new(Color.FromRgb(255, 30, 0));

        // Digital Ladder Meter Brushes (Behringer X-Touch Style)
        private static readonly SolidColorBrush BrushMeterGreenLit = new(Color.FromRgb(0, 230, 118));
        private static readonly SolidColorBrush BrushMeterGreenDim = new(Color.FromRgb(10, 42, 20));
        private static readonly SolidColorBrush BrushMeterYellowLit = new(Color.FromRgb(255, 214, 0));
        private static readonly SolidColorBrush BrushMeterYellowDim = new(Color.FromRgb(51, 42, 0));
        private static readonly SolidColorBrush BrushMeterRedLit = new(Color.FromRgb(255, 23, 68));
        private static readonly SolidColorBrush BrushMeterRedDim = new(Color.FromRgb(56, 10, 10));

        static MainWindow()
        {
            BrushBgDark.Freeze();
            BrushBgMain.Freeze();
            BrushBorderDark.Freeze();
            BrushBorderLight.Freeze();
            BrushAccentOrange.Freeze();
            BrushAccentOrangeGlow.Freeze();
            BrushTextDark.Freeze();
            BrushTextMuted.Freeze();
            BrushTextDim.Freeze();
            BrushTextWhite.Freeze();
            BrushLedOff.Freeze();
            BrushLedOnComp.Freeze();
            BrushLedOnPeak.Freeze();
            BrushLedOnClip.Freeze();

            BrushMeterGreenLit.Freeze();
            BrushMeterGreenDim.Freeze();
            BrushMeterYellowLit.Freeze();
            BrushMeterYellowDim.Freeze();
            BrushMeterRedLit.Freeze();
            BrushMeterRedDim.Freeze();
        }

        public MainWindow()
        {
            _isUpdatingUi = true;
            _deviceService = new DeviceService(_engineService);
            _presetService = new PresetService(_engineService);
            ViewModel = new MainViewModel(_engineService, _deviceService, _presetService, _settingsService);
            ViewModel.Shell.ClipsActionRequested += (_, action) => _ = HandleClipsActionAsync(action);
            StartClipsProcessIfNeeded();
            StartClipsMonitorTimer();
            RefreshSavedClipsList();
            _ = RefreshClipsAudioDevicesAsync();
            _engineService.StateUpdated += (_, s) =>
            {
                lock (_cachedStateLock)
                {
                    var gInfo = new RouteHealthInfo(
                        s.GameRoute.Active, s.GameRoute.InputName, s.GameRoute.OutputName,
                        s.GameRoute.InputId, s.GameRoute.OutputId, s.GameRoute.Underruns,
                        s.GameRoute.HardGaps, s.GameRoute.ConcealedEvents, s.GameRoute.EngineP50Ms,
                        s.GameRoute.EngineP95Ms, s.GameRoute.ReservePercentile, s.GameRoute.ReserveMs,
                        s.GameRoute.DeviceState, s.GameRoute.LastError);
                    var mInfo = new RouteHealthInfo(
                        s.MicRoute.Active, s.MicRoute.InputName, s.MicRoute.OutputName,
                        s.MicRoute.InputId, s.MicRoute.OutputId, s.MicRoute.Underruns,
                        s.MicRoute.HardGaps, s.MicRoute.ConcealedEvents, s.MicRoute.EngineP50Ms,
                        s.MicRoute.EngineP95Ms, s.MicRoute.ReservePercentile, s.MicRoute.ReserveMs,
                        s.MicRoute.DeviceState, s.MicRoute.LastError);
                    _cachedEngineState = (true, s.GameBypass, s.Preset, gInfo, mInfo, s.GameFootsteps);
                }
                if (s.Connected && CmbClipsGameAudio != null && CmbClipsGameAudio.ItemsSource == null)
                {
                    Dispatcher.BeginInvoke(() => _ = RefreshClipsAudioDevicesAsync());
                }
            };
            InitializeComponent();
            DataContext = ViewModel;
            var workArea = SystemParameters.WorkArea;
            Width = Math.Min(Width, workArea.Width);
            Height = Math.Min(Height, workArea.Height);
            SizeChanged += (_, e) =>
            {
                double scale = Math.Min(1, Math.Min(e.NewSize.Width / 1100, e.NewSize.Height / 730));
                if (scale > 0 && ConsoleScale.ScaleX != scale)
                    ConsoleScale.ScaleX = ConsoleScale.ScaleY = scale;
            };

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string profilesDir = System.IO.Path.Combine(baseDir, "Profiles");
                if (!Directory.Exists(profilesDir))
                {
                    profilesDir = System.IO.Path.Combine(baseDir, "..", "..", "..", "Profiles");
                    if (!Directory.Exists(profilesDir))
                    {
                        profilesDir = System.IO.Path.Combine(baseDir, "..", "profiles");
                    }
                    if (!Directory.Exists(profilesDir))
                    {
                        profilesDir = System.IO.Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "Audio_HD",
                            "profiles");
                    }
                }

                _profileManager = new ProfileManager(profilesDir);
                _apoManager = new ApoManager();
                _watcher = new GameProcessWatcher(_profileManager, 1000);

                _watcher.ProcessDetected += OnWatcherProcessDetected;
                _watcher.Start();

                InitChannelStates();
                PopulateAudioDevices();
                RefreshGameProcessSelector();
                UpdateUiFromActiveProfile();
                SyncRealVolumeStates();

                InitRealAudioMeterTimer();
                InitClockTimer();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error iniciando SONDA · MK I:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isUpdatingUi = false;
            }

            ViewModel.Navigation.SectionChanged += (_, section) =>
            {
                string target = section switch
                {
                    ShellSection.Dashboard => "00_STUDIO",
                    ShellSection.Mixer => "03_MIXER",
                    ShellSection.Clips => "08_CLIPS",
                    ShellSection.Routes => "06_RUTAS",
                    ShellSection.Settings => "05_AJUSTES",
                    _ => "00_STUDIO"
                };
                Dispatcher.Invoke(() => SwitchTab(target));
            };
            this.Loaded += (s, e) =>
            {
                ViewAudioStudio.NavigationRequested += (_, tag) =>
                {
                    switch (tag)
                    {
                        case "03_MIXER": ViewModel.Navigation.NavigateTo(ShellSection.Mixer); break;
                        case "08_CLIPS": ViewModel.Navigation.NavigateTo(ShellSection.Clips); break;
                        case "06_RUTAS": ViewModel.Navigation.NavigateTo(ShellSection.Routes); break;
                        case "05_AJUSTES": ViewModel.Navigation.NavigateTo(ShellSection.Settings); break;
                        default: SwitchTab(tag); break;
                    }
                };
                ViewNextHome.NavigationRequested += (_, tag) => SwitchTab(tag);
                ViewNextGaming.NavigationRequested += (_, tag) => SwitchTab(tag);
                ViewNextVoice.NavigationRequested += (_, tag) => SwitchTab(tag);
                ViewNextMixer.NavigationRequested += (_, tag) => SwitchTab(tag);
                SwitchTab("00_STUDIO");
                InitTrayIcon();
                EnsureEngineConnected();
                InitEngineWatchdog();
                RedrawAllDials();
                RedrawMasterPlot();
                RedrawFlowResponseCurve();
                RedrawCircularMasterVU(0.0);
                RedrawAllMixerKnobs();
            };

            this.Closing += (s, e) =>
            {
                if (!_allowExit)
                {
                    e.Cancel = true;
                    this.Hide();
                    return;
                }
                _trayIcon?.Dispose();
                _engineWatchdogTimer?.Stop();
                _engineService.Dispose();
                _engineClient?.Dispose();
                _microphoneTimer?.Stop();
                _microphone?.Dispose();
                _vuTimer?.Stop();
                _clockTimer?.Stop();
                _watcher?.Stop();
                _sessionManager.Dispose();
                _rtaAnalyzer.Dispose();
                _apoManager?.RestoreOriginalConfig();
            };
            StateChanged += (s, e) =>
            {
                if (_currentTab != MicrophoneTab) return;
                if (WindowState == WindowState.Minimized) StopMicrophoneTest();
                else RefreshMicrophoneUi();
            };
        }

        private void InitTrayIcon()
        {
            if (_trayIcon != null) return;
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("Abrir Audio HD", null, (_, _) => Dispatcher.Invoke(() => { this.Show(); this.WindowState = WindowState.Normal; this.Activate(); EnsureEngineConnected(); }));
            menu.Items.Add("Alternar Bypass", null, (_, _) => Dispatcher.Invoke(() => { _isBypassed = !_isBypassed; _ = _engineService.SetBypassAsync("game", _isBypassed); }));
            menu.Items.Add("Salir (solo UI)", null, (_, _) => Dispatcher.Invoke(() => { _allowExit = true; this.Close(); }));
            menu.Items.Add("Detener motor y salir", null, (_, _) => Dispatcher.Invoke(() => { _engineClient?.ShutdownEngine(); _allowExit = true; this.Close(); }));

            _trayIcon = new WinForms.NotifyIcon
            {
                Text = "AUDIO_HD PRO",
                Visible = true,
                ContextMenuStrip = menu
            };
            try
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                    _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            }
            catch { }
            _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => { this.Show(); this.WindowState = WindowState.Normal; this.Activate(); EnsureEngineConnected(); });
        }

        private uint _foreignEnginePid;
        private int _consecutiveWatchdogTimeouts;
        private volatile bool _watchdogChecking;
        private DateTime _lastGetStateSuccessUtc = DateTime.UtcNow;
        private readonly object _cachedStateLock = new();
        private (bool valid, bool gameBypass, string preset, RouteHealthInfo game, RouteHealthInfo mic, float footsteps) _cachedEngineState;

        private void CacheGetStateJson(string? resp)
        {
            _engineService.PublishRawStateJson(resp);
            if (EngineClient.TryParseState(resp, out bool gb, out string pr, out var g, out var m, out float fs))
            {
                lock (_cachedStateLock)
                {
                    _cachedEngineState = (true, gb, pr, g, m, fs);
                }
            }
        }

        private ConnectStatus EnsureEngineConnectedCore(out string? foreignPath, out uint foreignPid,
            out bool gameBypass, out bool getStateResponded, int getStateTimeoutMs = 1000, bool allowStartIfVerifiedAlive = true)
        {
            foreignPath = null;
            foreignPid = 0;
            gameBypass = false;
            getStateResponded = false;
            var client = _engineClient ??= new EngineClient();
            _engineService.AttachClient(client);
            var status = client.TryConnect(out _, out foreignPath, out foreignPid, 100);
            if (status == ConnectStatus.NoServer)
            {
                bool skipStart = !allowStartIfVerifiedAlive && IsVerifiedEngineProcessAlive(client.ConnectedServerPid);
                if (!skipStart && EngineClient.TryStartEngine("--serve"))
                {
                    System.Threading.Thread.Sleep(250);
                    status = client.TryConnect(out _, out foreignPath, out foreignPid, 1500);
                }
            }
            if (status == ConnectStatus.Connected)
            {
                var resp = client.SendCommand("{\"version\":1,\"cmd\":\"get_state\"}", getStateTimeoutMs);
                if (resp != null)
                {
                    getStateResponded = true;
                    _lastGetStateSuccessUtc = DateTime.UtcNow;
                    CacheGetStateJson(resp);
                    lock (_cachedStateLock)
                    {
                        gameBypass = _cachedEngineState.gameBypass;
                    }
                }
            }
            return status;
        }

        internal void EnsureEngineConnected()
        {
            var status = EnsureEngineConnectedCore(out string? foreignPath, out uint foreignPid,
                out bool gameBypass, out bool getStateResponded);
            ApplyEngineConnectResult(status, foreignPath, foreignPid, gameBypass, getStateResponded);
        }

        private void ApplyEngineConnectResult(ConnectStatus status, string? foreignPath, uint foreignPid,
            bool gameBypass, bool getStateResponded)
        {
            if (status == ConnectStatus.ForeignServer)
            {
                _foreignEnginePid = foreignPid;
                if (BannerForeignEngine != null && TxtForeignEngine != null)
                {
                    TxtForeignEngine.Text = $"Hay otro motor de Audio HD abierto desde {foreignPath ?? "otra ruta"}. Ciérralo o usa esa app.";
                    BannerForeignEngine.Visibility = Visibility.Visible;
                }
                return;
            }
            _foreignEnginePid = 0;
            if (BannerForeignEngine != null) BannerForeignEngine.Visibility = Visibility.Collapsed;
            if (status == ConnectStatus.Connected && getStateResponded)
            {
                _isBypassed = gameBypass;
            }
        }

        private async void OnCloseForeignEngineClick(object sender, RoutedEventArgs e)
        {
            uint targetPid = _foreignEnginePid;
            if (targetPid == 0) return;
            var res = MessageBox.Show("¿Cerrar el otro proceso AudioHD.Engine.exe para usar el motor de esta carpeta?",
                "Motor ajeno activo", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;

            var result = await System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    using var proc = Process.GetProcessById((int)targetPid);
                    proc.Kill();
                    proc.WaitForExit(1500);
                }
                catch { }
                var status = EnsureEngineConnectedCore(out string? foreignPath, out uint foreignPid,
                    out bool gameBypass, out bool getStateResponded);
                return (status, foreignPath, foreignPid, gameBypass, getStateResponded);
            });

            _foreignEnginePid = 0;
            ApplyEngineConnectResult(result.status, result.foreignPath, result.foreignPid,
                result.gameBypass, result.getStateResponded);
            RefreshRoutesUi();
        }

        private int _routeHealthPollTick;
        private bool _routesUpdatingUi;
        private uint _lastSyncedServerPid;
        private DispatcherTimer? _engineWatchdogTimer;

        private static bool IsVerifiedEngineProcessAlive(uint preferredPid)
        {
            if (preferredPid != 0)
            {
                try
                {
                    using var p = Process.GetProcessById((int)preferredPid);
                    if (!p.HasExited && EngineClient.IsAllowedEnginePath(p.MainModule?.FileName))
                        return true;
                }
                catch { }
            }
            try
            {
                foreach (var p in Process.GetProcessesByName("AudioHD.Engine"))
                {
                    using (p)
                    {
                        try
                        {
                            if (!p.HasExited && EngineClient.IsAllowedEnginePath(p.MainModule?.FileName))
                                return true;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return false;
        }

        private void InitEngineWatchdog()
        {
            if (_engineWatchdogTimer != null) return;
            _lastGetStateSuccessUtc = DateTime.UtcNow;
            _engineWatchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _engineWatchdogTimer.Tick += async (_, _) =>
            {
                if (_watchdogChecking) return;
                _watchdogChecking = true;
                try
                {
                    var result = await System.Threading.Tasks.Task.Run(() =>
                    {
                        var client = _engineClient;
                        string? stateResp = (client != null && client.IsConnected)
                            ? client.SendCommand("{\"version\":1,\"cmd\":\"get_state\"}", 500)
                            : null;
                        if (stateResp != null)
                        {
                            _lastGetStateSuccessUtc = DateTime.UtcNow;
                            CacheGetStateJson(stateResp);
                            return (alive: true, status: ConnectStatus.Connected, foreignPath: (string?)null,
                                foreignPid: 0u, gameBypass: false, getStateResponded: true,
                                verifiedProcAlive: true, connectedPid: client!.ConnectedServerPid);
                        }

                        bool procAliveBefore = IsVerifiedEngineProcessAlive(client?.ConnectedServerPid ?? 0);
                        if (procAliveBefore)
                        {
                            // R35: si el motor verificado sigue vivo, no lanzar otro ni esperar 1500 ms.
                            return (alive: false, status: ConnectStatus.NoServer, foreignPath: (string?)null,
                                foreignPid: 0u, gameBypass: false, getStateResponded: false,
                                verifiedProcAlive: true, connectedPid: client?.ConnectedServerPid ?? 0);
                        }

                        var status = EnsureEngineConnectedCore(out string? foreignPath, out uint foreignPid,
                            out bool gameBypass, out bool getStateResponded,
                            getStateTimeoutMs: 500, allowStartIfVerifiedAlive: false);
                        uint pid = _engineClient?.ConnectedServerPid ?? 0;
                        bool procAlive = status != ConnectStatus.ForeignServer && IsVerifiedEngineProcessAlive(pid);
                        return (alive: false, status, foreignPath, foreignPid, gameBypass,
                            getStateResponded, verifiedProcAlive: procAlive, connectedPid: pid);
                    });

                    if (result.alive)
                    {
                        _consecutiveWatchdogTimeouts = 0;
                        if (BannerUnresponsiveEngine != null) BannerUnresponsiveEngine.Visibility = Visibility.Collapsed;
                        try
                        {
                            if (result.connectedPid != 0)
                            {
                                using var ep = Process.GetProcessById((int)result.connectedPid);
                                double ramMb = ep.WorkingSet64 / (1024.0 * 1024.0);
                                ViewModel.Home.UpdateProcessMetrics(ramMb, ViewModel.CurrentState.MicDfnCpuPct);
                            }
                        }
                        catch { }
                        return;
                    }

                    ApplyEngineConnectResult(result.status, result.foreignPath, result.foreignPid,
                        result.gameBypass, result.getStateResponded);

                    if (result.status == ConnectStatus.Connected && result.getStateResponded)
                    {
                        _consecutiveWatchdogTimeouts = 0;
                        if (BannerUnresponsiveEngine != null) BannerUnresponsiveEngine.Visibility = Visibility.Collapsed;
                        if (_lastSyncedServerPid != result.connectedPid)
                        {
                            _engineClient?.ResetMeters();
                            if (_currentTab == "06_RUTAS") RefreshRoutesUi();
                        }
                    }
                    else
                    {
                        ++_consecutiveWatchdogTimeouts;
                        double elapsedSinceOk = (DateTime.UtcNow - _lastGetStateSuccessUtc).TotalSeconds;
                        if (elapsedSinceOk >= 5.0 && result.verifiedProcAlive && _foreignEnginePid == 0)
                        {
                            if (BannerUnresponsiveEngine != null) BannerUnresponsiveEngine.Visibility = Visibility.Visible;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Watchdog error: {ex.Message}");
                }
                finally
                {
                    _watchdogChecking = false;
                }
            };
            _engineWatchdogTimer.Start();
        }

        internal async System.Threading.Tasks.Task RestartEngineAsync()
        {
            uint targetPid = _engineClient?.ConnectedServerPid ?? 0;
            _consecutiveWatchdogTimeouts = 0;
            if (BannerUnresponsiveEngine != null) BannerUnresponsiveEngine.Visibility = Visibility.Collapsed;
            _engineClient?.ResetMeters();

            var result = await System.Threading.Tasks.Task.Run(() =>
            {
                bool killed = false;
                if (targetPid != 0)
                {
                    try
                    {
                        using var p = Process.GetProcessById((int)targetPid);
                        if (EngineClient.IsAllowedEnginePath(p.MainModule?.FileName))
                        {
                            p.Kill();
                            p.WaitForExit(1500);
                            killed = true;
                        }
                    }
                    catch { }
                }
                if (!killed)
                {
                    try
                    {
                        foreach (var p in Process.GetProcessesByName("AudioHD.Engine"))
                        {
                            using (p)
                            {
                                try
                                {
                                    if (EngineClient.IsAllowedEnginePath(p.MainModule?.FileName))
                                    {
                                        p.Kill();
                                        p.WaitForExit(1500);
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }
                var status = EnsureEngineConnectedCore(out string? foreignPath, out uint foreignPid,
                    out bool gameBypass, out bool getStateResponded);
                return (status, foreignPath, foreignPid, gameBypass, getStateResponded);
            });

            ApplyEngineConnectResult(result.status, result.foreignPath, result.foreignPid,
                result.gameBypass, result.getStateResponded);
            RefreshRoutesUi();
        }

        internal void OnRestartEngineClick(object sender, RoutedEventArgs e)
        {
            _ = RestartEngineAsync();
        }

        private void RefreshRoutesUi()
        {
            EnsureEngineConnected();
            if (_engineClient == null || !_engineClient.IsConnected) return;
            _routesUpdatingUi = true;
            try
            {
                bool pidChanged = _lastSyncedServerPid != _engineClient.ConnectedServerPid;
                string? savedGameIn = CmbRouteGameIn.SelectedValue as string;
                string? savedGameOut = CmbRouteGameOut.SelectedValue as string;
                string? savedMicIn = CmbRouteMicIn.SelectedValue as string;
                string? savedMicOut = CmbRouteMicOut.SelectedValue as string;

                bool listOk = _engineClient.ListDevices(out var cap, out var ren);
                if (listOk)
                {
                    CmbRouteGameIn.DisplayMemberPath = "Name";
                    CmbRouteGameIn.SelectedValuePath = "Id";
                    CmbRouteGameOut.DisplayMemberPath = "Name";
                    CmbRouteGameOut.SelectedValuePath = "Id";
                    CmbRouteMicIn.DisplayMemberPath = "Name";
                    CmbRouteMicIn.SelectedValuePath = "Id";
                    CmbRouteMicOut.DisplayMemberPath = "Name";
                    CmbRouteMicOut.SelectedValuePath = "Id";
                    CmbRouteGameIn.Items.Clear();
                    CmbRouteGameOut.Items.Clear();
                    CmbRouteMicIn.Items.Clear();
                    CmbRouteMicOut.Items.Clear();
                    foreach (var d in cap) { CmbRouteGameIn.Items.Add(d); CmbRouteMicIn.Items.Add(d); }
                    foreach (var d in ren) { CmbRouteGameOut.Items.Add(d); CmbRouteMicOut.Items.Add(d); }

                    SelectDeviceCombo(CmbRouteGameIn, savedGameIn ?? "", "");
                    SelectDeviceCombo(CmbRouteGameOut, savedGameOut ?? "", "");
                    SelectDeviceCombo(CmbRouteMicIn, savedMicIn ?? "", "");
                    SelectDeviceCombo(CmbRouteMicOut, savedMicOut ?? "", "");
                }
                bool stateOk = UpdateRouteHealthBadges(syncCombos: pidChanged);
                if (listOk && stateOk)
                {
                    _lastSyncedServerPid = _engineClient.ConnectedServerPid;
                }
            }
            finally
            {
                _routesUpdatingUi = false;
            }
        }

        private static void SelectDeviceCombo(ComboBox combo, string id, string name)
        {
            if (!string.IsNullOrEmpty(id))
            {
                foreach (EngineDeviceInfo d in combo.Items)
                {
                    if (string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)) { combo.SelectedItem = d; return; }
                }
            }
            if (!string.IsNullOrEmpty(name))
            {
                foreach (EngineDeviceInfo d in combo.Items)
                {
                    if (d.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) { combo.SelectedItem = d; return; }
                }
            }
        }

        private bool UpdateRouteHealthBadges(bool syncCombos = false)
        {
            (bool valid, bool gameBypass, string preset, RouteHealthInfo g, RouteHealthInfo m, float footsteps) snap;
            lock (_cachedStateLock)
            {
                snap = _cachedEngineState;
            }
            if (!snap.valid) return false;
            bool gameBypass = snap.gameBypass;
            string preset = snap.preset;
            var g = snap.g;
            var m = snap.m;
            float footsteps = snap.footsteps;

            _routesUpdatingUi = true;
            try
            {
                ChkRouteGameBypass.IsChecked = gameBypass;
                SldRouteFootsteps.Value = footsteps;
                TxtRouteFootsteps.Text = $"{footsteps:0} %";
                foreach (ComboBoxItem item in CmbRoutePreset.Items)
                {
                    if (item.Content?.ToString() == preset) { CmbRoutePreset.SelectedItem = item; break; }
                }
                if (syncCombos || (g.Active && (CmbRouteGameIn.SelectedItem == null || CmbRouteGameOut.SelectedItem == null)))
                {
                    SelectDeviceCombo(CmbRouteGameIn, g.InputId, g.Input);
                    SelectDeviceCombo(CmbRouteGameOut, g.OutputId, g.Output);
                }
                if (syncCombos || (m.Active && (CmbRouteMicIn.SelectedItem == null || CmbRouteMicOut.SelectedItem == null)))
                {
                    SelectDeviceCombo(CmbRouteMicIn, m.InputId, m.Input);
                    SelectDeviceCombo(CmbRouteMicOut, m.OutputId, m.Output);
                }

                BtnRouteGameToggle.Content = g.Active ? "DETENER JUEGO" : "INICIAR JUEGO";
                BtnRouteMicToggle.Content = m.Active ? "DETENER MICRÓFONO" : "INICIAR MICRÓFONO";

                static System.Windows.Media.Brush HealthColor(RouteHealthInfo h)
                {
                    if (!h.Active && string.IsNullOrEmpty(h.LastError) && h.DeviceState == "ok")
                        return new SolidColorBrush(System.Windows.Media.Color.FromRgb(102, 102, 102));
                    if (h.HardGaps > 0 || h.Underruns > 0 || h.DeviceState == "missing" || !string.IsNullOrEmpty(h.LastError))
                        return new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 60, 60));
                    if (h.ConcealedEvents > 0 || h.DeviceState == "reopening")
                        return new SolidColorBrush(System.Windows.Media.Color.FromRgb(235, 175, 45));
                    return new SolidColorBrush(System.Windows.Media.Color.FromRgb(65, 200, 110));
                }

                IndRouteGameHealth.Fill = HealthColor(g);
                TxtRouteGameHealth.Text = g.Active
                    ? $"{g.DeviceState} · p50 {g.EngineP50Ms:0.0} ms · ocult {g.ConcealedEvents} · cortes {g.HardGaps}"
                    : (string.IsNullOrEmpty(g.LastError) ? "Inactiva" : g.LastError);

                IndRouteMicHealth.Fill = HealthColor(m);
                TxtRouteMicHealth.Text = m.Active
                    ? $"{m.DeviceState} · p50 {m.EngineP50Ms:0.0} / p95 {m.EngineP95Ms:0.0} ms · underruns {m.Underruns}"
                    : (string.IsNullOrEmpty(m.LastError) ? "Inactiva" : m.LastError);
                return true;
            }
            finally
            {
                _routesUpdatingUi = false;
            }
        }

        private async void WaitRouteActiveAsync(bool isGame)
        {
            if (_engineClient == null) return;
            for (int i = 0; i < 15; ++i)
            {
                await System.Threading.Tasks.Task.Delay(200);
                if (_engineClient.TryGetState(out _, out _, out var g, out var m, out _))
                {
                    var h = isGame ? g : m;
                    if (h.Active)
                    {
                        UpdateRouteHealthBadges(syncCombos: false);
                        return;
                    }
                    if (!string.IsNullOrEmpty(h.LastError))
                    {
                        if (isGame) TxtRouteGameHealth.Text = h.LastError;
                        else TxtRouteMicHealth.Text = h.LastError;
                    }
                }
            }
            UpdateRouteHealthBadges(syncCombos: false);
        }

        private void RefreshCachedEngineState()
        {
            var client = _engineClient;
            if (client != null && client.IsConnected)
            {
                CacheGetStateJson(client.SendCommand("{\"version\":1,\"cmd\":\"get_state\"}", 1000));
            }
        }

        private async void OnRouteGameToggleClick(object sender, RoutedEventArgs e)
        {
            bool stopping = BtnRouteGameToggle.Content?.ToString() == "DETENER JUEGO";
            var input = CmbRouteGameIn.SelectedItem as EngineDeviceInfo;
            var output = CmbRouteGameOut.SelectedItem as EngineDeviceInfo;
            string preset = (CmbRoutePreset.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "competitive-fps";

            if (!stopping && (input == null || output == null))
            {
                TxtRouteGameHealth.Text = "Selecciona entrada y salida";
                return;
            }

            if (stopping)
            {
                // Keep route stop behavior unchanged
            }
            else if (input != null && output != null)
            {
                var uiSettings = _settingsService.Load();
                uiSettings.GameInputId = input.Id;
                uiSettings.GameOutputId = output.Id;
                _settingsService.Save(uiSettings);
            }
            var res = await System.Threading.Tasks.Task.Run(() =>
            {
                var status = EnsureEngineConnectedCore(out string? fp, out uint fpid, out bool gb, out bool okState);
                if (status != ConnectStatus.Connected || _engineClient == null || !_engineClient.IsConnected)
                {
                    return (connected: false, status, fp, fpid, gb, okState, okOp: false, err: (string?)null);
                }
                if (stopping)
                {
                    _engineClient.StopRoute("game");
                    RefreshCachedEngineState();
                    return (connected: true, status, fp, fpid, gb, okState, okOp: true, err: (string?)null);
                }
                bool started = _engineClient.StartRoute("game", input!.Name, output!.Name, out string? err, preset, "stable", input.Id, output.Id);
                RefreshCachedEngineState();
                return (connected: true, status, fp, fpid, gb, okState, okOp: started, err);
            });

            ApplyEngineConnectResult(res.status, res.fp, res.fpid, res.gb, res.okState);
            if (!res.connected)
            {
                TxtRouteGameHealth.Text = _foreignEnginePid != 0 ? "Motor ajeno activo" : "Motor no conectado";
                return;
            }
            if (!stopping && !res.okOp)
            {
                IndRouteGameHealth.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 60, 60));
                TxtRouteGameHealth.Text = res.err ?? "No se pudo iniciar la ruta";
                BtnRouteGameToggle.Content = "INICIAR JUEGO";
            }
            else
            {
                UpdateRouteHealthBadges(syncCombos: false);
            }
        }

        private async void OnRouteMicToggleClick(object sender, RoutedEventArgs e)
        {
            bool stopping = BtnRouteMicToggle.Content?.ToString() == "DETENER MICRÓFONO";
            var input = CmbRouteMicIn.SelectedItem as EngineDeviceInfo;
            var output = CmbRouteMicOut.SelectedItem as EngineDeviceInfo;

            if (!stopping && (input == null || output == null))
            {
                TxtRouteMicHealth.Text = "Selecciona entrada y salida";
                return;
            }

            if (!stopping && input != null && output != null)
            {
                var uiSettings = _settingsService.Load();
                uiSettings.MicInputId = input.Id;
                uiSettings.MicOutputId = output.Id;
                _settingsService.Save(uiSettings);
            }
            var res = await System.Threading.Tasks.Task.Run(() =>
            {
                var status = EnsureEngineConnectedCore(out string? fp, out uint fpid, out bool gb, out bool okState);
                if (status != ConnectStatus.Connected || _engineClient == null || !_engineClient.IsConnected)
                {
                    return (connected: false, status, fp, fpid, gb, okState, okOp: false, err: (string?)null);
                }
                if (stopping)
                {
                    _engineClient.StopRoute("mic");
                    RefreshCachedEngineState();
                    return (connected: true, status, fp, fpid, gb, okState, okOp: true, err: (string?)null);
                }
                bool started = _engineClient.StartRoute("mic", input!.Name, output!.Name, out string? err, inputId: input.Id, outputId: output.Id);
                RefreshCachedEngineState();
                return (connected: true, status, fp, fpid, gb, okState, okOp: started, err);
            });

            ApplyEngineConnectResult(res.status, res.fp, res.fpid, res.gb, res.okState);
            if (!res.connected)
            {
                TxtRouteMicHealth.Text = _foreignEnginePid != 0 ? "Motor ajeno activo" : "Motor no conectado";
                return;
            }
            if (!stopping && !res.okOp)
            {
                IndRouteMicHealth.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 60, 60));
                TxtRouteMicHealth.Text = res.err ?? "No se pudo iniciar el micrófono";
                BtnRouteMicToggle.Content = "INICIAR MICRÓFONO";
            }
            else
            {
                UpdateRouteHealthBadges(syncCombos: false);
            }
        }

        private async void OnRoutePresetChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_routesUpdatingUi || _engineClient == null) return;
            if (CmbRoutePreset.SelectedItem is ComboBoxItem item && item.Content is string preset)
            {
                await _engineService.LoadPresetAsync(preset);
            }
        }

        private async void OnRouteFootstepsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtRouteFootsteps != null) TxtRouteFootsteps.Text = $"{e.NewValue:0} %";
            if (_routesUpdatingUi || _engineClient == null) return;
            await _engineService.SetParamAsync("game", "footsteps", e.NewValue);
        }

        private async void OnRouteBypassChanged(object sender, RoutedEventArgs e)
        {
            if (_routesUpdatingUi || _engineClient == null) return;
            await _engineService.SetBypassAsync("game", ChkRouteGameBypass.IsChecked == true);
        }

        private async void OnRouteMicBypassChanged(object sender, RoutedEventArgs e)
        {
            if (_routesUpdatingUi || _engineClient == null) return;
            await _engineService.SetBypassAsync("mic", ChkRouteMicBypass.IsChecked == true);
        }

        private void OnOpenRoutesFromSettingsClick(object sender, RoutedEventArgs e) => SwitchTab("06_RUTAS");

        private void OnOpenLegacyViewClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string tag }) SwitchTab(tag);
        }

        // =========================================================================
        // 1. INICIALIZACIÓN DE ESTADOS & DISPOSITIVOS
        // =========================================================================
        private void InitChannelStates()
        {
            _channelVolumes["Game"] = 80;
            _channelVolumes["Chat"] = 75;
            _channelVolumes["Voice"] = 70;
            _channelVolumes["Music"] = 45;
            _channelVolumes["Browser"] = 60;
            _channelVolumes["System"] = (int)Math.Round(_sessionManager.GetMasterVolume() * 100);
            _channelVolumes["Master"] = _channelVolumes["System"];

            _channelMuted["Game"] = false;
            _channelMuted["Chat"] = false;
            _channelMuted["Voice"] = false;
            _channelMuted["Music"] = false;
            _channelMuted["Browser"] = false;
            _channelMuted["System"] = _sessionManager.GetMasterMute();
            _channelMuted["Master"] = false;

            _channelSmoothedPeaks["Game"] = 0.0;
            _channelSmoothedPeaks["Chat"] = 0.0;
            _channelSmoothedPeaks["Voice"] = 0.0;
            _channelSmoothedPeaks["Music"] = 0.0;
            _channelSmoothedPeaks["Browser"] = 0.0;
            _channelSmoothedPeaks["System"] = 0.0;
            _channelSmoothedPeaks["Master"] = 0.0;

            _macroValues["Footsteps"] = 85;
            _macroValues["Gunshots"] = 80;
            _macroValues["Jumpscare"] = 80;
            _macroValues["Bass"] = 70;
            _macroValues["Spatial"] = 70;
        }

        private void PopulateAudioDevices()
        {
            if (CmbSettingsDevice == null) return;

            _audioDevices = AudioDeviceEnumerator.GetActiveOutputDevices();
            CmbSettingsDevice.Items.Clear();

            foreach (var dev in _audioDevices)
            {
                CmbSettingsDevice.Items.Add(dev.Name);
            }

            if (CmbSettingsDevice.Items.Count > 0)
            {
                int usbIdx = _audioDevices.FindIndex(d => d.Name.Contains("USB", StringComparison.OrdinalIgnoreCase) || d.Name.Contains("HyperX", StringComparison.OrdinalIgnoreCase) || d.Name.Contains("DT", StringComparison.OrdinalIgnoreCase));
                CmbSettingsDevice.SelectedIndex = usbIdx >= 0 ? usbIdx : 0;
                
                string devName = _audioDevices[CmbSettingsDevice.SelectedIndex].Name;
                if (TxtHeaderOutputDevice != null) TxtHeaderOutputDevice.Text = devName;
            }
        }

        private void OnDeviceSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || _apoManager == null || _profileManager == null || CmbSettingsDevice == null) return;
            if (CmbSettingsDevice.SelectedIndex >= 0 && CmbSettingsDevice.SelectedIndex < _audioDevices.Count)
            {
                var selected = _audioDevices[CmbSettingsDevice.SelectedIndex];
                _currentSelectedDeviceId = selected.Id;
                _apoManager.SelectedDeviceId = selected.Id;
                _sessionManager.SelectedDeviceId = selected.Id;

                if (TxtHeaderOutputDevice != null) TxtHeaderOutputDevice.Text = selected.Name;

                var prof = _profileManager.GetActiveProfile();
                _apoManager.ExportToApo(prof, _currentSelectedDeviceId, _isBypassed);
            }
        }

        // =========================================================================
        // 2. NAVEGACIÓN ENTRE LAS 4 VISTAS (SEÑAL, TRAZADO, NIVEL, AJUSTES)
        // =========================================================================
        private void OnNavTabClick(object sender, RoutedEventArgs e)
        {
            if (sender is not RadioButton { Tag: string tag }) return;
            SwitchTab(tag);
        }

        internal void SwitchTab(string tag)
        {
            bool leavingMicrophone = _currentTab == MicrophoneTab && tag != MicrophoneTab;
            _currentTab = tag;
            if (leavingMicrophone) StopMicrophoneTest();

            if (View01Signal != null) View01Signal.Visibility = Visibility.Collapsed;
            if (View02Plot != null) View02Plot.Visibility = Visibility.Collapsed;
            if (View03Mixer != null) View03Mixer.Visibility = Visibility.Collapsed;
            if (View04Microphone != null) View04Microphone.Visibility = Visibility.Collapsed;
            if (View05Settings != null) View05Settings.Visibility = Visibility.Collapsed;
            if (View06Routes != null) View06Routes.Visibility = Visibility.Collapsed;
            if (View07Capture != null) View07Capture.Visibility = Visibility.Collapsed;
            if (ViewAudioStudio != null) ViewAudioStudio.Visibility = Visibility.Collapsed;
            if (ViewNextHome != null) ViewNextHome.Visibility = Visibility.Collapsed;
            if (ViewNextGaming != null) ViewNextGaming.Visibility = Visibility.Collapsed;
            if (ViewNextVoice != null) ViewNextVoice.Visibility = Visibility.Collapsed;
            if (ViewNextMixer != null) ViewNextMixer.Visibility = Visibility.Collapsed;
            if (ViewClipsPlaceholder != null) ViewClipsPlaceholder.Visibility = Visibility.Collapsed;

            if (_engineClient is { IsConnected: true })
            {
                _ = _engineService.RefreshStateAsync(500);
            }

            switch (tag)
            {
                case "00_STUDIO":
                    if (ViewAudioStudio != null) ViewAudioStudio.Visibility = Visibility.Visible;
                    if (NavTabStudio != null) NavTabStudio.IsChecked = true;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "SONDA Studio · Estación de trabajo de audio en tiempo real";
                    break;
                case "00_INICIO":
                    if (ViewNextHome != null) ViewNextHome.Visibility = Visibility.Visible;
                    if (NavTabHome != null) NavTabHome.IsChecked = true;
                    ViewModel.CurrentSection = NavigationSection.Home;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "SONDA Next · Inicio y estado real del motor C++20";
                    break;
                case "02_GAMING":
                    if (ViewNextGaming != null) ViewNextGaming.Visibility = Visibility.Visible;
                    if (NavTabGaming != null) NavTabGaming.IsChecked = true;
                    ViewModel.CurrentSection = NavigationSection.Gaming;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Gaming Audio · Controles conectados al DSP vs. pendientes";
                    break;
                case "04_VOICE":
                    if (ViewNextVoice != null) ViewNextVoice.Visibility = Visibility.Visible;
                    if (NavTabVoice != null) NavTabVoice.IsChecked = true;
                    ViewModel.CurrentSection = NavigationSection.Voice;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Voice Studio · Ruta única en AudioHD.Engine (sin duplicación)";
                    break;
                case "03_MIXER":
                    if (ViewNextMixer != null) ViewNextMixer.Visibility = Visibility.Visible;
                    if (NavTabMixerNext != null) NavTabMixerNext.IsChecked = true;
                    ViewModel.CurrentSection = NavigationSection.Mixer;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Mixer · Rutas nativas reales vs. sesiones Windows";
                    break;
                case "01_SEÑAL":
                    if (View01Signal != null) View01Signal.Visibility = Visibility.Visible;
                    NavTabSignal.IsChecked = true;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Gira con la rueda · Doble clic para volver a neutro";
                    RedrawAllDials();
                    RedrawFlowResponseCurve();
                    RedrawCircularMasterVU(_channelSmoothedPeaks.GetValueOrDefault("Master", 0.0));
                    break;
                case "02_TRAZADO":
                    if (View02Plot != null) View02Plot.Visibility = Visibility.Visible;
                    NavTabPlot.IsChecked = true;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Respuesta estimada del perfil · Frecuencia en Hz y ganancia en dB";
                    RedrawMasterPlot();
                    break;
                case "03_NIVEL":
                    if (View03Mixer != null) View03Mixer.Visibility = Visibility.Visible;
                    NavTabMixer.IsChecked = true;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Arrastra o usa la rueda para ajustar el volumen";
                    RefreshGameProcessSelector();
                    RedrawAllMixerKnobs();
                    break;
                case MicrophoneTab:
                    if (View04Microphone != null) View04Microphone.Visibility = Visibility.Visible;
                    NavTabMicrophone.IsChecked = true;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "LAS PRUEBAS SE DETIENEN AL SALIR · LA SALIDA A APLICACIONES SIGUE ACTIVA";
                    _microphone ??= new MicrophoneCaptureService();
                    UpdateMicrophoneEffects();
                    UpdateMicrophoneGate();
                    UpdateMicrophoneDynamics();
                    if (!_microphone.IsRecording && !_microphone.IsPlaying && !_microphone.IsMonitoring) RefreshMicrophoneDevices();
                    else RefreshMicrophoneUi();
                    break;
                case "05_AJUSTES":
                    if (View05Settings != null) View05Settings.Visibility = Visibility.Visible;
                    NavTabSettings.IsChecked = true;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "LOS CAMBIOS SE APLICAN AL INSTANTE · NO HACE FALTA GUARDAR";
                    break;
                case "06_RUTAS":
                    if (View06Routes != null) View06Routes.Visibility = Visibility.Visible;
                    NavTabRoutes.IsChecked = true;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Motor nativo C++ · Rutas de juego y micrófono";
                    RefreshRoutesUi();
                    break;
                case "07_CAPTURA":
                    if (View07Capture != null) View07Capture.Visibility = Visibility.Visible;
                    if (NavTabCapture != null) NavTabCapture.IsChecked = true;
                    ViewModel.CurrentSection = NavigationSection.Capture;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Capture Studio · Sección reservada (sin funciones simuladas)";
                    break;
                case "08_CLIPS":
                    if (ViewClipsPlaceholder != null) ViewClipsPlaceholder.Visibility = Visibility.Visible;
                    if (TxtBottomHint != null) TxtBottomHint.Text = "Clips · En desarrollo (UI-05)";
                    break;
            }
        }

        private void RefreshMicrophoneDevices()
        {
            RunMicrophoneCommand(() =>
            {
                string? previousId = CmbMicDevice.SelectedValue as string;
                var devices = MicrophoneCaptureService.GetDevices();
                CmbMicDevice.ItemsSource = devices
                    .Select(device => new ComboBoxItem { Content = device.Name, Tag = device.Id })
                    .ToArray();
                CmbMicDevice.SelectedValue = previousId;
                if (CmbMicDevice.SelectedIndex < 0 && devices.Count > 0)
                    CmbMicDevice.SelectedIndex = 0;
            });
        }

        private void OnMicRefreshClick(object sender, RoutedEventArgs e) => RefreshMicrophoneDevices();

        private async void OnMicDeviceChanged(object sender, SelectionChangedEventArgs e)
        {
            RefreshMicrophoneUi();
            await UpdateQuantumHardwareAsync();
        }

        private async void OnApplyQuantumHardwareClick(object sender, RoutedEventArgs e)
        {
            await UpdateQuantumHardwareAsync(new QuantumStreamSettings(CmbQuantumPattern.SelectedIndex, CmbQuantumSidetone.SelectedIndex));
        }

        private async System.Threading.Tasks.Task UpdateQuantumHardwareAsync(QuantumStreamSettings? requested = null)
        {
            if (_microphone == null) return;
            int request = ++_quantumRequest;
            BtnApplyQuantumHardware.IsEnabled = false;
            CmbQuantumPattern.IsEnabled = false;
            CmbQuantumSidetone.IsEnabled = false;
            if (requested == null)
            {
                QuantumHardwareControls.Visibility = Visibility.Collapsed;
                TxtQuantumHardwareStatus.Text = "Comprobando compatibilidad…";
            }
            if (CmbMicDevice.SelectedValue is not string endpointId)
            {
                TxtQuantumHardwareStatus.Text = "Selecciona un micrófono.";
                return;
            }

            try
            {
                var settings = await System.Threading.Tasks.Task.Run<QuantumStreamSettings?>(() => requested is { } desired
                    ? QuantumStreamControls.Apply(endpointId, desired)
                    : QuantumStreamControls.Read(endpointId));
                if (request != _quantumRequest) return;
                if (settings is not { } current)
                {
                    TxtQuantumHardwareStatus.Text = "Control de patrón polar no compatible con este micrófono.";
                    return;
                }

                QuantumHardwareControls.Visibility = Visibility.Visible;
                CmbQuantumPattern.SelectedIndex = current.Pattern;
                CmbQuantumSidetone.SelectedIndex = current.Sidetone;
                CmbQuantumPattern.IsEnabled = true;
                CmbQuantumSidetone.IsEnabled = true;
                BtnApplyQuantumHardware.IsEnabled = true;
                TxtQuantumHardwareStatus.Text = requested.HasValue
                    ? "Ajustes confirmados por el micrófono."
                    : "El tono lateral se escucha por la salida de auriculares del JBL.";
            }
            catch (Exception ex)
            {
                if (request != _quantumRequest) return;
                TxtQuantumHardwareStatus.Text = $"{ex.Message} Pulsa Actualizar para volver a leer.";
            }
        }

        private void OnMicEffectsChanged(object sender, RoutedEventArgs e) => UpdateMicrophoneEffects();

        private void OnMicBackgroundChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_microphone == null) return;
            _microphone.SetBackgroundLevel(CmbMicBackgroundLevel.SelectedIndex);
            RefreshMicrophoneUi();
        }

        private bool _updatingMicNoiseLevel;

        private void OnMicNoiseLevelChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SliderMicGateThreshold == null || _updatingMicNoiseLevel) return;
            _updatingMicNoiseLevel = true;
            SliderMicGateThreshold.Value = CmbMicNoiseLevel.SelectedIndex switch
            {
                1 => -52,
                2 => -45,
                3 => -38,
                _ => SliderMicGateThreshold.Value
            };
            _updatingMicNoiseLevel = false;
            UpdateMicrophoneGate();
        }

        private void OnMicNoiseThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_microphone == null || _updatingMicNoiseLevel) return;
            CmbMicNoiseLevel.SelectedIndex = 4;
            UpdateMicrophoneGate();
        }

        private void OnMicDynamicsChanged(object sender, RoutedEventArgs e) => UpdateMicrophoneDynamics();

        private void UpdateMicrophoneDynamics()
        {
            if (_microphone == null) return;
            bool enabled = ChkMicDynamics.IsChecked == true;
            int threshold = (int)SliderMicDynamicsThreshold.Value;
            _microphone.SetDynamics(enabled, threshold);
            SliderMicDynamicsThreshold.IsEnabled = enabled;
            TxtMicDynamicsThreshold.Text = $"−{-threshold} dBFS";
            RefreshMicrophoneUi();
        }

        private void UpdateMicrophoneGate()
        {
            if (_microphone == null) return;
            bool enabled = CmbMicNoiseLevel.SelectedIndex > 0;
            int threshold = (int)SliderMicGateThreshold.Value;
            _microphone.SetGateThreshold(threshold);
            _microphone.NoiseReductionEnabled = enabled;
            SliderMicGateThreshold.IsEnabled = enabled;
            TxtMicGateThreshold.Text = $"−{-threshold} dBFS";
            if (_engineClient is { IsConnected: true })
            {
                _ = _engineService.SetParamAsync("mic", "threshold", threshold);
            }
            RefreshMicrophoneUi();
        }

        private void OnMicResetEqClick(object sender, RoutedEventArgs e)
        {
            SliderMicHighPass.Value = VoiceEqSettings.Default.HighPassHz;
            SliderMicBody.Value = VoiceEqSettings.Default.BodyDb;
            SliderMicPresence.Value = VoiceEqSettings.Default.PresenceDb;
            ChkMicClarity.IsChecked = true;
        }

        private void UpdateMicrophoneEffects()
        {
            if (_microphone == null) return;
            var eq = new VoiceEqSettings((float)SliderMicHighPass.Value, (float)SliderMicBody.Value, (float)SliderMicPresence.Value);
            bool enabled = ChkMicClarity.IsChecked == true;
            _microphone.Equalizer = eq;
            _microphone.ClarityEnabled = enabled;
            PanelMicEq.IsEnabled = enabled;
            TxtMicHighPass.Text = $"{eq.HighPassHz:0} Hz";
            TxtMicBody.Text = $"{eq.BodyDb:+0.#;-0.#;0} dB";
            TxtMicPresence.Text = $"{eq.PresenceDb:+0.#;-0.#;0} dB";

            const int segments = 64;
            var points = new PointCollection(segments + 1);
            for (int i = 0; i <= segments; i++)
            {
                double fraction = i / (double)segments;
                double frequency = 50 * Math.Pow(240, fraction);
                double db = enabled ? DspEngine.CalculateHighPassGain(frequency, eq.HighPassHz)
                    + DspEngine.CalculatePeakingGain(frequency, VoiceEqSettings.BodyHz, eq.BodyDb, VoiceEqSettings.BodyQ)
                    + DspEngine.CalculatePeakingGain(frequency, VoiceEqSettings.PresenceHz, eq.PresenceDb, VoiceEqSettings.PresenceQ) : 0;
                points.Add(new Point(fraction * 400, 22 - db * 2.25));
            }
            points.Freeze();
            LineMicEq.Points = points;

            if (_engineClient is { IsConnected: true })
            {
                float hp = eq.HighPassHz;
                float body = eq.BodyDb;
                float pres = eq.PresenceDb;
                bool eqOn = enabled;
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    await _engineService.SetBoolParamAsync("mic", "eq_enabled", eqOn);
                    await _engineService.SetParamAsync("mic", "highpass_hz", hp);
                    await _engineService.SetParamAsync("mic", "body_db", body);
                    await _engineService.SetParamAsync("mic", "presence_db", pres);
                });
            }
        }

        private void OnMicCaptureClick(object sender, RoutedEventArgs e)
        {
            if (_microphone is not { } microphone) return;
            RunMicrophoneCommand(() =>
            {
                if (microphone.IsRecording)
                {
                    microphone.Stop();
                }
                else if (CmbMicDevice.SelectedValue is string inputId)
                {
                    microphone.Start(inputId);
                }
            });
        }

        private void OnMicMonitorClick(object sender, RoutedEventArgs e)
        {
            if (_microphone is not { } microphone) return;
            RunMicrophoneCommand(() =>
            {
                if (microphone.IsMonitoring) microphone.Stop();
                else if (CmbMicDevice.SelectedValue is string inputId) microphone.StartMonitor(inputId);
            });
        }

        private void OnMicMonitorLevelChanged(object sender, RoutedEventArgs e)
        {
            if (_microphone == null) return;
            int level = (int)SliderMicMonitorLevel.Value;
            _microphone.SetMonitorLevel(level);
            TxtMicMonitorLevel.Text = $"−{-level} dB";
        }

        private async void OnMicRouteClick(object sender, RoutedEventArgs e)
        {
            // MISIÓN 02A: nunca abrir una segunda captura heredada (causaba voz duplicada/robótica).
            if (_microphone is { IsRouting: true } legacyMic)
            {
                RunMicrophoneCommand(legacyMic.Stop);
            }

            bool nativeMicActive = false;
            string cableName = "CABLE Output (VB-Audio Virtual Cable)";
            if (_engineClient is { IsConnected: true } client)
            {
                var (ok, micActive, outputName) = await System.Threading.Tasks.Task.Run(() =>
                {
                    bool got = client.TryGetState(out _, out _, out _, out var micHealth, out _);
                    return (got, micHealth.Active, micHealth.Output);
                });
                if (ok)
                {
                    nativeMicActive = micActive;
                    if (!string.IsNullOrWhiteSpace(outputName))
                    {
                        cableName = outputName.Replace("Input", "Output", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }

            if (nativeMicActive)
            {
                TxtMicStatus.Text = $"Ruta única activa en AudioHD.Engine. Selecciona «{cableName}» en Discord u OBS (desactiva Krisp/AGC).";
                TxtMicStatus.Foreground = BrushTextDark;
            }
            else
            {
                TxtMicStatus.Text = "Inicia primero la ruta de micrófono en la pestaña Rutas (JBL → AudioHD.Engine → CABLE Input).";
                TxtMicStatus.Foreground = BrushAccentOrange;
            }
        }

        private void OnMicPlayClick(object sender, RoutedEventArgs e)
        {
            if (_microphone is not { } microphone) return;
            bool processed = sender == BtnMicPlayProcessed;
            RunMicrophoneCommand(() =>
            {
                if (microphone.IsPlaying && processed == _microphonePlayingProcessed)
                {
                    microphone.StopPlayback();
                }
                else
                {
                    _microphonePlayingProcessed = processed;
                    microphone.PlayRecording(processed);
                }
            });
        }

        private void StopMicrophoneTest()
        {
            if (_microphone is not { } microphone) return;
            if (microphone.IsRouting)
            {
                _microphoneTimer?.Stop();
                return;
            }
            RunMicrophoneCommand(() =>
            {
                microphone.Stop();
                microphone.StopPlayback();
            });
        }

        private void RunMicrophoneCommand(Action action)
        {
            _microphoneCommandError = null;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _microphoneCommandError = ex.Message;
            }
            RefreshMicrophoneUi();
        }

        private void RefreshMicrophoneUi()
        {
            if (_microphone is not { } microphone) return;
            bool recording = microphone.IsRecording;
            bool playing = microphone.IsPlaying;
            bool monitoring = microphone.IsMonitoring;
            bool routing = microphone.IsRouting;
            bool busy = recording || playing || monitoring;
            bool hasRecording = microphone.HasRecording;
            bool hasInput = CmbMicDevice.SelectedIndex >= 0;

            CmbMicDevice.IsEnabled = !busy;
            BtnMicRefresh.IsEnabled = !busy;
            BtnMicCapture.IsEnabled = recording || (!busy && hasInput);
            BtnMicCapture.Content = recording ? "■ DETENER" : "GRABAR PRUEBA";
            BtnMicMonitor.IsEnabled = (monitoring && !routing) || (!busy && hasInput);
            BtnMicMonitor.Content = monitoring && !routing ? "■ DETENER ESCUCHA" : "ESCUCHAR EN WINDOWS";
            BtnMicRoute.IsEnabled = true;
            BtnMicRoute.Content = routing ? "■ DETENER RUTA ANTIGUA" : "GUÍA DISCORD / OBS";
            SliderMicMonitorLevel.IsEnabled = !routing;
            BtnMicPlayOriginal.IsEnabled = !recording && !monitoring && hasRecording;
            BtnMicPlayProcessed.IsEnabled = !recording && !monitoring && hasRecording;
            BtnMicPlayOriginal.Content = playing && !_microphonePlayingProcessed ? "■ DETENER" : "▶ ORIGINAL";
            BtnMicPlayProcessed.Content = playing && _microphonePlayingProcessed ? "■ DETENER" : "▶ PROCESADO";

            string? error = _microphoneCommandError ?? microphone.LastError;
            string status = routing ? $"Salida activa. Selecciona «{microphone.VirtualMicrophoneName}» en Discord u OBS."
                : monitoring ? $"Escuchando la voz procesada en {microphone.MonitorOutput}."
                : recording ? $"Grabando {microphone.CapturedSeconds:0.0} / {MicrophoneCaptureService.MaxRecordingSeconds} s"
                : playing ? (_microphonePlayingProcessed ? "Reproduciendo versión procesada." : "Reproduciendo versión original.")
                : error ?? (hasRecording ? "Prueba lista para escuchar."
                    : hasInput ? $"Prueba de hasta {MicrophoneCaptureService.MaxRecordingSeconds} s."
                    : "No se detectaron entradas activas.");
            if (TxtMicStatus.Text != status) TxtMicStatus.Text = status;
            TxtMicStatus.Foreground = !busy && error != null ? BrushAccentOrange : BrushTextDark;
            string gateStatus = !microphone.NoiseReductionEnabled ? "Reducción desactivada."
                : recording || monitoring ? $"Atenuación aplicada: {microphone.GateAttenuationDb:0} de 18 dB."
                : "Graba una pausa para comprobar la atenuación.";
            if (TxtMicGateActivity.Text != gateStatus) TxtMicGateActivity.Text = gateStatus;
            string dynamicsStatus = microphone.DynamicsEnabled && (recording || monitoring)
                ? $"Reducción de ganancia: {microphone.DynamicsReductionDb:0.0} dB."
                : "Techo de salida de −1 dBFS.";
            if (TxtMicDynamicsActivity.Text != dynamicsStatus) TxtMicDynamicsActivity.Text = dynamicsStatus;

            double input = recording || monitoring ? microphone.InputPeak : 0;
            double output = recording || monitoring ? microphone.OutputPeak : 0;
            TxtMicOutputLabel.Text = monitoring && !routing ? "ESCUCHA" : "PROCESADO";
            bool inputClipped = microphone.InputClipped;
            DrawXTouchDigitalMeter(CanvasMicInputMeter, input);
            DrawXTouchDigitalMeter(CanvasMicOutputMeter, output);
            UpdateMixerPeak(TxtMicInputPeak, input);
            UpdateMixerPeak(TxtMicOutputPeak, output);
            TxtMicClip.Text = inputClipped ? "SATURACIÓN EN ENTRADA" : "PICO EN dBFS";
            TxtMicClip.Foreground = inputClipped ? BrushAccentOrange : BrushTextMuted;

            if (busy && _currentTab == MicrophoneTab && WindowState != WindowState.Minimized)
            {
                if (_microphoneTimer == null)
                {
                    _microphoneTimer = new DispatcherTimer(DispatcherPriority.Background)
                    {
                        Interval = TimeSpan.FromMilliseconds(50)
                    };
                    _microphoneTimer.Tick += (s, e) => RefreshMicrophoneUi();
                }
                _microphoneTimer.Start();
            }
            else
            {
                _microphoneTimer?.Stop();
            }
        }

        private void OnGoToPlotClick(object sender, MouseButtonEventArgs e)
        {
            SwitchTab("02_TRAZADO");
        }

        private void OnGoToMixerClick(object sender, RoutedEventArgs e)
        {
            SwitchTab("03_NIVEL");
        }

        // =========================================================================
        // 3. SELECTOR DINÁMICO DE PROCESOS DE AUDIO EN VIVO
        // =========================================================================
        private void OnGameProcessDropDownOpened(object? sender, EventArgs e)
        {
            RefreshGameProcessSelector();
        }

        private void RefreshGameProcessSelector()
        {
            if (CmbMixerGameProcess == null) return;

            _isUpdatingUi = true;
            try
            {
                CmbMixerGameProcess.Items.Clear();

                string detectedLabel = "🎯 Auto-Detect";
                if (!string.IsNullOrEmpty(_watcher?.CurrentActiveProcess))
                {
                    string fsTag = _watcher.IsFullScreen ? " [FS]" : "";
                    detectedLabel = $"🎯 Auto: {_watcher.CurrentActiveProcess}{fsTag}";
                }
                CmbMixerGameProcess.Items.Add(detectedLabel);

                var activeProcs = _sessionManager.GetActiveProcessNames();
                foreach (var proc in activeProcs)
                {
                    string icon = GetProcessIcon(proc);
                    CmbMixerGameProcess.Items.Add($"{icon} {proc}.exe");
                }

                if (_manualSelectedProcessName == null)
                {
                    CmbMixerGameProcess.SelectedIndex = 0;
                }
                else
                {
                    int foundIdx = -1;
                    for (int i = 1; i < CmbMixerGameProcess.Items.Count; i++)
                    {
                        string itemStr = CmbMixerGameProcess.Items[i]?.ToString() ?? "";
                        if (itemStr.Contains(_manualSelectedProcessName, StringComparison.OrdinalIgnoreCase))
                        {
                            foundIdx = i;
                            break;
                        }
                    }
                    CmbMixerGameProcess.SelectedIndex = (foundIdx >= 0) ? foundIdx : 0;
                }
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private static string GetProcessIcon(string proc)
        {
            string p = proc.ToLowerInvariant();
            if (p.Contains("golf")) return "⛳";
            if (p.Contains("arena") || p.Contains("breakout")) return "🎯";
            if (p.Contains("tarkov")) return "🪖";
            if (p.Contains("cod") || p.Contains("warzone")) return "💥";
            if (p.Contains("cs2") || p.Contains("csgo")) return "💣";
            if (p.Contains("steam")) return "🎮";
            if (p.Contains("discord")) return "🎙️";
            if (p.Contains("firefox") || p.Contains("chrome") || p.Contains("edge")) return "🌐";
            if (p.Contains("spotify")) return "🎵";
            return "🔊";
        }

        private void OnGameProcessSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || CmbMixerGameProcess == null) return;

            int idx = CmbMixerGameProcess.SelectedIndex;
            if (idx <= 0)
            {
                _manualSelectedProcessName = null;
            }
            else
            {
                string? selectedItem = CmbMixerGameProcess.SelectedItem?.ToString();
                if (!string.IsNullOrEmpty(selectedItem))
                {
                    string clean = selectedItem;
                    int spaceIdx = clean.IndexOf(' ');
                    if (spaceIdx >= 0) clean = clean.Substring(spaceIdx + 1);
                    clean = clean.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
                    _manualSelectedProcessName = clean;
                }
            }

            SyncRealVolumeStates();
        }

        private IEnumerable<string> GetEffectiveGameProcesses()
        {
            if (!string.IsNullOrEmpty(_manualSelectedProcessName))
            {
                return new[] { _manualSelectedProcessName };
            }
            if (_watcher != null && !string.IsNullOrEmpty(_watcher.CurrentActiveProcess))
            {
                string p = _watcher.CurrentActiveProcess.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
                if (!p.Contains("discord") && !p.Contains("firefox") && !p.Contains("chrome") && !p.Contains("msedge") && !p.Contains("explorer"))
                {
                    return new[] { p };
                }
            }
            var prof = _profileManager?.GetActiveProfile();
            if (prof?.TargetProcesses != null && prof.TargetProcesses.Count > 0)
            {
                return prof.TargetProcesses;
            }
            return new[] { "arenabreakoutinfinite", "golfit", "escapefromtarkov", "cs2", "cod", "steam" };
        }

        // =========================================================================
        // 4. PERILLAS DE CONFIGURACIÓN 3D MECANIZADAS (VIEW 01 - SEÑAL)
        // =========================================================================
        private void RedrawAllDials()
        {
            DrawMacroDial3D(CanvasDialFootsteps, "Footsteps", _macroValues.GetValueOrDefault("Footsteps", 85));
            DrawMacroDial3D(CanvasDialGunshots, "Gunshots", _macroValues.GetValueOrDefault("Gunshots", 80));
            DrawMacroDial3D(CanvasDialJumpscare, "Jumpscare", _macroValues.GetValueOrDefault("Jumpscare", 80));
            DrawMacroDial3D(CanvasDialBass, "Bass", _macroValues.GetValueOrDefault("Bass", 70));
            Draw3DSpatialSphere(CanvasSpatialSphere, _macroValues.GetValueOrDefault("Spatial", 70));
        }

        private void DrawMacroDial3D(Canvas? canvas, string tag, int val)
        {
            if (canvas == null) return;
            canvas.Children.Clear();

            double size = canvas.ActualWidth > 0 ? canvas.ActualWidth : 95.0;
            double cx = size / 2.0;
            double cy = size / 2.0;
            double rOuterBezel = size * 0.46;
            double rKnob = size * 0.32;
            double rDome = size * 0.23;

            var dropShadow = new Ellipse
            {
                Width = rOuterBezel * 2 + 4, Height = rOuterBezel * 2 + 4,
                Fill = new SolidColorBrush(Color.FromArgb(35, 0, 0, 0))
            };
            Canvas.SetLeft(dropShadow, cx - rOuterBezel - 1);
            Canvas.SetTop(dropShadow, cy - rOuterBezel + 2);
            canvas.Children.Add(dropShadow);

            var bezelGradient = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Color.FromRgb(65, 65, 58), 0.0),
                    new GradientStop(Color.FromRgb(35, 35, 30), 0.5),
                    new GradientStop(Color.FromRgb(18, 18, 16), 1.0)
                }
            };

            var outerBezel = new Ellipse
            {
                Width = rOuterBezel * 2, Height = rOuterBezel * 2,
                Fill = bezelGradient,
                Stroke = BrushBorderDark,
                StrokeThickness = 1.2
            };
            Canvas.SetLeft(outerBezel, cx - rOuterBezel);
            Canvas.SetTop(outerBezel, cy - rOuterBezel);
            canvas.Children.Add(outerBezel);

            int notches = 16;
            for (int i = 0; i < notches; i++)
            {
                double angle = (i * 360.0 / notches) * Math.PI / 180.0;
                double x1 = cx + (rOuterBezel - 4) * Math.Cos(angle);
                double y1 = cy + (rOuterBezel - 4) * Math.Sin(angle);
                double x2 = cx + (rOuterBezel - 1) * Math.Cos(angle);
                double y2 = cy + (rOuterBezel - 1) * Math.Sin(angle);

                var notchLine = new Line
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Stroke = new SolidColorBrush(Color.FromArgb(180, 18, 18, 16)),
                    StrokeThickness = 1
                };
                canvas.Children.Add(notchLine);
            }

            var gutterCircle = new Ellipse
            {
                Width = (rOuterBezel - 5) * 2, Height = (rOuterBezel - 5) * 2,
                Fill = new SolidColorBrush(Color.FromRgb(15, 15, 13)),
                Stroke = new SolidColorBrush(Color.FromRgb(10, 10, 8)),
                StrokeThickness = 1
            };
            Canvas.SetLeft(gutterCircle, cx - (rOuterBezel - 5));
            Canvas.SetTop(gutterCircle, cy - (rOuterBezel - 5));
            canvas.Children.Add(gutterCircle);

            double startAngle = 135.0;
            double totalAngle = 270.0;
            double currentAngle = startAngle + (val / 100.0) * totalAngle;

            var ledArc = new System.Windows.Shapes.Path
            {
                Stroke = BrushAccentOrange,
                StrokeThickness = 3.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Data = CreateArcGeometry(cx, cy, rOuterBezel - 8, startAngle, currentAngle)
            };
            canvas.Children.Add(ledArc);

            var knobGradient = new LinearGradientBrush
            {
                StartPoint = new Point(0.2, 0.2),
                EndPoint = new Point(0.9, 0.9),
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Color.FromRgb(55, 55, 50), 0.0),
                    new GradientStop(Color.FromRgb(28, 28, 24), 0.4),
                    new GradientStop(Color.FromRgb(12, 12, 10), 1.0)
                }
            };

            var knobBody = new Ellipse
            {
                Width = rKnob * 2, Height = rKnob * 2,
                Fill = knobGradient,
                Stroke = new SolidColorBrush(Color.FromRgb(10, 10, 8)),
                StrokeThickness = 1.2
            };
            Canvas.SetLeft(knobBody, cx - rKnob);
            Canvas.SetTop(knobBody, cy - rKnob);
            canvas.Children.Add(knobBody);

            var domeGradient = new RadialGradientBrush
            {
                Center = new Point(0.35, 0.35),
                GradientOrigin = new Point(0.35, 0.35),
                RadiusX = 0.6, RadiusY = 0.6,
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb(120, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb(30, 255, 255, 255), 0.5),
                    new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0)
                }
            };

            var domeHighlight = new Ellipse
            {
                Width = rDome * 2, Height = rDome * 2,
                Fill = domeGradient
            };
            Canvas.SetLeft(domeHighlight, cx - rDome);
            Canvas.SetTop(domeHighlight, cy - rDome);
            canvas.Children.Add(domeHighlight);

            double radAngle = currentAngle * Math.PI / 180.0;
            double pX1 = cx + (rDome * 0.4) * Math.Cos(radAngle);
            double pY1 = cy + (rDome * 0.4) * Math.Sin(radAngle);
            double pX2 = cx + (rKnob - 2) * Math.Cos(radAngle);
            double pY2 = cy + (rKnob - 2) * Math.Sin(radAngle);

            var pointerLine = new Line
            {
                X1 = pX1, Y1 = pY1,
                X2 = pX2, Y2 = pY2,
                Stroke = BrushAccentOrange,
                StrokeThickness = 2.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(pointerLine);
        }

        private void OnDialMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Canvas canvas && canvas.Tag is string tag)
            {
                _activeDraggingDial = canvas;
                _dialDragStartPos = e.GetPosition(this);
                _dialDragStartVal = _macroValues.GetValueOrDefault(tag, 80);
                canvas.CaptureMouse();
            }
        }

        private void OnDialMouseMove(object sender, MouseEventArgs e)
        {
            if (_activeDraggingDial != null && _activeDraggingDial.Tag is string tag && e.LeftButton == MouseButtonState.Pressed)
            {
                Point curPos = e.GetPosition(this);
                double deltaY = _dialDragStartPos.Y - curPos.Y;
                int newVal = Math.Clamp(_dialDragStartVal + (int)(deltaY * 0.8), 0, 100);

                if (_macroValues.TryGetValue(tag, out int curVal) && curVal == newVal) return;

                _macroValues[tag] = newVal;
                DrawMacroDial3D(_activeDraggingDial, tag, newVal);
                UpdateMacroReadout(tag, newVal);
                ApplyMacroChanges();
            }
        }

        private void OnDialMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is Canvas canvas && canvas.Tag is string tag)
            {
                int cur = _macroValues.GetValueOrDefault(tag, 80);
                int delta = e.Delta > 0 ? 5 : -5;
                int newVal = Math.Clamp(cur + delta, 0, 100);
                if (cur == newVal) return;

                _macroValues[tag] = newVal;
                DrawMacroDial3D(canvas, tag, newVal);
                UpdateMacroReadout(tag, newVal);
                ApplyMacroChanges();
            }
        }

        // =========================================================================
        // 5. ESFERA 3D SPATIAL WIREFRAME POLYGON (AUDIO VOLUMÉTRICO 3D)
        // =========================================================================
        private void Draw3DSpatialSphere(Canvas? canvas, int spatialPct)
        {
            if (canvas == null) return;
            canvas.Children.Clear();

            double size = canvas.ActualWidth > 0 ? canvas.ActualWidth : 100.0;
            double cx = size / 2.0;
            double cy = size / 2.0;
            double baseRadius = (size * 0.38) * (0.65 + (spatialPct / 100.0) * 0.35);

            var sphereBg = new Ellipse
            {
                Width = baseRadius * 2, Height = baseRadius * 2,
                Fill = new RadialGradientBrush
                {
                    Center = new Point(0.5, 0.5),
                    GradientStops = new GradientStopCollection
                    {
                        new GradientStop(Color.FromArgb(40, 255, 152, 104), 0.0),
                        new GradientStop(Color.FromArgb(15, 255, 152, 104), 0.7),
                        new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0)
                    }
                }
            };
            Canvas.SetLeft(sphereBg, cx - baseRadius);
            Canvas.SetTop(sphereBg, cy - baseRadius);
            canvas.Children.Add(sphereBg);

            int waveRings = 2;
            for (int w = 1; w <= waveRings; w++)
            {
                double rw = baseRadius * (0.5 + w * 0.25);
                var waveEllipse = new Ellipse
                {
                    Width = rw * 2, Height = rw * 0.7,
                    Stroke = new SolidColorBrush(Color.FromArgb((byte)(30 + w * 20), 255, 152, 104)),
                    StrokeThickness = 0.9,
                    StrokeDashArray = new DoubleCollection { 2, 3 }
                };
                Canvas.SetLeft(waveEllipse, cx - rw);
                Canvas.SetTop(waveEllipse, cy - (rw * 0.35));
                canvas.Children.Add(waveEllipse);
            }

            double radRotX = _sphereRotX * Math.PI / 180.0;
            double radRotY = _sphereRotY * Math.PI / 180.0;

            int latSteps = 6;
            int lonSteps = 10;

            var projectedPoints = new (double x, double y, double z, bool isFront)[latSteps + 1, lonSteps];

            for (int lat = 0; lat <= latSteps; lat++)
            {
                double theta = (lat * Math.PI / latSteps) - (Math.PI / 2.0);
                double rLat = Math.Cos(theta);
                double y3 = Math.Sin(theta);

                for (int lon = 0; lon < lonSteps; lon++)
                {
                    double phi = lon * 2.0 * Math.PI / lonSteps;
                    double x3 = rLat * Math.Sin(phi);
                    double z3 = rLat * Math.Cos(phi);

                    double xRotY = x3 * Math.Cos(radRotY) + z3 * Math.Sin(radRotY);
                    double zRotY = -x3 * Math.Sin(radRotY) + z3 * Math.Cos(radRotY);

                    double yRotX = y3 * Math.Cos(radRotX) - zRotY * Math.Sin(radRotX);
                    double zRotX = y3 * Math.Sin(radRotX) + zRotY * Math.Cos(radRotX);

                    double screenX = cx + xRotY * baseRadius;
                    double screenY = cy - yRotX * baseRadius;
                    bool isFront = zRotX > -0.05;

                    projectedPoints[lat, lon] = (screenX, screenY, zRotX, isFront);
                }
            }

            for (int lat = 0; lat <= latSteps; lat++)
            {
                for (int lon = 0; lon < lonSteps; lon++)
                {
                    int nextLon = (lon + 1) % lonSteps;
                    var pt1 = projectedPoints[lat, lon];
                    var pt2 = projectedPoints[lat, nextLon];

                    bool bothFront = pt1.isFront && pt2.isFront;
                    var wireColor = bothFront ? Color.FromArgb(160, 156, 181, 190) : Color.FromArgb(50, 156, 181, 190);

                    var hLine = new Line
                    {
                        X1 = pt1.x, Y1 = pt1.y,
                        X2 = pt2.x, Y2 = pt2.y,
                        Stroke = new SolidColorBrush(wireColor),
                        StrokeThickness = bothFront ? 1.0 : 0.6
                    };
                    canvas.Children.Add(hLine);

                    if (lat < latSteps)
                    {
                        var ptNextLat = projectedPoints[lat + 1, lon];
                        bool vFront = pt1.isFront && ptNextLat.isFront;
                        var vColor = vFront ? Color.FromArgb(160, 156, 181, 190) : Color.FromArgb(50, 156, 181, 190);

                        var vLine = new Line
                        {
                            X1 = pt1.x, Y1 = pt1.y,
                            X2 = ptNextLat.x, Y2 = ptNextLat.y,
                            Stroke = new SolidColorBrush(vColor),
                            StrokeThickness = vFront ? 1.0 : 0.6
                        };
                        canvas.Children.Add(vLine);
                    }
                }
            }

            for (int lat = 1; lat < latSteps; lat++)
            {
                for (int lon = 0; lon < lonSteps; lon++)
                {
                    var pt = projectedPoints[lat, lon];
                    double dotSize = pt.isFront ? 3.6 : 2.0;
                    byte alpha = pt.isFront ? (byte)255 : (byte)90;

                    var dot = new Ellipse
                    {
                        Width = dotSize, Height = dotSize,
                        Fill = new SolidColorBrush(Color.FromArgb(alpha, 255, 152, 104))
                    };
                    Canvas.SetLeft(dot, pt.x - dotSize / 2.0);
                    Canvas.SetTop(dot, pt.y - dotSize / 2.0);
                    canvas.Children.Add(dot);
                }
            }

            var headIcon = new Ellipse
            {
                Width = 7, Height = 7,
                Fill = BrushBgDark,
                Stroke = BrushAccentOrange,
                StrokeThickness = 1.2
            };
            Canvas.SetLeft(headIcon, cx - 3.5);
            Canvas.SetTop(headIcon, cy - 3.5);
            canvas.Children.Add(headIcon);
        }

        private void OnSphereMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Canvas canvas)
            {
                _isDraggingSphere = true;
                _sphereDragStartPos = e.GetPosition(this);
                _sphereDragStartX = _sphereRotX;
                _sphereDragStartY = _sphereRotY;
                canvas.CaptureMouse();
            }
        }

        private void OnSphereMouseMove(object sender, MouseEventArgs e)
        {
            if (_isDraggingSphere && e.LeftButton == MouseButtonState.Pressed)
            {
                Point curPos = e.GetPosition(this);
                double deltaX = curPos.X - _sphereDragStartPos.X;
                double deltaY = curPos.Y - _sphereDragStartPos.Y;

                _sphereRotY = _sphereDragStartY + deltaX * 1.2;
                _sphereRotX = Math.Clamp(_sphereDragStartX - deltaY * 1.2, -60.0, 60.0);

                Draw3DSpatialSphere(CanvasSpatialSphere, _macroValues.GetValueOrDefault("Spatial", 70));
            }
        }

        private void OnSphereMouseWheel(object sender, MouseWheelEventArgs e)
        {
            int cur = _macroValues.GetValueOrDefault("Spatial", 70);
            int delta = e.Delta > 0 ? 5 : -5;
            int newVal = Math.Clamp(cur + delta, 0, 100);
            if (cur == newVal) return;

            _macroValues["Spatial"] = newVal;
            Draw3DSpatialSphere(CanvasSpatialSphere, newVal);
            UpdateMacroReadout("Spatial", newVal);
            ApplyMacroChanges();
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            if (_activeDraggingDial != null)
            {
                _activeDraggingDial.ReleaseMouseCapture();
                _activeDraggingDial = null;
            }
            if (_activeDraggingMixerKnob != null)
            {
                _activeDraggingMixerKnob.ReleaseMouseCapture();
                _activeDraggingMixerKnob = null;
            }
            if (_isDraggingSphere && CanvasSpatialSphere != null)
            {
                CanvasSpatialSphere.ReleaseMouseCapture();
                _isDraggingSphere = false;
            }
            base.OnMouseUp(e);
        }

        private Geometry CreateArcGeometry(double cx, double cy, double radius, double startAngle, double endAngle)
        {
            var geometry = new PathGeometry();
            var figure = new PathFigure();

            double startRad = startAngle * Math.PI / 180.0;
            double endRad = endAngle * Math.PI / 180.0;

            figure.StartPoint = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));

            bool isLargeArc = (endAngle - startAngle) > 180.0;
            var arcSegment = new ArcSegment
            {
                Point = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad)),
                Size = new Size(radius, radius),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = isLargeArc
            };

            figure.Segments.Add(arcSegment);
            geometry.Figures.Add(figure);
            return geometry;
        }

        private void UpdateMacroReadout(string tag, int val)
        {
            switch (tag)
            {
                case "Footsteps":
                    double footDb = (val / 100.0) * 10.0;
                    if (TxtDialValFootsteps != null) TxtDialValFootsteps.Text = $"{footDb:+0.0} dB";
                    if (TxtPlotFootVal != null) TxtPlotFootVal.Text = $"{footDb:+0.0} dB";
                    break;
                case "Gunshots":
                    double gunDb = -((val / 100.0) * 6.0);
                    if (TxtDialValGunshots != null) TxtDialValGunshots.Text = $"{gunDb:0.0} dB";
                    if (TxtPlotGunVal != null) TxtPlotGunVal.Text = $"{gunDb:0.0} dB";
                    break;
                case "Jumpscare":
                    double jumpDb = -((val / 100.0) * 7.0);
                    if (TxtDialValJumpscare != null) TxtDialValJumpscare.Text = $"{jumpDb:0.0} dB";
                    if (TxtPlotJumpVal != null) TxtPlotJumpVal.Text = $"{jumpDb:0.0} dB";
                    break;
                case "Bass":
                    double bassDb = -((val / 100.0) * 18.0);
                    if (TxtDialValBass != null) TxtDialValBass.Text = $"{bassDb:0.0} dB";
                    if (TxtPlotBassVal != null) TxtPlotBassVal.Text = $"{bassDb:0.0} dB";
                    break;
                case "Spatial":
                    if (TxtDialValSpatial != null) TxtDialValSpatial.Text = $"{val} %";
                    if (TxtPlotSpatVal != null) TxtPlotSpatVal.Text = $"{val} %";
                    break;
            }
        }

        private void OnMacroToggleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is Border border && border.Tag is string tag)
            {
                bool isEnabled = !_macroEnabled.GetValueOrDefault(tag, true);
                _macroEnabled[tag] = isEnabled;
                UpdateMacroToggleVisual(tag, isEnabled);
                ApplyMacroChanges();
            }
        }

        private void UpdateMacroToggleVisual(string tag, bool isEnabled)
        {
            Border? border = tag switch
            {
                "Footsteps" => ToggleMacroFootsteps,
                "Gunshots" => ToggleMacroGunshots,
                "Jumpscare" => ToggleMacroJumpscare,
                "Bass" => ToggleMacroBass,
                "Spatial" => ToggleMacroSpatial,
                _ => null
            };
            Ellipse? knob = tag switch
            {
                "Footsteps" => KnobToggleFootsteps,
                "Gunshots" => KnobToggleGunshots,
                "Jumpscare" => KnobToggleJumpscare,
                "Bass" => KnobToggleBass,
                "Spatial" => KnobToggleSpatial,
                _ => null
            };

            if (border != null && knob != null)
            {
                if (isEnabled)
                {
                    border.BorderBrush = BrushAccentOrange;
                    border.Background = new SolidColorBrush(Color.FromRgb(30, 24, 20));
                    knob.Fill = BrushAccentOrange;
                    knob.HorizontalAlignment = HorizontalAlignment.Right;
                }
                else
                {
                    border.BorderBrush = new SolidColorBrush(Color.FromRgb(90, 88, 82));
                    border.Background = new SolidColorBrush(Color.FromRgb(24, 24, 22));
                    knob.Fill = new SolidColorBrush(Color.FromRgb(110, 107, 100));
                    knob.HorizontalAlignment = HorizontalAlignment.Left;
                }
            }
        }

        private void ApplyMacroChanges()
        {
            if (_profileManager == null) return;
            int fb = _macroEnabled.GetValueOrDefault("Footsteps", true) ? _macroValues.GetValueOrDefault("Footsteps", 85) : 0;
            int gl = _macroEnabled.GetValueOrDefault("Gunshots", true) ? _macroValues.GetValueOrDefault("Gunshots", 80) : 0;
            int hd = _macroEnabled.GetValueOrDefault("Jumpscare", true) ? _macroValues.GetValueOrDefault("Jumpscare", 80) : 0;
            int bc = _macroEnabled.GetValueOrDefault("Bass", true) ? _macroValues.GetValueOrDefault("Bass", 70) : 0;
            int sc = _macroEnabled.GetValueOrDefault("Spatial", true) ? _macroValues.GetValueOrDefault("Spatial", 70) : 0;

            _profileManager.ApplyMacroControls(_profileManager.ActiveProfileId, fb, gl, bc, sc, true, hd);
            var prof = _profileManager.GetActiveProfile();
            _apoManager?.ExportToApo(prof, _currentSelectedDeviceId, _isBypassed);
            _ = _engineService.SetBypassAsync("game", _isBypassed);

            RedrawMasterPlot();
            RedrawFlowResponseCurve();
        }

        // =========================================================================
        // 6. MASTER VU METER CIRCULAR 3D LIMPIO (ESCALA: -10, -3, 0, +3, +10 dB)
        // =========================================================================
        private void RedrawCircularMasterVU(double levelNorm)
        {
            if (CanvasMasterCircularVU == null) return;
            CanvasMasterCircularVU.Children.Clear();

            double size = CanvasMasterCircularVU.ActualWidth > 0 ? CanvasMasterCircularVU.ActualWidth : 160.0;
            double cx = size / 2.0;
            double cy = size / 2.0;
            double rBezel = size * 0.48;
            double rDial = size * 0.43;

            var shadow = new Ellipse
            {
                Width = rBezel * 2 + 4, Height = rBezel * 2 + 4,
                Fill = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0))
            };
            Canvas.SetLeft(shadow, cx - rBezel - 1);
            Canvas.SetTop(shadow, cy - rBezel + 2);
            CanvasMasterCircularVU.Children.Add(shadow);

            var bezelBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Color.FromRgb(70, 70, 65), 0.0),
                    new GradientStop(Color.FromRgb(35, 35, 30), 0.5),
                    new GradientStop(Color.FromRgb(15, 15, 12), 1.0)
                }
            };

            var bezel = new Ellipse
            {
                Width = rBezel * 2, Height = rBezel * 2,
                Fill = bezelBrush,
                Stroke = BrushBorderDark,
                StrokeThickness = 1.2
            };
            Canvas.SetLeft(bezel, cx - rBezel);
            Canvas.SetTop(bezel, cy - rBezel);
            CanvasMasterCircularVU.Children.Add(bezel);

            var dialFace = new Ellipse
            {
                Width = rDial * 2, Height = rDial * 2,
                Fill = new SolidColorBrush(Color.FromRgb(14, 14, 12)),
                Stroke = new SolidColorBrush(Color.FromRgb(8, 8, 6)),
                StrokeThickness = 1
            };
            Canvas.SetLeft(dialFace, cx - rDial);
            Canvas.SetTop(dialFace, cy - rDial);
            CanvasMasterCircularVU.Children.Add(dialFace);

            double startAngle = 150.0;
            double endAngle = 390.0;
            double totalSpan = endAngle - startAngle;

            var scaleArc = new System.Windows.Shapes.Path
            {
                Stroke = new SolidColorBrush(Color.FromRgb(60, 60, 55)),
                StrokeThickness = 1.2,
                Data = CreateArcGeometry(cx, cy, rDial - 8, startAngle, endAngle)
            };
            CanvasMasterCircularVU.Children.Add(scaleArc);

            double[] dbValues = { -10.0, -3.0, 0.0, 3.0, 10.0 };
            string[] dbLabels = { "-10", "-3", "0", "+3", "+10" };

            for (int i = 0; i < dbValues.Length; i++)
            {
                double db = dbValues[i];
                double frac = (double)i / (dbValues.Length - 1);
                double angle = startAngle + frac * totalSpan;
                double rad = angle * Math.PI / 180.0;

                bool isWarning = db > 0;
                var tickColor = isWarning ? BrushAccentOrange : new SolidColorBrush(Color.FromRgb(210, 208, 200));

                double r1 = rDial - 13;
                double r2 = rDial - 7;
                double x1 = cx + r1 * Math.Cos(rad);
                double y1 = cy + r1 * Math.Sin(rad);
                double x2 = cx + r2 * Math.Cos(rad);
                double y2 = cy + r2 * Math.Sin(rad);

                var tickLine = new Line
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Stroke = tickColor,
                    StrokeThickness = isWarning ? 2.0 : 1.4,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                CanvasMasterCircularVU.Children.Add(tickLine);

                var tb = new TextBlock
                {
                    Text = dbLabels[i],
                    FontSize = Math.Max(9.0, size * 0.058),
                    FontWeight = FontWeights.Black,
                    Foreground = tickColor
                };
                double rLabel = rDial - (size * 0.16);
                Canvas.SetLeft(tb, cx + rLabel * Math.Cos(rad) - 9);
                Canvas.SetTop(tb, cy + rLabel * Math.Sin(rad) - 7);
                CanvasMasterCircularVU.Children.Add(tb);
            }

            double needleFrac = Math.Clamp(levelNorm, 0.0, 1.0);
            double needleAngle = startAngle + needleFrac * totalSpan;
            double nRad = needleAngle * Math.PI / 180.0;

            double nx = cx + (rDial - 8) * Math.Cos(nRad);
            double ny = cy + (rDial - 8) * Math.Sin(nRad);

            var needleShadow = new Line
            {
                X1 = cx + 1.5, Y1 = cy + 2,
                X2 = nx + 1.5, Y2 = ny + 2,
                Stroke = new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)),
                StrokeThickness = 2.0
            };
            CanvasMasterCircularVU.Children.Add(needleShadow);

            var needle = new Line
            {
                X1 = cx, Y1 = cy,
                X2 = nx, Y2 = ny,
                Stroke = BrushAccentOrange,
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            CanvasMasterCircularVU.Children.Add(needle);

            var pivot = new Ellipse
            {
                Width = 10, Height = 10,
                Fill = new LinearGradientBrush(Color.FromRgb(80, 80, 75), Color.FromRgb(20, 20, 18), 45.0),
                Stroke = new SolidColorBrush(Color.FromRgb(10, 10, 8)),
                StrokeThickness = 1
            };
            Canvas.SetLeft(pivot, cx - 5);
            Canvas.SetTop(pivot, cy - 5);
            CanvasMasterCircularVU.Children.Add(pivot);

            var glassGlare = new System.Windows.Shapes.Path
            {
                Fill = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(1, 1),
                    GradientStops = new GradientStopCollection
                    {
                        new GradientStop(Color.FromArgb(40, 255, 255, 255), 0.0),
                        new GradientStop(Color.FromArgb(12, 255, 255, 255), 0.4),
                        new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.8)
                    }
                },
                Data = new CombinedGeometry
                {
                    GeometryCombineMode = GeometryCombineMode.Intersect,
                    Geometry1 = new EllipseGeometry(new Point(cx, cy), rDial - 1, rDial - 1),
                    Geometry2 = new RectangleGeometry(new Rect(cx - rDial, cy - rDial, rDial * 2, rDial * 0.9))
                }
            };
            CanvasMasterCircularVU.Children.Add(glassGlare);

            double curDb = (levelNorm > 0.01) ? 20.0 * Math.Log10(levelNorm) : -60.0;
            string dbText = (curDb >= 0.0) ? $"+{curDb:0.0} dB" : $"{curDb:0.0} dB";
            if (TxtMasterOutDb != null) TxtMasterOutDb.Text = dbText;
        }

        // =========================================================================
        // 7. ENCODERS ROTATORIOS BEHRINGER X-TOUCH (VIEW 03 - MEZCLADOR)
        // =========================================================================
        private void RedrawAllMixerKnobs()
        {
            foreach (var (channel, volume) in _channelVolumes)
                RefreshChannelControls(channel, volume);
        }

        private void RefreshChannelControls(string channel, int volume)
        {
            var (knob, fader, label, number) = channel switch
            {
                "Game" => (CanvasMixerKnob01Game, FaderGame, TxtMixerVolGame, 1),
                "Chat" => (CanvasMixerKnob02Chat, FaderChat, TxtMixerVolChat, 2),
                "Voice" => (CanvasMixerKnob03Voice, FaderVoice, TxtMixerVolVoice, 3),
                "Music" => (CanvasMixerKnob04Music, FaderMusic, TxtMixerVolMusic, 4),
                "Browser" => (CanvasMixerKnob05Browser, FaderBrowser, TxtMixerVolBrowser, 5),
                "System" => (CanvasMixerKnob06System, FaderSystem, TxtMixerVolSystem, 6),
                "Master" => (CanvasMixerKnob07Master, FaderMaster, TxtMixerVolMaster, 7),
                _ => throw new ArgumentOutOfRangeException(nameof(channel))
            };
            DrawXTouchKnob(knob, number, volume);
            label.Text = $"{volume}%";
            fader.Value = volume;
        }

        private void OnChannelFaderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingUi || sender is not Slider { Tag: string channel }) return;
            int volume = (int)Math.Round(e.NewValue);
            if (_channelVolumes.TryGetValue(channel, out int previous) && previous != volume)
                ApplyMixerChannelVolume(channel, volume);
        }

        private void DrawXTouchKnob(Canvas? canvas, int channelNum, int val)
        {
            if (canvas == null) return;
            canvas.Children.Clear();

            double w = canvas.ActualWidth > 0 ? canvas.ActualWidth : 90.0;
            double h = canvas.ActualHeight > 0 ? canvas.ActualHeight : 90.0;
            double cx = w / 2.0;
            double cy = h / 2.0 + 5.0;

            // 1. Número de Canal Superior en color oscuro sobre el chasis claro (1, 2, 3...)
            var tbNum = new TextBlock
            {
                Text = channelNum.ToString(),
                FontSize = 10.5,
                FontWeight = FontWeights.Black,
                Foreground = BrushTextDark,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Width = 24
            };
            Canvas.SetLeft(tbNum, cx - 12);
            Canvas.SetTop(tbNum, 0);
            canvas.Children.Add(tbNum);

            // Tornillos en esquinas tipo hardware Behringer (+)
            DrawChassisScrew(canvas, 4, 4);
            DrawChassisScrew(canvas, w - 8, 4);

            // 2. Pozo Circular Hundido Oscuro (Recessed Dark Bezel)
            double rWell = w * 0.40;
            var wellShadow = new Ellipse
            {
                Width = rWell * 2 + 2, Height = rWell * 2 + 2,
                Fill = new SolidColorBrush(Color.FromArgb(30, 0, 0, 0))
            };
            Canvas.SetLeft(wellShadow, cx - rWell);
            Canvas.SetTop(wellShadow, cy - rWell + 1);
            canvas.Children.Add(wellShadow);

            var well = new Ellipse
            {
                Width = rWell * 2, Height = rWell * 2,
                Fill = new SolidColorBrush(Color.FromRgb(20, 20, 18)),
                Stroke = new SolidColorBrush(Color.FromRgb(180, 177, 168)),
                StrokeThickness = 1.1
            };
            Canvas.SetLeft(well, cx - rWell);
            Canvas.SetTop(well, cy - rWell);
            canvas.Children.Add(well);

            // 3. Anillo de Segmentos LED Radiales (Outer LED Collar Ring)
            double rCollar = w * 0.33;
            int totalLeds = 13;
            double startAngle = 135.0;
            double totalSpan = 270.0;

            int litLeds = (int)Math.Round((val / 100.0) * totalLeds);

            for (int i = 0; i < totalLeds; i++)
            {
                double angle = startAngle + ((double)i / (totalLeds - 1)) * totalSpan;
                double rad = angle * Math.PI / 180.0;

                bool isLit = (i < litLeds);
                var ledBrush = isLit ? new SolidColorBrush(Color.FromRgb(255, 185, 30)) : new SolidColorBrush(Color.FromRgb(45, 25, 10));

                double x1 = cx + (rCollar - 6) * Math.Cos(rad);
                double y1 = cy + (rCollar - 6) * Math.Sin(rad);
                double x2 = cx + rCollar * Math.Cos(rad);
                double y2 = cy + rCollar * Math.Sin(rad);

                var segment = new Line
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Stroke = ledBrush,
                    StrokeThickness = 2.6,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                canvas.Children.Add(segment);
            }

            // 4. Anillo Interior de Puntos LED (Inner Dot Ring)
            double rDots = w * 0.25;
            for (int i = 0; i < totalLeds; i++)
            {
                double angle = startAngle + ((double)i / (totalLeds - 1)) * totalSpan;
                double rad = angle * Math.PI / 180.0;

                bool isLit = (i < litLeds);
                var dotBrush = isLit ? new SolidColorBrush(Color.FromRgb(255, 95, 0)) : new SolidColorBrush(Color.FromRgb(35, 15, 5));

                double dx = cx + rDots * Math.Cos(rad);
                double dy = cy + rDots * Math.Sin(rad);

                var dot = new Ellipse
                {
                    Width = 2.6, Height = 2.6,
                    Fill = dotBrush
                };
                Canvas.SetLeft(dot, dx - 1.3);
                Canvas.SetTop(dot, dy - 1.3);
                canvas.Children.Add(dot);
            }

            // 5. Pomo Central 3D Negro Mate (Central X-Touch Cap)
            double rKnob = w * 0.19;

            var knobShadow = new Ellipse
            {
                Width = rKnob * 2 + 2, Height = rKnob * 2 + 2,
                Fill = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0))
            };
            Canvas.SetLeft(knobShadow, cx - rKnob - 1);
            Canvas.SetTop(knobShadow, cy - rKnob + 1);
            canvas.Children.Add(knobShadow);

            var knobBody = new Ellipse
            {
                Width = rKnob * 2, Height = rKnob * 2,
                Fill = new RadialGradientBrush
                {
                    Center = new Point(0.4, 0.4),
                    GradientStops = new GradientStopCollection
                    {
                        new GradientStop(Color.FromRgb(55, 55, 50), 0.0),
                        new GradientStop(Color.FromRgb(24, 24, 20), 0.6),
                        new GradientStop(Color.FromRgb(10, 10, 8), 1.0)
                    }
                },
                Stroke = new SolidColorBrush(Color.FromRgb(8, 8, 6)),
                StrokeThickness = 1.2
            };
            Canvas.SetLeft(knobBody, cx - rKnob);
            Canvas.SetTop(knobBody, cy - rKnob);
            canvas.Children.Add(knobBody);

            // Muesca / Indicador en el pomo
            double curAngle = startAngle + (val / 100.0) * totalSpan;
            double curRad = curAngle * Math.PI / 180.0;
            double nx1 = cx + (rKnob * 0.4) * Math.Cos(curRad);
            double ny1 = cy + (rKnob * 0.4) * Math.Sin(curRad);
            double nx2 = cx + (rKnob - 2) * Math.Cos(curRad);
            double ny2 = cy + (rKnob - 2) * Math.Sin(curRad);

            var notch = new Line
            {
                X1 = nx1, Y1 = ny1, X2 = nx2, Y2 = ny2,
                Stroke = new SolidColorBrush(Color.FromRgb(255, 185, 30)),
                StrokeThickness = 2.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(notch);
        }

        private void DrawChassisScrew(Canvas canvas, double x, double y)
        {
            var screw = new Ellipse
            {
                Width = 4, Height = 4,
                Fill = new SolidColorBrush(Color.FromRgb(180, 177, 168)),
                Stroke = new SolidColorBrush(Color.FromRgb(120, 117, 110)),
                StrokeThickness = 0.8
            };
            Canvas.SetLeft(screw, x);
            Canvas.SetTop(screw, y);
            canvas.Children.Add(screw);
        }

        private void OnMixerKnobMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Canvas canvas && canvas.Tag is string key)
            {
                _activeDraggingMixerKnob = canvas;
                _mixerKnobDragStartPos = e.GetPosition(this);
                _mixerKnobDragStartVal = _channelVolumes.GetValueOrDefault(key, 80);
                canvas.CaptureMouse();
            }
        }

        private void OnMixerKnobMouseMove(object sender, MouseEventArgs e)
        {
            if (_activeDraggingMixerKnob != null && _activeDraggingMixerKnob.Tag is string key && e.LeftButton == MouseButtonState.Pressed)
            {
                Point curPos = e.GetPosition(this);
                double deltaY = _mixerKnobDragStartPos.Y - curPos.Y;
                int newVal = Math.Clamp(_mixerKnobDragStartVal + (int)(deltaY * 0.8), 0, 100);

                if (_channelVolumes.TryGetValue(key, out int curVal) && curVal == newVal) return;

                ApplyMixerChannelVolume(key, newVal);
            }
        }

        private void OnMixerKnobMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is Canvas canvas && canvas.Tag is string key)
            {
                int cur = _channelVolumes.GetValueOrDefault(key, 80);
                int delta = e.Delta > 0 ? 3 : -3;
                int newVal = Math.Clamp(cur + delta, 0, 100);
                if (cur == newVal) return;

                ApplyMixerChannelVolume(key, newVal);
            }
        }

        private void ApplyMixerChannelVolume(string channelKey, int val)
        {
            _channelVolumes[channelKey] = val;
            float scalar = val / 100.0f;
            RefreshChannelControls(channelKey, val);

            switch (channelKey)
            {
                case "Game":
                    _sessionManager.SetProcessVolume(GetEffectiveGameProcesses(), scalar);
                    break;
                case "Chat":
                    _sessionManager.SetProcessVolume(new[] { "discord", "discordcanary", "discordptb" }, scalar);
                    break;
                case "Voice":
                    _sessionManager.SetProcessVolume(new[] { "discord", "skype", "teams" }, scalar);
                    break;
                case "Music":
                    _sessionManager.SetProcessVolume(new[] { "spotify", "music", "tidal" }, scalar);
                    break;
                case "Browser":
                    _sessionManager.SetProcessVolume(new[] { "firefox", "chrome", "msedge", "brave" }, scalar);
                    break;
                case "System":
                case "Master":
                    string other = channelKey == "Master" ? "System" : "Master";
                    _channelVolumes[other] = val;
                    RefreshChannelControls(other, val);
                    _sessionManager.SetMasterVolume(scalar);
                    break;
            }
        }

        // =========================================================================
        // 8. MEDIDORES DIGITALES EN ESCALERA LED (BEHRINGER X-TOUCH STYLE)
        // =========================================================================
        private const int MeterFloorDb = -48;
        private const int MeterSegmentCount = 16;

        private static int GetMeterDb(double peak) =>
            peak > 0 ? Math.Clamp((int)Math.Round(20 * Math.Log10(peak)), MeterFloorDb, 0) : MeterFloorDb;

        private static void UpdateMixerPeak(TextBlock readout, double peak)
        {
            int db = GetMeterDb(peak);
            string text = db == MeterFloorDb ? "—" : db.ToString();
            if (readout.Text != text) readout.Text = text;
        }

        private void DrawXTouchDigitalMeter(Canvas canvas, double peakNorm)
        {
            const double gap = 2;
            double height = (canvas.Height - (MeterSegmentCount - 1) * gap) / MeterSegmentCount;
            int lit = (int)Math.Ceiling((GetMeterDb(peakNorm) - MeterFloorDb) / 3.0);

            for (int i = 0; i < MeterSegmentCount; i++)
            {
                Rectangle segment;
                if (i == canvas.Children.Count)
                {
                    segment = new Rectangle
                    {
                        Width = canvas.Width - 4,
                        Height = height,
                        RadiusX = 1,
                        RadiusY = 1
                    };
                    Canvas.SetLeft(segment, 2);
                    Canvas.SetTop(segment, (MeterSegmentCount - 1 - i) * (height + gap));
                    canvas.Children.Add(segment);
                }
                else
                {
                    segment = (Rectangle)canvas.Children[i];
                }

                var fill = i == 15 ? (i < lit ? BrushMeterRedLit : BrushMeterRedDim)
                    : i >= 12 ? (i < lit ? BrushMeterYellowLit : BrushMeterYellowDim)
                    : i < lit ? BrushMeterGreenLit : BrushMeterGreenDim;
                if (segment.Fill != fill) segment.Fill = fill;
            }
        }

        // =========================================================================
        // 9. VÚMETROS EN VIVO A 30 FPS & BARRA DE ADVERTENCIA DE PICO
        // =========================================================================
        private void InitRealAudioMeterTimer()
        {
            _vuTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _vuTimer.Tick += (s, e) =>
            {
                try
                {
                    if (WindowState == WindowState.Minimized) return;

                    bool showOutputMeters = _currentTab is "01_SEÑAL" or "03_NIVEL";
                    if (showOutputMeters) UpdateOutputChannelMeters();

                    float sysPeak = _channelMuted.GetValueOrDefault("System", false)
                        ? 0.0f : _sessionManager.GetMasterPeak();
                    if (_engineClient != null && _engineClient.TryReadMeters(out var em))
                    {
                        float engOut = Math.Max(em.GameOutputPeakL, em.GameOutputPeakR);
                        if (engOut > sysPeak) sysPeak = engOut;
                        if (_currentTab == "00_STUDIO")
                        {
                            ViewModel.Studio.UpdateMeters(em);
                        }
                        if (_currentTab == "06_RUTAS")
                        {
                            PbGameIn.Value = Math.Clamp(Math.Max(em.GameInputPeakL, em.GameInputPeakR), 0f, 1f);
                            PbGameOut.Value = Math.Clamp(engOut, 0f, 1f);
                            PbGameGr.Value = Math.Clamp(em.GameGainReductionDb, 0f, 24f);
                            PbMicIn.Value = Math.Clamp(em.MicInputPeak, 0f, 1f);
                            PbMicOut.Value = Math.Clamp(em.MicOutputPeak, 0f, 1f);
                            PbMicGr.Value = Math.Clamp(em.MicGainReductionDb, 0f, 24f);
                            if ((++_routeHealthPollTick % 15) == 0 && !_watchdogChecking && _consecutiveWatchdogTimeouts == 0)
                                UpdateRouteHealthBadges();
                        }
                    }
                    if (showOutputMeters)
                    {
                        UpdateChannelSignal("System", sysPeak, CardSrcSystem, LightSrcSystem, GlowSrcSystem, CanvasDigitalMeter06System, TxtMixerDbSystem);
                    }

                    double curMaster = _channelSmoothedPeaks.GetValueOrDefault("Master", 0.0);
                    curMaster = (sysPeak > curMaster) ? sysPeak : (curMaster * 0.84);
                    _channelSmoothedPeaks["Master"] = curMaster;

                    if (_currentTab == "03_NIVEL")
                    {
                        DrawXTouchDigitalMeter(CanvasDigitalMeterMaster, curMaster);
                        UpdateMixerPeak(TxtMixerDbMaster, curMaster);
                        UpdatePeakWarningBar(curMaster);
                    }
                    else if (_currentTab == "01_SEÑAL")
                    {
                        RedrawCircularMasterVU(curMaster);
                        UpdateMasterLeds(curMaster);
                        UpdateFlowResponseCurve(sysPeak);
                    }

                    UpdateSidebarSpectrum(sysPeak);
                }
                catch { }
            };
            _vuTimer.Start();
        }

        private void UpdateOutputChannelMeters()
        {
            // 1. GAME PEAK
            float gamePeak = 0.0f;
            if (!_channelMuted.GetValueOrDefault("Game", false))
            {
                var (_, _, p) = _sessionManager.GetProcessAudioStatus(GetEffectiveGameProcesses());
                gamePeak = p;
            }
            UpdateChannelSignal("Game", gamePeak, CardSrcGame, LightSrcGame, GlowSrcGame, CanvasDigitalMeter01Game, TxtMixerDbGame);

            // 2. CHAT / DISCORD PEAK
            float chatPeak = 0.0f;
            if (!_channelMuted.GetValueOrDefault("Chat", false))
            {
                var (_, _, p) = _sessionManager.GetProcessAudioStatus(new[] { "discord", "discordcanary", "discordptb" });
                chatPeak = p;
            }
            UpdateChannelSignal("Chat", chatPeak, CardSrcChat, LightSrcChat, GlowSrcChat, CanvasDigitalMeter02Chat, TxtMixerDbChat);

            // 3. VOICE PEAK
            UpdateChannelSignal("Voice", chatPeak * 0.9f, CardSrcVoice, LightSrcVoice, GlowSrcVoice, CanvasDigitalMeter03Voice, TxtMixerDbVoice);

            // 4. MUSIC PEAK
            float musicPeak = 0.0f;
            if (!_channelMuted.GetValueOrDefault("Music", false))
            {
                var (_, _, p) = _sessionManager.GetProcessAudioStatus(new[] { "spotify", "music" });
                musicPeak = p;
            }
            UpdateChannelSignal("Music", musicPeak, CardSrcMusic, LightSrcMusic, GlowSrcMusic, CanvasDigitalMeter04Music, TxtMixerDbMusic);

            // 5. BROWSER PEAK
            float browserPeak = 0.0f;
            if (!_channelMuted.GetValueOrDefault("Browser", false))
            {
                var (_, _, p) = _sessionManager.GetProcessAudioStatus(new[] { "firefox", "chrome", "msedge" });
                browserPeak = p;
            }
            UpdateChannelSignal("Browser", browserPeak, CardSrcBrowser, LightSrcBrowser, GlowSrcBrowser, CanvasDigitalMeter05Browser, TxtMixerDbBrowser);
        }

        private void UpdateChannelSignal(string key, float realPeak, Border? card, Ellipse? light, System.Windows.Media.Effects.DropShadowEffect? glow, Canvas meterCanvas, TextBlock peakReadout)
        {
            double cur = _channelSmoothedPeaks.GetValueOrDefault(key, 0.0);
            double target = realPeak;
            cur = (target > cur) ? target : (cur * 0.82);
            _channelSmoothedPeaks[key] = cur;

            // Actualizar luz simulada en la pestaña 01 SEÑAL (FUENTES)
            bool isMuted = _channelMuted.GetValueOrDefault(key, false);
            if (_currentTab == "01_SEÑAL" && light != null && glow != null)
            {
                if (isMuted || cur < 0.02)
                {
                    // Reposo / Silencio
                    light.Fill = new SolidColorBrush(Color.FromRgb(54, 52, 46));
                    glow.Opacity = 0.0;
                    glow.BlurRadius = 0.0;
                    if (card != null) card.BorderBrush = BrushBorderDark;
                }
                else if (cur >= 0.80)
                {
                    // EXAGERADO / SATURACIÓN: ROJO MUY BRILLANTE
                    Color redCol = Color.FromRgb(255, 23, 68);
                    light.Fill = new SolidColorBrush(redCol);
                    glow.Color = redCol;
                    glow.Opacity = 1.0;
                    glow.BlurRadius = 16.0;
                    if (card != null) card.BorderBrush = new SolidColorBrush(Color.FromRgb(255, 40, 30));
                }
                else
                {
                    // SEÑAL NORMAL: Ilumina proporcionalmente (de verde a ámbar cálido)
                    double norm = cur / 0.80; // 0.0 a 1.0
                    byte r = (byte)(norm * 255);
                    byte g = (byte)(230 - norm * 35);
                    byte b = (byte)(118 - norm * 90);
                    Color sigCol = Color.FromRgb(r, g, b);

                    light.Fill = new SolidColorBrush(sigCol);
                    glow.Color = sigCol;
                    glow.Opacity = Math.Min(1.0, 0.35 + norm * 0.65);
                    glow.BlurRadius = 3.0 + norm * 12.0;
                    if (card != null) card.BorderBrush = BrushBorderDark;
                }
            }

            // Actualizar medidor digital en la pestaña 03 NIVEL
            if (_currentTab == "03_NIVEL")
            {
                DrawXTouchDigitalMeter(meterCanvas, cur);
                UpdateMixerPeak(peakReadout, cur);
            }
        }

        private void UpdatePeakWarningBar(double peak)
        {
            bool atLimit = peak >= 0.999;
            var visibility = atLimit ? Visibility.Visible : Visibility.Collapsed;
            if (BadgeMasterClip.Visibility != visibility)
            {
                BadgeMasterClip.Visibility = visibility;
                BorderClipWarning.BorderBrush = atLimit ? BrushLedOnClip : BrushBorderDark;
                DotClipWarning.Fill = atLimit ? BrushLedOnClip : BrushLedOff;
                TxtClipWarningMsg.Foreground = atLimit ? BrushAccentOrange : BrushTextDim;
                TxtClipWarningMsg.Text = atLimit ? "PICO AL LÍMITE · BAJA EL MASTER" : "SISTEMA EN MONITOREO";
            }

            int db = GetMeterDb(peak);
            string headroom = db == MeterFloorDb ? "MARGEN: ≥48 dB" : $"MARGEN: {-db} dB";
            if (TxtClipThresholdVal.Text != headroom) TxtClipThresholdVal.Text = headroom;
        }

        private void UpdateMasterLeds(double peak)
        {
            bool isCompActive = peak > 0.45;
            if (DotLedComp != null) DotLedComp.Fill = isCompActive ? BrushLedOnComp : BrushLedOff;
            if (TxtLedComp != null) TxtLedComp.Foreground = isCompActive ? BrushTextWhite : BrushTextDim;

            bool isPeakActive = peak > 0.70;
            if (DotLedPeak != null) DotLedPeak.Fill = isPeakActive ? BrushLedOnPeak : BrushLedOff;
            if (TxtLedPeak != null) TxtLedPeak.Foreground = isPeakActive ? BrushTextWhite : BrushTextDim;

            bool isClipActive = peak >= 0.98;
            if (DotLedClip != null) DotLedClip.Fill = isClipActive ? BrushLedOnClip : BrushLedOff;
            if (TxtLedClip != null) TxtLedClip.Foreground = isClipActive ? BrushTextWhite : BrushTextDim;
        }

        private void UpdateSidebarSpectrum(float peak)
        {
            if (CanvasSidebarSpectrum == null || CanvasSidebarSpectrum.ActualWidth < 10) return;
            double w = CanvasSidebarSpectrum.ActualWidth;
            double h = CanvasSidebarSpectrum.ActualHeight;
            int bars = 22;
            double bw = w / bars;

            // RTA Real de Consola Digital mediante FFT de audio en vivo
            _rtaAnalyzer.GetRtaBands(_rtaBands24, peak);

            for (int i = 0; i < bars; i++)
            {
                float energy = _rtaBands24[i];
                double bh = Math.Max(2, energy * h);

                var children = CanvasSidebarSpectrum.Children;
                if (i == children.Count) children.Add(new Rectangle { Fill = BrushAccentOrange });
                var r = (Rectangle)children[i];
                r.Width = Math.Max(1, bw - 1.5);
                r.Height = bh;
                Canvas.SetLeft(r, i * bw);
                Canvas.SetTop(r, h - bh);
            }
        }

        // =========================================================================
        // 10. CONTROL DE MUTE & DIM
        // =========================================================================
        private void OnChannelMuteClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;

            string key = "Game";
            if (btn == BtnMixerMuteChat || btn == BtnSrcMuteChat) key = "Chat";
            else if (btn == BtnMixerMuteVoice || btn == BtnSrcMuteVoice) key = "Voice";
            else if (btn == BtnMixerMuteMusic || btn == BtnSrcMuteMusic) key = "Music";
            else if (btn == BtnMixerMuteBrowser || btn == BtnSrcMuteBrowser) key = "Browser";
            else if (btn == BtnMixerMuteSystem || btn == BtnSrcMuteSys) key = "System";

            bool newState = !_channelMuted.GetValueOrDefault(key, false);
            _channelMuted[key] = newState;

            switch (key)
            {
                case "Game": _sessionManager.SetProcessMute(GetEffectiveGameProcesses(), newState); break;
                case "Chat": _sessionManager.SetProcessMute(new[] { "discord", "discordcanary", "discordptb" }, newState); break;
                case "Voice": _sessionManager.SetProcessMute(new[] { "discord", "skype" }, newState); break;
                case "Music": _sessionManager.SetProcessMute(new[] { "spotify" }, newState); break;
                case "Browser": _sessionManager.SetProcessMute(new[] { "firefox", "chrome", "msedge" }, newState); break;
                case "System": _sessionManager.SetMasterMute(newState); break;
            }

            UpdateMuteVisuals(btn, newState);
        }

        private void UpdateMuteVisuals(Button btn, bool isMuted)
        {
            if (isMuted)
            {
                btn.BorderBrush = BrushAccentOrange;
                btn.BorderThickness = new Thickness(1.5);
                btn.Foreground = BrushAccentOrange;
                btn.Background = (SolidColorBrush)FindResource("AccentOrangeSoft");
            }
            else
            {
                btn.BorderBrush = BrushBorderDark;
                btn.BorderThickness = new Thickness(1);
                btn.Foreground = BrushTextDark;
                btn.Background = BrushBgMain;
            }
        }

        private void OnMasterDimClick(object sender, RoutedEventArgs e)
        {
            int cur = _channelVolumes.GetValueOrDefault("Master", 100);
            int newVal = (cur > 20) ? 20 : 100;
            ApplyMixerChannelVolume("Master", newVal);
        }

        // =========================================================================
        // 11. RENDERIZADO DEL TRAZADO MAESTRO (VIEW 02 - TRAZADO)
        // =========================================================================
        private void OnPlotCanvasSizeChanged(object sender, SizeChangedEventArgs e)
        {
            RedrawMasterPlot();
        }

        private void RedrawMasterPlot()
        {
            if (CanvasMasterPlot == null || CanvasMasterPlot.ActualWidth < 10 || CanvasMasterPlot.ActualHeight < 40 || _profileManager == null) return;

            CanvasMasterPlot.Children.Clear();
            double w = CanvasMasterPlot.ActualWidth;
            double h = CanvasMasterPlot.ActualHeight;
            double zeroY = h / 2.0;

            DrawCornerBrackets(CanvasMasterPlot, w, h);

            double minF = 20.0, maxF = 20000.0;
            double[] freqs = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
            foreach (var f in freqs)
            {
                double x = (Math.Log10(f) - Math.Log10(minF)) / (Math.Log10(maxF) - Math.Log10(minF)) * w;
                var vLine = new Line
                {
                    X1 = x, Y1 = 15, X2 = x, Y2 = h - 25,
                    Stroke = BrushBorderLight,
                    StrokeThickness = 0.8,
                    StrokeDashArray = new DoubleCollection { 2, 3 }
                };
                CanvasMasterPlot.Children.Add(vLine);

                string fText = f >= 1000 ? $"{f / 1000}k" : $"{f}";
                var tb = new TextBlock
                {
                    Text = fText,
                    FontSize = 8,
                    FontWeight = FontWeights.Bold,
                    Foreground = BrushTextMuted
                };
                Canvas.SetLeft(tb, x - 6);
                Canvas.SetTop(tb, h - 18);
                CanvasMasterPlot.Children.Add(tb);
            }

            DrawMacroTag(CanvasMasterPlot, 40, minF, maxF, w, h, "HPF");
            DrawMacroTag(CanvasMasterPlot, 210, minF, maxF, w, h, "GUN");
            DrawMacroTag(CanvasMasterPlot, 2800, minF, maxF, w, h, "FOOT");
            DrawMacroTag(CanvasMasterPlot, 4800, minF, maxF, w, h, "LIM");

            var zeroLine = new Line
            {
                X1 = 15, Y1 = zeroY, X2 = w - 15, Y2 = zeroY,
                Stroke = BrushBorderLight,
                StrokeThickness = 1
            };
            CanvasMasterPlot.Children.Add(zeroLine);

            var profile = _profileManager.GetActiveProfile();
            var bands = _isBypassed ? new List<EqBand>() : profile.EqBands;
            var points = DspEngine.CalculateFrequencyCurve(bands, 140);

            var fillPoly = new Polygon
            {
                Fill = new SolidColorBrush(Color.FromArgb(30, 255, 152, 104))
            };
            fillPoly.Points.Add(new Point(15, h - 25));

            var curve = new Polyline { Stroke = BrushAccentOrange, StrokeThickness = 2.2 };
            var strongest = points.OrderByDescending(point => point.GainDb).First();
            TxtVernierGain.Text = $"{strongest.GainDb:+0.0;-0.0;0.0} dB";
            TxtVernierFreq.Text = strongest.GainDb > 0 ? $"{strongest.FrequencyHz:0} Hz" : "—";

            foreach (var pt in points)
            {
                double freqClamped = Math.Max(pt.FrequencyHz, minF);
                double x = (Math.Log10(freqClamped) - Math.Log10(minF)) / (Math.Log10(maxF) - Math.Log10(minF)) * w;
                double y = Math.Clamp(zeroY - (pt.GainDb / 14.0) * (h / 2.0 - 30.0), 15, h - 25);
                curve.Points.Add(new Point(x, y));
                fillPoly.Points.Add(new Point(x, y));
            }
            fillPoly.Points.Add(new Point(w - 15, h - 25));

            CanvasMasterPlot.Children.Add(fillPoly);
            CanvasMasterPlot.Children.Add(curve);

            var tbPlus12 = new TextBlock { Text = "+12", FontSize = 8, FontWeight = FontWeights.Bold, Foreground = BrushTextMuted };
            Canvas.SetLeft(tbPlus12, 6);
            Canvas.SetTop(tbPlus12, zeroY - (12.0 / 14.0) * (h / 2.0 - 30.0) - 5);
            CanvasMasterPlot.Children.Add(tbPlus12);

            var tbMinus12 = new TextBlock { Text = "-12", FontSize = 8, FontWeight = FontWeights.Bold, Foreground = BrushTextMuted };
            Canvas.SetLeft(tbMinus12, 6);
            Canvas.SetTop(tbMinus12, zeroY + (12.0 / 14.0) * (h / 2.0 - 30.0) - 5);
            CanvasMasterPlot.Children.Add(tbMinus12);
        }

        private void DrawMacroTag(Canvas canvas, double freq, double minF, double maxF, double w, double h, string tag)
        {
            double x = (Math.Log10(freq) - Math.Log10(minF)) / (Math.Log10(maxF) - Math.Log10(minF)) * w;
            
            var line = new Line
            {
                X1 = x, Y1 = h - 35, X2 = x, Y2 = h - 25,
                Stroke = BrushAccentOrange,
                StrokeThickness = 2
            };
            canvas.Children.Add(line);

            var tb = new TextBlock
            {
                Text = tag,
                FontSize = 7,
                FontWeight = FontWeights.Black,
                Foreground = BrushAccentOrange
            };
            Canvas.SetLeft(tb, x - 8);
            Canvas.SetTop(tb, h - 45);
            canvas.Children.Add(tb);
        }

        private void DrawCornerBrackets(Canvas canvas, double w, double h)
        {
            double arm = 10.0;
            canvas.Children.Add(new Line { X1 = 0, Y1 = 0, X2 = arm, Y2 = 0, Stroke = BrushTextDark, StrokeThickness = 1.5 });
            canvas.Children.Add(new Line { X1 = 0, Y1 = 0, X2 = 0, Y2 = arm, Stroke = BrushTextDark, StrokeThickness = 1.5 });
            canvas.Children.Add(new Line { X1 = w, Y1 = 0, X2 = w - arm, Y2 = 0, Stroke = BrushTextDark, StrokeThickness = 1.5 });
            canvas.Children.Add(new Line { X1 = w, Y1 = 0, X2 = w, Y2 = arm, Stroke = BrushTextDark, StrokeThickness = 1.5 });
            canvas.Children.Add(new Line { X1 = 0, Y1 = h, X2 = arm, Y2 = h, Stroke = BrushTextDark, StrokeThickness = 1.5 });
            canvas.Children.Add(new Line { X1 = 0, Y1 = h, X2 = 0, Y2 = h - arm, Stroke = BrushTextDark, StrokeThickness = 1.5 });
            canvas.Children.Add(new Line { X1 = w, Y1 = h, X2 = w - arm, Y2 = h, Stroke = BrushTextDark, StrokeThickness = 1.5 });
            canvas.Children.Add(new Line { X1 = w, Y1 = h, X2 = w, Y2 = h - arm, Stroke = BrushTextDark, StrokeThickness = 1.5 });
        }

        private readonly Rectangle[] _spectrumBars = new Rectangle[RealtimeRtaAnalyzer.BandCount];
        private Size _spectrumSize;
        private bool _spectrumEqDirty = true;
        private bool _spectrumBypassed;

        private void RedrawFlowResponseCurve()
        {
            _spectrumEqDirty = true;
            UpdateFlowResponseCurve(0);
        }

        private void UpdateFlowResponseCurve(float peak)
        {
            if (_currentTab != "01_SEÑAL" || _profileManager == null) return;
            var canvas = CanvasFlowResponseCurve;
            var size = canvas.RenderSize;
            if (size.Width < 10 || size.Height < 10) return;

            // La geometría de EQ solo cambia al editar el perfil o redimensionar el panel.
            if (size != _spectrumSize || _spectrumEqDirty || _spectrumBypassed != _isBypassed)
            {
                _spectrumSize = size;
                _spectrumEqDirty = false;
                _spectrumBypassed = _isBypassed;
                canvas.Children.Clear();
                var fill = (Brush)FindResource("SignalMint");
                double column = size.Width / _spectrumBars.Length;
                for (int i = 0; i < _spectrumBars.Length; i++)
                {
                    var bar = _spectrumBars[i] ??= new Rectangle { Fill = fill, Opacity = 0.82 };
                    bar.Width = Math.Max(1, column - 2);
                    Canvas.SetLeft(bar, i * column);
                    Canvas.SetBottom(bar, 0);
                    canvas.Children.Add(bar);
                }

                var profile = _profileManager.GetActiveProfile();
                var points = DspEngine.CalculateFrequencyCurve(_isBypassed ? Array.Empty<EqBand>() : profile.EqBands, _spectrumBars.Length);
                var line = new Polyline { Stroke = BrushAccentOrange, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
                for (int i = 0; i < points.Count; i++)
                {
                    double x = size.Width * i / (points.Count - 1);
                    double y = size.Height * (0.5 - points[i].GainDb / 28.0);
                    line.Points.Add(new Point(x, y));
                }
                canvas.Children.Add(line);
            }

            _rtaAnalyzer.GetRtaBands(_rtaBands64, peak);
            for (int i = 0; i < _spectrumBars.Length; i++)
                _spectrumBars[i].Height = Math.Clamp(_rtaBands64[i], 0, 1) * size.Height;
        }

        // =========================================================================
        // 12. RELOJ & TELEMETRÍA (VIEW 05 - AJUSTES)
        // =========================================================================
        private void InitClockTimer()
        {
            _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _clockTimer.Tick += (s, e) =>
            {
                if (TxtClock != null) TxtClock.Text = DateTime.Now.ToString("HH:mm:ss");
                var elapsed = DateTime.Now - _sessionStartTime;
                if (TxtDiagSessionTime != null)
                {
                    TxtDiagSessionTime.Text = $"Tiempo de sesión · {elapsed:hh\\:mm\\:ss}";
                }
            };
            _clockTimer.Start();
        }

        private void OnSampleRateClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            if (BtnSample44 != null) BtnSample44.Background = BrushBgMain;
            if (BtnSample48 != null) BtnSample48.Background = BrushBgMain;
            if (BtnSample96 != null) BtnSample96.Background = BrushBgMain;

            btn.Background = BrushBgDark;
            btn.Foreground = BrushTextWhite;
        }

        private void OnTestToneClick(object sender, RoutedEventArgs e)
        {
            MessageBox.Show("Tono de prueba de 1 kHz generado a través del endpoint activo para verificación acústica.", "Calibración Táctica", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OnLoadPresetClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag && _profileManager != null)
            {
                string pid = tag == "cine" ? "cine" : "vanguardia";
                _profileManager.SetActiveProfile(pid);
                UpdateUiFromActiveProfile();
                MessageBox.Show($"Programa {pid.ToUpper()} cargado exitosamente.", "SONDA · MK I", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void OnFactoryResetClick(object sender, RoutedEventArgs e)
        {
            InitChannelStates();
            UpdateUiFromActiveProfile();
            MessageBox.Show("Parámetros de fábrica restaurados.", "SONDA · MK I", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OnMonitorToggleClick(object sender, RoutedEventArgs e) => SetBypass(sender == BtnMonitorA);

        private void OnBypassToggleClick(object sender, RoutedEventArgs e) => SetBypass(!_isBypassed);

        private void SetBypass(bool bypass)
        {
            if (_isBypassed == bypass) return;
            _isBypassed = bypass;
            var selected = (Brush)FindResource("AccentOrangeSoft");
            BtnMonitorA.Background = bypass ? selected : BrushBgMain;
            BtnMonitorB.Background = bypass ? BrushBgMain : selected;
            BtnMonitorA.Foreground = bypass ? BrushAccentOrange : BrushTextDark;
            BtnMonitorB.Foreground = bypass ? BrushTextDark : BrushAccentOrange;
            BtnSidebarMotor.Content = bypass ? "○ BYPASS" : "● MOTOR";
            var prof = _profileManager?.GetActiveProfile() ?? new AudioProfile();
            _apoManager?.ExportToApo(prof, _currentSelectedDeviceId, _isBypassed);
            _ = _engineService.SetBypassAsync("game", _isBypassed);
            RedrawMasterPlot();
        }

        private void OnWatcherProcessDetected(string profileId, bool isGame, string detectedProc)
        {
            Dispatcher.Invoke(() =>
            {
                if (_profileManager == null) return;
                var prof = _profileManager.Profiles.GetValueOrDefault(profileId) ?? _profileManager.GetActiveProfile();

                if (isGame && profileId != _profileManager.ActiveProfileId)
                {
                    _profileManager.SetActiveProfile(profileId);
                    UpdateUiFromActiveProfile();
                }

                if (TxtHeaderEngineStatus != null)
                {
                    string fsTag = (_watcher?.IsFullScreen ?? false) ? " [PANTALLA COMPLETA]" : "";
                    TxtHeaderEngineStatus.Text = isGame ? $"Juego · {detectedProc.ToUpper()}{fsTag}" : "Audio de Windows";
                }

                _apoManager?.ExportToApo(prof, _currentSelectedDeviceId, isBypassed: _isBypassed);
            });
        }

        private void UpdateUiFromActiveProfile()
        {
            if (_profileManager == null) return;
            var prof = _profileManager.GetActiveProfile();
            TxtConsoleProfile.Text = prof.Name;
            _macroValues["Footsteps"] = prof.MacroControls.FootstepsBoost;
            _macroValues["Gunshots"] = prof.MacroControls.GunshotLimiter;
            _macroValues["Jumpscare"] = prof.MacroControls.HeavyWeaponDampener;
            _macroValues["Bass"] = prof.MacroControls.BassCleanup;
            _macroValues["Spatial"] = prof.MacroControls.SpatialClarity;

            UpdateMacroReadout("Footsteps", prof.MacroControls.FootstepsBoost);
            UpdateMacroReadout("Gunshots", prof.MacroControls.GunshotLimiter);
            UpdateMacroReadout("Jumpscare", prof.MacroControls.HeavyWeaponDampener);
            UpdateMacroReadout("Bass", prof.MacroControls.BassCleanup);
            UpdateMacroReadout("Spatial", prof.MacroControls.SpatialClarity);

            RedrawAllDials();
            RedrawMasterPlot();
            RedrawFlowResponseCurve();
        }

        private void SyncRealVolumeStates()
        {
            try
            {
                float masterVol = _sessionManager.GetMasterVolume();
                int masterPct = (int)Math.Round(masterVol * 100);
                _channelVolumes["System"] = masterPct;
                _channelVolumes["Master"] = masterPct;

                var (gVol, _, _) = _sessionManager.GetProcessAudioStatus(GetEffectiveGameProcesses());
                _channelVolumes["Game"] = (int)Math.Round(gVol * 100);

                var (cVol, _, _) = _sessionManager.GetProcessAudioStatus(new[] { "discord", "discordcanary" });
                _channelVolumes["Chat"] = (int)Math.Round(cVol * 100);

                var (bVol, _, _) = _sessionManager.GetProcessAudioStatus(new[] { "firefox", "chrome", "msedge" });
                _channelVolumes["Browser"] = (int)Math.Round(bVol * 100);

                RedrawAllMixerKnobs();
            }
            catch { }
        }

        // =========================================================================
        // 13. VENTANA (MINIMIZAR, MAXIMIZAR, CERRAR)
        // =========================================================================
        private void OnMinimizeClick(object sender, RoutedEventArgs e)
        {
            this.WindowState = WindowState.Minimized;
        }

        private void OnMaximizeClick(object sender, RoutedEventArgs e)
        {
            this.WindowState = (this.WindowState == WindowState.Maximized) ? WindowState.Normal : WindowState.Maximized;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            StopClipsProcess();
            this.Close();
        }

        private System.Diagnostics.Process? _clipsProcess;

        private void StartClipsProcessIfNeeded()
        {
            try
            {
                if (System.Diagnostics.Process.GetProcessesByName("AudioHD.Clips").Length > 0) return;
                string exe = System.IO.Path.Combine(AppContext.BaseDirectory, "AudioHD.Clips.exe");
                if (!File.Exists(exe)) return;
                _clipsProcess = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                });
            }
            catch { }
        }

        private void StopClipsProcess()
        {
            try
            {
                _ = SendClipsCommandAsync("{\"version\":1,\"cmd\":\"shutdown\"}");
                if (_clipsProcess is { HasExited: false }) _clipsProcess.Kill();
            }
            catch { }
        }

        private void StartClipsMonitorTimer()
        {
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += async (_, _) =>
            {
                string? resp = await System.Threading.Tasks.Task.Run(() => SendClipsCommandSync("{\"version\":1,\"cmd\":\"get_state\"}"));
                if (string.IsNullOrWhiteSpace(resp))
                {
                    ViewModel.Shell.UpdateClipsState(false, false, 0, 0, 0, null, 0);
                    return;
                }
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(resp);
                    var r = doc.RootElement;
                    bool armed = r.TryGetProperty("armed", out var a) && a.GetBoolean();
                    double sec = r.TryGetProperty("buffer_seconds", out var bs) ? bs.GetDouble() : 0;
                    double fps = r.TryGetProperty("actual_fps", out var f) ? f.GetDouble() : 0;
                    double ram = r.TryGetProperty("ram_mb", out var rm) ? rm.GetDouble() : 0;
                    string? path = null;
                    ulong bytes = 0;
                    if (r.TryGetProperty("last_clip", out var lc))
                    {
                        if (lc.TryGetProperty("path", out var p)) path = p.GetString();
                        if (lc.TryGetProperty("size_bytes", out var sb)) bytes = sb.GetUInt64();
                    }
                    ViewModel.Shell.UpdateClipsState(true, armed, sec, fps, ram, path, bytes);
                }
                catch { }
            };
            timer.Start();
        }

        private async System.Threading.Tasks.Task HandleClipsActionAsync(string action)
        {
            if (action == "restart")
            {
                try
                {
                    foreach (var p in System.Diagnostics.Process.GetProcessesByName("AudioHD.Clips")) p.Kill();
                    foreach (var p in System.Diagnostics.Process.GetProcessesByName("ffmpeg")) p.Kill();
                }
                catch { }
                StartClipsProcessIfNeeded();
                return;
            }
            string cmd = action switch
            {
                "arm" => "{\"version\":1,\"cmd\":\"arm\"}",
                "disarm" => "{\"version\":1,\"cmd\":\"disarm\"}",
                "save_clip" => "{\"version\":1,\"cmd\":\"save_clip\"}",
                _ => "{\"version\":1,\"cmd\":\"get_state\"}"
            };
            await SendClipsCommandAsync(cmd);
            if (action == "save_clip") RefreshSavedClipsList();
        }

        private async System.Threading.Tasks.Task RefreshClipsAudioDevicesAsync()
        {
            var res = await _engineService.ListDevicesAsync();
            if (!res.Ok) return;
            Dispatcher.Invoke(() =>
            {
                if (CmbClipsGameAudio != null)
                {
                    CmbClipsGameAudio.ItemsSource = res.Render;
                    int idx = res.Render.FindIndex(d => d.Name.Contains("HyperX", StringComparison.OrdinalIgnoreCase));
                    CmbClipsGameAudio.SelectedIndex = idx >= 0 ? idx : (res.Render.Count > 0 ? 0 : -1);
                }
                if (CmbClipsMicAudio != null)
                {
                    CmbClipsMicAudio.ItemsSource = res.Capture;
                    int idx = res.Capture.FindIndex(d => d.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase));
                    if (idx < 0) idx = res.Capture.FindIndex(d => d.Name.Contains("JBL", StringComparison.OrdinalIgnoreCase));
                    CmbClipsMicAudio.SelectedIndex = idx >= 0 ? idx : (res.Capture.Count > 0 ? 0 : -1);
                }
            });
        }

        private sealed record SavedClipCard(string FileName, string FullPath, string MetaText, string? ThumbnailPath);

        private void RefreshSavedClipsList()
        {
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "AudioHD_Clips");
                    if (!Directory.Exists(dir)) return;
                    string thumbDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AudioHD_Thumbs");
                    Directory.CreateDirectory(thumbDir);

                    var files = new DirectoryInfo(dir).GetFiles("*.mp4");
                    Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                    var cards = new System.Collections.Generic.List<SavedClipCard>();
                    string ffmpegExe = @"D:\Dev\ffmpeg\bin\ffmpeg.exe";

                    foreach (var f in files)
                    {
                        string thumb = System.IO.Path.Combine(thumbDir, System.IO.Path.GetFileNameWithoutExtension(f.Name) + ".jpg");
                        if (!File.Exists(thumb) && File.Exists(ffmpegExe) && f.Length > 1024)
                        {
                            try
                            {
                                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpegExe,
                                    $"-y -hide_banner -loglevel error -ss 00:00:01 -i \"{f.FullName}\" -vframes 1 -q:v 5 -vf scale=240:-1 \"{thumb}\"")
                                {
                                    UseShellExecute = false,
                                    CreateNoWindow = true,
                                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                                });
                                p?.WaitForExit(3000);
                            }
                            catch { }
                        }
                        string? validThumb = File.Exists(thumb) ? thumb : null;
                        string meta = $"{f.LastWriteTime:dd/MM/yyyy HH:mm} · {f.Length / (1024.0 * 1024.0):0.0} MB";
                        cards.Add(new SavedClipCard(f.Name, f.FullName, meta, validThumb));
                    }

                    Dispatcher.Invoke(() =>
                    {
                        if (LstSavedClips != null) LstSavedClips.ItemsSource = cards;
                    });
                }
                catch { }
            });
        }

        private void OnClipCardClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement { Tag: string path } && File.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
        }

        private void OnClipsRefreshListClick(object sender, RoutedEventArgs e) => RefreshSavedClipsList();

        private void OnClipsOpenFolderClick(object sender, RoutedEventArgs e)
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "AudioHD_Clips");
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start("explorer.exe", dir);
        }

        private async void OnClipsApplyAudioClick(object sender, RoutedEventArgs e)
        {
            string g = (CmbClipsGameAudio?.SelectedItem as EngineDeviceInfo)?.Name ?? "";
            string m = (CmbClipsMicAudio?.SelectedItem as EngineDeviceInfo)?.Name ?? "";
            string qTag = (CmbClipsQuality?.SelectedItem as ComboBoxItem)?.Tag as string ?? "discord_20mb";
            int dur = int.TryParse((CmbClipsDuration?.SelectedItem as ComboBoxItem)?.Tag as string, out int d) ? d : 30;
            var (w, h, fps, br) = qTag switch
            {
                "ligero" => (1280, 720, 30, 2500),
                "alta" => (1920, 1080, 60, 8000),
                _ => (1280, 720, 60, 4800)
            };
            string json = System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1,
                cmd = "set_config",
                preset = qTag,
                duration_s = dur,
                width = w,
                height = h,
                fps,
                bitrate_kbps = br,
                game_audio_device = g,
                mic_audio_device = m
            });
            await SendClipsCommandAsync(json);
        }

        private static System.Threading.Tasks.Task<string?> SendClipsCommandAsync(string json) =>
            System.Threading.Tasks.Task.Run(() => SendClipsCommandSync(json));

        private static string? SendClipsCommandSync(string json)
        {
            try
            {
                using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", "audiohd_clips", System.IO.Pipes.PipeDirection.InOut);
                pipe.Connect(400);
                var utf8 = new System.Text.UTF8Encoding(false);
                using var w = new StreamWriter(pipe, utf8, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
                using var r = new StreamReader(pipe, utf8, leaveOpen: true);
                w.WriteLine(json);
                return r.ReadLine();
            }
            catch
            {
                return null;
            }
        }
    }
}
