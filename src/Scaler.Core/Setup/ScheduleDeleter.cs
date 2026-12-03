using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

public interface IScheduleDeleter
{
    /// <summary>
    /// Deletes both Automation schedules of an app schedule and their links to the runbook.
    /// This cannot be undone: ask first. Only a schedule with no plan on it, and that runs
    /// nothing else, can go.
    /// </summary>
    Task DeleteAsync(AutomationDetails account, string schedule, CancellationToken cancellationToken = default);
}

public sealed class ScheduleDeleter(IArmWriter writer) : IScheduleDeleter
{
    /// <summary>Why the schedule cannot be deleted, or null when it can.</summary>
    public static string? Problem(AutomationDetails account, string schedule)
    {
        var names = new[] { $"{schedule}-up", $"{schedule}-down" };
        var parts = account.Schedules.Where(s => names.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (schedule.Length == 0 || parts.Count == 0)
        {
            return $"The schedule '{schedule}' is not in {account.Reference.Account.Name}.";
        }

        var plans = ScheduleStates.PlansOn(account, schedule);
        if (plans > 0)
        {
            return $"{Format.Plans(plans)} still on the schedule '{schedule}'. Move or remove them first.";
        }

        var others = account.Links
            .Where(l => names.Contains(l.ScheduleName, StringComparer.OrdinalIgnoreCase)
                        && !l.RunbookName.Equals(SetupPlanner.RunbookName, StringComparison.OrdinalIgnoreCase))
            .Select(l => l.RunbookName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return others.Count > 0
            ? $"The schedule '{schedule}' also runs {string.Join(", ", others)}. That is not the app's to delete."
            : null;
    }

    public async Task DeleteAsync(AutomationDetails account, string schedule, CancellationToken cancellationToken = default)
    {
        if (Problem(account, schedule) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var names = new[] { $"{schedule}-up", $"{schedule}-down" };
        var subscription = account.Reference.Subscription;
        var root = account.Reference.Id;

        // The links first, so no schedule is left running a runbook while it is being removed.
        foreach (var link in account.Links.Where(l => names.Contains(l.ScheduleName, StringComparer.OrdinalIgnoreCase)))
        {
            await DeleteAsync($"{root}/jobSchedules/{Uri.EscapeDataString(link.Id)}?api-version=2024-10-23", subscription, cancellationToken).ConfigureAwait(false);
        }

        foreach (var part in account.Schedules.Where(s => names.Contains(s.Name, StringComparer.OrdinalIgnoreCase)))
        {
            await DeleteAsync($"{root}/schedules/{Uri.EscapeDataString(part.Name)}?api-version=2024-10-23", subscription, cancellationToken).ConfigureAwait(false);
        }
    }

    // Already gone is what was wanted.
    private async Task DeleteAsync(string path, SubscriptionInfo subscription, CancellationToken cancellationToken)
    {
        try
        {
            await writer.SendAsync(subscription, new ArmWrite(HttpMethod.Delete, path), cancellationToken).ConfigureAwait(false);
        }
        catch (ArmRequestException error) when (error.Status == 404)
        {
        }
    }

    private static class Format
    {
        public static string Plans(int count) => count == 1 ? "1 plan is" : $"{count} plans are";
    }
}
