using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <param name="Id">Null means every subscription.</param>
public sealed record SubscriptionOption(string? Id, string Label)
{
    public override string ToString() => Label;
}

/// <param name="Managed">The plan's entry in an Automation account's list, or null when it is not automated.</param>
/// <param name="ManagedBy">The account whose list has it.</param>
/// <param name="Schedule">What the account really does for the plan's schedule.</param>
public sealed record AppRow(
    AppServiceInfo App,
    string Subscription,
    ManagedPlan? Managed = null,
    AutomationDetails? ManagedBy = null,
    ScheduleState Schedule = ScheduleState.NotCreated,
    string? ListedBy = null)
{
    /// <summary>The tier the plan is on now, marked when it is neither of its schedule's two.</summary>
    public string TierText => Managed is { Version: 2, Entry: { } entry } && OtherTierNote.Applies(App.Tier, entry.Up.Sku, entry.Down.Sku)
        ? $"{App.Tier} (not the schedule's)"
        : App.Tier;

    /// <summary>True when more than one account lists the plan: two schedulers could act on it.</summary>
    public bool Conflict => ListedBy is not null;

    public string AutomationText => Conflict ? $"Listed by {ListedBy}: only one account may schedule it" : Managed switch
    {
        null => "Not automated",
        { Version: 2 } plan => (Schedule switch
        {
            ScheduleState.On => $"Schedule {plan.Schedule}: on",
            ScheduleState.Off => $"Schedule {plan.Schedule}: off",
            ScheduleState.Incomplete => $"Schedule {plan.Schedule}: incomplete",
            _ => $"Schedule {plan.Schedule}: not created",
        }) + (NotInList ? " (this app is not in the list)" : ""),
        _ => "Runbook version 1",
    };

    /// <summary>
    /// True for an app that joined a plan after it was set up: the runbook skips the plan until
    /// every app on it is in the list. Reconfigure adds it.
    /// </summary>
    public bool NotInList => Managed is { Version: 2, Entry: { } entry }
        && !entry.Sites.Any(s => s.Name.Equals(App.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Only a version 2 plan has a schedule the app can switch.</summary>
    public bool ShowsSwitch => !Conflict && Managed is { Version: 2 };

    /// <summary>Remove stays when two accounts list the plan: it is how that is put right.</summary>
    public bool ShowsRemove => Managed is { Version: 2 };

    public string SwitchText => Schedule == ScheduleState.On ? "Disable" : "Enable";

    public bool CanSwitch => Schedule is ScheduleState.On or ScheduleState.Off;

    public string SwitchHint => Schedule switch
    {
        ScheduleState.On => "Stop the automatic scaling. The plan stays on the tier it has.",
        ScheduleState.Off => "Start the automatic scaling again",
        _ => "The schedule is not complete in the account. Use Reconfigure to create it.",
    };

    public string SetupText => Managed is { Version: 2 } ? "Reconfigure" : "Set up";

    /// <summary>Version 1 is replaced when production moves to version 2, not edited here.</summary>
    public bool CanSetUp => !Conflict && Managed is not { Version: 1 };

    public string SetupHint => Conflict
        ? "More than one account lists this plan. Remove it from all but one first."
        : Managed is { Version: 1 }
        ? "This plan runs on runbook version 1. It moves to the app in a later step."
        : Managed is null ? "Put this app on a schedule" : "Change the tiers or the way another tier is treated";
}

public sealed record DatabaseRow(SqlDatabaseInfo Database, string Subscription);

public sealed record ServerRow(DatabaseServerInfo Server, string Subscription)
{
    public string Engine => Server.Engine == ServerEngine.PostgreSql ? "PostgreSQL" : "MySQL";
}

/// <summary>Everything found in the signed-in subscriptions, filtered by one of them.</summary>
public sealed partial class ResourcesViewModel : PageViewModel
{
    private static readonly SubscriptionOption All = new(null, "All subscriptions");

    private readonly InventoryStore _store;
    private readonly IDetailPages _details;
    private readonly ISetupPages _setup;
    private readonly AutomationStore _automation;
    private readonly IScheduleSwitch? _schedules;
    private readonly IConfirmService? _confirm;
    private readonly IAutomationRemover? _remover;
    private string? _switchProblem;

    /// <summary>True while the screen is changing Azure; its buttons are off until it ends.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isWorking;

    /// <summary>What is being done, shown while it is.</summary>
    [ObservableProperty]
    private string _workingText = "";

    public bool IsIdle => !IsWorking;
    private readonly INavigator _navigator;
    private bool _rebuilding;

    [ObservableProperty]
    private IReadOnlyList<SubscriptionOption> _options = [All];

    [ObservableProperty]
    private SubscriptionOption _selectedOption = All;

    [ObservableProperty]
    private IReadOnlyList<AppRow> _apps = [];

    [ObservableProperty]
    private IReadOnlyList<DatabaseRow> _databases = [];

    [ObservableProperty]
    private IReadOnlyList<ServerRow> _servers = [];

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>Shown in place of a table with no rows.</summary>
    [ObservableProperty]
    private string _emptyText = "Not read yet.";

    [ObservableProperty]
    private string _status = "Not read yet";

    /// <summary>What stops the list from being complete, one line each.</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _problems = [];

    public ResourcesViewModel(
        InventoryStore store,
        IDetailPages details,
        ISetupPages setup,
        AutomationStore automation,
        INavigator navigator,
        IScheduleSwitch? schedules = null,
        IConfirmService? confirm = null,
        IAutomationRemover? remover = null)
        : base("Resources")
    {
        _store = store;
        _details = details;
        _setup = setup;
        _automation = automation;
        _schedules = schedules;
        _confirm = confirm;
        _remover = remover;
        _navigator = navigator;
        _store.Changed += (_, _) => Rebuild();
        _automation.Changed += (_, _) => Rebuild();
    }

    [RelayCommand]
    private Task RefreshAsync()
    {
        _switchProblem = null;
        return _store.RefreshAsync();
    }

    [RelayCommand]
    private void OpenApp(AppRow row) => _navigator.Open(_details.ForApp(row.App));

    [RelayCommand]
    private void SetUpApp(AppRow row) =>
        _navigator.Open(_setup.For(
            row.App,
            row is { Managed: { Version: 2 } plan, ManagedBy: { } account } ? new ManagedSetup(account, plan) : null));

    [RelayCommand]
    private async Task SwitchScheduleAsync(AppRow row)
    {
        if (IsWorking || _schedules is null || _confirm is null || row is not { Conflict: false, Managed: { Version: 2 } plan, ManagedBy: { } account })
        {
            return;
        }

        var enable = row.Schedule != ScheduleState.On;
        var name = plan.Schedule;

        // Every plan on the schedule follows it, not only the one in this row.
        var sharing = Apps.Where(a => a.Managed is { Version: 2 } m && m.Schedule == name && a.ManagedBy == account).ToList();
        var names = string.Join(", ", sharing.Select(a => a.App.PlanName).Distinct());
        var tiers = string.Join(", ", sharing.Select(a => $"{a.App.PlanName} on {a.App.Tier}").Distinct());
        var message = enable
            ? $"The schedule '{name}' in {account.Reference.Account.Name} starts running again. These plans scale on it: {names}."
            : $"The schedule '{name}' in {account.Reference.Account.Name} stops running. These plans stay on the tier they have now and nothing scales them back down: {tiers}.";
        if (!_confirm.Confirm(enable ? "Enable the schedule?" : "Disable the schedule?", message))
        {
            return;
        }

        _switchProblem = null;
        Start($"Switching the schedule '{name}' {(enable ? "on" : "off")}…");
        try
        {
            try
            {
                await Task.Run(() => _schedules.SetEnabledAsync(account, name, enable));
            }
            catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
            {
                // Kept until the next switch or refresh: reading Azure again rebuilds the list.
                _switchProblem = $"The schedule '{name}' could not be switched: "
                    + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error));
            }

            await _automation.RefreshAsync();
            Rebuild();
        }
        finally
        {
            Finish();
        }
    }

    [RelayCommand]
    private async Task RemoveAutomationAsync(AppRow row)
    {
        if (IsWorking || _remover is null || _confirm is null || row is not { Managed: { Version: 2 } plan, ManagedBy: { } account })
        {
            return;
        }

        _switchProblem = null;
        Start($"Reading what to remove from {row.App.PlanName}…");
        try
        {
            await RemoveAsync(_remover, _confirm, row, plan, account);
        }
        finally
        {
            Finish();
        }
    }

    private void Start(string what)
    {
        WorkingText = what;
        IsWorking = true;
    }

    private void Finish()
    {
        IsWorking = false;
        WorkingText = "";
    }

    private async Task RemoveAsync(IAutomationRemover remover, IConfirmService confirm, AppRow row, ManagedPlan plan, AutomationDetails account)
    {
        RemovalPlan removal;
        try
        {
            var subscription = _store.Subscriptions.FirstOrDefault(s => s.Id == row.App.SubscriptionId)
                ?? account.Reference.Subscription;
            removal = await Task.Run(() => remover.PlanAsync(account, plan, subscription));
        }
        catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
        {
            _switchProblem = $"The automation of {row.App.PlanName} could not be read: "
                + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error));
            Rebuild();
            return;
        }

        var lines = string.Join(Environment.NewLine, removal.Steps.Select(s => $"• {s.Title}"));
        var message = $"This removes {row.App.PlanName} from the automation of {account.Reference.Account.Name}:{Environment.NewLine}{lines}{Environment.NewLine}{Environment.NewLine}"
            + (Costs(row.App.Tier)
                ? $"The plan stays on {row.App.Tier} and nothing scales it back down. "
                : $"The plan stays on {row.App.Tier}. ")
            + "The Automation account stays, and can be reused."
            + (removal.LastOnSchedule ? "" : $"{Environment.NewLine}The schedule '{plan.Schedule}' stays: other plans use it.")
            + (removal.KeptRolesNote.Length == 0 ? "" : $"{Environment.NewLine}{Environment.NewLine}{removal.KeptRolesNote}");
        if (!confirm.Confirm("Remove the automation?", message))
        {
            return;
        }

        WorkingText = $"Removing the automation of {row.App.PlanName}… this can take a minute.";
        var outcome = await Task.Run(() => remover.RemoveAsync(removal));
        if (!outcome.Succeeded)
        {
            _switchProblem = $"The automation of {row.App.PlanName} was only partly removed. {outcome.Message}";
        }

        await _automation.RefreshAsync();
        Rebuild();
    }

    [RelayCommand]
    private void OpenDatabase(DatabaseRow row) => _navigator.Open(_details.ForDatabase(row.Database));

    [RelayCommand]
    private void OpenServer(ServerRow row) => _navigator.Open(_details.ForServer(row.Server));

    partial void OnSelectedOptionChanged(SubscriptionOption value)
    {
        if (!_rebuilding)
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        _rebuilding = true;
        try
        {
            var selectedId = SelectedOption?.Id;
            var options = new List<SubscriptionOption> { All };
            options.AddRange(_store.Subscriptions.Select(s => new SubscriptionOption(s.Id, LabelFor(s))));
            if (!options.SequenceEqual(Options))
            {
                Options = options;
            }

            // A subscription that disappeared falls back to all of them.
            SelectedOption = Options.FirstOrDefault(o => o.Id == selectedId) ?? All;
        }
        finally
        {
            _rebuilding = false;
        }

        var shown = _store.Inventories
            .Where(i => SelectedOption.Id is null || i.Subscription.Id == SelectedOption.Id)
            .ToList();

        Apps = [.. shown.SelectMany(i => i.Apps.Select(a => RowFor(a, AccountFor(i.Subscription))))
            .OrderBy(r => r.App.Name, StringComparer.OrdinalIgnoreCase)];
        Databases = [.. shown.SelectMany(i => i.Databases.Select(d => new DatabaseRow(d, AccountFor(i.Subscription))))
            .OrderBy(r => r.Database.Name, StringComparer.OrdinalIgnoreCase)];
        Servers = [.. shown.SelectMany(i => i.Servers.Select(s => new ServerRow(s, AccountFor(i.Subscription))))
            .OrderBy(r => r.Server.Name, StringComparer.OrdinalIgnoreCase)];

        var problems = new List<string>();
        if (_store.Problem is not null)
        {
            problems.Add(_store.Problem);
        }

        if (_switchProblem is not null)
        {
            problems.Add(_switchProblem);
        }

        problems.AddRange(_store.Notices);
        problems.AddRange(shown.SelectMany(i => i.Problems.Select(p =>
            i.SignInNeeded
                ? $"{LabelFor(i.Subscription)}: sign-in needed. See Accounts."
                : $"{LabelFor(i.Subscription)}: {p}")));
        if (!_store.IsLoading && _store.LastRefresh is not null && _store.Subscriptions.Count == 0)
        {
            problems.Add("No signed-in subscription was found. See Accounts.");
        }

        Problems = problems;
        IsLoading = _store.IsLoading;
        EmptyText = _store.IsLoading ? "Reading…" : "None found in this selection.";
        Status = StatusText();
    }

    // Which account lists the plan of an app, if any: that is what makes it automated.
    private AppRow RowFor(AppServiceInfo app, string account)
    {
        var listings = PlanListings.Of(_automation.Accounts, AppServices.PlanKey(app));
        if (listings.Count == 0)
        {
            return new AppRow(app, account);
        }

        var (automation, plan) = listings[0];
        return new AppRow(
            app,
            account,
            plan,
            automation,
            plan.Version == 2 ? ScheduleStates.Of(automation, plan.Schedule) : ScheduleState.NotCreated,
            listings.Count > 1 ? PlanListings.Names(listings) : null);
    }

    // Free and Shared plans are what a schedule scales down to; anything else keeps costing more.
    private static bool Costs(string tier) =>
        !tier.StartsWith("F1", StringComparison.OrdinalIgnoreCase) && !tier.StartsWith("D1", StringComparison.OrdinalIgnoreCase);

    private string StatusText()
    {
        if (_store.IsLoading)
        {
            return _store.Subscriptions.Count == 0
                ? "Looking for your subscriptions…"
                : $"Reading Azure: {_store.Inventories.Count} of {_store.Subscriptions.Count} subscriptions";
        }

        return _store.LastRefresh is { } time
            ? $"Read at {time.ToString("HH:mm", CultureInfo.InvariantCulture)}"
            : "Not read yet";
    }

    // The tables show the signed-in user. The subscription name is added only when that
    // user has several subscriptions.
    private string AccountFor(SubscriptionInfo subscription) =>
        _store.Subscriptions.Count(s => s.User == subscription.User) > 1
            ? LabelFor(subscription)
            : subscription.User;

    // Two accounts often give their subscriptions the same name, so the user is shown too.
    private static string LabelFor(SubscriptionInfo subscription) =>
        $"{subscription.Name} ({subscription.User})";
}
