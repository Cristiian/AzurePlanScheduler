using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;
using static Scaler.Tests.Sample;

namespace Scaler.Tests;

public sealed class ManagedPlanTests
{
    private const string Root = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Automation/automationAccounts/auto";

    private static readonly PlanEntry Entry = new(
        "office", "RestoreLater", "sub-1", "rg", "plan",
        [new SiteEntry("app-sub-1", false)], new TierEntry("B2", "Basic", 2), new TierEntry("F1", "Free"));

    [Fact]
    public void A_version_2_variable_lists_its_plans_with_their_schedule()
    {
        var text = ScalerAppsFile.Parse(null).With(Entry).ToJson();

        var plan = Assert.Single(ScalerAppsFile.Managed(text));

        Assert.Equal("sub-1/rg/plan", plan.Key);
        Assert.Equal("office", plan.Schedule);
        Assert.Equal(2, plan.Version);
        Assert.Equal("B2", plan.Entry!.Up.Sku);
    }

    [Fact]
    public void A_version_1_list_names_its_plans_in_lower_case_without_a_schedule()
    {
        var text = """[{"SubscriptionId":"SUB-1","ResourceGroup":"Rg","Plan":"Plan","Site":"a"},{"SubscriptionId":"sub-1","ResourceGroup":"rg","Plan":"plan","Site":"b"},{"Plan":"broken"}]""";

        var plan = Assert.Single(ScalerAppsFile.Managed(text));

        Assert.Equal("sub-1/rg/plan", plan.Key);
        Assert.Equal(1, plan.Version);
        Assert.Equal("", plan.Schedule);
        Assert.Null(plan.Entry);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ nope")]
    [InlineData("""{"Version":9,"Resources":[]}""")]
    [InlineData("42")]
    public void Anything_else_lists_no_plan(string? text) => Assert.Empty(ScalerAppsFile.Managed(text));

    [Fact]
    public void The_key_of_a_plan_comes_from_its_own_id_not_from_the_apps_group()
    {
        var app = new AppServiceInfo("sub-1", "app-group", "app", "Plan", "B1 Basic", 1, "Running",
            "/subscriptions/SUB-1/resourceGroups/Plan-Group/providers/Microsoft.Web/serverfarms/Plan");

        Assert.Equal(("SUB-1", "Plan-Group", "Plan"), AppServices.PlanParts(app));
        Assert.Equal("sub-1/plan-group/plan", AppServices.PlanKey(app));
        Assert.Equal("sub-1/app-group/plan", AppServices.PlanKey(app with { PlanId = "" }));
        Assert.Null(AppServices.PlanParts(app with { PlanId = "/subscriptions/x" }));
    }

    [Fact]
    public async Task The_reader_lists_what_the_variable_holds_and_a_missing_variable_is_no_problem()
    {
        var variable = ScalerAppsFile.Parse(null).With(Entry).ToJson();
        var answer = "{\"properties\":{\"value\":" + System.Text.Json.JsonSerializer.Serialize(System.Text.Json.JsonSerializer.Serialize(variable)) + "}}";
        var account = new AutomationRef(First, new AutomationAccountInfo("sub-1", "rg", "auto"));

        var with = await new AutomationReader(Basics().Answer($"{Root}/variables/ScalerApps", answer), NullLogger<AutomationReader>.Instance).ReadAsync(account);
        var without = await new AutomationReader(Basics(), NullLogger<AutomationReader>.Instance).ReadAsync(account);

        Assert.Equal("office", Assert.Single(with.Managed).Schedule);
        Assert.Empty(with.Problems);
        Assert.Empty(without.Managed);
        Assert.Empty(without.Problems);
    }

    private static FakeArm Basics() => new FakeArm()
        .Answer(Root, """{"identity":{"principalId":"identity-1"}}""")
        .Answer($"{Root}/schedules", """{"value":[]}""")
        .Answer($"{Root}/runbooks", """{"value":[]}""")
        .Answer($"{Root}/jobSchedules", """{"value":[]}""")
        .Answer($"{Root}/jobs", """{"value":[]}""")
        .Answer("/subscriptions/sub-1/providers/Microsoft.Insights/actionGroups", """{"value":[]}""")
        .Answer("/subscriptions/sub-1/providers/Microsoft.Insights/metricAlerts", """{"value":[]}""");

    // ---- the Resources screen

    private static AutomationDetails Account(AutomationRef r, params ManagedPlan[] plans) =>
        new(r, "identity-1", [], [], [], [], [], []) { Managed = plans };

    private static async Task<(ResourcesViewModel Model, App App)> Resources(params ManagedPlan[] plans)
    {
        var app = new App { ReadAutomation = r => r.Subscription == First ? Account(r, plans) : Account(r) };
        var model = new ResourcesViewModel(app.Inventory, new NoDetails(), new Setups(), app.Automation, app.Navigator);
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        return (model, app);
    }

    private sealed class NoDetails : IDetailPages
    {
        public DetailViewModel ForApp(AppServiceInfo app) => throw new NotSupportedException();

        public DetailViewModel ForDatabase(SqlDatabaseInfo database) => throw new NotSupportedException();

        public DetailViewModel ForServer(DatabaseServerInfo server) => throw new NotSupportedException();
    }

    private sealed class Setups : ISetupPages
    {
        public ManagedSetup? Managed { get; private set; }

        public SetupViewModel For(AppServiceInfo app, ManagedSetup? managed = null)
        {
            Managed = managed;
            throw new OperationCanceledException();
        }
    }

    [Fact]
    public async Task An_app_whose_plan_nobody_lists_is_not_automated_and_can_be_set_up()
    {
        var (model, _) = await Resources();

        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");

        Assert.Equal("Not automated", row.AutomationText);
        Assert.Equal("Set up", row.SetupText);
        Assert.True(row.CanSetUp);
        Assert.Null(row.Managed);
    }

    [Fact]
    public async Task An_app_on_a_version_2_schedule_shows_it_and_offers_to_reconfigure()
    {
        var (model, _) = await Resources(new ManagedPlan("sub-1/rg/plan", "office", 2, Entry));

        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");
        var other = model.Apps.First(a => a.App.SubscriptionId == "sub-2");

        Assert.Equal("Schedule office: not created", row.AutomationText);
        Assert.Equal("Reconfigure", row.SetupText);
        Assert.True(row.CanSetUp);
        Assert.Equal("Not automated", other.AutomationText);
    }

    [Fact]
    public async Task An_app_on_a_version_1_list_cannot_be_set_up_here_and_says_why()
    {
        var (model, _) = await Resources(new ManagedPlan("sub-1/rg/plan", "", 1, null));

        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");

        Assert.Equal("Runbook version 1", row.AutomationText);
        Assert.False(row.CanSetUp);
        Assert.Contains("version 1", row.SetupHint);
    }

    [Fact]
    public async Task Reconfigure_opens_the_setup_with_the_account_and_the_entry()
    {
        var plan = new ManagedPlan("sub-1/rg/plan", "office", 2, Entry);
        var (model, _) = await Resources(plan);
        var setups = (Setups)typeof(ResourcesViewModel).GetField("_setup", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(model)!;
        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");

        Assert.Throws<OperationCanceledException>(() => model.SetUpAppCommand.Execute(row));

        Assert.Equal(plan, setups.Managed!.Plan);
        Assert.Equal("automation-sub-1", setups.Managed.Account.Reference.Account.Name);
    }

    // ---- the setup, reconfiguring

    private static async Task<SetupViewModel> Reconfigure(Func<ManagedPlan, ManagedPlan>? change = null)
    {
        var schedules = new[]
        {
            new ScheduleInfo("office-up", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City"),
            new ScheduleInfo("office-down", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City"),
        };
        var plan = new ManagedPlan("sub-1/rg/plan", "office", 2, Entry);
        plan = change?.Invoke(plan) ?? plan;
        var app = new App { ReadAutomation = r => new AutomationDetails(r, "identity-1", schedules, [], [], [], [], []) { Managed = [plan] } };
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        var apps = app.Inventory.Inventories[0].Apps;
        var account = app.Automation.Accounts.First(a => a.Reference.Subscription == First);
        var model = new SetupViewModel(
            apps[0], apps, First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) },
            app.Automation,
            new FakeSetupState(),
            new SetupApplier(new FakeWriter(), new FakeArm(), new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, NullLogger.Instance,
            new ManagedSetup(account, plan));
        await model.ShownAsync();
        return model;
    }

    private sealed class FakeSetupState : ISetupStateReader
    {
        public Task<SetupState> ReadAsync(SetupRequest request, SubscriptionInfo planSubscription, SubscriptionInfo automationSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SetupState(
                true, true, "identity-1",
                [
                    new RoleAssignmentInfo("identity-1", "ServicePrincipal", RoleRules.WebPlanContributor, "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan"),
                    new RoleAssignmentInfo("identity-1", "ServicePrincipal", RoleRules.WebsiteContributor, "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/sites/app-sub-1"),
                ],
                // The account has the plan on B1; the person is moving it to B2.
                ScalerAppsFile.Parse(null).With(Entry with { Up = new TierEntry("B1", "Basic", 1) }).ToJson(),
                true, true, true,
                [
                    new ScheduleInfo("office-up", true, "Week", 1, ["Monday"], null, null, "America/Mexico_City"),
                    new ScheduleInfo("office-down", true, "Week", 1, ["Monday"], null, null, "America/Mexico_City"),
                ],
                [
                    new ScheduleLink("l1", "office-up", SetupPlanner.RunbookName, new Dictionary<string, string>()),
                    new ScheduleLink("l2", "office-down", SetupPlanner.RunbookName, new Dictionary<string, string>()),
                ]));
    }

    [Fact]
    public async Task Reconfiguring_starts_from_what_the_plan_has_and_locks_the_account_but_not_the_schedule()
    {
        var model = await Reconfigure();

        Assert.StartsWith("Reconfigure", model.Title);
        Assert.False(model.CanChooseAccount);
        Assert.True(model.CanChooseSchedule);
        Assert.False(model.IsMoving);
        Assert.Single(model.Accounts);
        Assert.Equal("office", model.SelectedExisting!.Name);
        Assert.True(model.UsesExisting);
        Assert.Equal("B2", model.SelectedUp.Sku);
        Assert.Equal("2", model.Instances);
        Assert.Equal("RestoreLater", model.SelectedOther.Value);
        Assert.False(model.AlwaysOn);
        Assert.Null(model.ScheduleProblem());
        Assert.Null(model.ApplicationProblem());
    }

    [Fact]
    public async Task A_tier_the_lists_do_not_offer_is_kept_instead_of_changed()
    {
        var model = await Reconfigure(p => p with { Entry = p.Entry! with { Down = new TierEntry("D1", "Shared") } });

        Assert.Equal("D1", model.SelectedDown.Sku);
        Assert.Contains(model.DownChoices, c => c.Sku == "D1");
        Assert.Equal("D1", model.BuildRequest().Down.Sku);
    }

    [Fact]
    public async Task Reconfiguring_names_the_changes_as_updates_and_has_no_schedule_left_to_enable()
    {
        var model = await Reconfigure();
        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);

        Assert.Contains(model.Rows, r => r.Title.StartsWith("Application list") && r.StateText == "To update");
        Assert.Contains(model.Rows, r => r.Title == "Schedule office-up" && r.StateText == "Exists");
        Assert.Equal(3, model.Step);
        // Nothing to create: the schedule stays as it is, and Done waits only for the apply.
        Assert.False(model.NeedsSchedule);
        Assert.False(model.CanChangeSwitch);
        Assert.False(model.CanFinish);
    }

    [Fact]
    public async Task A_plan_and_apps_in_different_groups_stop_the_first_step()
    {
        var app = new App();
        await app.Inventory.RefreshAsync();
        var site = app.Inventory.Inventories[0].Apps[0];
        var elsewhere = site with { ResourceGroup = "another-group" };
        var model = new SetupViewModel(
            site, [site, elsewhere], First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) },
            app.Automation, new FakeSetupState(),
            new SetupApplier(new FakeWriter(), new FakeArm(), new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, NullLogger.Instance);
        await model.ShownAsync();

        Assert.Contains("different resource groups", model.ApplicationProblem());
    }
}

public sealed class SetupSelectionTests
{
    [Fact]
    public async Task A_combo_box_that_clears_its_selection_does_not_break_the_setup()
    {
        var app = new App();
        await app.Inventory.RefreshAsync();
        var apps = app.Inventory.Inventories[0].Apps;
        var model = new SetupViewModel(
            apps[0], apps, Sample.First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) },
            app.Automation, new FakeSetupStateForSelection(),
            new SetupApplier(new FakeWriter(), new FakeArm(), new FakeRunbook(), Microsoft.Extensions.Logging.Abstractions.NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await model.ShownAsync();
        var changed = new List<string?>();
        model.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var account = model.SelectedAccount;
        var up = model.SelectedUp;
        var down = model.SelectedDown;
        var other = model.SelectedOther;

        // What the window does when the list behind a combo box is replaced.
        model.SelectedAccount = null!;
        model.SelectedUp = null!;
        model.SelectedDown = null!;
        model.SelectedOther = null!;

        Assert.Same(account, model.SelectedAccount);
        Assert.Same(up, model.SelectedUp);
        Assert.Same(down, model.SelectedDown);
        Assert.Same(other, model.SelectedOther);
        Assert.False(model.CreatesAccount && !model.SelectedAccount.IsNew);
        // The boxes are told to show the old choice again.
        Assert.Contains(nameof(SetupViewModel.SelectedAccount), changed);
        Assert.Contains(nameof(SetupViewModel.SelectedUp), changed);
    }

