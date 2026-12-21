using System;
using System.Windows;
using System.Windows.Controls;

namespace Audio_HD.Views;

public partial class MixerView : UserControl
{
    public event EventHandler<string>? NavigationRequested;

    public MixerView() => InitializeComponent();

    private void OnNavigateShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            NavigationRequested?.Invoke(this, tag);
        }
    }
}
