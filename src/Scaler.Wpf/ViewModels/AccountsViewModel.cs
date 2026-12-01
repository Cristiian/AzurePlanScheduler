using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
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
    IReadOnlyList<string> Problems,
    bool UsesRegistration = false)
{
    public string Method => UsesRegistration ? "App registration" : "Azure CLI";

    /// <summary>True when running the CLI command restores access.</summary>
    public bool NeedsCliSignIn => NeedsSignIn && !UsesRegistration;

    public bool NeedsOwnSignIn => NeedsSignIn && UsesRegistration;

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

/// <summary>The signed-in subscriptions, and how to add or restore one.</summary>
public sealed partial class AccountsViewModel : PageViewModel
{
    private readonly InventoryStore _store;
    private readonly IClipboardService _clipboard;
    private readonly INavigator _navigator;
    private readonly ISettingsService _settings;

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

    public AccountsViewModel(
        InventoryStore store,
        IClipboardService clipboard,
        INavigator navigator,
        ISettingsService settings,
        AddAccountViewModel addAccount)
        : base("Accounts")
    {
        AddAccount = addAccount;
        _store = store;
        _clipboard = clipboard;
        _navigator = navigator;
        _settings = settings;
        _store.Changed += (_, _) => Rebuild();
    }

    public AddAccountViewModel AddAccount { get; }

    // The sign-in screen may have changed how a tenant is read.
    public override Task ShownAsync()
    {
        AddAccount.Refresh();
        Rebuild();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void OpenSignInSetup() => _navigator.OpenSignIn();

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
        Problem = _store.Problem ?? (_store.Notices.Count > 0 ? string.Join(' ', _store.Notices) : null);
    }

    private AccountRow RowFor(SubscriptionInfo subscription, SubscriptionInventory? inventory)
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

        return new AccountRow(
            subscription, state, automation, inventory?.Problems ?? [],
            _settings.Current.RegistrationFor(subscription.TenantId) is not null);
    }
}
