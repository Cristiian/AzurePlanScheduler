using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

/// <summary>While a screen is changing Azure it says so, and does not start a second change.</summary>
public sealed class BusyTests
{
    private sealed class SlowRemover : IAutomationRemover
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Removals { get; private set; }

        public Task<RemovalPlan> PlanAsync(AutomationDetails account, ManagedPlan plan, SubscriptionInfo planSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemovalPlan(plan, account, [], "{}", true));

        public async Task<SetupOutcome> RemoveAsync(RemovalPlan plan, CancellationToken cancellationToken = default)
        {
            Removals++;
            Started.SetResult();
            await Release.Task;
            return new SetupOutcome(true, "");
        }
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

    private static async Task<(ResourcesViewModel Model, SlowRemover Remover, App App)> Rig()
    {
        var entry = new PlanEntry("office", "Skip", "sub-1", "rg", "plan", [new SiteEntry("app-sub-1")], new TierEntry("B1", "Basic"), new TierEntry("F1", "Free"));
        var plan = new ManagedPlan(entry.Key, "office", 2, entry);
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First
                ? new AutomationDetails(r, "identity-1", [], [], [], [], [], []) { Managed = [plan] }
                : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        var remover = new SlowRemover();
        var model = new ResourcesViewModel(app.Inventory, new NoDetails(), new NoSetup(), app.Automation, app.Navigator, null, app.Confirm, remover);
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        return (model, remover, app);
    }

    [Fact]
    public async Task Removing_shows_that_it_is_working_until_it_ends_and_starts_only_once()
    {
        var (model, remover, app) = await Rig();
        app.Confirm.Answer = true;
        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");
        Assert.True(model.IsIdle);

        var running = model.RemoveAutomationCommand.ExecuteAsync(row);
        await remover.Started.Task;

        Assert.True(model.IsWorking);
        Assert.False(model.IsIdle);
        Assert.Contains("Removing the automation of plan", model.WorkingText);
        // A second press while the first one runs does nothing.
        var second = model.RemoveAutomationCommand.ExecuteAsync(row);

        remover.Release.SetResult();
        await running;
        await second;

        Assert.Equal(1, remover.Removals);
        Assert.False(model.IsWorking);
        Assert.Equal("", model.WorkingText);
    }

    [Fact]
    public async Task Declining_leaves_the_screen_idle()
    {
        var (model, remover, app) = await Rig();
        app.Confirm.Answer = false;

        await model.RemoveAutomationCommand.ExecuteAsync(model.Apps.First(a => a.App.SubscriptionId == "sub-1"));

        Assert.Equal(0, remover.Removals);
        Assert.True(model.IsIdle);
    }

    [Theory]
    [InlineData("F1 Free", false)]
    [InlineData("D1 Shared", false)]
    [InlineData("B1 Basic", true)]
    public async Task Only_a_paid_tier_is_warned_about_staying_there(string tier, bool warns)
    {
        var (model, _, app) = await Rig();
        app.Confirm.Answer = false;
        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");

        await model.RemoveAutomationCommand.ExecuteAsync(row with { App = row.App with { Tier = tier } });

        var asked = app.Confirm.Asked.Single();
        Assert.Contains($"stays on {tier}", asked);
        Assert.Equal(warns, asked.Contains("nothing scales it back down"));
    }

    [Fact]
    public async Task The_setup_and_schedule_screens_show_the_bar_while_busy()
    {
        var app = new App();
        var creator = new ScheduleNewViewModel(app.Automation, new ScheduleCreator(new FakeWriter()), app.Confirm, app.Navigator, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        Assert.False(creator.IsWorking);
        creator.IsBusy = true;
        Assert.True(creator.IsWorking);
        await Task.CompletedTask;
    }
}
