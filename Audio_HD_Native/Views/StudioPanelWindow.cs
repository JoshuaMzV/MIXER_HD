using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Shell;

namespace Audio_HD.Views;

/// <summary>Ventana suelta con un panel de Studio, para dejarlo en otro monitor. Se mueve desde la cabecera del panel.</summary>
public sealed class StudioPanelWindow : Window
{
    private readonly FrameworkElement _head;

    public StudioPanelWindow(FrameworkElement panel, FrameworkElement head, string title, Rect place)
    {
        _head = head;
        Title = title;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        ShowActivated = false;
        (Left, Top, Width, Height) = (place.X, place.Y, place.Width, place.Height);
        (MinWidth, MinHeight) = (260, 180);
        SetResourceReference(BackgroundProperty, "BgCard");
        SetResourceReference(ForegroundProperty, "TextDark");
        SetResourceReference(FontFamilyProperty, "UiFontFamily");
        FontSize = 14;
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0, 0, 0, 1), CornerRadius = new CornerRadius(0) });
        Content = panel;
        head.MouseLeftButtonDown += OnHeadDown;
        Closed += (_, _) => head.MouseLeftButtonDown -= OnHeadDown;
    }

    /// <summary>Solo el monitor de salida: ocupa toda la pantalla, sin cabecera.</summary>
    public bool CanFill { get; init; }

    private void OnHeadDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && CanFill) Fill(true);
        else if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        e.Handled = true;
    }

    public void Fill(bool on)
    {
        _head.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        WindowState = on ? WindowState.Maximized : WindowState.Normal;
    }

    protected override void OnMouseDoubleClick(MouseButtonEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (CanFill && !e.Handled) Fill(WindowState != WindowState.Maximized);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && WindowState == WindowState.Maximized) Fill(false);
    }
}
