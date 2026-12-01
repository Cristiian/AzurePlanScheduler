using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;

namespace Scaler.Core.SignIn;

/// <summary>
/// Lists the subscriptions of every tenant: those with a saved registration through it, and
/// the rest as the Azure CLI reports them. A tenant that fails does not hide the others.
/// </summary>
public sealed class SignInSubscriptionSource(
    ISettingsService settings,
    ISubscriptionSource cli,
    IArmRest arm,
    ILogger<SignInSubscriptionSource> log) : ISubscriptionSource
{
    public async Task<SubscriptionList> GetAsync(CancellationToken cancellationToken = default)
    {
        var registered = settings.Current.Accounts.Where(a => a.UsesRegistration).ToList();
        if (registered.Count == 0)
        {
            return await cli.GetAsync(cancellationToken).ConfigureAwait(false);
        }

        var fromCli = cli.GetAsync(cancellationToken);
        var found = new List<SubscriptionInfo>();
        var notices = new List<string>();
        foreach (var account in registered)
        {
            // Not a subscription yet: it only tells the credential which tenant to use.
            var tenant = new SubscriptionInfo("", "", account.TenantId, account.DisplayName ?? "", "");
            try
            {
                var items = await arm
                    .ListAsync(tenant, "/subscriptions?api-version=2022-12-01", cancellationToken)
                    .ConfigureAwait(false);
                found.AddRange(items
                    .Where(i => SameTenant(i.Text("tenantId"), account.TenantId))
                    .Select(i => tenant with
                    {
                        Id = i.Text("subscriptionId"),
                        Name = i.Text("displayName"),
                        State = i.Text("state"),
                    }));
            }
            catch (Exception error) when (CloudErrors.IsExpected(error))
            {
                log.LogWarning(error, "Could not list the subscriptions of tenant {Tenant}", account.TenantId);
                notices.Add($"Tenant {account.TenantId}: {CloudErrors.Explain(error)} Open Sign-in method.");
            }
        }

        var other = await fromCli.ConfigureAwait(false);
        found.AddRange(other.Subscriptions
            .Where(s => !registered.Any(a => SameTenant(a.TenantId, s.TenantId))));
        notices.AddRange(other.Notices);

        // Without the CLI the registrations are all there is, which is not a problem.
        if (other is { CliFound: true, Problem: { } problem })
        {
            notices.Add(problem);
        }

        if (found.Count == 0)
        {
            var reason = notices.Count > 0
                ? string.Join(' ', notices)
                : "No subscription was found. Open Sign-in method.";
            return new SubscriptionList(true, [], reason);
        }

        return new SubscriptionList(true, found) { Notices = notices };
    }

    private static bool SameTenant(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