    private sealed class FakeSetupStateForSelection : ISetupStateReader
    {
        public Task<SetupState> ReadAsync(SetupRequest request, SubscriptionInfo planSubscription, SubscriptionInfo automationSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SetupState(false, false, null, [], null, false, false, false, [], []));
    }
}

public sealed class SetupRefreshTests
{
    [Fact]
    public async Task Applying_and_enabling_tell_the_screens_to_read_azure_again()
    {
        var app = new App();
        await app.Inventory.RefreshAsync();
        var apps = app.Inventory.Inventories[0].Apps;
        var writer = new FakeWriter();
        var reader = new FakeArm()
            .Answer("/subscriptions/sub-1/providers/Microsoft.Automation", """{"registrationState":"Registered"}""")
            .Answer("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Automation/automationAccounts/my-automation", """{"identity":{"principalId":"identity-1"}}""")
            .Answer("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Automation/automationAccounts/my-automation/runbooks/Scale-Resources", """{"properties":{"state":"Published"}}""");
        var model = new SetupViewModel(
            apps[0], apps, Sample.First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) { PlanLocation = "eastus" } },
            app.Automation, new NoStateReader(),
            new SetupApplier(writer, reader, new FakeRunbook(), Microsoft.Extensions.Logging.Abstractions.NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await model.ShownAsync();
        model.SelectedAccount = model.Accounts.Single(a => a.IsNew);
        model.NewName = "my-automation";
        var changes = 0;
        model.AzureChanged += (_, _) => changes++;
        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);
        app.Confirm.Answer = true;

