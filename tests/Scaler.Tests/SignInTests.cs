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

    private static SignInSubscriptionSource Source(App app, FakeArm arm) =>
        new(app.Settings, app.Source, arm, NullLogger<SignInSubscriptionSource>.Instance);

    [Fact]
    public async Task The_cli_method_lists_what_the_cli_reports()
    {
        var app = new App();

        var list = await Source(app, new FakeArm()).GetAsync();

        Assert.Equal([First, Second], list.Subscriptions);
        Assert.Equal(1, app.Source.Calls);
    }

    private static void UseOwn(App app, params string[] tenants) => app.Settings.Update(s =>
    {
        s.SignIn.Method = SignInMethod.OwnRegistration;
        s.SignIn.ClientId = ClientId;
        s.Accounts = [.. tenants.Select(t => new AccountSettings(t, "me@example.com"))];
    });

    [Fact]
    public async Task The_own_method_lists_each_tenant_without_the_cli()
    {
        var app = new App();
        UseOwn(app, TenantOne);
        var arm = new FakeArm().Answer("/subscriptions", $$"""
            {"value":[
              {"subscriptionId":"own-1","displayName":"Own","state":"Enabled","tenantId":"{{TenantOne}}"},
              {"subscriptionId":"other","displayName":"Guest","state":"Enabled","tenantId":"{{TenantTwo}}"}
            ]}
            """);

        var list = await Source(app, arm).GetAsync();

        Assert.Equal(new SubscriptionInfo("own-1", "Own", TenantOne, "me@example.com", "Enabled"),
            Assert.Single(list.Subscriptions));
        Assert.Equal(TenantOne, Assert.Single(arm.Requests).Tenant);
        Assert.Equal(0, app.Source.Calls);
        Assert.Null(list.Problem);
    }

    [Fact]
    public async Task The_own_method_explains_a_tenant_it_cannot_read()
    {
        var app = new App();
        UseOwn(app, TenantOne);
        var arm = new FakeArm().Fail("/subscriptions", new CredentialUnavailableException("sign in"));

        var list = await Source(app, arm).GetAsync();

        Assert.Empty(list.Subscriptions);
        Assert.Contains("sign-in needed", list.Problem);
    }

    [Fact]
    public async Task The_own_method_without_a_tenant_says_what_to_do()
    {
        var app = new App();
        UseOwn(app);

        var list = await Source(app, new FakeArm()).GetAsync();

        Assert.Contains("Open Sign-in method", list.Problem);
    }

    [Fact]
    public void Changing_the_method_changes_the_credential()
    {
        var app = new App();
        var factory = new CredentialFactory(app.Settings, app.Browser);

        var cli = factory.For(First);
        Assert.Same(cli, factory.For(First));
        Assert.NotSame(cli, factory.For(Second));

        UseOwn(app, TenantOne);
        var own = factory.For(First);
        Assert.NotSame(cli, own);
        Assert.Same(own, factory.For(First with { Id = "another-in-the-tenant" }));

        factory.Reset();
        Assert.NotSame(own, factory.For(First));
    }

    private static async Task<(App App, SignInViewModel Model)> OpenAsync()
    {
        var app = new App();
        await app.Inventory.RefreshAsync();
        await app.SignIn.ShownAsync();
        return (app, app.SignIn);
    }

    [Fact]
    public async Task The_screen_lists_the_tenants_of_the_cli_session()
    {
        var (_, model) = await OpenAsync();

        Assert.True(model.UsesCli);
        Assert.Equal([TenantOne, TenantTwo], model.Tenants.Select(t => t.TenantId));
        Assert.Equal(2, model.HomeTenants.Count);
        Assert.Contains("a@example.com", model.CliTenants);
        Assert.False(model.UseOwnCommand.CanExecute(null));
    }

    [Fact]
    public async Task Nothing_is_created_unless_the_user_agrees()
    {
        var (app, model) = await OpenAsync();
        app.Confirm.Answer = false;

        await model.CreateRegistrationCommand.ExecuteAsync(null);

        Assert.Contains("changes Microsoft Entra ID", Assert.Single(app.Confirm.Asked));
        Assert.Empty(app.Registration.Calls);
        Assert.Equal("Nothing was created.", model.Message);
    }

    [Fact]
    public async Task A_confirmed_creation_fills_in_the_client_id()
    {
        var (app, model) = await OpenAsync();
        app.Confirm.Answer = true;

        await model.CreateRegistrationCommand.ExecuteAsync(null);

        Assert.Equal(("Azure Plan Scheduler", TenantOne),
            (app.Registration.Calls[0].Name, app.Registration.Calls[0].Home.TenantId));
        Assert.Equal(ClientId, model.ClientId);
        Assert.False(model.IsBusy);
        // Creating does not change how the app signs in.
        Assert.Equal(SignInMethod.AzureCli, app.Settings.Current.SignIn.Method);
    }

    [Fact]
    public async Task The_own_method_needs_a_passed_test()
    {
        var (app, model) = await OpenAsync();
        app.Browser.Users[TenantOne] = "me@example.com";
        model.ClientId = ClientId;

        await model.TestCommand.ExecuteAsync(model.Tenants[1]);

        Assert.Equal(CheckState.Attention, model.Tenants[1].State);
        Assert.Equal("consent required", model.Message);
        Assert.False(model.UseOwnCommand.CanExecute(null));

        await model.TestCommand.ExecuteAsync(model.Tenants[0]);

        Assert.Equal("Signed in as me@example.com", model.Tenants[0].Result);
        Assert.True(model.UseOwnCommand.CanExecute(null));

        model.UseOwnCommand.Execute(null);

        var signIn = app.Settings.Current.SignIn;
        Assert.Equal((SignInMethod.OwnRegistration, ClientId, true), (signIn.Method, signIn.ClientId, signIn.SetupDone));
        Assert.Equal(new AccountSettings(TenantOne, "me@example.com"), Assert.Single(app.Settings.Current.Accounts));
        Assert.Equal(1, app.Credentials.Resets);
    }

    [Fact]
    public async Task Another_client_id_needs_a_new_test()
    {
        var (app, model) = await OpenAsync();
        app.Browser.Users[TenantOne] = "me@example.com";
        model.ClientId = ClientId;
        await model.TestCommand.ExecuteAsync(model.Tenants[0]);

        model.ClientId = TenantTwo;

        Assert.Equal("Not tested", model.Tenants[0].Result);
        Assert.False(model.UseOwnCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_test_without_a_client_id_opens_no_browser()
    {
        var (app, model) = await OpenAsync();

        await model.TestCommand.ExecuteAsync(model.Tenants[0]);

        Assert.Empty(app.Browser.SignIns);
        Assert.Contains("client", model.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_sign_in_that_holds_its_caller_does_not_freeze_the_screen()
    {
        var (app, model) = await OpenAsync();
        app.Browser.Users[TenantOne] = "me@example.com";
        using var browserAnswers = new ManualResetEventSlim();
        app.Browser.Holds = browserAnswers;
        model.ClientId = ClientId;

        var running = model.TestCommand.ExecuteAsync(model.Tenants[0]);

        // Control must come back at once, so the window can redraw.
        Assert.False(running.IsCompleted);
        Assert.Equal("Waiting for the browser…", model.Tenants[0].Result);

        browserAnswers.Set();
        await running;
        Assert.Equal("Signed in as me@example.com", model.Tenants[0].Result);
    }

    [Fact]
    public async Task A_waiting_sign_in_can_be_cancelled_even_if_the_library_keeps_waiting()
    {
        var (app, model) = await OpenAsync();
        app.Browser.Users[TenantOne] = "me@example.com";
        using var browserAnswers = new ManualResetEventSlim();
        app.Browser.Holds = browserAnswers;
        model.ClientId = ClientId;
        var running = model.TestCommand.ExecuteAsync(model.Tenants[0]);
        Assert.True(model.IsWaitingForBrowser);

        model.CancelSignInCommand.Execute(null);
        await running;

        Assert.False(browserAnswers.IsSet);
        Assert.False(model.IsWaitingForBrowser);
        Assert.False(model.IsBusy);
        Assert.Equal("Cancelled", model.Tenants[0].Result);
        Assert.Equal("The sign-in was cancelled.", model.Message);
        Assert.False(model.UseOwnCommand.CanExecute(null));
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

        model.NewTenantId = $"  {added}  ";
        model.AddTenantCommand.Execute(null);
        model.NewTenantId = added;
        model.AddTenantCommand.Execute(null);

        Assert.Equal(3, model.Tenants.Count);
        Assert.Equal("", model.NewTenantId);
    }

    /// <summary>The screen as it opens after a restart, with one tenant already saved.</summary>
    private static async Task<(App App, SignInViewModel Model)> OpenSavedAsync(Action<App>? arrange = null)
    {
        var app = new App();
        UseOwn(app, TenantOne);
        arrange?.Invoke(app);
        await app.SignIn.ShownAsync();
        return (app, app.SignIn);
    }

    private static async Task AddAndTestAsync(App app, SignInViewModel model, string tenantId, string user)
    {
        app.Browser.Users[tenantId] = user;
        model.NewTenantId = tenantId;
        model.AddTenantCommand.Execute(null);
        await model.TestCommand.ExecuteAsync(model.Tenants.Single(t => t.TenantId == tenantId));
    }

    [Fact]
    public async Task Adding_a_tenant_keeps_the_saved_ones()
    {
        var (app, model) = await OpenSavedAsync();

        await AddAndTestAsync(app, model, TenantTwo, "other@example.com");
        model.UseOwnCommand.Execute(null);

        Assert.Equal(
            [new AccountSettings(TenantOne, "me@example.com"), new AccountSettings(TenantTwo, "other@example.com")],
            app.Settings.Current.Accounts);
    }

    [Fact]
    public async Task A_failed_test_does_not_drop_a_saved_tenant()
    {
        var (app, model) = await OpenSavedAsync();

        await model.TestCommand.ExecuteAsync(model.Tenants[0]);

        Assert.Equal("Failed", model.Tenants[0].Result);
        Assert.True(model.UseOwnCommand.CanExecute(null));
        model.UseOwnCommand.Execute(null);
        Assert.Equal(TenantOne, Assert.Single(app.Settings.Current.Accounts).TenantId);
    }

    [Fact]
    public async Task A_saved_tenant_is_shown_as_signed_in_without_a_browser()
    {
        var (app, model) = await OpenSavedAsync();

        var row = Assert.Single(model.Tenants);
        Assert.Equal(("Signed in as me@example.com", CheckState.Ok, true), (row.Result, row.State, row.IsSaved));
        Assert.Empty(app.Browser.SignIns);
        Assert.True(model.UseOwnCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_saved_tenant_that_needs_a_new_sign_in_says_so()
    {
        var (app, model) = await OpenSavedAsync(a => a.Browser.Expired.Add(TenantOne));

        var row = Assert.Single(model.Tenants);
        Assert.Equal(("Sign-in needed", CheckState.Attention, true), (row.Result, row.State, row.IsSaved));
        Assert.Empty(app.Browser.SignIns);
    }

    [Fact]
    public async Task Saved_tenants_belong_to_their_registration()
    {
        var (app, model) = await OpenSavedAsync();

        model.ClientId = TenantTwo;

        Assert.False(model.Tenants[0].IsSaved);
        Assert.Equal("Not tested", model.Tenants[0].Result);
        Assert.False(model.UseOwnCommand.CanExecute(null));

        await AddAndTestAsync(app, model, TenantTwo, "other@example.com");
        model.UseOwnCommand.Execute(null);

        Assert.Equal(TenantTwo, Assert.Single(app.Settings.Current.Accounts).TenantId);
    }

    [Fact]
    public async Task Typing_the_saved_client_id_again_shows_its_tenants()
    {
        var (_, model) = await OpenSavedAsync();
        model.ClientId = TenantTwo;

        model.ClientId = ClientId;

        Assert.True(model.Tenants[0].IsSaved);
        Assert.Equal("Saved as me@example.com", model.Tenants[0].Result);
    }

    [Fact]
    public async Task Tenants_the_cli_knows_are_listed_with_an_own_registration()
    {
        var (app, model) = await OpenSavedAsync(a => a.Cli.Answer = new(true, [First, Second]));

        Assert.Equal([TenantOne, TenantTwo], model.Tenants.Select(t => t.TenantId));
        var offered = model.Tenants[1];
        Assert.Equal((false, "Not tested"), (offered.IsSaved, offered.Result));
        Assert.Contains("b@example.com", offered.Label);

        // Listing a tenant does not save it.
        model.UseOwnCommand.Execute(null);
        Assert.Equal(TenantOne, Assert.Single(app.Settings.Current.Accounts).TenantId);
    }

    [Fact]
    public async Task Saved_tenants_show_without_the_cli()
    {
        var (_, model) = await OpenSavedAsync(a => a.Cli.Answer = new(false, [], "not found"));

        Assert.Equal(TenantOne, Assert.Single(model.Tenants).TenantId);
        Assert.Null(model.Message);
    }

    [Fact]
    public async Task With_an_own_registration_the_cli_tenants_can_still_host_a_new_one()
    {
        var (app, model) = await OpenSavedAsync(a => a.Cli.Answer = new(true, [First, Second]));

        Assert.Equal([TenantOne, TenantTwo], model.HomeTenants.Select(t => t.Subscription.TenantId));
        Assert.Equal(First, model.SelectedHomeTenant?.Subscription);
        Assert.Equal("a@example.com, b@example.com", model.CliTenants);

        // Reading Azure again must not empty the list.
        model.SelectedHomeTenant = model.HomeTenants[1];
        await app.Inventory.RefreshAsync();
        Assert.Equal(2, model.HomeTenants.Count);
        Assert.Equal(Second, model.SelectedHomeTenant?.Subscription);

        app.Confirm.Answer = true;
        await model.CreateRegistrationCommand.ExecuteAsync(null);

        Assert.Equal(Second, Assert.Single(app.Registration.Calls).Home);
    }

    [Fact]
    public async Task The_screen_knows_when_there_is_nothing_to_create()
    {
        var (_, model) = await OpenAsync();
        Assert.False(model.HasRegistration);
        var changes = new List<string?>();
        model.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        model.ClientId = ClientId;

        Assert.True(model.HasRegistration);
        Assert.Contains(nameof(model.HasRegistration), changes);
    }

    [Fact]
    public async Task A_removed_tenant_is_forgotten_only_after_agreeing()
    {
        var (app, model) = await OpenSavedAsync();
        var row = model.Tenants[0];
        // Nothing left to read afterwards, so no row can come back on its own.
        app.Source.Answer = new(true, []);

        model.RemoveTenantCommand.Execute(row);

        Assert.Single(app.Settings.Current.Accounts);
        Assert.Empty(app.Browser.Forgotten);

        app.Confirm.Answer = true;
        model.RemoveTenantCommand.Execute(row);

        Assert.Empty(app.Settings.Current.Accounts);
        Assert.Equal((ClientId, TenantOne), Assert.Single(app.Browser.Forgotten));
        Assert.Empty(model.Tenants);
        Assert.False(model.UseOwnCommand.CanExecute(null));
        Assert.Equal(1, app.Credentials.Resets);
    }

    [Fact]
    public async Task A_removal_that_cannot_be_saved_keeps_the_sign_in()
    {
        var (app, model) = await OpenSavedAsync();
        app.Confirm.Answer = true;
        app.Store.FailSave = true;

        model.RemoveTenantCommand.Execute(model.Tenants[0]);

        Assert.Empty(app.Browser.Forgotten);
        Assert.Single(model.Tenants);
        Assert.Equal("The choice could not be saved.", model.Message);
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
    public async Task A_choice_that_cannot_be_saved_is_not_applied_silently()
    {
        var (app, model) = await OpenAsync();
        var backs = 0;
        app.Navigator.BackRequested += (_, _) => backs++;
        app.Store.FailSave = true;

        model.UseCliCommand.Execute(null);

        Assert.Equal("The choice could not be saved.", model.Message);
        Assert.Equal(0, backs);
        Assert.Equal(0, app.Credentials.Resets);
    }

    [Fact]
    public void Settings_without_a_sign_in_section_start_with_the_cli()
    {
        using var folder = new TemporaryFolder();
        var file = folder.File("settings.json");
        File.WriteAllText(file, """{"Theme":"Dark","SignIn":null}""");

        var settings = new SettingsStore(file).Load().Settings;

        Assert.Equal(SignInMethod.AzureCli, settings.SignIn.Method);
        Assert.False(settings.SignIn.SetupDone);
    }
}
