using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NAudio.CoreAudioApi;

namespace Audio_HD.Core.Microphone;

internal readonly record struct QuantumStreamSettings(int Pattern, int Sidetone);

internal static class QuantumStreamControls
{
    private const string UsbAudioInterface = @"USB\VID_0ECB&PID_205F&MI_00";
    private const string HidCollection = "VID_0ECB&PID_205F&MI_03&COL01";
    private const byte PolarReport = 0x76;
    private const byte SidetoneReadReport = 0x5C;
    private const byte SidetoneWriteReport = 0x5D;
    private const int ReportLength = 16;
    private static readonly PropertyKey HardwareId = new(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), 8);

    public static QuantumStreamSettings? Read(string endpointId) => Access(endpointId, null);

    public static QuantumStreamSettings Apply(string endpointId, QuantumStreamSettings settings)
    {
        if (settings.Pattern is < 0 or > 1 || settings.Sidetone is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(settings));
        return Access(endpointId, settings)
            ?? throw new InvalidOperationException("El micrófono seleccionado ya no es un JBL Quantum Stream compatible.");
    }

    private static QuantumStreamSettings? Access(string endpointId, QuantumStreamSettings? requested)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var endpoint = enumerator.GetDevice(endpointId);
        if (endpoint.DataFlow != DataFlow.Capture || endpoint.State != DeviceState.Active ||
            !endpoint.Properties.TryGetValue<string>(HardwareId, out var hardwareId) ||
            !string.Equals(hardwareId, UsbAudioInterface, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        HidD_GetHidGuid(out Guid hidGuid);
        const uint present = 0;
        if (CM_Get_Device_Interface_List_SizeW(out uint size, ref hidGuid, null, present) != 0)
            throw new InvalidOperationException("Windows no pudo enumerar las interfaces HID.");

        var list = new char[size];
        if (CM_Get_Device_Interface_ListW(ref hidGuid, null, list, size, present) != 0)
            throw new InvalidOperationException("Los dispositivos HID cambiaron. Actualiza las entradas y vuelve a intentar.");

        var matches = new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(path => path.Contains(HidCollection + "#", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("Conecta un solo JBL Quantum Stream para controlar sus ajustes físicos.");

        const uint genericRead = 0x80000000;
        const uint genericWrite = 0x40000000;
        using var handle = CreateFileW(matches[0], requested.HasValue ? genericRead | genericWrite : genericRead,
            3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out IntPtr descriptor))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No se pudo abrir el control HID del Quantum Stream.");

        try
        {
            var caps = new ushort[32];
            if (HidP_GetCaps(descriptor, caps) != 0x110000 || caps[0] != 1 || caps[1] != 0x000C || caps[4] != ReportLength)
                throw new InvalidOperationException("La interfaz HID del micrófono tiene una configuración distinta de la validada.");

            var current = ReadSettings(handle);
            if (requested is not { } desired) return current;
            if (desired.Pattern != current.Pattern) WriteValue(handle, PolarReport, desired.Pattern);
            if (desired.Sidetone != current.Sidetone) WriteValue(handle, SidetoneWriteReport, desired.Sidetone);

            var confirmed = ReadSettings(handle);
            if (confirmed != desired)
                throw new InvalidOperationException("El micrófono no confirmó el ajuste. Actualiza para volver a leerlo.");
            return confirmed;
        }
        finally { HidD_FreePreparsedData(descriptor); }
    }

    private static QuantumStreamSettings ReadSettings(SafeFileHandle file) =>
        new(ReadValue(file, PolarReport, 1), ReadValue(file, SidetoneReadReport, 3));

    private static int ReadValue(SafeFileHandle file, byte id, byte max)
    {
        var buffer = new byte[ReportLength];
        buffer[0] = id;
        if (!HidD_GetFeature(file, buffer, ReportLength))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No se pudo leer el ajuste del Quantum Stream.");
        if (buffer[0] != id || buffer[1] > max)
            throw new InvalidOperationException("El Quantum Stream devolvió un ajuste fuera del rango validado.");
        return buffer[1];
    }

    private static void WriteValue(SafeFileHandle file, byte id, int value)
    {
        var buffer = new byte[ReportLength];
        buffer[0] = id;
        buffer[1] = (byte)value;
        if (!HidD_SetFeature(file, buffer, ReportLength))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No se pudo aplicar el ajuste del Quantum Stream.");
    }

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid interfaceClass, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string? deviceId, [Out] char[] buffer, uint size, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle file, out IntPtr data);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(IntPtr data);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle file, [In, Out] byte[] report, uint length);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetFeature(SafeFileHandle file, [In] byte[] report, uint length);
}