        Assert.Equal(0, changes);
        await model.ApplyChangesCommand.ExecuteAsync(null);

        Assert.Equal(1, changes);
    }

    private sealed class NoStateReader : ISetupStateReader
    {
        public Task<SetupState> ReadAsync(SetupRequest request, SubscriptionInfo planSubscription, SubscriptionInfo automationSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SetupState(false, false, null, [], null, false, false, false, [], []));
    }
}

public sealed class SetupMissingScheduleTests
{
    [Fact]
    public async Task A_plan_whose_schedule_was_never_created_gets_it_created_under_the_same_name()
    {
        var entry = new PlanEntry(
            "weekday", "Skip", "sub-1", "rg", "plan",
            [new SiteEntry("app-sub-1")], new TierEntry("B1", "Basic", 1), new TierEntry("F1", "Free"));
        var plan = new ManagedPlan("sub-1/rg/plan", "weekday", 2, entry);
        // The account lists the plan but has no weekday-up or weekday-down.
        var app = new App { ReadAutomation = r => new AutomationDetails(r, "identity-1", [], [], [], [], [], []) { Managed = [plan] } };
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        var apps = app.Inventory.Inventories[0].Apps;
        var account = app.Automation.Accounts.First(a => a.Reference.Subscription == Sample.First);
        var model = new SetupViewModel(
            apps[0], apps, Sample.First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) },
            app.Automation, new NoState(),
            new SetupApplier(new FakeWriter(), new FakeArm(), new FakeRunbook(), Microsoft.Extensions.Logging.Abstractions.NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            new ManagedSetup(account, plan));
        await model.ShownAsync();

