using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Wpf.Services;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class InventoryTests
{
    private static readonly SubscriptionInfo First = new("sub-1", "First", "tenant-1", "a@example.com", "Enabled");
    private static readonly SubscriptionInfo Second = new("sub-2", "Second", "tenant-2", "b@example.com", "Enabled");

    private sealed class FakeSource : ISubscriptionSource
    {
        public CliAccounts Answer { get; set; } = new(true, [First, Second]);

        public int Calls { get; private set; }

        public Task<CliAccounts> GetAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Answer);
        }
    }

    private sealed class FakeReader(Func<SubscriptionInfo, Task<SubscriptionInventory>> read) : IResourceReader
    {
        public Task<SubscriptionInventory> ReadAsync(
            SubscriptionInfo subscription,
            CancellationToken cancellationToken = default) => read(subscription);
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public string? Text { get; private set; }

        public bool TrySetText(string text)
        {
            Text = text;
            return true;
        }
    }

    private static SubscriptionInventory WithOneOfEach(SubscriptionInfo s) => new(
        s,
        [new AppServiceInfo(s.Id, "rg", $"app-{s.Id}", "plan", "B1 Basic", 1, "Running")],
        [new SqlDatabaseInfo(s.Id, "rg", "server", $"db-{s.Id}", DatabaseModel.Dtu, "Basic", "Basic", 5, 2147483648, "Online")],
        [new DatabaseServerInfo(s.Id, "rg", $"pg-{s.Id}", ServerEngine.PostgreSql, "Standard_B1ms", "Ready")],
        [new AutomationAccountInfo(s.Id, "rg", $"automation-{s.Id}")],
        []);

    private static InventoryStore Store(ISubscriptionSource source, Func<SubscriptionInfo, Task<SubscriptionInventory>>? read = null) =>
        new(source, new FakeReader(read ?? (s => Task.FromResult(WithOneOfEach(s)))), NullLogger<InventoryStore>.Instance);

    [Fact]
    public async Task Every_subscription_is_read_and_kept_in_order()
    {
        var firstMayFinish = new TaskCompletionSource();
        var store = Store(new FakeSource(), async s =>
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
        });

        await store.RefreshAsync();

        Assert.Equal([First, Second], store.Inventories.Select(i => i.Subscription));
        Assert.False(store.IsLoading);
        Assert.NotNull(store.LastRefresh);
    }

    [Fact]
    public async Task One_failing_subscription_does_not_hide_the_others()
    {
        var store = Store(new FakeSource(), s => s == First
            ? throw new InvalidOperationException("broken")
            : Task.FromResult(WithOneOfEach(s)));

        await store.RefreshAsync();

        Assert.Single(store.Inventories[0].Problems);
        Assert.Single(store.Inventories[1].Apps);
    }

    [Fact]
    public async Task A_second_refresh_waits_for_none_and_does_nothing()
    {
        var release = new TaskCompletionSource();
        var source = new FakeSource();
        var store = Store(source, async s =>
        {
            await release.Task;
            return WithOneOfEach(s);
        });

        var running = store.RefreshAsync();
        await store.RefreshAsync();
        release.SetResult();
        await running;

        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task A_failed_listing_keeps_what_was_shown()
    {
        var source = new FakeSource();
        var store = Store(source);
        await store.RefreshAsync();

        source.Answer = new CliAccounts(true, [], "The Azure CLI did not answer in time.");
        await store.RefreshAsync();

        Assert.Equal(2, store.Inventories.Count);
        Assert.NotNull(store.Problem);
    }

    [Fact]
    public async Task Resources_can_be_filtered_by_subscription()
    {
        var store = Store(new FakeSource());
        var model = new ResourcesViewModel(store);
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
        var source = new FakeSource();
        var model = new ResourcesViewModel(Store(source));
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedOption = model.Options.Single(o => o.Id == Second.Id);

        source.Answer = new CliAccounts(true, [First]);
        await model.RefreshCommand.ExecuteAsync(null);

        Assert.Null(model.SelectedOption.Id);
        Assert.Single(model.Apps);
    }

    [Fact]
    public async Task A_missing_session_is_shown_with_its_command()
    {
        var clipboard = new FakeClipboard();
        var store = Store(new FakeSource(), s => Task.FromResult(s == First
            ? SubscriptionInventory.Failed(s, "Sign-in needed.", signInNeeded: true)
            : WithOneOfEach(s)));
        var accounts = new AccountsViewModel(store, clipboard);
        var resources = new ResourcesViewModel(store);

        await accounts.RefreshCommand.ExecuteAsync(null);

        var row = accounts.Rows[0];
        Assert.Equal(AccountState.SignInNeeded, row.State);
        Assert.Equal("Unknown", row.AutomationAccounts);
        Assert.Equal(AccountState.Active, accounts.Rows[1].State);
        Assert.Equal("automation-sub-2", accounts.Rows[1].AutomationAccounts);
        Assert.Contains("sign-in needed", Assert.Single(resources.Problems));

        accounts.CopyCommand.Execute(row.Subscription.SignInCommand);
        Assert.Equal("az login --tenant tenant-1", clipboard.Text);
    }

    [Fact]
    public async Task A_missing_cli_is_reported()
    {
        var source = new FakeSource { Answer = new CliAccounts(false, [], "The Azure CLI was not found on this PC.") };
        var accounts = new AccountsViewModel(Store(source), new FakeClipboard());

        await accounts.RefreshCommand.ExecuteAsync(null);

        Assert.True(accounts.CliMissing);
        Assert.Empty(accounts.Rows);
        Assert.NotNull(accounts.Problem);
    }
}
