using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Audio_HD.ViewModels;

namespace Audio_HD.Views;

public partial class GamingView : UserControl
{
    public event EventHandler<string>? NavigationRequested;

    public GamingView() => InitializeComponent();

    private void OnFootstepsCommit(object sender, MouseButtonEventArgs e) => CommitFootsteps();
    private void OnFootstepsKeyCommit(object sender, KeyEventArgs e) => CommitFootsteps();
    private void CommitFootsteps()
    {
        if (DataContext is GamingViewModel vm)
            _ = vm.CommitFootstepsAsync((float)GamingFootstepsSlider.Value);
    }

    private void OnNavigateShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            NavigationRequested?.Invoke(this, tag);
        }
    }
}