        Assert.True(model.UsesNewSchedule);
        Assert.Equal("weekday", model.ScheduleName);
        Assert.True(model.ScheduleNameLocked);
        Assert.False(model.CanEditScheduleName);
        Assert.True(model.HasScheduleNote);
        Assert.Null(model.ScheduleProblem());

        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);

        Assert.Equal(2, model.Step);
        Assert.Empty(model.Blockers);
        Assert.Contains(model.Rows, r => r.Title == "Schedule weekday-up" && r.StateText == "To create");
        Assert.True(model.BuildRequest().Schedule.IsNew);
        Assert.True(model.BuildRequest().Schedule.IsNew);
    }

    private sealed class NoState : ISetupStateReader
    {
        public Task<SetupState> ReadAsync(SetupRequest request, SubscriptionInfo planSubscription, SubscriptionInfo automationSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SetupState(
                true, true, "identity-1",
                [
                    new RoleAssignmentInfo("identity-1", "ServicePrincipal", RoleRules.WebPlanContributor, "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan"),
                    new RoleAssignmentInfo("identity-1", "ServicePrincipal", RoleRules.WebsiteContributor, "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/sites/app-sub-1"),
                ],
                ScalerAppsFile.Parse(null).With(new PlanEntry(
                    "weekday", "Skip", "sub-1", "rg", "plan",
                    [new SiteEntry("app-sub-1")], new TierEntry("B1", "Basic", 1), new TierEntry("F1", "Free"))).ToJson(),
                true, true, true, [], []));
    }
}


