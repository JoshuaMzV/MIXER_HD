using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Audio_HD.ViewModels;

namespace Audio_HD.Views;

public partial class HomeView : UserControl
{
    public event EventHandler<string>? NavigationRequested;

    public HomeView() => InitializeComponent();

    private void OnQuickPresetClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is HomeViewModel vm && sender is Button { Tag: string preset })
        {
            _ = vm.SelectPresetAsync(preset);
        }
    }

    private void OnFootstepsCommit(object sender, MouseButtonEventArgs e) => CommitFootsteps();
    private void OnFootstepsKeyCommit(object sender, KeyEventArgs e) => CommitFootsteps();
    private void CommitFootsteps()
    {
        if (DataContext is HomeViewModel vm)
            _ = vm.CommitFootstepsAsync((float)HomeFootstepsSlider.Value);
    }

    private void OnTrimCommit(object sender, MouseButtonEventArgs e) => CommitTrim();
    private void OnTrimKeyCommit(object sender, KeyEventArgs e) => CommitTrim();
    private void CommitTrim()
    {
        if (DataContext is HomeViewModel vm)
            _ = vm.CommitVolumeTrimAsync((float)HomeTrimSlider.Value);
    }

    private void OnNavigateShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            NavigationRequested?.Invoke(this, tag);
        }
    }
}
