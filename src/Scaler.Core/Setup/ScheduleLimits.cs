using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>
/// The most schedules the app makes in one Automation account, a limit set on the PC. A
/// schedule counts once although it is two Automation schedules. What is created outside the
/// app is counted but cannot be stopped.
/// </summary>
public static class ScheduleLimits
{
    public static int Used(AutomationDetails account) => ScheduleGroup.From(account.Schedules).Count;

    /// <summary>Why no schedule can be added, or null when one can.</summary>
    public static string? Problem(AutomationDetails account, int maximum)
    {
        var used = Used(account);
        return used >= maximum
            ? $"{account.Reference.Account.Name} has {used} of {maximum} schedules, its limit. "
              + "Raise the limit on Usage and limits, delete a schedule, or use an existing one."
            : null;
    }
}
