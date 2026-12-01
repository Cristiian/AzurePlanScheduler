using Azure.Core;

namespace Scaler.Core.SignIn;

/// <summary>
/// Asks for the kind of token the browser sign-in saved. The library keeps tokens with
/// Continuous Access Evaluation (CAE) in a second cache, which that sign-in leaves empty,
/// and the Azure SDK clients ask for CAE: without this they report that a sign-in is
/// needed right after one.
/// </summary>
public sealed class SavedSignInCredential(TokenCredential inner) : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        inner.GetToken(WithoutCae(requestContext), cancellationToken);

    public override ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken) =>
        inner.GetTokenAsync(WithoutCae(requestContext), cancellationToken);

    private static TokenRequestContext WithoutCae(TokenRequestContext request) => new(
        request.Scopes,
        request.ParentRequestId,
        request.Claims,
        request.TenantId,
        isCaeEnabled: false);
}
