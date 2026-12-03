using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class ScheduleLimitTests
{
    private static ScheduleInfo Part(string name) =>
        new(name, true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 3, 7, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City");

    // Two app schedules (four Automation schedules) and one that follows no naming.
    private static AutomationDetails Account(AutomationRef reference) => new(
        reference,
        "identity-1",
        [Part("office-up"), Part("office-down"), Part("night-up"), Part("night-down"), Part("monthly-report")],
        [], [new RunbookInfo("Scale-Resources", "Published", "PowerShell", null)], [], [], []);

    private static readonly AutomationRef Any = new(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto"));

    [Fact]
    public void A_schedule_counts_once_although_it_is_two_automation_schedules()
    {
        Assert.Equal(3, ScheduleLimits.Used(Account(Any)));
        Assert.Null(ScheduleLimits.Problem(Account(Any), 4));
        var full = ScheduleLimits.Problem(Account(Any), 3);
        Assert.Contains("3 of 3", full);
        Assert.Contains("Usage and limits", full);
        // What is already over the limit, made outside the app, is counted all the same.
        Assert.Contains("3 of 1", ScheduleLimits.Problem(Account(Any), 1));
        Assert.NotNull(ScheduleLimits.Problem(Account(Any), 0));
    }

    private static async Task<App> Loaded()
    {
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First ? Account(r) : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        return app;
    }

    private static void Limit(App app, int maximum) =>
        app.Settings.Update(s =>
        {
            var id = app.Automation.Accounts.First(a => a.Reference.Subscription == Sample.First).Reference.Id;
            s.Limits.RemoveAll(l => l.AutomationAccountId == id);
            s.Limits.Add(new AutomationLimits(id, maximum));
        });

    // ---- New schedule

    private static ScheduleNewViewModel NewScreen(App app) => new(
        app.Automation, new ScheduleCreator(new FakeWriter()), app.Confirm, app.Navigator, NullLogger.Instance, app.Settings);

    [Fact]
    public async Task An_account_with_room_says_how_full_it_is_and_can_take_a_schedule()
    {
        var app = await Loaded();
        var model = NewScreen(app);
        model.Name = "evening";

        Assert.Equal("3 of 10 schedules used in this account.", model.LimitText);
        Assert.True(model.CanSave);
        Assert.Null(model.Check(out _));
    }

    [Fact]
    public async Task At_the_limit_create_is_off_and_the_reason_is_shown()
    {
        var app = await Loaded();
        Limit(app, 3);
        var model = NewScreen(app);
        model.Name = "evening";
        app.Confirm.Answer = true;

        Assert.False(model.CanSave);
        Assert.Contains("3 of 3", model.LimitText);
        Assert.Contains("3 of 3", model.Check(out _));

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Empty(app.Confirm.Asked);
    }

    // ---- the Schedules page

    private static SchedulesViewModel Page(App app) => new(
        app.Inventory, app.Automation, app.Navigator, null, app.Confirm, null, new ScheduleCreator(new FakeWriter()), null, app.Settings);

    [Fact]
    public async Task The_new_schedule_button_is_off_with_the_reason_when_no_account_has_room()
    {
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First ? Account(r) : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        var model = Page(app);
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        Assert.True(model.ToolbarCommand!.CanExecute(null));
        Assert.Null(model.ToolbarHint);

        // The limit is lowered on the Usage screen, then Schedules is shown again.
        Limit(app, 2);
        await model.ShownAsync();

        Assert.True(model.HasToolbarCommand);
        Assert.False(model.ToolbarCommand.CanExecute(null));
        Assert.Contains("3 of 2", model.ToolbarHint);

        Limit(app, 5);
        await model.ShownAsync();

        Assert.True(model.ToolbarCommand.CanExecute(null));
        Assert.Null(model.ToolbarHint);
    }

    // ---- the wizard

    private sealed class NoState : ISetupStateReader
    {
        public Task<SetupState> ReadAsync(SetupRequest request, SubscriptionInfo planSubscription, SubscriptionInfo automationSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SetupState(false, false, null, [], null, false, false, false, [], []));
    }

    private static async Task<SetupViewModel> Wizard(App app)
    {
        var apps = app.Inventory.Inventories[0].Apps;
        var model = new SetupViewModel(
            apps[0], apps, Sample.First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) { PlanLocation = "eastus" } },
            app.Automation, new NoState(),
            new SetupApplier(new FakeWriter(), new FakeArm(), new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, NullLogger.Instance, null, null, app.Settings);
        await model.ShownAsync();
        return model;
    }

    [Fact]
    public async Task The_wizard_cannot_make_a_schedule_in_a_full_account_and_offers_the_existing_ones()
    {
        var app = await Loaded();
        Limit(app, 3);

        var model = await Wizard(app);

        Assert.False(model.CanCreateNewSchedule);
        Assert.True(model.HasScheduleLimitProblem);
        Assert.False(model.UsesNewSchedule);
        Assert.NotNull(model.SelectedExisting);
        Assert.Null(model.ScheduleProblem());

        model.UsesNewSchedule = true;
        Assert.Contains("3 of 3", model.ScheduleProblem());
    }

    [Fact]
    public async Task With_room_the_wizard_is_not_held_back_and_a_new_account_has_no_limit_to_reach()
    {
        var app = await Loaded();

        var model = await Wizard(app);

        Assert.True(model.CanCreateNewSchedule);
        Assert.True(model.UsesNewSchedule);

        Limit(app, 0);
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);

        Assert.True(model.CanCreateNewSchedule);
        Assert.Equal("", model.ScheduleLimitProblem);
    }
}
