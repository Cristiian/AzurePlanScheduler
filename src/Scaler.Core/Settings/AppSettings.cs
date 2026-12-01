using System.Text.Json.Serialization;

namespace Scaler.Core.Settings;

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

public enum SignInMethod
{
    AzureCli,
    OwnRegistration,
}

/// <summary>The sign-in choices that are not about one tenant.</summary>
public sealed class SignInSettings
{
    /// <summary>False until the first-start sign-in screen has been answered.</summary>
    public bool SetupDone { get; set; }

    // The next two are read from files saved while one method served the whole app. The
    // store moves them to the tenants, so they are never written again.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SignInMethod? Method { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientId { get; set; }
}

/// <summary>
/// A tenant with an app registration of its own. Holds no credentials: a client ID is not
/// a secret.
/// </summary>
/// <param name="Method">
/// How the app reads the tenant now. The client ID is kept while the CLI is chosen.
/// </param>
public sealed record AccountSettings(
    string TenantId,
    string? DisplayName = null,
    string? ClientId = null,
    SignInMethod Method = SignInMethod.OwnRegistration)
{
    [JsonIgnore]
    public bool UsesRegistration => Method == SignInMethod.OwnRegistration && !string.IsNullOrEmpty(ClientId);
}

/// <summary>Limits the app applies to one Automation account.</summary>
public sealed record AutomationLimits(
    string AutomationAccountId,
    int MaxSchedules = AutomationLimits.DefaultMaximum,
    int MaxAlerts = AutomationLimits.DefaultMaximum)
{
    public const int DefaultMaximum = 10;
}

/// <summary>Job minutes used by one subscription in one month.</summary>
public sealed record MonthlyUsage(string SubscriptionId, int Year, int Month, double JobMinutes);

/// <summary>Everything the app keeps on this PC. Azure holds the real state.</summary>
public sealed class AppSettings
{
    public ThemePreference Theme { get; set; } = ThemePreference.System;

    public SignInSettings SignIn { get; set; } = new();

    /// <summary>Tenants with a saved registration. Every other tenant uses the Azure CLI.</summary>
    public List<AccountSettings> Accounts { get; set; } = [];

    public List<AutomationLimits> Limits { get; set; } = [];

    public List<MonthlyUsage> Usage { get; set; } = [];

    /// <summary>The registration a tenant is read through; null when the Azure CLI reads it.</summary>
    public AccountSettings? RegistrationFor(string tenantId) =>
        Accounts.FirstOrDefault(a => a.UsesRegistration && SameId(a.TenantId, tenantId));

    /// <summary>The stored limits of an Automation account, or the defaults.</summary>
    public AutomationLimits LimitsFor(string automationAccountId) =>
        Limits.FirstOrDefault(l => SameId(l.AutomationAccountId, automationAccountId))
        ?? new AutomationLimits(automationAccountId);

    /// <summary>Stores a month's total, replacing an earlier total for the same month.</summary>
    public void RecordUsage(MonthlyUsage usage)
    {
        Usage.RemoveAll(u => SameId(u.SubscriptionId, usage.SubscriptionId)
                             && u.Year == usage.Year && u.Month == usage.Month);
        Usage.Add(usage);
    }

    // Azure resource and subscription IDs are not case sensitive.
    private static bool SameId(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
