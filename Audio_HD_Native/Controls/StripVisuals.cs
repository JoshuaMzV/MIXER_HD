using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Audio_HD.Controls;

/// <summary>Medidor por segmentos con marca del último pico. Escala: 60 dB de abajo a arriba.</summary>
public sealed class StripMeter : FrameworkElement
{
    private const double Step = 5;
    private static readonly Brush Back = EqEditor.Frozen("#191A1C"), Hot = EqEditor.Frozen("#F1C40F"), Clip = EqEditor.Frozen("#E5383B"), Mark = EqEditor.Frozen("#ECEAE4");
    private double _value, _peak;
    private long _peakAt;
    private (int, int) _drawn = (-1, -1);

    /// <summary>De 0 a 1. Se fija unas 30 veces por segundo; solo redibuja si cambia algún segmento.</summary>
    public double Value
    {
        get => _value;
        set
        {
            _value = value;
            long now = Environment.TickCount64;
            if (value >= _peak) { _peak = value; _peakAt = now; }
            else if (now - _peakAt > 900) _peak = Math.Max(value, _peak - 0.012);
            if (_drawn != Lit()) InvalidateVisual();
        }
    }

    private int Count => Math.Max(1, (int)((ActualHeight - 4) / Step));
    private (int, int) Lit() => ((int)Math.Round(_value * Count), (int)Math.Round(_peak * Count));

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
        if (w < 5 || h < 10) return;
        _drawn = Lit();
        var channel = (Brush)FindResource("ChannelBrush");
        for (int i = 0; i < _drawn.Item1; i++)
        {
            double level = (double)i / Count;
            dc.DrawRectangle(level >= 0.98 ? Clip : level >= 0.9 ? Hot : channel, null, new Rect(2, h - 2 - (i + 1) * Step + 1, w - 4, Step - 1));
        }
        if (_drawn.Item2 > 0) dc.DrawRectangle(Mark, null, new Rect(2, h - 2 - _drawn.Item2 * Step + 1, w - 4, 2));
    }
}

/// <summary>Marcas al lado del fader, alineadas con el recorrido del botón.</summary>
public sealed class FaderScale : FrameworkElement
{
    private const double HalfCap = 21;
    private static readonly Brush Label = EqEditor.Frozen("#A3A5A7");
    private static readonly Pen Tick = EqEditor.FrozenPen("#70747A", 1);
    private static readonly (double, string)[] Db = [(100, "+12"), (87.5, "+6"), (75, "0"), (53.1, "−6"), (37.6, "−12"), (18.8, "−24"), (0, "−∞")];
    private static readonly (double, string)[] Percents = [(100, "100"), (75, "75"), (50, "50"), (25, "25"), (0, "0")];
    private bool _percent;

    public bool Percent { get => _percent; set { if (_percent == value) return; _percent = value; InvalidateVisual(); } }

    protected override void OnRender(DrawingContext dc)
    {
        double travel = ActualHeight - 2 * HalfCap;
        if (travel < 20) return;
        double last = -100;
        foreach (var (position, name) in _percent ? Percents : Db)
        {
            double y = Math.Round(HalfCap + (1 - position / 100) * travel) + 0.5;
            if (y - last < 13) continue;
            last = y;
            dc.DrawLine(Tick, new Point(0, y), new Point(5, y));
            EqEditor.Write(this, dc, name, 9, y - 6.5, 11, Label);
        }
    }
}

/// <summary>Resumen del canal: la curva de su ecualizador o una nota corta de lo que hace.</summary>
public sealed class MiniCurve : FrameworkElement
{
    private static readonly Brush Back = EqEditor.Frozen("#191A1C"), Label = EqEditor.Frozen("#A3A5A7");
    private static readonly Pen Zero = EqEditor.FrozenPen("#3A3D41", 1);
    private List<EqBand>? _bands;
    private bool _enabled;
    private string _note = "";

    public string Note { get => _note; set { if (_note == value) return; _note = value; InvalidateVisual(); } }

    public void Show(IEnumerable<EqBand>? bands, bool enabled)
    {
        _bands = bands?.Where(b => b.On).Select(b => b.Clone()).ToList();
        _enabled = enabled;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
        if (w < 20 || h < 12) return;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
        if (_bands != null)
        {
            dc.DrawLine(Zero, new Point(0, h / 2), new Point(w, h / 2));
            var line = new StreamGeometry();
            using (var g = line.Open())
                for (double x = 0; x <= w; x += 3)
                {
                    double hz = EqEditor.Low * Math.Pow(EqEditor.High / EqEditor.Low, x / w);
                    double db = _enabled ? _bands.Sum(b => EqEditor.ResponseDb(b, hz)) : 0;
                    var p = new Point(x, h / 2 - Math.Clamp(db, -18, 18) / 18 * (h / 2 - 3));
                    if (x == 0) g.BeginFigure(p, false, false); else g.LineTo(p, true, true);
                }
            dc.DrawGeometry(null, new Pen(_enabled ? (Brush)FindResource("ChannelBrush") : Label, 2) { LineJoin = PenLineJoin.Round }, line);
        }
        if (_note.Length > 0) EqEditor.Write(this, dc, _note, 7, _bands != null ? 3 : h / 2 - 7, 11, Label);
        dc.Pop();
    }
}

/// <summary>Reparte los controles en tantas columnas como quepan.</summary>
public sealed class FlowGrid : UniformGrid
{
    public double MinItemWidth { get; set; } = 200;

    protected override Size MeasureOverride(Size available)
    {
        if (!double.IsInfinity(available.Width)) Columns = Math.Max(1, (int)(available.Width / MinItemWidth));
        return base.MeasureOverride(available);
    }
}
