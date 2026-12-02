using System.Text.Json;
using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

/// <param name="Name">What a request carries, such as "eastus".</param>
/// <param name="DisplayName">What the portal shows, such as "East US".</param>
public sealed record Region(string Name, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>Where a new Automation account can go in one subscription.</summary>
public sealed record Places(IReadOnlyList<string> ResourceGroups, IReadOnlyList<Region> Regions);

public interface IPlaceReader
{
    Task<Places> ReadAsync(SubscriptionInfo subscription, CancellationToken cancellationToken = default);
}

/// <summary>Reads the resource groups of a subscription and the regions that offer Automation accounts.</summary>
public sealed class PlaceReader(IArmRest arm) : IPlaceReader
{
    public async Task<Places> ReadAsync(SubscriptionInfo subscription, CancellationToken cancellationToken = default)
    {
        var root = $"/subscriptions/{subscription.Id}";
        var groups = arm.ListAsync(subscription, $"{root}/resourcegroups?api-version=2021-04-01", cancellationToken);
        var provider = arm.GetAsync(subscription, $"{root}/providers/Microsoft.Automation?api-version=2021-04-01", cancellationToken);
        var locations = arm.ListAsync(subscription, $"{root}/locations?api-version=2022-12-01", cancellationToken);
        await Task.WhenAll(groups, provider, locations).ConfigureAwait(false);

        return new Places(
            [.. (await groups).Select(g => g.Text("name")).Where(n => n.Length > 0).Order(StringComparer.OrdinalIgnoreCase)],
            Regions(await provider, await locations));
    }

    /// <summary>
    /// The provider names its regions as the portal shows them; the subscription's own list
    /// says what each is called in a request.
    /// </summary>
    public static IReadOnlyList<Region> Regions(JsonElement provider, IEnumerable<JsonElement> locations)
    {
        var offered = provider.Items("resourceTypes")
            .Where(t => t.Text("resourceType").Equals("automationAccounts", StringComparison.OrdinalIgnoreCase))
            .SelectMany(t => t.Items("locations"))
            .Select(l => l.GetString() ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return [.. locations
            .Select(l => new Region(l.Text("name"), l.Text("displayName")))
            .Where(r => r.Name.Length > 0 && offered.Contains(r.DisplayName))
            .DistinctBy(r => r.Name)
            .OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)];
    }
}
