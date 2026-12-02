using System.Net;
using Azure.Identity;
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

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 6, 0, 0, TimeSpan.Zero);

    private static DetailPages Pages(App app, IResourceDetailsReader reader, IDirectoryReader? directory = null) =>
        new(reader, directory ?? new FakeDirectory(), app.Inventory, app.Automation, new FixedClock(Now),
            NullLogger<DetailPages>.Instance);

    /// <summary>The app screen when "identity", which holds a role on the app, is not an Automation identity.</summary>
    private static async Task<(DetailViewModel Page, FakeDirectory Directory)> ScreenWithAnotherPrincipal(
        PrincipalInfo principal)
    {
        var app = new App();
        app.Source.Answer = new SubscriptionList(true, [First]);
        await app.LoadAsync();
        var details = await ReadAsync(Azure());
        var directory = new FakeDirectory { Answer = _ => principal };
        var page = Pages(app, new FakeDetailsReader { App = _ => details }, directory).ForApp(AppInfo);
        await page.ShownAsync();
        return (page, directory);
    }

    [Fact]
    public async Task Other_principals_are_named_with_the_end_of_their_secrets()
    {
        var (page, directory) = await ScreenWithAnotherPrincipal(new PrincipalInfo("identity", "Old router", false,
        [
            new("Secret", "expired", Now.AddDays(-1)),
            new("Secret", "soon", Now.AddDays(30)),
            new("Certificate", "", Now.AddDays(31)),
            new("Secret", "open", null),
        ]));

        Assert.Equal("identity", Assert.Single(directory.Read));
        var access = page.Sections.Single(s => s.Title == "Access");
        Assert.Equal("Review: Old router", access.Checks[2].Result);
        var secrets = page.Sections[page.Sections.ToList().IndexOf(access) + 1];
        Assert.Equal("Secrets of other service principals", secrets.Title);
        Assert.Equal(
            [
                new Check("Old router · secret \"expired\"", "Ended 30 Nov 2026", CheckState.Attention),
                new Check("Old router · secret \"soon\"", "Ends 31 Dec 2026", CheckState.Attention),
                new Check("Old router · certificate", "Ends 1 Jan 2027", CheckState.Info),
                new Check("Old router · secret \"open\"", "No end date", CheckState.Info),
            ],
            secrets.Checks);
    }

    [Theory]
    [InlineData(true, null, "Managed identity: Azure handles its credentials", CheckState.Ok)]
    [InlineData(false, null, "No secrets or certificates", CheckState.Ok)]
    [InlineData(false, "It could not be read: no permission.", "It could not be read: no permission.", CheckState.Info)]
    public async Task A_principal_without_dates_says_why(bool managed, string? problem, string result, CheckState state)
    {
        var (page, _) = await ScreenWithAnotherPrincipal(new PrincipalInfo("identity", null, managed, [], problem));

        var check = Assert.Single(page.Sections.Single(s => s.Title.StartsWith("Secrets")).Checks);

        Assert.Equal(new Check("identity", result, state), check);
    }

    [Fact]
    public async Task Nothing_is_asked_of_the_directory_when_there_is_no_other_principal()
    {
        var app = new App { ReadAutomation = r => new AutomationDetails(r, "identity", [], [], [], [], [], []) };
        app.Source.Answer = new SubscriptionList(true, [First]);
        await app.LoadAsync();
        var details = await ReadAsync(Azure());
        var directory = new FakeDirectory();
        var page = Pages(app, new FakeDetailsReader { App = _ => details }, directory).ForApp(AppInfo);

        await page.ShownAsync();

        Assert.Empty(directory.Read);
        Assert.DoesNotContain(page.Sections, s => s.Title.StartsWith("Secrets"));
    }

    private const string PrincipalId = "12121212-1212-1212-1212-121212121212";
    private const string AppId = "34343434-3434-3434-3434-343434343434";

    private static DirectoryReader Directory(FakeHttp http, FakeCredential? credential = null) =>
        new(new HttpClient(http), _ => credential ?? new FakeCredential(), NullLogger<DirectoryReader>.Instance);

    private static FakeHttp Graph(string type, (HttpStatusCode, string) application) => new((request, _) =>
        request.RequestUri!.AbsolutePath.Contains("/applications")
            ? application
            : (HttpStatusCode.OK, $$"""
                {"appId":"{{AppId}}","displayName":"Old router","servicePrincipalType":"{{type}}",
                 "passwordCredentials":[],"keyCredentials":[{"keyId":"k1","displayName":"own","endDateTime":"2027-01-01T00:00:00Z"}]}
                """));

    [Fact]
    public async Task The_directory_is_only_read_and_never_gives_a_secret_value()
    {
        var http = Graph("Application", (HttpStatusCode.OK, """
            {"passwordCredentials":[{"keyId":"s1","displayName":"router","endDateTime":"2028-05-17T03:28:19Z"}],
             "keyCredentials":[{"keyId":"k1","displayName":"own","endDateTime":"2027-01-01T00:00:00Z"}]}
            """));
        // The reader keeps a token by the real clock, so this one must still be valid today.
        var credential = new FakeCredential { Now = DateTimeOffset.UtcNow };
        var reader = Directory(http, credential);

        var principal = await reader.ReadPrincipalAsync(First, PrincipalId);
        await reader.ReadPrincipalAsync(First, PrincipalId);

        Assert.Equal(("Old router", false, (string?)null), (principal.Name, principal.ManagedIdentity, principal.Problem));
        // The certificate listed twice counts once; the soonest end comes first.
        Assert.Equal(["own", "router"], principal.Credentials.Select(c => c.Name));
        Assert.All(http.Requests, r =>
        {
            Assert.Equal((HttpMethod.Get, "graph.microsoft.com"), (r.Method, r.Address.Host));
            Assert.Contains("$select=", Uri.UnescapeDataString(r.Address.Query));
        });
        Assert.Contains($"applications(appId='{AppId}')", Uri.UnescapeDataString(http.Requests[1].Address.AbsoluteUri));
        // The CLI is asked for a token once.
        Assert.Equal(1, credential.Calls);
    }

    [Fact]
    public async Task A_managed_identity_has_no_registration_to_read()
    {
        var http = Graph("ManagedIdentity", (HttpStatusCode.NotFound, "{}"));

        var principal = await Directory(http).ReadPrincipalAsync(First, PrincipalId);

        Assert.True(principal.ManagedIdentity);
        Assert.Empty(principal.Credentials);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not in this tenant")]
    [InlineData(HttpStatusCode.Forbidden, "no permission")]
    public async Task A_registration_that_cannot_be_read_is_explained(HttpStatusCode status, string said)
    {
        var principal = await Directory(Graph("Application", (status, "{}"))).ReadPrincipalAsync(First, PrincipalId);

        Assert.Contains(said, principal.Problem);
        Assert.Equal("Old router", principal.Name);
    }

    [Fact]
    public async Task A_missing_cli_session_is_explained()
    {
        var http = Graph("Application", (HttpStatusCode.OK, "{}"));
        var reader = Directory(http, new FakeCredential { Failure = new CredentialUnavailableException("no session") });

        var principal = await reader.ReadPrincipalAsync(First, PrincipalId);

        Assert.Null(principal.Name);
        Assert.Contains("Azure CLI", principal.Problem);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Only_an_id_goes_into_the_address()
    {
        var http = Graph("Application", (HttpStatusCode.OK, "{}"));

        var principal = await Directory(http).ReadPrincipalAsync(First, "../users");

        Assert.NotNull(principal.Problem);
        Assert.Empty(http.Requests);
    }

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
