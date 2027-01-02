using System;
using Microsoft.Win32;

namespace Audio_HD.Services;

/// <summary>Abrir con Windows: la lista de inicio del usuario, la misma que muestra el Administrador de tareas.</summary>
public static class AutoStart
{
    public const string HiddenArgument = "--tray";
    private const string Name = "Audio HD";

    /// <summary>Clave donde vive la lista; las pruebas usan otra.</summary>
    public static string Root { get; set; } = @"Software\Microsoft\Windows\CurrentVersion";

    private static string Command => $"\"{Environment.ProcessPath}\" {HiddenArgument}";
    private static string Approved => Root + @"\Explorer\StartupApproved\Run";

    public static bool Enabled
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(Root + @"\Run");
            if (run?.GetValue(Name) is not string) return false;
            // El Administrador de tareas lo desactiva aquí sin borrar la entrada: primer byte impar.
            using var approved = Registry.CurrentUser.OpenSubKey(Approved);
            return approved?.GetValue(Name) is not byte[] { Length: > 0 } state || state[0] % 2 == 0;
        }
        set
        {
            using var run = Registry.CurrentUser.CreateSubKey(Root + @"\Run");
            using var approved = Registry.CurrentUser.OpenSubKey(Approved, true);
            approved?.DeleteValue(Name, false);
            if (value) run.SetValue(Name, Command);
            else run.DeleteValue(Name, false);
        }
    }

    /// <summary>Si la app cambió de carpeta, corrige la entrada que ya existía.</summary>
    public static void Repair()
    {
        using var run = Registry.CurrentUser.OpenSubKey(Root + @"\Run", true);
        if (run?.GetValue(Name) is string old && old != Command) run.SetValue(Name, Command);
    }
}
