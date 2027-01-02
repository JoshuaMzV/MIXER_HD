using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Audio_HD.Controls;

/// <summary>Control atado a un parámetro del motor: Param = "game:footsteps", State = clave de get_state.</summary>
public interface IEngineParam
{
    string Param { get; }
    string State { get; }
}

/// <summary>Barra que avisa mientras se mueve y no salta si llega un estado viejo.</summary>
public sealed class ParamSlider : UserControl, IEngineParam
{
    private readonly TextBlock _title = new() { FontSize = 13, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _value = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _hint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly Slider _slider = new() { Maximum = 100, IsMoveToPointEnabled = true, Margin = new Thickness(0, 2, 0, 0) };
    private bool _setting;
    private double _default = double.NaN;

    public ParamSlider()
    {
        _title.SetResourceReference(TextBlock.ForegroundProperty, "TextDark");
        _value.SetResourceReference(TextBlock.ForegroundProperty, "AccentOrange");
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        var head = new Grid();
        head.Children.Add(_title);
        head.Children.Add(_value);
        var panel = new StackPanel();
        panel.Children.Add(head);
        panel.Children.Add(_hint);
        panel.Children.Add(_slider);
        Content = panel;
        Margin = new Thickness(0, 0, 24, 12);
        _slider.ValueChanged += (_, e) =>
        {
            ShowValue();
            if (!_setting) Edited?.Invoke(this, e.NewValue);
        };
        _slider.MouseDoubleClick += (_, _) => { if (!double.IsNaN(_default)) _slider.Value = _default; };
    }

    public event EventHandler<double>? Edited;
    public string Param { get; set; } = "";
    public string State { get; set; } = "";
    /// <summary>Formato .NET; con "ratio" y "db" se muestran unidades de audio.</summary>
    public string Format { get; set; } = "0";
    public string Title { get => _title.Text; set => _title.Text = value; }
    public string Hint
    {
        get => _hint.Text;
        set { _hint.Text = value; _hint.Visibility = value.Length > 0 ? Visibility.Visible : Visibility.Collapsed; }
    }
    public double Minimum { get => _slider.Minimum; set { _setting = true; _slider.Minimum = value; _setting = false; } }
    public double Maximum { get => _slider.Maximum; set { _setting = true; _slider.Maximum = value; _setting = false; } }
    public double Default { get => _default; set { _default = value; Value = value; } }
    public double Value
    {
        get => _slider.Value;
        set
        {
            if (_slider.IsMouseCaptureWithin) return;
            _setting = true;
            _slider.Value = value;
            _setting = false;
            ShowValue();
        }
    }

    /// <summary>Cambia el valor como si lo moviera la persona.</summary>
    public void Edit(double value) => _slider.Value = value;

    private void ShowValue() => _value.Text = _slider.Value.ToString(Format, CultureInfo.CurrentCulture);
}

public sealed class ParamToggle : CheckBox, IEngineParam
{
    public ParamToggle()
    {
        SetResourceReference(StyleProperty, typeof(CheckBox));
        SetResourceReference(ForegroundProperty, "TextDark");
        Margin = new Thickness(0, 0, 0, 10);
    }
    public string Param { get; set; } = "";
    public string State { get; set; } = "";
}
