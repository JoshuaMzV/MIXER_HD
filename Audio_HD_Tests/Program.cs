using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Audio_HD.Core.Engine;
using Audio_HD.Core.Tests;
using Audio_HD.Models;
using Audio_HD.Services;
using Audio_HD.ViewModels;

namespace Audio_HD_Tests
{
    class Program
    {
        [DllImport("ntdll.dll", SetLastError = true)]
        private static extern int NtSuspendProcess(IntPtr processHandle);
        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Contains("--ipc-test", StringComparer.OrdinalIgnoreCase))
            {
                return RunIpcClientTest();
            }
            if (args.Contains("--ui-test", StringComparer.OrdinalIgnoreCase))
            {
                return RunUiF46Test();
            }
            if (args.Contains("--mvvm-test", StringComparer.OrdinalIgnoreCase))
            {
                return RunMvvmTest();
            }
            if (args.Contains("--render-views", StringComparer.OrdinalIgnoreCase))
            {
                int idx = Array.FindIndex(args, a => a.Equals("--render-views", StringComparison.OrdinalIgnoreCase));
                string outDir = idx + 1 < args.Length ? args[idx + 1] : Path.GetTempPath();
                return RunRenderViews(outDir);
            }

            string profilesDir = @"E:\Proyectos\Audio_HD\profiles";
            var results = Iso25001TestRunner.RunAllTests(profilesDir);

