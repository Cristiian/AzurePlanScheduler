namespace Scaler.Core.Cloud;

/// <summary>A subscription the Azure CLI is signed in to.</summary>
public sealed record SubscriptionInfo(string Id, string Name, string TenantId, string User, string State)
{
    public bool IsEnabled => string.Equals(State, "Enabled", StringComparison.OrdinalIgnoreCase);

    /// <summary>The command that restores a missing or expired session.</summary>
    public string SignInCommand => $"az login --tenant {TenantId}";
}

public sealed record AppServiceInfo(
    string SubscriptionId,
    string ResourceGroup,
    string Name,
    string PlanName,
    string Tier,
    int AppsOnPlan,
    string State,
    string PlanId = "");

/// <summary>The purchasing model of a database. Only <see cref="Dtu"/> can be scheduled.</summary>
public enum DatabaseModel
{
    Dtu,
    VCore,
    ElasticPool,
    Other,
}

public sealed record SqlDatabaseInfo(
    string SubscriptionId,
    string ResourceGroup,
    string Server,
    string Name,
    DatabaseModel Model,
    string ServiceLevel,
    string Objective,
    int? Dtu,
    long? MaxSizeBytes,
    string Status)
{
    public bool CanBeScheduled => Model == DatabaseModel.Dtu;

    /// <summary>The service level as the Azure portal writes it.</summary>
    public string ServiceLevelName => ServiceLevel switch
    {
        "GeneralPurpose" => "General Purpose",
        "BusinessCritical" => "Business Critical",
        _ => ServiceLevel,
    };

    public string Support => Model switch
    {
        DatabaseModel.Dtu => "Can be scheduled",
        DatabaseModel.VCore => "vCore: not supported",
        DatabaseModel.ElasticPool => "Elastic pool: not supported",
        _ => "Not supported",
    };

    public string MaxSize => MaxSizeBytes is { } bytes ? DatabaseRules.FormatSize(bytes) : "";
}

public enum ServerEngine
{
    PostgreSql,
    MySql,
}

/// <summary>A PostgreSQL or MySQL flexible server.</summary>
public sealed record DatabaseServerInfo(
    string SubscriptionId,
    string ResourceGroup,
    string Name,
    ServerEngine Engine,
    string Tier,
    string State);

public sealed record AutomationAccountInfo(string SubscriptionId, string ResourceGroup, string Name);

/// <summary>
/// What was read from one subscription. <paramref name="Problems"/> names what could not
/// be read, so a missing item is never mistaken for an absent one.
/// </summary>
public sealed record SubscriptionInventory(
    SubscriptionInfo Subscription,
    IReadOnlyList<AppServiceInfo> Apps,
    IReadOnlyList<SqlDatabaseInfo> Databases,
    IReadOnlyList<DatabaseServerInfo> Servers,
    IReadOnlyList<AutomationAccountInfo> AutomationAccounts,
    IReadOnlyList<string> Problems,
    bool SignInNeeded = false)
{
    public static SubscriptionInventory Failed(SubscriptionInfo subscription, string problem, bool signInNeeded = false) =>
        new(subscription, [], [], [], [], [problem], signInNeeded);
}
