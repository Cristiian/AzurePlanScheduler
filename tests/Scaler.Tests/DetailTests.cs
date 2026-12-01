using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Wpf.ViewModels;
using static Scaler.Tests.Sample;

namespace Scaler.Tests;

public sealed class DetailTests
{
    private const string Group = "/subscriptions/sub-1/resourceGroups/rg";
    private const string Site = Group + "/providers/Microsoft.Web/sites/app";
    private const string Plan = Group + "/providers/Microsoft.Web/serverfarms/plan";

    private static readonly AppServiceInfo AppInfo =
        new("sub-1", "rg", "app", "plan", "B1 Basic", 1, "Running", Plan);

    private static RoleAssignmentInfo Role(string principal, string role, string scope, string type = "ServicePrincipal") =>
        new(principal, type, $"/subscriptions/sub-1/providers/Microsoft.Authorization/roleDefinitions/{role}", scope);

    [Theory]
    [InlineData("/", true)]
    [InlineData("/providers/Microsoft.Management/managementGroups/root", true)]
    [InlineData("/subscriptions/sub-1", true)]
    [InlineData("/SUBSCRIPTIONS/SUB-1/resourcegroups/RG", true)]
    [InlineData(Site, true)]
    [InlineData(Site + "/slots/test", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/r", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Web/sites/ap", false)]
    public void A_role_applies_at_its_scope_and_below(string scope, bool applies) =>
        Assert.Equal(applies, RoleRules.Covers(scope, Site));

    [Fact]
    public void The_resource_role_contributor_or_owner_allow_a_change()
    {
        bool Can(string role, string scope) => RoleRules.CanChange(
            [Role("me", role, scope)], "ME", Site, RoleRules.WebsiteContributor);

        Assert.True(Can(RoleRules.WebsiteContributor, Site));
        Assert.True(Can(RoleRules.Contributor, Group));
        Assert.True(Can(RoleRules.Owner, "/subscriptions/sub-1"));
        Assert.False(Can(RoleRules.WebPlanContributor, Site));
        Assert.False(RoleRules.CanChange(
            [Role("someone", RoleRules.Owner, Site)], "me", Site, RoleRules.WebsiteContributor));
    }

    [Fact]
    public void Only_unknown_service_principals_on_the_resource_itself_are_listed()
    {
        var others = RoleRules.OtherServicePrincipals(
            [
                Role("known", RoleRules.WebsiteContributor, Site),
                Role("old", RoleRules.WebsiteContributor, Site),
                Role("old", RoleRules.Contributor, Site),
                Role("person", RoleRules.Owner, Site, "User"),
                Role("wide", RoleRules.Owner, "/subscriptions/sub-1"),
            ],
            Site,
            ["KNOWN"]);

        Assert.Equal(["old"], others);
    }

    private static FakeArm Azure() => new FakeArm()
        .Answer(Site, """
            {"properties":{"httpsOnly":true,"clientAffinityEnabled":false,"virtualNetworkSubnetId":null,
              "hostNames":["app.azurewebsites.net","www.example.com"]}}
            """)
        .Answer($"{Site}/config/web", """
            {"properties":{"alwaysOn":false,"minTlsVersion":"1.2","http20Enabled":true,"healthCheckPath":null,"ftpsState":"FtpsOnly"}}
            """)
        .Answer(Plan, """{"sku":{"name":"B1","capacity":2}}""")
        .Answer($"{Site}/slots", """{"value":[]}""")
        .Answer($"{Site}/providers/Microsoft.Authorization/roleAssignments", $$$$"""
            {"value":[{"properties":{"principalId":"identity","principalType":"ServicePrincipal",
              "roleDefinitionId":"x/{{{{RoleRules.WebsiteContributor}}}}","scope":"{{{{Site}}}}"}}]}
            """)
        .Answer($"{Plan}/providers/Microsoft.Authorization/roleAssignments", """{"value":[]}""");

    private static Task<AppDetails> ReadAsync(FakeArm arm) =>
        new ResourceDetailsReader(arm, NullLogger<ResourceDetailsReader>.Instance).ReadAppAsync(First, AppInfo);

    [Fact]
    public async Task App_settings_roles_and_blockers_are_read()
    {
        var details = await ReadAsync(Azure());

        Assert.Empty(details.Problems);
        Assert.False(details.AlwaysOn);
        Assert.True(details.HttpsOnly);
        Assert.Equal("", details.HealthCheckPath);
        Assert.Equal(2, details.Instances);
        Assert.Equal(["www.example.com"], details.CustomHostNames!);
        Assert.False(details.VirtualNetwork);
        Assert.Equal(
            [true, true, false, false, false],
            FreeTierRules.Check(details, 1).Select(c => c.Blocks!.Value));
    }

