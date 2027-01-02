using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Audio_HD.Core.Engine;

public sealed record EngineDeviceInfo(string Id, string Name)
{
    public override string ToString() => Name;
}

public enum ConnectStatus { Connected, NoServer, ForeignServer }

public sealed record RouteHealthInfo(
    bool Active,
    string Input,
    string Output,
    string InputId,
    string OutputId,
    ulong Underruns,
    ulong HardGaps,
    ulong ConcealedEvents,
    float EngineP50Ms,
    float EngineP95Ms,
    uint? ReservePercentile,
    float ReserveMs,
    string DeviceState,
    string LastError);

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct SharedMetersData
{
    public uint Version;
    public uint Sequence;
    public float GameInputPeakL;
    public float GameInputPeakR;
    public float GameOutputPeakL;
    public float GameOutputPeakR;
    public float GameRmsL;
    public float GameRmsR;
    public float GameGainReductionDb;
    public float GameOutputLufs;
    public float MicInputPeak;
    public float MicOutputPeak;
    public float MicRms;
    public float MicGainReductionDb;
    public ulong TimestampMs;
    public float MicInputDb;
    public float MicOutputDb;
    public float MicAgcDb;
    public float MicCompressorDb;
    public float MicLimiterDb;
    public float MicGateDb;
    public float MicVoice;
    public float ChatOutputPeak;
}

