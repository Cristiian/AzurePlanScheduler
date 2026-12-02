using Scaler.Core.Cloud;
using Scaler.Core.Setup;

namespace Scaler.Tests;

public sealed class SetupStateReaderTests
{
    private const string Provider = "/subscriptions/sub-1/providers/Microsoft.Automation";
    private const string Account = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Automation/automationAccounts/my-automation";
    private const string PlanId = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/serverfarms/my-app-plan";
    private const string SiteId = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/sites/my-app";
    private const string Roles = "/providers/Microsoft.Authorization/roleAssignments";

    private static SetupRequest Request() => new(
        "sub-1", "my-app-rg", "my-app-plan",
        ["my-app"], [new SiteEntry("my-app")],
        new AutomationTarget("sub-1", "my-app-rg", "my-automation", "eastus"),
        new ScheduleRequest("weekday", true, [DayOfWeek.Monday], new TimeOnly(7, 0), new TimeOnly(21, 0), "America/Mexico_City"),
        new TierEntry("B1", "Basic"),
        new TierEntry("F1", "Free"));

    private static Task<SetupState> Read(FakeArm arm, AutomationDetails? details = null) =>
        new SetupStateReader(arm, new FakeAutomation(details)).ReadAsync(Request(), Sample.First, Sample.First);

    private static FakeArm Existing() => new FakeArm()
        .Answer(Provider, """{"registrationState":"Registered"}""")
        .Answer(Account, """{"identity":{"principalId":"identity-1"}}""")
        .Answer($"{Account}/variables/ScalerApps", """{"properties":{"value":"\"{\\\"Version\\\":2,\\\"Resources\\\":[]}\""}}""")
        .Answer($"{Account}/variables/ScalerState", """{"properties":{"value":"\"{}\""}}""")
        .Answer($"{Account}/runtimeEnvironments/PowerShell-7.6", """{"name":"PowerShell-7.6"}""")
        .Answer($"{Account}/runbooks/Scale-Resources", """{"name":"Scale-Resources"}""")
        .Answer($"{PlanId}{Roles}", """
            {"value":[
              {"properties":{"principalId":"identity-1","principalType":"ServicePrincipal","roleDefinitionId":"/x/2cc479cb-7b4d-49a8-b449-8c00fd0f0a4b","scope":"/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/serverfarms/my-app-plan"}},
              {"properties":{"principalId":"someone-else","principalType":"User","roleDefinitionId":"/x/owner","scope":"/subscriptions/sub-1"}}
            ]}
            """)
        .Answer($"{SiteId}{Roles}", """{"value":[]}""");

    [Fact]
    public async Task Nothing_exists_when_the_provider_is_not_registered()
    {
        var arm = new FakeArm().Answer(Provider, """{"registrationState":"NotRegistered"}""");

        var state = await Read(arm);

        Assert.False(state.ProviderRegistered);
        Assert.False(state.AccountExists);
        Assert.Null(state.ScalerAppsText);
        Assert.Equal(ChangeState.Create, SetupPlanner.Build(Request(), state).Changes.Single(c => c.Kind == ChangeKind.RegisterProvider).State);
    }

    [Fact]
    public async Task A_missing_account_is_reported_as_absent()
    {
        var arm = new FakeArm().Answer(Provider, """{"registrationState":"Registered"}""");

        var state = await Read(arm);

        Assert.True(state.ProviderRegistered);
        Assert.False(state.AccountExists);
    }

