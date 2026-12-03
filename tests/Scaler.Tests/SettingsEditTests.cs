using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class SettingsEditTests
{
    private const string Plan = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan";
    private const string Site = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/sites/my-app";

    private static readonly EditableSettings Free = new("F1", "Free", 1, false, true, "1.2", false, false, "", "FtpsOnly");
    private static readonly EditableSettings Basic = new("B1", "Basic", 1, true, true, "1.2", false, false, "", "FtpsOnly");

    private static SettingsEditor Editor(FakeWriter writer, string skuNow = "B1") => new(
        new FakeArm().Answer(Plan, "{\"sku\":{\"name\":\"" + skuNow + "\"}}"), writer, (_, _) => Task.CompletedTask);

    [Fact]
    public void Changes_are_listed_as_old_and_new_and_only_what_differs()
    {
        var next = Free with { Sku = "B1", Tier = "Basic", AlwaysOn = true, HealthCheckPath = "/health" };

        var changes = SettingsRules.Changes(Free, next);

        Assert.Equal(["Plan tier: F1 Free → B1 Basic", "Always On: Off → On", "Health check path: None → /health"], changes);
        Assert.Empty(SettingsRules.Changes(Free, Free));
    }

    [Fact]
    public void What_a_tier_does_not_offer_is_refused()
    {
        Assert.Contains("1 instance", SettingsRules.Problem(Free with { Instances = 2 }));
        Assert.Contains("3 instances", SettingsRules.Problem(Basic with { Instances = 4 }));
        Assert.Contains("Always On", SettingsRules.Problem(Free with { AlwaysOn = true }));
        Assert.Contains("starts with /", SettingsRules.Problem(Basic with { HealthCheckPath = "health" }));
        Assert.Contains("1 or more", SettingsRules.Problem(Basic with { Instances = 0 }));
        Assert.Null(SettingsRules.Problem(Basic with { Instances = 3, HealthCheckPath = "/health" }));
    }

    [Fact]
    public async Task Only_what_differs_is_written_to_the_right_place()
    {
        var writer = new FakeWriter();

        var result = await Editor(writer).SaveAsync(Sample.First, Plan, Site, Basic, Basic with { MinimumTls = "1.3", HttpsOnly = false });

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal([$"{Site}/config/web?api-version=2023-12-01", $"{Site}?api-version=2023-12-01"], writer.Writes.Select(w => w.Path));
        Assert.Equal("""{"properties":{"minTlsVersion":"1.3"}}""", writer.Writes[0].Body);
        Assert.Equal("""{"properties":{"httpsOnly":false}}""", writer.Writes[1].Body);
    }

    [Fact]
    public async Task Going_to_a_tier_without_always_on_turns_it_off_first()
    {
        var writer = new FakeWriter();

        await Editor(writer).SaveAsync(Sample.First, Plan, Site, Basic, Free);

        Assert.Equal([$"{Site}/config/web?api-version=2023-12-01", $"{Plan}?api-version=2023-12-01"], writer.Writes.Select(w => w.Path));
        Assert.Contains("\"alwaysOn\":false", writer.Writes[0].Body);
        using var sku = JsonDocument.Parse(writer.Writes[1].Body!);
        Assert.Equal("F1", sku.RootElement.GetProperty("sku").GetProperty("name").GetString());
        Assert.Equal(1, sku.RootElement.GetProperty("sku").GetProperty("capacity").GetInt32());
    }

    [Fact]
    public async Task A_refused_smaller_tier_puts_always_on_back_and_nothing_else_is_written()
    {
        var writer = new FakeWriter().Fail("serverfarms/plan?", new ArmRequestException(409, "Conflict", "blocked"));

        var result = await Editor(writer).SaveAsync(Sample.First, Plan, Site, Basic, Free with { MinimumTls = "1.3" });

        Assert.False(result.Succeeded);
        Assert.Contains("Nothing was changed", result.Message);
        Assert.Contains("\"alwaysOn\":true", writer.Writes[^1].Body);
        Assert.DoesNotContain(writer.Writes, w => w.Body!.Contains("minTlsVersion"));
    }

    [Fact]
    public async Task Going_up_changes_the_plan_before_always_on()
    {
        var writer = new FakeWriter();

        await Editor(writer).SaveAsync(Sample.First, Plan, Site, Free, Basic);

        Assert.Equal([$"{Plan}?api-version=2023-12-01", $"{Site}/config/web?api-version=2023-12-01"], writer.Writes.Select(w => w.Path));
        Assert.Contains("\"alwaysOn\":true", writer.Writes[1].Body);
    }

    [Fact]
    public async Task A_later_refusal_says_what_had_already_changed()
    {
        var writer = new FakeWriter().Fail("config/web", new ArmRequestException(409, "Conflict", "no"));

        var result = await Editor(writer).SaveAsync(Sample.First, Plan, Site, Free, Basic);

        Assert.False(result.Succeeded);
        Assert.Contains("Only the plan changed", result.Message);
    }

    // ---- the screen

    private sealed class FakeEditor : ISettingsEditor
    {
        public EditableSettings? Saved { get; private set; }

        public ScaleResult Result { get; set; } = ScaleResult.Done;

        public Task<ScaleResult> SaveAsync(SubscriptionInfo subscription, string planId, string siteId, EditableSettings old, EditableSettings next, CancellationToken cancellationToken = default)
        {
            Saved = next;
            return Task.FromResult(Result);
        }
    }

    private static (SettingsEditViewModel Model, FakeEditor Editor, int[] Counts) Screen(EditableSettings current, string? schedule = "office")
    {
        var editor = new FakeEditor();
        var navigator = new Scaler.Wpf.Services.Navigator();
        var counts = new[] { 0, 0 };
        navigator.BackRequested += (_, _) => counts[0]++;
        var model = new SettingsEditViewModel(
            new AppServiceInfo("sub-1", "rg", "my-app", "plan", $"{current.Sku} {current.Tier}", 2, "Running", Plan),
            Sample.First, Plan, Site, current, schedule, editor, navigator,
            () =>
            {
                counts[1]++;
                return Task.CompletedTask;
            },
            NullLogger.Instance);
        return (model, editor, counts);
    }

    [Fact]
    public void The_screen_starts_from_the_current_values_and_says_what_the_plan_is_shared_with()
    {
        var (model, _, _) = Screen(Basic);

        Assert.Equal("B1", model.SelectedTier.Sku);
        Assert.Equal("1", model.Instances);
        Assert.True(model.AlwaysOn);
        Assert.Equal("FTPS only", model.SelectedFtp.Label);
        Assert.Contains("2 apps", model.PlanNote);
        Assert.Contains("'office'", model.ScheduleNote);
        Assert.Null(model.Check(out var next));
        Assert.Equal(Basic, next);
    }

    [Fact]
    public void Choosing_free_switches_off_what_it_does_not_offer_and_says_so()
    {
        var (model, _, _) = Screen(Basic with { Instances = 3 });

        model.SelectedTier = model.Tiers.Single(t => t.Sku == "F1");

        Assert.False(model.AlwaysOn);
        Assert.Equal("1", model.Instances);
        Assert.False(model.CanAlwaysOn);
        Assert.False(model.CanChangeInstances);
        Assert.Contains("does not offer Always On", model.AlwaysOnNote);
    }

    [Fact]
    public void A_tier_the_list_does_not_have_is_kept()
    {
        var (model, _, _) = Screen(Basic with { Sku = "P2v3", Tier = "PremiumV3" });

        Assert.Equal("P2v3", model.SelectedTier.Sku);
        Assert.Null(model.Check(out _));
    }

    [Fact]
    public async Task With_nothing_changed_there_is_no_review_and_nothing_to_save()
    {
        var (model, editor, _) = Screen(Basic);

        model.ReviewCommand.Execute(null);
        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Nothing was changed.", model.Problem);
        Assert.False(model.IsReviewing);
        Assert.Null(editor.Saved);
    }

    [Fact]
    public async Task Save_does_nothing_before_the_review_was_shown()
    {
        var (model, editor, _) = Screen(Basic);
        model.HttpsOnly = false;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.Saved);
    }

    [Fact]
    public void The_review_shows_old_and_new_and_names_what_changes()
    {
        var (model, editor, _) = Screen(Free);
        model.SelectedTier = model.Tiers.Single(t => t.Sku == "B1");

        model.ReviewCommand.Execute(null);

        Assert.True(model.IsReviewing);
        Assert.False(model.IsEditing);
        Assert.Equal(["Plan tier: F1 Free → B1 Basic"], model.Changes);
        Assert.Contains("my-app", model.ReviewTitle);
        Assert.Contains("plan", model.ReviewTitle);
        Assert.Contains("costs", model.ReviewNote);
        Assert.Contains("all 2 apps", model.ReviewNote);
        Assert.Contains("'office'", model.ReviewNote);
        Assert.Null(editor.Saved);
    }

    [Fact]
    public void A_change_that_costs_nothing_has_no_note()
    {
        var (model, _, _) = Screen(Basic);
        model.HttpsOnly = false;

        model.ReviewCommand.Execute(null);

        Assert.False(model.HasReviewNote);
    }

    [Fact]
    public async Task Save_writes_what_was_reviewed_then_reads_again_and_goes_back()
    {
        var (model, editor, counts) = Screen(Free);
        model.SelectedTier = model.Tiers.Single(t => t.Sku == "B1");
        model.ReviewCommand.Execute(null);
        // A field changed behind the review is not written.
        model.HealthCheckPath = "/other";

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal("B1", editor.Saved!.Sku);
        Assert.Equal("", editor.Saved.HealthCheckPath);
        Assert.Equal([1, 1], counts);
    }

    [Fact]
    public async Task Back_to_editing_writes_nothing_and_keeps_the_values()
    {
        var (model, editor, _) = Screen(Basic);
        model.HttpsOnly = false;
        model.ReviewCommand.Execute(null);

        model.BackToEditingCommand.Execute(null);
        await model.SaveCommand.ExecuteAsync(null);

        Assert.True(model.IsEditing);
        Assert.False(model.HttpsOnly);
        Assert.Null(editor.Saved);
    }

    [Fact]
    public async Task A_refusal_returns_to_editing_with_the_reason()
    {
        var (model, editor, counts) = Screen(Basic);
        editor.Result = new ScaleResult(false, "Nothing was changed. refused");
        model.HttpsOnly = false;
        model.ReviewCommand.Execute(null);

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Nothing was changed. refused", model.Problem);
        Assert.True(model.IsEditing);
        Assert.Equal(0, counts[0]);
        Assert.True(model.CanSave);
    }
}

