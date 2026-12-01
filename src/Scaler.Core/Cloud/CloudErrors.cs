using Azure;
using Azure.Identity;

namespace Scaler.Core.Cloud;

/// <summary>The ways reading Azure normally fails, and how to say so.</summary>
public static class CloudErrors
{
    public static bool IsSignIn(Exception error) =>
        error is CredentialUnavailableException or AuthenticationFailedException or AuthenticationRequiredException;

    public static bool IsExpected(Exception error) =>
        IsSignIn(error)
        || error is ArmRequestException or RequestFailedException or HttpRequestException or AggregateException
        // A request that timed out, not one the app cancelled.
        || error is TaskCanceledException { InnerException: TimeoutException };

    public static string Explain(Exception error) => error switch
    {
        _ when IsSignIn(error) => "sign-in needed.",
        ArmRequestException { Status: 403 } or RequestFailedException { Status: 403 } => "no permission.",
        ArmRequestException { Status: > 0 } failed => $"Azure answered {failed.Status} {failed.Code}.",
        RequestFailedException { Status: > 0 } failed => $"Azure answered {failed.Status} {failed.ErrorCode}.",
        _ => "the request failed. The log has the details.",
    };
}
