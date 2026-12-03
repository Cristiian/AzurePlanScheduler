using System.Text.Json;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

public enum RemovalKind
{
    Link,
    Schedule,
    AppsVariable,
    Role,
}

/// <param name="Path">What the write goes to; a role's own ID, or a path under the account.</param>
/// <param name="Subscription">The subscription whose sign-in makes the write.</param>
public sealed record RemovalStep(RemovalKind Kind, string Title, string Path, SubscriptionInfo Subscription);

/// <summary>What removing one plan from the app's automation would change.</summary>
/// <param name="AppsJson">The new value of <c>ScalerApps</c>, without the plan.</param>
/// <param name="LastOnSchedule">True when no other plan uses the schedule, so it goes too.</param>
/// <param name="KeptRolesNote">Which roles are left in place and why; empty when none is.</param>
public sealed record RemovalPlan(
    ManagedPlan Plan,
    AutomationDetails Account,
    IReadOnlyList<RemovalStep> Steps,
    string AppsJson,
    bool LastOnSchedule,
    string KeptRolesNote = "");

public interface IAutomationRemover
{
    /// <summary>Reads what exists and lists the changes. It writes nothing.</summary>
    Task<RemovalPlan> PlanAsync(
        AutomationDetails account,
        ManagedPlan plan,
        SubscriptionInfo planSubscription,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a plan the person confirmed, in order, and stops at the first failure. The
    /// plan keeps the tier it has and the Automation account stays: it may serve other plans.
    /// </summary>
    Task<SetupOutcome> RemoveAsync(RemovalPlan plan, CancellationToken cancellationToken = default);
}

public sealed class AutomationRemover(IArmRest reader, IArmWriter writer, ILogger<AutomationRemover> log) : IAutomationRemover
{
    private const string Api = "api-version=2024-10-23";
    private const string RoleApi = "api-version=2022-04-01";

    public async Task<RemovalPlan> PlanAsync(
        AutomationDetails account,
        ManagedPlan plan,
        SubscriptionInfo planSubscription,
        CancellationToken cancellationToken = default)
    {
        var entry = plan.Entry ?? throw new InvalidOperationException("Only a version 2 plan can be removed here.");
        var automation = account.Reference.Subscription;
        var accountId = account.Reference.Id;
        var steps = new List<RemovalStep>();

        // The schedule goes with its last plan; until then others still use it.
        var others = account.Managed.Count(m => m.Version == 2 && m.Key != plan.Key
            && m.Schedule.Equals(entry.Schedule, StringComparison.OrdinalIgnoreCase));
        var last = others == 0;
        if (last)
        {
            var parts = new[] { $"{entry.Schedule}-up", $"{entry.Schedule}-down" };
            foreach (var link in account.Links.Where(l =>
                parts.Contains(l.ScheduleName, StringComparer.OrdinalIgnoreCase)
                && l.RunbookName.Equals(SetupPlanner.RunbookName, StringComparison.OrdinalIgnoreCase)))
            {
                steps.Add(new(RemovalKind.Link, $"Link {link.ScheduleName} to {link.RunbookName}", $"{accountId}/jobSchedules/{Uri.EscapeDataString(link.Id)}?{Api}", automation));
            }

            foreach (var part in account.Schedules.Where(s => parts.Contains(s.Name, StringComparer.OrdinalIgnoreCase)))
            {
                steps.Add(new(RemovalKind.Schedule, $"Schedule {part.Name}", $"{accountId}/schedules/{Uri.EscapeDataString(part.Name)}?{Api}", automation));
            }
        }

        // Read the variable now: it is rewritten from what it holds, not from what was listed.
        var text = await ReadAppsAsync(automation, accountId, cancellationToken).ConfigureAwait(false);
        var apps = ScalerAppsFile.Parse(text);
        if (!apps.IsUsable)
        {
            throw new InvalidOperationException(apps.Problem);
        }

        var appsJson = apps.Without(plan.Key).ToJson();
        steps.Add(new(RemovalKind.AppsVariable, "Remove the plan from the application list (ScalerApps)", $"{accountId}/variables/ScalerApps?{Api}", automation));

        // Only what the app granted: the plan and app roles of this identity, on exactly those resources.
        var keptNote = "";
        if (!string.IsNullOrEmpty(account.PrincipalId))
        {
            var planScope = $"/subscriptions/{entry.SubscriptionId}/resourceGroups/{entry.ResourceGroup}/providers/Microsoft.Web/serverfarms/{entry.Plan}";
            var wanted = new List<(string Scope, string Role, string Name)> { (planScope, RoleRules.WebPlanContributor, $"Web Plan Contributor on {entry.Plan}") };
            wanted.AddRange(entry.Sites.Select(s => (
                $"/subscriptions/{entry.SubscriptionId}/resourceGroups/{entry.ResourceGroup}/providers/Microsoft.Web/sites/{s.Name}",
                RoleRules.WebsiteContributor,
                $"Website Contributor on {s.Name}")));
            var held = await RoleAssignmentReader.ReadAsync(
                reader, planSubscription, account.PrincipalId, wanted.Select(w => w.Scope), cancellationToken).ConfigureAwait(false);
            var granted = new List<(string Name, RemovalStep Step)>();
            foreach (var (scope, role, name) in wanted)
            {
                foreach (var assignment in held.Where(h =>
                    h.Id.Length > 0
                    && h.Scope.Equals(scope, StringComparison.OrdinalIgnoreCase)
                    && h.RoleId.EndsWith(role, StringComparison.OrdinalIgnoreCase)))
                {
                    granted.Add((name, new(RemovalKind.Role, $"Role: {name}", $"{assignment.Id}?{RoleApi}", planSubscription)));
                }
            }

            // The identity belongs to the account, so another scheduled runbook may live on the same roles.
            var runbooks = granted.Count > 0
                ? await OtherRunbooksAsync(automation, accountId, cancellationToken).ConfigureAwait(false)
                : [];
            if (runbooks.Count == 0)
            {
                steps.AddRange(granted.Select(g => g.Step));
            }
            else
            {
                keptNote = $"These roles stay: {string.Join(", ", granted.Select(g => g.Name))}. "
                    + $"This account also has a schedule for {string.Join(", ", runbooks)}, which may need them. "
                    + "When nothing needs them, remove them in the Azure portal, under Access control (IAM).";
            }
        }

        return new RemovalPlan(plan, account, steps, appsJson, last, keptNote);
    }

