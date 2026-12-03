using System.Text.Json;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <param name="Message">Why nothing, or only part, was done; empty on success.</param>
public sealed record ScaleResult(bool Succeeded, string Message)
{
    public static readonly ScaleResult Done = new(true, "");
}

public interface IAppOperator
{
    /// <summary>Restarts an app. This changes Azure: ask first.</summary>
    Task RestartAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default);

    Task StopAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default);

    Task StartAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts a plan on the tier its entry uses during hours, then Always On on the apps that ask
    /// for it. This changes Azure and what it costs: ask first.
    /// </summary>
    Task<ScaleResult> ScaleUpAsync(SubscriptionInfo subscription, PlanEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts a plan on the tier its entry uses outside hours, the way the runbook does: nothing is
    /// changed if something blocks the tier, and Always On is put back if Azure refuses.
    /// </summary>
    Task<ScaleResult> ScaleDownAsync(SubscriptionInfo subscription, PlanEntry entry, CancellationToken cancellationToken = default);
}

/// <summary>What Azure says about one app, as far as it matters for a smaller tier.</summary>
public sealed record SiteReading(string Name, IReadOnlyList<(string Host, string SslState)> HostNames, bool VirtualNetwork, int Slots);

/// <summary>The rules of <c>Scale-Resources.ps1</c> for what blocks the tier used outside hours.</summary>
public static class DownBlockers
{
    public static IReadOnlyList<string> Check(PlanEntry entry, int workers, IReadOnlyList<string> appsOnPlan, IReadOnlyList<SiteReading> sites)
    {
        var blockers = new List<string>();
        var listed = entry.Sites.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        blockers.AddRange(appsOnPlan.Where(a => !listed.Contains(a))
            .Select(a => $"'{a}' is on the plan but not in the list, and the change would affect it"));

        var free = entry.Down.Tier.Equals("Free", StringComparison.OrdinalIgnoreCase);
        var shared = entry.Down.Tier.Equals("Shared", StringComparison.OrdinalIgnoreCase);
        if (!free && !shared)
        {
            return blockers;
        }

        if (workers > 1)
        {
            blockers.Add($"the plan has {workers} instances and {entry.Down.Sku} allows one");
        }

        foreach (var site in sites)
        {
            if (site.Slots > 0)
            {
                blockers.Add($"'{site.Name}' has {site.Slots} deployment slot(s)");
            }

            if (site.VirtualNetwork)
            {
                blockers.Add($"'{site.Name}' has virtual network integration");
            }

            foreach (var (host, ssl) in site.HostNames)
            {
                if (host.EndsWith(".azurewebsites.net", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var bound = ssl.Length > 0 && !ssl.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
                if (free || bound)
                {
                    blockers.Add($"'{site.Name}' has {(bound ? "a custom domain with a TLS binding" : "a custom domain")} ({host})");
                }
            }
        }

        return blockers;
    }
}

public sealed class AppOperator(
    IArmRest reader,
    IArmWriter writer,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : IAppOperator
{
    private const string Web = "api-version=2023-12-01";

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public Task RestartAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) =>
        Post(subscription, $"{siteId}/restart?{Web}", cancellationToken);

    public Task StopAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) =>
        Post(subscription, $"{siteId}/stop?{Web}", cancellationToken);

    public Task StartAsync(SubscriptionInfo subscription, string siteId, CancellationToken cancellationToken = default) =>
        Post(subscription, $"{siteId}/start?{Web}", cancellationToken);

    public async Task<ScaleResult> ScaleUpAsync(SubscriptionInfo subscription, PlanEntry entry, CancellationToken cancellationToken = default)
    {
        await SetTierAsync(subscription, entry, entry.Up, cancellationToken).ConfigureAwait(false);
        if (!SupportsAlwaysOn(entry.Up.Tier) || !entry.Sites.Any(s => s.AlwaysOn))
        {
            return ScaleResult.Done;
        }

        // The plan must finish moving to the paid tier before Always On is accepted.
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var plan = await reader.GetAsync(subscription, $"{PlanId(entry)}?{Web}", cancellationToken).ConfigureAwait(false);
            if (plan.Text("sku", "name").Equals(entry.Up.Sku, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            await _delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }

        var failed = new List<string>();
        foreach (var site in entry.Sites.Where(s => s.AlwaysOn))
        {
            try
            {
                if (!await AlwaysOnAsync(subscription, entry, site.Name, cancellationToken).ConfigureAwait(false))
                {
                    await SetAlwaysOnAsync(subscription, entry, site.Name, true, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (CloudErrors.IsExpected(error))
            {
                failed.Add($"Always On on '{site.Name}': {Say(error)}");
            }
        }

        return failed.Count == 0
            ? ScaleResult.Done
            : new ScaleResult(false, "The tier changed, but " + string.Join("; ", failed));
    }

    public async Task<ScaleResult> ScaleDownAsync(SubscriptionInfo subscription, PlanEntry entry, CancellationToken cancellationToken = default)
    {
        var planId = PlanId(entry);
        var plan = await reader.GetAsync(subscription, $"{planId}?{Web}", cancellationToken).ConfigureAwait(false);
        var workers = (int)(plan.Number("sku", "capacity") ?? plan.Number("properties", "numberOfWorkers") ?? 1);
        var onPlan = (await reader.ListAsync(subscription, $"{planId}/sites?{Web}", cancellationToken).ConfigureAwait(false))
            .Select(a => a.Text("name"))
            .ToList();
        var sites = new List<SiteReading>();
        foreach (var site in entry.Sites)
        {
            var id = SiteId(entry, site.Name);
            var s = await reader.GetAsync(subscription, $"{id}?{Web}", cancellationToken).ConfigureAwait(false);
            var slots = await reader.ListAsync(subscription, $"{id}/slots?{Web}", cancellationToken).ConfigureAwait(false);
            sites.Add(new SiteReading(
                site.Name,
                [.. s.Items("properties", "hostNameSslStates").Select(h => (h.Text("name"), h.Text("sslState")))],
                s.Text("properties", "virtualNetworkSubnetId").Length > 0,
                slots.Count));
        }

        var blockers = DownBlockers.Check(entry, workers, onPlan, sites);
        if (blockers.Count > 0)
        {
            return new ScaleResult(false, $"Nothing was changed. {entry.Down.Sku} is blocked: {string.Join("; ", blockers)}.");
        }

        var turnedOff = new List<string>();
        foreach (var site in entry.Sites.Where(s => s.AlwaysOn))
        {
            if (await AlwaysOnAsync(subscription, entry, site.Name, cancellationToken).ConfigureAwait(false))
            {
                await SetAlwaysOnAsync(subscription, entry, site.Name, false, cancellationToken).ConfigureAwait(false);
                turnedOff.Add(site.Name);
            }
        }

        try
        {
            await SetTierAsync(subscription, entry, entry.Down, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (CloudErrors.IsExpected(error))
        {
            // A refused change never leaves Always On off.
            var message = $"The tier change was refused: {Say(error)}";
            foreach (var name in turnedOff)
            {
                try
                {
                    await SetAlwaysOnAsync(subscription, entry, name, true, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception again) when (CloudErrors.IsExpected(again))
                {
                    message += $" Always On could not be put back on '{name}': {Say(again)}";
                }
            }

            return new ScaleResult(false, message);
        }

        return ScaleResult.Done;
    }

    private static bool SupportsAlwaysOn(string tier) =>
        !tier.Equals("Free", StringComparison.OrdinalIgnoreCase) && !tier.Equals("Shared", StringComparison.OrdinalIgnoreCase);

    private static string Say(Exception error) => error is ArmRequestException ? error.Message : CloudErrors.Explain(error);

    private static string PlanId(PlanEntry e) =>
        $"/subscriptions/{e.SubscriptionId}/resourceGroups/{e.ResourceGroup}/providers/Microsoft.Web/serverfarms/{e.Plan}";

    private static string SiteId(PlanEntry e, string site) =>
        $"/subscriptions/{e.SubscriptionId}/resourceGroups/{e.ResourceGroup}/providers/Microsoft.Web/sites/{site}";

    private Task Post(SubscriptionInfo subscription, string path, CancellationToken cancellationToken) =>
        writer.SendAsync(subscription, new ArmWrite(HttpMethod.Post, path), cancellationToken);

    private Task SetTierAsync(SubscriptionInfo subscription, PlanEntry entry, TierEntry tier, CancellationToken cancellationToken)
    {
        var sku = new Dictionary<string, object> { ["name"] = tier.Sku, ["tier"] = tier.Tier };
        if (tier.Instances is { } instances)
        {
            sku["capacity"] = instances;
        }

        return writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Patch, $"{PlanId(entry)}?{Web}", JsonSerializer.Serialize(new { sku })),
            cancellationToken);
    }

    private async Task<bool> AlwaysOnAsync(SubscriptionInfo subscription, PlanEntry entry, string site, CancellationToken cancellationToken)
    {
        var config = await reader.GetAsync(subscription, $"{SiteId(entry, site)}/config/web?{Web}", cancellationToken).ConfigureAwait(false);
        return config.Flag("properties", "alwaysOn") ?? false;
    }

    private Task SetAlwaysOnAsync(SubscriptionInfo subscription, PlanEntry entry, string site, bool on, CancellationToken cancellationToken) =>
        writer.SendAsync(
            subscription,
            new ArmWrite(HttpMethod.Patch, $"{SiteId(entry, site)}/config/web?{Web}", JsonSerializer.Serialize(new { properties = new { alwaysOn = on } })),
            cancellationToken);
}
