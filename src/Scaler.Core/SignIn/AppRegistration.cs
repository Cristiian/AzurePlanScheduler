using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Scaler.Core.Cloud;

namespace Scaler.Core.SignIn;

/// <param name="Created">False when a registration with that name already existed.</param>
public sealed record RegistrationResult(bool Created, string ClientId);

public interface IAppRegistrationService
{
    /// <summary>
    /// Creates the app's registration in the tenant of a subscription, unless one with the
    /// same name exists. This changes Microsoft Entra ID: ask the user first.
    /// </summary>
    Task<RegistrationResult> CreateAsync(
        SubscriptionInfo homeTenant,
        string name,
        CancellationToken cancellationToken = default);
}

public sealed class GraphRequestException(string message) : Exception(message);

/// <summary>What the registration contains.</summary>
public static class AppRegistrationRequest
{
    public const string Audience = "AzureADandPersonalMicrosoftAccount";
    public const string RedirectUri = "http://localhost";

    // Microsoft's IDs for Azure Resource Manager and its user_impersonation permission.
    public const string ResourceManagerAppId = "797f4846-ba00-4fd7-ba43-dac1f8f63013";
    public const string UserImpersonationId = "41094075-9dad-400e-a0bd-54e686782033";

    private const int LongestName = 90;

    /// <summary>Null when the name can be used.</summary>
    public static string? NameProblem(string name) =>
        string.IsNullOrWhiteSpace(name) ? "Enter a name."
        : name.Length > LongestName ? $"Use at most {LongestName} characters."
        : name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '(' or ')') ? null
        : "Use letters, digits, spaces and - _ . ( ) only.";

    /// <summary>The request body. There is no secret and no certificate in it.</summary>
    public static string Body(string name) => JsonSerializer.Serialize(new
    {
        displayName = name,
        signInAudience = Audience,

        // Required for registrations that accept personal Microsoft accounts.
        api = new { requestedAccessTokenVersion = 2 },
        publicClient = new { redirectUris = new[] { RedirectUri } },
        isFallbackPublicClient = true,
        requiredResourceAccess = new[]
        {
            new
            {
                resourceAppId = ResourceManagerAppId,
                resourceAccess = new[] { new { id = UserImpersonationId, type = "Scope" } },
            },
        },
    });
}

/// <summary>Calls Microsoft Graph with the Azure CLI session of the chosen tenant.</summary>
public sealed class AppRegistrationService(
    HttpClient http,
    Func<SubscriptionInfo, TokenCredential> cliCredential) : IAppRegistrationService
{
    private const string Applications = "https://graph.microsoft.com/v1.0/applications";

    private static readonly string[] Scopes = ["https://graph.microsoft.com/.default"];

    public async Task<RegistrationResult> CreateAsync(
        SubscriptionInfo homeTenant,
        string name,
        CancellationToken cancellationToken = default)
    {
        if (AppRegistrationRequest.NameProblem(name) is { } problem)
        {
            throw new ArgumentException(problem, nameof(name));
        }

        var token = await cliCredential(homeTenant)
            .GetTokenAsync(new TokenRequestContext(Scopes), cancellationToken)
            .ConfigureAwait(false);

        // The name check above leaves no quote to escape.
        var filter = Uri.EscapeDataString($"displayName eq '{name}'");
        var existing = await SendAsync(
            HttpMethod.Get, $"{Applications}?$filter={filter}", token, null, cancellationToken).ConfigureAwait(false);
        var match = existing.Items("value").Select(a => a.Text("appId")).FirstOrDefault(id => id.Length > 0);
        if (match is not null)
        {
            return new RegistrationResult(false, match);
        }

        var created = await SendAsync(
            HttpMethod.Post, Applications, token, AppRegistrationRequest.Body(name), cancellationToken)
            .ConfigureAwait(false);
        var clientId = created.Text("appId");
        return clientId.Length > 0
            ? new RegistrationResult(true, clientId)
            : throw new GraphRequestException("Microsoft Graph returned no client ID. Check the portal.");
    }

    private async Task<JsonElement> SendAsync(
        HttpMethod method,
        string address,
        AccessToken token,
        string? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonElement answer = default;
        try
        {
            using var document = JsonDocument.Parse(text);
            answer = document.RootElement.Clone();
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            // The status below says enough.
        }
        catch (JsonException)
        {
            throw new GraphRequestException("Microsoft Graph returned an answer that could not be read.");
        }

        if (!response.IsSuccessStatusCode)
        {
            var detail = answer.ValueKind == JsonValueKind.Object ? answer.Text("error", "message") : "";
            throw new GraphRequestException($"Microsoft Graph answered {(int)response.StatusCode}. {detail}".Trim());
        }

        return answer;
    }
}
