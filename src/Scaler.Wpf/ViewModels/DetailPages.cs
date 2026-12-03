using System.Globalization;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

public sealed record SectionResult(
    IReadOnlyList<DetailSection> Sections,
    IReadOnlyList<string> Problems,
    IReadOnlyList<PageAction>? Actions = null,
    System.Windows.Input.ICommand? EditSettings = null);

/// <summary>The screen of one resource. It reads when shown.</summary>
public sealed class DetailViewModel : SectionsPageViewModel
{
    private readonly Func<Task<SectionResult>> load;

    public DetailViewModel(string title, Func<Task<SectionResult>> load, IConfirmService? confirm = null)
        : base(title)
    {
        this.load = load;
        Asks = confirm;
    }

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
            Actions = result.Actions ?? [];
            ToolbarText = result.EditSettings is null ? "" : "Edit settings";
            ToolbarCommand = result.EditSettings;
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
    IDirectoryReader directory,
    InventoryStore inventory,
    AutomationStore automation,
    TimeProvider clock,
    ILogger<DetailPages> log,
    IAppOperator? operations = null,
    IConfirmService? confirm = null,
    ISettingsEditor? settingsEditor = null,
    INavigator? navigator = null,
    IPlanEntryEditor? entries = null) : IDetailPages
{
    private const int RunsShown = 8;

    private static readonly TimeSpan EndsSoon = TimeSpan.FromDays(30);

    public DetailViewModel ForApp(AppServiceInfo app) => new(app.Name, () => AppAsync(app), confirm);

    public DetailViewModel ForDatabase(SqlDatabaseInfo database) => new(database.Name, () => DatabaseAsync(database));

    public DetailViewModel ForServer(DatabaseServerInfo server) =>
        new(server.Name, () => Task.FromResult(Server(server)));

    // Editing needs every value as it is now: a guess could write something nobody chose.
    private static EditableSettings? Editable(AppServiceInfo app, AppDetails d)
    {
        var tier = app.Tier.Split(' ', 2);
        return tier.Length == 2 && d is
        {
            Instances: { } instances, AlwaysOn: { } alwaysOn, HttpsOnly: { } https, MinimumTls: { } tls,
            Http2: { } http2, SessionAffinity: { } affinity, HealthCheckPath: { } health, FtpAccess: { } ftp,
        }
            ? new EditableSettings(tier[0], tier[1], instances, alwaysOn, https, tls, http2, affinity, health, ftp)
            : null;
    }

    private static string ScheduleText(IReadOnlyList<PlanListing> listings)
    {
        if (listings.Count != 1)
        {
            return listings.Count == 0 ? "None" : $"Listed by {PlanListings.Names(listings)}";
        }

        var (account, plan) = listings[0];
        var name = account.Reference.Account.Name;
        if (plan.Version != 2)
        {
            return $"Runbook version 1 ({name})";
        }

        var state = ScheduleStates.Of(account, plan.Schedule) switch
        {
            ScheduleState.On => "on",
            ScheduleState.Off => "off",
            ScheduleState.Incomplete => "incomplete",
            _ => "not created",
        };
        return $"{plan.Schedule}: {state} ({name})";
    }

    private async Task<SectionResult> AppAsync(AppServiceInfo opened)
    {
        // After an action the state and tier come from the newest reading, not from when it was opened.
        var app = inventory.Inventories
            .SelectMany(i => i.Apps)
            .FirstOrDefault(a => a.SubscriptionId == opened.SubscriptionId
                && a.ResourceGroup.Equals(opened.ResourceGroup, StringComparison.OrdinalIgnoreCase)
                && a.Name.Equals(opened.Name, StringComparison.OrdinalIgnoreCase)) ?? opened;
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

        // Who else holds a role here, and when what they sign in with ends.
        var others = accountsKnown ? Others(details, inTenant) : null;
        var principals = others is null
            ? []
            : await Task.Run(() => Task.WhenAll(others.Select(id => directory.ReadPrincipalAsync(subscription, id))));

        var listings = PlanListings.Of(automation.Accounts, AppServices.PlanKey(app));
        var only = listings.Count == 1 ? listings[0] : null;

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
                    new("Schedule", ScheduleText(listings)),
                ],
                [],
                listings.Count switch
                {
                    0 => "Scale up and scale down buttons appear once the app is on a schedule: Set up on the Resources screen.",
                    > 1 => "More than one account lists this plan, so it cannot be scaled from here. Remove it from all but one on the Resources screen.",
                    _ => null,
                }),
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
                Editable(app, details) is null ? "Edit settings appears when every setting could be read." : null),
            new("Access",
                [],
                accountsKnown
                    ?
                    [
                        Access("An Automation identity can change the plan", inTenant, forPlan, details.PlanRoles),
                        Access("An Automation identity can change the app", inTenant, forSite, details.SiteRoles),
                        OthersCheck(others, principals),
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

        if (principals.Length > 0)
        {
            sections.Insert(
                sections.FindIndex(s => s.Title == "Access") + 1,
                new DetailSection(
                    "Secrets of other service principals",
                    [],
                    [.. principals.SelectMany(SecretChecks)],
                    "Read with your Azure CLI session. Only names and end dates are read, never a value."));
        }

        sections.AddRange(forPlan.Union(forSite).Select(Runs));
        // Without the means to change an app, its screen only reads.
        var actions = operations is null ? [] : AppActions.For(
            app,
            details.SiteId,
            subscription,
            only?.Plan,
            operations,
            () => inventory.RefreshAsync(),
            details.Instances,
            details.AlwaysOn);
        System.Windows.Input.ICommand? edit = null;
        if (settingsEditor is not null && navigator is not null && Editable(app, details) is { } current)
        {
            var context = entries is not null && only is { Plan.Entry: { } entry }
                ? new ScheduleContext(only.Account, entry, ScheduleStates.Of(only.Account, entry.Schedule) == ScheduleState.On, entries)
                : null;
            edit = new CommunityToolkit.Mvvm.Input.RelayCommand(() => navigator.Open(new SettingsEditViewModel(
                app, subscription, details.PlanId, details.SiteId, current, only?.Plan.Entry?.Schedule,
                settingsEditor, navigator, () => inventory.RefreshAsync(), log, context)));
        }

        return new SectionResult(sections, [.. details.Problems, .. inTenant.SelectMany(a => a.Problems)], actions, edit);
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

    // Null when the roles could not be read.
    private static List<string>? Others(AppDetails details, IEnumerable<AutomationDetails> accounts)
    {
        if (details.SiteRoles is null || details.PlanRoles is null)
        {
            return null;
        }

        var known = accounts.Select(a => a.PrincipalId).OfType<string>().ToList();
        return RoleRules.OtherServicePrincipals(details.SiteRoles, details.SiteId, known)
            .Union(RoleRules.OtherServicePrincipals(details.PlanRoles, details.PlanId, known),
                StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Check OthersCheck(IReadOnlyCollection<string>? others, IEnumerable<PrincipalInfo> principals)
    {
        const string Title = "Other service principals with a role on the app or plan";
        return others switch
        {
            null => new Check(Title, Format.Unknown, CheckState.Info),
            { Count: 0 } => new Check(Title, "None", CheckState.Ok),
            _ => new Check(
                Title,
                $"Review: {string.Join(", ", principals.Select(p => p.Name is { Length: > 0 } name ? name : p.Id))}",
                CheckState.Attention),
        };
    }

    private IEnumerable<Check> SecretChecks(PrincipalInfo principal)
    {
        var name = principal.Name is { Length: > 0 } known ? known : principal.Id;
        if (principal.ManagedIdentity)
        {
            yield return new Check(name, "Managed identity: Azure handles its credentials", CheckState.Ok);
            yield break;
        }

        var now = clock.GetUtcNow();
        foreach (var credential in principal.Credentials)
        {
            var title = credential.Name.Length > 0
                ? $"{name} · {credential.Kind.ToLowerInvariant()} \"{credential.Name}\""
                : $"{name} · {credential.Kind.ToLowerInvariant()}";
            yield return credential.Ends switch
            {
                null => new Check(title, "No end date", CheckState.Info),
                { } ends when ends <= now => new Check(title, $"Ended {Format.Date(ends)}", CheckState.Attention),
                { } ends => new Check(
                    title,
                    $"Ends {Format.Date(ends)}",
                    ends - now <= EndsSoon ? CheckState.Attention : CheckState.Info),
            };
        }

        if (principal.Problem is { } problem)
        {
            yield return new Check(name, problem, CheckState.Info);
        }
        else if (principal.Credentials.Count == 0)
        {
            yield return new Check(name, "No secrets or certificates", CheckState.Ok);
        }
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
