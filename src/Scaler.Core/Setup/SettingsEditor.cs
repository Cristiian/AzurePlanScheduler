using System.Text.Json;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <summary>The settings of a plan and one of its apps that the app can change.</summary>
public sealed record EditableSettings(
    string Sku,
    string Tier,
    int Instances,
    bool AlwaysOn,
    bool HttpsOnly,
    string MinimumTls,
    bool Http2,
    bool SessionAffinity,
    string HealthCheckPath,
    string FtpAccess);

public static class SettingsRules
{
    public static bool SupportsAlwaysOn(string tier) =>
        !tier.Equals("Free", StringComparison.OrdinalIgnoreCase) && !tier.Equals("Shared", StringComparison.OrdinalIgnoreCase);

    /// <summary>The most instances the tier allows, as far as the app knows; Azure has the last word.</summary>
    public static int MaximumInstances(string tier) =>
        !SupportsAlwaysOn(tier) ? 1
        : tier.Equals("Basic", StringComparison.OrdinalIgnoreCase) ? 3
        : 30;

    /// <summary>Why the new values cannot be saved, or null.</summary>
    public static string? Problem(EditableSettings next)
    {
        if (next.Instances < 1)
        {
            return "The number of instances must be 1 or more.";
        }

        var most = MaximumInstances(next.Tier);
        if (next.Instances > most)
        {
            return $"{next.Sku} allows at most {most} instance{(most == 1 ? "" : "s")}.";
        }

        if (next.AlwaysOn && !SupportsAlwaysOn(next.Tier))
        {
            return $"{next.Sku} does not offer Always On.";
        }

        if (next.HealthCheckPath.Length > 0 && (!next.HealthCheckPath.StartsWith('/') || next.HealthCheckPath.Any(char.IsWhiteSpace)))
        {
            return "The health check path starts with / and has no spaces, such as /health.";
        }

        return null;
    }

