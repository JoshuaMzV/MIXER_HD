using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Audio_HD.Core.Engine;
using Audio_HD.Models;

namespace Audio_HD.Services;

/// <summary>
/// Servicio centralizado que envuelve EngineClient y publica instantáneas confirmadas
/// para que todos los ViewModels compartan una única fuente de verdad.
/// </summary>
public sealed class EngineService : IEngineService
{
    private readonly object _stateLock = new();
    private EngineClient _client;
    private ConfirmedEngineState _currentState = ConfirmedEngineState.Disconnected;
    private bool _ownsClient;

    public EngineService(EngineClient? existingClient = null)
    {
        if (existingClient != null)
        {
            _client = existingClient;
            _ownsClient = false;
        }
        else
        {
            _client = new EngineClient();
            _ownsClient = true;
        }
    }

    public ConfirmedEngineState CurrentState
    {
        get { lock (_stateLock) return _currentState; }
    }

    public bool IsConnected => _client.IsConnected;
    public uint ConnectedServerPid => _client.ConnectedServerPid;
    public ConnectStatus LastConnectStatus { get; private set; } = ConnectStatus.NoServer;
    public string? ForeignServerPath { get; private set; }

    public event EventHandler<ConfirmedEngineState>? StateUpdated;
    public event EventHandler<SharedMetersData>? MetersUpdated;

    public void AttachClient(EngineClient client)
    {
        if (ReferenceEquals(_client, client)) return;
        if (_ownsClient) _client.Dispose();
        _client = client;
        _ownsClient = false;
    }

    /// <summary>Respuesta completa de get_state, para los controles que se atan por nombre.</summary>
    public event Action<string>? RawStateReceived;

    /// <summary>Envía una orden al motor desde un hilo de trabajo.</summary>
    public string? Send(string json, int timeoutMs = 1000) => _client.SendCommand(json, timeoutMs);

    public void PublishRawStateJson(string? jsonResponse)
    {
        if (jsonResponse != null) RawStateReceived?.Invoke(jsonResponse);
        if (TryParseConfirmedState(jsonResponse, out var parsed))
        {
            SetState(parsed);
        }
    }

    public Task<bool> RefreshStateAsync(int timeoutMs = 1000) => Task.Run(() =>
    {
        var resp = _client.SendCommand("{\"version\":1,\"cmd\":\"get_state\"}", timeoutMs);
        if (resp != null) RawStateReceived?.Invoke(resp);
        if (!TryParseConfirmedState(resp, out var parsed))
        {
            return false;
        }
        SetState(parsed);
        return true;
    });

    public async Task<bool> SetBypassAsync(string target, bool enabled)
    {
        bool ok = await Task.Run(() => _client.SetBypass(enabled, target)).ConfigureAwait(false);
        if (ok) await RefreshStateAsync(500).ConfigureAwait(false);
        return ok;
    }

    public async Task<bool> SetParamAsync(string target, string name, double value)
    {
        bool ok = await Task.Run(() => _client.SetParam(target, name, value)).ConfigureAwait(false);
        if (ok) await RefreshStateAsync(500).ConfigureAwait(false);
        return ok;
    }

    public async Task<bool> SetBoolParamAsync(string target, string name, bool value)
    {
        bool ok = await Task.Run(() => _client.SetBoolParam(target, name, value)).ConfigureAwait(false);
        if (ok) await RefreshStateAsync(500).ConfigureAwait(false);
        return ok;
    }

    public async Task<bool> SetStringParamAsync(string target, string name, string value)
    {
        string escaped = JsonSerializer.Serialize(value);
        string cmd = $"{{\"version\":1,\"cmd\":\"set_param\",\"target\":\"{target}\",\"name\":\"{name}\",\"value\":{escaped}}}";
        bool ok = await Task.Run(() =>
        {
            var resp = _client.SendCommand(cmd, 1500);
            return resp != null && resp.Contains("\"ok\":true", StringComparison.Ordinal);
        }).ConfigureAwait(false);
        if (ok) await RefreshStateAsync(500).ConfigureAwait(false);
        return ok;
    }

