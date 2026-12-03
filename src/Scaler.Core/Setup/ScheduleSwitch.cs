using System.Text.Json;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>What an Automation account really does for a schedule of the app.</summary>
public enum ScheduleState
{
    /// <summary>Neither <c>name-up</c> nor <c>name-down</c> exists.</summary>
    NotCreated,

    /// <summary>One of the two is missing, or one is not linked to the runbook.</summary>
    Incomplete,

    /// <summary>Both exist and are linked, and at least one is switched off.</summary>
    Off,

    /// <summary>Both exist, are linked and are switched on.</summary>
    On,
}

public static class ScheduleStates
{
    /// <summary>
    /// How many plans of the app's list use the schedule. The runbook fails a job for a
    /// schedule with none, so such a schedule is not switched on.
    /// </summary>
    public static int PlansOn(AutomationDetails account, string schedule) =>
        account.Managed.Count(m => m.Version == 2 && m.Schedule.Equals(schedule, StringComparison.OrdinalIgnoreCase));

    public static ScheduleState Of(AutomationDetails account, string schedule)
    {
        if (schedule.Length == 0)
        {
            return ScheduleState.NotCreated;
        }

        var parts = new[] { $"{schedule}-up", $"{schedule}-down" }
            .Select(name => account.Schedules.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (parts.All(p => p is null))
        {
            return ScheduleState.NotCreated;
        }

        var linked = parts.All(p => p is not null && account.Links.Any(l =>
            l.ScheduleName.Equals(p.Name, StringComparison.OrdinalIgnoreCase)
            && l.RunbookName.Equals(SetupPlanner.RunbookName, StringComparison.OrdinalIgnoreCase)));
        return !linked ? ScheduleState.Incomplete
            : parts.All(p => p!.Enabled) ? ScheduleState.On
            : ScheduleState.Off;
    }
}

/// <summary>
/// The only write that switches an Automation schedule. Creating a schedule with an "off" value
/// ignored it and made it switched on (seen live), so every PUT of a schedule is followed by
/// this. What replacing an existing schedule does with the value is not confirmed.
/// </summary>
public static class ScheduleWrites
{
    public static ArmWrite Switch(string accountId, string part, bool enabled) => new(
        HttpMethod.Patch,
        $"{accountId}/schedules/{Uri.EscapeDataString(part)}?api-version=2024-10-23",
        JsonSerializer.Serialize(new { properties = new { isEnabled = enabled } }));
}

public interface IScheduleSwitch
{
    /// <summary>
    /// Switches both Automation schedules of an app schedule on or off. This changes Azure:
    /// ask first. Switching off leaves the plans on the tier they have.
    /// </summary>
    Task SetEnabledAsync(
        AutomationDetails account,
        string schedule,
        bool enabled,
        CancellationToken cancellationToken = default);
}

public sealed class ScheduleSwitch(IArmWriter writer) : IScheduleSwitch
{
    public async Task SetEnabledAsync(
        AutomationDetails account,
        string schedule,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (ScheduleStates.Of(account, schedule) is ScheduleState.NotCreated or ScheduleState.Incomplete)
        {
            throw new InvalidOperationException($"The schedule '{schedule}' is not complete in {account.Reference.Account.Name}.");
        }

        if (enabled && ScheduleStates.PlansOn(account, schedule) == 0)
        {
            throw new InvalidOperationException($"No plan is on the schedule '{schedule}' yet: its runs would fail. Add a plan first.");
        }

        foreach (var part in new[] { $"{schedule}-up", $"{schedule}-down" })
        {
            await writer.SendAsync(
                account.Reference.Subscription,
                ScheduleWrites.Switch(account.Reference.Id, part, enabled),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