    /// <summary>Each difference as "name: old → new", in the order they are shown.</summary>
    public static IReadOnlyList<string> Changes(EditableSettings old, EditableSettings next)
    {
        var changes = new List<string>();
        void Add(string name, string from, string to)
        {
            if (!string.Equals(from, to, StringComparison.Ordinal))
            {
                changes.Add($"{name}: {from} → {to}");
            }
        }

        static string OnOff(bool value) => value ? "On" : "Off";
        static string Path(string value) => value.Length == 0 ? "None" : value;

        Add("Plan tier", $"{old.Sku} {old.Tier}", $"{next.Sku} {next.Tier}");
        Add("Instances", old.Instances.ToString(System.Globalization.CultureInfo.InvariantCulture), next.Instances.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("Always On", OnOff(old.AlwaysOn), OnOff(next.AlwaysOn));
        Add("HTTPS only", OnOff(old.HttpsOnly), OnOff(next.HttpsOnly));
        Add("Minimum TLS version", old.MinimumTls, next.MinimumTls);
        Add("HTTP/2", OnOff(old.Http2), OnOff(next.Http2));
        Add("Session affinity", OnOff(old.SessionAffinity), OnOff(next.SessionAffinity));
        Add("Health check path", Path(old.HealthCheckPath), Path(next.HealthCheckPath));
        Add("FTP access", old.FtpAccess, next.FtpAccess);
        return changes;
    }
}

public interface ISettingsEditor
{
    /// <summary>
    /// Writes only what differs, in an order Azure accepts, and stops at the first refusal. This
    /// changes Azure and may change what it costs: ask first.
    /// </summary>
    Task<ScaleResult> SaveAsync(
        SubscriptionInfo subscription,
        string planId,
        string siteId,
        EditableSettings old,
        EditableSettings next,
        CancellationToken cancellationToken = default);
}

public sealed class SettingsEditor(
    IArmRest reader,
    IArmWriter writer,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : ISettingsEditor
{
    private const string Web = "api-version=2023-12-01";

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public async Task<ScaleResult> SaveAsync(
        SubscriptionInfo subscription,
        string planId,
        string siteId,
        EditableSettings old,
        EditableSettings next,
        CancellationToken cancellationToken = default)
    {
        if (SettingsRules.Problem(next) is { } problem)
        {
            return new ScaleResult(false, problem);
        }

        var config = $"{siteId}/config/web?{Web}";
        var planChanges = old.Sku != next.Sku || old.Tier != next.Tier || old.Instances != next.Instances;
        var done = new List<string>();

        // A tier without Always On refuses a plan whose app still has it on.
        var offFirst = planChanges && old.AlwaysOn && !SettingsRules.SupportsAlwaysOn(next.Tier);
        try
        {
            if (offFirst)
            {
                await Patch(subscription, config, new { properties = new { alwaysOn = false } }, cancellationToken).ConfigureAwait(false);
            }

            if (planChanges)
            {
                try
                {
                    await Patch(subscription, $"{planId}?{Web}", new { sku = new { name = next.Sku, tier = next.Tier, capacity = next.Instances } }, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (offFirst && CloudErrors.IsExpected(error))
                {
                    // A refused change never leaves Always On off.
                    await Patch(subscription, config, new { properties = new { alwaysOn = true } }, cancellationToken).ConfigureAwait(false);
                    throw;
                }

                done.Add("the plan");
                if (next.AlwaysOn && !SettingsRules.SupportsAlwaysOn(old.Tier))
                {
                    await WaitForSkuAsync(subscription, planId, next.Sku, cancellationToken).ConfigureAwait(false);
                }
            }

            var web = new Dictionary<string, object>();
            if (old.AlwaysOn != next.AlwaysOn && !offFirst)
            {
                web["alwaysOn"] = next.AlwaysOn;
            }

            if (old.MinimumTls != next.MinimumTls)
            {
                web["minTlsVersion"] = next.MinimumTls;
            }

            if (old.Http2 != next.Http2)
            {
                web["http20Enabled"] = next.Http2;
            }

            if (old.HealthCheckPath != next.HealthCheckPath)
            {
                web["healthCheckPath"] = next.HealthCheckPath;
            }

            if (old.FtpAccess != next.FtpAccess)
            {
                web["ftpsState"] = next.FtpAccess;
            }

            if (web.Count > 0)
            {
                await Patch(subscription, config, new { properties = web }, cancellationToken).ConfigureAwait(false);
                done.Add("the app's configuration");
            }

            var site = new Dictionary<string, object>();
            if (old.HttpsOnly != next.HttpsOnly)
            {
                site["httpsOnly"] = next.HttpsOnly;
            }

            if (old.SessionAffinity != next.SessionAffinity)
            {
                site["clientAffinityEnabled"] = next.SessionAffinity;
            }

            if (site.Count > 0)
            {
                await Patch(subscription, $"{siteId}?{Web}", new { properties = site }, cancellationToken).ConfigureAwait(false);
            }

            return ScaleResult.Done;
        }
        catch (Exception error) when (CloudErrors.IsExpected(error))
        {
            var why = error is ArmRequestException ? error.Message : CloudErrors.Explain(error);
            return new ScaleResult(
                false,
                done.Count == 0 ? $"Nothing was changed. {why}" : $"Only {string.Join(" and ", done)} changed. {why}");
        }
    }

    private async Task WaitForSkuAsync(SubscriptionInfo subscription, string planId, string sku, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var plan = await reader.GetAsync(subscription, $"{planId}?{Web}", cancellationToken).ConfigureAwait(false);
            if (plan.Text("sku", "name").Equals(sku, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await _delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
    }

    private Task Patch(SubscriptionInfo subscription, string path, object body, CancellationToken cancellationToken) =>
        writer.SendAsync(subscription, new ArmWrite(HttpMethod.Patch, path, JsonSerializer.Serialize(body)), cancellationToken);
}
