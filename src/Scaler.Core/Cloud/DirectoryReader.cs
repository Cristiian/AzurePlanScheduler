using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Logging;

namespace Scaler.Core.Cloud;

/// <summary>A client secret or certificate: when it ends, never its value.</summary>
/// <param name="Kind">"Secret" or "Certificate".</param>
public sealed record CredentialDate(string Kind, string Name, DateTimeOffset? Ends);

/// <param name="Name">Null when the principal could not be read.</param>
/// <param name="Credentials">The dates that were read; it may be incomplete when there is a problem.</param>
/// <param name="Problem">Why dates are missing.</param>
public sealed record PrincipalInfo(
    string Id,
    string? Name,
    bool ManagedIdentity,
    IReadOnlyList<CredentialDate> Credentials,
    string? Problem = null);

public interface IDirectoryReader
{
    /// <summary>Reads a service principal of the subscription's tenant. Never throws for a refusal.</summary>
    Task<PrincipalInfo> ReadPrincipalAsync(
        SubscriptionInfo subscription,
        string principalId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads Microsoft Entra ID through Microsoft Graph with the Azure CLI session of the
/// tenant: an app registration of this app has no permission for it. Only GET requests,
/// and the token goes only to Microsoft Graph.
/// </summary>
public sealed class DirectoryReader(
    HttpClient http,
    Func<SubscriptionInfo, TokenCredential> cliCredential,
    ILogger<DirectoryReader> log) : IDirectoryReader
{
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const string Dates = "passwordCredentials,keyCredentials";

    private static readonly string[] Scopes = ["https://graph.microsoft.com/.default"];

    // Keeps each token, so the CLI is not started for every request.
    private readonly Dictionary<string, TokenCredential> _credentials = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public async Task<PrincipalInfo> ReadPrincipalAsync(
        SubscriptionInfo subscription,
        string principalId,
        CancellationToken cancellationToken = default)
    {
        PrincipalInfo Unread(string problem) => new(principalId, null, false, [], problem);

        // Only an ID goes into the address.
        if (!Guid.TryParse(principalId, out var id))
        {
            return Unread("It could not be read: its ID is not valid.");
        }

        try
        {
            var principal = await GetAsync(
                subscription,
                $"{Graph}/servicePrincipals/{id:D}?$select=appId,displayName,servicePrincipalType,{Dates}",
                cancellationToken).ConfigureAwait(false);
            if (principal.Body is not { } found)
            {
                return Unread($"It could not be read: {Explain(principal.Status)}");
            }

            var name = found.Text("displayName");

            // Azure creates and renews what a managed identity signs in with.
            if (found.Text("servicePrincipalType") == "ManagedIdentity")
            {
                return new PrincipalInfo(principalId, name, true, []);
            }

            var credentials = new Dictionary<string, CredentialDate>(StringComparer.OrdinalIgnoreCase);
            Collect(credentials, found);

            // The secrets are usually on the registration, in the tenant that owns it.
            string? problem = null;
            if (Guid.TryParse(found.Text("appId"), out var appId))
            {
                var registration = await GetAsync(
                    subscription,
                    $"{Graph}/applications(appId='{appId:D}')?$select={Dates}",
                    cancellationToken).ConfigureAwait(false);
                if (registration.Body is { } application)
                {
                    Collect(credentials, application);
                }
                else
                {
                    problem = registration.Status == HttpStatusCode.NotFound
                        ? "Its registration is not in this tenant, so its secrets cannot be seen here."
                        : $"The dates of its registration could not be read: {Explain(registration.Status)}";
                }
            }

            return new PrincipalInfo(
                principalId, name, false,
                [.. credentials.Values.OrderBy(c => c.Ends).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)],
                problem);
        }
        catch (Exception error) when (CloudErrors.IsExpected(error))
        {
            log.LogWarning(error, "A service principal could not be read");
            return Unread(CloudErrors.IsSignIn(error)
                ? "It could not be read: sign in to the Azure CLI for this tenant."
                : $"It could not be read: {CloudErrors.Explain(error)}");
        }
    }

    private static void Collect(Dictionary<string, CredentialDate> into, JsonElement owner)
    {
        foreach (var (list, kind) in new[] { ("passwordCredentials", "Secret"), ("keyCredentials", "Certificate") })
        {
            foreach (var item in owner.Items(list))
            {
                var key = item.Text("keyId");
                into[key.Length > 0 ? key : $"{kind}{into.Count}"] =
                    new CredentialDate(kind, item.Text("displayName"), item.Time("endDateTime"));
            }
        }
    }

    private async Task<(JsonElement? Body, HttpStatusCode Status)> GetAsync(
        SubscriptionInfo subscription,
        string address,
        CancellationToken cancellationToken)
    {
        var token = await CredentialFor(subscription)
            .GetTokenAsync(new TokenRequestContext(Scopes), cancellationToken)
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return (null, response.StatusCode);
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(text);
            return (document.RootElement.Clone(), response.StatusCode);
        }
        catch (JsonException)
        {
            return (null, response.StatusCode);
        }
    }

    private TokenCredential CredentialFor(SubscriptionInfo subscription)
    {
        lock (_gate)
        {
            if (!_credentials.TryGetValue(subscription.Id, out var credential))
            {
                credential = new CachedTokenCredential(cliCredential(subscription));
                _credentials[subscription.Id] = credential;
            }

            return credential;
        }
    }

    private static string Explain(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "no permission.",
        HttpStatusCode.NotFound => "it was not found.",
        HttpStatusCode.OK => "the answer could not be read.",
        _ => $"Microsoft Graph answered {(int)status}.",
    };
}
