using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class ScheduleMoveTests
{
    private const string Root = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Automation/automationAccounts/my-automation";

    private static PlanEntry Entry(string plan, string schedule) => new(
        schedule, "Skip", "sub-1", "rg", plan, [new SiteEntry("my-app")], new TierEntry("B1", "Basic", 1), new TierEntry("F1", "Free"));

    private static SetupRequest Request(string schedule, bool isNew, bool moves) => new(
        "sub-1", "rg", "plan", ["my-app"], [new SiteEntry("my-app")],
        new AutomationTarget("sub-1", "rg", "my-automation", "eastus"),
        new ScheduleRequest(schedule, isNew, isNew ? [DayOfWeek.Monday] : [], new TimeOnly(7, 0), new TimeOnly(21, 0), "America/Mexico_City"),
        new TierEntry("B1", "Basic", 1), new TierEntry("F1", "Free"), "Skip", moves);

    private static ScheduleInfo Part(string name, bool enabled = true) =>
        new(name, enabled, "Week", 1, ["Monday"], null, null, "America/Mexico_City");

    private static ScheduleLink Link(string schedule) =>
        new("l-" + schedule, schedule, "Scale-Resources", new Dictionary<string, string>());

    private static SetupState State(string apps, bool oldOn = true, bool newExists = true) => new(
        true, true, "identity-1",
        [
            new RoleAssignmentInfo("identity-1", "ServicePrincipal", RoleRules.WebPlanContributor, "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan"),
            new RoleAssignmentInfo("identity-1", "ServicePrincipal", RoleRules.WebsiteContributor, "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/sites/my-app"),
        ],
        apps, true, true, true,
        [Part("old-up", oldOn), Part("old-down", oldOn), .. newExists ? new[] { Part("new-up"), Part("new-down") } : []],
        [Link("old-up"), Link("old-down"), .. newExists ? new[] { Link("new-up"), Link("new-down") } : []]);

    private static string Apps(params PlanEntry[] entries)
    {
        var file = ScalerAppsFile.Parse(null);
        foreach (var e in entries)
        {
            file = file.With(e);
        }

        return file.ToJson();
    }

    private static ChangeState? StateOf(SetupPlan plan, ChangeKind kind) =>
        plan.Changes.FirstOrDefault(c => c.Kind == kind)?.State;

    [Fact]
    public void Moving_to_another_existing_schedule_is_allowed_and_the_emptied_one_is_switched_off()
    {
        var plan = SetupPlanner.Build(Request("new", false, true), State(Apps(Entry("plan", "old"))));

        Assert.True(plan.CanApply);
        Assert.Contains("moves from the schedule 'old' to 'new'", plan.Changes.Single(c => c.Kind == ChangeKind.AppsVariable).Note);
        var off = plan.Changes.Single(c => c.Kind == ChangeKind.ScheduleOff);
        Assert.Equal("old", off.Reference);
        Assert.Equal(ChangeState.Update, off.State);
        Assert.True(off.WritesAzure);
        Assert.Equal("new", ScalerAppsFile.Parse(plan.AppsJson).Plans.Single().Schedule);
    }

    [Fact]
    public void The_old_schedule_stays_on_when_another_plan_still_uses_it()
    {
        var apps = Apps(Entry("plan", "old"), Entry("other", "old"));

        var plan = SetupPlanner.Build(Request("new", false, true), State(apps));

        Assert.True(plan.CanApply);
        Assert.Null(StateOf(plan, ChangeKind.ScheduleOff));
    }

    [Fact]
    public void An_old_schedule_that_is_already_off_needs_no_switching()
    {
        var plan = SetupPlanner.Build(Request("new", false, true), State(Apps(Entry("plan", "old")), oldOn: false));

        Assert.True(plan.CanApply);
        Assert.Null(StateOf(plan, ChangeKind.ScheduleOff));
    }

    [Fact]
    public void Without_asking_to_move_a_plan_on_another_schedule_is_still_refused()
    {
        var plan = SetupPlanner.Build(Request("new", false, false), State(Apps(Entry("plan", "old"))));

        Assert.False(plan.CanApply);
        Assert.Contains("old", Assert.Single(plan.Blockers));
        Assert.Null(StateOf(plan, ChangeKind.ScheduleOff));
    }

    [Fact]
    public void Moving_to_a_new_schedule_creates_it_after_the_tests_and_still_switches_the_old_one_off()
    {
        var plan = SetupPlanner.Build(Request("fresh", true, true), State(Apps(Entry("plan", "old"))));

        Assert.True(plan.CanApply);
        Assert.Equal(4, plan.Changes.Count(c => c.Kind is ChangeKind.Schedule or ChangeKind.ScheduleLink && c.State == ChangeState.Create));
        Assert.NotNull(StateOf(plan, ChangeKind.ScheduleOff));
    }

    [Fact]
    public void A_plan_staying_on_its_schedule_is_not_a_move()
    {
        var plan = SetupPlanner.Build(Request("old", false, true), State(Apps(Entry("plan", "old"))));

        Assert.True(plan.CanApply);
        Assert.Null(StateOf(plan, ChangeKind.ScheduleOff));
        Assert.DoesNotContain("moves", plan.Changes.Single(c => c.Kind == ChangeKind.AppsVariable).Note);
    }

    [Fact]
    public void A_new_schedule_whose_name_is_taken_is_refused()
    {
        var plan = SetupPlanner.Build(Request("new", true, false), State(Apps()));

        Assert.False(plan.CanApply);
        Assert.Contains("new-up and new-down", Assert.Single(plan.Blockers));
    }

    // ---- applying

    [Fact]
    public async Task Switching_the_old_schedule_off_patches_both_parts_and_a_missing_one_is_fine()
    {
        var plan = SetupPlanner.Build(Request("new", false, true), State(Apps(Entry("plan", "old"))));
        var writer = new FakeWriter().Fail("old-down", new ArmRequestException(404, "NotFound", "gone"));
        var reader = new FakeArm()
            .Answer("/subscriptions/sub-1/providers/Microsoft.Automation", """{"registrationState":"Registered"}""")
            .Answer(Root, """{"location":"eastus","identity":{"principalId":"identity-1"}}""")
            .Answer($"{Root}/runbooks/Scale-Resources", """{"properties":{"state":"Published"}}""");

        var outcome = await new SetupApplier(writer, reader, new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask)
            .ApplyAsync(SetupConfirmation.Confirm(plan), Sample.First, Sample.First);

        Assert.True(outcome.Succeeded, outcome.Message);
        var patches = writer.Writes.Where(w => w.Method == HttpMethod.Patch).ToList();
        Assert.Equal(2, patches.Count);
        Assert.EndsWith("/schedules/old-up?api-version=2024-10-23", patches[0].Path);
        Assert.EndsWith("/schedules/old-down?api-version=2024-10-23", patches[1].Path);
        Assert.Equal("""{"properties":{"isEnabled":false}}""", patches[0].Body);
        // The plan moves first, then the old schedule is switched off.
        Assert.True(writer.Writes.FindIndex(w => w.Path.Contains("variables/ScalerApps")) < writer.Writes.FindIndex(w => w.Method == HttpMethod.Patch));
    }

    // ---- the screen

    private sealed class FakeState(SetupState state) : ISetupStateReader
    {
        public Task<SetupState> ReadAsync(SetupRequest request, SubscriptionInfo planSubscription, SubscriptionInfo automationSubscription, CancellationToken cancellationToken = default) =>
            Task.FromResult(state);
    }

    private static async Task<SetupViewModel> Reconfigure()
    {
        var entry = Entry("plan", "old");
        var plan = new ManagedPlan(entry.Key, "old", 2, entry);
        var schedules = new[]
        {
            new ScheduleInfo("old-up", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City"),
            new ScheduleInfo("old-down", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City"),
            new ScheduleInfo("new-up", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City"),
            new ScheduleInfo("new-down", true, "Week", 1, ["Monday"], null, new DateTimeOffset(2026, 12, 2, 20, 0, 0, TimeSpan.FromHours(-6)), "America/Mexico_City"),
        };
        var app = new App { ReadAutomation = r => new AutomationDetails(r, "identity-1", schedules, [], [], [], [], []) { Managed = [plan] } };
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        var apps = app.Inventory.Inventories[0].Apps;
        var account = app.Automation.Accounts.First(a => a.Reference.Subscription == Sample.First);
        var model = new SetupViewModel(
            apps[0], apps, Sample.First,
            new FakeDetailsReader { App = _ => new AppDetails("/s", "/p", true, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], []) },
            app.Automation, new FakeState(State(Apps(entry))),
            new SetupApplier(new FakeWriter(), new FakeArm(), new FakeRunbook(), NullLogger<SetupApplier>.Instance, (_, _) => Task.CompletedTask),
            app.Confirm, app.Navigator, NullLogger.Instance, new ManagedSetup(account, plan));
        await model.ShownAsync();
        return model;
    }

    [Fact]
    public async Task The_schedule_can_be_changed_when_reconfiguring_and_the_move_is_explained()
    {
        var model = await Reconfigure();

        Assert.True(model.CanChooseSchedule);
        Assert.Equal(["old", "new"], model.ExistingSchedules.Select(s => s.Name).Order(StringComparer.Ordinal).Reverse());
        Assert.Equal("old", model.SelectedExisting!.Name);
        Assert.False(model.IsMoving);
        Assert.False(model.HasMoveNote);

        model.SelectedExisting = model.ExistingSchedules.Single(s => s.Name == "new");

        Assert.True(model.IsMoving);
        Assert.True(model.HasMoveNote);
        Assert.Contains("from the schedule 'old' to 'new'", model.MoveNote);
        Assert.True(model.BuildRequest().MovesSchedule);
        Assert.Equal("new", model.BuildRequest().Schedule.Name);
    }

    [Fact]
    public async Task Creating_a_schedule_under_another_name_is_a_move_too()
    {
        var model = await Reconfigure();
        model.UsesNewSchedule = true;
        model.ScheduleName = "evening";

        Assert.True(model.IsMoving);
        Assert.True(model.BuildRequest().MovesSchedule);
        Assert.True(model.BuildRequest().Schedule.IsNew);

        model.ScheduleName = "OLD";
        Assert.False(model.IsMoving);
    }

    [Fact]
    public async Task Moving_shows_the_switch_off_in_the_review()
    {
        var model = await Reconfigure();
        model.SelectedExisting = model.ExistingSchedules.Single(s => s.Name == "new");

        await model.GoNextCommand.ExecuteAsync(null);
        await model.GoNextCommand.ExecuteAsync(null);

        Assert.Equal(2, model.Step);
        Assert.Contains(model.Rows, r => r.Title == "Switch off the schedule old" && r.StateText == "To update");
        Assert.Empty(model.Blockers);
    }
}

public sealed class NotInListTests
{
    [Fact]
    public void An_app_missing_from_its_plans_entry_is_flagged()
    {
        var entry = new PlanEntry("office", "Skip", "sub-1", "rg", "plan", [new SiteEntry("listed")], new TierEntry("B1", "Basic"), new TierEntry("F1", "Free"));
        var managed = new ManagedPlan(entry.Key, "office", 2, entry);
        AppServiceInfo App(string name) => new("sub-1", "rg", name, "plan", "F1 Free", 2, "Running", "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan");

        var listed = new AppRow(App("LISTED"), "you", managed, null, ScheduleState.On);
        var joined = new AppRow(App("joined"), "you", managed, null, ScheduleState.On);

        Assert.False(listed.NotInList);
        Assert.Equal("Schedule office: on", listed.AutomationText);
        Assert.True(joined.NotInList);
        Assert.Equal("Schedule office: on (this app is not in the list)", joined.AutomationText);
        Assert.False(new AppRow(App("x"), "you").NotInList);
    }
}
