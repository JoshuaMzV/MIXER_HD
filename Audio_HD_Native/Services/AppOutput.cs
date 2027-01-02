using System;
using System.Runtime.InteropServices;

namespace Audio_HD.Services;

/// <summary>
/// Salida de audio elegida para un programa. Es lo mismo que cambiarla en el mezclador de volumen de Windows,
/// que no ofrece una función pública para hacerlo.
/// </summary>
public static class AppOutput
{
    private const string Prefix = @"\\?\SWD#MMDEVAPI#", Suffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    // Posición de cada función en la interfaz de Windows 10 21H2 y posteriores.
    private const int SetSlot = 25, GetSlot = 26;
    private static readonly Guid Interface = new("ab3d4648-e242-459f-b02f-541c70306324");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetFn(IntPtr self, uint pid, int flow, int role, IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetFn(IntPtr self, uint pid, int flow, int role, out IntPtr device);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string text, int length, out IntPtr result);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr text);
    [DllImport("combase.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr text, out uint length);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr name, in Guid iid, out IntPtr factory);

    private static T? Use<T>(Func<IntPtr, T> action)
    {
        IntPtr name = IntPtr.Zero, factory = IntPtr.Zero;
        try
        {
            const string type = "Windows.Media.Internal.AudioPolicyConfig";
            if (WindowsCreateString(type, type.Length, out name) != 0 || RoGetActivationFactory(name, Interface, out factory) != 0) return default;
            return action(factory);
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            WindowsDeleteString(name);
        }
    }

    private static T Slot<T>(IntPtr self, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(self), index * IntPtr.Size));

    /// <summary>Id de la salida elegida para el programa; vacío si sigue la predeterminada de Windows.</summary>
    public static string Get(uint pid) => Use(self =>
    {
        if (Slot<GetFn>(self, GetSlot)(self, pid, 0, 1, out var text) != 0 || text == IntPtr.Zero) return "";
        try
        {
            string id = Marshal.PtrToStringUni(WindowsGetStringRawBuffer(text, out uint length), (int)length);
            return id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && id.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) ? id[Prefix.Length..^Suffix.Length] : "";
        }
        finally { WindowsDeleteString(text); }
    }) ?? "";

    /// <summary>Envía el programa a esa salida, o a la predeterminada si <paramref name="deviceId"/> está vacío.</summary>
    public static bool Set(uint pid, string deviceId) => Use(self =>
    {
        IntPtr text = IntPtr.Zero;
        if (deviceId != "")
        {
            string full = Prefix + deviceId + Suffix;
            if (WindowsCreateString(full, full.Length, out text) != 0) return false;
        }
        try
        {
            var set = Slot<SetFn>(self, SetSlot);
            // Consola y multimedia: los dos usos que Windows cambia desde su mezclador.
            return set(self, pid, 0, 0, text) == 0 & set(self, pid, 0, 1, text) == 0;
        }
        finally { WindowsDeleteString(text); }
    });
}
