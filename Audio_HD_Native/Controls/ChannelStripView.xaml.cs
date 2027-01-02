using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Audio_HD.Controls;

public partial class ChannelStripView : UserControl
{
    public static readonly DependencyProperty ChannelNameProperty =
        DependencyProperty.Register(nameof(ChannelName), typeof(string), typeof(ChannelStripView), new PropertyMetadata("CANAL"));

    public static readonly DependencyProperty SourceTagProperty =
        DependencyProperty.Register(nameof(SourceTag), typeof(string), typeof(ChannelStripView), new PropertyMetadata("—"));

    public static readonly DependencyProperty DbTextProperty =
        DependencyProperty.Register(nameof(DbText), typeof(string), typeof(ChannelStripView), new PropertyMetadata("—"));

    public static readonly DependencyProperty IsSelectedProperty =
        DependencyProperty.Register(nameof(IsSelected), typeof(bool), typeof(ChannelStripView), new PropertyMetadata(false));

    public static readonly DependencyProperty SelectCommandProperty =
        DependencyProperty.Register(nameof(SelectCommand), typeof(ICommand), typeof(ChannelStripView), new PropertyMetadata(null));

    public static readonly DependencyProperty IsMutedProperty =
        DependencyProperty.Register(nameof(IsMuted), typeof(bool), typeof(ChannelStripView), new PropertyMetadata(false));

    public event EventHandler<bool>? MuteToggled;

    public ChannelStripView()
    {
        InitializeComponent();
    }

    public string ChannelName { get => (string)GetValue(ChannelNameProperty); set => SetValue(ChannelNameProperty, value); }
    public string SourceTag { get => (string)GetValue(SourceTagProperty); set => SetValue(SourceTagProperty, value); }
    public string DbText { get => (string)GetValue(DbTextProperty); set => SetValue(DbTextProperty, value); }
    public bool IsSelected { get => (bool)GetValue(IsSelectedProperty); set => SetValue(IsSelectedProperty, value); }
    public ICommand? SelectCommand { get => (ICommand?)GetValue(SelectCommandProperty); set => SetValue(SelectCommandProperty, value); }
    public bool IsMuted { get => (bool)GetValue(IsMutedProperty); set => SetValue(IsMutedProperty, value); }

    private void OnStripMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (SelectCommand?.CanExecute(null) == true)
            SelectCommand.Execute(null);
    }

    /// <summary>Color del canal: tiñe la etiqueta, el medidor, la curva y el fader.</summary>
    public Brush Channel { set => Resources["ChannelBrush"] = value; }
    public double MeterValue { get => Meter.Value; set => Meter.Value = value; }
    /// <summary>Los canales de Windows van en porcentaje; los del motor, en dB.</summary>
    public bool Percent { get => Scale.Percent; set => Scale.Percent = value; }
    public string Note { get => Mini.Note; set => Mini.Note = value; }
    public void ShowCurve(System.Collections.Generic.IEnumerable<EqBand>? bands, bool enabled) => Mini.Show(bands, enabled);

    private bool _setting;

    /// <summary>Posición a la que vuelve el doble clic.</summary>
    public double NeutralPosition { get; set; } = 75;

    /// <summary>Posición del fader (0-100). Al fijarla desde el código no avisa ni interrumpe un arrastre.</summary>
    public double Position
    {
        get => FaderSlider.Value;
        set
        {
            if (FaderSlider.IsMouseCaptureWithin || Math.Abs(FaderSlider.Value - value) < 0.05) return;
            _setting = true;
            FaderSlider.Value = value;
            _setting = false;
        }
    }

    public event EventHandler<double>? PositionEdited;

    private void OnFaderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_setting) PositionEdited?.Invoke(this, e.NewValue);
    }

    private void OnFaderReset(object sender, MouseButtonEventArgs e) => FaderSlider.Value = NeutralPosition;

    private void OnFaderWheel(object sender, MouseWheelEventArgs e)
    {
        FaderSlider.Value += e.Delta > 0 ? 2 : -2;
        e.Handled = true;
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
            MuteToggled?.Invoke(this, tb.IsChecked == true);
    }
}
