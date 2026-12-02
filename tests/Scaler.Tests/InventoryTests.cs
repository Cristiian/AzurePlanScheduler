using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Wpf.ViewModels;
using static Scaler.Tests.Sample;

namespace Scaler.Tests;

public sealed class InventoryTests
{
    private sealed class FakeDetailPages : IDetailPages
    {
        public DetailViewModel ForApp(AppServiceInfo app) => Page(app.Name);

        public DetailViewModel ForDatabase(SqlDatabaseInfo database) => Page(database.Name);

        public DetailViewModel ForServer(DatabaseServerInfo server) => Page(server.Name);

        private static DetailViewModel Page(string name) =>
            new(name, () => Task.FromResult(new SectionResult([], [])));
    }

    private sealed class FakeSetupPages : ISetupPages
    {
        public ManagedSetup? Asked { get; private set; }

        public SetupViewModel For(AppServiceInfo app, ManagedSetup? managed = null)
        {
            Asked = managed;
            throw new NotSupportedException();
        }
    }

    private static ResourcesViewModel Resources(App app, FakeSetupPages? setup = null) =>
        new(app.Inventory, new FakeDetailPages(), setup ?? new FakeSetupPages(), app.Automation, app.Navigator);

    private static AccountsViewModel Accounts(App app, FakeClipboard? clipboard = null) =>
        new(app.Inventory, clipboard ?? new FakeClipboard(), app.Navigator, app.Settings, app.AddAccount);

    [Fact]
    public async Task Every_subscription_is_read_and_kept_in_order()
    {
        var firstMayFinish = new TaskCompletionSource();
        var app = new App
        {
            Read = async s =>
            {
                if (s == First)
                {
                    await firstMayFinish.Task;
                }
                else
                {
                    firstMayFinish.SetResult();
                }

                return WithOneOfEach(s);
            },
        };

        await app.Inventory.RefreshAsync();

        Assert.Equal([First, Second], app.Inventory.Inventories.Select(i => i.Subscription));
        Assert.False(app.Inventory.IsLoading);
        Assert.NotNull(app.Inventory.LastRefresh);
    }

    [Fact]
    public async Task One_failing_subscription_does_not_hide_the_others()
    {
        var app = new App
        {
            Read = s => s == First
                ? throw new InvalidOperationException("broken")
                : Task.FromResult(WithOneOfEach(s)),
        };

        await app.Inventory.RefreshAsync();

        Assert.Single(app.Inventory.Inventories[0].Problems);
        Assert.Single(app.Inventory.Inventories[1].Apps);
    }

    [Fact]
    public async Task A_second_refresh_waits_for_none_and_does_nothing()
    {
        var release = new TaskCompletionSource();
        var app = new App
        {
            Read = async s =>
            {
                await release.Task;
                return WithOneOfEach(s);
            },
        };

        var running = app.Inventory.RefreshAsync();
        await app.Inventory.RefreshAsync();
        release.SetResult();
        await running;

        Assert.Equal(1, app.Source.Calls);
    }

    [Fact]
    public async Task A_restart_during_a_read_reads_again_afterwards()
    {
        var release = new TaskCompletionSource();
        var app = new App
        {
            Read = async s =>
            {
                await release.Task;
                return WithOneOfEach(s);
            },
        };

        var running = app.Inventory.RefreshAsync();
        app.Source.Answer = new SubscriptionList(true, [Second]);
        await app.Inventory.RestartAsync();
        release.SetResult();
        await running;

        Assert.Equal(2, app.Source.Calls);
        Assert.Equal([Second], app.Inventory.Subscriptions);
        Assert.False(app.Inventory.IsLoading);
    }

    [Fact]
    public async Task A_restart_forgets_what_the_earlier_sign_in_showed()
    {
        var app = new App();
        await app.Inventory.RefreshAsync();
        app.Source.Answer = new SubscriptionList(true, [], "Sign-in needed.");

        await app.Inventory.RestartAsync();

        Assert.Empty(app.Inventory.Subscriptions);
        Assert.Empty(app.Inventory.Inventories);
        Assert.NotNull(app.Inventory.Problem);
    }

    [Fact]
    public async Task A_failed_listing_keeps_what_was_shown()
    {
        var app = new App();
        await app.Inventory.RefreshAsync();

        app.Source.Answer = new SubscriptionList(true, [], "The Azure CLI did not answer in time.");
        await app.Inventory.RefreshAsync();

        Assert.Equal(2, app.Inventory.Inventories.Count);
        Assert.NotNull(app.Inventory.Problem);
    }

