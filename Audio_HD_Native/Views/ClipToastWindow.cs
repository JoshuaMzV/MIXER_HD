using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Audio_HD.Views;

/// <summary>
/// Aviso flotante grande y limpio (3 s) al guardar un clip con el atajo.
/// Nunca roba el foco y no aparece en las grabaciones (WDA_EXCLUDEFROMCAPTURE).
/// </summary>
public sealed class ClipToastWindow : Window
{
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr window, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

    private static ClipToastWindow? _current;

    public static void ShowClipSaved(string subtitle = "Guardado en tus clips")
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            _current?.Close();
            var w = new ClipToastWindow(subtitle);
            _current = w;
            w.Show();
        });
    }

    private ClipToastWindow(string subtitle)
    {
        Width = 360;
        Height = 84;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;

        var accent = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x1A));
        var cardBg = new SolidColorBrush(Color.FromArgb(0xF0, 0x1A, 0x1C, 0x20));
        var border = new SolidColorBrush(Color.FromRgb(0x2E, 0x31, 0x38));

        var dot = new Ellipse { Width = 14, Height = 14, Fill = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        var title = new TextBlock { Text = "✓ Clip sacado", FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
        var sub = new TextBlock { Text = subtitle, FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0xA0, 0xA4, 0xAB)), Margin = new Thickness(0, 2, 0, 0) };
        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, sub } };
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        row.Children.Add(textCol);

        var grid = new Grid();
        grid.Children.Add(new Border { Width = 5, Background = accent, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(10, 0, 0, 10) });
        grid.Children.Add(new Border { Padding = new Thickness(22, 12, 20, 12), Child = row });

        Content = new Border
        {
            Background = cardBg,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = grid
        };

        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - Width) / 2.0;
        Top = work.Top + 32;
        Opacity = 0;

        Loaded += (_, _) =>
        {
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220));
            BeginAnimation(OpacityProperty, fadeIn);
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(350));
                fadeOut.Completed += (_, _) => { if (_current == this) _current = null; Close(); };
                BeginAnimation(OpacityProperty, fadeOut);
            };
            t.Start();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var h = new WindowInteropHelper(this).Handle;
        // WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT (click-through)
        SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x80 | 0x08 | 0x08000000 | 0x20);
        SetWindowDisplayAffinity(h, 0x11);
        SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x13);
    }
}
