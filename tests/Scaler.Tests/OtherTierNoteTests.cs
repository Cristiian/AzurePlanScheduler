using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class OtherTierNoteTests
{
    [Theory]
    [InlineData("B2 Basic", true)]
    [InlineData("B1 Basic", false)]
    [InlineData("F1 Free", false)]
    [InlineData("f1 free", false)]
    [InlineData("Unknown", false)]
    public void A_plan_is_noted_only_when_it_is_on_neither_tier(string tier, bool noted) =>
        Assert.Equal(noted, OtherTierNote.Applies(tier, "B1", "F1"));

    [Theory]
    [InlineData("Skip", "test runs and the schedule do nothing while it is on B2")]
    [InlineData("RestoreLater", "saves B2 and goes to F1")]
    [InlineData("Apply", "moves it to B1 or F1")]
    public void The_note_says_the_plan_stays_and_what_the_option_does(string other, string expected)
    {
        var note = OtherTierNote.Describe("B2 Basic", "B1", "F1", other);

        Assert.Contains("The plan is on B2 now", note);
        Assert.Contains("stays on B2 until it is scaled", note);
        Assert.Contains(expected, note);
        Assert.Equal("", OtherTierNote.Describe("B1 Basic", "B1", "F1", other));
    }

    private sealed class NoState : ISetupStateReader
    {
        public Task<SetupState> ReadAsync(SetupRequest request, SubscriptionInfo planSubscription, SubscriptionInfo automationSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SetupState(false, false, null, [], null, false, false, false, [], []));
    }

    [Fact]
    public async Task The_wizard_notes_it_and_follows_what_is_chosen()
    {
        var app = new App();
        await app.Inventory.RefreshAsync();
        var site = app.Inventory.Inventories[0].Apps[0] with { Tier = "B2 Basic" };
        var model = new SetupViewModel(
            site, [site], Sample.First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) },
            app.Automation, new NoState(),
            new SetupApplier(new FakeWriter(), new FakeArm(), new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, NullLogger.Instance);
        var changed = new List<string?>();
        model.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.True(model.HasCurrentTierNote);

        model.SelectedUp = model.UpChoices.Single(t => t.Sku == "B2");

        Assert.False(model.HasCurrentTierNote);
        Assert.Contains(nameof(SetupViewModel.CurrentTierNote), changed);
    }

    private static AppRow Row(string tier, ManagedPlan? managed) =>
        new(new AppServiceInfo("sub-1", "rg", "my-app", "plan", tier, 1, "Running", ""), "you", managed);

    [Fact]
    public void The_resources_grid_marks_a_tier_that_is_not_the_schedules()
    {
        var entry = new PlanEntry("weekday", "Skip", "sub-1", "rg", "plan", [new SiteEntry("my-app")], new TierEntry("B1", "Basic"), new TierEntry("F1", "Free"));
        var managed = new ManagedPlan(entry.Key, "weekday", 2, entry);

        Assert.Equal("B2 Basic (not the schedule's)", Row("B2 Basic", managed).TierText);
        Assert.Equal("B1 Basic", Row("B1 Basic", managed).TierText);
        // An app nobody schedules has no tiers to compare with.
        Assert.Equal("B2 Basic", Row("B2 Basic", null).TierText);
    }
}
