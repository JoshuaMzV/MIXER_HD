using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Audio_HD.Controls;

/// <summary>
/// Línea de tiempo de un clip: imágenes arriba y una fila por pista de sonido.
/// Se arrastran los bordes para recortar y el resto para moverse por el video.
/// </summary>
public sealed class ClipTimeline : FrameworkElement
{
    public const double FilmHeight = 54, WaveHeight = 34, Gap = 2;
    private const double Grip = 9, Shortest = 0.5;

    private double _duration, _start, _end, _playhead;
    private ImageSource? _film;
    private float[][] _waves = [];
    private bool[] _on = [];
    private int _drag; // 1 inicio, 2 fin, 3 posición

    public ClipTimeline()
    {
        ClipToBounds = true;
        Focusable = false;
    }

    public event EventHandler? RangeChanged;
    public event EventHandler<double>? Seeked;

    public double Start => _start;
    public double End => _end;
    public bool Dragging => _drag != 0;
    public double Playhead { get => _playhead; set { if (Math.Abs(_playhead - value) > 0.004) { _playhead = value; InvalidateVisual(); } } }
    public ImageSource? Film { set { _film = value; InvalidateVisual(); } }

    public void Load(double duration, int waves)
    {
        (_duration, _start, _end, _playhead, _film) = (duration, 0, duration, 0, null);
        _waves = new float[waves][];
        _on = new bool[waves];
        Array.Fill(_on, true);
        InvalidateMeasure();
        InvalidateVisual();
    }

    public void SetWave(int row, float[] wave) { if (row < _waves.Length) { _waves[row] = wave; InvalidateVisual(); } }
    public void SetOn(int row, bool on) { if (row < _on.Length) { _on[row] = on; InvalidateVisual(); } }

    public void SetRange(double start, double end)
    {
        _start = Math.Clamp(start, 0, Math.Max(0, _duration - Shortest));
        _end = Math.Clamp(end, Math.Min(_start + Shortest, _duration), _duration);
        InvalidateVisual();
        RangeChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 400 : available.Width, FilmHeight + _waves.Length * (WaveHeight + Gap));

    private Brush Res(string key) => (Brush)FindResource(key);
    private double X(double seconds) => _duration > 0 ? seconds / _duration * ActualWidth : 0;
    private double At(double x) => ActualWidth > 0 ? Math.Clamp(x / ActualWidth, 0, 1) * _duration : 0;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        var well = Res("BgDark");
        dc.DrawRectangle(well, null, new Rect(0, 0, w, FilmHeight));
        if (_film != null) dc.DrawImage(_film, new Rect(0, 0, w, FilmHeight));
        for (int row = 0; row < _waves.Length; row++)
        {
            double top = FilmHeight + Gap + row * (WaveHeight + Gap), mid = top + WaveHeight / 2;
            dc.DrawRectangle(well, null, new Rect(0, top, w, WaveHeight));
            if (_waves[row] is not { Length: > 1 } wave) continue;
            var shape = new StreamGeometry();
            using (var g = shape.Open())
            {
                double Px(int i) => (double)i / (wave.Length - 1) * w;
                double Py(int i) => Math.Max(0.5, wave[i] * (WaveHeight / 2 - 2));
                g.BeginFigure(new Point(0, mid - Py(0)), true, true);
                for (int i = 1; i < wave.Length; i++) g.LineTo(new Point(Px(i), mid - Py(i)), false, false);
                for (int i = wave.Length - 1; i >= 0; i--) g.LineTo(new Point(Px(i), mid + Py(i)), false, false);
            }
            shape.Freeze();
            var fill = _on[row] ? Res(row == 0 ? "ChGame" : "ChMic") : Res("BorderLight");
            dc.DrawGeometry(fill, null, shape);
        }
        if (_duration <= 0) return;

        double a = X(_start), b = X(_end);
        var shade = new SolidColorBrush(Color.FromArgb(178, 0x19, 0x1A, 0x1C));
        if (a > 0) dc.DrawRectangle(shade, null, new Rect(0, 0, a, h));
        if (b < w) dc.DrawRectangle(shade, null, new Rect(b, 0, Math.Max(0, w - b), h));
        var ink = Res("TextDark");
        dc.DrawRectangle(null, new Pen(ink, 2), new Rect(a + 1, 1, Math.Max(0, b - a - 2), Math.Max(0, h - 2)));
        var notch = new Pen(Res("BgSidebar"), 1.5);
        foreach (double x in (double[])[a, b - Grip])
        {
            dc.DrawRectangle(ink, null, new Rect(x, 0, Grip, h));
            dc.DrawLine(notch, new Point(x + Grip / 2, h / 2 - 9), new Point(x + Grip / 2, h / 2 + 9));
        }
        double p = Math.Clamp(X(_playhead), 0, w);
        dc.DrawRectangle(Res("BgSidebar"), null, new Rect(p - 2, 0, 4, h));
        dc.DrawRectangle(Res("StatusWarn"), null, new Rect(p - 1, 0, 2, h));
    }

    private int Hit(double x) => Math.Abs(x - (X(_start) + Grip / 2)) <= Grip ? 1 : Math.Abs(x - (X(_end) - Grip / 2)) <= Grip ? 2 : 3;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_duration <= 0) return;
        _drag = Hit(e.GetPosition(this).X);
        CaptureMouse();
        Move(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X;
        if (_drag == 0) Cursor = _duration > 0 && Hit(x) != 3 ? Cursors.SizeWE : Cursors.IBeam;
        else Move(x);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    protected override void OnLostMouseCapture(MouseEventArgs e) => _drag = 0;

    private void Move(double x)
    {
        double at = At(x);
        if (_drag == 1) SetRange(Math.Min(at, _end - Shortest), _end);
        if (_drag == 2) SetRange(_start, Math.Max(at, _start + Shortest));
        // Al mover un borde se ve el cuadro donde va a cortar.
        double show = _drag == 1 ? _start : _drag == 2 ? Math.Max(_start, _end - 0.04) : Math.Clamp(at, _start, _end);
        Playhead = show;
        Seeked?.Invoke(this, show);
    }
}