public sealed class ScheduleOutlookTests
{
    private static PlanEntry Entry(string other = "Skip", int? instances = 1) => new(
        "weekday", other, "sub-1", "rg", "plan", [new SiteEntry("my-app")],
        new TierEntry("B1", "Basic", instances), new TierEntry("F1", "Free"));

    [Theory]
    [InlineData("Skip", "stays on B2 outside hours too, and keeps costing")]
    [InlineData("RestoreLater", "saves B2 and goes to F1; the next scale up restores it")]
    [InlineData("Apply", "B2 is not kept")]
    public void A_tier_outside_the_entry_says_what_the_option_of_the_plan_will_do(string other, string expected) =>
        Assert.Contains(expected, ScheduleOutlook.Describe(Entry(other), true, "B2", 1));

    [Fact]
    public void The_tiers_of_the_entry_are_described_plainly()
    {
        Assert.Contains("next scale up on the schedule 'weekday' goes to B1", ScheduleOutlook.Describe(Entry(), true, "F1", 1));
        Assert.Contains("next scale down on the schedule 'weekday' goes to F1", ScheduleOutlook.Describe(Entry(), true, "B1", 1));
        Assert.Contains("own instance count (1)", ScheduleOutlook.Describe(Entry(), true, "B1", 3));
        Assert.StartsWith("The schedule 'weekday' is off now", ScheduleOutlook.Describe(Entry(), false, "B2", 1));
    }

