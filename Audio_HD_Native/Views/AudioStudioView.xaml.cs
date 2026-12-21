using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Audio_HD.ViewModels;

namespace Audio_HD.Views;

public partial class AudioStudioView : UserControl
{
    public event EventHandler<string>? NavigationRequested;

    public AudioStudioView() => InitializeComponent();

    private void OnNavigateClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
            NavigationRequested?.Invoke(this, tag);
    }

    private async void OnQuickPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string preset } && DataContext is AudioStudioViewModel vm)
            await vm.Home.SelectPresetAsync(preset);
    }

    private void OnQuickTrimCommit(object sender, MouseButtonEventArgs e) => CommitQuickTrim();
    private void OnQuickTrimKeyCommit(object sender, KeyEventArgs e) => CommitQuickTrim();
    private void CommitQuickTrim()
    {
        if (DataContext is AudioStudioViewModel vm)
            _ = vm.Home.CommitVolumeTrimAsync((float)QuickTrimSlider.Value);
    }
}
