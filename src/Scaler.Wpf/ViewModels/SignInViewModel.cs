using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using Azure.Core;
using Azure.Identity;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Logging;
using Scaler.Core.Settings;
using Scaler.Core.SignIn;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <summary>
/// Chooses, tenant by tenant, between the Azure CLI session and an app registration of the
/// tenant's own. A tenant changes only after a sign-in that worked, or a button of its own.
/// </summary>
public sealed partial class SignInViewModel : PageViewModel
{
    private static readonly TimeSpan BrowserWait = TimeSpan.FromMinutes(5);
    private static readonly string[] Scopes = ["https://management.azure.com/.default"];

    private readonly ISettingsService _settings;
    private readonly InventoryStore _inventory;
    private readonly ICredentialFactory _credentials;
    private readonly IBrowserSignIn _browser;
    private readonly IAppRegistrationService _registration;
    private readonly IConfirmService _confirm;
    private readonly INavigator _navigator;
    private readonly ICliLocator _cli;
    private readonly ICliSubscriptionSource _cliAccounts;
    private readonly ILogger<SignInViewModel> _log;

    [ObservableProperty]
    private string _appName = "Azure Plan Scheduler";

    [ObservableProperty]
    private string _newTenantId = "";

    /// <summary>About the screen as a whole; each tenant has its own message.</summary>
    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    [ObservableProperty]
    private string _cliSummary = "";

    private CancellationTokenSource? _browserWait;
    private bool _cancelled;
    private IReadOnlyList<SubscriptionInfo> _cliList = [];

    public SignInViewModel(
        ISettingsService settings,
        InventoryStore inventory,
        ICredentialFactory credentials,
        IBrowserSignIn browser,
        IAppRegistrationService registration,
        IConfirmService confirm,
        INavigator navigator,
        ICliLocator cli,
        ICliSubscriptionSource cliAccounts,
        AddAccountViewModel addAccount,
        ILogger<SignInViewModel> log)
        : base("Set up sign-in")
    {
        AddAccount = addAccount;
        // A new account brings its tenants to this screen at once.
        addAccount.Added += ListCliTenantsAsync;
        _settings = settings;
        _inventory = inventory;
        _credentials = credentials;
        _browser = browser;
        _registration = registration;
        _confirm = confirm;
        _navigator = navigator;
        _cli = cli;
        _cliAccounts = cliAccounts;
        _log = log;
    }

    /// <summary>The saved tenants and those the Azure CLI knows, plus any added by ID.</summary>
    public ObservableCollection<TenantRow> Tenants { get; } = [];

    public bool IsIdle => !IsBusy;

    public AddAccountViewModel AddAccount { get; }

    public override async Task ShownAsync()
    {
        Message = null;
        AddAccount.Refresh();
        if (!IsBusy)
        {
            foreach (var row in Tenants)
            {
                row.Attempt = null;
                row.Message = null;
            }
        }

        ReadTenants();
        foreach (var row in Tenants.Where(t => t.UsesRegistration || t.CliKnows))
        {
            // Each visit starts on the method in use, not on the tab last looked at.
            row.MethodIndex = row.UsesRegistration ? 1 : 0;
        }

        await Task.WhenAll(CheckSavedAsync(), ListCliTenantsAsync());
    }

    private async Task ListCliTenantsAsync()
    {
        try
        {
            var list = await Task.Run(() => _cliAccounts.GetAsync());
            _cliList = list.Subscriptions;
            ReadTenants();
        }
        catch (Exception error)
        {
            // A tenant can still be added by its ID.
            _log.LogWarning(error, "The tenants of the Azure CLI could not be listed");
        }
    }

    [RelayCommand]
    private void AddTenant()
    {
        if (!Guid.TryParse(NewTenantId.Trim(), out var tenant))
        {
            Message = "A tenant ID looks like 00000000-0000-0000-0000-000000000000.";
            return;
        }

        var row = Row(tenant.ToString("D"));
        row.MethodIndex = 1;
        Update(row);
        NewTenantId = "";
        Message = null;
    }

