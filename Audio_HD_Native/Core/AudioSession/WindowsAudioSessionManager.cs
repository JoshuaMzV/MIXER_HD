using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;

namespace Audio_HD.Core.AudioSession
{
    public class CachedSessionTrack
    {
        public uint ProcessId { get; set; }
        public string ProcessName { get; set; } = "";
        public string DeviceName { get; set; } = "";
        /// <summary>Tiene el sonido abierto ahora; al cambiar de salida la sesión vieja queda inactiva un rato.</summary>
        public bool Active { get; set; }
        public SimpleAudioVolume? VolumeControl { get; set; }
        public AudioMeterInformation? MeterControl { get; set; }
    }

    public class WindowsAudioSessionManager : IDisposable
    {
        private MMDeviceEnumerator? _enumerator;
        private MMDevice? _targetDevice;
        private AudioEndpointVolume? _masterVolume;
        private AudioMeterInformation? _masterMeter;

        // Lista de sesiones activas en memoria protegida por ReaderWriterLockSlim o snapshot inmutable
        private volatile List<CachedSessionTrack> _activeSessions = new();
        private readonly Timer _backgroundScanTimer;
        private int _isScanning = 0;

        public string SelectedDeviceId { get; set; } = "all";
        public const string SystemSounds = "sonidos de windows";

        /// <summary>Sesiones de audio vistas en el último repaso (cada 2 s).</summary>
        public IReadOnlyList<CachedSessionTrack> Sessions => _activeSessions;

        /// <summary>Salida predeterminada de Windows en el último repaso.</summary>
        public string DefaultDevice { get; private set; } = "";

        public WindowsAudioSessionManager()
        {
            try
            {
                _enumerator = new MMDeviceEnumerator();
                RefreshTargetDevice();
                ScanSessionsAsync();
            }
            catch { }

            // Escaneo pasivo en segundo plano cada 2000 ms (completamente aislado del hilo de UI)
            _backgroundScanTimer = new Timer(_ => ScanSessionsAsync(), null, 2000, 2000);
        }

        private void RefreshTargetDevice()
        {
            try
            {
                _enumerator ??= new MMDeviceEnumerator();
                MMDevice? dev = null;
                if (!string.IsNullOrEmpty(SelectedDeviceId) && SelectedDeviceId != "all")
                {
                    try { dev = _enumerator.GetDevice(SelectedDeviceId); } catch { }
                }
                dev ??= _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                dev ??= _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);

                _targetDevice = dev;
                if (_targetDevice != null)
                {
                    _masterVolume = _targetDevice.AudioEndpointVolume;
                    _masterMeter = _targetDevice.AudioMeterInformation;
                }
            }
            catch { }
        }

        private readonly Dictionary<int, (DateTime Start, string Name)> _owners = new();

        /// <summary>
        /// Nombre del programa que suena. Las apps hechas con WebView suenan desde un proceso de Edge:
        /// se sube hasta el programa que lo abrió.
        /// </summary>
        private string OwnerName(int pid)
        {
            using var process = Process.GetProcessById(pid);
            string name = process.ProcessName.ToLowerInvariant();
            if (name != "msedgewebview2") return name;
            DateTime start = process.StartTime;
            if (_owners.TryGetValue(pid, out var known) && known.Start == start) return known.Name;
            int current = pid;
            for (int step = 0; step < 4 && name == "msedgewebview2"; ++step)
            {
                current = ParentOf(current);
                if (current <= 0) break;
                using var parent = Process.GetProcessById(current);
                name = parent.ProcessName.ToLowerInvariant();
            }
            if (_owners.Count > 200) _owners.Clear();
            _owners[pid] = (start, name);
            return name;
        }