    [Fact]
    public void Keeping_is_offered_only_for_what_could_be_the_tier_during_hours()
    {
        Assert.True(ScheduleOutlook.CanKeep(Entry(), "B2", 1));
        Assert.True(ScheduleOutlook.CanKeep(Entry(), "B1", 2));
        Assert.False(ScheduleOutlook.CanKeep(Entry(), "B1", 1));
        Assert.False(ScheduleOutlook.CanKeep(Entry(), "F1", 1));
        // An entry that leaves the count alone has nothing to keep for the count.
        Assert.False(ScheduleOutlook.CanKeep(Entry(instances: null), "B1", 3));
    }

    [Fact]
    public async Task Keeping_a_tier_rewrites_only_that_entry()
    {
        var apps = ScalerAppsFile.Parse("""{"Version":2,"Resources":[{"Type":"SqlDatabase","Schedule":"x"}]}""")
            .With(Entry()).With(Entry() with { Plan = "other" }).ToJson();
        var account = new AutomationDetails(
            new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto")), "identity", [], [], [], [], [], []);
        var reader = new FakeArm().Answer(
            $"{account.Reference.Id}/variables/ScalerApps",
            "{\"properties\":{\"value\":" + JsonSerializer.Serialize(JsonSerializer.Serialize(apps)) + "}}");
        var writer = new FakeWriter();

        await new PlanEntryEditor(reader, writer).SetDuringHoursAsync(account, Entry().Key, new TierEntry("B2", "Basic", 2));

        using var body = JsonDocument.Parse(Assert.Single(writer.Writes).Body!);
        var written = ScalerAppsFile.Parse(JsonSerializer.Deserialize<string>(body.RootElement.GetProperty("properties").GetProperty("value").GetString()!));
        Assert.Equal("B2", written.Plans.Single(p => p.Plan == "plan").Up.Sku);
        Assert.Equal("B1", written.Plans.Single(p => p.Plan == "other").Up.Sku);
        Assert.Contains("SqlDatabase", written.ToJson());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PlanEntryEditor(reader, writer).SetDuringHoursAsync(account, Entry().Key, new TierEntry("F1", "Free")));
    }

