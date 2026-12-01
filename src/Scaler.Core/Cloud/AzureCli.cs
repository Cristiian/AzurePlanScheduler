using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Scaler.Core.Cloud;

/// <param name="Problem">Set when the list could not be obtained.</param>
public sealed record SubscriptionList(bool CliFound, IReadOnlyList<SubscriptionInfo> Subscriptions, string? Problem = null)
{
    /// <summary>What is missing from a list that was otherwise obtained.</summary>
    public IReadOnlyList<string> Notices { get; init; } = [];
}

public interface ISubscriptionSource
{
    Task<SubscriptionList> GetAsync(CancellationToken cancellationToken = default);
}

/// <summary>The list the Azure CLI holds, whichever sign-in method the app uses.</summary>
public interface ICliSubscriptionSource : ISubscriptionSource;

/// <summary>Asks the Azure CLI which subscriptions it is signed in to. Reads only.</summary>
public sealed class AzureCliSubscriptionSource : ICliSubscriptionSource
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public async Task<SubscriptionList> GetAsync(CancellationToken cancellationToken = default)
    {
        var cli = FindCli(Environment.GetEnvironmentVariable("PATH"), File.Exists);
        if (cli is null)
        {
            return new SubscriptionList(false, [], "The Azure CLI was not found on this PC.");
        }

        using var process = new Process { StartInfo = StartInfo(cli, "account list --all --output json") };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            process.Start();
            using var output = new MemoryStream();
            var reading = process.StandardOutput.BaseStream.CopyToAsync(output, limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            await reading.ConfigureAwait(false);
            var errorText = await errors.ConfigureAwait(false);

            return process.ExitCode == 0
                ? new SubscriptionList(true, Parse(Decode(output.ToArray())))
                : new SubscriptionList(true, [], $"The Azure CLI failed: {FirstLine(errorText)}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Kill(process);
            return new SubscriptionList(true, [], "The Azure CLI did not answer in time.");
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
        catch (Exception error) when (error is JsonException or System.ComponentModel.Win32Exception or IOException)
        {
            return new SubscriptionList(true, [], $"The Azure CLI answer could not be read: {error.Message}");
        }
    }

    // Nothing typed by a user may reach these arguments: they go through cmd.exe.
    internal static ProcessStartInfo StartInfo(string cli, string arguments) => new()
    {
        FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
        Arguments = $"/d /s /c \"\"{cli}\" {arguments}\"",
        WorkingDirectory = Environment.SystemDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };

    /// <summary>
    /// Looks only at absolute folders in PATH, never the current directory, so a planted
    /// file next to the app cannot run in place of the CLI.
    /// </summary>
    public static string? FindCli(string? pathVariable, Func<string, bool> exists) =>
        (pathVariable ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => folder.Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, "az.cmd"))
            .FirstOrDefault(exists);

    /// <summary>Parses the output of <c>az account list</c>.</summary>
    public static IReadOnlyList<SubscriptionInfo> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Expected a list of subscriptions.");
        }

        var result = new List<SubscriptionInfo>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var id = Text(item, "id");
            var tenant = Text(item, "tenantId");

            // A tenant without subscriptions is listed under the tenant's own ID.
            if (!Guid.TryParse(id, out var subscriptionId)
                || !Guid.TryParse(tenant, out var tenantId)
                || subscriptionId == tenantId)
            {
                continue;
            }

            var user = item.TryGetProperty("user", out var account) ? Text(account, "name") : "";
            result.Add(new SubscriptionInfo(id, Text(item, "name"), tenant, user, Text(item, "state")));
        }

        return result;
    }

    /// <summary>The CLI writes UTF-8 or the Windows code page, depending on the machine.</summary>
    public static string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Latin-1 matches the Western European code page for accented letters.
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : "";

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "no details";

    internal static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already finished, or never started.
        }
    }
}
