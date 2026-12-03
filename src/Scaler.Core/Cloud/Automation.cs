using System.Text.Json;

namespace Scaler.Core.Cloud;

public sealed record AutomationRef(SubscriptionInfo Subscription, AutomationAccountInfo Account)
{
    public string Id =>
        $"/subscriptions/{Account.SubscriptionId}/resourceGroups/{Account.ResourceGroup}"
        + $"/providers/Microsoft.Automation/automationAccounts/{Account.Name}";
}

public sealed record ScheduleInfo(
    string Name,
    bool Enabled,
    string Frequency,
    int Interval,
    IReadOnlyList<string> Days,
    DateTimeOffset? Start,
    DateTimeOffset? NextRun,
    string TimeZone)
{
    /// <summary>The time of day in the schedule's own time zone.</summary>
    public TimeSpan? TimeOfDay => (NextRun ?? Start)?.TimeOfDay;
}

public sealed record ScheduleLink(
    string Id,
    string ScheduleName,
    string RunbookName,
    IReadOnlyDictionary<string, string> Parameters);

public sealed record RunbookInfo(string Name, string State, string Type, DateTimeOffset? Modified);

public sealed record JobInfo(
    string Id,
    string Runbook,
    string Status,
    DateTimeOffset Created,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    IReadOnlyDictionary<string, string> Parameters);

/// <summary>A metric alert rule that watches an Automation account.</summary>
public sealed record AlertInfo(
    string Name,
    bool Enabled,
    IReadOnlyList<string> Statuses,
    IReadOnlyList<string> Runbooks,
    IReadOnlyList<string> Recipients)
{
    /// <summary>The rule's resource ID; empty when not read.</summary>
    public string Id { get; init; } = "";

    /// <summary>The action groups the rule notifies, whose email receivers are the recipients.</summary>
    public IReadOnlyList<string> ActionGroups { get; init; } = [];

    /// <summary>
    /// Recipients Azure has not verified yet: they get neither alerts nor test emails until the
    /// one-time code sent to them is entered.
    /// </summary>
    public IReadOnlyList<string> Unverified { get; init; } = [];
}

public sealed record AutomationDetails(
    AutomationRef Reference,
    string? PrincipalId,
    IReadOnlyList<ScheduleInfo> Schedules,
    IReadOnlyList<ScheduleLink> Links,
    IReadOnlyList<RunbookInfo> Runbooks,
    IReadOnlyList<JobInfo> Jobs,
    IReadOnlyList<AlertInfo> Alerts,
    IReadOnlyList<string> Problems)
{
    /// <summary>False when the jobs could not be read, so their total means nothing.</summary>
    public bool JobsRead { get; init; } = true;

    /// <summary>The plans listed in the <c>ScalerApps</c> variable, if there is one.</summary>
    public IReadOnlyList<Scaler.Core.Setup.ManagedPlan> Managed { get; init; } = [];
}

/// <summary>
/// One schedule as the app shows it: the pair <c>name-up</c> and <c>name-down</c>, or a
/// single Automation schedule that follows no such naming.
/// </summary>
public sealed record ScheduleGroup(string Name, ScheduleInfo? Up, ScheduleInfo? Down, ScheduleInfo? Single)
{
    public IEnumerable<ScheduleInfo> Parts => new[] { Up, Down, Single }.OfType<ScheduleInfo>();

    public static IReadOnlyList<ScheduleGroup> From(IEnumerable<ScheduleInfo> schedules)
    {
        var groups = new Dictionary<string, ScheduleGroup>(StringComparer.OrdinalIgnoreCase);
        var singles = new List<ScheduleGroup>();
        foreach (var schedule in schedules)
        {
            var up = schedule.Name.EndsWith("-up", StringComparison.OrdinalIgnoreCase);
            var down = schedule.Name.EndsWith("-down", StringComparison.OrdinalIgnoreCase);
            var length = schedule.Name.Length - (up ? 3 : 5);
            if ((!up && !down) || length <= 0)
            {
                singles.Add(new ScheduleGroup(schedule.Name, null, null, schedule));
                continue;
            }

            var name = schedule.Name[..length];
            var group = groups.GetValueOrDefault(name) ?? new ScheduleGroup(name, null, null, null);
            groups[name] = up ? group with { Up = schedule } : group with { Down = schedule };
        }

        return [.. groups.Values.Concat(singles).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)];
    }
}

/// <summary>Job time used in one calendar month (UTC).</summary>
public sealed record JobUsage(double Minutes, int Runs, double AverageSeconds)
{
    public const int FreeMinutes = 500;

