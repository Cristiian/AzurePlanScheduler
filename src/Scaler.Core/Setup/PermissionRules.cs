using System.Text.Json;
using System.Text.RegularExpressions;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>Reads the answer of Azure's "permissions" call for the signed-in person.</summary>
public static class PermissionRules
{
    public const string AssignRoles = "Microsoft.Authorization/roleAssignments/write";
    public const string CreateAutomationAccount = "Microsoft.Automation/automationAccounts/write";

    /// <summary>
    /// True when one permission entry allows the action and none of its exclusions match.
    /// Patterns may hold "*", as the built-in roles do (Contributor allows "*" but excludes
    /// "Microsoft.Authorization/*/Write").
    /// </summary>
    public static bool Allows(JsonElement permissions, string action)
    {
        foreach (var entry in permissions.Items("value"))
        {
            var allowed = entry.Items("actions").Select(a => a.GetString() ?? "").Any(p => Matches(p, action));
            var excluded = entry.Items("notActions").Select(a => a.GetString() ?? "").Any(p => Matches(p, action));
            if (allowed && !excluded)
            {
                return true;
            }
        }

        return false;
    }

    public static bool Matches(string pattern, string action) =>
        pattern.Length > 0
        && Regex.IsMatch(
            action,
            "^" + Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
