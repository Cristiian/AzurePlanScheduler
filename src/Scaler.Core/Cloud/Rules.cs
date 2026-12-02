namespace Scaler.Core.Cloud;

/// <param name="Id">The assignment's own ID, which is what deleting it needs; empty when not read.</param>
public sealed record RoleAssignmentInfo(string PrincipalId, string PrincipalType, string RoleId, string Scope, string Id = "");

/// <summary>Which role assignments let an identity change a resource.</summary>
public static class RoleRules
{
    // Built-in role IDs, the same in every tenant.
    public const string Owner = "8e3af657-a8ff-443c-a75c-2fe8c4bcb635";
    public const string Contributor = "b24988ac-6180-42a0-ab88-20f7382dd24c";
    public const string WebPlanContributor = "2cc479cb-7b4d-49a8-b449-8c00fd0f0a4b";
    public const string WebsiteContributor = "de139f84-1756-47ae-9be6-808fbbe84772";

    /// <summary>True when an assignment at a scope also applies to the resource.</summary>
    public static bool Covers(string scope, string resourceId) =>
        scope == "/"
        || scope.StartsWith("/providers/Microsoft.Management/", StringComparison.OrdinalIgnoreCase)
        || string.Equals(scope, resourceId, StringComparison.OrdinalIgnoreCase)
        || resourceId.StartsWith(scope.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the principal holds the resource's own role, or Contributor or Owner, on
    /// the resource or above it. Custom roles are not recognized.
    /// </summary>
    public static bool CanChange(
        IEnumerable<RoleAssignmentInfo> assignments,
        string principalId,
        string resourceId,
        string resourceRole) =>
        assignments.Any(a =>
            string.Equals(a.PrincipalId, principalId, StringComparison.OrdinalIgnoreCase)
            && Covers(a.Scope, resourceId)
            && (Is(a, resourceRole) || Is(a, Contributor) || Is(a, Owner)));

    /// <summary>
    /// Service principals assigned a role on exactly this resource that are not one of
    /// the known identities.
    /// </summary>
    public static IReadOnlyList<string> OtherServicePrincipals(
        IEnumerable<RoleAssignmentInfo> assignments,
        string resourceId,
        IEnumerable<string> knownPrincipals)
    {
        var known = knownPrincipals.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. assignments
            .Where(a => a.PrincipalType == "ServicePrincipal"
                        && string.Equals(a.Scope, resourceId, StringComparison.OrdinalIgnoreCase)
                        && !known.Contains(a.PrincipalId))
            .Select(a => a.PrincipalId)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool Is(RoleAssignmentInfo assignment, string roleId) =>
        assignment.RoleId.EndsWith(roleId, StringComparison.OrdinalIgnoreCase);
}

/// <param name="Blocks">Null when it could not be read.</param>
public sealed record FreeTierCheck(string Name, bool? Blocks);

/// <summary>
/// What may stop a plan from moving to the Free tier. The list comes from the design and
/// still has to be confirmed against Azure.
/// </summary>
public static class FreeTierRules
{
    public static IReadOnlyList<FreeTierCheck> Check(AppDetails app, int appsOnPlan) =>
    [
        new("One instance", app.Instances is { } instances ? instances > 1 : null),
        new("No custom domain or TLS binding", app.CustomHostNames is { } names ? names.Count > 0 : null),
        new("No deployment slots", app.Slots is { } slots ? slots > 0 : null),
        new("No virtual network integration", app.VirtualNetwork),
        new("No other apps on the plan", appsOnPlan > 1),
    ];
}
