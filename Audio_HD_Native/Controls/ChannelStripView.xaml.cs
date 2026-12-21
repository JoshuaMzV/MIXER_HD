using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Audio_HD.Controls;

public partial class ChannelStripView : UserControl
{
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.Register(nameof(Icon), typeof(string), typeof(ChannelStripView), new PropertyMetadata("🔊"));

    public static readonly DependencyProperty ChannelNameProperty =
        DependencyProperty.Register(nameof(ChannelName), typeof(string), typeof(ChannelStripView), new PropertyMetadata("CANAL"));

    public static readonly DependencyProperty SourceTagProperty =
        DependencyProperty.Register(nameof(SourceTag), typeof(string), typeof(ChannelStripView), new PropertyMetadata("—"));

    public static readonly DependencyProperty SourceBrushProperty =
        DependencyProperty.Register(nameof(SourceBrush), typeof(Brush), typeof(ChannelStripView), new PropertyMetadata(Brushes.Gray));

    public static readonly DependencyProperty MeterValueProperty =
        DependencyProperty.Register(nameof(MeterValue), typeof(double), typeof(ChannelStripView), new PropertyMetadata(0.0));

    public static readonly DependencyProperty TrimDbProperty =
        DependencyProperty.Register(nameof(TrimDb), typeof(double), typeof(ChannelStripView), new PropertyMetadata(0.0));

    public static readonly DependencyProperty DbTextProperty =
        DependencyProperty.Register(nameof(DbText), typeof(string), typeof(ChannelStripView), new PropertyMetadata("—"));

    public static readonly DependencyProperty OutputLabelProperty =
        DependencyProperty.Register(nameof(OutputLabel), typeof(string), typeof(ChannelStripView), new PropertyMetadata("—"));

    public static readonly DependencyProperty IsSelectedProperty =
        DependencyProperty.Register(nameof(IsSelected), typeof(bool), typeof(ChannelStripView), new PropertyMetadata(false));

    public static readonly DependencyProperty IsComingSoonProperty =
        DependencyProperty.Register(nameof(IsComingSoon), typeof(bool), typeof(ChannelStripView), new PropertyMetadata(false));

    public static readonly DependencyProperty SelectCommandProperty =
        DependencyProperty.Register(nameof(SelectCommand), typeof(ICommand), typeof(ChannelStripView), new PropertyMetadata(null));

    public event EventHandler<double>? TrimCommitted;

    public ChannelStripView()
    {
        InitializeComponent();
    }

    public string Icon { get => (string)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string ChannelName { get => (string)GetValue(ChannelNameProperty); set => SetValue(ChannelNameProperty, value); }
    public string SourceTag { get => (string)GetValue(SourceTagProperty); set => SetValue(SourceTagProperty, value); }
    public Brush SourceBrush { get => (Brush)GetValue(SourceBrushProperty); set => SetValue(SourceBrushProperty, value); }
    public double MeterValue { get => (double)GetValue(MeterValueProperty); set => SetValue(MeterValueProperty, value); }
    public double TrimDb { get => (double)GetValue(TrimDbProperty); set => SetValue(TrimDbProperty, value); }
    public string DbText { get => (string)GetValue(DbTextProperty); set => SetValue(DbTextProperty, value); }
    public string OutputLabel { get => (string)GetValue(OutputLabelProperty); set => SetValue(OutputLabelProperty, value); }
    public bool IsSelected { get => (bool)GetValue(IsSelectedProperty); set => SetValue(IsSelectedProperty, value); }
    public bool IsComingSoon { get => (bool)GetValue(IsComingSoonProperty); set => SetValue(IsComingSoonProperty, value); }
    public ICommand? SelectCommand { get => (ICommand?)GetValue(SelectCommandProperty); set => SetValue(SelectCommandProperty, value); }
    public bool IsOperational => !IsComingSoon;

    private void OnStripMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsOperational && SelectCommand?.CanExecute(null) == true)
            SelectCommand.Execute(null);
    }

    private void OnFaderCommit(object sender, MouseButtonEventArgs e) => TrimCommitted?.Invoke(this, TrimDb);
    private void OnFaderKeyCommit(object sender, KeyEventArgs e) => TrimCommitted?.Invoke(this, TrimDb);
}