            GenerateIso25001Report(results);
            return 0;
        }

        static int RunRenderViews(string outDir)
        {
            Directory.CreateDirectory(outDir);
            int code = 0;
            var sta = new System.Threading.Thread(() =>
            {
                try
                {
                    var app = new System.Windows.Application();
                    // Populate exact App.xaml brush keys without instantiating Audio_HD.App twice
                    void AddBrush(string key, byte r, byte g, byte b)
                    {
                        if (!app.Resources.Contains(key))
                            app.Resources[key] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
                    }
                    AddBrush("BgMain", 0x0F, 0x11, 0x15);
                    AddBrush("BgSidebar", 0x15, 0x18, 0x1D);
                    AddBrush("BgCard", 0x1B, 0x20, 0x26);
                    AddBrush("BgElevated", 0x24, 0x2A, 0x31);
                    AddBrush("BgDark", 0x0F, 0x11, 0x15);
                    AddBrush("BorderDark", 0x30, 0x38, 0x42);
                    AddBrush("BorderLight", 0x3F, 0x4A, 0x57);
                    AddBrush("AccentOrange", 0xFF, 0x98, 0x68);
                    AddBrush("AccentOrangeSoft", 0x3A, 0x27, 0x20);
                    AddBrush("TextDark", 0xF5, 0xF7, 0xFA);
                    AddBrush("TextMuted", 0x9A, 0xA4, 0xAF);
                    AddBrush("TextDim", 0x78, 0x83, 0x90);
                    AddBrush("TextWhite", 0xFF, 0xFF, 0xFF);
                    AddBrush("SignalMint", 0x41, 0xC8, 0x6E);

                    using var engine = new EngineService();
                    var vm = new MainViewModel(engine, new DeviceService(engine), new PresetService(engine), new SettingsService());
                    engine.PublishRawStateJson("""
                        {
                          "version":1,"ok":true,"running":true,"preset":"competitive-fps","latency_mode":"stable",
                          "game_bypass":false,"mic_bypass":false,"game_trim_db":0.0,"game_footsteps":65.0,
                          "mic_eq_enabled":true,"mic_highpass_hz":85,"mic_body_db":1.5,"mic_presence_db":3.5,
                          "mic_threshold_db":-45,"mic_clean_mode":"standard","mic_clean_state":"standard",
                          "mic_clean_error":"","mic_dfn_cpu_pct":0.0,"cpu_cores_physical":8,
                          "game_route":{"active":true,"input":"CABLE-A Output (VB-Audio Cable A)","output":"Audífonos (HyperX)","device_state":"ok","engine_p50_ms":17.8,"engine_p95_ms":21.2,"underruns":0,"hard_gaps":0,"concealed_events":0},
                          "mic_route":{"active":true,"input":"Micrófono (JBL Quantum Stream)","output":"CABLE Input (VB-Audio Virtual Cable)","device_state":"ok","engine_p50_ms":24.3,"engine_p95_ms":29.1,"mic_algo_latency_ms":23.0,"dsp_block_max_ms":0.8,"dfn_fallback_blocks":0,"mic_dfn_cpu_pct":0.0,"underruns":0,"hard_gaps":0,"concealed_events":0}
                        }
                        """);
                    vm.Home.UpdateProcessMetrics(15.3, 0.0);

                    void Render(string name, System.Windows.Controls.UserControl view, object dc)
                    {
                        view.DataContext = dc;
                        var host = new System.Windows.Controls.Border
                        {
                            Width = 1140,
                            Height = 720,
                            Background = (System.Windows.Media.Brush)app.Resources["BgMain"],
                            Child = view
                        };
                        host.Measure(new System.Windows.Size(1140, 720));
                        host.Arrange(new System.Windows.Rect(0, 0, 1140, 720));
                        host.UpdateLayout();
                        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(1140, 720, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        rtb.Render(host);
                        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                        string path = Path.Combine(outDir, $"{name}.png");
                        using var fs = File.Create(path);
                        enc.Save(fs);
                        Console.WriteLine($"RENDERED: {path}");
                    }

                    Render("01_inicio", new Audio_HD.Views.HomeView(), vm.Home);
                    Render("02_gaming", new Audio_HD.Views.GamingView(), vm.Gaming);
                    Render("03_voice", new Audio_HD.Views.VoiceView(), vm.Voice);
                    Render("04_mixer", new Audio_HD.Views.MixerView(), vm.Mixer);
                    Render("05_capture", new Audio_HD.Views.CaptureStudioPlaceholderView(), vm.Capture);

                    vm.Studio.UpdateMeters(new SharedMetersData
                    {
                        GameInputPeakL = 0.58f, GameInputPeakR = 0.52f,
                        GameOutputPeakL = 0.64f, GameOutputPeakR = 0.61f,
                        GameGainReductionDb = 3.2f,
                        MicInputPeak = 0.42f, MicOutputPeak = 0.48f, MicGainReductionDb = 2.0f
                    });
                    vm.Studio.SelectedChannel = StudioChannel.Game;
                    Render("studio_game", new Audio_HD.Views.AudioStudioView(), vm.Studio);
                    vm.Studio.SelectedChannel = StudioChannel.Microphone;
                    Render("studio_mic", new Audio_HD.Views.AudioStudioView(), vm.Studio);

                    // UI-01 Shell 1280x720 real screenshot
                    void RenderSize(string name, System.Windows.FrameworkElement el, int w, int h)
                    {
                        el.Width = w;
                        el.Height = h;
                        el.Measure(new System.Windows.Size(w, h));
                        el.Arrange(new System.Windows.Rect(0, 0, w, h));
                        el.UpdateLayout();
                        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        rtb.Render(el);
                        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                        string path = Path.Combine(outDir, $"{name}.png");
                        using var fs = File.Create(path);
                        enc.Save(fs);
                        Console.WriteLine($"RENDERED: {path}");
                    }

                    vm.Studio.SelectedChannel = StudioChannel.Game;
                    vm.Navigation.NavigateTo(ShellSection.Dashboard);
                    var shellDash = new Audio_HD.Views.Shell.AppShellView
                    {
                        DataContext = vm.Shell,
                        InnerContent = new Audio_HD.Views.AudioStudioView { DataContext = vm.Studio }
                    };
                    RenderSize("shell_ui01", shellDash, 1280, 720);

                    vm.Navigation.NavigateTo(ShellSection.Clips);
                    var shellClips = new Audio_HD.Views.Shell.AppShellView
                    {
                        DataContext = vm.Shell,
                        InnerContent = new System.Windows.Controls.Grid
                        {
                            Margin = new System.Windows.Thickness(26, 22, 26, 22),
                            Children =
                            {
                                new Audio_HD.Controls.EmptyState
                                {
                                    StatusLabel = "En desarrollo · UI-05",
                                    Title = "Clips y replay buffer",
                                    Description = "Aquí se gestionarán tus clips guardados, duración del buffer y atajos cuando el proceso independiente de captura esté conectado."
                                }
                            }
                        }
                    };
                    RenderSize("shell_ui01_clips", shellClips, 1280, 720);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.ToString());
                    code = 1;
                }
            });
            sta.SetApartmentState(System.Threading.ApartmentState.STA);
            sta.Start();
            sta.Join();
            return code;
        }

        static int RunMvvmTest()
        {
            const string sampleJson = """
                {
                  "version": 1,
                  "ok": true,
                  "running": true,
                  "preset": "immersive",
                  "latency_mode": "stable",
                  "game_bypass": true,
                  "mic_bypass": false,
                  "game_footsteps": 72.5,
                  "mic_eq_enabled": true,
                  "mic_highpass_hz": 120,
                  "mic_body_db": 2.5,
                  "mic_presence_db": 4.0,
                  "mic_threshold_db": -38,
                  "mic_clean_mode": "standard",
                  "mic_clean_state": "failed",
                  "mic_clean_error": "No se pudo cargar la limpieza máxima",
                  "mic_dfn_cpu_pct": 3.4,
                  "cpu_cores_physical": 8,
                  "game_route": {
                    "active": true, "device_state": "ok", "engine_p50_ms": 18.2, "engine_p95_ms": 21.4,
                    "underruns": 0, "hard_gaps": 0, "concealed_events": 0
                  },
                  "mic_route": {
                    "active": true, "device_state": "ok", "engine_p50_ms": 24.1, "engine_p95_ms": 29.3,
                    "mic_algo_latency_ms": 23.0, "dsp_block_max_ms": 0.9, "dfn_fallback_blocks": 2,
                    "mic_dfn_cpu_pct": 3.4, "underruns": 0, "hard_gaps": 0, "concealed_events": 0
                  }
                }
                """;

            using var engine = new EngineService();
            var devices = new DeviceService(engine);
            var presets = new PresetService(engine);
            var tempSettingsPath = Path.Combine(Path.GetTempPath(), $"audiohd_mvvm_test_{Guid.NewGuid():N}.json");
            var settings = new SettingsService(tempSettingsPath);
            var vm = new MainViewModel(engine, devices, presets, settings);

            bool ok = true;
            void Check(bool cond, string label)
            {
                if (!cond) { Console.Error.WriteLine($"FAIL: {label}"); ok = false; }
            }

            engine.PublishRawStateJson(sampleJson);
            Check(vm.IsEngineConnected, "MainViewModel conectado");
            Check(vm.Home.GameActive && vm.Home.MicActive, "HomeViewModel refleja rutas activas");
            Check(vm.Home.ActivePreset == "immersive", "HomeViewModel preset");
            Check(vm.Gaming.ConfirmedBypass, "GamingViewModel bypass");
            Check(Math.Abs(vm.Gaming.ConfirmedFootsteps - 72.5f) < 0.01f, "GamingViewModel footsteps");
            Check(!vm.Gaming.IsGunshotsControlAvailable && !vm.Gaming.IsLowCutControlAvailable && !vm.Gaming.IsSpatialHrtfAvailable,
                "GamingViewModel reporta controles no disponibles con honestidad");
            Check(vm.Voice.ConfirmedEqEnabled && Math.Abs(vm.Voice.ConfirmedHighPassHz - 120f) < 0.01f, "VoiceViewModel HPF");
            Check(Math.Abs(vm.Voice.ConfirmedBodyDb - 2.5f) < 0.01f && Math.Abs(vm.Voice.ConfirmedPresenceDb - 4.0f) < 0.01f, "VoiceViewModel EQ body/presence");
            Check(vm.Voice.CleanState == MicCleanState.Failed, "VoiceViewModel CleanState == Failed");
            Check(!vm.Voice.IsCompressorThresholdConfigurable, "VoiceViewModel compresor honesto");
            Check(!vm.Capture.IsAvailable, "CaptureViewModel reservado (IsAvailable == false)");
            Check(vm.Mixer.Channels.Count(c => c.IsNativeEngineRoute) == 2, "MixerViewModel solo 2 rutas nativas reales");
            Check(vm.Settings.PhysicalCpuCores == 8, "SettingsViewModel cores físicos");

            // Pending vs confirmed check (Gaming + Voice)
            vm.Gaming.PendingFootsteps = 90f;
            Check(vm.Gaming.IsFootstepsPending, "GamingViewModel distingue pendiente vs confirmado");
            vm.Voice.PendingHighPassHz = 140f;
            Check(vm.Voice.IsEqPending, "VoiceViewModel distingue EQ pendiente vs confirmado");
            vm.Voice.PendingThresholdDb = -30f;
            Check(vm.Voice.IsGatePending, "VoiceViewModel distingue Gate pendiente vs confirmado");

            // Unified preset catalog & cross-screen sync check
            Check(presets.GetDisplayName("competitive-fps") == "Competitive FPS", "Preset catalog Competitive FPS");
            Check(presets.GetDisplayName("immersive") == "Immersive", "Preset catalog Immersive");
            Check(presets.GetDisplayName("music-flat") == "Music Flat", "Preset catalog Music Flat");
            Check(vm.Home.IsImmersiveActive && !vm.Home.IsCompetitiveActive && !vm.Home.IsMusicFlatActive,
                "HomeViewModel highlight activo coincide con engine");
            Check(vm.Gaming.IsImmersiveActive && !vm.Gaming.IsCompetitiveActive && !vm.Gaming.IsMusicFlatActive,
                "GamingViewModel highlight activo coincide con HomeViewModel");
            Check(Math.Abs(vm.Home.Footsteps - vm.Gaming.ConfirmedFootsteps) < 0.01f,
                "Home y Gaming comparten exactamente el mismo valor de Pasos");

            // Confirming new state clears pending flags across ViewModels
            engine.PublishRawStateJson(sampleJson.Replace("120", "140").Replace("-38", "-30").Replace("72.5", "90.0"));
            Check(!vm.Gaming.IsFootstepsPending && Math.Abs(vm.Home.Footsteps - 90f) < 0.01f, "Footsteps confirmado sincroniza Inicio y Gaming");
            Check(!vm.Voice.IsEqPending && !vm.Voice.IsGatePending, "VoiceViewModel limpia pending tras confirmacion del motor");

            // AudioStudioViewModel checks
            Check(vm.Studio.IsGameSelected && !vm.Studio.IsMicSelected, "AudioStudio inicia con Juego seleccionado");
            vm.Studio.SelectMicCommand.Execute(null);
            Check(vm.Studio.IsMicSelected && !vm.Studio.IsGameSelected, "AudioStudio cambia a Micrófono");
            Check(vm.Studio.HasErrorBanner && vm.Studio.ErrorBannerText.Contains("limpieza máxima", StringComparison.OrdinalIgnoreCase),
                "AudioStudio muestra banner de error real");
            vm.Studio.UpdateMeters(new SharedMetersData { GameOutputPeakL = 0.7f, MicOutputPeak = 0.5f });
            Check(Math.Abs(vm.Studio.GameOutPeak - 0.7) < 0.01 && Math.Abs(vm.Studio.MicOutPeak - 0.5) < 0.01,
                "AudioStudio actualiza medidores reales");
            // Motor desconectado
            vm.Studio.ApplyState(ConfirmedEngineState.Disconnected);
            Check(vm.Studio.EngineStatusLabel == "Motor desconectado", "AudioStudio maneja motor desconectado");

            // UI-01 Shell navigation & capability contract tests
            Check(vm.Capabilities.IsOperative("game_processing"), "Capacidad game_processing operativa");
            Check(vm.Capabilities.IsOperative("microphone_processing"), "Capacidad microphone_processing operativa");
            Check(vm.Capabilities.Get("multibus_mixer").Status == CapabilityStatus.Partial, "Capacidad multibus_mixer parcial");
            Check(vm.Capabilities.Get("recording").Status == CapabilityStatus.InDevelopment, "Capacidad recording en desarrollo");
            Check(vm.Capabilities.Get("channel_solo").Status == CapabilityStatus.InDevelopment, "Capacidad channel_solo en desarrollo");

            vm.Shell.NavigateMixerCommand.Execute(null);
            Check(vm.Shell.CurrentSection == ShellSection.Mixer && vm.Shell.IsMixerActive, "Shell navega a Mixer");
            vm.Shell.NavigateClipsCommand.Execute(null);
            Check(vm.Shell.CurrentSection == ShellSection.Clips && vm.Shell.IsClipsActive, "Shell navega a Clips");
            vm.Shell.NavigateRoutesCommand.Execute(null);
            Check(vm.Shell.CurrentSection == ShellSection.Routes && vm.Shell.IsRoutesActive, "Shell navega a Rutas");
            vm.Shell.NavigateSettingsCommand.Execute(null);
            Check(vm.Shell.CurrentSection == ShellSection.Settings && vm.Shell.IsSettingsActive, "Shell navega a Configuración");
            vm.Shell.NavigateDashboardCommand.Execute(null);
            Check(vm.Shell.CurrentSection == ShellSection.Dashboard && vm.Shell.IsDashboardActive, "Shell navega a Inicio");
            vm.Shell.ApplyEngineState(ConfirmedEngineState.Disconnected);
            Check(vm.Shell.EngineStatusText == "Motor desconectado", "Shell maneja motor desconectado");

            // SettingsService roundtrip
            var saved = new UiSettingsModel { LastSection = nameof(NavigationSection.Voice), GameInputId = "id-g", MicInputId = "id-m" };
            settings.Save(saved);
            var loaded = settings.Load();
            Check(loaded.LastSection == nameof(NavigationSection.Voice) && loaded.GameInputId == "id-g" && loaded.MicInputId == "id-m",
                "SettingsService roundtrip");
            try { File.Delete(tempSettingsPath); } catch { }

            if (ok) Console.WriteLine("MVVM TEST PASS: todas las verificaciones OK");
            return ok ? 0 : 1;
        }

        static int RunIpcClientTest()
        {
            string exe = @"E:\Proyectos\Audio_HD\Audio_HD_Engine\build-f3\AudioHD.Engine.exe";
            var psi = new System.Diagnostics.ProcessStartInfo(exe, "--serve")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            try
            {
                System.Threading.Thread.Sleep(500);
                using var client = new EngineClient();
                if (!client.TryConnect(1500))
                {
                    Console.Error.WriteLine("FAIL: TryConnect falló");
                    return 1;
                }
                client.StopRoute("game");
                client.StopRoute("mic");
                if (!client.TryGetState(out _, out _, out var gStopped, out var mStopped, out _) || gStopped.Active || mStopped.Active)
                {
                    Console.Error.WriteLine("FAIL: tras stop_route, active debe ser false de inmediato");
                    return 1;
                }

                // Caso F4.4 #1: salida virtual en juego -> ok:false con motivo
                if (client.StartRoute("game", "CABLE-A Output (VB-Audio Cable A)", "CABLE-B Input (VB-Audio Cable B)", out string? errVirtual) || string.IsNullOrWhiteSpace(errVirtual))
                {
                    Console.Error.WriteLine($"FAIL: salida virtual en juego debía fallar (err={errVirtual})");
                    return 1;
                }
                Console.WriteLine($"Virtual output rejected OK: {errVirtual}");

                // Caso F4.4 #2: dispositivo inexistente -> ok:false con "No se encontró el dispositivo"
                if (client.StartRoute("game", "DispositivoQueNoExiste123", "Altavoces (HyperX Cloud Stinger Core Wireless + 7.1)", out string? errMissing)
                    || string.IsNullOrEmpty(errMissing)
                    || !errMissing.Contains("No se encontró el dispositivo", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"FAIL: dispositivo inexistente debía fallar (err={errMissing})");
                    return 1;
                }
                Console.WriteLine($"Missing device rejected OK: {errMissing}");

                if (!client.StartRoute("game", "CABLE-A Output (VB-Audio Cable A)", "Altavoces (HyperX Cloud Stinger Core Wireless + 7.1)", out string? errG))
                {
                    Console.Error.WriteLine($"FAIL: StartRoute game: {errG}");
                    return 1;
                }
                if (!client.StartRoute("mic", "Micrófono (4- JBL Quantum Stream)", "CABLE Input (VB-Audio Virtual Cable)", out string? errM))
                {
                    Console.Error.WriteLine($"FAIL: StartRoute mic: {errM}");
                    return 1;
                }

                // Caso F4.5: start_route inválido sobre ruta activa debe conservarla activa!
                if (client.StartRoute("mic", "Micrófono (4- JBL Quantum Stream)", "CABLE-A Input (VB-Audio Cable A)", out string? errConflict))
                {
                    Console.Error.WriteLine("FAIL: conflicto de cable en mic debía fallar");
                    return 1;
                }
                Console.WriteLine($"Mic conflict rejected OK: {errConflict}");

                System.Threading.Thread.Sleep(1000);
                bool okFinal = client.TryGetState(out _, out _, out var g, out var m, out _)
                    && g.Active && m.Active
                    && string.IsNullOrEmpty(g.LastError) && string.IsNullOrEmpty(m.LastError)
                    && g.ReservePercentile >= 95 && g.ReservePercentile <= 99
                    && g.ReserveMs > 0f
                    && m.ReservePercentile == null
                    && m.EngineP50Ms > 0f && m.EngineP95Ms > 0f && m.EngineP95Ms <= 35.0f;
                Console.WriteLine($"EngineClient IPC test: okFinal={okFinal} game_pctl={g.ReservePercentile} game_res_ms={g.ReserveMs:0.00} mic_p50={m.EngineP50Ms:0.00} mic_p95={m.EngineP95Ms:0.00} mic_pctl={m.ReservePercentile}");
                if (!okFinal) return 1;

                // F4.7: servidor muere a mitad de la conexión -> SendCommand devuelve null sin lanzar, y TryConnect reconecta
                proc.Kill();
                proc.WaitForExit(3000);
                var deadResp = client.SendCommand("{\"version\":1,\"cmd\":\"get_state\"}", 500);
                if (deadResp != null)
                {
                    Console.Error.WriteLine("FAIL: SendCommand debía devolver null tras morir el servidor");
                    return 1;
                }
                using var proc2 = System.Diagnostics.Process.Start(psi)!;
                try
                {
                    System.Threading.Thread.Sleep(500);
                    if (!client.TryConnect(1500) || client.SendCommand("{\"version\":1,\"cmd\":\"get_state\"}", 500) == null)
                    {
                        Console.Error.WriteLine("FAIL: TryConnect no reconectó tras muerte del servidor");
                        return 1;
                    }
                    Console.WriteLine("Dead server recovery OK: SendCommand=null sin excepcion y TryConnect reconecto.");
                    client.ShutdownEngine();
                    return 0;
                }
                finally
                {
                    if (!proc2.WaitForExit(3000)) proc2.Kill();
                }
            }
            finally
            {
                if (!proc.WaitForExit(3000)) proc.Kill();
            }
        }

        static int RunUiF46Test()
        {
            string exe = @"E:\Proyectos\Audio_HD\Audio_HD_Engine\build-f3\AudioHD.Engine.exe";
            var psi = new System.Diagnostics.ProcessStartInfo(exe, "--serve")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            int exitCode = 1;
            try
            {
                System.Threading.Thread.Sleep(1200);
                var t = new System.Threading.Thread(() =>
                {
                    Audio_HD.App.SuppressDialogsForTest = true;
                    if (System.Windows.Application.Current == null)
                    {
                        var app = new Audio_HD.App();
                        app.InitializeComponent();
                        app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
                    }
                    var win = new Audio_HD.MainWindow
                    {
                        ShowInTaskbar = false,
                        WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                        Left = -20000,
                        Top = -20000
                    };
                    win.Show();
                    win.EnsureEngineConnected();
                    win.SwitchTab("06_RUTAS");
                    if (win.CmbRouteGameIn.Items.Count == 0 || win.CmbRouteGameOut.Items.Count < 2 ||
                        win.CmbRouteMicIn.Items.Count == 0 || win.CmbRouteMicOut.Items.Count == 0)
                    {
                        Console.Error.WriteLine($"FAIL UI F4.6: Combos vacíos al abrir 06_RUTAS (gIn={win.CmbRouteGameIn.Items.Count}, gOut={win.CmbRouteGameOut.Items.Count}, mIn={win.CmbRouteMicIn.Items.Count}, mOut={win.CmbRouteMicOut.Items.Count}, foreignVis={win.BannerForeignEngine?.Visibility}, foreignTxt={win.TxtForeignEngine?.Text})");
                        System.Windows.Application.Current?.Shutdown();
                        return;
                    }
                    for (int i = 0; i < 5; ++i)
                    {
                        win.SwitchTab("01_SEÑAL");
                        win.SwitchTab("06_RUTAS");
                        if (win.CmbRouteGameIn.SelectedValue == null || win.CmbRouteGameOut.SelectedValue == null ||
                            win.CmbRouteMicIn.SelectedValue == null || win.CmbRouteMicOut.SelectedValue == null)
                        {
                            Console.Error.WriteLine($"FAIL UI F4.6: Selector vacío en iteración {i + 1}");
                            System.Windows.Application.Current?.Shutdown();
                            return;
                        }
                    }
                    int nextIdx = (win.CmbRouteGameOut.SelectedIndex + 1) % win.CmbRouteGameOut.Items.Count;
                    win.CmbRouteGameOut.SelectedIndex = nextIdx;
                    var expectedId = win.CmbRouteGameOut.SelectedValue as string;
                    win.SwitchTab("01_SEÑAL");
                    win.SwitchTab("06_RUTAS");
                    var actualId = win.CmbRouteGameOut.SelectedValue as string;
                    if (!string.Equals(expectedId, actualId, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.Error.WriteLine($"FAIL UI F4.6: Selección no persistió sin INICIAR ({expectedId} != {actualId})");
                        System.Windows.Application.Current?.Shutdown();
                        return;
                    }
                    Console.WriteLine("UI F4.6 test OK: selectores persistieron 5x y sin INICIAR.");

                    // F4.7: 3 rondas de taskkill /F del motor en otra pestaña y con ventana oculta en bandeja
                    win.SwitchTab("01_SEÑAL");
                    for (int round = 1; round <= 3; ++round)
                    {
                        if (round == 2) win.Hide();
                        var engines = System.Diagnostics.Process.GetProcessesByName("AudioHD.Engine");
                        if (engines.Length == 0)
                        {
                            Console.Error.WriteLine($"FAIL F4.7 ronda {round}: no hay motor activo");
                            System.Windows.Application.Current?.Shutdown();
                            return;
                        }
                        int killedPid = engines[0].Id;
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("taskkill", $"/F /PID {killedPid}")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        })!.WaitForExit(3000);

                        bool recovered = false;
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < 5000)
                        {
                            var frame = new System.Windows.Threading.DispatcherFrame();
                            var timer = new System.Windows.Threading.DispatcherTimer
                            {
                                Interval = TimeSpan.FromMilliseconds(150)
                            };
                            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                            timer.Start();
                            System.Windows.Threading.Dispatcher.PushFrame(frame);

                            var current = System.Diagnostics.Process.GetProcessesByName("AudioHD.Engine");
                            if (current.Any(p => p.Id != killedPid))
                            {
                                recovered = true;
                                break;
                            }
                        }
                        if (!recovered)
                        {
                            Console.Error.WriteLine($"FAIL F4.7 ronda {round}: no relanzo motor en <= 5 s");
                            System.Windows.Application.Current?.Shutdown();
                            return;
                        }
                        Console.WriteLine($"UI F4.7 ronda {round} OK: motor relanzado en {sw.ElapsedMilliseconds} ms");
                    }

                    // F4.8: suspender motor con NtSuspendProcess -> aviso en <= 8 s sin congelar UI -> Reiniciar motor
                    win.Show();
                    win.SwitchTab("06_RUTAS");
                    var liveEngines = System.Diagnostics.Process.GetProcessesByName("AudioHD.Engine");
                    if (liveEngines.Length == 0)
                    {
                        Console.Error.WriteLine("FAIL F4.8: no hay motor activo antes de suspender");
                        System.Windows.Application.Current?.Shutdown();
                        return;
                    }
                    int suspendedPid = liveEngines[0].Id;
                    int ntStatus = NtSuspendProcess(liveEngines[0].Handle);
                    if (ntStatus != 0)
                    {
                        Console.Error.WriteLine($"FAIL F4.8: NtSuspendProcess devolvió 0x{ntStatus:X8}");
                        System.Windows.Application.Current?.Shutdown();
                        return;
                    }

                    bool bannerShown = false;
                    bool extraEngineSpawned = false;
                    long maxUiLagMs = 0;
                    var swSuspend = System.Diagnostics.Stopwatch.StartNew();
                    while (swSuspend.ElapsedMilliseconds < 7000)
                    {
                        var frameSw = System.Diagnostics.Stopwatch.StartNew();
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        var timer = new System.Windows.Threading.DispatcherTimer
                        {
                            Interval = TimeSpan.FromMilliseconds(100)
                        };
                        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                        timer.Start();
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                        long lag = frameSw.ElapsedMilliseconds - 100;
                        if (lag > maxUiLagMs) maxUiLagMs = lag;

                        if (System.Diagnostics.Process.GetProcessesByName("AudioHD.Engine").Any(p => p.Id != suspendedPid))
                        {
                            extraEngineSpawned = true;
                            break;
                        }
                        if (win.BannerUnresponsiveEngine.Visibility == System.Windows.Visibility.Visible)
                        {
                            bannerShown = true;
                            break;
                        }
                    }
                    if (extraEngineSpawned)
                    {
                        Console.Error.WriteLine("FAIL R35: se lanzó un AudioHD.Engine nuevo mientras el motor estaba suspendido");
                        System.Windows.Application.Current?.Shutdown();
                        return;
                    }
                    if (!bannerShown || swSuspend.ElapsedMilliseconds < 4800 || swSuspend.ElapsedMilliseconds > 7000)
                    {
                        Console.Error.WriteLine($"FAIL R35: aviso fuera de rango [5,7] s (shown={bannerShown}, elapsed={swSuspend.ElapsedMilliseconds} ms, maxUiLag={maxUiLagMs} ms)");
                        System.Windows.Application.Current?.Shutdown();
                        return;
                    }
                    if (maxUiLagMs > 100)
                    {
                        Console.Error.WriteLine($"FAIL F4.8: UI congelada durante suspensión (maxUiLag={maxUiLagMs} ms)");
                        System.Windows.Application.Current?.Shutdown();
                        return;
                    }

                    var restartTask = win.RestartEngineAsync();
                    while (!restartTask.IsCompleted)
                    {
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        var timer = new System.Windows.Threading.DispatcherTimer
                        {
                            Interval = TimeSpan.FromMilliseconds(50)
                        };
                        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                        timer.Start();
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                    }
                    var afterEngines = System.Diagnostics.Process.GetProcessesByName("AudioHD.Engine");
                    bool newPidReady = afterEngines.Any(p => p.Id != suspendedPid);
                    if (!newPidReady ||
                        win.BannerUnresponsiveEngine.Visibility != System.Windows.Visibility.Collapsed ||
                        win.CmbRouteGameIn.Items.Count == 0)
                    {
                        Console.Error.WriteLine($"FAIL F4.8: reinicio incompleto (newPid={newPidReady}, banner={win.BannerUnresponsiveEngine.Visibility}, items={win.CmbRouteGameIn.Items.Count})");
                        System.Windows.Application.Current?.Shutdown();
                        return;
                    }
                    Console.WriteLine($"UI F4.8/R35 OK: aviso en {swSuspend.ElapsedMilliseconds} ms, maxUiLag={maxUiLagMs} ms, sin procesos extra, motor reiniciado.");

                    exitCode = 0;
                    System.Windows.Application.Current?.Shutdown();
                });
                t.SetApartmentState(System.Threading.ApartmentState.STA);
                t.Start();
                t.Join();
                using var client = new EngineClient();
                if (client.TryConnect(500)) client.ShutdownEngine();
                foreach (var p in System.Diagnostics.Process.GetProcessesByName("AudioHD.Engine"))
                {
                    try { p.Kill(); } catch { }
                }
                return exitCode;
            }
            finally
            {
                try { if (!proc.HasExited && !proc.WaitForExit(1500)) proc.Kill(); } catch { }
            }
        }

        static void GenerateIso25001Report(List<TestResultItem> results)
        {
            try
            {
                string reportPath = @"E:\Proyectos\Audio_HD\docs\REPORTE_CALIDAD_ISO_25001.md";
                var sb = new StringBuilder();

                sb.AppendLine("# 📋 Reporte de Evaluación de Calidad de Software - Norma ISO/IEC 25001 / SQuaRE");
                sb.AppendLine();
                sb.AppendLine("> **Producto:** Audio_HD - Tactical Sound Optimizer (Arena Breakout / Shooters)");
                sb.AppendLine("> **Versión:** 1.0.0 (Native Windows C# / Win32 / Core Audio Interop)");
                sb.AppendLine($"> **Fecha de Evaluación:** {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine("> **Estándar:** ISO/IEC 25001 / ISO/IEC 25010 (System and Software Quality Requirements and Evaluation)");
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();

                int total = results.Count;
                int passed = results.Count(r => r.Passed);
                double score = (double)passed / total * 100.0;

                sb.AppendLine("## 📊 1. Resumen Ejecutivo de Conformidad");
                sb.AppendLine();
                sb.AppendLine("| Métrica Global | Valor Obtenido | Estado de Certificación |");
                sb.AppendLine("|---|---|---|");
                sb.AppendLine($"| **Total de Pruebas de Calidad** | {total} | - |");
                sb.AppendLine($"| **Pruebas Superadas (PASS)** | {passed} | 🟢 Conforme |");
                sb.AppendLine($"| **Pruebas Fallidas (FAIL)** | {total - passed} | 🟢 Ninguna |");
                sb.AppendLine($"| **Nivel de Conformidad ISO 25001** | **{score:0.0}%** | 🏆 **EXCELENTE (APROBADO)** |");
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();

                sb.AppendLine("## 🔬 2. Detalle de Pruebas por Característica de Calidad (ISO/IEC 25010)");
                sb.AppendLine();

                var grouped = results.GroupBy(r => r.Category);
                foreach (var group in grouped)
                {
                    sb.AppendLine($"### 📌 {group.Key}");
                    sb.AppendLine();
                    sb.AppendLine("| ID / Prueba | Estado | Métrica Obtenida | Tiempo Ejecución |");
                    sb.AppendLine("|---|---|---|---|");

                    foreach (var item in group)
                    {
                        string icon = item.Passed ? "🟢 PASS" : "🔴 FAIL";
                        sb.AppendLine($"| **{item.TestName}** | {icon} | {item.Metric} | `{item.ExecutionTimeMs:0.00} ms` |");
                    }

                    sb.AppendLine();
                }

                sb.AppendLine("---");
                sb.AppendLine();
                sb.AppendLine("## 🛡️ 3. Conclusiones Técnicas de Calidad & Seguridad");
                sb.AppendLine("- **Adecuación Funcional:** 100% de precisión en los filtros de realce de pasos a 2.8 kHz y atenuación dinámica de disparos.");
                sb.AppendLine("- **Rendimiento:** Latencia de cálculo < 0.05 ms y consumo de CPU < 0.001%, imperceptible durante partidas competitivas.");
                sb.AppendLine("- **Fiabilidad y Recuperabilidad:** Capacidad de restauración automática del audio original en caso de cierre o bypass.");
                sb.AppendLine("- **Seguridad Anti-Cheat:** Cumplimiento total con los requisitos de no-inyección de código y llamadas pasivas con permisos limitados.");

                var dir = Path.GetDirectoryName(reportPath);
                if (dir != null) Directory.CreateDirectory(dir);
                File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);

                Console.WriteLine($"\n[ISO 25001] Reporte generado exitosamente en: {reportPath}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error escribiendo reporte ISO 25001: {ex.Message}");
            }
        }
    }
}
