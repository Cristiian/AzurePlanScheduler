using System.Text.RegularExpressions;

namespace Scaler.Core.Logging;

/// <summary>Removes tokens and secrets from text before it is written anywhere.</summary>
public static partial class SecretRedactor
{
    private const string Mask = "[redacted]";

    public static string Redact(string text)
    {
        text = JsonWebToken().Replace(text, Mask);
        text = BearerValue().Replace(text, "${scheme}" + Mask);
        text = QuotedValue().Replace(text, "${name}" + Mask);
        return AssignedValue().Replace(text, "${name}" + Mask);
    }

    // header.payload.signature, as in Entra access and ID tokens
    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*")]
    private static partial Regex JsonWebToken();

    [GeneratedRegex(@"(?<scheme>\bBearer\s+)(?!\[redacted\])[^\s""',;]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerValue();

    // "access_token": "value"
    [GeneratedRegex(
        @"(?<name>""(?:access_?token|refresh_?token|id_?token|client_?secret|password)""\s*:\s*"")(?:\\.|[^""\\])+",
        RegexOptions.IgnoreCase)]
    private static partial Regex QuotedValue();

    // access_token=value, in form bodies and URLs; sig is a storage signature
    [GeneratedRegex(
        @"(?<name>\b(?:access_?token|refresh_?token|id_?token|client_?secret|password|sig)=)[^&\s""']+",
        RegexOptions.IgnoreCase)]
    private static partial Regex AssignedValue();
}
