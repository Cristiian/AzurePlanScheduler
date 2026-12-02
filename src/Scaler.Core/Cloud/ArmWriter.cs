using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;

namespace Scaler.Core.Cloud;

/// <param name="Path">Path and query, starting with one slash.</param>
public sealed record ArmWrite(HttpMethod Method, string Path, string? Body = null, string ContentType = "application/json");

/// <summary>
/// Changes Azure Resource Manager. Only the setup service uses it, and only for a plan the
/// person confirmed, so reading (<see cref="IArmRest"/>) and writing stay apart.
/// </summary>
public interface IArmWriter
{
    /// <returns>The answer, or null when it has no body.</returns>
    Task<JsonElement?> SendAsync(
        SubscriptionInfo subscription,
        ArmWrite write,
        CancellationToken cancellationToken = default);
}

public sealed class ArmWriter(HttpClient http, ICredentialFactory credentials) : IArmWriter
{
    private const string Host = "management.azure.com";
    private const int MaxRetries = 3;

    private static readonly string[] Scopes = ["https://management.azure.com/.default"];
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(10);

    public async Task<JsonElement?> SendAsync(
        SubscriptionInfo subscription,
        ArmWrite write,
        CancellationToken cancellationToken = default)
    {
        if (write.Method != HttpMethod.Put && write.Method != HttpMethod.Patch && write.Method != HttpMethod.Post
            && write.Method != HttpMethod.Delete)
        {
            throw new ArgumentException("Only PUT, PATCH, POST and DELETE change Azure.", nameof(write));
        }

        if (!write.Path.StartsWith('/') || write.Path.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("The path must start with one slash.", nameof(write));
        }

        var address = new Uri($"https://{Host}{write.Path}");
        var token = await credentials.For(subscription)
            .GetTokenAsync(new TokenRequestContext(Scopes), cancellationToken)
            .ConfigureAwait(false);

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(write.Method, address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            if (write.Body is not null)
            {
                request.Content = new StringContent(write.Body, Encoding.UTF8, write.ContentType);
            }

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

            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                using var document = JsonDocument.Parse(text);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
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
