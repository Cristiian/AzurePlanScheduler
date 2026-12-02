using System.Text.Json;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>Reading what a setup needs failed in a way that makes any plan a guess.</summary>
public sealed class SetupStateException(string message) : Exception(message);

public interface ISetupStateReader
{
    /// <summary>
    /// Reads what already exists for a setup request. It only reads, and it stops with
    /// <see cref="SetupStateException"/> if something cannot be read, since a plan made
    /// from a partial answer could create what is already there.
    /// </summary>
    Task<SetupState> ReadAsync(
        SetupRequest request,
        SubscriptionInfo planSubscription,
        SubscriptionInfo automationSubscription,
        CancellationToken cancellationToken = default);
}

public sealed class SetupStateReader(IArmRest arm, IAutomationReader automation) : ISetupStateReader
{
    private const string Api = "api-version=2024-10-23";
    private const string Roles = "providers/Microsoft.Authorization/roleAssignments?api-version=2022-04-01";

    public async Task<SetupState> ReadAsync(
        SetupRequest request,
        SubscriptionInfo planSubscription,
        SubscriptionInfo automationSubscription,
        CancellationToken cancellationToken = default)
    {
        var target = request.Automation;
        var accountId = $"/subscriptions/{target.SubscriptionId}/resourceGroups/{target.ResourceGroup}"
                        + $"/providers/Microsoft.Automation/automationAccounts/{target.Name}";

        var provider = await Find(
            automationSubscription,
            $"/subscriptions/{target.SubscriptionId}/providers/Microsoft.Automation?api-version=2021-04-01",
            "The Microsoft.Automation registration",
            cancellationToken).ConfigureAwait(false);
        var registered = string.Equals(provider?.Text("registrationState"), "Registered", StringComparison.OrdinalIgnoreCase);

        var account = registered
            ? await Find(automationSubscription, $"{accountId}?api-version=2023-11-01", "The Automation account", cancellationToken).ConfigureAwait(false)
            : null;
        if (account is null)
        {
            var denied = await DeniedAsync(request, planSubscription, automationSubscription, true, null, [], cancellationToken).ConfigureAwait(false);
            return new SetupState(registered, false, null, [], null, false, false, false, [], [], denied);
        }

        var principal = account.Value.Text("identity", "principalId");
        var reference = new AutomationRef(automationSubscription, new AutomationAccountInfo(target.SubscriptionId, target.ResourceGroup, target.Name));

        var apps = Find(automationSubscription, $"{accountId}/variables/ScalerApps?{Api}", "The ScalerApps variable", cancellationToken);
        var state = Find(automationSubscription, $"{accountId}/variables/ScalerState?{Api}", "The ScalerState variable", cancellationToken);
        var environment = Find(automationSubscription, $"{accountId}/runtimeEnvironments/{SetupPlanner.RuntimeEnvironment}?{Api}", "The runtime environment", cancellationToken);
        var runbook = Find(automationSubscription, $"{accountId}/runbooks/{SetupPlanner.RunbookName}?{Api}", "The runbook", cancellationToken);
        var details = automation.ReadAsync(reference, cancellationToken);
        var assignments = principal.Length == 0 ? Task.FromResult<IReadOnlyList<RoleAssignmentInfo>>([]) : ReadAssignments(request, planSubscription, principal, cancellationToken);
        await Task.WhenAll(apps, state, environment, runbook, details, assignments).ConfigureAwait(false);

        var read = await details;
        if (read.Problems.Count > 0)
        {
            throw new SetupStateException(string.Join(" ", read.Problems));
        }

        var held = await assignments;
        var notAllowed = await DeniedAsync(request, planSubscription, automationSubscription, false, principal, held, cancellationToken).ConfigureAwait(false);

        return new SetupState(
            registered,
            true,
            principal.Length == 0 ? null : principal,
            held,
            AppsText(await apps),
            await state is not null,
            await environment is not null,
            await runbook is not null,
            read.Schedules,
            read.Links,
            notAllowed);
    }