public sealed class EngineClient : IDisposable
{
    // El sufijo separa un motor de pruebas del que usa la app.
    private static readonly string Suffix = Environment.GetEnvironmentVariable("AUDIOHD_ENGINE_SUFFIX") ?? "";
    private static readonly string PipeName = "AudioHD.Engine" + Suffix;
    private static readonly string MetersMapName = "Local\\AudioHD.Meters" + Suffix;

    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private readonly object _lock = new();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle Pipe, out uint ServerProcessId);

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string? FindEngineExePath()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "AudioHD.Engine.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Audio_HD_Engine", "build-f3", "AudioHD.Engine.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Audio_HD_Engine", "build-f3", "AudioHD.Engine.exe"))
        ];
        foreach (var exe in candidates)
        {
            if (File.Exists(exe)) return Path.GetFullPath(exe);
        }
        return null;
    }

    internal static bool IsAllowedEnginePath(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        try
        {
            var actualFull = Path.GetFullPath(exePath);
            var baseDir = AppContext.BaseDirectory;
            string[] allowed =
            [
                Path.GetFullPath(Path.Combine(baseDir, "AudioHD.Engine.exe")),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Audio_HD_Engine", "build-f3", "AudioHD.Engine.exe")),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Audio_HD_Engine", "build-f3", "AudioHD.Engine.exe"))
            ];
            foreach (var p in allowed)
            {
                if (string.Equals(actualFull, p, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch { }
        return false;
    }

    private static bool VerifyServerProcess(NamedPipeClientStream pipe, out string? actualFull, out uint pid)
    {
        actualFull = null;
        pid = 0;
        try
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid)) return false;
            using var proc = Process.GetProcessById((int)pid);
            var actualPath = proc.MainModule?.FileName;
            if (string.IsNullOrEmpty(actualPath)) return false;
            actualFull = Path.GetFullPath(actualPath);
            return IsAllowedEnginePath(actualFull);
        }
        catch
        {
            return false;
        }
    }

    public bool IsConnected => _pipe is { IsConnected: true };
    public uint ConnectedServerPid { get; private set; }

    public bool TryConnect(int timeoutMs = 150) => TryConnect(out _, out _, out _, timeoutMs) == ConnectStatus.Connected;

    public ConnectStatus TryConnect(out ConnectStatus status, out string? foreignExePath, out uint foreignPid, int timeoutMs = 150)
    {
        foreignExePath = null;
        foreignPid = 0;
        lock (_lock)
        {
            if (_pipe is { IsConnected: true })
            {
                status = ConnectStatus.Connected;
                return status;
            }
            DisconnectPipeOnly();
            try
            {
                var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
                pipe.Connect(timeoutMs);
                if (!VerifyServerProcess(pipe, out foreignExePath, out foreignPid))
                {
                    pipe.Dispose();
                    ConnectedServerPid = 0;
                    status = ConnectStatus.ForeignServer;
                    return status;
                }
                ConnectedServerPid = foreignPid;
                _pipe = pipe;
                _reader = new StreamReader(pipe, Utf8NoBom, leaveOpen: true);
                _writer = new StreamWriter(pipe, Utf8NoBom, leaveOpen: true) { AutoFlush = true };
                ResetMeters();
                status = ConnectStatus.Connected;
                return status;
            }
            catch
            {
                DisconnectPipeOnly();
                status = ConnectStatus.NoServer;
                return status;
            }
        }
    }

    public static bool TryStartEngine(string arguments = "--serve")
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, "AudioHD.Engine.exe"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Audio_HD_Engine", "build-f3", "AudioHD.Engine.exe")),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Audio_HD_Engine", "build-f3", "AudioHD.Engine.exe"))
            ];
            foreach (var exe in candidates)
            {
                if (!File.Exists(exe)) continue;
                var psi = new ProcessStartInfo(exe, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(psi);
                return true;
            }
        }
        catch { }
        return false;
    }

    public string? SendCommand(string jsonLine, int timeoutMs = 1000)
    {
        lock (_lock)
        {
            if (!IsConnected && !TryConnect()) return null;
            try
            {
                _writer!.WriteLine(jsonLine);
                if (timeoutMs > 0)
                {
                    var task = _reader!.ReadLineAsync();
                    if (!task.Wait(timeoutMs))
                    {
                        DisconnectPipeOnly();
                        return null;
                    }
                    return task.Result;
                }
                return _reader!.ReadLine();
            }
            catch
            {
                DisconnectPipeOnly();
                return null;
            }
        }
    }

    public bool SetBypass(bool enabled, string target = "game")
    {
        var resp = SendCommand($"{{\"version\":1,\"cmd\":\"bypass\",\"target\":\"{target}\",\"value\":{(enabled ? "true" : "false")}}}");
        return resp != null && resp.Contains("\"ok\":true", StringComparison.Ordinal);
    }

    public bool SetParam(string target, string name, double value)
    {
        var resp = SendCommand($"{{\"version\":1,\"cmd\":\"set_param\",\"target\":\"{target}\",\"name\":\"{name}\",\"value\":{value.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}");
        return resp != null && resp.Contains("\"ok\":true", StringComparison.Ordinal);
    }

    public bool SetBoolParam(string target, string name, bool value)
    {
        var resp = SendCommand($"{{\"version\":1,\"cmd\":\"set_param\",\"target\":\"{target}\",\"name\":\"{name}\",\"value\":{(value ? "true" : "false")}}}");
        return resp != null && resp.Contains("\"ok\":true", StringComparison.Ordinal);
    }

    public bool LoadPreset(string preset)
    {
        var resp = SendCommand($"{{\"version\":1,\"cmd\":\"load_preset\",\"preset\":\"{preset}\"}}");
        return resp != null && resp.Contains("\"ok\":true", StringComparison.Ordinal);
    }

    public bool StartRoute(string route, string input, string output, string preset = "competitive-fps", string latencyMode = "stable",
        string? inputId = null, string? outputId = null) =>
        StartRoute(route, input, output, out _, preset, latencyMode, inputId, outputId);

    public bool StartRoute(string route, string input, string output, out string? error, string preset = "competitive-fps", string latencyMode = "stable",
        string? inputId = null, string? outputId = null)
    {
        error = null;
        var cmd = JsonSerializer.Serialize(new
        {
            version = 1,
            cmd = "start_route",
            route,
            input,
            output,
            input_id = inputId ?? "",
            output_id = outputId ?? "",
            preset,
            latency_mode = latencyMode
        }, JsonOpts);
        var resp = SendCommand(cmd, 4000);
        if (resp == null) { error = "Sin respuesta del motor"; return false; }
        try
        {
            using var doc = JsonDocument.Parse(resp);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean()) return true;
            if (root.TryGetProperty("error", out var errEl)) error = errEl.GetString();
            error ??= "Error desconocido del motor";
            return false;
        }
        catch
        {
            error = "Respuesta inválida del motor";
            return false;
        }
    }

    public bool StopRoute(string route)
    {
        var resp = SendCommand($"{{\"version\":1,\"cmd\":\"stop_route\",\"route\":\"{route}\"}}");
        return resp != null && resp.Contains("\"ok\":true", StringComparison.Ordinal);
    }

    public bool ListDevices(out List<EngineDeviceInfo> capture, out List<EngineDeviceInfo> render)
    {
        capture = [];
        render = [];
        var resp = SendCommand("{\"version\":1,\"cmd\":\"list_devices\"}");
        if (resp == null) return false;
        try
        {
            using var doc = JsonDocument.Parse(resp);
            var root = doc.RootElement;
            if (root.TryGetProperty("capture", out var capArr))
            {
                foreach (var el in capArr.EnumerateArray())
                {
                    capture.Add(new EngineDeviceInfo(
                        el.GetProperty("id").GetString() ?? "",
                        el.GetProperty("name").GetString() ?? ""));
                }
            }
            if (root.TryGetProperty("render", out var renArr))
            {
                foreach (var el in renArr.EnumerateArray())
                {
                    render.Add(new EngineDeviceInfo(
                        el.GetProperty("id").GetString() ?? "",
                        el.GetProperty("name").GetString() ?? ""));
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParseState(string? resp, out bool gameBypass, out string preset, out RouteHealthInfo gameHealth, out RouteHealthInfo micHealth, out float footsteps)
    {
        gameBypass = false;
        preset = "competitive-fps";
        footsteps = 50f;
        gameHealth = new RouteHealthInfo(false, "", "", "", "", 0, 0, 0, 0f, 0f, 99, 0f, "ok", "");
        micHealth = new RouteHealthInfo(false, "", "", "", "", 0, 0, 0, 0f, 0f, null, 0f, "ok", "");
        if (resp == null) return false;
        try
        {
            using var doc = JsonDocument.Parse(resp);
            var root = doc.RootElement;
            if (root.TryGetProperty("game_bypass", out var gb)) gameBypass = gb.GetBoolean();
            if (root.TryGetProperty("preset", out var p)) preset = p.GetString() ?? preset;
            if (root.TryGetProperty("game_footsteps", out var gf)) footsteps = gf.GetSingle();
            static RouteHealthInfo ParseRoute(JsonElement el)
            {
                return new RouteHealthInfo(
                    el.TryGetProperty("active", out var a) && a.GetBoolean(),
                    el.TryGetProperty("input", out var i) ? i.GetString() ?? "" : "",
                    el.TryGetProperty("output", out var o) ? o.GetString() ?? "" : "",
                    el.TryGetProperty("input_id", out var ii) ? ii.GetString() ?? "" : "",
                    el.TryGetProperty("output_id", out var oi) ? oi.GetString() ?? "" : "",
                    el.TryGetProperty("underruns", out var u) ? u.GetUInt64() : 0,
                    el.TryGetProperty("hard_gaps", out var hg) ? hg.GetUInt64() : 0,
                    el.TryGetProperty("concealed_events", out var ce) ? ce.GetUInt64() : 0,
                    el.TryGetProperty("engine_p50_ms", out var ep) ? ep.GetSingle() : 0f,
                    el.TryGetProperty("engine_p95_ms", out var ep95) ? ep95.GetSingle() : 0f,
                    el.TryGetProperty("reserve_percentile", out var rp) && rp.ValueKind == JsonValueKind.Number ? rp.GetUInt32() : (uint?)null,
                    el.TryGetProperty("reserve_ms", out var rm) ? rm.GetSingle() : 0f,
                    el.TryGetProperty("device_state", out var ds) ? ds.GetString() ?? "ok" : "ok",
                    el.TryGetProperty("last_error", out var le) ? le.GetString() ?? "" : "");
            }
            if (root.TryGetProperty("game_route", out var gr)) gameHealth = ParseRoute(gr);
            if (root.TryGetProperty("mic_route", out var mr)) micHealth = ParseRoute(mr);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetState(out bool gameBypass, out string preset, out RouteHealthInfo gameHealth, out RouteHealthInfo micHealth, out float footsteps)
    {
        var resp = SendCommand("{\"version\":1,\"cmd\":\"get_state\"}");
        return TryParseState(resp, out gameBypass, out preset, out gameHealth, out micHealth, out footsteps);
    }

    public bool TryGetState(out bool gameBypass, out string preset, out bool gameActive, out bool micActive)
    {
        bool ok = TryGetState(out gameBypass, out preset, out var g, out var m, out _);
        gameActive = g.Active;
        micActive = m.Active;
        return ok;
    }

    public bool TryGetState(out bool gameBypass, out string preset) => TryGetState(out gameBypass, out preset, out _, out _);

    public bool ShutdownEngine()
    {
        try
        {
            var resp = SendCommand("{\"version\":1,\"cmd\":\"shutdown\"}", 500);
            DisconnectPipeOnly();
            return resp != null;
        }
        catch
        {
            DisconnectPipeOnly();
            return false;
        }
    }

    public void ResetMeters()
    {
        lock (_metersLock)
        {
            try { _accessor?.Dispose(); } catch { }
            try { _mmf?.Dispose(); } catch { }
            _accessor = null;
            _mmf = null;
        }
    }

    private readonly object _metersLock = new();

    /// <summary>Lo llaman la pantalla y el hilo que baja la música.</summary>
    public bool TryReadMeters(out SharedMetersData meters)
    {
        lock (_metersLock) return ReadMeters(out meters);
    }

    private bool ReadMeters(out SharedMetersData meters)
    {
        meters = default;
        if (!IsConnected)
        {
            ResetMeters();
            return false;
        }
        try
        {
            if (_accessor == null)
            {
                _mmf ??= MemoryMappedFile.OpenExisting(MetersMapName, MemoryMappedFileRights.Read);
                _accessor = _mmf.CreateViewAccessor(0, Marshal.SizeOf<SharedMetersData>(), MemoryMappedFileAccess.Read);
            }
            for (int attempt = 0; attempt < 4; ++attempt)
            {
                _accessor.Read(0, out SharedMetersData first);
                if (first.Version != 1 || (first.Sequence & 1u) != 0) continue;
                System.Threading.Thread.MemoryBarrier();
                _accessor.Read(0, out SharedMetersData second);
                if (first.Sequence == second.Sequence)
                {
                    meters = second;
                    return true;
                }
            }
            return false;
        }
        catch
        {
            _accessor?.Dispose();
            _accessor = null;
            _mmf?.Dispose();
            _mmf = null;
            return false;
        }
    }

    private void DisconnectPipeOnly()
    {
        var pipe = _pipe;
        _writer = null;
        _reader = null;
        _pipe = null;
        ConnectedServerPid = 0;
        // No llamar _writer.Dispose() sobre un pipe roto porque StreamWriter.Flush() lanza IOException.
        try { pipe?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        DisconnectPipeOnly();
        ResetMeters();
    }
}
