using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class PlanListingTests
{
    private static ManagedPlan V2(string schedule = "office") => new(
        "sub-1/rg/plan", schedule, 2,
        new PlanEntry(schedule, "Skip", "sub-1", "rg", "plan", [new SiteEntry("app-sub-1")], new TierEntry("B1", "Basic"), new TierEntry("F1", "Free")));

    private static AutomationDetails Account(string name, params ManagedPlan[] plans) =>
        new(new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", name)), "identity", [], [], [], [], [], []) { Managed = plans };

    [Fact]
    public void Every_account_that_lists_the_plan_is_found_with_version_2_first()
    {
        var old = new ManagedPlan("sub-1/rg/plan", "", 1, null);

        var listings = PlanListings.Of([Account("legacy", old), Account("none"), Account("modern", V2())], "sub-1/rg/plan");

        Assert.Equal("modern, legacy", PlanListings.Names(listings));
        Assert.Equal(2, listings[0].Plan.Version);
        Assert.Empty(PlanListings.Of([Account("none")], "sub-1/rg/plan"));
    }

    private static AppServiceInfo App() => new("sub-1", "rg", "app-sub-1", "plan", "F1 Free", 1, "Running", "");

    [Fact]
    public void A_plan_listed_twice_is_flagged_and_can_only_be_removed()
    {
        var row = new AppRow(App(), "you", V2(), Account("one", V2()), ScheduleState.On, "one, two");

        Assert.True(row.Conflict);
        Assert.Contains("one, two", row.AutomationText);
        Assert.Contains("only one account", row.AutomationText);
        Assert.False(row.ShowsSwitch);
        Assert.False(row.CanSetUp);
        Assert.Contains("all but one", row.SetupHint);
        Assert.True(row.ShowsRemove);
    }

    [Fact]
    public void A_plan_listed_once_is_not_flagged()
    {
        var row = new AppRow(App(), "you", V2(), Account("one", V2()), ScheduleState.On);

        Assert.False(row.Conflict);
        Assert.True(row.ShowsSwitch);
        Assert.True(row.ShowsRemove);
    }

    private sealed class NoDetails : IDetailPages
    {
        public DetailViewModel ForApp(AppServiceInfo app) => throw new NotSupportedException();

        public DetailViewModel ForDatabase(SqlDatabaseInfo database) => throw new NotSupportedException();

        public DetailViewModel ForServer(DatabaseServerInfo server) => throw new NotSupportedException();
    }

    private sealed class NoSetup : ISetupPages
    {
        public SetupViewModel For(AppServiceInfo app, ManagedSetup? managed = null) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_resources_screen_finds_a_plan_that_two_accounts_list()
    {
        // Both subscriptions' accounts name the first subscription's plan.
        var app = new App { ReadAutomation = r => new AutomationDetails(r, "identity", [], [], [], [], [], []) { Managed = [V2()] } };
        var model = new ResourcesViewModel(app.Inventory, new NoDetails(), new NoSetup(), app.Automation, app.Navigator);
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();

        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");

        Assert.True(row.Conflict);
        Assert.Contains("automation-sub-1", row.ListedBy);
        Assert.Contains("automation-sub-2", row.ListedBy);
    }
}