    [Fact]
    public async Task What_cannot_be_read_stays_unknown()
    {
        var arm = Azure()
            .Fail(Site, new ArmRequestException(403, "AuthorizationFailed", "no"))
            .Fail($"{Plan}/providers/Microsoft.Authorization/roleAssignments", new ArmRequestException(500, "Broken", "x"));

        var details = await ReadAsync(arm);

        Assert.Null(details.HttpsOnly);
        Assert.Null(details.CustomHostNames);
        Assert.Null(details.VirtualNetwork);
        Assert.Null(details.PlanRoles);
        Assert.False(details.AlwaysOn);
        Assert.Equal(2, details.Problems.Count);
        Assert.Null(FreeTierRules.Check(details, 1)[1].Blocks);
    }

    [Fact]
    public async Task Database_backups_are_read()
    {
        var id = Group + "/providers/Microsoft.Sql/servers/server/databases/db";
        var arm = new FakeArm()
            .Answer(id, """{"properties":{"zoneRedundant":false,"currentBackupStorageRedundancy":"Geo"}}""")
            .Answer($"{id}/backupShortTermRetentionPolicies/default", """{"properties":{"retentionDays":7,"diffBackupIntervalInHours":24}}""");
        var database = new SqlDatabaseInfo("sub-1", "rg", "server", "db", DatabaseModel.Dtu, "Basic", "Basic", 5, 1, "Online");

        var details = await new ResourceDetailsReader(arm, NullLogger<ResourceDetailsReader>.Instance)
            .ReadDatabaseAsync(First, database);

        Assert.Equal((false, "Geo", 7, 24),
            (details.ZoneRedundant!.Value, details.BackupRedundancy, details.RetentionDays!.Value, details.DifferentialBackupHours!.Value));
    }

    private static DetailPages Pages(App app, IResourceDetailsReader reader) =>
        new(reader, app.Inventory, app.Automation, NullLogger<DetailPages>.Instance);

    [Fact]
    public async Task The_app_screen_checks_which_automation_identity_can_change_it()
    {
        var app = new App
        {
            ReadAutomation = r => new AutomationDetails(r, "identity", [], [], [],
                [new("j", "Scale", "Failed", default, null, null, new Dictionary<string, string> { ["Direction"] = "Down" })],
                [], []),
        };
        app.Source.Answer = new Scaler.Core.Cloud.SubscriptionList(true, [First]);
        await app.LoadAsync();
        var details = await ReadAsync(Azure());
        var page = Pages(app, new FakeDetailsReader { App = _ => details }).ForApp(AppInfo);

        await page.ShownAsync();

        var access = page.Sections.Single(s => s.Title == "Access");
        Assert.Equal(CheckState.Attention, access.Checks[0].State);
        Assert.Equal("None", access.Checks[0].Result);
        Assert.Equal("automation-sub-1", access.Checks[1].Result);
        Assert.Equal("None", access.Checks[2].Result);
        var runs = page.Sections.Single(s => s.Title.StartsWith("Recent runs"));
        Assert.EndsWith("Scale down", Assert.Single(runs.Checks).Title);
        Assert.Equal(CheckState.Attention, runs.Checks[0].State);
        Assert.False(page.IsLoading);
    }

    [Fact]
    public async Task Access_is_not_judged_before_the_accounts_are_read()
    {
        var app = new App();
        var details = await ReadAsync(Azure());
        var page = Pages(app, new FakeDetailsReader { App = _ => details }).ForApp(AppInfo);

        await page.ShownAsync();

        var check = Assert.Single(page.Sections.Single(s => s.Title == "Access").Checks);
        Assert.Equal(CheckState.Info, check.State);
        Assert.Contains("still being read", check.Result);
    }

    [Fact]
    public async Task The_database_and_server_screens_describe_the_resource()
    {
        var app = new App();
        await app.LoadAsync();
        var pages = Pages(app, new FakeDetailsReader());
        var inventory = app.Inventory.Inventories[0];

        var database = pages.ForDatabase(inventory.Databases[0]);
        var server = pages.ForServer(inventory.Servers[0]);
        await database.ShownAsync();
        await server.ShownAsync();

        Assert.Contains(new Fact("Short-term retention", "7 days"), database.Sections[1].Facts);
        Assert.Equal(CheckState.Ok, database.Sections[2].Checks[0].State);
        Assert.Contains(new Fact("Azure starts a stopped server after", "7 days"), server.Sections[1].Facts);
    }

    [Fact]
    public async Task A_screen_that_cannot_be_read_says_why()
    {
        var page = new DetailViewModel(
            "x", () => throw new ArmRequestException(403, "AuthorizationFailed", "no"));

        await page.ShownAsync();

        Assert.Contains("no permission", Assert.Single(page.Problems));
        Assert.False(page.IsLoading);
    }
}
