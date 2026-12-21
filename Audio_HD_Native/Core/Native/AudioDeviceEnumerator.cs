using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Audio_HD.Core.Native
{
    public class AudioDeviceItem
    {
        public string Id { get; set; } = "all";
        public string Name { get; set; } = "Todos los Dispositivos (Predeterminado)";
        public string DeviceType { get; set; } = "Default";
        public bool IsDefault { get; set; } = false;

        public override string ToString() => Name;
    }

    public static class AudioDeviceEnumerator
    {
        [DllImport("winmm.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern uint waveOutGetNumDevs();

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        public struct WAVEOUTCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
            public uint dwSupport;
        }

        [DllImport("winmm.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern int waveOutGetDevCaps(IntPtr uDeviceID, ref WAVEOUTCAPS pwoc, uint cbwoc);

        public static List<AudioDeviceItem> GetActiveOutputDevices()
        {
            var devices = new List<AudioDeviceItem>
            {
                new AudioDeviceItem
                {
                    Id = "all",
                    Name = "🎯 Todos los Dispositivos (Predeterminado de Windows)",
                    DeviceType = "Universal",
                    IsDefault = true
                }
            };

            try
            {
                // 1. Enumerar usando Win32 Multimedia API (Rápido y 100% nativo)
                uint numDevs = waveOutGetNumDevs();
                for (uint i = 0; i < numDevs; i++)
                {
                    var caps = new WAVEOUTCAPS();
                    if (waveOutGetDevCaps((IntPtr)i, ref caps, (uint)Marshal.SizeOf(caps)) == 0)
                    {
                        string devName = caps.szPname.Trim();
                        if (!string.IsNullOrEmpty(devName) && !devices.Exists(d => d.Name.Contains(devName)))
                        {
                            string icon = "🎧";
                            if (devName.Contains("Realtek", StringComparison.OrdinalIgnoreCase)) icon = "🔊";
                            else if (devName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) icon = "🖥️";
                            else if (devName.Contains("JBL", StringComparison.OrdinalIgnoreCase) || devName.Contains("Microphone", StringComparison.OrdinalIgnoreCase)) icon = "🎙️";
                            else if (devName.Contains("USB", StringComparison.OrdinalIgnoreCase) || devName.Contains("Headset", StringComparison.OrdinalIgnoreCase)) icon = "🎧";

                            devices.Add(new AudioDeviceItem
                            {
                                Id = devName,
                                Name = $"{icon} {devName}",
                                DeviceType = "Output",
                                IsDefault = false
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error enumerando dispositivos winmm: {ex.Message}");
            }

            // 2. Si no encontró dispositivos específicos, agregar fallbacks comunes
            if (devices.Count == 1)
            {
                devices.Add(new AudioDeviceItem { Id = "Auriculares USB", Name = "🎧 Auriculares / DAC USB Gaming", DeviceType = "Headphones" });
                devices.Add(new AudioDeviceItem { Id = "Realtek Audio", Name = "🔊 Realtek High Definition Audio", DeviceType = "Speakers" });
            }

            return devices;
        }
    }
}