    [Fact]
    public async Task Resources_can_be_filtered_by_subscription()
    {
        var model = Resources(new App());
        await model.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(3, model.Options.Count);
        Assert.Equal(2, model.Apps.Count);

        model.SelectedOption = model.Options.Single(o => o.Id == Second.Id);

        Assert.Equal("app-sub-2", Assert.Single(model.Apps).App.Name);
        Assert.Equal("db-sub-2", Assert.Single(model.Databases).Database.Name);
        Assert.Equal("PostgreSQL", Assert.Single(model.Servers).Engine);

        // The choice survives another read.
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(Second.Id, model.SelectedOption.Id);
    }

    [Fact]
    public async Task A_filter_on_a_removed_subscription_returns_to_all()
    {
        var app = new App();
        var model = Resources(app);
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedOption = model.Options.Single(o => o.Id == Second.Id);

        app.Source.Answer = new SubscriptionList(true, [First]);
        await model.RefreshCommand.ExecuteAsync(null);

        Assert.Null(model.SelectedOption.Id);
        Assert.Single(model.Apps);
    }

    [Fact]
    public async Task Opening_a_row_asks_for_its_screen()
    {
        var app = new App();
        var model = Resources(app);
        var opened = new List<string>();
        app.Navigator.PageRequested += (_, page) => opened.Add(page.Title);
        await model.RefreshCommand.ExecuteAsync(null);

        model.OpenAppCommand.Execute(model.Apps[0]);
        model.OpenDatabaseCommand.Execute(model.Databases[0]);
        model.OpenServerCommand.Execute(model.Servers[0]);

        Assert.Equal(["app-sub-1", "db-sub-1", "pg-sub-1"], opened);
    }

    [Fact]
    public async Task Notices_about_the_list_are_shown()
    {
        var app = new App();
        app.Source.Answer = new SubscriptionList(true, [First]) { Notices = ["Tenant x: sign-in needed."] };
        var resources = Resources(app);
        var accounts = Accounts(app);

        await resources.RefreshCommand.ExecuteAsync(null);

        Assert.Contains("Tenant x: sign-in needed.", resources.Problems);
        Assert.Equal("Tenant x: sign-in needed.", accounts.Problem);
    }

    [Fact]
    public async Task A_missing_session_is_shown_with_its_command()
    {
        var clipboard = new FakeClipboard();
        var app = new App
        {
            Read = s => Task.FromResult(s == First
                ? SubscriptionInventory.Failed(s, "Sign-in needed.", signInNeeded: true)
                : WithOneOfEach(s)),
        };
        var accounts = Accounts(app, clipboard);
        var resources = Resources(app);

        await accounts.RefreshCommand.ExecuteAsync(null);

        var row = accounts.Rows[0];
        Assert.Equal(AccountState.SignInNeeded, row.State);
        Assert.Equal("Unknown", row.AutomationAccounts);
        Assert.Equal(AccountState.Active, accounts.Rows[1].State);
        Assert.Equal("automation-sub-2", accounts.Rows[1].AutomationAccounts);
        Assert.Contains("sign-in needed", Assert.Single(resources.Problems));

        accounts.CopyCommand.Execute(row.Subscription.SignInCommand);
        Assert.Equal($"az login --tenant {TenantOne}", clipboard.Text);
    }

    [Fact]
    public async Task A_missing_cli_is_reported()
    {
        var app = new App();
        app.Source.Answer = new SubscriptionList(false, [], "The Azure CLI was not found on this PC.");
        var accounts = Accounts(app);

        await accounts.RefreshCommand.ExecuteAsync(null);

        Assert.True(accounts.CliMissing);
        Assert.Empty(accounts.Rows);
        Assert.NotNull(accounts.Problem);
    }

    [Fact]
    public async Task Accounts_says_how_each_tenant_signs_in_and_opens_the_setup()
    {
        var app = new App
        {
            Read = s => Task.FromResult(SubscriptionInventory.Failed(s, "Sign-in needed.", signInNeeded: true)),
        };
        app.Settings.Update(s => s.Accounts = [new(TenantOne, "me@example.com", ClientId)]);
        var accounts = Accounts(app);
        var asked = 0;
        app.Navigator.SignInRequested += (_, _) => asked++;

        await accounts.RefreshCommand.ExecuteAsync(null);

        var own = accounts.Rows[0];
        var cli = accounts.Rows[1];
        Assert.Equal(("App registration", false, true), (own.Method, own.NeedsCliSignIn, own.NeedsOwnSignIn));
        Assert.Equal(("Azure CLI", true, false), (cli.Method, cli.NeedsCliSignIn, cli.NeedsOwnSignIn));

        // A change made on the sign-in screen shows when this page comes back.
        app.Settings.Update(s => s.Accounts = []);
        await accounts.ShownAsync();
        Assert.Equal("Azure CLI", accounts.Rows[0].Method);

        accounts.OpenSignInSetupCommand.Execute(null);
        Assert.Equal(1, asked);
    }
}
