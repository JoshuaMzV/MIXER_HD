using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Audio_HD.Core.Engine;
using Audio_HD.Services;

namespace Audio_HD.Controls;

/// <summary>Mueve los medidores del sonido del PC y del micrófono mientras la pantalla se ve, se grabe o no.</summary>
public sealed class LevelFeed
{
    private readonly LevelProbe _probe = new();
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly FrameworkElement _view;
    private readonly (Selector Device, RangeBase Volume, RangeBase Meter) _output, _mic;

    /// <summary>Los medidores deben ir de 0 a 1 y los volúmenes en porcentaje.</summary>
    public LevelFeed(FrameworkElement view, (Selector, RangeBase, RangeBase) output, (Selector, RangeBase, RangeBase) mic)
    {
        (_view, _output, _mic) = (view, output, mic);
        _timer.Tick += (_, _) => Update();
        view.IsVisibleChanged += (_, _) => Switch();
        Switch();
    }

    public void Stop()
    {
        _timer.Stop();
        _probe.Run(false);
    }

    private void Switch()
    {
        if (_view.IsVisible) _timer.Start();
        else
        {
            Stop();
            _output.Meter.Value = _mic.Meter.Value = 0;
        }
    }

    private void Update()
    {
        bool shown = Window.GetWindow(_view) is { WindowState: not WindowState.Minimized };
        if (shown) _probe.Select((_output.Device.SelectedItem as EngineDeviceInfo)?.Id, (_mic.Device.SelectedItem as EngineDeviceInfo)?.Id);
        _probe.Run(shown);
        Show(_output, _probe.Output);
        Show(_mic, _probe.Mic);
    }

    private static void Show((Selector Device, RangeBase Volume, RangeBase Meter) m, float peak) =>
        m.Meter.Value = LevelProbe.Fall(m.Meter.Value, LevelProbe.Scale(peak * m.Volume.Value / 100));
}
