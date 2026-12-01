using System.Net;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Core.SignIn;
using Scaler.Wpf.ViewModels;
using static Scaler.Tests.Sample;

namespace Scaler.Tests;

public sealed class SignInTests
{
    [Fact]
    public void The_registration_has_the_documented_settings_and_no_secret()
    {
        var body = Json(AppRegistrationRequest.Body("My app"));

        Assert.Equal("My app", body.GetProperty("displayName").GetString());
        Assert.Equal("AzureADandPersonalMicrosoftAccount", body.GetProperty("signInAudience").GetString());
        Assert.Equal(2, body.GetProperty("api").GetProperty("requestedAccessTokenVersion").GetInt32());
        Assert.Equal("http://localhost", body.GetProperty("publicClient").GetProperty("redirectUris")[0].GetString());
        Assert.True(body.GetProperty("isFallbackPublicClient").GetBoolean());
        var access = body.GetProperty("requiredResourceAccess")[0];
        Assert.Equal(AppRegistrationRequest.ResourceManagerAppId, access.GetProperty("resourceAppId").GetString());
        Assert.Equal("Scope", access.GetProperty("resourceAccess")[0].GetProperty("type").GetString());
        Assert.DoesNotContain("password", body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("keyCredentials", body.GetRawText());
    }

    [Theory]
    [InlineData("Azure Plan Scheduler", true)]
    [InlineData("App (test) v1.2_b-3", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("it's", false)]
    [InlineData("a&b", false)]
    public void Registration_names_are_checked(string name, bool allowed) =>
        Assert.Equal(allowed, AppRegistrationRequest.NameProblem(name) is null);

    [Fact]
    public void A_long_name_is_refused() => Assert.NotNull(AppRegistrationRequest.NameProblem(new string('a', 91)));

    private static AppRegistrationService Service(FakeHttp http) =>
        new(new HttpClient(http), _ => new FakeCredential());

    [Fact]
    public async Task A_new_registration_is_created_once()
    {
        var http = new FakeHttp((request, _) => request.Method == HttpMethod.Get
            ? (HttpStatusCode.OK, """{"value":[]}""")
            : (HttpStatusCode.Created, $$"""{"appId":"{{ClientId}}"}"""));

        var result = await Service(http).CreateAsync(First, "My app");

        Assert.Equal(new RegistrationResult(true, ClientId), result);
        Assert.Equal([HttpMethod.Get, HttpMethod.Post], http.Requests.Select(r => r.Method));
        Assert.All(http.Requests, r => Assert.Equal("graph.microsoft.com", r.Address.Host));
        Assert.Contains("My%20app", http.Requests[0].Address.AbsoluteUri);
        Assert.Equal(AppRegistrationRequest.Body("My app"), http.Requests[1].Body);
    }

    [Fact]
    public async Task An_existing_registration_is_reused_and_nothing_is_created()
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, $$"""{"value":[{"appId":"{{ClientId}}"}]}"""));

        var result = await Service(http).CreateAsync(First, "My app");

