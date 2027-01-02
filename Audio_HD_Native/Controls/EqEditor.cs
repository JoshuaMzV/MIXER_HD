using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Audio_HD.Controls;

public sealed class EqBand
{
    public string Type = "pk";
    public double Frequency = 1000, Gain, Q = 1;
    public bool On = true;
    public EqBand Clone() => (EqBand)MemberwiseClone();
}

/// <summary>
/// Ecualizador libre: doble clic crea un punto donde sea, arrastrar lo mueve,
/// la rueda cambia el ancho y clic derecho lo quita. La curva usa las mismas fórmulas que el motor.
/// </summary>
public sealed class EqEditor : FrameworkElement
{
    public const int MaxBands = 10;
    private const double Rate = 48000, Range = 18;
    internal const double Low = 20, High = 20000;
    private static readonly Brush Back = Frozen("#191A1C"), Label = Frozen("#94969A"), Off = Frozen("#85878A"),
        Text = Frozen("#17181A"), SpectrumFill = Frozen("#1CFFFFFF");
    private static readonly Typeface Face = new("Bahnschrift, Segoe UI");
    private static readonly Pen Grid = FrozenPen("#2B2D30", 1), Zero = FrozenPen("#5A5F65", 1),
        CurveOff = FrozenPen("#85878A", 1.5), Ring = FrozenPen("#ECEAE4", 2);
    private float[]? _spectrum;

    private int _drag = -1;
    private bool _enabled = true;

    public EqEditor()
    {
        MinHeight = 110;
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Cross;
        ToolTip = "Doble clic: nuevo punto · Arrastrar: mover · Rueda: ancho · Clic derecho: quitar";
    }

    /// <summary>"game", "mic" o "chat".</summary>
    public string Target { get; set; } = "game";
    public string State { get; set; } = "game_eq";
    public List<EqBand> Bands { get; private set; } = [];
    public int Selected { get; private set; } = -1;
    public EqBand? Current => Selected >= 0 && Selected < Bands.Count ? Bands[Selected] : null;
    public bool Dragging => _drag >= 0;
    public bool EqEnabled { get => _enabled; set { _enabled = value; InvalidateVisual(); } }
    /// <summary>Lo que suena ahora, de 0 a 1 en bandas repartidas como el eje. null: nada que mostrar.</summary>
    public float[]? Spectrum { get => _spectrum; set { if (_spectrum == null && value == null) return; _spectrum = value; InvalidateVisual(); } }
    public event EventHandler? Changed;
    public event EventHandler? SelectionChanged;

