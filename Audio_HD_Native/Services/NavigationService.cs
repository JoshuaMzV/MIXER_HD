using System;
using Audio_HD.ViewModels;

namespace Audio_HD.Services;

public enum ShellSection
{
    Dashboard,
    Mixer,
    Clips,
    Studio,
    Routes,
    Settings
}

public interface INavigationService
{
    ShellSection CurrentSection { get; }
    event EventHandler<ShellSection>? SectionChanged;
    void NavigateTo(ShellSection section);
}

public sealed class NavigationService : INavigationService
{
    private ShellSection _currentSection = ShellSection.Dashboard;

    public ShellSection CurrentSection => _currentSection;
    public event EventHandler<ShellSection>? SectionChanged;

    public void NavigateTo(ShellSection section)
    {
        if (_currentSection == section) return;
        _currentSection = section;
        SectionChanged?.Invoke(this, section);
    }
}
