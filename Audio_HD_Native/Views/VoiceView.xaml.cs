using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Audio_HD.ViewModels;

namespace Audio_HD.Views;

public partial class VoiceView : UserControl
{
    public event EventHandler<string>? NavigationRequested;

    public VoiceView() => InitializeComponent();

    private void OnEqToggleClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is VoiceViewModel vm)
        {
            _ = vm.SetEqEnabledAsync(VoiceEqToggle.IsChecked == true);
        }
    }

    private void OnEqCommit(object sender, MouseButtonEventArgs e) => CommitEq();
    private void OnEqKeyCommit(object sender, KeyEventArgs e) => CommitEq();
    private void CommitEq()
    {
        if (DataContext is VoiceViewModel vm)
        {
            _ = vm.SetHighPassHzAsync((float)VoiceHpfSlider.Value);
            _ = vm.SetBodyDbAsync((float)VoiceBodySlider.Value);
            _ = vm.SetPresenceDbAsync((float)VoicePresenceSlider.Value);
        }
    }

    private void OnGateCommit(object sender, MouseButtonEventArgs e) => CommitGate();
    private void OnGateKeyCommit(object sender, KeyEventArgs e) => CommitGate();
    private void CommitGate()
    {
        if (DataContext is VoiceViewModel vm)
        {
            _ = vm.SetGateThresholdDbAsync((float)VoiceGateSlider.Value);
        }
    }

    private void OnNavigateShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            NavigationRequested?.Invoke(this, tag);
        }
    }
}