    [Fact]
    public async Task An_existing_account_is_read_with_its_variables_roles_and_runbook()
    {
        var details = new AutomationDetails(
            new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "my-app-rg", "my-automation")),
            "identity-1",
            [new ScheduleInfo("weekday-up", true, "Week", 1, ["Monday"], null, null, "America/Mexico_City")],
            [new ScheduleLink("l1", "weekday-up", "Scale-Resources", new Dictionary<string, string>())],
            [], [], [], []);

        var state = await Read(Existing(), details);

        Assert.True(state.AccountExists);
        Assert.Equal("identity-1", state.PrincipalId);
        Assert.Equal("""{"Version":2,"Resources":[]}""", state.ScalerAppsText);
        Assert.True(state.StateVariableExists);
        Assert.True(state.RuntimeEnvironmentExists);
        Assert.True(state.RunbookExists);
        Assert.Single(state.Schedules);
        Assert.Single(state.Links);
        // Only the identity's own assignments are kept.
        var assignment = Assert.Single(state.Assignments);
        Assert.Equal("identity-1", assignment.PrincipalId);
    }

    [Fact]
    public async Task What_is_not_there_is_not_an_error()
    {
        var arm = new FakeArm()
            .Answer(Provider, """{"registrationState":"Registered"}""")
            .Answer(Account, """{"identity":{"principalId":"identity-1"}}""")
            .Answer($"{PlanId}{Roles}", """{"value":[]}""")
            .Answer($"{SiteId}{Roles}", """{"value":[]}""");

        var state = await Read(arm);

        Assert.True(state.AccountExists);
        Assert.Null(state.ScalerAppsText);
        Assert.False(state.StateVariableExists);
        Assert.False(state.RuntimeEnvironmentExists);
        Assert.False(state.RunbookExists);
    }

    [Fact]
    public async Task Something_that_cannot_be_read_stops_the_setup_instead_of_looking_absent()
    {
        var arm = Existing().Fail($"{Account}/variables/ScalerApps", new ArmRequestException(403, "AuthorizationFailed", "no"));

        var error = await Assert.ThrowsAsync<SetupStateException>(() => Read(arm));

        Assert.Contains("ScalerApps", error.Message);
    }

    [Fact]
    public async Task Unreadable_automation_details_stop_the_setup()
    {
        var details = new AutomationDetails(
            new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "my-app-rg", "my-automation")),
            "identity-1", [], [], [], [], [], ["my-automation: schedules could not be read: no permission."]);

        var error = await Assert.ThrowsAsync<SetupStateException>(() => Read(Existing(), details));

        Assert.Contains("schedules", error.Message);
    }

    private sealed class FakeAutomation(AutomationDetails? details) : IAutomationReader
    {
        public Task<AutomationDetails> ReadAsync(AutomationRef account, CancellationToken cancellationToken = default) =>
            Task.FromResult(details ?? new AutomationDetails(account, null, [], [], [], [], [], []));
    }
}

public sealed class PermissionTests
{
    private static System.Text.Json.JsonElement Answer(string json) => Sample.Json(json);

    [Theory]
    [InlineData("""{"value":[{"actions":["*"],"notActions":[]}]}""", true)]
    [InlineData("""{"value":[{"actions":["Microsoft.Authorization/*"],"notActions":[]}]}""", true)]
    [InlineData("""{"value":[{"actions":["Microsoft.Authorization/roleAssignments/write"],"notActions":[]}]}""", true)]
    [InlineData("""{"value":[{"actions":["microsoft.authorization/roleassignments/WRITE"],"notActions":[]}]}""", true)]
    // Contributor: everything except what changes who has access.
    [InlineData("""{"value":[{"actions":["*"],"notActions":["Microsoft.Authorization/*/Delete","Microsoft.Authorization/*/Write","Microsoft.Authorization/elevateAccess/Action"]}]}""", false)]
    [InlineData("""{"value":[{"actions":["Microsoft.Web/*"],"notActions":[]}]}""", false)]
    [InlineData("""{"value":[]}""", false)]
    // One entry that allows it is enough, even if another excludes it.
    [InlineData("""{"value":[{"actions":["*"],"notActions":["Microsoft.Authorization/*/Write"]},{"actions":["Microsoft.Authorization/roleAssignments/*"],"notActions":[]}]}""", true)]
    public void Writing_role_assignments_is_allowed_only_when_a_permission_allows_it_and_none_excludes_it(string json, bool allowed) =>
        Assert.Equal(allowed, PermissionRules.Allows(Answer(json), PermissionRules.AssignRoles));
}

public sealed class SetupPermissionTests
{
    private const string Provider = "/subscriptions/sub-1/providers/Microsoft.Automation";
    private const string Account = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Automation/automationAccounts/my-automation";
    private const string Group = "/subscriptions/sub-1/resourceGroups/my-app-rg";
    private const string PlanId = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/serverfarms/my-app-plan";
    private const string SiteId = "/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/sites/my-app";
    private const string Permissions = "/providers/Microsoft.Authorization/permissions";
    private const string Everything = """{"value":[{"actions":["*"],"notActions":[]}]}""";
    private const string Contributor = """{"value":[{"actions":["*"],"notActions":["Microsoft.Authorization/*/Write"]}]}""";

