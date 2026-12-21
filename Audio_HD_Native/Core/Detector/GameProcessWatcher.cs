using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Audio_HD.Core.Native;
using Audio_HD.Core.Profiles;

namespace Audio_HD.Core.Detector
{
    public class GameProcessWatcher : IDisposable
    {
        private readonly ProfileManager _profileManager;
        private readonly int _scanIntervalMs;
        private Thread? _workerThread;
        private bool _running;

        public bool Enabled { get; set; } = true;
        public string? CurrentDetectedGame { get; private set; }
        public string? CurrentActiveProcess { get; private set; }
        public string? CurrentActiveTitle { get; private set; }
        public bool IsFullScreen { get; private set; }

        private string? _lastDetectedGameProcessName = null;
        private int _lastDetectedGamePid = 0;

        public event Action<string, bool, string>? ProcessDetected; // (profileId, isGame, processName)

        public GameProcessWatcher(ProfileManager profileManager, int scanIntervalMs = 1000)
        {
            _profileManager = profileManager;
            _scanIntervalMs = scanIntervalMs;
        }

        public (string title, string processName, int pid, bool isFullScreen) GetActiveWindowInfo()
        {
            IntPtr hwnd = Win32Native.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return ("", "", 0, false);

            int length = Win32Native.GetWindowTextLength(hwnd);
            var sbTitle = new StringBuilder(length + 1);
            Win32Native.GetWindowText(hwnd, sbTitle, sbTitle.Capacity);
            string title = sbTitle.ToString();

            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            string procName = "";

            IntPtr hProcess = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProcess != IntPtr.Zero)
            {
                try
                {
                    var sbExe = new StringBuilder(1024);
                    uint size = (uint)sbExe.Capacity;
                    if (Win32Native.QueryFullProcessImageNameW(hProcess, 0, sbExe, ref size))
                    {
                        procName = Path.GetFileName(sbExe.ToString());
                    }
                }
                finally
                {
                    Win32Native.CloseHandle(hProcess);
                }
            }

            bool isFs = Win32Native.IsWindowFullScreen(hwnd);
            return (title, procName, (int)pid, isFs);
        }

        public void ScanOnce()
        {
            if (!Enabled) return;

            var (title, procName, pid, isFs) = GetActiveWindowInfo();
            CurrentActiveProcess = procName;
            CurrentActiveTitle = title;
            IsFullScreen = isFs;

            string titleLower = title.ToLowerInvariant();
            string procLower = procName.ToLowerInvariant();

            // Herramientas del sistema o la propia app de Audio_HD
            string[] companionOrSystemProcs = { 
                "audio_hd.exe", "explorer.exe", "taskmgr.exe", 
                "shellexperiencehost.exe", "searchhost.exe", 
                "cmd.exe", "powershell.exe", "applicationframehost.exe",
                "audiodg.exe"
            };

            bool isCompanionOrSystem = companionOrSystemProcs.Any(p => procLower.Equals(p, StringComparison.OrdinalIgnoreCase));

            // Si el foco pasó a Audio_HD o al sistema, pero el juego anterior sigue vivo:
            if (isCompanionOrSystem && !string.IsNullOrEmpty(_lastDetectedGameProcessName))
            {
                if (IsProcessAlive(_lastDetectedGamePid, _lastDetectedGameProcessName))
                {
                    // Mantener el juego activo sin revertir a plano ni mutar el perfil
                    return;
                }
            }

            string? matchedProfileId = null;

            // 1. Coincidencia por Diccionario de Perfiles Oficiales
            foreach (var profile in _profileManager.Profiles.Values)
            {
                if (profile.Id == "flat_default") continue;

                foreach (var targetProc in profile.TargetProcesses)
                {
                    if (string.Equals(targetProc, procLower, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(procLower) && procLower.Contains(targetProc.ToLowerInvariant())))
                    {
                        matchedProfileId = profile.Id;
                        break;
                    }
                }
                if (matchedProfileId != null) break;

                foreach (var targetTitle in profile.WindowTitles)
                {
                    if (!string.IsNullOrEmpty(titleLower) && titleLower.Contains(targetTitle.ToLowerInvariant()))
                    {
                        matchedProfileId = profile.Id;
                        break;
                    }
                }
                if (matchedProfileId != null) break;
            }

            // 2. Detección Inteligente por Pantalla Completa
            if (matchedProfileId == null && isFs && !string.IsNullOrEmpty(procLower) && !isCompanionOrSystem)
            {
                if (!procLower.Contains("discord") && !procLower.Contains("firefox") && !procLower.Contains("chrome") && !procLower.Contains("msedge"))
                {
                    matchedProfileId = "arena_breakout"; // Perfil táctico competitivo
                }
            }

            if (matchedProfileId != null)
            {
                _lastDetectedGameProcessName = procName;
                _lastDetectedGamePid = pid;

                if (CurrentDetectedGame != matchedProfileId)
                {
                    CurrentDetectedGame = matchedProfileId;
                    _profileManager.SetActiveProfile(matchedProfileId);
                    ProcessDetected?.Invoke(matchedProfileId, true, procName);
                }
            }
            else if (!isCompanionOrSystem)
            {
                // Solo si el usuario cambió a otra aplicación normal (navegador, discord, etc.) y no hay juego corriendo
                if (!string.IsNullOrEmpty(_lastDetectedGameProcessName) && !IsProcessAlive(_lastDetectedGamePid, _lastDetectedGameProcessName))
                {
                    if (CurrentDetectedGame != null)
                    {
                        CurrentDetectedGame = null;
                        _lastDetectedGameProcessName = null;
                        _lastDetectedGamePid = 0;
                        // Notificar que no hay juego en foco sin forzar flat_default
                        ProcessDetected?.Invoke(_profileManager.ActiveProfileId, false, procName);
                    }
                }
            }
        }

        private static bool IsProcessAlive(int pid, string expectedName)
        {
            if (pid <= 0) return false;
            try
            {
                var proc = Process.GetProcessById(pid);
                if (proc.HasExited) return false;
                string cleanName = Path.GetFileNameWithoutExtension(expectedName);
                return proc.ProcessName.Contains(cleanName, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _workerThread = new Thread(Loop) { IsBackground = true };
            _workerThread.Start();
        }

        private void Loop()
        {
            while (_running)
            {
                try
                {
                    ScanOnce();
                }
                catch { }
                Thread.Sleep(_scanIntervalMs);
            }
        }

        public void Stop()
        {
            _running = false;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