    // Read now, and a failure stops the removal: a list that is old or could not be read
    // must not look like "nothing else is scheduled". A switched-off schedule counts too.
    private async Task<IReadOnlyList<string>> OtherRunbooksAsync(SubscriptionInfo subscription, string accountId, CancellationToken cancellationToken)
    {
        var links = await reader.ListAsync(subscription, $"{accountId}/jobSchedules?{Api}", cancellationToken).ConfigureAwait(false);
        return [.. links
            .Select(l => AutomationParser.Link(l).RunbookName)
            .Where(n => !n.Equals(SetupPlanner.RunbookName, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<SetupOutcome> RemoveAsync(RemovalPlan plan, CancellationToken cancellationToken = default)
    {
        foreach (var step in plan.Steps)
        {
            try
            {
                var write = step.Kind == RemovalKind.AppsVariable
                    ? new ArmWrite(HttpMethod.Put, step.Path, JsonSerializer.Serialize(new
                    {
                        name = "ScalerApps",
                        properties = new { isEncrypted = false, value = JsonSerializer.Serialize(plan.AppsJson) },
                    }))
                    : new ArmWrite(HttpMethod.Delete, step.Path);
                await writer.SendAsync(step.Subscription, write, cancellationToken).ConfigureAwait(false);
            }
            catch (ArmRequestException error) when (error.Status == 404 && step.Kind != RemovalKind.AppsVariable)
            {
                // Already gone: that is what was wanted.
            }
            catch (Exception error) when (CloudErrors.IsExpected(error))
            {
                log.LogWarning(error, "Removing the automation stopped at {Step}", step.Title);
                var message = error is ArmRequestException ? error.Message : CloudErrors.Explain(error);
                return new SetupOutcome(false, $"{step.Title}: {message}");
            }
        }

        return new SetupOutcome(true, "");
    }

    private async Task<string?> ReadAppsAsync(SubscriptionInfo subscription, string accountId, CancellationToken cancellationToken)
    {
        try
        {
            var variable = await reader.GetAsync(subscription, $"{accountId}/variables/ScalerApps?{Api}", cancellationToken).ConfigureAwait(false);
            var value = variable.Text("properties", "value");
            return value.Length == 0 ? null : JsonSerializer.Deserialize<string>(value);
        }
        catch (ArmRequestException error) when (error.Status == 404)
        {
            return null;
        }
    }
}

/// <summary>The role assignments of one identity on given resources, with their IDs.</summary>
public static class RoleAssignmentReader
{
    public static async Task<IReadOnlyList<RoleAssignmentInfo>> ReadAsync(
        IArmRest arm,
        SubscriptionInfo subscription,
        string principalId,
        IEnumerable<string> scopes,
        CancellationToken cancellationToken = default)
    {
        var found = new List<RoleAssignmentInfo>();
        foreach (var scope in scopes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var items = await arm.ListAsync(
                subscription, $"{scope}/providers/Microsoft.Authorization/roleAssignments?api-version=2022-04-01", cancellationToken).ConfigureAwait(false);
            found.AddRange(items
                .Select(i => new RoleAssignmentInfo(
                    i.Text("properties", "principalId"),
                    i.Text("properties", "principalType"),
                    i.Text("properties", "roleDefinitionId"),
                    i.Text("properties", "scope"),
                    i.Text("id")))
                .Where(a => a.PrincipalId.Equals(principalId, StringComparison.OrdinalIgnoreCase)));
        }

        return found;
    }
}
