using Azure.Core;
using Azure.Identity;
using Scaler.Core.Settings;
using Scaler.Core.SignIn;

namespace Scaler.Core.Cloud;

public interface ICredentialFactory
{
    /// <summary>The credential that reaches a subscription with the chosen sign-in method.</summary>
    TokenCredential For(SubscriptionInfo subscription);

    /// <summary>Forgets cached credentials, after the sign-in method changes.</summary>
    void Reset();
}

public sealed class CredentialFactory(ISettingsService settings, IBrowserSignIn browser) : ICredentialFactory
{
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(60);

    private readonly Dictionary<string, TokenCredential> _credentials = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public TokenCredential For(SubscriptionInfo subscription)
    {
        var own = settings.Current.RegistrationFor(subscription.TenantId)?.ClientId;

        // The CLI picks the account by subscription; the browser sign-in is per tenant.
        var key = own is null ? $"cli|{subscription.Id}" : $"own|{own}|{subscription.TenantId}";

        lock (_gate)
        {
            if (!_credentials.TryGetValue(key, out var credential))
            {
                credential = new CachedTokenCredential(own is null
                    ? Cli(subscription)
                    : browser.SilentCredential(own, subscription.TenantId));
                _credentials[key] = credential;
            }

            return credential;
        }
    }

    /// <summary>
    /// The Azure CLI session of the subscription's account. Starting the CLI can take
    /// longer than the library's default wait.
    /// </summary>
    public static TokenCredential Cli(SubscriptionInfo subscription) =>
        new AzureCliCredential(new AzureCliCredentialOptions
        {
            Subscription = subscription.Id,
            ProcessTimeout = CliTimeout,
        });

    public void Reset()
    {
        lock (_gate)
        {
            _credentials.Clear();
        }
    }
}