    // ---- the screen

    private sealed class FakeSettings : ISettingsEditor
    {
        public ScaleResult Result { get; set; } = ScaleResult.Done;

        public Task<ScaleResult> SaveAsync(SubscriptionInfo subscription, string planId, string siteId, EditableSettings old, EditableSettings next, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result);
    }

    private sealed class FakeEntries : IPlanEntryEditor
    {
        public List<TierEntry> Kept { get; } = [];

        public Exception? Failure { get; set; }

        public Task SetDuringHoursAsync(AutomationDetails account, string planKey, TierEntry during, CancellationToken cancellationToken = default)
        {
            Kept.Add(during);
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }

    private static (SettingsEditViewModel Model, FakeSettings Settings, FakeEntries Entries) Screen()
    {
        var settings = new FakeSettings();
        var entries = new FakeEntries();
        var current = new EditableSettings("F1", "Free", 1, false, true, "1.2", false, false, "", "FtpsOnly");
        var account = new AutomationDetails(
            new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto")), "identity", [], [], [], [], [], []);
        var model = new SettingsEditViewModel(
            new AppServiceInfo("sub-1", "rg", "my-app", "plan", "F1 Free", 1, "Running", "/plan"),
            Sample.First, "/plan", "/site", current, "weekday", settings, new Scaler.Wpf.Services.Navigator(),
            () => Task.CompletedTask, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            new ScheduleContext(account, Entry(), true, entries));
        model.SelectedTier = model.Tiers.Single(t => t.Sku == "B2");
        model.ReviewCommand.Execute(null);
        return (model, settings, entries);
    }

    [Fact]
    public void The_review_warns_that_a_skipping_schedule_leaves_the_tier_and_offers_to_keep_it()
    {
        var (model, _, _) = Screen();

        Assert.True(model.OffersKeep);
        Assert.False(model.KeepTier);
        Assert.Equal("Use B2 during hours from now on", model.KeepText);
        Assert.Contains("keeps costing", model.ReviewNote);

        model.KeepTier = true;

        Assert.Contains("scales up to B2 and down to F1", model.ReviewNote);
        Assert.DoesNotContain("keeps costing", model.ReviewNote);
    }

    [Fact]
    public async Task Without_the_box_the_entry_is_left_as_it_is()
    {
        var (model, _, entries) = Screen();

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Empty(entries.Kept);
    }

    [Fact]
    public async Task With_the_box_the_entry_takes_the_new_tier_after_the_plan_does()
    {
        var (model, _, entries) = Screen();
        model.KeepTier = true;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal(new TierEntry("B2", "Basic", 1), Assert.Single(entries.Kept));
    }

    [Fact]
    public async Task A_refused_plan_change_does_not_touch_the_entry()
    {
        var (model, settings, entries) = Screen();
        settings.Result = new ScaleResult(false, "Nothing was changed. no");
        model.KeepTier = true;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Empty(entries.Kept);
    }

    [Fact]
    public async Task An_entry_that_cannot_be_written_is_reported_with_what_was_saved()
    {
        var (model, _, entries) = Screen();
        entries.Failure = new ArmRequestException(403, "AuthorizationFailed", "no");
        model.KeepTier = true;

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Contains("settings were saved", model.Problem);
        Assert.Contains("Reconfigure", model.Problem);
    }
}
