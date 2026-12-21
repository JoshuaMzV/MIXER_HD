using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Audio_HD.Controls;

public partial class QuickActionButton : UserControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(QuickActionButton), new PropertyMetadata("Acción"));
    public static readonly DependencyProperty IsAccentProperty =
        DependencyProperty.Register(nameof(IsAccent), typeof(bool), typeof(QuickActionButton), new PropertyMetadata(false));
    public static readonly DependencyProperty ActionCommandProperty =
        DependencyProperty.Register(nameof(ActionCommand), typeof(ICommand), typeof(QuickActionButton), new PropertyMetadata(null));
    public static readonly DependencyProperty ActionParameterProperty =
        DependencyProperty.Register(nameof(ActionParameter), typeof(object), typeof(QuickActionButton), new PropertyMetadata(null));

    public QuickActionButton() => InitializeComponent();

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public bool IsAccent { get => (bool)GetValue(IsAccentProperty); set => SetValue(IsAccentProperty, value); }
    public ICommand? ActionCommand { get => (ICommand?)GetValue(ActionCommandProperty); set => SetValue(ActionCommandProperty, value); }
    public object? ActionParameter { get => GetValue(ActionParameterProperty); set => SetValue(ActionParameterProperty, value); }
}
