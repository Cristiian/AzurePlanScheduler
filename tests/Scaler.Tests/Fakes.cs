using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Core.SignIn;
using Scaler.Wpf.Services;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

// Stand-ins for everything that would reach Azure, the screen or the disk. All names
// and IDs are made up.

internal static class Sample
{
    public const string TenantOne = "11111111-1111-1111-1111-111111111111";
    public const string TenantTwo = "33333333-3333-3333-3333-333333333333";
    public const string ClientId = "99999999-9999-9999-9999-999999999999";

    public static readonly SubscriptionInfo First = new("sub-1", "First", TenantOne, "a@example.com", "Enabled");
    public static readonly SubscriptionInfo Second = new("sub-2", "Second", TenantTwo, "b@example.com", "Enabled");

    public static SubscriptionInventory WithOneOfEach(SubscriptionInfo s) => new(
        s,
        [new AppServiceInfo(s.Id, "rg", $"app-{s.Id}", "plan", "B1 Basic", 1, "Running", $"/subscriptions/{s.Id}/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan")],
        [new SqlDatabaseInfo(s.Id, "rg", "server", $"db-{s.Id}", DatabaseModel.Dtu, "Basic", "Basic", 5, 2147483648, "Online")],
        [new DatabaseServerInfo(s.Id, "rg", $"pg-{s.Id}", ServerEngine.PostgreSql, "Standard_B1ms", "Ready")],
        [new AutomationAccountInfo(s.Id, "rg", $"automation-{s.Id}")],
        []);

    public static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}

internal sealed class FakeStore(SettingsLoadResult? result = null) : ISettingsStore
{
    private readonly SettingsLoadResult _result = result ?? new(new AppSettings());

    public int Saves { get; private set; }

    public bool FailSave { get; set; }

    public SettingsLoadResult Load() => _result;

    public void Save(AppSettings settings)
    {
        if (FailSave)
        {
            throw new IOException("disk full");
        }

        Saves++;
    }
}

internal sealed class FakeSource : ICliSubscriptionSource
{
    public SubscriptionList Answer { get; set; } = new(true, [Sample.First, Sample.Second]);

    public int Calls { get; private set; }

    public Task<SubscriptionList> GetAsync(CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(Answer);
    }
}

internal sealed class FakeReader(Func<SubscriptionInfo, Task<SubscriptionInventory>>? read = null) : IResourceReader
{
    public Task<SubscriptionInventory> ReadAsync(
        SubscriptionInfo subscription,
        CancellationToken cancellationToken = default) =>
        read?.Invoke(subscription) ?? Task.FromResult(Sample.WithOneOfEach(subscription));
}

internal sealed class FakeAutomationReader(Func<AutomationRef, AutomationDetails>? read = null) : IAutomationReader
{
    public Task<AutomationDetails> ReadAsync(AutomationRef account, CancellationToken cancellationToken = default) =>
        Task.FromResult(read?.Invoke(account) ?? new AutomationDetails(account, null, [], [], [], [], [], []));
}

internal sealed class FakeDetailsReader : IResourceDetailsReader
{
    public Func<AppServiceInfo, AppDetails>? App { get; init; }

    public DatabaseDetails Database { get; init; } = new(false, "Geo", 7, 24, []);

    public Task<AppDetails> ReadAppAsync(
        SubscriptionInfo subscription,
        AppServiceInfo app,
        CancellationToken cancellationToken = default) => Task.FromResult(App!(app));

    public Task<DatabaseDetails> ReadDatabaseAsync(
        SubscriptionInfo subscription,
        SqlDatabaseInfo database,
        CancellationToken cancellationToken = default) => Task.FromResult(Database);
}

internal sealed class FakeDirectory : IDirectoryReader
{
    public List<string> Read { get; } = [];

    public Func<string, PrincipalInfo> Answer { get; init; } = id => new PrincipalInfo(id, id, false, []);

    public Task<PrincipalInfo> ReadPrincipalAsync(
        SubscriptionInfo subscription,
        string principalId,
        CancellationToken cancellationToken = default)
    {
        lock (Read)
        {
            Read.Add(principalId);
        }

        return Task.FromResult(Answer(principalId));
    }
}

