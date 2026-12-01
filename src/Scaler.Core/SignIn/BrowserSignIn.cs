using Azure.Core;
using Azure.Identity;

namespace Scaler.Core.SignIn;

public interface IBrowserSignIn
{
    /// <summary>A credential that never opens a browser: it fails when a sign-in is needed.</summary>
    TokenCredential SilentCredential(string clientId, string tenantId);

    /// <summary>Opens the browser to sign in to a tenant. Returns the signed-in user.</summary>
    Task<string> SignInAsync(string clientId, string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Forgets which account signed in to a tenant.</summary>
    void Forget(string clientId, string tenantId);
}

/// <summary>
/// Browser sign-in with the user's own app registration. The tokens live in the cache of
/// Azure Identity, encrypted for the Windows user. This class stores only the record that
/// says which account to use, which holds no token.
/// </summary>
public sealed class BrowserSignIn(AppPaths paths) : IBrowserSignIn
{
    private const string CacheName = "AzurePlanScheduler";

    private static readonly string[] Scopes = ["https://management.azure.com/.default"];

    public TokenCredential SilentCredential(string clientId, string tenantId)
    {
        var file = RecordFile(clientId, tenantId);
        AuthenticationRecord? record = null;
        if (File.Exists(file))
        {
            using var stream = File.OpenRead(file);
            record = AuthenticationRecord.Deserialize(stream);
        }

        var options = Options(clientId, tenantId);
        options.AuthenticationRecord = record;
        options.DisableAutomaticAuthentication = true;
        return new SavedSignInCredential(new InteractiveBrowserCredential(options));
    }

    public async Task<string> SignInAsync(
        string clientId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var file = RecordFile(clientId, tenantId);
        var credential = new InteractiveBrowserCredential(Options(clientId, tenantId));
        var record = await credential
            .AuthenticateAsync(new TokenRequestContext(Scopes), cancellationToken)
            .ConfigureAwait(false);

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await using var stream = File.Create(file);
        await record.SerializeAsync(stream, cancellationToken).ConfigureAwait(false);
        return record.Username;
    }

    public void Forget(string clientId, string tenantId)
    {
        var file = RecordFile(clientId, tenantId);
        if (File.Exists(file))
        {
            File.Delete(file);
        }
    }

    private static InteractiveBrowserCredentialOptions Options(string clientId, string tenantId) => new()
    {
        ClientId = clientId,
        TenantId = tenantId,
        RedirectUri = new Uri("http://localhost"),
        TokenCachePersistenceOptions = new TokenCachePersistenceOptions { Name = CacheName },
    };

    // Both parts must be IDs, so neither can point outside the folder.
    private string RecordFile(string clientId, string tenantId) =>
        Guid.TryParse(clientId, out var client) && Guid.TryParse(tenantId, out var tenant)
            ? Path.Combine(paths.DataFolder, "signin", $"{client:D}_{tenant:D}.record")
            : throw new CredentialUnavailableException("The client ID or tenant ID is not valid.");
}
