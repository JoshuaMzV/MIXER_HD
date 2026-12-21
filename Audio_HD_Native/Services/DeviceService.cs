using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Audio_HD.Core.Engine;

namespace Audio_HD.Services;

public interface IDeviceService
{
    IReadOnlyList<EngineDeviceInfo> CaptureDevices { get; }
    IReadOnlyList<EngineDeviceInfo> RenderDevices { get; }
    event EventHandler? DevicesChanged;
    Task<bool> RefreshAsync();
}

public sealed class DeviceService : IDeviceService
{
    private readonly IEngineService _engine;
    private List<EngineDeviceInfo> _capture = [];
    private List<EngineDeviceInfo> _render = [];

    public DeviceService(IEngineService engine)
    {
        _engine = engine;
    }

    public IReadOnlyList<EngineDeviceInfo> CaptureDevices => _capture;
    public IReadOnlyList<EngineDeviceInfo> RenderDevices => _render;
    public event EventHandler? DevicesChanged;

    public async Task<bool> RefreshAsync()
    {
        var (ok, cap, ren) = await _engine.ListDevicesAsync().ConfigureAwait(false);
        if (!ok) return false;
        _capture = cap;
        _render = ren;
        DevicesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }
}
