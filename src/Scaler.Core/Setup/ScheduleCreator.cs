using System.Text.Json;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

public interface IScheduleCreator
{
    /// <summary>
    /// Creates <c>name-up</c> and <c>name-down</c> in an account and links both to the
    /// runbook. They are created switched off: the runbook fails a job for a schedule with no
    /// plan, so a plan is added first and the schedule is switched on after. This changes Azure.
    /// </summary>
    Task CreateAsync(
        AutomationDetails account,
        string name,
        ScheduleEdit edit,
        CancellationToken cancellationToken = default);
}

public sealed class ScheduleCreator(IArmWriter writer, Func<DateTimeOffset>? now = null) : IScheduleCreator
{
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Why an account cannot take this schedule, or null.</summary>
    public static string? Problem(AutomationDetails account, string name, ScheduleEdit edit)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Name the schedule.";
        }

        if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return "Use letters, digits, - and _ in the schedule name.";
        }

        if (!HasRunbook(account))
        {
            return $"{account.Reference.Account.Name} does not have the runbook {SetupPlanner.RunbookName} yet. Set up an app on that account first: that installs it.";
        }

        var taken = new[] { $"{name}-up", $"{name}-down" }
            .Where(p => account.Schedules.Any(s => s.Name.Equals(p, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return taken.Count > 0
            ? $"{account.Reference.Account.Name} already has {string.Join(" and ", taken)}. Use another name."
            : ScheduleEditor.Problem(edit);
    }

    /// <summary>
    /// True when the account has a published version of the runbook. The state "Edit" means there
    /// is one, with a newer draft that has not been published (saved in the portal's editor, say);
    /// jobs run the published version. "New" has never been published.
    /// </summary>
    public static bool HasRunbook(AutomationDetails account) =>
        account.Runbooks.Any(r => r.Name.Equals(SetupPlanner.RunbookName, StringComparison.OrdinalIgnoreCase)
                                  && (r.State.Equals("Published", StringComparison.OrdinalIgnoreCase)
                                      || r.State.Equals("Edit", StringComparison.OrdinalIgnoreCase)));

    public async Task CreateAsync(
        AutomationDetails account,
        string name,
        ScheduleEdit edit,
        CancellationToken cancellationToken = default)
    {
        if (Problem(account, name, edit) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var subscription = account.Reference.Subscription;
        var root = account.Reference.Id;
        foreach (var (part, time, direction) in new[] { ($"{name}-up", edit.UpTime, "Up"), ($"{name}-down", edit.DownTime, "Down") })
        {
            var schedule = JsonSerializer.Serialize(new
            {
                name = part,
                properties = new
                {
                    startTime = ScheduleTimes.Format(ScheduleTimes.FirstStart(_now(), time, edit.TimeZone)),
                    frequency = "Week",
                    interval = 1,
                    timeZone = edit.TimeZone,
                    advancedSchedule = new { weekDays = edit.Days.Select(d => d.ToString()).ToArray() },
                },
            });
            await writer.SendAsync(
                subscription,
                new ArmWrite(HttpMethod.Put, $"{root}/schedules/{Uri.EscapeDataString(part)}?api-version=2024-10-23", schedule),
                cancellationToken).ConfigureAwait(false);

            // Azure creates it switched on, whatever is asked: switch it off before it is linked.
            await writer.SendAsync(subscription, ScheduleWrites.Switch(root, part, false), cancellationToken).ConfigureAwait(false);

            var link = JsonSerializer.Serialize(new
            {
                properties = new
                {
                    schedule = new { name = part },
                    runbook = new { name = SetupPlanner.RunbookName },
                    parameters = new Dictionary<string, string> { ["Direction"] = direction, ["Schedule"] = name },
                },
            });
            await writer.SendAsync(
                subscription,
                new ArmWrite(HttpMethod.Put, $"{root}/jobSchedules/{Guid.NewGuid()}?api-version=2024-10-23", link),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
