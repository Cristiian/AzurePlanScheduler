using System.Globalization;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;

namespace Scaler.Wpf.ViewModels;

public sealed record SectionResult(IReadOnlyList<DetailSection> Sections, IReadOnlyList<string> Problems);

/// <summary>The screen of one resource. It reads when shown.</summary>
public sealed class DetailViewModel(string title, Func<Task<SectionResult>> load) : SectionsPageViewModel(title)
{
    public override Task ShownAsync() => ReloadAsync();

    protected override async Task ReloadAsync()
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        Status = "Reading Azure…";
        EmptyText = "Reading…";
        try
        {
            var result = await load();
            Sections = result.Sections;
            Problems = result.Problems;
            Status = $"Read at {DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)}";
            EmptyText = "Nothing to show.";
        }
        catch (Exception error) when (CloudErrors.IsExpected(error))
        {
            Problems = [$"It could not be read: {CloudErrors.Explain(error)}"];
            Status = "Not read";
            EmptyText = "Nothing was read.";
        }
        finally
        {
            IsLoading = false;
        }
    }
}

public interface IDetailPages
{
    DetailViewModel ForApp(AppServiceInfo app);

    DetailViewModel ForDatabase(SqlDatabaseInfo database);

    DetailViewModel ForServer(DatabaseServerInfo server);
}