    public async Task<bool> LoadPresetAsync(string preset)
    {
        bool ok = await Task.Run(() => _client.LoadPreset(preset)).ConfigureAwait(false);
        if (ok) await RefreshStateAsync(500).ConfigureAwait(false);
        return ok;
    }

    public async Task<(bool Ok, string? Error)> StartRouteAsync(string route, string inputName, string outputName,
        string? inputId, string? outputId, string preset = "competitive-fps", string latencyMode = "stable")
    {
        var result = await Task.Run(() =>
        {
            bool ok = _client.StartRoute(route, inputName, outputName, out string? err, preset, latencyMode, inputId, outputId);
            return (ok, err);
        }).ConfigureAwait(false);
        await RefreshStateAsync(800).ConfigureAwait(false);
        return result;
    }

    public async Task<bool> StopRouteAsync(string route)
    {
        bool ok = await Task.Run(() => _client.StopRoute(route)).ConfigureAwait(false);
        await RefreshStateAsync(800).ConfigureAwait(false);
        return ok;
    }

    public Task<(bool Ok, List<EngineDeviceInfo> Capture, List<EngineDeviceInfo> Render)> ListDevicesAsync() =>
        Task.Run(() =>
        {
            bool ok = _client.ListDevices(out var capture, out var render);
            return (ok, capture, render);
        });

    public bool TryReadMeters(out SharedMetersData meters)
    {
        bool ok = _client.TryReadMeters(out meters);
        if (ok) MetersUpdated?.Invoke(this, meters);
        return ok;
    }

    public Task<bool> ShutdownEngineAsync() => Task.Run(() => _client.ShutdownEngine());

    private readonly CutTracker _gameCuts = new("juego"), _micCuts = new("microfono");

    private void SetState(ConfirmedEngineState next)
    {
        lock (_stateLock)
        {
            next = next with
            {
                GameRoute = _gameCuts.Track(next.GameRoute, next.TimestampUtc),
                MicRoute = _micCuts.Track(next.MicRoute, next.TimestampUtc)
            };
            _currentState = next;
        }
        StateUpdated?.Invoke(this, next);
    }

    public static bool TryParseConfirmedState(string? json, out ConfirmedEngineState state)
    {
        state = ConfirmedEngineState.Disconnected;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()) return false;

            static RouteStatusModel ParseRoute(JsonElement el) => new(
                el.TryGetProperty("active", out var a) && a.GetBoolean(),
                el.TryGetProperty("input", out var i) ? i.GetString() ?? "" : "",
                el.TryGetProperty("output", out var o) ? o.GetString() ?? "" : "",
                el.TryGetProperty("input_id", out var ii) ? ii.GetString() ?? "" : "",
                el.TryGetProperty("output_id", out var oi) ? oi.GetString() ?? "" : "",
                el.TryGetProperty("underruns", out var u) ? u.GetUInt64() : 0,
                el.TryGetProperty("hard_gaps", out var hg) ? hg.GetUInt64() : 0,
                el.TryGetProperty("concealed_events", out var ce) ? ce.GetUInt64() : 0,
                el.TryGetProperty("engine_p50_ms", out var p50) ? p50.GetSingle() : 0f,
                el.TryGetProperty("engine_p95_ms", out var p95) ? p95.GetSingle() : 0f,
                el.TryGetProperty("mic_algo_latency_ms", out var algo) ? algo.GetSingle() : 0f,
                el.TryGetProperty("dsp_block_max_ms", out var bmax) ? bmax.GetSingle() : 0f,
                el.TryGetProperty("reserve_percentile", out var rp) && rp.ValueKind == JsonValueKind.Number ? rp.GetUInt32() : null,
                el.TryGetProperty("reserve_ms", out var rm) ? rm.GetSingle() : 0f,
                el.TryGetProperty("device_state", out var ds) ? ds.GetString() ?? "ok" : "ok",
                el.TryGetProperty("last_error", out var le) ? le.GetString() ?? "" : "",
                el.TryGetProperty("dfn_fallback_blocks", out var fb) ? fb.GetUInt64() : 0,
                el.TryGetProperty("mic_dfn_cpu_pct", out var cpu) ? cpu.GetSingle() : 0f);

