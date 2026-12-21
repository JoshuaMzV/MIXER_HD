using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Audio_HD.ViewModels;

namespace Audio_HD.Views;

public partial class AudioStudioView : UserControl
{
    public event EventHandler<string>? NavigationRequested;
    private bool _gameAbHeld;
    private Window? _hookedWindow;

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

    private void OnGameStripTrimCommitted(object sender, double db)
    {
        if (DataContext is AudioStudioViewModel vm)
            _ = vm.Home.CommitVolumeTrimAsync((float)db);
    }

    private void OnMicStripTrimCommitted(object sender, double db)
    {
        if (DataContext is AudioStudioViewModel vm)
            _ = vm.CommitMicTrimAsync((float)db);
    }

    private void OnGameParamCommit(object sender, MouseButtonEventArgs e) => CommitGameParam(sender);
    private void OnGameParamKeyCommit(object sender, KeyEventArgs e) => CommitGameParam(sender);
    private void CommitGameParam(object sender)
    {
        if (sender is Controls.LabeledSlider { Tag: string param } s && DataContext is AudioStudioViewModel vm)
        {
            float v = (float)s.Value;
            _ = param switch
            {
                "footsteps" => vm.Gaming.CommitFootstepsAsync(v),
                "clarity" => vm.Gaming.CommitClarityAsync(v),
                "bass" => vm.Gaming.CommitBassAsync(v),
                "gunshots" => vm.Gaming.CommitGunshotsAsync(v),
                "jumpscare" => vm.Gaming.CommitJumpscareAsync(v),
                _ => System.Threading.Tasks.Task.FromResult(false)
            };
        }
    }

    private void OnMicGateCommit(object sender, MouseButtonEventArgs e) => CommitMicGate();
    private void OnMicGateKeyCommit(object sender, KeyEventArgs e) => CommitMicGate();
    private void CommitMicGate()
    {
        if (DataContext is AudioStudioViewModel vm)
            _ = vm.Voice.SetGateThresholdDbAsync(vm.Voice.PendingThresholdDb);
    }

    private void OnMicEqToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && DataContext is AudioStudioViewModel vm)
            _ = vm.Voice.SetEqEnabledAsync(cb.IsChecked == true);
    }

    private void OnMicEqCommit(object sender, MouseButtonEventArgs e) => CommitMicEq();
    private void OnMicEqKeyCommit(object sender, KeyEventArgs e) => CommitMicEq();
    private void CommitMicEq()
    {
        if (DataContext is not AudioStudioViewModel vm) return;
        _ = vm.Voice.SetHighPassHzAsync(vm.Voice.PendingHighPassHz);
        _ = vm.Voice.SetBodyDbAsync(vm.Voice.PendingBodyDb);
        _ = vm.Voice.SetPresenceDbAsync(vm.Voice.PendingPresenceDb);
    }

    private void OnGameAbDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not AudioStudioViewModel vm) return;
        _gameAbHeld = true;
        BtnGameAB.Content = "Escuchando original";
        BtnGameAB.CaptureMouse();
        if (_hookedWindow == null)
        {
            _hookedWindow = Window.GetWindow(this);
            if (_hookedWindow != null) _hookedWindow.Deactivated += (_, _) => RestoreGameAb();
        }
        _ = vm.Gaming.ApplyBypassAsync(true);
    }

    private void OnGameAbUp(object sender, MouseButtonEventArgs e) => RestoreGameAb();
    private void OnGameAbLost(object sender, RoutedEventArgs e) => RestoreGameAb();

    private void RestoreGameAb()
    {
        if (!_gameAbHeld) return;
        _gameAbHeld = false;
        BtnGameAB.ReleaseMouseCapture();
        BtnGameAB.Content = "A/B";
        if (DataContext is AudioStudioViewModel vm)
            _ = vm.Gaming.ApplyBypassAsync(false);
    }
}