/// <summary>Builds the screen of each kind of resource.</summary>
public sealed class DetailPages(
    IResourceDetailsReader reader,
    InventoryStore inventory,
    AutomationStore automation,
    ILogger<DetailPages> log) : IDetailPages
{
    private const int RunsShown = 8;

    public DetailViewModel ForApp(AppServiceInfo app) => new(app.Name, () => AppAsync(app));

    public DetailViewModel ForDatabase(SqlDatabaseInfo database) => new(database.Name, () => DatabaseAsync(database));

    public DetailViewModel ForServer(DatabaseServerInfo server) =>
        new(server.Name, () => Task.FromResult(Server(server)));

    private async Task<SectionResult> AppAsync(AppServiceInfo app)
    {
        var subscription = SubscriptionOf(app.SubscriptionId);

        // The checks compare roles with the Automation identities, so those come first.
        await automation.WhenIdleAsync();
        var details = await Task.Run(() => reader.ReadAppAsync(subscription, app));
        log.LogInformation("Read the details of an app");

        // With only some accounts read, "no identity" and "other principal" would be wrong.
        var accountsKnown = !inventory.IsLoading && !automation.IsLoading && automation.LastRefresh is not null;

        var inTenant = automation.Accounts
            .Where(a => string.Equals(
                a.Reference.Subscription.TenantId, subscription.TenantId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var forPlan = Able(inTenant, details.PlanRoles, details.PlanId, RoleRules.WebPlanContributor);
        var forSite = Able(inTenant, details.SiteRoles, details.SiteId, RoleRules.WebsiteContributor);

        var sections = new List<DetailSection>
        {
            new("Current state",
                [
                    new("Plan", app.PlanName),
                    new("Tier", app.Tier),
                    new("Instances", Format.Whole(details.Instances)),
                    new("Apps on the plan", Format.Whole(app.AppsOnPlan)),
                    new("State", Format.Text(app.State)),
                    new("Resource group", app.ResourceGroup),
                    new("Subscription", Label(subscription)),
                ],
                []),
            new("Settings",
                [
                    new("Always On", Format.OnOff(details.AlwaysOn)),
                    new("HTTPS only", Format.OnOff(details.HttpsOnly)),
                    new("Minimum TLS version", Format.Text(details.MinimumTls)),
                    new("HTTP/2", Format.OnOff(details.Http2)),
                    new("Session affinity", Format.OnOff(details.SessionAffinity)),
                    new("Health check path", Format.Text(details.HealthCheckPath)),
                    new("FTP access", Format.Ftp(details.FtpAccess)),
                ],
                [],
                "Changing settings arrives in a later phase."),
            new("Access",
                [],
                accountsKnown
                    ?
                    [
                        Access("An Automation identity can change the plan", inTenant, forPlan, details.PlanRoles),
                        Access("An Automation identity can change the app", inTenant, forSite, details.SiteRoles),
                        Others(details, inTenant),
                    ]
                    : [new("Access of the Automation identities",
                        "The accounts are still being read. Refresh in a moment.", CheckState.Info)],
                "Only Owner, Contributor and the plan or app contributor roles are recognized."),
            new("Before moving to Free F1",
                [],
                [.. FreeTierRules.Check(details, app.AppsOnPlan).Select(c => new Check(
                    c.Name,
                    c.Blocks switch { true => "May block F1", false => "OK", null => Format.Unknown },
                    c.Blocks switch { false => CheckState.Ok, true => CheckState.Attention, null => CheckState.Info }))],
                "These conditions still have to be confirmed against Azure."),
        };

        sections.AddRange(forPlan.Union(forSite).Select(Runs));
        return new SectionResult(sections, [.. details.Problems, .. inTenant.SelectMany(a => a.Problems)]);
    }

    private static List<AutomationDetails> Able(
        IEnumerable<AutomationDetails> accounts,
        IReadOnlyList<RoleAssignmentInfo>? roles,
        string resourceId,
        string resourceRole) =>
        [.. accounts.Where(a => roles is not null
                                && a.PrincipalId is { } principal
                                && RoleRules.CanChange(roles, principal, resourceId, resourceRole))];

    private static Check Access(
        string title,
        IReadOnlyCollection<AutomationDetails> accounts,
        IReadOnlyCollection<AutomationDetails> able,
        IReadOnlyList<RoleAssignmentInfo>? roles)
    {
        if (able.Count > 0)
        {
            return new Check(title, string.Join(", ", able.Select(a => a.Reference.Account.Name)), CheckState.Ok);
        }

        if (roles is null || accounts.Any(a => a.PrincipalId is null && a.Problems.Count > 0))
        {
            return new Check(title, Format.Unknown, CheckState.Info);
        }

        return new Check(
            title,
            accounts.Count == 0 ? "No Automation account in this tenant" : "None",
            CheckState.Attention);
    }

    private static Check Others(AppDetails details, IEnumerable<AutomationDetails> accounts)
    {
        const string Title = "Other service principals with a role on the app or plan";
        if (details.SiteRoles is null || details.PlanRoles is null)
        {
            return new Check(Title, Format.Unknown, CheckState.Info);
        }

        var known = accounts.Select(a => a.PrincipalId).OfType<string>().ToList();
        var others = RoleRules.OtherServicePrincipals(details.SiteRoles, details.SiteId, known)
            .Union(RoleRules.OtherServicePrincipals(details.PlanRoles, details.PlanId, known),
                StringComparer.OrdinalIgnoreCase)
            .ToList();

        return others.Count == 0
            ? new Check(Title, "None", CheckState.Ok)
            : new Check(Title, $"Review: {string.Join(", ", others)}", CheckState.Attention);
    }

    private static DetailSection Runs(AutomationDetails account)
    {
        var groups = ScheduleGroup.From(account.Schedules);
        var nextUp = Soonest(groups.Select(g => g.Up));
        var nextDown = Soonest(groups.Select(g => g.Down));

        return new DetailSection(
            $"Recent runs of {account.Reference.Account.Name}",
            [new("Next scale up", Format.Time(nextUp)), new("Next scale down", Format.Time(nextDown))],
            [.. account.Jobs.Take(RunsShown).Select(job => new Check(
                $"{Format.Time((job.Start ?? job.Created).ToLocalTime())} · {Action(job)}",
                job.Status,
                job.Status switch
                {
                    "Completed" => CheckState.Ok,
                    "Failed" or "Suspended" or "Stopped" => CheckState.Attention,
                    _ => CheckState.Info,
                }))],
            "Run times are this PC's time; next runs use the schedule's time zone. These are the "
            + "account's runs: its runbook decides which apps they change.");
    }

    private static DateTimeOffset? Soonest(IEnumerable<ScheduleInfo?> schedules) =>
        schedules.OfType<ScheduleInfo>()
            .Where(s => s.Enabled && s.NextRun is not null)
            .Select(s => s.NextRun)
            .Min();

    private static string Action(JobInfo job) =>
        job.Parameters.GetValueOrDefault("Direction") switch
        {
            "Up" => "Scale up",
            "Down" => "Scale down",
            _ => job.Runbook,
        };

    private async Task<SectionResult> DatabaseAsync(SqlDatabaseInfo database)
    {
        var subscription = SubscriptionOf(database.SubscriptionId);
        var details = await Task.Run(() => reader.ReadDatabaseAsync(subscription, database));

        return new SectionResult(
            [
                new("Current settings",
                    [
                        new("Service level", database.ServiceLevelName),
                        new("Objective", Format.Text(database.Objective)),
                        new("DTU", database.Dtu is null ? "Not a DTU database" : Format.Whole(database.Dtu)),
                        new("Max data size", Format.Text(database.MaxSize)),
                        new("Status", Format.Text(database.Status)),
                        new("Server", database.Server),
                        new("Resource group", database.ResourceGroup),
                        new("Subscription", Label(subscription)),
                    ],
                    []),
                new("Backups",
                    [
                        new("Short-term retention", details.RetentionDays is { } days
                            ? Format.Count(days, "day") : Format.Unknown),
                        new("Differential backup", details.DifferentialBackupHours is { } hours
                            ? $"Every {Format.Count(hours, "hour")}" : Format.Unknown),
                        new("Storage redundancy", Format.Text(details.BackupRedundancy)),
                        new("Zone redundant", Format.YesNo(details.ZoneRedundant)),
                    ],
                    []),
                new("Scheduling",
                    [],
                    [new("Scheduled service level changes", database.Support,
                        database.CanBeScheduled ? CheckState.Ok : CheckState.Info)],
                    "Only single databases in the DTU model can be scheduled. The settings for it arrive "
                    + "in a later phase."),
            ],
            details.Problems);
    }

    private SectionResult Server(DatabaseServerInfo server)
    {
        var postgres = server.Engine == ServerEngine.PostgreSql;
        return new SectionResult(
            [
                new("Current state",
                    [
                        new("Engine", postgres ? "PostgreSQL flexible server" : "MySQL flexible server"),
                        new("State", Format.Text(server.State)),
                        new("Size", Format.Text(server.Tier)),
                        new("Resource group", server.ResourceGroup),
                        new("Subscription", Label(SubscriptionOf(server.SubscriptionId))),
                    ],
                    []),
                new("Scheduled stop and start",
                    [new("Azure starts a stopped server after", postgres ? "7 days" : "30 days")],
                    [],
                    "A stopped server is offline. Stopping and starting on a schedule arrives in a later phase."),
            ],
            []);
    }

    private SubscriptionInfo SubscriptionOf(string id) =>
        inventory.Subscriptions.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? new SubscriptionInfo(id, id, "", "", "");

    private static string Label(SubscriptionInfo subscription) =>
        subscription.User.Length == 0 ? subscription.Name : $"{subscription.Name} ({subscription.User})";
}
