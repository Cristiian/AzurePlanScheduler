using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core;
using Scaler.Core.Settings;
using Scaler.Wpf.Services;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class MainViewModelTests
{
    private sealed class Page(string title) : PageViewModel(title)
    {
        public int Shown { get; private set; }

        public override Task ShownAsync()
        {
            Shown++;
            return Task.CompletedTask;
        }
    }

    private static AppSettings Answered(ThemePreference theme = ThemePreference.System) =>
        new() { Theme = theme, SignIn = new SignInSettings { SetupDone = true } };

    private static (MainViewModel Model, App App, FakeThemes Themes, Page One, Page Two) Create(
        AppSettings? settings = null,
        string? warning = null)
    {
        var app = new App(new SettingsLoadResult(settings ?? Answered(), warning));
        var themes = new FakeThemes();
        var one = new Page("One");
        var two = new Page("Two");
        var model = new MainViewModel(
            [one, two], app.SignIn, app.Navigator, app.Settings, themes, NullLogger<MainViewModel>.Instance);
        return (model, app, themes, one, two);
    }

    [Fact]
    public void Starts_on_the_first_page_with_the_saved_theme()
    {
        var (model, app, themes, one, _) = Create(Answered(ThemePreference.Dark));

        Assert.Same(one, model.CurrentPage);
        Assert.False(model.CanGoBack);
        Assert.Equal([ThemePreference.Dark], themes.Applied);
        Assert.Null(model.Warning);
        Assert.Equal(0, app.Store.Saves);
    }

    [Fact]
    public void First_start_shows_the_sign_in_screen_until_it_is_answered()
    {
        var (model, app, _, one, _) = Create(new AppSettings());

        Assert.Same(app.SignIn, model.CurrentPage);
        Assert.True(model.CanGoBack);

        app.SignIn.SkipCommand.Execute(null);

        Assert.True(app.Settings.Current.SignIn.SetupDone);
        Assert.Same(one, model.CurrentPage);
        Assert.Equal(SignInMethod.AzureCli, app.Settings.Current.SignIn.Method);
    }

    [Fact]
    public void An_opened_screen_goes_back_to_the_page_it_came_from()
    {
        var (model, app, _, _, two) = Create();
        model.SelectedPage = two;
        var detail = new Page("Detail");

        app.Navigator.Open(detail);

        Assert.Same(detail, model.CurrentPage);
        Assert.Same(two, model.SelectedPage);
        Assert.True(model.CanGoBack);
        Assert.Equal(1, detail.Shown);

        model.GoBackCommand.Execute(null);

        Assert.Same(two, model.CurrentPage);
        Assert.False(model.CanGoBack);
    }

    [Fact]
    public void The_highlighted_entry_can_be_shown_again()
    {
        var (model, app, _, one, _) = Create();
        app.Navigator.Open(new Page("Detail"));

        model.GoTo(one);

        Assert.Same(one, model.CurrentPage);
    }

    [Fact]
    public void Changing_the_theme_applies_and_saves_it()
    {
        var (model, app, themes, _, _) = Create();

        model.Theme = ThemePreference.Light;

        Assert.Equal(ThemePreference.Light, themes.Applied[^1]);
        Assert.Equal(ThemePreference.Light, app.Settings.Current.Theme);
        Assert.Equal(1, app.Store.Saves);
    }

    [Fact]
    public void A_failed_save_warns_the_user()
    {
        var (model, app, _, _, _) = Create();
        app.Store.FailSave = true;

        model.Theme = ThemePreference.Dark;

        Assert.NotNull(model.Warning);
    }

    [Fact]
    public void A_load_warning_is_shown()
    {
        var (model, _, _, _, _) = Create(warning: "damaged");

        Assert.Equal("damaged", model.Warning);
    }

    [Fact]
    public void The_menu_lists_the_screens_in_order()
    {
        using var folder = new TemporaryFolder();
        using var services = Composition.Build(new AppPaths(folder.Path));

        var titles = services.GetServices<PageViewModel>().Select(p => p.Title);

        Assert.Equal(["Resources", "Schedules", "Alerts", "Usage and limits", "Accounts"], titles);
    }
}
