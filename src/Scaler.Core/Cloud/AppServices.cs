namespace Scaler.Core.Cloud;

public static class AppServices
{
    /// <summary>
    /// The subscription, resource group and name of an app's plan, from the plan's ID. The
    /// plan may live in another resource group than the app. Null when the ID is unknown.
    /// </summary>
    public static (string Subscription, string Group, string Plan)? PlanParts(AppServiceInfo app)
    {
        var parts = app.PlanId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 8
            && parts[0].Equals("subscriptions", StringComparison.OrdinalIgnoreCase)
            && parts[2].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase)
            && parts[6].Equals("serverfarms", StringComparison.OrdinalIgnoreCase)
                ? (parts[1], parts[3], parts[7])
                : null;
    }

    /// <summary>The key the <c>ScalerApps</c> variable uses for the app's plan.</summary>
    public static string PlanKey(AppServiceInfo app)
    {
        var (subscription, group, plan) = PlanParts(app) ?? (app.SubscriptionId, app.ResourceGroup, app.PlanName);
        return $"{subscription}/{group}/{plan}".ToLowerInvariant();
    }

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
