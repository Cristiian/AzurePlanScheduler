using System.Globalization;
using System.Text.Json;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>When Azure schedules something: the next time of day in a zone.</summary>
public static class ScheduleTimes
{
    /// <summary>The next time of day in the zone that is at least ten minutes away.</summary>
    public static DateTimeOffset FirstStart(DateTimeOffset now, TimeOnly time, string timeZone)
    {
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new InvalidOperationException($"Windows does not know the time zone '{timeZone}'.");
        }

        var local = TimeZoneInfo.ConvertTime(now, zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        while (true)
        {
            var wall = day.ToDateTime(time);
            var start = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
            if (start >= local.AddMinutes(10))
            {
                return start;
            }

            day = day.AddDays(1);
        }
    }

    public static string Format(DateTimeOffset start) =>
        start.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}

public sealed record ScheduleEdit(
    IReadOnlyList<DayOfWeek> Days,
    TimeOnly UpTime,
    TimeOnly DownTime,
    string TimeZone,
    bool Enabled);

public interface IScheduleEditor
{
    /// <summary>
    /// Writes new days, times, zone and on/off state to both Automation schedules of an app
    /// schedule, keeping their links. This changes Azure: ask first.
    /// </summary>
    Task SaveAsync(
        AutomationDetails account,
        string schedule,
        ScheduleEdit edit,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A full PUT of the same schedule changes it and keeps its link to the runbook (tried on a
/// test schedule); it does not need to be deleted.
/// </summary>
public sealed class ScheduleEditor(IArmWriter writer, Func<DateTimeOffset>? now = null) : IScheduleEditor
{
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    /// <returns>Null when the edit can be saved, else why not.</returns>
    public static string? Problem(ScheduleEdit edit)
    {
        if (edit.Days.Count == 0)
        {
            return "Pick at least one day.";
        }

        if (edit.UpTime == edit.DownTime)
        {
            return "Scaling up and down at the same time does nothing.";
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(edit.TimeZone);
            return null;
        }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return $"Windows does not know the time zone '{edit.TimeZone}'.";
        }
    }

    public async Task SaveAsync(
        AutomationDetails account,
        string schedule,
        ScheduleEdit edit,
        CancellationToken cancellationToken = default)
    {
        if (Problem(edit) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        // Only a schedule that runs this runbook: another runbook's schedule is not the app's to change.
        if (ScheduleStates.Of(account, schedule) is ScheduleState.NotCreated or ScheduleState.Incomplete)
        {
            throw new InvalidOperationException(
                $"The schedule '{schedule}' is not a complete schedule of {SetupPlanner.RunbookName} in {account.Reference.Account.Name}.");
        }

        if (edit.Enabled && ScheduleStates.PlansOn(account, schedule) == 0)
        {
            throw new InvalidOperationException($"No plan is on the schedule '{schedule}' yet: its runs would fail. Add a plan first, or leave it off.");
        }

        foreach (var (part, time) in new[] { ($"{schedule}-up", edit.UpTime), ($"{schedule}-down", edit.DownTime) })
        {
            var body = JsonSerializer.Serialize(new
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
                account.Reference.Subscription,
                new ArmWrite(HttpMethod.Put, $"{account.Reference.Id}/schedules/{Uri.EscapeDataString(part)}?api-version=2024-10-23", body),
                cancellationToken).ConfigureAwait(false);

            // A PUT does not set the on/off state reliably: set it separately.
            await writer.SendAsync(
                account.Reference.Subscription,
                ScheduleWrites.Switch(account.Reference.Id, part, edit.Enabled),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