    /// <summary>
    /// What the signed-in person may not do. When Azure does not say, nothing is reported:
    /// Azure refuses the write itself, and says why.
    /// </summary>
    private async Task<IReadOnlyList<string>> DeniedAsync(
        SetupRequest request,
        SubscriptionInfo planSubscription,
        SubscriptionInfo automationSubscription,
        bool accountMissing,
        string? principal,
        IReadOnlyList<RoleAssignmentInfo> held,
        CancellationToken cancellationToken)
    {
        var denied = new List<string>();

        async Task Check(SubscriptionInfo subscription, string scope, string action, string message)
        {
            try
            {
                var answer = await arm.GetAsync(
                    subscription,
                    $"{scope}/providers/Microsoft.Authorization/permissions?api-version=2022-04-01",
                    cancellationToken).ConfigureAwait(false);
                if (!PermissionRules.Allows(answer, action))
                {
                    denied.Add(message);
                }
            }
            catch (ArmRequestException)
            {
                // Not known: leave it to Azure.
            }
        }

        if (accountMissing)
        {
            var target = request.Automation;
            await Check(
                automationSubscription,
                $"/subscriptions/{target.SubscriptionId}/resourceGroups/{target.ResourceGroup}",
                PermissionRules.CreateAutomationAccount,
                $"You cannot create an Automation account in {target.ResourceGroup}. Ask for the Contributor role there.").ConfigureAwait(false);
        }

        // Only where a role is still missing: a role that is already held needs no permission.
        bool Missing(string scope, string role) =>
            principal is null || !RoleRules.CanChange(held, principal, scope, role);

        if (Missing(request.PlanId, RoleRules.WebPlanContributor))
        {
            await Check(
                planSubscription,
                request.PlanId,
                PermissionRules.AssignRoles,
                $"You cannot assign roles on {request.Plan}. Ask an Owner or User Access Administrator to set it up, or to give you that role.").ConfigureAwait(false);
        }

        foreach (var site in request.Sites.Where(s => Missing(request.SiteId(s.Name), RoleRules.WebsiteContributor)))
        {
            await Check(
                planSubscription,
                request.SiteId(site.Name),
                PermissionRules.AssignRoles,
                $"You cannot assign roles on {site.Name}. Ask an Owner or User Access Administrator to set it up, or to give you that role.").ConfigureAwait(false);
        }

        return denied;
    }

    /// <summary>The variable's value is a JSON-encoded string: the text sits inside quotes.</summary>
    private static string? AppsText(JsonElement? variable)
    {
        var value = variable?.Text("properties", "value");
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<string>(value);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private async Task<IReadOnlyList<RoleAssignmentInfo>> ReadAssignments(
        SetupRequest request,
        SubscriptionInfo subscription,
        string principal,
        CancellationToken cancellationToken)
    {
        var scopes = new[] { request.PlanId }.Concat(request.Sites.Select(s => request.SiteId(s.Name))).Distinct(StringComparer.OrdinalIgnoreCase);
        var found = new List<RoleAssignmentInfo>();
        foreach (var scope in scopes)
        {
            IReadOnlyList<JsonElement> items;
            try
            {
                items = await arm.ListAsync(subscription, $"{scope}/{Roles}", cancellationToken).ConfigureAwait(false);
            }
            catch (ArmRequestException error)
            {
                throw new SetupStateException($"The role assignments of {scope.Split('/')[^1]} could not be read: {error.Message}");
            }

            found.AddRange(items
                .Select(i => new RoleAssignmentInfo(
                    i.Text("properties", "principalId"),
                    i.Text("properties", "principalType"),
                    i.Text("properties", "roleDefinitionId"),
                    i.Text("properties", "scope"),
                    i.Text("id")))
                .Where(a => string.Equals(a.PrincipalId, principal, StringComparison.OrdinalIgnoreCase)));
        }

        return found;
    }

    /// <summary>Null when Azure says it is not there; anything else that fails is an error.</summary>
    private async Task<JsonElement?> Find(
        SubscriptionInfo subscription,
        string path,
        string what,
        CancellationToken cancellationToken)
    {
        try
        {
            return await arm.GetAsync(subscription, path, cancellationToken).ConfigureAwait(false);
        }
        catch (ArmRequestException error) when (error.Status == 404)
        {
            return null;
        }
        catch (ArmRequestException error)
        {
            throw new SetupStateException($"{what} could not be read: {error.Message}");
        }
    }
}
