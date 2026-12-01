using System.Collections.ObjectModel;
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

public sealed record TenantOption(SubscriptionInfo Subscription, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A tenant on which the app's own sign-in can be tried.</summary>
public sealed partial class TenantRow(string tenantId, string label) : ObservableObject
{
    public const string NotTested = "Not tested";

    [ObservableProperty]
    private string _result = NotTested;

    [ObservableProperty]
    private CheckState _state = CheckState.Info;

    /// <summary>True when the tenant is saved for the registration shown.</summary>
    [ObservableProperty]
    private bool _isSaved;

    public string TenantId { get; } = tenantId;

    public string Label { get; } = label;

    /// <summary>The signed-in user, once the test passed.</summary>
    public string? User { get; set; }
}

/// <summary>
/// Chooses between the Azure CLI session and the user's own app registration. The method
/// changes only when one of the buttons at the bottom is used.
/// </summary>
public sealed partial class SignInViewModel : PageViewModel
{
    private const string Checking = "Checking…";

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
    [NotifyPropertyChangedFor(nameof(UsesOwn), nameof(UsesCli))]
    private int _methodIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCreate), nameof(IsPortal))]
    private int _howIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRegistration))]
    [NotifyCanExecuteChangedFor(nameof(UseOwnCommand))]
    private string _clientId = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _appName = "Azure Plan Scheduler";

    [ObservableProperty]
    private IReadOnlyList<TenantOption> _homeTenants = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private TenantOption? _selectedHomeTenant;

    [ObservableProperty]
    private string _newTenantId = "";

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(UseOwnCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _cliStatus = "";

    [ObservableProperty]
    private string _cliTenants = "";

    /// <summary>True while a browser sign-in is open, so it can be cancelled.</summary>
    [ObservableProperty]
    private bool _isWaitingForBrowser;

    private CancellationTokenSource? _browserWait;
    private bool _cancelled;

    // Asked from the CLI only while the app signs in with its own registration.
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
        ILogger<SignInViewModel> log)
        : base("Set up sign-in")
    {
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
        _inventory.Changed += (_, _) => ReadTenants();
    }

    public IReadOnlyList<string> Methods { get; } = ["Azure CLI session", "Own app registration (optional)"];

    public IReadOnlyList<string> Hows { get; } = ["Create it for me", "Use the Azure portal", "I already have one"];

    public ObservableCollection<TenantRow> Tenants { get; } = [];

    public bool UsesOwn => MethodIndex == 1;

    public bool UsesCli => !UsesOwn;

    public bool IsCreate => HowIndex == 0;

    public bool IsPortal => HowIndex == 1;

    public bool IsIdle => !IsBusy;

    /// <summary>True when a client ID is filled in, so there is nothing to create.</summary>
    public bool HasRegistration => Guid.TryParse(ClientId.Trim(), out _);

    public string Preview =>
        $"Creates an app registration named \"{AppName}\" in "
        + $"{SelectedHomeTenant?.Label ?? "the tenant you choose"}.\n"
        + "Accounts: any organization and personal Microsoft accounts. "
        + $"Redirect address: {AppRegistrationRequest.RedirectUri}. "
        + "Permission: Azure Resource Manager, user_impersonation. No secret.";

    public override async Task ShownAsync()
    {
        var signIn = _settings.Current.SignIn;
        MethodIndex = signIn.Method == SignInMethod.OwnRegistration ? 1 : 0;
        if (ClientId.Length == 0)
        {
            ClientId = signIn.ClientId ?? "";
            HowIndex = ClientId.Length > 0 ? 2 : 0;
        }

        Message = null;
        CliStatus = _cli.IsInstalled() ? "Installed" : "Not found on this PC";
        ReadTenants();
        await Task.WhenAll(CheckSavedAsync(), ListCliTenantsAsync());
    }

    // With its own registration the app reads only the saved tenants. Those the Azure CLI
    // knows are listed too, so another one can be tested without typing its ID, and a
    // registration can still be created in one of them.
    private async Task ListCliTenantsAsync()
    {
        if (_settings.Current.SignIn.Method != SignInMethod.OwnRegistration)
        {
            return;
        }

        try
        {
            var list = await Task.Run(() => _cliAccounts.GetAsync());
            _cliList = list.Subscriptions;
            ReadTenants();
        }
        catch (Exception error)
        {
            // Only a convenience: a tenant can still be added by its ID.
            _log.LogWarning(error, "The tenants of the Azure CLI could not be listed");
        }
    }

    partial void OnClientIdChanged(string value)
    {
        // A passed test says nothing about another registration.
        foreach (var row in Tenants)
        {
            row.User = null;
            row.Result = TenantRow.NotTested;
            row.State = CheckState.Info;
        }

        MarkSaved();
    }

    // Removing is the only way a saved tenant is dropped.
    [RelayCommand]
    private void RemoveTenant(TenantRow row)
    {
        if (IsBusy
            || !_confirm.Confirm(
                "Remove this tenant?",
                $"The app stops reading {row.Label} and forgets which account signed in to it. "
                + "Nothing changes in Azure."))
        {
            return;
        }

        var clientId = ClientId.Trim();
        if (!Save(s => s.Accounts = [.. s.Accounts.Where(a => !SameTenant(a.TenantId, row.TenantId))]))
        {
            return;
        }

        try
        {
            _browser.Forget(clientId, row.TenantId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(error, "The sign-in record of tenant {Tenant} was not deleted", row.TenantId);
        }

        Tenants.Remove(row);
        Message = "The tenant was removed.";
        UseOwnCommand.NotifyCanExecuteChanged();
        if (_settings.Current.SignIn.Method == SignInMethod.OwnRegistration)
        {
            _credentials.Reset();
            _ = ReadAgainAsync();
        }
    }

    // The tenants saved for the registration shown; none for another registration.
    private List<AccountSettings> Saved() =>
        string.Equals(_settings.Current.SignIn.ClientId, ClientId.Trim(), StringComparison.OrdinalIgnoreCase)
            ? [.. _settings.Current.Accounts]
            : [];

    private void MarkSaved()
    {
        var saved = Saved();
        foreach (var row in Tenants)
        {
            var account = saved.FirstOrDefault(a => SameTenant(a.TenantId, row.TenantId));
            row.IsSaved = account is not null;
            if (account is not null && row.User is null && row.Result == TenantRow.NotTested)
            {
                row.Result = Describe("Saved", account);
            }
        }
    }

    // Asks each saved sign-in for a token, which never opens a browser. A tenant tested
    // since the app started already shows its answer.
    private Task CheckSavedAsync()
    {
        var clientId = ClientId.Trim();
        var saved = Saved();
        return Task.WhenAll(Tenants
            .Where(t => t.IsSaved && t.User is null)
            .Select(t => CheckAsync(clientId, t, saved.First(a => SameTenant(a.TenantId, t.TenantId))))
            .ToList());
    }

    private async Task CheckAsync(string clientId, TenantRow row, AccountSettings account)
    {
        row.Result = Checking;
        row.State = CheckState.Info;
        var (result, state) = (Describe("Signed in", account), CheckState.Ok);
        try
        {
            await Task.Run(async () => await _browser.SilentCredential(clientId, row.TenantId)
                .GetTokenAsync(new TokenRequestContext(Scopes), CancellationToken.None));
        }
        catch (CredentialUnavailableException error)
        {
            _log.LogInformation(error, "Tenant {Tenant} needs a new sign-in", row.TenantId);
            (result, state) = ("Sign-in needed", CheckState.Attention);
        }
        catch (Exception error)
        {
            _log.LogWarning(error, "The sign-in of tenant {Tenant} could not be checked", row.TenantId);
            (result, state) = ("Could not check", CheckState.Info);
        }

        // A test or another client ID in the meantime says more than this check.
        if (row.Result == Checking)
        {
            row.Result = result;
            row.State = state;
        }
    }

    private static string Describe(string what, AccountSettings account) =>
        account.DisplayName is { Length: > 0 } name ? $"{what} as {name}" : what;

    private static bool SameTenant(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void AddTenant()
    {
        if (!Guid.TryParse(NewTenantId.Trim(), out var tenant))
        {
            Message = "A tenant ID looks like 00000000-0000-0000-0000-000000000000.";
            return;
        }

        AddRow(tenant.ToString("D"), $"Tenant {tenant:D}");
        NewTenantId = "";
        Message = null;
    }

    [RelayCommand]
    private async Task CreateRegistrationAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var name = AppName.Trim();
        if (AppRegistrationRequest.NameProblem(name) is { } problem)
        {
            Message = problem;
            return;
        }

        if (SelectedHomeTenant is not { } home)
        {
            Message = "Choose the tenant. It comes from your Azure CLI sign-in.";
            return;
        }

        if (!_confirm.Confirm("Create the app registration?", $"This changes Microsoft Entra ID.\n\n{Preview}"))
        {
            Message = "Nothing was created.";
            return;
        }

        await RunAsync("Creating the registration…", async () =>
        {
            var result = await Task.Run(() => _registration.CreateAsync(home.Subscription, name));
            ClientId = result.ClientId;
            Message = result.Created
                ? "Created. Now test the sign-in on each tenant below."
                : "A registration with that name already exists. Its client ID was filled in; nothing was created.";
        });
    }

    [RelayCommand]
    private async Task TestAsync(TenantRow row)
    {
        if (IsBusy)
        {
            return;
        }

        if (!Guid.TryParse(ClientId.Trim(), out _))
        {
            Message = "Enter the Application (client) ID first.";
            return;
        }

        row.Result = "Waiting for the browser…";
        row.State = CheckState.Info;
        var clientId = ClientId.Trim();
        var passed = await RunAsync(
            "Finish signing in with the browser window that opens. If the browser shows an error, note it, "
            + "then cancel.",
            async () =>
            {
                _log.LogInformation("Browser sign-in test started for tenant {Tenant}", row.TenantId);
                row.User = await SignInInBrowserAsync(clientId, row.TenantId);
                row.Result = $"Signed in as {row.User}";
                row.State = CheckState.Ok;
                Message = "The test passed.";
                _log.LogInformation("Browser sign-in test passed for tenant {Tenant}", row.TenantId);
            });

        if (!passed)
        {
            row.User = null;
            row.Result = _cancelled ? "Cancelled" : "Failed";
            row.State = CheckState.Attention;
        }

        UseOwnCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CancelSignIn()
    {
        _cancelled = true;
        _browserWait?.Cancel();
    }

    private async Task<string> SignInInBrowserAsync(string clientId, string tenantId)
    {
        using var limit = new CancellationTokenSource(BrowserWait);
        _browserWait = limit;
        IsWaitingForBrowser = true;
        try
        {
            // Off the UI thread: called on it, the library kept the window from redrawing
            // until the browser answered. WaitAsync lets Cancel return even if the
            // library keeps waiting.
            return await Task.Run(() => _browser.SignInAsync(clientId, tenantId, limit.Token), limit.Token)
                .WaitAsync(limit.Token);
        }
        finally
        {
            IsWaitingForBrowser = false;
            _browserWait = null;
        }
    }

    private bool CanUseOwn() =>
        !IsBusy
        && Guid.TryParse(ClientId.Trim(), out _)
        && (Tenants.Any(t => t.User is not null) || Saved().Count > 0);

    // Saves the tenants already saved for this registration and those that passed now.
    [RelayCommand(CanExecute = nameof(CanUseOwn))]
    private void UseOwn()
    {
        var accounts = Saved();
        foreach (var row in Tenants.Where(t => t.User is not null))
        {
            var passed = new AccountSettings(row.TenantId, row.User);
            var index = accounts.FindIndex(a => SameTenant(a.TenantId, row.TenantId));
            if (index < 0)
            {
                accounts.Add(passed);
            }
            else
            {
                accounts[index] = passed;
            }
        }

        Apply(s =>
        {
            s.SignIn.Method = SignInMethod.OwnRegistration;
            s.SignIn.ClientId = ClientId.Trim();
            s.SignIn.SetupDone = true;
            s.Accounts = accounts;
        });
    }

    [RelayCommand]
    private void UseCli() => Apply(s =>
    {
        s.SignIn.Method = SignInMethod.AzureCli;
        s.SignIn.SetupDone = true;
    });

    /// <summary>Leaves the method as it is.</summary>
    [RelayCommand]
    private void Skip()
    {
        if (Save(s => s.SignIn.SetupDone = true))
        {
            _navigator.Back();
        }
    }

    private void Apply(Action<AppSettings> change)
    {
        if (!Save(change))
        {
            return;
        }

        _credentials.Reset();
        _navigator.Back();
        _ = ReadAgainAsync();
    }

    private bool Save(Action<AppSettings> change)
    {
        try
        {
            _settings.Update(change);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.LogError(error, "Sign-in settings not saved");
            Message = "The choice could not be saved.";
            return false;
        }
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

    // True when the action finished. Every failure is shown instead of closing the screen.
    private async Task<bool> RunAsync(string working, Func<Task> action)
    {
        IsBusy = true;
        _cancelled = false;
        Message = working;
        try
        {
            await action();
            return true;
        }
        catch (OperationCanceledException)
        {
            Message = _cancelled ? "The sign-in was cancelled." : "It took too long and was stopped.";
            _log.LogWarning("A sign-in action ended: {Reason}", Message);
            return false;
        }
        catch (Exception error)
        {
            _log.LogWarning(error, "A sign-in action failed");
            var first = error.Message.Split('\n', 2)[0].Trim();
            Message = SecretRedactor.Redact(first);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ReadTenants()
    {
        var byTenant = ByTenant(_inventory.Subscriptions);

        // Creating a registration uses the CLI, so only its subscriptions qualify. With
        // the CLI method they are what the app has read.
        var cli = _settings.Current.SignIn.Method == SignInMethod.AzureCli ? byTenant : ByTenant(_cliList);
        var options = cli.Select(g => new TenantOption(g.First(), LabelFor(g.Key, g.First().User))).ToList();
        if (!options.SequenceEqual(HomeTenants))
        {
            var chosen = SelectedHomeTenant?.Subscription.TenantId;
            HomeTenants = options;
            SelectedHomeTenant = options.FirstOrDefault(o => o.Subscription.TenantId == chosen)
                                 ?? options.FirstOrDefault();
        }

        foreach (var group in byTenant)
        {
            AddRow(group.Key, LabelFor(group.Key, group.First().User));
        }

        foreach (var account in _settings.Current.Accounts)
        {
            AddRow(account.TenantId, LabelFor(account.TenantId, account.DisplayName ?? ""));
        }

        foreach (var group in cli)
        {
            AddRow(group.Key, LabelFor(group.Key, group.First().User));
        }

        CliTenants = cli.Count == 0 ? "None read yet" : string.Join(", ", cli.Select(g => g.First().User));
        MarkSaved();
    }

    private void AddRow(string tenantId, string label)
    {
        if (!Tenants.Any(t => SameTenant(t.TenantId, tenantId)))
        {
            Tenants.Add(new TenantRow(tenantId, label));
        }
    }

    private static List<IGrouping<string, SubscriptionInfo>> ByTenant(IEnumerable<SubscriptionInfo> subscriptions) =>
    [
        .. subscriptions
            .Where(s => s.TenantId.Length > 0)
            .GroupBy(s => s.TenantId, StringComparer.OrdinalIgnoreCase),
    ];

    private static string LabelFor(string tenantId, string user) =>
        user.Length == 0 ? $"Tenant {tenantId}" : $"{user} · {tenantId}";
}
