using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;

namespace Scaler.Core.Cloud;

public sealed class ArmRequestException(int status, string code, string message)
    : Exception($"Azure answered {status} {code}: {message}")
{
    public int Status { get; } = status;

    public string Code { get; } = code;
}

/// <summary>Reads Azure Resource Manager. There is deliberately no way to write.</summary>
public interface IArmRest
{
    /// <param name="path">Path and query, starting with a slash.</param>
    Task<JsonElement> GetAsync(SubscriptionInfo subscription, string path, CancellationToken cancellationToken = default);

    /// <summary>Every item of a list, following its pages.</summary>
    Task<IReadOnlyList<JsonElement>> ListAsync(
        SubscriptionInfo subscription,
        string path,
        CancellationToken cancellationToken = default);
}

public sealed class ArmRest(HttpClient http, ICredentialFactory credentials) : IArmRest
{
    private const string Host = "management.azure.com";
    private const int MaxPages = 100;
    private const int MaxRetries = 3;

    private static readonly string[] Scopes = ["https://management.azure.com/.default"];
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(10);

    public async Task<JsonElement> GetAsync(
        SubscriptionInfo subscription,
        string path,
        CancellationToken cancellationToken = default) =>
        await SendAsync(subscription, Address(path), cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<JsonElement>> ListAsync(
        SubscriptionInfo subscription,
        string path,
        CancellationToken cancellationToken = default)
    {
        var items = new List<JsonElement>();
        Uri? next = Address(path);
        for (var page = 0; next is not null; page++)
        {
            if (page == MaxPages)
            {
                throw new ArmRequestException(0, "TooManyPages", "The list did not end.");
            }

            var body = await SendAsync(subscription, next, cancellationToken).ConfigureAwait(false);
            items.AddRange(body.Items("value"));
            var link = body.Text("nextLink");
            next = link.Length == 0 ? null : Checked(link);
        }

        return items;
    }

    private static Uri Address(string path) =>
        path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal)
            ? new Uri($"https://{Host}{path}")
            : throw new ArgumentException("The path must start with one slash.", nameof(path));

    // The token goes only to Azure, whatever address an answer names.
    private static Uri Checked(string link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var address)
        && address.Scheme == Uri.UriSchemeHttps
        && string.Equals(address.Host, Host, StringComparison.OrdinalIgnoreCase)
        && address.IsDefaultPort
            ? address
            : throw new ArmRequestException(0, "UnexpectedLink", "The next page is not on Azure.");

    private async Task<JsonElement> SendAsync(
        SubscriptionInfo subscription,
        Uri address,
        CancellationToken cancellationToken)
    {
        var token = await credentials.For(subscription)
            .GetTokenAsync(new TokenRequestContext(Scopes), cancellationToken)
            .ConfigureAwait(false);

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);

            var busy = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
            if (busy && attempt < MaxRetries)
            {
                var asked = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt + 1);
                await Task.Delay(asked < LongestWait ? asked : LongestWait, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw Failure((int)response.StatusCode, text);
            }

            try
            {
                using var document = JsonDocument.Parse(text);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new ArmRequestException((int)response.StatusCode, "NotJson", "The answer could not be read.");
            }
        }
    }

    private static ArmRequestException Failure(int status, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            var error = root.Find("error") ?? root;
            return new ArmRequestException(status, error.Text("code"), error.Text("message"));
        }
        catch (JsonException)
        {
            return new ArmRequestException(status, "", "No details.");
        }
    }
}
