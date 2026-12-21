using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Audio_HD.Core.Engine;
using Audio_HD.Models;

namespace Audio_HD.Services;

/// <summary>
/// Fuente única de verdad para el estado del motor nativo C++20, IPC, dispositivos y telemetría.
/// </summary>
public interface IEngineService : IDisposable
{
    ConfirmedEngineState CurrentState { get; }
    bool IsConnected { get; }
    uint ConnectedServerPid { get; }
    ConnectStatus LastConnectStatus { get; }
    string? ForeignServerPath { get; }

    event EventHandler<ConfirmedEngineState>? StateUpdated;
    event EventHandler<SharedMetersData>? MetersUpdated;

    void AttachClient(EngineClient client);
    void PublishRawStateJson(string? jsonResponse);
    Task<bool> RefreshStateAsync(int timeoutMs = 1000);
    Task<bool> SetBypassAsync(string target, bool enabled);
    Task<bool> SetParamAsync(string target, string name, double value);
    Task<bool> SetBoolParamAsync(string target, string name, bool value);
    Task<bool> SetStringParamAsync(string target, string name, string value);
    Task<bool> LoadPresetAsync(string preset);
    Task<(bool Ok, string? Error)> StartRouteAsync(string route, string inputName, string outputName,
        string? inputId, string? outputId, string preset = "competitive-fps", string latencyMode = "stable");
    Task<bool> StopRouteAsync(string route);
    Task<(bool Ok, List<EngineDeviceInfo> Capture, List<EngineDeviceInfo> Render)> ListDevicesAsync();
    bool TryReadMeters(out SharedMetersData meters);
    Task<bool> ShutdownEngineAsync();
}
