using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Scaler.Core.Settings;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <summary>The main window: side menu, the screen shown and the theme.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly SignInViewModel _signIn;
    private readonly ISettingsService _settings;
    private readonly IThemeService _themes;
    private readonly ILogger<MainViewModel> _log;
    private bool _highlighting;

    /// <summary>The highlighted menu entry: the screen shown, or the one it was opened from.</summary>
    [ObservableProperty]
    private PageViewModel _selectedPage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    private PageViewModel _currentPage;

    [ObservableProperty]
    private ThemePreference _theme;

    /// <summary>Shown above the page when something needs the user's attention.</summary>
    [ObservableProperty]
    private string? _warning;

    public MainViewModel(
        IEnumerable<PageViewModel> pages,
        SignInViewModel signIn,
        INavigator navigator,
        ISettingsService settings,
        IThemeService themes,
        ILogger<MainViewModel> log)
    {
        _signIn = signIn;
        _settings = settings;
        _themes = themes;
        _log = log;

        Pages = [.. pages];
        _selectedPage = Pages[0];
        _currentPage = Pages[0];

        _theme = settings.Current.Theme;
        _warning = settings.LoadWarning;
        if (settings.LoadWarning is not null)
        {
            log.LogWarning("{Warning}", settings.LoadWarning);
        }

        themes.Apply(_theme);

        navigator.PageRequested += (_, page) => Show(page);
        navigator.SignInRequested += (_, _) => ShowSignIn();
        navigator.BackRequested += (_, _) => GoBack();

        if (!settings.Current.SignIn.SetupDone)
        {
            ShowSignIn();
        }
    }

    public IReadOnlyList<PageViewModel> Pages { get; }

    public IReadOnlyList<ThemePreference> Themes { get; } = Enum.GetValues<ThemePreference>();

    /// <summary>True on a screen opened from another one.</summary>
    public bool CanGoBack => !Pages.Contains(CurrentPage);

    /// <summary>Shows a menu entry, also when it is already highlighted.</summary>
    public void GoTo(PageViewModel page)
    {
        Highlight(page);
        Show(page);
    }

    [RelayCommand]
    private void GoBack() => Show(SelectedPage);

    private void ShowSignIn()
    {
        var accounts = Pages.OfType<AccountsViewModel>().FirstOrDefault();
        if (accounts is not null)
        {
            Highlight(accounts);
        }

        Show(_signIn);
    }

    partial void OnSelectedPageChanged(PageViewModel value)
    {
        // The menu clears the selection while its items are being created.
        if (!_highlighting && value is not null)
        {
            Show(value);
        }
    }

    private void Highlight(PageViewModel page)
    {
        _highlighting = true;
        SelectedPage = page;
        _highlighting = false;
    }

    private void Show(PageViewModel page)
    {
        CurrentPage = page;
        _ = LoadAsync(page);
    }

    private async Task LoadAsync(PageViewModel page)
    {
        try
        {
            await page.ShownAsync();
        }
        catch (Exception error)
        {
            _log.LogError(error, "The screen {Page} could not be loaded", page.GetType().Name);
            Warning = $"The screen {page.Title} could not be loaded. The log has the details.";
        }
    }

    partial void OnThemeChanged(ThemePreference value)
    {
        _themes.Apply(value);
        try
        {
            _settings.Update(s => s.Theme = value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.LogError(error, "Settings not saved");
            Warning = "The theme changed, but it could not be saved.";
        }
    }
}
