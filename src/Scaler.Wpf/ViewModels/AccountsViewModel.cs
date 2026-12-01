using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Scaler.Core.Cloud;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

public enum AccountState
{
    Reading,
    Active,
    PartlyRead,
    SignInNeeded,
    Disabled,
}

public sealed record AccountRow(
    SubscriptionInfo Subscription,
    AccountState State,
    string AutomationAccounts,
    IReadOnlyList<string> Problems)
{
    public string StateText => State switch
    {
        AccountState.Reading => "Reading…",
        AccountState.Active => "Active",
        AccountState.PartlyRead => "Partly read",
        AccountState.SignInNeeded => "Sign-in needed",
        _ => $"Subscription {Subscription.State.ToLowerInvariant()}",
    };

    public bool NeedsSignIn => State == AccountState.SignInNeeded;
}

/// <summary>The subscriptions the Azure CLI is signed in to, and how to add or restore one.</summary>
public sealed partial class AccountsViewModel : PageViewModel
{
    public const string AddAccountCommand = "az login";

    private readonly InventoryStore _store;
    private readonly IClipboardService _clipboard;

    [ObservableProperty]
    private IReadOnlyList<AccountRow> _rows = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _cliMissing;

    [ObservableProperty]
    private string? _problem;

    /// <summary>Confirms that a command was copied, or says why it was not.</summary>
    [ObservableProperty]
    private string? _copyResult;

    public AccountsViewModel(InventoryStore store, IClipboardService clipboard)
        : base("Accounts")
    {
        _store = store;
        _clipboard = clipboard;
        _store.Changed += (_, _) => Rebuild();
    }

    public string SignInHint => AddAccountCommand;

    [RelayCommand]
    private Task RefreshAsync() => _store.RefreshAsync();

    [RelayCommand]
    private void Copy(string command) =>
        CopyResult = _clipboard.TrySetText(command)
            ? $"Copied: {command}. Run it in a terminal, then refresh."
            : "The clipboard is busy. Try again.";

    private void Rebuild()
    {
        var read = _store.Inventories.ToDictionary(i => i.Subscription.Id, StringComparer.OrdinalIgnoreCase);
        Rows = [.. _store.Subscriptions.Select(s => RowFor(s, read.GetValueOrDefault(s.Id)))];
        IsLoading = _store.IsLoading;
        CliMissing = !_store.CliFound;
        Problem = _store.Problem;
    }

    private static AccountRow RowFor(SubscriptionInfo subscription, SubscriptionInventory? inventory)
    {
        var state = inventory switch
        {
            null => AccountState.Reading,
            { SignInNeeded: true } => AccountState.SignInNeeded,
            _ when !subscription.IsEnabled => AccountState.Disabled,
            { Problems.Count: > 0 } => AccountState.PartlyRead,
            _ => AccountState.Active,
        };

        var automation = inventory switch
        {
            null => "…",
            { AutomationAccounts.Count: 0, Problems.Count: > 0 } => "Unknown",
            { AutomationAccounts.Count: 0 } => "None",
            _ => string.Join(", ", inventory.AutomationAccounts.Select(a => a.Name).Order()),
        };

        return new AccountRow(subscription, state, automation, inventory?.Problems ?? []);
    }
}