            string cleanStr = root.TryGetProperty("mic_clean_state", out var cs)
                ? cs.GetString() ?? "standard"
                : (root.TryGetProperty("mic_clean_mode", out var cm) ? cm.GetString() ?? "standard" : "standard");

            MicCleanState cleanState = cleanStr switch
            {
                "loading" => MicCleanState.Loading,
                "max" => MicCleanState.Max,
                "failed" => MicCleanState.Failed,
                _ => MicCleanState.Standard
            };

            state = new ConfirmedEngineState(
                Connected: true,
                Running: root.TryGetProperty("running", out var run) && run.GetBoolean(),
                Preset: root.TryGetProperty("preset", out var pr) ? pr.GetString() ?? "competitive-fps" : "competitive-fps",
                LatencyMode: root.TryGetProperty("latency_mode", out var lm) ? lm.GetString() ?? "stable" : "stable",
                GameBypass: root.TryGetProperty("game_bypass", out var gb) && gb.GetBoolean(),
                MicBypass: root.TryGetProperty("mic_bypass", out var mb) && mb.GetBoolean(),
                GameTrimDb: root.TryGetProperty("game_trim_db", out var gt) ? gt.GetSingle() : 0f,
                GameFootsteps: root.TryGetProperty("game_footsteps", out var gf) ? gf.GetSingle() : 50f,
                GameBass: root.TryGetProperty("game_bass", out var gba) ? gba.GetSingle() : 0f,
                GameClarity: root.TryGetProperty("game_clarity", out var gcl) ? gcl.GetSingle() : 0f,
                GameGunshots: root.TryGetProperty("game_gunshots", out var ggs) ? ggs.GetSingle() : 0f,
                GameJumpscare: root.TryGetProperty("game_jumpscare", out var gjm) ? gjm.GetSingle() : 0f,
                MicTrimDb: root.TryGetProperty("mic_trim_db", out var mt) ? mt.GetSingle() : 0f,
                MicThresholdDb: root.TryGetProperty("mic_threshold_db", out var mth) ? mth.GetSingle() : -45f,
                MicGateHoldMs: root.TryGetProperty("mic_gate_hold_ms", out var mgh) ? mgh.GetSingle() : 250f,
                MicEqEnabled: !root.TryGetProperty("mic_eq_enabled", out var meq) || meq.GetBoolean(),
                MicHighPassHz: root.TryGetProperty("mic_highpass_hz", out var mhp) ? mhp.GetSingle() : 85f,
                MicBodyDb: root.TryGetProperty("mic_body_db", out var mbd) ? mbd.GetSingle() : 0f,
                MicPresenceDb: root.TryGetProperty("mic_presence_db", out var mpr) ? mpr.GetSingle() : 3f,
                MicCleanState: cleanState,
                MicCleanError: root.TryGetProperty("mic_clean_error", out var mce) ? mce.GetString() ?? "" : "",
                MicModeLatencyMs: root.TryGetProperty("mic_mode_latency_ms", out var mml) ? mml.GetSingle() : 23.0f,
                MicDfnCpuPct: root.TryGetProperty("mic_dfn_cpu_pct", out var mcpu) ? mcpu.GetSingle() : 0f,
                PhysicalCpuCores: root.TryGetProperty("cpu_cores_physical", out var cc) ? cc.GetUInt32() : 0,
                GameRoute: root.TryGetProperty("game_route", out var gr) ? ParseRoute(gr) : RouteStatusModel.Empty,
                MicRoute: root.TryGetProperty("mic_route", out var mr) ? ParseRoute(mr) : RouteStatusModel.Empty,
                TimestampUtc: DateTime.UtcNow);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_ownsClient) _client.Dispose();
    }
}
