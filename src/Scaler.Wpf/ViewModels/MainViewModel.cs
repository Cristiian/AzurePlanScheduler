using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Scaler.Core.Settings;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <summary>The main window: side menu, current page and theme.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly ISettingsStore _store;
    private readonly IThemeService _themes;
    private readonly ILogger<MainViewModel> _log;
    private readonly AppSettings _settings;

    [ObservableProperty]
    private PageViewModel _selectedPage;

    [ObservableProperty]
    private ThemePreference _theme;

    /// <summary>Shown above the page when something needs the user's attention.</summary>
    [ObservableProperty]
    private string? _warning;

    public MainViewModel(
        IEnumerable<PageViewModel> pages,
        ISettingsStore store,
        IThemeService themes,
        ILogger<MainViewModel> log)
    {
        _store = store;
        _themes = themes;
        _log = log;

        Pages = [.. pages];
        _selectedPage = Pages[0];

        var loaded = store.Load();
        _settings = loaded.Settings;
        _theme = _settings.Theme;
        _warning = loaded.Warning;
        if (loaded.Warning is not null)
        {
            log.LogWarning("{Warning}", loaded.Warning);
        }

        themes.Apply(_theme);
    }

    public IReadOnlyList<PageViewModel> Pages { get; }

    public IReadOnlyList<ThemePreference> Themes { get; } = Enum.GetValues<ThemePreference>();

    partial void OnThemeChanged(ThemePreference value)
    {
        _themes.Apply(value);
        _settings.Theme = value;
        try
        {
            _store.Save(_settings);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.LogError(error, "Settings not saved");
            Warning = "The theme changed, but it could not be saved.";
        }
    }
}
