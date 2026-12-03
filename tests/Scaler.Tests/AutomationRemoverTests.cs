using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class AutomationRemoverTests
{
    private const string Root = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Automation/automationAccounts/auto";
    private const string PlanScope = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan";
    private const string SiteScope = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/sites/app-a";

    private static PlanEntry Entry(string plan = "plan", string schedule = "office", params string[] sites) => new(
        schedule, "Skip", "sub-1", "rg", plan, [.. (sites.Length == 0 ? ["app-a"] : sites).Select(s => new SiteEntry(s))],
        new TierEntry("B1", "Basic", 1), new TierEntry("F1", "Free"));

    private static ScheduleInfo Part(string name) => new(name, true, "Week", 1, ["Monday"], null, null, "America/Mexico_City");

    private static ScheduleLink Link(string id, string schedule, string runbook = "Scale-Resources") =>
        new(id, schedule, runbook, new Dictionary<string, string>());

    private static AutomationDetails Account(params ManagedPlan[] managed) => new(
        new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto")),
        "identity-1",
        [Part("office-up"), Part("office-down"), Part("other-up")],
        [Link("l1", "office-up"), Link("l2", "office-down"), Link("l3", "other-up", "Scale-AppServicePlan")],
        [], [], [], [])
    {
        Managed = managed,
    };

    private static ManagedPlan Managed(PlanEntry entry) => new(entry.Key, entry.Schedule, 2, entry);

    private static string Scheduled(params string[] runbooks) =>
        JsonSerializer.Serialize(new
        {
            value = runbooks.Select((r, i) => new { properties = new { jobScheduleId = $"l{i}", schedule = new { name = $"s{i}" }, runbook = new { name = r } } }),
        });

    private static FakeArm Reader(string apps, params string[] otherRunbooks) => new FakeArm()
        .Answer($"{Root}/jobSchedules", Scheduled(["Scale-Resources", "Scale-Resources", .. otherRunbooks]))
        .Answer($"{Root}/variables/ScalerApps", "{\"properties\":{\"value\":" + JsonSerializer.Serialize(JsonSerializer.Serialize(apps)) + "}}")
        .Answer($"{PlanScope}/providers/Microsoft.Authorization/roleAssignments", """
            {"value":[
              {"id":"/x/plan-role","properties":{"principalId":"identity-1","principalType":"ServicePrincipal","roleDefinitionId":"/x/2cc479cb-7b4d-49a8-b449-8c00fd0f0a4b","scope":"/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan"}},
              {"id":"/x/someone","properties":{"principalId":"someone-else","principalType":"User","roleDefinitionId":"/x/2cc479cb-7b4d-49a8-b449-8c00fd0f0a4b","scope":"/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan"}},
              {"id":"/x/inherited","properties":{"principalId":"identity-1","principalType":"ServicePrincipal","roleDefinitionId":"/x/b24988ac-6180-42a0-ab88-20f7382dd24c","scope":"/subscriptions/sub-1/resourceGroups/rg"}}
            ]}
            """)
        .Answer($"{SiteScope}/providers/Microsoft.Authorization/roleAssignments", """
            {"value":[{"id":"/x/site-role","properties":{"principalId":"identity-1","principalType":"ServicePrincipal","roleDefinitionId":"/x/de139f84-1756-47ae-9be6-808fbbe84772","scope":"/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/sites/app-a"}}]}
            """);

    private static string Apps(params PlanEntry[] entries)
    {
        var file = ScalerAppsFile.Parse(null);
        foreach (var e in entries)
        {
            file = file.With(e);
        }

        return file.ToJson();
    }

    private static Task<RemovalPlan> Plan(FakeArm reader, AutomationDetails account, ManagedPlan plan) =>
        new AutomationRemover(reader, new FakeWriter(), NullLogger<AutomationRemover>.Instance).PlanAsync(account, plan, Sample.First);

    [Fact]
    public void Without_drops_only_that_plan_and_keeps_unknown_types()
    {
        var text = ScalerAppsFile.Parse("""{"Version":2,"Resources":[{"Type":"SqlDatabase","Schedule":"x"}]}""").With(Entry()).With(Entry("second")).ToJson();

        var kept = ScalerAppsFile.Parse(ScalerAppsFile.Parse(text).Without("SUB-1/rg/plan").ToJson());

        Assert.Equal(["second"], kept.Plans.Select(p => p.Plan));
        Assert.Contains("SqlDatabase", kept.ToJson());
        // The original is unchanged.
        Assert.Equal(2, ScalerAppsFile.Parse(text).Plans.Count());
    }

    [Fact]
    public async Task The_last_plan_on_a_schedule_takes_its_links_and_schedules_with_it()
    {
        var entry = Entry();
        var plan = await Plan(Reader(Apps(entry)), Account(Managed(entry)), Managed(entry));

        Assert.True(plan.LastOnSchedule);
        Assert.Equal(
            [RemovalKind.Link, RemovalKind.Link, RemovalKind.Schedule, RemovalKind.Schedule, RemovalKind.AppsVariable, RemovalKind.Role, RemovalKind.Role],
            plan.Steps.Select(s => s.Kind));
        Assert.Equal([$"{Root}/jobSchedules/l1?api-version=2024-10-23", $"{Root}/jobSchedules/l2?api-version=2024-10-23"], plan.Steps.Take(2).Select(s => s.Path));
        Assert.Equal([$"{Root}/schedules/office-up?api-version=2024-10-23", $"{Root}/schedules/office-down?api-version=2024-10-23"], plan.Steps.Skip(2).Take(2).Select(s => s.Path));
        Assert.DoesNotContain(plan.Steps, s => s.Path.Contains("other-up") || s.Path.Contains("l3"));
        Assert.Empty(ScalerAppsFile.Parse(plan.AppsJson).Plans);
    }

    [Fact]
    public async Task A_schedule_other_plans_use_stays()
    {
        var first = Entry();
        var second = Entry("second");
        var plan = await Plan(Reader(Apps(first, second)), Account(Managed(first), Managed(second)), Managed(first));

        Assert.False(plan.LastOnSchedule);
        Assert.DoesNotContain(plan.Steps, s => s.Kind is RemovalKind.Link or RemovalKind.Schedule);
        Assert.Equal(["second"], ScalerAppsFile.Parse(plan.AppsJson).Plans.Select(p => p.Plan));
    }

    [Fact]
    public async Task Only_the_roles_the_app_granted_on_exactly_those_resources_are_deleted()
    {
        var entry = Entry();
        var plan = await Plan(Reader(Apps(entry)), Account(Managed(entry)), Managed(entry));

        var roles = plan.Steps.Where(s => s.Kind == RemovalKind.Role).ToList();

        Assert.Equal(["/x/plan-role?api-version=2022-04-01", "/x/site-role?api-version=2022-04-01"], roles.Select(r => r.Path));
        Assert.Equal(["Role: Web Plan Contributor on plan", "Role: Website Contributor on app-a"], roles.Select(r => r.Title));
        Assert.Empty(plan.KeptRolesNote);
    }

    [Fact]
    public async Task The_roles_stay_while_another_runbook_is_scheduled_in_the_account()
    {
        var entry = Entry();
        var plan = await Plan(Reader(Apps(entry), "Scale-AppServicePlan", "Scale-AppServicePlan"), Account(Managed(entry)), Managed(entry));

        Assert.DoesNotContain(plan.Steps, s => s.Kind == RemovalKind.Role);
        // Everything of the app's own still goes.
        Assert.Contains(plan.Steps, s => s.Kind == RemovalKind.AppsVariable);
        Assert.Equal(2, plan.Steps.Count(s => s.Kind == RemovalKind.Schedule));
        Assert.Contains("Web Plan Contributor on plan, Website Contributor on app-a", plan.KeptRolesNote);
        Assert.Contains("a schedule for Scale-AppServicePlan, which", plan.KeptRolesNote);
    }

    [Fact]
    public async Task A_plan_that_cannot_tell_what_else_is_scheduled_is_not_made()
    {
        var entry = Entry();
        var reader = Reader(Apps(entry)).Fail($"{Root}/jobSchedules", new ArmRequestException(403, "AuthorizationFailed", "no"));

        await Assert.ThrowsAsync<ArmRequestException>(() => Plan(reader, Account(Managed(entry)), Managed(entry)));
    }

    [Fact]
    public async Task A_plan_in_the_list_of_version_1_or_without_an_entry_cannot_be_removed_here()
    {
        var v1 = new ManagedPlan("sub-1/rg/plan", "", 1, null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Plan(Reader(""), Account(v1), v1));
    }

    [Fact]
    public async Task Removing_writes_in_order_and_puts_the_new_list_without_the_plan()
    {
        var entry = Entry();
        var remover = Writer(out var writer);
        var plan = await new AutomationRemover(Reader(Apps(entry)), writer, NullLogger<AutomationRemover>.Instance)
            .PlanAsync(Account(Managed(entry)), Managed(entry), Sample.First);

        var outcome = await remover(plan);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(plan.Steps.Count, writer.Writes.Count);
        Assert.Equal(
            [HttpMethod.Delete, HttpMethod.Delete, HttpMethod.Delete, HttpMethod.Delete, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Delete],
            writer.Writes.Select(w => w.Method));
        using var variable = JsonDocument.Parse(writer.Writes[4].Body!);
        var value = JsonSerializer.Deserialize<string>(variable.RootElement.GetProperty("properties").GetProperty("value").GetString()!);
        Assert.Empty(ScalerAppsFile.Parse(value).Plans);
    }

    [Fact]
    public async Task A_resource_that_is_already_gone_is_fine_and_another_failure_stops_there()
    {
        var entry = Entry();
        var gone = new FakeWriter().Fail("schedules/office-up", new ArmRequestException(404, "NotFound", "gone"));
        var plan = await new AutomationRemover(Reader(Apps(entry)), gone, NullLogger<AutomationRemover>.Instance)
            .PlanAsync(Account(Managed(entry)), Managed(entry), Sample.First);
        Assert.True((await new AutomationRemover(Reader(Apps(entry)), gone, NullLogger<AutomationRemover>.Instance).RemoveAsync(plan)).Succeeded);

        var refused = new FakeWriter().Fail("variables/ScalerApps", new ArmRequestException(403, "AuthorizationFailed", "no"));
        var outcome = await new AutomationRemover(Reader(Apps(entry)), refused, NullLogger<AutomationRemover>.Instance).RemoveAsync(plan);

        Assert.False(outcome.Succeeded);
        Assert.Contains("ScalerApps", outcome.Message);
        Assert.Contains("AuthorizationFailed", outcome.Message);
        // Nothing after the failed step, so the roles stay while the plan is still listed.
        Assert.DoesNotContain(refused.Writes, w => w.Path.Contains("/x/"));
    }

    private static Func<RemovalPlan, Task<SetupOutcome>> Writer(out FakeWriter writer)
    {
        var fake = new FakeWriter();
        writer = fake;
        return plan => new AutomationRemover(new FakeArm(), fake, NullLogger<AutomationRemover>.Instance).RemoveAsync(plan);
    }

    // ---- the Resources screen

    private sealed class FakeRemover : IAutomationRemover
    {
        public RemovalPlan? Removed { get; private set; }

        public Exception? PlanFailure { get; set; }

        public string KeptRolesNote { get; set; } = "";

        public SetupOutcome Outcome { get; set; } = new(true, "");

        public Task<RemovalPlan> PlanAsync(AutomationDetails account, ManagedPlan plan, SubscriptionInfo planSubscription, CancellationToken cancellationToken = default) =>
            PlanFailure is not null
                ? Task.FromException<RemovalPlan>(PlanFailure)
                : Task.FromResult(new RemovalPlan(plan, account, [new RemovalStep(RemovalKind.Role, "Role: Web Plan Contributor on plan", "/x", planSubscription)], "{}", true, KeptRolesNote));

        public Task<SetupOutcome> RemoveAsync(RemovalPlan plan, CancellationToken cancellationToken = default)
        {
            Removed = plan;
            return Task.FromResult(Outcome);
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

    private static async Task<(ResourcesViewModel Model, FakeRemover Remover, FakeConfirm Confirm)> Rig()
    {
        var entry = Entry();
        var plan = Managed(entry);
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First
                ? new AutomationDetails(r, "identity-1", [], [], [], [], [], []) { Managed = [plan] }
                : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        var remover = new FakeRemover();
        var model = new ResourcesViewModel(app.Inventory, new NoDetails(), new NoSetup(), app.Automation, app.Navigator, null, app.Confirm, remover);
        await app.Inventory.RefreshAsync();
        await app.Automation.WhenIdleAsync();
        return (model, remover, app.Confirm);
    }

    [Fact]
    public async Task Removing_asks_first_and_says_what_stays()
    {
        var (model, remover, confirm) = await Rig();
        var row = model.Apps.First(a => a.App.SubscriptionId == "sub-1");
        confirm.Answer = false;

        await model.RemoveAutomationCommand.ExecuteAsync(row);

        Assert.Null(remover.Removed);
        var asked = Assert.Single(confirm.Asked);
        Assert.Contains("Role: Web Plan Contributor on plan", asked);
        Assert.Contains("stays on", asked);
        Assert.Contains("Automation account stays", asked);

        confirm.Answer = true;
        await model.RemoveAutomationCommand.ExecuteAsync(row);

        Assert.NotNull(remover.Removed);
    }

    [Fact]
    public async Task The_question_says_which_roles_stay()
    {
        var (model, remover, confirm) = await Rig();
        remover.KeptRolesNote = "These roles stay: Web Plan Contributor on plan.";

        await model.RemoveAutomationCommand.ExecuteAsync(model.Apps.First(a => a.App.SubscriptionId == "sub-1"));

        Assert.Contains("These roles stay", Assert.Single(confirm.Asked));
    }

    [Fact]
    public async Task A_partly_removed_automation_is_reported()
    {
        var (model, remover, confirm) = await Rig();
        confirm.Answer = true;
        remover.Outcome = new SetupOutcome(false, "Role: x: refused");

        await model.RemoveAutomationCommand.ExecuteAsync(model.Apps.First(a => a.App.SubscriptionId == "sub-1"));

        Assert.Contains(model.Problems, p => p.Contains("only partly removed") && p.Contains("refused"));
    }

    [Fact]
    public async Task A_plan_that_cannot_be_read_is_reported_and_nothing_is_asked()
    {
        var (model, remover, confirm) = await Rig();
        remover.PlanFailure = new ArmRequestException(403, "AuthorizationFailed", "no");

        await model.RemoveAutomationCommand.ExecuteAsync(model.Apps.First(a => a.App.SubscriptionId == "sub-1"));

        Assert.Empty(confirm.Asked);
        Assert.Contains(model.Problems, p => p.Contains("could not be read"));
    }
}