        Assert.Equal(new RegistrationResult(false, ClientId), result);
        Assert.Equal(HttpMethod.Get, Assert.Single(http.Requests).Method);
    }

    [Fact]
    public async Task A_refusal_from_graph_is_explained()
    {
        var http = new FakeHttp((_, _) =>
            (HttpStatusCode.Forbidden, """{"error":{"message":"Insufficient privileges."}}"""));

        var error = await Assert.ThrowsAsync<GraphRequestException>(() => Service(http).CreateAsync(First, "My app"));

        Assert.Equal("Microsoft Graph answered 403. Insufficient privileges.", error.Message);
    }

    [Fact]
    public async Task A_bad_name_sends_nothing()
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAsync<ArgumentException>(() => Service(http).CreateAsync(First, "it's"));

        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("not-an-id", TenantOne)]
    [InlineData(ClientId, @"..\..\outside")]
    public void Sign_in_files_need_real_ids(string clientId, string tenantId)
    {
        using var folder = new TemporaryFolder();
        var browser = new BrowserSignIn(new AppPaths(folder.Path));

        var error = Assert.Throws<CredentialUnavailableException>(() => browser.SilentCredential(clientId, tenantId));

        Assert.True(CloudErrors.IsSignIn(error));
    }

    [Fact]
    public async Task A_saved_sign_in_answers_requests_for_cae_tokens()
    {
        var inner = new FakeCredential();
        var saved = new SavedSignInCredential(inner);
        var asked = new TokenRequestContext(["scope"], "parent", "claims", TenantTwo, isCaeEnabled: true);

        await saved.GetTokenAsync(asked, CancellationToken.None);
        saved.GetToken(asked, CancellationToken.None);

        Assert.Equal(2, inner.Requests.Count);
        Assert.All(inner.Requests, request =>
        {
            Assert.False(request.IsCaeEnabled);
            Assert.Equal(["scope"], request.Scopes);
            Assert.Equal("parent", request.ParentRequestId);
            Assert.Equal("claims", request.Claims);
            Assert.Equal(TenantTwo, request.TenantId);
        });
    }

    private const string OtherClient = "88888888-8888-8888-8888-888888888888";

    private static SignInSubscriptionSource Source(App app, FakeArm arm) =>
        new(app.Settings, app.Source, arm, NullLogger<SignInSubscriptionSource>.Instance);

    /// <summary>Saves a registration for each tenant, all with the same client ID.</summary>
    private static void Register(App app, params string[] tenants) => app.Settings.Update(s =>
        s.Accounts = [.. tenants.Select(t => new AccountSettings(t, "me@example.com", ClientId))]);

    private static string Listing(string subscription, string tenant) => $$"""
        {"value":[{"subscriptionId":"{{subscription}}","displayName":"Own","state":"Enabled","tenantId":"{{tenant}}"}]}
        """;

    [Fact]
    public async Task Without_registrations_the_cli_list_is_used_as_it_is()
    {
        var app = new App();

        var list = await Source(app, new FakeArm()).GetAsync();

        Assert.Equal([First, Second], list.Subscriptions);
        Assert.Equal(1, app.Source.Calls);
    }

    [Fact]
    public async Task Each_tenant_is_listed_with_its_own_sign_in()
    {
        var app = new App();
        Register(app, TenantOne);
        var arm = new FakeArm().Answer("/subscriptions", $$"""
            {"value":[
              {"subscriptionId":"own-1","displayName":"Own","state":"Enabled","tenantId":"{{TenantOne}}"},
              {"subscriptionId":"guest","displayName":"Guest","state":"Enabled","tenantId":"{{TenantTwo}}"}
            ]}
            """);

        var list = await Source(app, arm).GetAsync();

        // The first tenant comes from its registration, the second from the CLI.
        Assert.Equal(
            [new SubscriptionInfo("own-1", "Own", TenantOne, "me@example.com", "Enabled"), Second],
            list.Subscriptions);
        Assert.Equal(TenantOne, Assert.Single(arm.Requests).Tenant);
        Assert.Null(list.Problem);
        Assert.Empty(list.Notices);
    }

    [Fact]
    public async Task A_registration_that_fails_does_not_hide_the_other_tenants()
    {
        var app = new App();
        Register(app, TenantOne);
        var arm = new FakeArm().Fail("/subscriptions", new CredentialUnavailableException("sign in"));

        var list = await Source(app, arm).GetAsync();

        Assert.Equal([Second], list.Subscriptions);
        Assert.Contains("sign-in needed", Assert.Single(list.Notices));
        Assert.Null(list.Problem);
    }

    [Fact]
    public async Task Registrations_are_enough_without_the_cli()
    {
        var app = new App();
        Register(app, TenantOne);
        app.Source.Answer = new(false, [], "The Azure CLI was not found on this PC.");

        var list = await Source(app, new FakeArm().Answer("/subscriptions", Listing("own-1", TenantOne))).GetAsync();

        Assert.Equal("own-1", Assert.Single(list.Subscriptions).Id);
        Assert.True(list.CliFound);
        Assert.Null(list.Problem);
        Assert.Empty(list.Notices);
    }

    [Fact]
    public async Task A_cli_failure_is_noted_beside_the_registrations()
    {
        var app = new App();
        Register(app, TenantOne);
        app.Source.Answer = new(true, [], "The Azure CLI failed.");

        var list = await Source(app, new FakeArm().Answer("/subscriptions", Listing("own-1", TenantOne))).GetAsync();

        Assert.Single(list.Subscriptions);
        Assert.Equal(["The Azure CLI failed."], list.Notices);
    }

    [Fact]
    public async Task Finding_nothing_says_what_to_do()
    {
        var app = new App();
        Register(app, TenantOne);
        app.Source.Answer = new(true, []);

        var list = await Source(app, new FakeArm().Answer("/subscriptions", """{"value":[]}""")).GetAsync();

        Assert.Contains("Open Sign-in method", list.Problem);
    }

    [Fact]
    public void Each_tenant_gets_the_credential_of_its_own_sign_in()
    {
        var app = new App();
        var factory = new CredentialFactory(app.Settings, app.Browser);
        var cli = factory.For(First);
        var other = factory.For(Second);
        Assert.Same(cli, factory.For(First));
        Assert.NotSame(cli, other);

        Register(app, TenantOne);
        var own = factory.For(First);

        Assert.NotSame(cli, own);
        Assert.Same(own, factory.For(First with { Id = "another-in-the-tenant" }));
        // The other tenant is not touched.
        Assert.Same(other, factory.For(Second));

        factory.Reset();
        Assert.NotSame(own, factory.For(First));
    }

    /// <summary>The screen with the CLI signed in to both sample tenants.</summary>
    private static async Task<(App App, SignInViewModel Model)> OpenAsync(Action<App>? arrange = null)
    {
        var app = new App();
        app.Cli.Answer = new(true, [First, Second]);
        arrange?.Invoke(app);
        await app.SignIn.ShownAsync();
        return (app, app.SignIn);
    }

    private static TenantRow Row(SignInViewModel model, string tenantId) =>
        model.Tenants.Single(t => t.TenantId == tenantId);

    [Fact]
    public async Task A_tenant_without_a_registration_is_read_with_the_cli()
    {
        var (_, model) = await OpenAsync();

        Assert.Equal([TenantOne, TenantTwo], model.Tenants.Select(t => t.TenantId));
        var row = model.Tenants[0];
        Assert.Equal(("Azure CLI", CheckState.Ok, 0, false), (row.Result, row.State, row.MethodIndex, row.IsSaved));
        Assert.Equal($"a@example.com · {TenantOne}", row.Label);
        Assert.False(row.CanSwitchToCli);
        Assert.Contains("a@example.com, b@example.com", model.CliSummary);
    }

    [Fact]
    public async Task A_saved_registration_is_checked_without_a_browser()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne));

        var one = Row(model, TenantOne);
        Assert.Equal(("Registration: signed in", CheckState.Ok), (one.Result, one.State));
        Assert.Equal((1, ClientId, true), (one.MethodIndex, one.ClientId, one.CanSwitchToCli));
        Assert.Equal($"me@example.com · {TenantOne}", one.Label);
        Assert.False(one.HasHint);
        Assert.Equal("Azure CLI", Row(model, TenantTwo).Result);
        Assert.Empty(app.Browser.SignIns);
    }

    [Fact]
    public async Task A_saved_registration_that_needs_a_new_sign_in_says_so()
    {
        var (app, model) = await OpenAsync(a =>
        {
            Register(a, TenantOne);
            a.Browser.Expired.Add(TenantOne);
        });

        var row = Row(model, TenantOne);
        Assert.Equal(("Registration: sign-in needed", CheckState.Attention), (row.Result, row.State));
        Assert.Empty(app.Browser.SignIns);
    }

    [Fact]
    public async Task A_saved_tenant_shows_without_the_cli_and_cannot_switch_to_it()
    {
        var (app, model) = await OpenAsync(a =>
        {
            Register(a, TenantOne);
            a.Cli.Answer = new(false, [], "not found");
        });

        var row = Assert.Single(model.Tenants);
        Assert.True(row.NeedsLogin);
        Assert.False(row.CanSwitchToCli);
        Assert.Equal($"az login --tenant {TenantOne}", row.LoginCommand);

        model.UseCliCommand.Execute(row);

        Assert.True(Assert.Single(app.Settings.Current.Accounts).UsesRegistration);
    }

    [Fact]
    public async Task A_sign_in_saves_only_its_own_tenant()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne));
        app.Browser.Users[TenantTwo] = "other@example.com";
        var two = Row(model, TenantTwo);
        two.ClientId = $" {OtherClient} ";
        Assert.True(two.HasHint);

        await model.SignInCommand.ExecuteAsync(two);

        Assert.Equal(
            [
                new AccountSettings(TenantOne, "me@example.com", ClientId),
                new AccountSettings(TenantTwo, "other@example.com", OtherClient),
            ],
            app.Settings.Current.Accounts);
        Assert.Equal([(OtherClient, TenantTwo)], app.Browser.SignIns);
        Assert.Equal(("Registration: signed in", CheckState.Ok, false), (two.Result, two.State, two.HasHint));
        Assert.Contains("Signed in as other@example.com", two.Message);
        Assert.True(app.Settings.Current.SignIn.SetupDone);
        Assert.Equal(1, app.Credentials.Resets);
        Assert.Empty(app.Browser.Forgotten);
    }

    [Fact]
    public async Task A_failed_sign_in_changes_nothing()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne));
        var row = Row(model, TenantOne);
        row.ClientId = OtherClient;

        await model.SignInCommand.ExecuteAsync(row);

        Assert.Equal(("Sign-in failed", CheckState.Attention), (row.Result, row.State));
        Assert.Equal("consent required", row.Message);
        Assert.Equal(ClientId, Assert.Single(app.Settings.Current.Accounts).ClientId);
        Assert.Empty(app.Browser.Forgotten);
        Assert.Equal(0, app.Credentials.Resets);
    }

    [Fact]
    public async Task A_new_client_id_replaces_the_old_sign_in_record()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne));
        app.Browser.Users[TenantOne] = "me@example.com";
        var row = Row(model, TenantOne);
        row.ClientId = OtherClient;

        await model.SignInCommand.ExecuteAsync(row);

        Assert.Equal(OtherClient, Assert.Single(app.Settings.Current.Accounts).ClientId);
        Assert.Equal([(ClientId, TenantOne)], app.Browser.Forgotten);
    }

    [Fact]
    public async Task A_sign_in_without_a_client_id_opens_no_browser()
    {
        var (app, model) = await OpenAsync();

        await model.SignInCommand.ExecuteAsync(model.Tenants[0]);

        Assert.Empty(app.Browser.SignIns);
        Assert.Contains("client", model.Tenants[0].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_sign_in_that_cannot_be_saved_is_not_applied()
    {
        var (app, model) = await OpenAsync();
        app.Browser.Users[TenantOne] = "me@example.com";
        app.Store.FailSave = true;
        var row = model.Tenants[0];
        row.ClientId = ClientId;

        await model.SignInCommand.ExecuteAsync(row);

        Assert.Equal("Not saved", row.Result);
        Assert.Equal("The choice could not be saved.", row.Message);
        Assert.Equal(0, app.Credentials.Resets);
    }

    [Fact]
    public async Task Tenants_that_share_a_registration_are_pointed_out()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne, TenantTwo));
        var one = Row(model, TenantOne);
        var two = Row(model, TenantTwo);
        Assert.Contains($"{TenantTwo} uses this client ID too, so both depend", one.Shared);
        Assert.Contains($"{TenantOne} uses this client ID too, so both depend", two.Shared);

        // A tenant read with the CLI depends on nothing, until the ID is used again.
        model.UseCliCommand.Execute(two);
        Assert.False(one.IsShared);
        Assert.Contains("would make both depend", two.Shared);

        app.Browser.Users[TenantTwo] = "other@example.com";
        two.ClientId = OtherClient;
        await model.SignInCommand.ExecuteAsync(two);

        Assert.False(one.IsShared);
        Assert.False(two.IsShared);
    }

    [Fact]
    public async Task A_tenant_can_go_back_to_the_cli_and_keeps_its_client_id()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne, TenantTwo));
        var row = Row(model, TenantOne);

        model.UseCliCommand.Execute(row);

        var account = app.Settings.Current.Accounts[0];
        Assert.Equal((SignInMethod.AzureCli, ClientId), (account.Method, account.ClientId));
        Assert.Null(app.Settings.Current.RegistrationFor(TenantOne));
        Assert.NotNull(app.Settings.Current.RegistrationFor(TenantTwo));
        Assert.Equal(("Azure CLI", false, true), (row.Result, row.CanSwitchToCli, row.HasHint));
        Assert.Empty(app.Browser.Forgotten);
        Assert.Equal(1, app.Credentials.Resets);
    }

    [Fact]
    public async Task A_removed_registration_asks_first_and_can_be_added_back()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne));
        var row = Row(model, TenantOne);

        model.RemoveCommand.Execute(row);

        Assert.Single(app.Settings.Current.Accounts);
        Assert.Empty(app.Browser.Forgotten);

        app.Confirm.Answer = true;
        model.RemoveCommand.Execute(row);

        Assert.Empty(app.Settings.Current.Accounts);
        Assert.Equal([(ClientId, TenantOne)], app.Browser.Forgotten);
        Assert.Contains(row, model.Tenants);
        Assert.Equal(("Azure CLI", 0, false), (row.Result, row.MethodIndex, row.IsSaved));
        Assert.Equal(1, app.Credentials.Resets);

        // The way back is offered, with the client ID still there to sign in with.
        Assert.True(row.CanAddRegistration);
        row.ShowRegistrationCommand.Execute(null);
        Assert.Equal((1, ClientId, true), (row.MethodIndex, row.ClientId, row.HasHint));
        app.Browser.Users[TenantOne] = "me@example.com";

        await model.SignInCommand.ExecuteAsync(row);

        Assert.Equal(ClientId, Assert.Single(app.Settings.Current.Accounts).ClientId);
        Assert.False(row.CanAddRegistration);
    }

    [Fact]
    public async Task Removing_a_tenant_the_cli_does_not_know_removes_it()
    {
        var (app, model) = await OpenAsync(a =>
        {
            Register(a, TenantOne);
            a.Cli.Answer = new(true, []);
        });
        app.Confirm.Answer = true;

        model.RemoveCommand.Execute(model.Tenants[0]);

        Assert.Empty(model.Tenants);
        Assert.Empty(app.Settings.Current.Accounts);
    }

    [Fact]
    public async Task A_removal_that_cannot_be_saved_keeps_the_sign_in()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne));
        app.Confirm.Answer = true;
        app.Store.FailSave = true;
        var row = Row(model, TenantOne);

        model.RemoveCommand.Execute(row);

        Assert.Empty(app.Browser.Forgotten);
        Assert.Contains(row, model.Tenants);
        Assert.Equal("The choice could not be saved.", row.Message);
    }

    [Fact]
    public async Task Nothing_is_created_unless_the_user_agrees()
    {
        var (app, model) = await OpenAsync();
        var row = Row(model, TenantTwo);

        await model.CreateRegistrationCommand.ExecuteAsync(row);

        var question = Assert.Single(app.Confirm.Asked);
        Assert.Contains("changes Microsoft Entra ID", question);
        Assert.Contains(row.Label, question);
        Assert.Empty(app.Registration.Calls);
        Assert.Equal("Nothing was created.", row.Message);
    }

    [Fact]
    public async Task A_registration_is_created_in_the_tenant_that_asked()
    {
        var (app, model) = await OpenAsync();
        app.Confirm.Answer = true;

        await model.CreateRegistrationCommand.ExecuteAsync(Row(model, TenantTwo));

        var call = Assert.Single(app.Registration.Calls);
        Assert.Equal(("Azure Plan Scheduler", Second), (call.Name, call.Home));
        Assert.Equal(ClientId, Row(model, TenantTwo).ClientId);
        Assert.Equal("", Row(model, TenantOne).ClientId);
        Assert.False(model.IsBusy);
        // Creating does not change how a tenant is read.
        Assert.Empty(app.Settings.Current.Accounts);
    }

    [Fact]
    public async Task Creating_needs_a_cli_session_for_the_tenant()
    {
        var (app, model) = await OpenAsync(a => a.Cli.Answer = new(true, []));
        model.NewTenantId = TenantOne;
        model.AddTenantCommand.Execute(null);

        await model.CreateRegistrationCommand.ExecuteAsync(model.Tenants[0]);

        Assert.Contains($"az login --tenant {TenantOne}", model.Tenants[0].Message);
        Assert.Empty(app.Confirm.Asked);
        Assert.Empty(app.Registration.Calls);
    }

    [Fact]
    public async Task A_sign_in_that_holds_its_caller_does_not_freeze_the_screen()
    {
        var (app, model) = await OpenAsync();
        app.Browser.Users[TenantOne] = "me@example.com";
        using var browserAnswers = new ManualResetEventSlim();
        app.Browser.Holds = browserAnswers;
        var row = model.Tenants[0];
        row.ClientId = ClientId;

        var running = model.SignInCommand.ExecuteAsync(row);

        // Control must come back at once, so the window can redraw.
        Assert.False(running.IsCompleted);
        Assert.Equal(("Waiting for the browser…", CheckState.Info, true), (row.Result, row.State, row.IsWaiting));

        browserAnswers.Set();
        await running;
        Assert.Equal("Registration: signed in", row.Result);
    }

    [Fact]
    public async Task A_waiting_sign_in_can_be_cancelled_even_if_the_library_keeps_waiting()
    {
        var (app, model) = await OpenAsync();
        app.Browser.Users[TenantOne] = "me@example.com";
        using var browserAnswers = new ManualResetEventSlim();
        app.Browser.Holds = browserAnswers;
        var row = model.Tenants[0];
        row.ClientId = ClientId;
        var running = model.SignInCommand.ExecuteAsync(row);
        Assert.True(row.IsWaiting);

        model.CancelSignInCommand.Execute(null);
        await running;

        Assert.False(browserAnswers.IsSet);
        Assert.False(row.IsWaiting);
        Assert.False(model.IsBusy);
        Assert.Equal(("Sign-in cancelled", CheckState.Attention), (row.Result, row.State));
        Assert.Equal("The sign-in was cancelled.", row.Message);
        Assert.Empty(app.Settings.Current.Accounts);
        browserAnswers.Set();
    }

    [Fact]
    public async Task Tenants_can_be_added_by_id()
    {
        var (_, model) = await OpenAsync();
        var added = "44444444-4444-4444-4444-444444444444";

        model.NewTenantId = "nonsense";
        model.AddTenantCommand.Execute(null);
        Assert.Equal(2, model.Tenants.Count);
        Assert.NotNull(model.Message);

        model.NewTenantId = $"  {added}  ";
        model.AddTenantCommand.Execute(null);
        model.NewTenantId = added;
        model.AddTenantCommand.Execute(null);

        Assert.Equal(3, model.Tenants.Count);
        Assert.Equal("", model.NewTenantId);
        var row = Row(model, added);
        Assert.Equal((1, "Not read", true), (row.MethodIndex, row.Result, row.NeedsLogin));
    }

    [Fact]
    public void A_forgotten_sign_in_deletes_only_its_record()
    {
        using var folder = new TemporaryFolder();
        var browser = new BrowserSignIn(new AppPaths(folder.Path));
        var signIn = Directory.CreateDirectory(Path.Combine(folder.Path, "signin")).FullName;
        var one = Path.Combine(signIn, $"{ClientId}_{TenantOne}.record");
        var two = Path.Combine(signIn, $"{ClientId}_{TenantTwo}.record");
        File.WriteAllText(one, "{}");
        File.WriteAllText(two, "{}");

        browser.Forget(ClientId, TenantOne);
        browser.Forget(ClientId, TenantOne);

        Assert.False(File.Exists(one));
        Assert.True(File.Exists(two));
    }

    [Fact]
    public async Task A_signed_in_registration_needs_no_create_or_sign_in()
    {
        var (app, model) = await OpenAsync(a => Register(a, TenantOne));
        var row = Row(model, TenantOne);
        var changes = new List<string?>();
        row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        Assert.Equal((false, false), (row.CanCreate, row.CanSignIn));

        // Another client ID in the box is a change still to be signed in to.
        row.ClientId = OtherClient;
        Assert.Equal((true, true), (row.CanCreate, row.CanSignIn));
        Assert.Contains(nameof(row.CanCreate), changes);
        Assert.Contains(nameof(row.CanSignIn), changes);

        row.ClientId = $" {ClientId.ToUpperInvariant()} ";
        Assert.Equal((false, false), (row.CanCreate, row.CanSignIn));

        app.Confirm.Answer = true;
        model.RemoveCommand.Execute(row);
        Assert.Equal((true, true), (row.CanCreate, row.CanSignIn));

        app.Browser.Users[TenantOne] = "me@example.com";
        await model.SignInCommand.ExecuteAsync(row);
        Assert.Equal((false, false), (row.CanCreate, row.CanSignIn));
    }

    [Fact]
    public async Task An_expired_sign_in_can_be_repeated()
    {
        var (_, model) = await OpenAsync(a =>
        {
            Register(a, TenantOne);
            a.Browser.Expired.Add(TenantOne);
        });

        var row = Row(model, TenantOne);
        Assert.Equal((true, true), (row.CanCreate, row.CanSignIn));
    }

    [Fact]
    public async Task A_shared_registration_can_still_be_replaced_by_the_tenants_own()
    {
        var (_, model) = await OpenAsync(a => Register(a, TenantOne, TenantTwo));
        var row = Row(model, TenantTwo);

        Assert.Equal((true, false), (row.CanCreate, row.CanSignIn));
    }

    [Fact]
    public async Task Reopening_the_screen_shows_the_method_in_use()
    {
        var added = "44444444-4444-4444-4444-444444444444";
        var (_, model) = await OpenAsync(a => Register(a, TenantOne));
        model.NewTenantId = added;
        model.AddTenantCommand.Execute(null);
        // Look at the other tab of each, without changing anything.
        Row(model, TenantOne).MethodIndex = 0;
        Row(model, TenantTwo).MethodIndex = 1;

        await model.ShownAsync();

        Assert.Equal(1, Row(model, TenantOne).MethodIndex);
        Assert.Equal(0, Row(model, TenantTwo).MethodIndex);
        // Not read by anything yet, so it stays where it was being set up.
        Assert.Equal(1, Row(model, added).MethodIndex);
    }

    [Fact]
    public async Task Done_remembers_that_the_setup_was_answered()
    {
        var (app, model) = await OpenAsync();
        var backs = 0;
        app.Navigator.BackRequested += (_, _) => backs++;
        app.Store.FailSave = true;

        model.DoneCommand.Execute(null);

        Assert.Equal("The choice could not be saved.", model.Message);
        Assert.Equal(0, backs);

        app.Store.FailSave = false;
        model.DoneCommand.Execute(null);

        Assert.True(app.Settings.Current.SignIn.SetupDone);
        Assert.Equal(1, backs);
    }
}
