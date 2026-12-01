namespace Scaler.Core.Cloud;

public static class AppServices
{
    /// <summary>
    /// Sets how many of the listed apps share each plan. Azure's list of plans reports
    /// zero apps, so the count comes from the apps themselves. A plan only holds apps of
    /// its own subscription.
    /// </summary>
    public static List<AppServiceInfo> CountPerPlan(IReadOnlyCollection<(AppServiceInfo App, string PlanId)> apps)
    {
        var counts = apps
            .Where(a => a.PlanId.Length > 0)
            .GroupBy(a => a.PlanId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        return [.. apps.Select(a => a.App with { AppsOnPlan = counts.GetValueOrDefault(a.PlanId) })];
    }
}