    [RelayCommand]
    private async Task CreateRegistrationAsync(TenantRow row)
    {
        if (IsBusy)
        {
            return;
        }

        var name = AppName.Trim();
        if (AppRegistrationRequest.NameProblem(name) is { } problem)
        {
            row.Message = problem;
            return;
        }

        if (row.Cli is not { } home)
        {
            row.Message = $"Creating it here needs an Azure CLI session for this tenant. Run: {row.LoginCommand}";
            return;
        }

        var question =
            $"This changes Microsoft Entra ID.\n\nCreates an app registration named \"{name}\" in {row.Label}.\n"
            + "Accounts: any organization and personal Microsoft accounts. "
            + $"Redirect address: {AppRegistrationRequest.RedirectUri}. "
            + "Permission: Azure Resource Manager, user_impersonation. No secret.";
        if (row.ClientId.Trim().Length > 0)
        {
            question += "\n\nIts client ID replaces the one in the box.";
        }

        if (!_confirm.Confirm("Create the app registration?", question))
        {
            row.Message = "Nothing was created.";
            return;
        }

        await RunAsync(row, "Creating the registration…", async () =>
        {
            var result = await Task.Run(() => _registration.CreateAsync(home, name));
            row.ClientId = result.ClientId;
            row.Message = result.Created
                ? "Created. Now sign in to start using it."
                : "A registration with that name already exists in this tenant. Its client ID was filled in; "
                  + "nothing was created. Now sign in to start using it.";
        });
    }

    // Saves the tenant only when the sign-in worked, so a failure leaves it as it was.
    [RelayCommand]
    private async Task SignInAsync(TenantRow row)
    {
        if (IsBusy)
        {
            return;
        }

        var clientId = row.ClientId.Trim();
        if (!Guid.TryParse(clientId, out _))
        {
            row.Message = "Enter the Application (client) ID first.";
            return;
        }

        row.Attempt = "Waiting for the browser…";
        var user = "";
        var passed = await RunAsync(
            row,
            "Finish signing in with the browser window that opens. If the browser shows an error, note it, "
            + "then cancel.",
            async () =>
            {
                _log.LogInformation("Browser sign-in started for tenant {Tenant}", row.TenantId);
                user = await SignInInBrowserAsync(row, clientId);
                _log.LogInformation("Browser sign-in passed for tenant {Tenant}", row.TenantId);
            });

        if (!passed)
        {
            row.Attempt = _cancelled ? "Sign-in cancelled" : "Sign-in failed";
            return;
        }

        var before = row.Saved?.ClientId;
        var account = new AccountSettings(row.TenantId, user, clientId);
        if (!Save(row, s =>
            {
                Replace(s.Accounts, account);
                s.SignIn.SetupDone = true;
            }))
        {
            row.Attempt = "Not saved";
            return;
        }

        if (before is not null && !string.Equals(before, clientId, StringComparison.OrdinalIgnoreCase))
        {
            Forget(before, row.TenantId);
        }

        row.Attempt = null;
        row.Check = SignInCheck.SignedIn;
        row.Message = $"Signed in as {user}. The app now reads this tenant with this registration.";
        ReadAzureAgain();
    }

    // Keeps the client ID, so the tenant can go back to its registration by signing in.
    [RelayCommand]
    private void UseCli(TenantRow row)
    {
        if (IsBusy || !row.CanSwitchToCli)
        {
            return;
        }

        var account = row.Saved! with { Method = SignInMethod.AzureCli };
        if (!Save(row, s => Replace(s.Accounts, account)))
        {
            return;
        }

        row.Attempt = null;
        row.Check = SignInCheck.None;
        row.Message = "The app now reads this tenant with the Azure CLI. Its client ID is kept.";
        ReadAzureAgain();
    }

