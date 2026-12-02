using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Scaler.Core.Cloud;

/// <summary>An App Service and its plan. A null value could not be read.</summary>
public sealed record AppDetails(
    string SiteId,
    string PlanId,
    bool? AlwaysOn,
    bool? HttpsOnly,
    string? MinimumTls,
    bool? Http2,
    bool? SessionAffinity,
    string? HealthCheckPath,
    string? FtpAccess,
    int? Instances,
    IReadOnlyList<string>? CustomHostNames,
    int? Slots,
    bool? VirtualNetwork,
    IReadOnlyList<RoleAssignmentInfo>? SiteRoles,
    IReadOnlyList<RoleAssignmentInfo>? PlanRoles,
    IReadOnlyList<string> Problems)
{
    /// <summary>The plan's region as Azure names it in a request ("eastus"), or null when not read.</summary>
    public string? PlanLocation { get; init; }
}

public sealed record DatabaseDetails(
    bool? ZoneRedundant,
    string? BackupRedundancy,
    int? RetentionDays,
    int? DifferentialBackupHours,
    IReadOnlyList<string> Problems);

public interface IResourceDetailsReader
{
    Task<AppDetails> ReadAppAsync(
        SubscriptionInfo subscription,
        AppServiceInfo app,
        CancellationToken cancellationToken = default);

    Task<DatabaseDetails> ReadDatabaseAsync(
        SubscriptionInfo subscription,
        SqlDatabaseInfo database,
        CancellationToken cancellationToken = default);
}

public sealed class ResourceDetailsReader(IArmRest arm, ILogger<ResourceDetailsReader> log) : IResourceDetailsReader
{
    private const string Web = "api-version=2023-12-01";
    private const string Sql = "api-version=2021-11-01";
    private const string Roles = "providers/Microsoft.Authorization/roleAssignments?api-version=2022-04-01";

    public async Task<AppDetails> ReadAppAsync(
        SubscriptionInfo subscription,
        AppServiceInfo app,
        CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        var siteId = $"/subscriptions/{app.SubscriptionId}/resourceGroups/{app.ResourceGroup}"
                     + $"/providers/Microsoft.Web/sites/{app.Name}";

        Task<JsonElement?> Get(string what, string path) => TryAsync<JsonElement?>(
            problems, what, async () => await arm.GetAsync(subscription, path, cancellationToken).ConfigureAwait(false));

        Task<IReadOnlyList<JsonElement>?> List(string what, string path) => TryAsync<IReadOnlyList<JsonElement>?>(
            problems, what, async () => await arm.ListAsync(subscription, path, cancellationToken).ConfigureAwait(false));

        var site = Get("The app", $"{siteId}?{Web}");
        var config = Get("The app configuration", $"{siteId}/config/web?{Web}");
        var plan = Get("The plan", $"{app.PlanId}?{Web}");
        var slots = List("Deployment slots", $"{siteId}/slots?{Web}");
        var siteRoles = List("Role assignments of the app", $"{siteId}/{Roles}");
        var planRoles = List("Role assignments of the plan", $"{app.PlanId}/{Roles}");
        await Task.WhenAll(site, config, plan, slots, siteRoles, planRoles).ConfigureAwait(false);

        var s = await site;
        var c = await config;
        var p = await plan;

        return new AppDetails(
            siteId,
            app.PlanId,
            c?.Flag("properties", "alwaysOn"),
            s?.Flag("properties", "httpsOnly"),
            c?.Text("properties", "minTlsVersion"),
            c?.Flag("properties", "http20Enabled"),
            s?.Flag("properties", "clientAffinityEnabled"),
            c?.Text("properties", "healthCheckPath"),
            c?.Text("properties", "ftpsState"),
            (int?)p?.Number("sku", "capacity"),
            s is { } found ? CustomHostNames(found) : null,
            (await slots)?.Count,
            s is { } present ? present.Text("properties", "virtualNetworkSubnetId").Length > 0 : null,
            (await siteRoles)?.Select(Assignment).ToList(),
            (await planRoles)?.Select(Assignment).ToList(),
            [.. problems.Order()])
        {
            PlanLocation = p?.Text("location") is { Length: > 0 } place
                ? place.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant()
                : null,
        };
    }

    public async Task<DatabaseDetails> ReadDatabaseAsync(
        SubscriptionInfo subscription,
        SqlDatabaseInfo database,
        CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        var id = $"/subscriptions/{database.SubscriptionId}/resourceGroups/{database.ResourceGroup}"
                 + $"/providers/Microsoft.Sql/servers/{database.Server}/databases/{Uri.EscapeDataString(database.Name)}";

        var main = TryAsync<JsonElement?>(problems, "The database", async () =>
            await arm.GetAsync(subscription, $"{id}?{Sql}", cancellationToken).ConfigureAwait(false));
        var backups = TryAsync<JsonElement?>(problems, "The backup retention", async () =>
            await arm.GetAsync(subscription, $"{id}/backupShortTermRetentionPolicies/default?{Sql}", cancellationToken)
                .ConfigureAwait(false));
        await Task.WhenAll(main, backups).ConfigureAwait(false);

        var d = await main;
        var b = await backups;
        return new DatabaseDetails(
            d?.Flag("properties", "zoneRedundant"),
            d?.Text("properties", "currentBackupStorageRedundancy"),
            (int?)b?.Number("properties", "retentionDays"),
            (int?)b?.Number("properties", "diffBackupIntervalInHours"),
            [.. problems.Order()]);
    }

    // Every app has names under azurewebsites.net; anything else was added by someone.
    private static List<string> CustomHostNames(JsonElement site) =>
        [.. site.Items("properties", "hostNames")
            .Select(h => h.ToString())
            .Where(h => !h.EndsWith(".azurewebsites.net", StringComparison.OrdinalIgnoreCase))];

    private static RoleAssignmentInfo Assignment(JsonElement item) => new(
        item.Text("properties", "principalId"),
        item.Text("properties", "principalType"),
        item.Text("properties", "roleDefinitionId"),
        item.Text("properties", "scope"),
        item.Text("id"));

    private async Task<T?> TryAsync<T>(List<string> problems, string what, Func<Task<T>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception error) when (CloudErrors.IsExpected(error))
        {
            log.LogWarning(error, "Could not read {What}", what);
            lock (problems)
            {
                problems.Add($"{what} could not be read: {CloudErrors.Explain(error)}");
            }

            return default;
        }
    }
}