    private static SetupRequest Request() => new(
        "sub-1", "my-app-rg", "my-app-plan",
        ["my-app"], [new SiteEntry("my-app")],
        new AutomationTarget("sub-1", "my-app-rg", "my-automation", "eastus"),
        new ScheduleRequest("weekday", true, [DayOfWeek.Monday], new TimeOnly(7, 0), new TimeOnly(21, 0), "America/Mexico_City"),
        new TierEntry("B1", "Basic"),
        new TierEntry("F1", "Free"));

    private static Task<SetupState> Read(FakeArm arm) =>
        new SetupStateReader(arm, new NoAutomation()).ReadAsync(Request(), Sample.First, Sample.First);

    private sealed class NoAutomation : IAutomationReader
    {
        public Task<AutomationDetails> ReadAsync(AutomationRef account, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AutomationDetails(account, null, [], [], [], [], [], []));
    }

    private static FakeArm Fresh(string group, string plan, string site) => new FakeArm()
        .Answer(Provider, """{"registrationState":"Registered"}""")
        .Answer($"{Group}{Permissions}", group)
        .Answer($"{PlanId}{Permissions}", plan)
        .Answer($"{SiteId}{Permissions}", site);

    [Fact]
    public async Task An_owner_is_not_stopped()
    {
        var state = await Read(Fresh(Everything, Everything, Everything));

        Assert.Empty(state.Denied!);
        Assert.True(SetupPlanner.Build(Request(), state).CanApply);
    }

    [Fact]
    public async Task A_contributor_can_create_the_account_but_not_assign_the_roles()
    {
        var state = await Read(Fresh(Contributor, Contributor, Contributor));

        Assert.Equal(2, state.Denied!.Count);
        Assert.All(state.Denied, d => Assert.Contains("assign roles", d));
        var plan = SetupPlanner.Build(Request(), state);
        Assert.False(plan.CanApply);
    }

    [Fact]
    public async Task Someone_who_cannot_create_the_account_is_told_so()
    {
        var none = """{"value":[{"actions":["Microsoft.Web/*/read"],"notActions":[]}]}""";

        var state = await Read(Fresh(none, Everything, Everything));

        Assert.Equal(["You cannot create an Automation account in my-app-rg. Ask for the Contributor role there."], state.Denied);
    }

    [Fact]
    public async Task An_answer_that_cannot_be_read_does_not_block()
    {
        var arm = new FakeArm().Answer(Provider, """{"registrationState":"Registered"}""");

        var state = await Read(arm);

        Assert.Empty(state.Denied!);
    }

    [Fact]
    public async Task Roles_that_are_already_held_need_no_permission_to_assign()
    {
        var arm = new FakeArm()
            .Answer(Provider, """{"registrationState":"Registered"}""")
            .Answer(Account, """{"identity":{"principalId":"identity-1"}}""")
            .Answer($"{PlanId}/providers/Microsoft.Authorization/roleAssignments", """
                {"value":[{"properties":{"principalId":"identity-1","principalType":"ServicePrincipal","roleDefinitionId":"/x/2cc479cb-7b4d-49a8-b449-8c00fd0f0a4b","scope":"/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/serverfarms/my-app-plan"}}]}
                """)
            .Answer($"{SiteId}/providers/Microsoft.Authorization/roleAssignments", """
                {"value":[{"properties":{"principalId":"identity-1","principalType":"ServicePrincipal","roleDefinitionId":"/x/de139f84-1756-47ae-9be6-808fbbe84772","scope":"/subscriptions/sub-1/resourceGroups/my-app-rg/providers/Microsoft.Web/sites/my-app"}}]}
                """)
            .Answer($"{PlanId}{Permissions}", Contributor)
            .Answer($"{SiteId}{Permissions}", Contributor);

        var state = await Read(arm);

        Assert.Empty(state.Denied!);
    }
}