    [RelayCommand]
    private void Remove(TenantRow row)
    {
        if (IsBusy || row.Saved is not { } saved)
        {
            return;
        }

        var after = row.CliKnows ? "It reads the tenant with the Azure CLI." : "It stops reading the tenant.";
        if (!_confirm.Confirm(
                "Remove this registration?",
                $"The app stops using the registration saved for {row.Label} and forgets which account "
                + $"signed in. {after} Nothing changes in Azure."))
        {
            return;
        }

        if (!Save(row, s => s.Accounts = [.. s.Accounts.Where(a => !SameTenant(a.TenantId, row.TenantId))]))
        {
            return;
        }

        if (saved.ClientId is { } clientId)
        {
            Forget(clientId, row.TenantId);
        }

        if (row.CliKnows)
        {
            // The client ID stays in the box, so removing by mistake is easy to undo.
            row.MethodIndex = 0;
            row.Attempt = null;
            row.Check = SignInCheck.None;
            row.Message = "Removed. The app reads this tenant with the Azure CLI.";
        }
        else
        {
            Tenants.Remove(row);
            Message = "The tenant was removed.";
        }

        ReadAzureAgain();
    }

    [RelayCommand]
    private void CancelSignIn()
    {
        _cancelled = true;
        _browserWait?.Cancel();
    }

    /// <summary>Leaves the screen. Each change was saved when it was made.</summary>
    [RelayCommand]
    private void Done()
    {
        try
        {
            _settings.Update(s => s.SignIn.SetupDone = true);
            _navigator.Back();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.LogError(error, "Sign-in settings not saved");
            Message = "The choice could not be saved.";
        }
    }

    private async Task<string> SignInInBrowserAsync(TenantRow row, string clientId)
    {
        using var limit = new CancellationTokenSource(BrowserWait);
        _browserWait = limit;
        row.IsWaiting = true;
        try
        {
            // Off the UI thread: called on it, the library kept the window from redrawing
            // until the browser answered. WaitAsync lets Cancel return even if the
            // library keeps waiting.
            return await Task.Run(() => _browser.SignInAsync(clientId, row.TenantId, limit.Token), limit.Token)
                .WaitAsync(limit.Token);
        }
        finally
        {
            row.IsWaiting = false;
            _browserWait = null;
        }
    }