/// <summary>Answers Azure requests from a table of paths; the query is ignored.</summary>
internal sealed class FakeArm : IArmRest
{
    private readonly Dictionary<string, string> _answers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Exception> _failures = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Tenant, string Path)> Requests { get; } = [];

    public FakeArm Answer(string path, string json)
    {
        _answers[path] = json;
        return this;
    }

    public FakeArm Fail(string path, Exception error)
    {
        _failures[path] = error;
        return this;
    }

    public Task<JsonElement> GetAsync(SubscriptionInfo subscription, string path, CancellationToken cancellationToken = default)
    {
        var key = path.Split('?')[0];
        lock (Requests)
        {
            Requests.Add((subscription.TenantId, path));
        }

        if (_failures.TryGetValue(key, out var error))
        {
            return Task.FromException<JsonElement>(error);
        }

        return _answers.TryGetValue(key, out var json)
            ? Task.FromResult(Sample.Json(json))
            : Task.FromException<JsonElement>(new ArmRequestException(404, "NotFound", key));
    }

    public async Task<IReadOnlyList<JsonElement>> ListAsync(
        SubscriptionInfo subscription,
        string path,
        CancellationToken cancellationToken = default)
    {
        var answer = await GetAsync(subscription, path, cancellationToken);
        return [.. answer.GetProperty("value").EnumerateArray()];
    }
}

internal sealed class FakeCredential : TokenCredential
{
    public int Calls { get; private set; }

    public List<TokenRequestContext> Requests { get; } = [];

    public Exception? Failure { get; init; }

    public TimeSpan Lifetime { get; init; } = TimeSpan.FromHours(1);

    public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        Calls++;
        Requests.Add(requestContext);
        return Failure is null ? new AccessToken($"token-{Calls}", Now + Lifetime) : throw Failure;
    }

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        new(GetToken(requestContext, cancellationToken));
}

internal sealed class FakeCredentials(TokenCredential? credential = null) : ICredentialFactory
{
    private readonly TokenCredential _credential = credential ?? new FakeCredential();

    public int Resets { get; private set; }

    public TokenCredential For(SubscriptionInfo subscription) => _credential;

    public void Reset() => Resets++;
}

internal sealed class FakeHttp(Func<HttpRequestMessage, string?, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
{
    public List<(HttpMethod Method, Uri Address, string? Token, string? Body)> Requests { get; } = [];

    public TimeSpan? RetryAfter { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.Parameter, body));
        var (status, text) = answer(request, body);
        var response = new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        if (status == HttpStatusCode.TooManyRequests && RetryAfter is { } wait)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
        }

        return response;
    }
}

internal sealed class FakeThemes : IThemeService
{
    public List<ThemePreference> Applied { get; } = [];

    public void Apply(ThemePreference preference) => Applied.Add(preference);

    public void Track(Window window)
    {
    }
}

internal sealed class FakeClipboard : IClipboardService
{
    public string? Text { get; private set; }

    public bool TrySetText(string text)
    {
        Text = text;
        return true;
    }
}

internal sealed class FakeConfirm : IConfirmService
{
    public bool Answer { get; set; }

    public List<string> Asked { get; } = [];

    public bool Confirm(string title, string message)
    {
        Asked.Add(message);
        return Answer;
    }
}

internal sealed class FakeBrowser : IBrowserSignIn
{
    public Dictionary<string, string> Users { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string ClientId, string TenantId)> SignIns { get; } = [];

    /// <summary>
    /// When set, the sign-in keeps the calling thread until this is signalled, as the
    /// real one did. It gives up after a few seconds so a test cannot hang.
    /// </summary>
    public ManualResetEventSlim? Holds { get; set; }

    /// <summary>Tenants whose saved sign-in no longer gives a token.</summary>
    public HashSet<string> Expired { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string ClientId, string TenantId)> Forgotten { get; } = [];

    public TokenCredential SilentCredential(string clientId, string tenantId) => new FakeCredential
    {
        Failure = Expired.Contains(tenantId) ? new CredentialUnavailableException("sign in again") : null,
    };

    public void Forget(string clientId, string tenantId) => Forgotten.Add((clientId, tenantId));

    public Task<string> SignInAsync(string clientId, string tenantId, CancellationToken cancellationToken = default)
    {
        SignIns.Add((clientId, tenantId));
        Holds?.Wait(TimeSpan.FromSeconds(5), CancellationToken.None);
        return Users.TryGetValue(tenantId, out var user)
            ? Task.FromResult(user)
            : Task.FromException<string>(new AuthenticationFailedException("consent required\nsecond line"));
    }
}

