namespace Scaler.Core.Settings;

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

/// <summary>A tenant the user signs in to. Holds no credentials.</summary>
public sealed record AccountSettings(string TenantId, string? DisplayName = null);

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

    public List<AccountSettings> Accounts { get; set; } = [];

    public List<AutomationLimits> Limits { get; set; } = [];

    public List<MonthlyUsage> Usage { get; set; } = [];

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