    public void Load(IEnumerable<EqBand> bands, bool enabled)
    {
        if (Dragging) return;
        Bands = bands.ToList();
        _enabled = enabled;
        if (Selected >= Bands.Count) Selected = Bands.Count - 1;
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Load(JsonElement eq)
    {
        var bands = new List<EqBand>();
        foreach (var b in eq.GetProperty("bands").EnumerateArray())
            bands.Add(new EqBand { Type = b[0].GetString() ?? "pk", Frequency = b[1].GetDouble(), Gain = b[2].GetDouble(), Q = b[3].GetDouble(), On = b[4].GetBoolean() });
        Load(bands, eq.GetProperty("enabled").GetBoolean());
    }

    /// <summary>Reemplaza los puntos y lo envía al motor.</summary>
    public void Apply(IEnumerable<EqBand> bands)
    {
        Bands = bands.Select(b => b.Clone()).ToList();
        Selected = -1;
        _enabled = true;
        Notify();
    }

    public void Notify()
    {
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public string Command()
    {
        var bands = string.Join(",", Bands.Select(b => string.Create(CultureInfo.InvariantCulture,
            $"[\"{b.Type}\",{b.Frequency:0.##},{b.Gain:0.##},{b.Q:0.###},{(b.On ? "true" : "false")}]")));
        return $"{{\"version\":1,\"cmd\":\"set_eq\",\"target\":\"{Target}\",\"enabled\":{(_enabled ? "true" : "false")},\"bands\":[{bands}]}}";
    }

    public void AddBand(double frequency, double gain)
    {
        if (Bands.Count >= MaxBands) return;
        Bands.Add(new EqBand { Frequency = Math.Round(frequency), Gain = Math.Round(gain, 1), Q = 1.2 });
        Selected = Bands.Count - 1;
        _enabled = true;
        Notify();
    }

    public void RemoveSelected()
    {
        if (Current == null) return;
        Bands.RemoveAt(Selected);
        Selected = -1;
        Notify();
    }

    private double X(double hz) => Math.Log(hz / Low) / Math.Log(High / Low) * ActualWidth;
    private double Hz(double x) => Low * Math.Pow(High / Low, Math.Clamp(x / ActualWidth, 0, 1));
    private double Y(double db) => ActualHeight / 2 - db / Range * (ActualHeight / 2 - 8);
    private double Db(double y) => Math.Clamp((ActualHeight / 2 - y) / (ActualHeight / 2 - 8) * Range, -Range, Range);
    private static bool HasGain(EqBand b) => b.Type is "pk" or "ls" or "hs";

    /// <summary>Respuesta en dB de una banda (mismas ecuaciones RBJ del motor).</summary>
    public static double ResponseDb(EqBand b, double hz)
    {
        double w0 = 2 * Math.PI * Math.Clamp(b.Frequency, 10, Rate * 0.45) / Rate, c = Math.Cos(w0), s = Math.Sin(w0);
        double a = Math.Pow(10, b.Gain / 40), al = s / (2 * b.Q), r = 2 * Math.Sqrt(a) * al;
        (double b0, double b1, double b2, double a0, double a1, double a2) = b.Type switch
        {
            "ls" => (a * (a + 1 - (a - 1) * c + r), 2 * a * (a - 1 - (a + 1) * c), a * (a + 1 - (a - 1) * c - r),
                     a + 1 + (a - 1) * c + r, -2 * (a - 1 + (a + 1) * c), a + 1 + (a - 1) * c - r),
            "hs" => (a * (a + 1 + (a - 1) * c + r), -2 * a * (a - 1 + (a + 1) * c), a * (a + 1 + (a - 1) * c - r),
                     a + 1 - (a - 1) * c + r, 2 * (a - 1 - (a + 1) * c), a + 1 - (a - 1) * c - r),
            "hp" => ((1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + al, -2 * c, 1 - al),
            "lp" => ((1 - c) / 2, 1 - c, (1 - c) / 2, 1 + al, -2 * c, 1 - al),
            _ => (1 + al * a, -2 * c, 1 - al * a, 1 + al / a, -2 * c, 1 - al / a)
        };
        double w = 2 * Math.PI * hz / Rate, c1 = Math.Cos(w), s1 = Math.Sin(w), c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w);
        double n = Sq(b0 + b1 * c1 + b2 * c2) + Sq(b1 * s1 + b2 * s2), d = Sq(a0 + a1 * c1 + a2 * c2) + Sq(a1 * s1 + a2 * s2);
        return 10 * Math.Log10(Math.Max(n / d, 1e-9));
        static double Sq(double v) => v * v;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
        var accent = (Brush)FindResource("ChannelBrush");
        DrawSpectrum(dc, w, h);
        foreach (var (hz, name) in new[] { (50.0, "50"), (100, "100"), (200, "200"), (500, "500"), (1000, "1k"), (2000, "2k"), (5000, "5k"), (10000, "10k") })
        {
            dc.DrawLine(Grid, new Point(X(hz), 0), new Point(X(hz), h));
            Write(this, dc, name, X(hz) + 4, 4, 11, Label);
        }
        foreach (var db in new[] { -12, -6, 6, 12 })
        {
            dc.DrawLine(Grid, new Point(0, Y(db)), new Point(w, Y(db)));
            Write(this, dc, $"{db:+0;−0}", 6, Y(db) - 14, 11, Label);
        }
        dc.DrawLine(Zero, new Point(0, Y(0)), new Point(w, Y(0)));

        var active = Bands.Where(b => b.On).ToList();
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var l = line.Open())
        using (var a = area.Open())
        {
            a.BeginFigure(new Point(0, Y(0)), true, true);
            for (double x = 0; x <= w; x += 2)
            {
                double hz = Hz(x), db = active.Sum(b => ResponseDb(b, hz));
                var p = new Point(x, Y(Math.Clamp(db, -30, 30)));
                if (x == 0) l.BeginFigure(p, false, false); else l.LineTo(p, true, true);
                a.LineTo(p, false, false);
            }
            a.LineTo(new Point(w, Y(0)), false, false);
        }
        if (_enabled)
        {
            dc.PushOpacity(0.18);
            dc.DrawGeometry(accent, null, area);
            dc.Pop();
        }
        dc.DrawGeometry(null, _enabled ? new Pen(accent, 3) { LineJoin = PenLineJoin.Round } : CurveOff, line);
        for (int i = 0; i < Bands.Count; i++)
        {
            var p = Position(Bands[i]);
            dc.DrawEllipse(Bands[i].On && _enabled ? accent : Off, i == Selected ? Ring : null, p, 12, 12);
            Write(this, dc, (i + 1).ToString(), p.X - (i >= 9 ? 7 : 3.5), p.Y - 8, 13, Text);
        }
        if (Bands.Count == 0) Write(this, dc, "Doble clic en cualquier lugar para crear un punto", w / 2 - 150, h / 2 - 34, 14, Label);
    }

    private void DrawSpectrum(DrawingContext dc, double w, double h)
    {
        if (_spectrum is not { Length: > 1 } s) return;
        var shape = new StreamGeometry();
        using (var g = shape.Open())
        {
            g.BeginFigure(new Point(0, h), true, true);
            for (int i = 0; i < s.Length; i++) g.LineTo(new Point(i * w / (s.Length - 1), h - s[i] * h * 0.8), false, true);
            g.LineTo(new Point(w, h), false, false);
        }
        dc.DrawGeometry(SpectrumFill, null, shape);
    }

    private Point Position(EqBand b) => new(X(b.Frequency), Y(HasGain(b) ? b.Gain : 0));

    private int Hit(Point p)
    {
        int best = -1;
        double distance = 15;
        for (int i = 0; i < Bands.Count; i++)
        {
            double d = (Position(Bands[i]) - p).Length;
            if (d <= distance) { distance = d; best = i; }
        }
        return best;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        int hit = Hit(p);
        if (hit < 0 && e.ClickCount == 2)
        {
            AddBand(Hz(p.X), Db(p.Y));
            hit = Selected;
        }
        Selected = hit;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        if (hit >= 0)
        {
            _drag = hit;
            CaptureMouse();
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag >= 0) DragTo(e.GetPosition(this));
    }

    internal void DragTo(Point p)
    {
        if (Current is not { } b) return;
        b.Frequency = Math.Round(Hz(p.X));
        if (HasGain(b)) b.Gain = Math.Round(Db(p.Y), 1);
        Notify();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_drag < 0) return;
        _drag = -1;
        Notify();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        int hit = Hit(e.GetPosition(this));
        if (hit < 0) return;
        Selected = hit;
        RemoveSelected();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        int hit = Hit(e.GetPosition(this));
        if (hit >= 0) Selected = hit;
        if (hit < 0 || Current is not { } b) return;
        b.Q = Math.Round(Math.Clamp(b.Q * (e.Delta > 0 ? 1.15 : 1 / 1.15), 0.2, 12), 2);
        Notify();
        e.Handled = true;
    }

    internal static void Write(Visual owner, DrawingContext dc, string text, double x, double y, double size, Brush brush) =>
        dc.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, size, brush,
            VisualTreeHelper.GetDpi(owner).PixelsPerDip), new Point(x, y));

    internal static Brush Frozen(string color)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        b.Freeze();
        return b;
    }

    internal static Pen FrozenPen(string color, double width)
    {
        var p = new Pen(Frozen(color), width) { LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }
}
