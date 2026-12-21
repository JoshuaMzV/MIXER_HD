using System.Windows;
using System.Windows.Controls;

namespace Audio_HD.Views.Shell;

public partial class AppShellView : UserControl
{
    public static readonly DependencyProperty InnerContentProperty =
        DependencyProperty.Register(nameof(InnerContent), typeof(object), typeof(AppShellView), new PropertyMetadata(null));

    public AppShellView() => InitializeComponent();

    public object? InnerContent
    {
        get => GetValue(InnerContentProperty);
        set => SetValue(InnerContentProperty, value);
    }
}