    public static JobUsage ForMonth(IEnumerable<JobInfo> jobs, int year, int month)
    {
        // A job still running has no end yet and is counted once it finishes.
        var seconds = jobs
            .Where(j => j.Start is { } start && j.End is { } end && end >= start
                        && start.UtcDateTime.Year == year && start.UtcDateTime.Month == month)
            .Select(j => (j.End!.Value - j.Start!.Value).TotalSeconds)
            .ToList();

        return new JobUsage(seconds.Sum() / 60, seconds.Count, seconds.Count == 0 ? 0 : seconds.Average());
    }
}

/// <summary>Turns Azure answers into the records above.</summary>
public static class AutomationParser
{
    public static ScheduleInfo Schedule(JsonElement item) => new(
        item.Text("name"),
        item.Flag("properties", "isEnabled") ?? false,
        item.Text("properties", "frequency"),
        (int)(item.Number("properties", "interval") ?? 1),
        [.. item.Items("properties", "advancedSchedule", "weekDays").Select(d => d.ToString())],
        item.Time("properties", "startTime"),
        item.Time("properties", "nextRun"),
        item.Text("properties", "timeZone"));

    public static ScheduleLink Link(JsonElement item) => new(
        item.Text("properties", "jobScheduleId"),
        item.Text("properties", "schedule", "name"),
        item.Text("properties", "runbook", "name"),
        Parameters(item));

    public static RunbookInfo Runbook(JsonElement item) => new(
        item.Text("name"),
        item.Text("properties", "state"),
        item.Text("properties", "runbookType"),
        item.Time("properties", "lastModifiedTime"));

    public static JobInfo Job(JsonElement item) => new(
        item.Text("properties", "jobId"),
        item.Text("properties", "runbook", "name"),
        item.Text("properties", "status"),
        item.Time("properties", "creationTime") ?? DateTimeOffset.MinValue,
        item.Time("properties", "startTime"),
        item.Time("properties", "endTime"),
        Parameters(item));

    /// <summary>Null when the rule does not watch this Automation account.</summary>
    public static AlertInfo? Alert(
        JsonElement rule,
        string accountId,
        IReadOnlyDictionary<string, IReadOnlyList<string>> actionGroupEmails,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? unverifiedEmails = null)
    {
        var watches = rule.Items("properties", "scopes")
            .Any(s => string.Equals(s.ToString(), accountId, StringComparison.OrdinalIgnoreCase));
        if (!watches)
        {
            return null;
        }

        var dimensions = rule.Items("properties", "criteria", "allOf")
            .SelectMany(c => c.Items("dimensions"))
            .ToList();

        List<string> ValuesOf(string name) =>
            [.. dimensions
                .Where(d => string.Equals(d.Text("name"), name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(d => d.Items("values"))
                .Select(v => v.ToString())
                .Distinct()];

        var recipients = rule.Items("properties", "actions")
            .SelectMany(a => actionGroupEmails.TryGetValue(a.Text("actionGroupId"), out var emails) ? emails : [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new AlertInfo(
            rule.Text("name"),
            rule.Flag("properties", "enabled") ?? false,
            ValuesOf("Status"),
            ValuesOf("Runbook"),
            recipients)
        {
            Id = rule.Text("id"),
            ActionGroups = [.. rule.Items("properties", "actions").Select(a => a.Text("actionGroupId")).Where(g => g.Length > 0)],
            Unverified = [.. rule.Items("properties", "actions")
                .SelectMany(a => unverifiedEmails is not null && unverifiedEmails.TryGetValue(a.Text("actionGroupId"), out var waiting) ? waiting : [])
                .Distinct(StringComparer.OrdinalIgnoreCase)],
        };
    }

    public static (string Id, IReadOnlyList<string> Emails) ActionGroup(JsonElement item) => (
        item.Text("id"),
        [.. item.Items("properties", "emailReceivers")
            .Select(r => r.Text("emailAddress"))
            .Where(e => e.Length > 0)]);

    /// <summary>The email receivers of a group that still wait for their one-time code.</summary>
    public static (string Id, IReadOnlyList<string> Emails) Unverified(JsonElement item) => (
        item.Text("id"),
        [.. item.Items("properties", "emailReceivers")
            .Where(r => r.Text("verificationStatus").Equals("VerificationPending", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Text("emailAddress"))
            .Where(e => e.Length > 0)]);

    // Values arrive JSON encoded: the text Up is sent as "\"Up\"".
    private static Dictionary<string, string> Parameters(JsonElement item)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (item.Find("properties", "parameters") is { ValueKind: JsonValueKind.Object } parameters)
        {
            foreach (var parameter in parameters.EnumerateObject())
            {
                result[parameter.Name] = parameter.Value.ToString().Trim('"');
            }
        }

        return result;
    }
}
