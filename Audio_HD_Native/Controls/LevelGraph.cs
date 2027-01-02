using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Audio_HD.Controls;

/// <summary>Últimos segundos de la voz: cómo entra, cómo sale y cuánto la sube o baja el volumen automático.</summary>
public sealed class LevelGraph : FrameworkElement
{
    private const int Points = 200;
    private const double Floor = -66;
    private static readonly Brush Back = EqEditor.Frozen("#191A1C"), InputFill = EqEditor.Frozen("#50A3A5A7"),
        Label = EqEditor.Frozen("#94969A"), Up = EqEditor.Frozen("#ECEAE4"), Down = EqEditor.Frozen("#E9B44C");
    private static readonly Pen Output = EqEditor.FrozenPen("#7FC8A9", 3), GridPen = EqEditor.FrozenPen("#2B2D30", 1),
        TargetPen = Dashed("#ECEAE4"), UpPen = EqEditor.FrozenPen("#ECEAE4", 1.6), ZeroPen = EqEditor.FrozenPen("#5A5F65", 1);
    private readonly float[] _in = new float[Points], _out = new float[Points], _gain = new float[Points];
    private int _next;

    public LevelGraph()
    {
        MinHeight = 120;
        ClipToBounds = true;
        Array.Fill(_in, -100f);
        Array.Fill(_out, -100f);
    }

    public double TargetDb { get; set; } = -18;

    public void Push(float inputDb, float outputDb, float gainDb)
    {
        _in[_next] = inputDb;
        _out[_next] = outputDb;
        _gain[_next] = gainDb;
        _next = (_next + 1) % Points;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, top = h - 52;
        if (w < 20 || h < 70) return;
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
        double Y(double db) => 6 + (1 - (Math.Clamp(db, Floor, 0) - Floor) / -Floor) * (top - 12);
        double G(double db) => h - 25 - Math.Clamp(db, -20, 20) / 20 * 20;
        foreach (var db in new[] { -12, -24, -36, -48 })
        {
            dc.DrawLine(GridPen, new Point(0, Y(db)), new Point(w, Y(db)));
            Write(dc, $"−{-db}", 6, Y(db) - 14, Label);
        }
        var area = new StreamGeometry();
        var line = new StreamGeometry();
        var gain = new StreamGeometry();
        using (var a = area.Open())
        using (var l = line.Open())
        using (var g = gain.Open())
        {
            a.BeginFigure(new Point(0, top), true, true);
            for (int i = 0; i < Points; i++)
            {
                int k = (_next + i) % Points;
                double x = i * w / (Points - 1);
                a.LineTo(new Point(x, Y(_in[k])), false, false);
                if (i == 0)
                {
                    l.BeginFigure(new Point(x, Y(_out[k])), false, false);
                    g.BeginFigure(new Point(x, G(_gain[k])), false, false);
                    continue;
                }
                l.LineTo(new Point(x, Y(_out[k])), true, true);
                g.LineTo(new Point(x, G(_gain[k])), true, true);
            }
            a.LineTo(new Point(w, top), false, false);
        }
        dc.DrawGeometry(InputFill, null, area);
        dc.DrawLine(TargetPen, new Point(0, Y(TargetDb)), new Point(w, Y(TargetDb)));
        dc.DrawGeometry(null, Output, line);
        dc.DrawLine(ZeroPen, new Point(0, G(0)), new Point(w, G(0)));
        dc.DrawGeometry(null, UpPen, gain);
        float now = _gain[(_next + Points - 1) % Points];
        Write(dc, now >= 0.5 ? $"Sube {now:0} dB" : now <= -0.5 ? $"Baja {-now:0} dB" : "Sin cambio", 6, h - 50, now < -0.5 ? Down : Up);
    }

    private void Write(DrawingContext dc, string text, double x, double y, Brush brush) => EqEditor.Write(this, dc, text, x, y, 12, brush);

    private static Pen Dashed(string color)
    {
        var p = new Pen(EqEditor.Frozen(color), 1) { DashStyle = DashStyles.Dash };
        p.Freeze();
        return p;
    }
}

/// <summary>Curva del compresor con un punto que muestra dónde está la voz en este momento.</summary>
public sealed class CompressorCurve : FrameworkElement
{
    private static readonly Brush Back = EqEditor.Frozen("#191A1C"), Dot = EqEditor.Frozen("#ECEAE4");
    private static readonly Pen Line = EqEditor.FrozenPen("#7FC8A9", 3), Same = EqEditor.FrozenPen("#5A5F65", 1);
    private const double Knee = 6;
    private double _level = -100;

    public CompressorCurve() { MinHeight = 110; ClipToBounds = true; }
    public double Threshold { get; set; } = -20;
    public double Ratio { get; set; } = 3;

    public void Update(double threshold, double ratio, double level)
    {
        Threshold = threshold;
        Ratio = ratio;
        _level = level;
        InvalidateVisual();
    }

    private double Out(double x)
    {
        double over = x - Threshold, slope = 1 / Ratio - 1;
        if (over <= -Knee / 2) return x;
        return over >= Knee / 2 ? x + slope * over : x + slope * (over + Knee / 2) * (over + Knee / 2) / (2 * Knee);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
        Point P(double x) => new((x + 60) / 60 * w, h - (Out(x) + 60) / 60 * h);
        dc.DrawLine(Same, new Point(0, h), new Point(w, 0));
        for (double x = -60; x < 0; x += 2) dc.DrawLine(Line, P(x), P(x + 2));
        if (_level > -60) dc.DrawEllipse(Dot, null, P(Math.Min(_level, 0)), 5, 5);
    }
}