public sealed class ScheduleSwitchTests
{
    private static ScheduleInfo Part(string name, bool enabled) =>
        new(name, enabled, "Week", 1, ["Monday"], null, null, "America/Mexico_City");

    private static ScheduleLink Link(string schedule, string runbook = "Scale-Resources") =>
        new("l-" + schedule, schedule, runbook, new Dictionary<string, string>());

    private static AutomationDetails Account(IReadOnlyList<ScheduleInfo> schedules, IReadOnlyList<ScheduleLink> links) =>
        new(new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto")), "identity-1", schedules, links, [], [], [], []);

    [Fact]
    public void The_state_follows_what_exists_is_linked_and_is_switched_on()
    {
        var links = new[] { Link("office-up"), Link("office-down") };

        Assert.Equal(ScheduleState.NotCreated, ScheduleStates.Of(Account([], []), "office"));
        Assert.Equal(ScheduleState.NotCreated, ScheduleStates.Of(Account([Part("office-up", true)], links), ""));
        Assert.Equal(ScheduleState.Incomplete, ScheduleStates.Of(Account([Part("office-up", true)], links), "office"));
        Assert.Equal(ScheduleState.Incomplete, ScheduleStates.Of(Account([Part("office-up", true), Part("office-down", true)], [Link("office-up")]), "office"));
        Assert.Equal(ScheduleState.Incomplete, ScheduleStates.Of(Account([Part("office-up", true), Part("office-down", true)], [Link("office-up"), Link("office-down", "Scale-AppServicePlan")]), "office"));
        Assert.Equal(ScheduleState.Off, ScheduleStates.Of(Account([Part("office-up", true), Part("office-down", false)], links), "office"));
        Assert.Equal(ScheduleState.On, ScheduleStates.Of(Account([Part("OFFICE-UP", true), Part("office-DOWN", true)], links), "office"));
    }

    [Fact]
    public async Task Switching_changes_both_parts_and_nothing_else()
    {
        var writer = new FakeWriter();
        var account = Account([Part("office-up", true), Part("office-down", true)], [Link("office-up"), Link("office-down")]);

        await new ScheduleSwitch(writer).SetEnabledAsync(account, "office", false);

        Assert.Equal(2, writer.Writes.Count);
        Assert.All(writer.Writes, w =>
        {
            Assert.Equal(HttpMethod.Patch, w.Method);
            Assert.Equal("""{"properties":{"isEnabled":false}}""", w.Body);
        });
        Assert.EndsWith("/schedules/office-up?api-version=2024-10-23", writer.Writes[0].Path);
        Assert.EndsWith("/schedules/office-down?api-version=2024-10-23", writer.Writes[1].Path);
    }

    [Fact]
    public async Task An_incomplete_schedule_is_not_switched()
    {
        var writer = new FakeWriter();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ScheduleSwitch(writer).SetEnabledAsync(Account([], []), "office", true));

        Assert.Empty(writer.Writes);
    }

