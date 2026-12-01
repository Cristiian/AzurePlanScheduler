using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;

namespace Scaler.Core.SignIn;

/// <summary>Lists the subscriptions with whichever sign-in method the user chose.</summary>
public sealed class SignInSubscriptionSource(
    ISettingsService settings,
    ISubscriptionSource cli,
    IArmRest arm,
    ILogger<SignInSubscriptionSource> log) : ISubscriptionSource
{
    public async Task<SubscriptionList> GetAsync(CancellationToken cancellationToken = default)
    {
        if (settings.Current.SignIn.Method == SignInMethod.AzureCli)
        {
            return await cli.GetAsync(cancellationToken).ConfigureAwait(false);
        }

        var tenants = settings.Current.Accounts.ToList();
        var found = new List<SubscriptionInfo>();
        var notices = new List<string>();
        foreach (var account in tenants)
        {
            // Not a subscription yet: it only tells the credential which tenant to use.
            var tenant = new SubscriptionInfo("", "", account.TenantId, account.DisplayName ?? "", "");
            try
            {
                var items = await arm
                    .ListAsync(tenant, "/subscriptions?api-version=2022-12-01", cancellationToken)
                    .ConfigureAwait(false);
                found.AddRange(items
                    .Where(i => string.Equals(i.Text("tenantId"), account.TenantId, StringComparison.OrdinalIgnoreCase))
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

        if (found.Count == 0)
        {
            var reason = notices.Count > 0
                ? string.Join(' ', notices)
                : "No subscription was found with the app's registration. Open Sign-in method.";
            return new SubscriptionList(true, [], reason);
        }

        return new SubscriptionList(true, found) { Notices = notices };
    }
}
