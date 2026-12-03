using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>An Automation account whose list names a plan.</summary>
public sealed record PlanListing(AutomationDetails Account, ManagedPlan Plan);

public static class PlanListings
{
    /// <summary>
    /// Every account that lists the plan, version 2 entries first. More than one means two
    /// schedulers can act on the same plan, which must never happen.
    /// </summary>
    public static IReadOnlyList<PlanListing> Of(IEnumerable<AutomationDetails> accounts, string planKey) =>
        [.. accounts
            .SelectMany(a => a.Managed.Where(m => m.Key == planKey).Take(1).Select(m => new PlanListing(a, m)))
            .OrderByDescending(l => l.Plan.Version)];

    public static string Names(IEnumerable<PlanListing> listings) =>
        string.Join(", ", listings.Select(l => l.Account.Reference.Account.Name));
}