        private static int ParentOf(int pid)
        {
            using var process = Process.GetProcessById(pid);
            var info = new IntPtr[6]; // PROCESS_BASIC_INFORMATION: el último campo es el proceso padre.
            return NtQueryInformationProcess(process.Handle, 0, info, info.Length * IntPtr.Size, out _) == 0 ? (int)info[5] : 0;
        }

        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, [System.Runtime.InteropServices.Out] IntPtr[] info, int size, out int returned);

        private void ScanSessionsAsync()
        {
            // Evitar escaneos superpuestos
            if (Interlocked.CompareExchange(ref _isScanning, 1, 0) != 0) return;

            Task.Run(() =>
            {
                try
                {
                    RefreshTargetDevice();

                    var newList = new List<CachedSessionTrack>();
                    if (_enumerator != null)
                    {
                        try { DefaultDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName; } catch { DefaultDevice = ""; }
                        var allDevs = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                        foreach (var d in allDevs)
                        {
                            try
                            {
                                var mgr = d.AudioSessionManager;
                                if (mgr == null) continue;

                                var sessions = mgr.Sessions;
                                for (int i = 0; i < sessions.Count; i++)
                                {
                                    var s = sessions[i];
                                    uint pid = s.GetProcessID;
                                    string pName = "";
                                    if (pid == 0 || s.IsSystemSoundsSession) pName = SystemSounds;
                                    else try
                                    {
                                        pName = OwnerName((int)pid);
                                    }
                                    catch { continue; }

                                    newList.Add(new CachedSessionTrack
                                    {
                                        ProcessId = pid,
                                        ProcessName = pName,
                                        DeviceName = d.FriendlyName,
                                        Active = s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive,
                                        VolumeControl = s.SimpleAudioVolume,
                                        MeterControl = s.AudioMeterInformation
                                    });
                                }
                            }
                            catch { }
                        }
                    }

                    // Reemplazo atómico de snapshot sin bloqueo
                    _activeSessions = newList;
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _isScanning, 0);
                }
            });
        }

        // =========================================================================
        // PROCESOS ACTIVOS EN TIEMPO REAL (WASAPI)
        // =========================================================================
        public List<string> GetActiveProcessNames()
        {
            var snapshot = _activeSessions;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < snapshot.Count; i++)
            {
                var name = snapshot[i].ProcessName;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    set.Add(name);
                }
            }
            return set.OrderBy(x => x).ToList();
        }

        // =========================================================================
        // 1. MASTER VOLUME, MUTE & PEAK (Instantáneo en < 0.001 ms)
        // =========================================================================
        public float GetMasterVolume()
        {
            try
            {
                if (_masterVolume != null) return _masterVolume.MasterVolumeLevelScalar;
            }
            catch { }
            return 1.0f;
        }

        public bool SetMasterVolume(float scalar)
        {
            try
            {
                if (_masterVolume != null)
                {
                    _masterVolume.MasterVolumeLevelScalar = Math.Clamp(scalar, 0.0f, 1.0f);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public bool GetMasterMute()
        {
            try
            {
                if (_masterVolume != null) return _masterVolume.Mute;
            }
            catch { }
            return false;
        }

        public bool SetMasterMute(bool mute)
        {
            try
            {
                if (_masterVolume != null)
                {
                    _masterVolume.Mute = mute;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public float GetMasterPeak()
        {
            try
            {
                if (_masterMeter != null) return _masterMeter.MasterPeakValue;
            }
            catch { }
            return 0.0f;
        }

        // =========================================================================
        // 2. PER-APPLICATION AUDIO SESSIONS (Instantáneo en < 0.001 ms, Cero Lag)
        // =========================================================================
        public (float volume, bool isMuted, float peak) GetProcessAudioStatus(IEnumerable<string> processNames)
        {
            float maxPeak = 0.0f;
            float foundVol = 1.0f;
            bool foundMute = false;
            bool matched = false;

            var snapshot = _activeSessions;
            for (int i = 0; i < snapshot.Count; i++)
            {
                var track = snapshot[i];
                foreach (var target in processNames)
                {
                    string tClean = target.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
                    if (track.ProcessName.Equals(tClean) || track.ProcessName.Contains(tClean))
                    {
                        matched = true;
                        try
                        {
                            if (track.VolumeControl != null)
                            {
                                foundVol = track.VolumeControl.Volume;
                                foundMute = track.VolumeControl.Mute;
                            }
                            if (track.MeterControl != null)
                            {
                                float p = track.MeterControl.MasterPeakValue;
                                if (p > maxPeak) maxPeak = p;
                            }
                        }
                        catch { }
                        break;
                    }
                }
            }

            if (matched) return (foundVol, foundMute, maxPeak);
            return (1.0f, false, 0.0f);
        }

        public bool SetProcessVolume(IEnumerable<string> processNames, float volumeScalar)
        {
            volumeScalar = Math.Clamp(volumeScalar, 0.0f, 1.0f);
            bool anySet = false;

            var snapshot = _activeSessions;
            for (int i = 0; i < snapshot.Count; i++)
            {
                var track = snapshot[i];
                foreach (var target in processNames)
                {
                    string tClean = target.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
                    if (track.ProcessName.Equals(tClean) || track.ProcessName.Contains(tClean))
                    {
                        try
                        {
                            if (track.VolumeControl != null)
                            {
                                track.VolumeControl.Volume = volumeScalar;
                                anySet = true;
                            }
                        }
                        catch { }
                    }
                }
            }

            return anySet;
        }

        public bool SetProcessMute(IEnumerable<string> processNames, bool isMuted)
        {
            bool anySet = false;

            var snapshot = _activeSessions;
            for (int i = 0; i < snapshot.Count; i++)
            {
                var track = snapshot[i];
                foreach (var target in processNames)
                {
                    string tClean = target.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
                    if (track.ProcessName.Equals(tClean) || track.ProcessName.Contains(tClean))
                    {
                        try
                        {
                            if (track.VolumeControl != null)
                            {
                                track.VolumeControl.Mute = isMuted;
                                anySet = true;
                            }
                        }
                        catch { }
                    }
                }
            }

            return anySet;
        }

        public void Dispose()
        {
            try
            {
                _backgroundScanTimer.Dispose();
                _activeSessions = new List<CachedSessionTrack>();
                _masterVolume = null;
                _masterMeter = null;
                _targetDevice?.Dispose();
                _targetDevice = null;
                _enumerator?.Dispose();
                _enumerator = null;
            }
            catch { }
            GC.SuppressFinalize(this);
        }
    }
}
