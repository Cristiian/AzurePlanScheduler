using Scaler.Core.Settings;

namespace Scaler.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly TemporaryFolder _folder = new();

    private string FilePath => _folder.File("settings.json");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Missing_file_gives_defaults_without_a_warning()
    {
        var result = new SettingsStore(FilePath).Load();

        Assert.Null(result.Warning);
        Assert.Equal(ThemePreference.System, result.Settings.Theme);
        Assert.Empty(result.Settings.Accounts);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Saved_settings_are_read_back()
    {
        var store = new SettingsStore(Path.Combine(_folder.Path, "new-folder", "settings.json"));
        var settings = new AppSettings { Theme = ThemePreference.Dark };
        settings.Accounts.Add(new AccountSettings("tenant-a", "Account A"));
        settings.Limits.Add(new AutomationLimits("automation-a", MaxSchedules: 3));
        settings.RecordUsage(new MonthlyUsage("sub-a", 2026, 11, 20.2));

        store.Save(settings);
        var loaded = store.Load().Settings;

        Assert.Equal(ThemePreference.Dark, loaded.Theme);
        Assert.Equal(settings.Accounts, loaded.Accounts);
        Assert.Equal(settings.Limits, loaded.Limits);
        Assert.Equal(settings.Usage, loaded.Usage);
    }

    [Fact]
    public void Saving_replaces_the_file_and_leaves_no_temporary_file()
    {
        var store = new SettingsStore(FilePath);
        store.Save(new AppSettings { Theme = ThemePreference.Dark });
        store.Save(new AppSettings { Theme = ThemePreference.Light });

        Assert.Equal(ThemePreference.Light, store.Load().Settings.Theme);
        Assert.Equal([FilePath], Directory.GetFiles(_folder.Path));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{\"Theme\":\"Purple\"}")]
    public void Damaged_file_is_set_aside_not_overwritten(string content)
    {
        File.WriteAllText(FilePath, content);

        var result = new SettingsStore(FilePath).Load();

        Assert.NotNull(result.Warning);
        Assert.False(File.Exists(FilePath));
        var kept = Assert.Single(Directory.GetFiles(_folder.Path, "settings.json.invalid-*"));
        Assert.Equal(content, File.ReadAllText(kept));
    }

    [Fact]
    public void Null_lists_in_the_file_become_empty()
    {
        File.WriteAllText(FilePath, "{\"Accounts\":null,\"Limits\":null,\"Usage\":null}");

        var settings = new SettingsStore(FilePath).Load().Settings;

        Assert.Empty(settings.Accounts);
        Assert.Empty(settings.Limits);
        Assert.Empty(settings.Usage);
    }

    [Fact]
    public void Limits_default_to_ten_and_ignore_letter_case()
    {
        var settings = new AppSettings();
        Assert.Equal(10, settings.LimitsFor("automation-a").MaxSchedules);
        Assert.Equal(10, settings.LimitsFor("automation-a").MaxAlerts);

        settings.Limits.Add(new AutomationLimits("Automation-A", 4, 2));

        Assert.Equal(4, settings.LimitsFor("automation-a").MaxSchedules);
        Assert.Equal(2, settings.LimitsFor("automation-a").MaxAlerts);
    }

    [Fact]
    public void Usage_of_the_same_month_is_replaced()
    {
        var settings = new AppSettings();
        settings.RecordUsage(new MonthlyUsage("sub-a", 2026, 11, 5));
        settings.RecordUsage(new MonthlyUsage("SUB-A", 2026, 11, 9));
        settings.RecordUsage(new MonthlyUsage("sub-a", 2026, 12, 1));

        Assert.Equal([9, 1], settings.Usage.Select(u => u.JobMinutes));
    }
}
