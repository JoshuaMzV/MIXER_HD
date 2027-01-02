using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Audio_HD.Views;

/// <summary>Pieza del panel de Rutas: nombre, nota y un conector redondo en cada lado que recibe cable.</summary>
internal sealed class RoutePlug : Grid
{
    private readonly TextBlock _name = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _note = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), Visibility = Visibility.Collapsed };
    private readonly StackPanel _content = new();
    private readonly Ellipse? _left, _right;

    public RoutePlug(string key, Style body, bool left, bool right)
    {
        Key = key;
        Margin = new Thickness(0, 0, 0, 14);
        _content.Children.Add(_name);
        _content.Children.Add(_note);
        Body = new Button { Style = body, Content = _content, MinHeight = 62, Padding = new Thickness(left ? 18 : 14, 7, right ? 18 : 14, 7) };
        Children.Add(Body);
        if (left) Children.Add(_left = Jack(HorizontalAlignment.Left));
        if (right) Children.Add(_right = Jack(HorizontalAlignment.Right));
        SetColor(null);
    }

    public string Key { get; }
    public Button Body { get; }
    public ToggleButton? Switch { get; private set; }

    public string Title { get => _name.Text; set { if (_name.Text != value) { _name.Text = value; AutomationProperties.SetName(Body, value); } } }

    public string Note
    {
        get => _note.Text;
        set { if (_note.Text != value) { _note.Text = value; _note.Visibility = value == "" ? Visibility.Collapsed : Visibility.Visible; } }
    }

    private static Ellipse Jack(HorizontalAlignment side)
    {
        var jack = new Ellipse
        {
            Width = 18, Height = 18, StrokeThickness = 4, HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Center,
            Margin = side == HorizontalAlignment.Left ? new Thickness(-9, 0, 0, 0) : new Thickness(0, 0, -9, 0), IsHitTestVisible = false
        };
        jack.SetResourceReference(Shape.FillProperty, "BgDark");
        jack.SetResourceReference(Shape.StrokeProperty, "TextDim");
        return jack;
    }

    /// <summary>Con color el canal está encendido; sin color, es una superficie más.</summary>
    public void SetColor(string? brush, bool problem = false)
    {
        Body.SetResourceReference(Control.BackgroundProperty, brush ?? "BgCard");
        _name.SetResourceReference(TextBlock.ForegroundProperty, brush != null ? "OnChannel" : "TextDark");
        _note.SetResourceReference(TextBlock.ForegroundProperty, problem ? "StatusWarn" : brush != null ? "OnChannel" : "TextMuted");
    }

    public void SetJacks(string? brush)
    {
        foreach (var jack in new[] { _left, _right }) jack?.SetResourceReference(Shape.StrokeProperty, brush ?? "TextDim");
    }

    public bool Selected { set => Body.SetResourceReference(Control.BorderBrushProperty, value ? "TextDark" : "BgMain"); }

    /// <summary>Añade un interruptor a la derecha; va fuera del botón para que cada uno reciba su clic.</summary>
    public void AddSwitch(Style style, string name, RoutedEventHandler click)
    {
        Switch = new ToggleButton { Style = style, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
        AutomationProperties.SetName(Switch, name);
        Switch.Click += click;
        Children.Add(Switch);
        Body.Padding = new Thickness(18, 7, 76, 7);
    }

    /// <summary>Lista de dispositivos dentro de la pieza.</summary>
    public ComboBox AddDevices(string name, SelectionChangedEventHandler changed)
    {
        var box = new ComboBox { FontSize = 13, DisplayMemberPath = "Name", Margin = new Thickness(_left != null ? 18 : 16, 0, 18, 11), VerticalAlignment = VerticalAlignment.Bottom };
        AutomationProperties.SetName(box, name);
        box.SelectionChanged += changed;
        Children.Add(box);
        Body.MinHeight = 104;
        Body.Padding = new Thickness(_left != null ? 18 : 14, 9, 18, 45);
        Body.Cursor = System.Windows.Input.Cursors.Arrow;
        return box;
    }

    public Point LeftJack(Visual board) => TransformToAncestor(board).Transform(new Point(0, Body.ActualHeight / 2));
    public Point RightJack(Visual board) => TransformToAncestor(board).Transform(new Point(ActualWidth, Body.ActualHeight / 2));
}