internal sealed class FakeRegistration : IAppRegistrationService
{
    public List<(SubscriptionInfo Home, string Name)> Calls { get; } = [];

    public RegistrationResult Result { get; set; } = new(true, Sample.ClientId);

    public Task<RegistrationResult> CreateAsync(
        SubscriptionInfo homeTenant,
        string name,
        CancellationToken cancellationToken = default)
    {
        Calls.Add((homeTenant, name));
        return Task.FromResult(Result);
    }
}

internal sealed class FakeCliLocator : ICliLocator
{
    public bool Installed { get; set; } = true;

    public bool IsInstalled() => Installed;
}

internal sealed class FakeCliLogin : ICliLogin
{
    public int Calls { get; private set; }

    /// <summary>What the sign-in does; by default it works and adds nothing.</summary>
    public Func<CancellationToken, Task<CliLoginResult>> Answer { get; set; } =
        _ => Task.FromResult(new CliLoginResult(true));

    public Task<CliLoginResult> LoginAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Answer(cancellationToken);
    }
}

/// <summary>Stands in for the Azure CLI: answers by the first words of the arguments.</summary>
internal sealed class FakeCliRunner : ICliRunner
{
    public List<(string Arguments, IReadOnlyDictionary<string, string>? Environment)> Runs { get; } = [];

    public Func<string, CliRun?> Answer { get; set; } = _ => new CliRun(0, "", []);

    public Task<CliRun?> RunAsync(
        string arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        Action<string>? errorLine = null,
        CancellationToken cancellationToken = default)
    {
        Runs.Add((arguments, environment));
        var run = Answer(arguments);
        foreach (var line in run?.Errors ?? [])
        {
            errorLine?.Invoke(line);
        }

        return Task.FromResult(run);
    }
}

/// <summary>Reports at once, on the calling thread.</summary>
internal sealed class Reports : IProgress<string>
{
    public List<string> Lines { get; } = [];

    public void Report(string value) => Lines.Add(value);
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The screens wired together with stand-ins.</summary>
internal sealed class App
{
    public App(SettingsLoadResult? stored = null)
    {
        Store = new FakeStore(stored);
        Settings = new SettingsService(Store);
        Inventory = new InventoryStore(Source, new FakeReader(s => Read(s)), NullLogger<InventoryStore>.Instance);
        Automation = new AutomationStore(
            Inventory, new FakeAutomationReader(r => ReadAutomation(r)), NullLogger<AutomationStore>.Instance);
        AddAccount = new AddAccountViewModel(
            CliLogin, CliLocator, Inventory, NullLogger<AddAccountViewModel>.Instance);
        SignIn = new SignInViewModel(
            Settings, Inventory, Credentials, Browser, Registration, Confirm, Navigator, CliLocator,
            Cli, AddAccount, NullLogger<SignInViewModel>.Instance);
    }

    public FakeCliLogin CliLogin { get; } = new();

    public FakeCliLocator CliLocator { get; } = new();

    public AddAccountViewModel AddAccount { get; }

    public FakeStore Store { get; }

    public SettingsService Settings { get; }

    public FakeSource Source { get; } = new();

    /// <summary>What the Azure CLI knows, as the sign-in screen asks for it.</summary>
    public FakeSource Cli { get; } = new() { Answer = new(true, []) };

    public Func<SubscriptionInfo, Task<SubscriptionInventory>> Read { get; set; } =
        s => Task.FromResult(Sample.WithOneOfEach(s));

    public Func<AutomationRef, AutomationDetails> ReadAutomation { get; set; } =
        r => new AutomationDetails(r, null, [], [], [], [], [], []);

    public InventoryStore Inventory { get; }

    public AutomationStore Automation { get; }

    public FakeCredentials Credentials { get; } = new();

    public FakeBrowser Browser { get; } = new();

    public FakeRegistration Registration { get; } = new();

    public FakeConfirm Confirm { get; } = new();

    public Navigator Navigator { get; } = new();

    public SignInViewModel SignIn { get; }

    /// <summary>Reads the made-up subscriptions and their Automation accounts.</summary>
    public async Task LoadAsync()
    {
        await Inventory.RefreshAsync();
        await Automation.WhenIdleAsync();
    }
}
