using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core;
using Scaler.Core.Settings;
using Scaler.Wpf.Services;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class MainViewModelTests
{
    private sealed class FakeStore(SettingsLoadResult result) : ISettingsStore
    {
        public List<ThemePreference> Saved { get; } = [];

        public bool FailSave { get; init; }

        public SettingsLoadResult Load() => result;

        public void Save(AppSettings settings)
        {
            if (FailSave)
            {
                throw new IOException("disk full");
            }

            Saved.Add(settings.Theme);
        }
    }

    private sealed class FakeThemes : IThemeService
    {
        public List<ThemePreference> Applied { get; } = [];

        public void Apply(ThemePreference preference) => Applied.Add(preference);

        public void Track(Window window)
        {
        }
    }

    private static MainViewModel Create(FakeStore store, FakeThemes themes) => new(
        [new ResourcesViewModel(), new SchedulesViewModel()],
        store,
        themes,
        NullLogger<MainViewModel>.Instance);

    [Fact]
    public void Starts_on_the_first_page_with_the_saved_theme()
    {
        var store = new FakeStore(new(new AppSettings { Theme = ThemePreference.Dark }));
        var themes = new FakeThemes();

        var model = Create(store, themes);

        Assert.IsType<ResourcesViewModel>(model.SelectedPage);
        Assert.Equal([ThemePreference.Dark], themes.Applied);
        Assert.Null(model.Warning);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public void Changing_the_theme_applies_and_saves_it()
    {
        var store = new FakeStore(new(new AppSettings()));
        var themes = new FakeThemes();
        var model = Create(store, themes);

        model.Theme = ThemePreference.Light;

        Assert.Equal(ThemePreference.Light, themes.Applied[^1]);
        Assert.Equal([ThemePreference.Light], store.Saved);
    }

    [Fact]
    public void A_failed_save_warns_the_user()
    {
        var store = new FakeStore(new(new AppSettings())) { FailSave = true };
        var model = Create(store, new FakeThemes());

        model.Theme = ThemePreference.Dark;

        Assert.NotNull(model.Warning);
    }

    [Fact]
    public void A_load_warning_is_shown()
    {
        var model = Create(new FakeStore(new(new AppSettings(), "damaged")), new FakeThemes());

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