    // ---- the Resources screen

    private sealed class FakeSwitch : IScheduleSwitch
    {
        public List<(string Schedule, bool Enabled)> Calls { get; } = [];

        public Exception? Failure { get; set; }

        public Task SetEnabledAsync(AutomationDetails account, string schedule, bool enabled, CancellationToken cancellationToken = default)
        {
            Calls.Add((schedule, enabled));
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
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

    private static async Task<(ResourcesViewModel Model, FakeSwitch Switch, FakeConfirm Confirm)> Rig(bool up, bool down)
    {
        var entry = new PlanEntry(
            "office", "Skip", "sub-1", "rg", "plan",
            [new SiteEntry("app-sub-1")], new TierEntry("B1", "Basic", 1), new TierEntry("F1", "Free"));
        var plan = new ManagedPlan("sub-1/rg/plan", "office", 2, entry);
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First
                ? new AutomationDetails(r, "identity-1", [Part("office-up", up), Part("office-down", down)], [Link("office-up"), Link("office-down")], [], [], [], []) { Managed = [plan] }
                : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        var fake = new FakeSwitch();
        var model = new ResourcesViewModel(app.Inventory, new NoDetails(), new NoSetup(), app.Automation, app.Navigator, fake, app.Confirm);
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        return (model, fake, app.Confirm);
    }

    [Fact]
    public async Task The_row_says_whether_the_schedule_is_on_and_offers_the_opposite()
    {
        var on = (await Rig(true, true)).Model.Apps.First(a => a.App.SubscriptionId == "sub-1");
        var off = (await Rig(false, true)).Model.Apps.First(a => a.App.SubscriptionId == "sub-1");

        Assert.Equal("Schedule office: on", on.AutomationText);
        Assert.Equal("Disable", on.SwitchText);
        Assert.True(on.CanSwitch);
        Assert.Equal("Schedule office: off", off.AutomationText);
        Assert.Equal("Enable", off.SwitchText);
    }

    [Fact]
    public async Task Only_a_version_2_plan_shows_the_switch()
    {
        var (model, _, _) = await Rig(true, true);

        Assert.True(model.Apps.First(a => a.App.SubscriptionId == "sub-1").ShowsSwitch);
        Assert.False(model.Apps.First(a => a.App.SubscriptionId == "sub-2").ShowsSwitch);
    }

    [Fact]
    public async Task Disabling_asks_first_and_says_the_plan_stays_on_its_tier()
    {
        var (model, fake, confirm) = await Rig(true, true);
        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");
        confirm.Answer = false;

        await model.SwitchScheduleCommand.ExecuteAsync(row);

        Assert.Empty(fake.Calls);
        var asked = Assert.Single(confirm.Asked);
        Assert.Contains("stays on the tier", asked.Replace("stay on the tier", "stays on the tier"));
        Assert.Contains("plan on", asked);

        confirm.Answer = true;
        await model.SwitchScheduleCommand.ExecuteAsync(row);

        Assert.Equal([("office", false)], fake.Calls);
    }

    [Fact]
    public async Task Enabling_switches_it_on_after_the_yes()
    {
        var (model, fake, confirm) = await Rig(false, false);
        confirm.Answer = true;

        await model.SwitchScheduleCommand.ExecuteAsync(model.Apps.First(a => a.App.SubscriptionId == "sub-1"));

        Assert.Equal([("office", true)], fake.Calls);
    }

    [Fact]
    public async Task A_refused_switch_is_shown_in_the_problems()
    {
        var (model, fake, confirm) = await Rig(true, true);
        confirm.Answer = true;
        fake.Failure = new ArmRequestException(403, "AuthorizationFailed", "no");

        await model.SwitchScheduleCommand.ExecuteAsync(model.Apps.First(a => a.App.SubscriptionId == "sub-1"));

        Assert.Contains(model.Problems, p => p.Contains("could not be switched") && p.Contains("AuthorizationFailed"));
    }
}
