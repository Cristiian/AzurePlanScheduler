using System.Diagnostics;
using Scaler.Core.Logging;

namespace Scaler.Core.Cloud;

/// <param name="Output">What the command printed.</param>
/// <param name="Errors">The lines of its error output, which also carry warnings.</param>
public sealed record CliRun(int ExitCode, string Output, IReadOnlyList<string> Errors);

public interface ICliRunner
{
    /// <summary>
    /// Runs the Azure CLI. The arguments must never hold text typed by a user. Null when
    /// the CLI is not found.
    /// </summary>
    Task<CliRun?> RunAsync(
        string arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        Action<string>? errorLine = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Runs the Azure CLI without a console window.</summary>
public sealed class CliRunner(Func<string?>? findCli = null) : ICliRunner
{
    private readonly Func<string?> _findCli = findCli
        ?? (() => AzureCliSubscriptionSource.FindCli(Environment.GetEnvironmentVariable("PATH"), File.Exists));

    public async Task<CliRun?> RunAsync(
        string arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        Action<string>? errorLine = null,
        CancellationToken cancellationToken = default)
    {
        if (_findCli() is not { } cli)
        {
            return null;
        }

        var start = AzureCliSubscriptionSource.StartInfo(cli, arguments);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        using var process = new Process { StartInfo = start };
        process.Start();
        try
        {
            using var output = new MemoryStream();
            var reading = process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken);
            var errors = ReadLinesAsync(process.StandardError, errorLine, cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await reading.ConfigureAwait(false);
            var lines = await errors.ConfigureAwait(false);
            return new CliRun(process.ExitCode, AzureCliSubscriptionSource.Decode(output.ToArray()), lines);
        }
        catch (OperationCanceledException)
        {
            AzureCliSubscriptionSource.Kill(process);
            throw;
        }
    }

    private static async Task<IReadOnlyList<string>> ReadLinesAsync(
        StreamReader reader,
        Action<string>? each,
        CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            lines.Add(line);
            each?.Invoke(line);
        }

        return lines;
    }
}

/// <param name="Problem">Why it failed, or what went wrong although it succeeded.</param>
public sealed record CliLoginResult(bool Succeeded, string? Problem = null)
{
    /// <summary>The subscriptions the CLI did not list before.</summary>
    public IReadOnlyList<SubscriptionInfo> Added { get; init; } = [];
}

public interface ICliLogin
{
    /// <summary>Opens the browser to sign in. Returns when the CLI has finished.</summary>
    /// <param name="progress">Told what the user has to do, if the browser cannot open.</param>
    Task<CliLoginResult> LoginAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Signs the Azure CLI in to another account. The CLI's default subscription is put back
/// afterwards, so scripts that rely on it keep their target.
/// </summary>
public sealed class AzureCliLogin(ICliRunner cli, ICliSubscriptionSource accounts) : ICliLogin
{
    private const string NotFound = "The Azure CLI was not found on this PC.";

    // For this one command only: no question in a console nobody sees, and the browser
    // instead of the Windows account window, which expects a window to belong to.
    private static readonly Dictionary<string, string> Unattended = new()
    {
        ["AZURE_CORE_LOGIN_EXPERIENCE_V2"] = "off",
        ["AZURE_CORE_ENABLE_BROKER_ON_WINDOWS"] = "false",
    };

    public async Task<CliLoginResult> LoginAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var before = await accounts.GetAsync(cancellationToken).ConfigureAwait(false);
        if (!before.CliFound)
        {
            return new CliLoginResult(false, NotFound);
        }

        var previous = await DefaultSubscriptionAsync(cancellationToken).ConfigureAwait(false);
        var login = await cli.RunAsync(
            "login --output none",
            Unattended,
            line =>
            {
                // Without a browser the CLI asks for a code to be typed on a web page.
                if (line.Contains("devicelogin", StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report(Plain(line));
                }
            },
            cancellationToken).ConfigureAwait(false);
        if (login is null)
        {
            return new CliLoginResult(false, NotFound);
        }

        if (login.ExitCode != 0)
        {
            return new CliLoginResult(false, $"The Azure CLI sign-in failed: {Reason(login.Errors)}");
        }

        // Not cancellable: the sign-in has already changed the default.
        string? problem = null;
        if (previous is not null)
        {
            var restore = await cli
                .RunAsync($"account set --subscription {previous}", cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            if (restore is not { ExitCode: 0 })
            {
                problem = "The Azure CLI's default subscription changed and could not be put back.";
            }
        }

        var after = await accounts.GetAsync(cancellationToken).ConfigureAwait(false);
        var known = before.Subscriptions.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new CliLoginResult(true, problem ?? after.Problem)
        {
            Added = [.. after.Subscriptions.Where(s => !known.Contains(s.Id))],
        };
    }

    // Only an ID is accepted, because it goes back on a command line.
    private async Task<string?> DefaultSubscriptionAsync(CancellationToken cancellationToken)
    {
        var show = await cli
            .RunAsync("account show --query id --output tsv", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return show is { ExitCode: 0 } && Guid.TryParse(show.Output.Trim(), out var id) ? id.ToString("D") : null;
    }

    private static string Reason(IReadOnlyList<string> errors)
    {
        var lines = errors.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var reason = lines.FirstOrDefault(l => l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
                     ?? lines.LastOrDefault();
        return reason is null ? "no details." : SecretRedactor.Redact(Plain(reason));
    }

    private static string Plain(string line)
    {
        var text = line.Trim();
        foreach (var prefix in (string[])["ERROR:", "WARNING:"])
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return text[prefix.Length..].Trim();
            }
        }

        return text;
    }
}
