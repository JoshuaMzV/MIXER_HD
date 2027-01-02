using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Audio_HD.Services;

public sealed record CapturableWindow(string Title, string Program, int Width, int Height)
{
    /// <summary>Formato que entiende Studio: "programa.exe|título".</summary>
    public string Source => $"{Program}|{Title}";
}

/// <summary>Ventanas que se pueden capturar, con el mismo criterio que usa AudioHD.Studio.</summary>
public static class WindowCatalog
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    private delegate bool EnumProc(IntPtr hwnd, IntPtr param);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr param);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);

    public static List<CapturableWindow> List()
    {
        var found = new List<CapturableWindow>();
        EnumWindows((hwnd, _) =>
        {
            const uint owner = 4;
            const int cloaked = 14;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || GetWindow(hwnd, owner) != IntPtr.Zero) return true;
            if (DwmGetWindowAttribute(hwnd, cloaked, out int hidden, 4) == 0 && hidden != 0) return true;
            var title = new StringBuilder(512);
            if (GetWindowText(hwnd, title, title.Capacity) <= 0) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId || !GetWindowRect(hwnd, out var r)) return true;
            string program = ProgramName(pid);
            if (program == "" || title.ToString() == "Program Manager" || r.Right - r.Left < 32 || r.Bottom - r.Top < 32) return true;
            found.Add(new CapturableWindow(title.ToString(), program, r.Right - r.Left, r.Bottom - r.Top));
            return true;
        }, IntPtr.Zero);
        return found.OrderBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>True si la ventana activa (por ejemplo un juego) tapa por completo a la indicada.</summary>
    public static bool IsCoveredByForeground(IntPtr own)
    {
        var front = GetForegroundWindow();
        if (own == IntPtr.Zero || front == IntPtr.Zero || front == own) return false;
        GetWindowThreadProcessId(front, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;
        return GetWindowRect(front, out var f) && GetWindowRect(own, out var o)
            && f.Left <= o.Left && f.Top <= o.Top && f.Right >= o.Right && f.Bottom >= o.Bottom;
    }

    private static string ProgramName(uint pid)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero) return "";
        try
        {
            var name = new StringBuilder(1024);
            int size = name.Capacity;
            return QueryFullProcessImageName(process, 0, name, ref size) ? System.IO.Path.GetFileName(name.ToString()) : "";
        }
        finally { CloseHandle(process); }
    }
}