    // True when the action finished. Every failure is shown instead of closing the screen.
    private async Task<bool> RunAsync(TenantRow row, string working, Func<Task> action)
    {
        IsBusy = true;
        _cancelled = false;
        row.Message = working;
        try
        {
            await action();
            return true;
        }
        catch (OperationCanceledException)
        {
            row.Message = _cancelled ? "The sign-in was cancelled." : "It took too long and was stopped.";
            _log.LogWarning("A sign-in action ended: {Reason}", row.Message);
            return false;
        }
        catch (Exception error)
        {
            _log.LogWarning(error, "A sign-in action failed");
            var first = error.Message.Split('\n', 2)[0].Trim();
            row.Message = SecretRedactor.Redact(first);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool Save(TenantRow row, Action<AppSettings> change)
    {
        try
        {
            _settings.Update(change);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.LogError(error, "Sign-in settings not saved");
            row.Message = "The choice could not be saved.";
            return false;
        }
    }

    private void Forget(string clientId, string tenantId)
    {
        try
        {
            _browser.Forget(clientId, tenantId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CredentialUnavailableException)
        {
            _log.LogWarning(error, "The sign-in record of tenant {Tenant} was not deleted", tenantId);
        }
    }

    private void ReadAzureAgain()
    {
        ReadTenants();
        _credentials.Reset();
        _ = ReadAgainAsync();
    }

    private async Task ReadAgainAsync()
    {
        try
        {
            await _inventory.RestartAsync();
        }
        catch (Exception error)
        {
            _log.LogError(error, "Reading Azure after the sign-in change failed");
        }
    }

    // Asks each saved sign-in for a token, which never opens a browser.
    private Task CheckSavedAsync() => Task.WhenAll(Tenants
        .Where(t => t.UsesRegistration && t.Attempt is null)
        .Select(CheckAsync)
        .ToList());

    private async Task CheckAsync(TenantRow row)
    {
        var clientId = row.Saved!.ClientId!;
        row.Check = SignInCheck.Checking;
        var answer = SignInCheck.SignedIn;
        try
        {
            await Task.Run(async () => await _browser.SilentCredential(clientId, row.TenantId)
                .GetTokenAsync(new TokenRequestContext(Scopes), CancellationToken.None));
        }
        catch (CredentialUnavailableException error)
        {
            _log.LogInformation(error, "Tenant {Tenant} needs a new sign-in", row.TenantId);
            answer = SignInCheck.SignInNeeded;
        }
        catch (Exception error)
        {
            _log.LogWarning(error, "The sign-in of tenant {Tenant} could not be checked", row.TenantId);
            answer = SignInCheck.Unknown;
        }

        // A sign-in or another change in the meantime says more than this check.
        if (row.Check == SignInCheck.Checking && row.Saved?.ClientId == clientId)
        {
            row.Check = answer;
        }
    }

    private void ReadTenants()
    {
        foreach (var account in _settings.Current.Accounts)
        {
            Row(account.TenantId);
        }

        foreach (var subscription in _cliList.Where(s => s.TenantId.Length > 0))
        {
            Row(subscription.TenantId);
        }

        foreach (var row in Tenants)
        {
            Update(row);
        }

        var users = _cliList.Select(s => s.User).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        CliSummary = !_cli.IsInstalled() ? "Azure CLI: not found on this PC."
            : users.Count == 0 ? "Azure CLI: installed. No account read yet."
            : $"Azure CLI: signed in as {string.Join(", ", users)}.";
        MarkShared();
    }

    // The row of a tenant, adding it when it is new.
    private TenantRow Row(string tenantId)
    {
        if (Tenants.FirstOrDefault(t => SameTenant(t.TenantId, tenantId)) is { } known)
        {
            return known;
        }

        var saved = SavedFor(tenantId);
        var row = new TenantRow(tenantId)
        {
            ClientId = saved?.ClientId ?? "",
            MethodIndex = saved?.UsesRegistration == true ? 1 : 0,
            Saved = saved,
        };
        row.PropertyChanged += OnRowChanged;
        Tenants.Add(row);
        return row;
    }

    private void Update(TenantRow row)
    {
        row.Saved = SavedFor(row.TenantId);
        row.Cli = _cliList.FirstOrDefault(s => SameTenant(s.TenantId, row.TenantId));
        var user = row.Saved?.DisplayName is { Length: > 0 } name ? name : row.Cli?.User;
        row.Label = string.IsNullOrEmpty(user) ? $"Tenant {row.TenantId}" : $"{user} · {row.TenantId}";
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (sender is TenantRow row && change.PropertyName == nameof(TenantRow.ClientId))
        {
            // What an earlier sign-in said does not apply to another client ID.
            if (!IsBusy)
            {
                row.Attempt = null;
            }

            MarkShared();
        }
    }

    // Tenants are independent only while each has its own registration, so say when not.
    private void MarkShared()
    {
        foreach (var row in Tenants)
        {
            var clientId = row.ClientId.Trim();
            var other = clientId.Length == 0
                ? null
                : Tenants.FirstOrDefault(t => t != row && t.UsesRegistration
                    && string.Equals(t.Saved!.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
            var inUse = row.UsesRegistration
                        && string.Equals(row.Saved!.ClientId, clientId, StringComparison.OrdinalIgnoreCase);
            row.Shared = other is null ? null
                : inUse ? $"{other.Label} uses this client ID too, so both depend on one registration."
                : $"{other.Label} uses this client ID. Using it here would make both depend on one registration.";
        }
    }

    private AccountSettings? SavedFor(string tenantId) =>
        _settings.Current.Accounts.FirstOrDefault(a => SameTenant(a.TenantId, tenantId));

    private static void Replace(List<AccountSettings> accounts, AccountSettings account)
    {
        var index = accounts.FindIndex(a => SameTenant(a.TenantId, account.TenantId));
        if (index < 0)
        {
            accounts.Add(account);
        }
        else
        {
            accounts[index] = account;
        }
    }

    private static bool SameTenant(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
