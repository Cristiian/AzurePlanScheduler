using Azure.Core;

namespace Scaler.Core.Cloud;

/// <summary>
/// Keeps each token until shortly before it expires. Without this, every request made
/// with the CLI credential would start the Azure CLI again.
/// </summary>
public sealed class CachedTokenCredential(TokenCredential inner, TimeProvider? clock = null) : TokenCredential
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, AccessToken> _tokens = [];

    public override async ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        // A claims challenge asks for a new token, not the one that was refused.
        if (!string.IsNullOrEmpty(requestContext.Claims))
        {
            return await inner.GetTokenAsync(requestContext, cancellationToken).ConfigureAwait(false);
        }

        var key = $"{requestContext.TenantId}|{string.Join(' ', requestContext.Scopes)}";
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_tokens.TryGetValue(key, out var cached) && cached.ExpiresOn - _clock.GetUtcNow() > Margin)
            {
                return cached;
            }

            var token = await inner.GetTokenAsync(requestContext, cancellationToken).ConfigureAwait(false);
            _tokens[key] = token;
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();
}
