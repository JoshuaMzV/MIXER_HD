using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Audio_HD.Services;

/// <summary>Lanza AudioHD.Studio.exe y le envía órdenes. Los métodos bloquean: llamarlos fuera del hilo de UI.</summary>
public sealed class StudioClient
{
    private readonly object _lock = new();
    private readonly string _exe;
    private readonly string _suffix;
    private Process? _process;

    public StudioClient(string? exe = null, string suffix = "")
    {
        _exe = exe ?? Path.Combine(AppContext.BaseDirectory, "AudioHD.Studio.exe");
        _suffix = suffix;
    }

    public string PreviewMapName => @"Local\AudioHD_StudioPreview" + _suffix;

    public string PrepareMapName => @"Local\AudioHD_StudioPrepare" + _suffix;

    public bool IsRunning
    {
        get
        {
            try { return _process is { HasExited: false }; }
            catch { return false; }
        }
    }

    public bool EnsureStarted()
    {
        lock (_lock)
        {
            if (IsRunning) return true;
            try
            {
                if (!File.Exists(_exe)) return false;
                var info = new ProcessStartInfo(_exe, $"--parent-pid {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true };
                if (_suffix != "") info.Environment["AUDIOHD_STUDIO_PIPE_SUFFIX"] = _suffix;
                _process = Process.Start(info);
                return _process != null;
            }
            catch { return false; }
        }
    }

    public string? Send(object command) => PipeClient.Send("audiohd_studio" + _suffix, JsonSerializer.Serialize(command), 3000);

    /// <summary>Pide a Studio que cierre el archivo en curso y espera a que salga.</summary>
    public void Shutdown()
    {
        try
        {
            if (!IsRunning) return;
            Send(new { cmd = "shutdown" });
            _process!.WaitForExit(3000);
        }
        catch { }
    }

    public static bool IsOk(string? response, out string error)
    {
        error = "Studio no responde";
        if (string.IsNullOrWhiteSpace(response)) return false;
        try
        {
            using var doc = JsonDocument.Parse(response);
            if (doc.RootElement.GetProperty("ok").GetBoolean())
            {
                error = "";
                return true;
            }
            error = doc.RootElement.GetProperty("error").GetString() ?? error;
        }
        catch { }
        return false;
    }
}
