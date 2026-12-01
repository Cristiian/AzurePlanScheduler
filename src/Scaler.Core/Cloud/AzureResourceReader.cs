using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.ResourceManager;
using Azure.ResourceManager.AppService;
using Azure.ResourceManager.Automation;
using Azure.ResourceManager.MySql.FlexibleServers;
using Azure.ResourceManager.PostgreSql.FlexibleServers;
using Azure.ResourceManager.Resources;
using Azure.ResourceManager.Sql;
using Microsoft.Extensions.Logging;

namespace Scaler.Core.Cloud;

public interface IResourceReader
{
    Task<SubscriptionInventory> ReadAsync(SubscriptionInfo subscription, CancellationToken cancellationToken = default);
}

/// <summary>Lists the resources of a subscription with the Azure CLI session. Only GET requests.</summary>
public sealed class AzureResourceReader(ILogger<AzureResourceReader> log) : IResourceReader
{
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(60);

    public async Task<SubscriptionInventory> ReadAsync(
        SubscriptionInfo subscription,
        CancellationToken cancellationToken = default)
    {
        // Naming the subscription selects the right account when the CLI holds several.
        var credential = new AzureCliCredential(new AzureCliCredentialOptions
        {
            Subscription = subscription.Id,
            ProcessTimeout = CliTimeout,
        });

        try
        {
            // Fail once, clearly, instead of once per resource type.
            await credential.GetTokenAsync(
                new TokenRequestContext(["https://management.azure.com/.default"]),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is CredentialUnavailableException or AuthenticationFailedException)
        {
            log.LogWarning(error, "No session for subscription {Subscription}", subscription.Id);
            return SubscriptionInventory.Failed(subscription, "Sign-in needed.", signInNeeded: true);
        }

        var client = new ArmClient(credential, subscription.Id);
        var scope = client.GetSubscriptionResource(SubscriptionResource.CreateResourceIdentifier(subscription.Id));
        var problems = new List<string>();

        var apps = TryRead("App Services", () => ReadAppsAsync(scope, subscription.Id, cancellationToken));
        var databases = TryRead("SQL databases", () => ReadDatabasesAsync(scope, subscription.Id, cancellationToken));
        var postgres = TryRead("PostgreSQL servers", () => ReadPostgreSqlAsync(scope, subscription.Id, cancellationToken));
        var mySql = TryRead("MySQL servers", () => ReadMySqlAsync(scope, subscription.Id, cancellationToken));
        var automation = TryRead("Automation accounts", () => ReadAutomationAsync(scope, subscription.Id, cancellationToken));
        await Task.WhenAll(apps, databases, postgres, mySql, automation).ConfigureAwait(false);

        return new SubscriptionInventory(
            subscription,
            await apps,
            await databases,
            [.. await postgres, .. await mySql],
            await automation,
            [.. problems.Order()]);

        async Task<IReadOnlyList<T>> TryRead<T>(string what, Func<Task<List<T>>> read)
        {
            try
            {
                return await read().ConfigureAwait(false);
            }
            catch (Exception error) when (error is RequestFailedException or AuthenticationFailedException or AggregateException)
            {
                log.LogWarning(error, "Could not list {What} in {Subscription}", what, subscription.Id);
                lock (problems)
                {
                    problems.Add($"{what} could not be listed: {Explain(error)}");
                }

                return [];
            }
        }
    }

    internal static string Explain(Exception error) => error switch
    {
        RequestFailedException { Status: 403 } => "no permission.",
        RequestFailedException { Status: > 0 } failed => $"Azure answered {failed.Status} {failed.ErrorCode}.",
        _ => "the request failed. The log has the details.",
    };

    private static async Task<List<AppServiceInfo>> ReadAppsAsync(
        SubscriptionResource scope,
        string subscriptionId,
        CancellationToken cancellationToken)
    {
        var plans = new Dictionary<string, AppServicePlanData>(StringComparer.OrdinalIgnoreCase);
        await foreach (var plan in scope.GetAppServicePlansAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            plans[plan.Id.ToString()] = plan.Data;
        }

        var apps = new List<(AppServiceInfo App, string PlanId)>();
        await foreach (var site in scope.GetWebSitesAsync(cancellationToken).ConfigureAwait(false))
        {
            var planId = site.Data.AppServicePlanId;
            var plan = planId is null ? null : plans.GetValueOrDefault(planId.ToString());
            var tier = plan?.Sku is { } sku ? $"{sku.Name} {sku.Tier}" : "Unknown";
            var app = new AppServiceInfo(
                subscriptionId,
                site.Id.ResourceGroupName ?? "",
                site.Data.Name,
                planId?.Name ?? "",
                tier,
                AppsOnPlan: 0,
                site.Data.State ?? "");
            apps.Add((app, planId?.ToString() ?? ""));
        }

        return AppServices.CountPerPlan(apps);
    }

    private static async Task<List<SqlDatabaseInfo>> ReadDatabasesAsync(
        SubscriptionResource scope,
        string subscriptionId,
        CancellationToken cancellationToken)
    {
        var databases = new List<SqlDatabaseInfo>();
        await foreach (var server in scope.GetSqlServersAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            await foreach (var database in server.GetSqlDatabases()
                               .GetAllAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                var data = database.Data;

                // Every server has a system database that cannot be changed.
                if (string.Equals(data.Name, "master", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var sku = data.CurrentSku ?? data.Sku;
                var model = DatabaseRules.ModelOf(sku?.Tier, data.ElasticPoolId is not null);
                databases.Add(new SqlDatabaseInfo(
                    subscriptionId,
                    server.Id.ResourceGroupName ?? "",
                    server.Data.Name,
                    data.Name,
                    model,
                    sku?.Tier ?? "Unknown",
                    data.CurrentServiceObjectiveName ?? sku?.Name ?? "",
                    model == DatabaseModel.Dtu ? sku?.Capacity : null,
                    data.MaxSizeBytes,
                    data.Status?.ToString() ?? ""));
            }
        }

        return databases;
    }

    private static async Task<List<DatabaseServerInfo>> ReadPostgreSqlAsync(
        SubscriptionResource scope,
        string subscriptionId,
        CancellationToken cancellationToken)
    {
        var servers = new List<DatabaseServerInfo>();
        await foreach (var server in scope.GetPostgreSqlFlexibleServersAsync(cancellationToken).ConfigureAwait(false))
        {
            servers.Add(new DatabaseServerInfo(
                subscriptionId,
                server.Id.ResourceGroupName ?? "",
                server.Data.Name,
                ServerEngine.PostgreSql,
                server.Data.Sku?.Name ?? "",
                server.Data.State?.ToString() ?? ""));
        }

        return servers;
    }

    private static async Task<List<DatabaseServerInfo>> ReadMySqlAsync(
        SubscriptionResource scope,
        string subscriptionId,
        CancellationToken cancellationToken)
    {
        var servers = new List<DatabaseServerInfo>();
        await foreach (var server in scope.GetMySqlFlexibleServersAsync(cancellationToken).ConfigureAwait(false))
        {
            servers.Add(new DatabaseServerInfo(
                subscriptionId,
                server.Id.ResourceGroupName ?? "",
                server.Data.Name,
                ServerEngine.MySql,
                server.Data.Sku?.Name ?? "",
                server.Data.State?.ToString() ?? ""));
        }

        return servers;
    }

    private static async Task<List<AutomationAccountInfo>> ReadAutomationAsync(
        SubscriptionResource scope,
        string subscriptionId,
        CancellationToken cancellationToken)
    {
        var accounts = new List<AutomationAccountInfo>();
        await foreach (var account in scope.GetAutomationAccountsAsync(cancellationToken).ConfigureAwait(false))
        {
            accounts.Add(new AutomationAccountInfo(
                subscriptionId,
                account.Id.ResourceGroupName ?? "",
                account.Data.Name));
        }

        return accounts;
    }
}
