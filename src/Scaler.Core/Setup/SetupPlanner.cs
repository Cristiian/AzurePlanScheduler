using Scaler.Core.Cloud;

namespace Scaler.Core.Setup;

public sealed record AutomationTarget(string SubscriptionId, string ResourceGroup, string Name, string Location);

/// <param name="IsNew">False when the schedule already exists: its days and times are left as they are.</param>
public sealed record ScheduleRequest(
    string Name,
    bool IsNew,
    IReadOnlyList<DayOfWeek> Days,
    TimeOnly UpTime,
    TimeOnly DownTime,
    string TimeZone);

/// <summary>What the person chose in the setup steps.</summary>
/// <param name="SitesOnPlan">Every app that Azure reports on the plan.</param>
/// <param name="Sites">The apps to schedule; must include every app on the plan.</param>
public sealed record SetupRequest(
    string SubscriptionId,
    string ResourceGroup,
    string Plan,
    IReadOnlyList<string> SitesOnPlan,
    IReadOnlyList<SiteEntry> Sites,
    AutomationTarget Automation,
    ScheduleRequest Schedule,
    TierEntry Up,
    TierEntry Down,
    string OtherTier = "Skip",
    bool MovesSchedule = false)
{
    public string PlanId =>
        $"/subscriptions/{SubscriptionId}/resourceGroups/{ResourceGroup}/providers/Microsoft.Web/serverfarms/{Plan}";

    public string SiteId(string site) =>
        $"/subscriptions/{SubscriptionId}/resourceGroups/{ResourceGroup}/providers/Microsoft.Web/sites/{site}";
}

/// <summary>What is already in Azure, read before the plan is made.</summary>
/// <param name="Assignments">Role assignments of the Automation identity; empty when there is none.</param>
/// <param name="Denied">What the signed-in person is not allowed to do that the setup needs, in words.</param>
public sealed record SetupState(
    bool ProviderRegistered,
    bool AccountExists,
    string? PrincipalId,
    IReadOnlyList<RoleAssignmentInfo> Assignments,
    string? ScalerAppsText,
    bool StateVariableExists,
    bool RuntimeEnvironmentExists,
    bool RunbookExists,
    IReadOnlyList<ScheduleInfo> Schedules,
    IReadOnlyList<ScheduleLink> Links,
    IReadOnlyList<string>? Denied = null);

public enum ChangeKind
{
    RegisterProvider,
    AutomationAccount,
    Role,
    AppsVariable,
    StateVariable,
    RuntimeEnvironment,
    Runbook,
    Schedule,
    ScheduleLink,

    /// <summary>The schedule a plan leaves is switched off when no other plan is on it.</summary>
    ScheduleOff,
}

public enum ChangeState
{
    /// <summary>Nothing exists yet.</summary>
    Create,

    /// <summary>Exists and is written again with new content.</summary>
    Update,

    /// <summary>Exists and stays as it is.</summary>
    Exists,

    /// <summary>Created only after the test jobs pass.</summary>
    Pending,
}

/// <param name="Reference">What the step acts on: a role's scope, or the name of a schedule.</param>
/// <param name="Detail">A role's definition ID, or the direction ("Up" or "Down") of a schedule.</param>
public sealed record SetupChange(
    ChangeKind Kind,
    string Target,
    ChangeState State,
    string Note = "",
    string Reference = "",
    string Detail = "")
{
    public bool WritesAzure => State is ChangeState.Create or ChangeState.Update or ChangeState.Pending;
}

/// <param name="Blockers">Reasons the setup must not start; empty when it can.</param>
/// <param name="AppsJson">The new value of the <c>ScalerApps</c> variable.</param>
public sealed record SetupPlan(
    SetupRequest Request,
    IReadOnlyList<SetupChange> Changes,
    IReadOnlyList<string> Blockers,
    string AppsJson)
{
    public bool CanApply => Blockers.Count == 0;

    public IEnumerable<SetupChange> Now => Changes.Where(c => c.State != ChangeState.Pending);

    public IEnumerable<SetupChange> Later => Changes.Where(c => c.State == ChangeState.Pending);
}

/// <summary>
/// Works out, without writing anything, what the setup would change. The same plan is
/// shown for review and then applied, so the review is what happens.
/// </summary>
public static class SetupPlanner
{
    public const string RunbookName = "Scale-Resources";
    public const string RuntimeEnvironment = "PowerShell-7.6";

    public static SetupPlan Build(SetupRequest request, SetupState state)
    {
        var blockers = new List<string>();
        var changes = new List<SetupChange>();

        Validate(request, blockers);
        blockers.AddRange(state.Denied ?? []);

        var apps = ScalerAppsFile.Parse(state.ScalerAppsText);
        var entry = new PlanEntry(
            request.Schedule.Name,
            request.OtherTier,
            request.SubscriptionId,
            request.ResourceGroup,
            request.Plan,
            request.Sites,
            request.Up,
            request.Down);

        var existing = apps.IsUsable ? apps.Find(request.SubscriptionId, request.ResourceGroup, request.Plan) : null;
        if (!apps.IsUsable)
        {
            blockers.Add(apps.Problem);
        }
        else if (existing is not null && !string.Equals(existing.Schedule, request.Schedule.Name, StringComparison.OrdinalIgnoreCase)
                 && !request.MovesSchedule)
        {
            blockers.Add($"The plan is already on the schedule '{existing.Schedule}'. A plan follows one schedule: move it from there.");
        }

        var moving = existing is not null && request.MovesSchedule
            && !string.Equals(existing.Schedule, request.Schedule.Name, StringComparison.OrdinalIgnoreCase);

        var appsJson = apps.IsUsable ? apps.With(entry).ToJson() : "";

        var account = request.Automation;
        changes.Add(new(
            ChangeKind.RegisterProvider,
            "Microsoft.Automation",
            state.ProviderRegistered ? ChangeState.Exists : ChangeState.Create));
        changes.Add(new(
            ChangeKind.AutomationAccount,
            account.Name,
            state.AccountExists ? ChangeState.Exists : ChangeState.Create,
            state.AccountExists ? "" : $"With a managed identity, in {account.Location}"));

        AddRoles(request, state, changes);

        changes.Add(new(
            ChangeKind.AppsVariable,
            "ScalerApps",
            existing is null && state.ScalerAppsText is null or "" ? ChangeState.Create
            : appsJson == state.ScalerAppsText ? ChangeState.Exists
            : ChangeState.Update,
            moving ? $"This plan moves from the schedule '{existing!.Schedule}' to '{request.Schedule.Name}'"
            : existing is null ? "This plan is added to the list" : "This plan's entry is replaced"));
        changes.Add(new(
            ChangeKind.StateVariable,
            "ScalerState",
            state.StateVariableExists ? ChangeState.Exists : ChangeState.Create,
            state.StateVariableExists ? "Left as it is" : "Where the runbook keeps the settings it saves before each change"));
        changes.Add(new(
            ChangeKind.RuntimeEnvironment,
            RuntimeEnvironment,
            state.RuntimeEnvironmentExists ? ChangeState.Exists : ChangeState.Create,
            "PowerShell 7.6"));
        changes.Add(new(
            ChangeKind.Runbook,
            RunbookName,
            state.RunbookExists ? ChangeState.Update : ChangeState.Create,
            "Published from the one that ships with the app"));

        AddSchedule(request, state, changes, blockers);

        // The runbook fails a job for a schedule with no plan, so one that loses its last plan is switched off.
        if (moving && apps.IsUsable)
        {
            var old = existing!.Schedule;
            var left = apps.Plans.Count(p => p.Key != existing.Key && p.Schedule.Equals(old, StringComparison.OrdinalIgnoreCase));
            var running = state.Schedules.Any(s =>
                s.Enabled && (s.Name.Equals($"{old}-up", StringComparison.OrdinalIgnoreCase) || s.Name.Equals($"{old}-down", StringComparison.OrdinalIgnoreCase)));
            if (left == 0 && running)
            {
                changes.Add(new(
                    ChangeKind.ScheduleOff,
                    $"Switch off the schedule {old}",
                    ChangeState.Update,
                    "No plan is left on it: its runs would fail",
                    old));
            }
        }

        return new SetupPlan(request, changes, blockers, appsJson);
    }

    private static void Validate(SetupRequest request, List<string> blockers)
    {
        var listed = request.Sites.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = request.SitesOnPlan.Where(s => !listed.Contains(s)).ToList();
        if (missing.Count > 0)
        {
            blockers.Add($"Scaling the plan also affects {string.Join(", ", missing)}. Every app on a plan must be in the list.");
        }

        if (request.Sites.Count == 0)
        {
            blockers.Add("No app is selected.");
        }

        if (string.Equals(request.Up.Sku, request.Down.Sku, StringComparison.OrdinalIgnoreCase))
        {
            blockers.Add("The tier during hours and outside hours must differ.");
        }

        if (request.Up.Instances is < 1)
        {
            blockers.Add("The instance count must be 1 or more.");
        }

        if (request.OtherTier is not ("Skip" or "RestoreLater" or "Apply"))
        {
            blockers.Add($"'{request.OtherTier}' is not a way to handle another tier.");
        }

        if (string.IsNullOrWhiteSpace(request.Schedule.Name))
        {
            blockers.Add("The schedule needs a name.");
        }

        if (request.Schedule.IsNew && request.Schedule.Days.Count == 0)
        {
            blockers.Add("The schedule needs at least one day.");
        }

        if (request.Schedule.IsNew && request.Schedule.UpTime == request.Schedule.DownTime)
        {
            blockers.Add("The schedule scales up and down at the same time.");
        }
    }

    private static void AddRoles(SetupRequest request, SetupState state, List<SetupChange> changes)
    {
        bool Has(string resourceId, string role) =>
            state.PrincipalId is { } principal
            && RoleRules.CanChange(state.Assignments, principal, resourceId, role);

        changes.Add(new(
            ChangeKind.Role,
            $"Web Plan Contributor on {request.Plan}",
            Has(request.PlanId, RoleRules.WebPlanContributor) ? ChangeState.Exists : ChangeState.Create,
            "Lets it change the plan's tier",
            request.PlanId,
            RoleRules.WebPlanContributor));
        foreach (var site in request.Sites)
        {
            changes.Add(new(
                ChangeKind.Role,
                $"Website Contributor on {site.Name}",
                Has(request.SiteId(site.Name), RoleRules.WebsiteContributor) ? ChangeState.Exists : ChangeState.Create,
                "Lets it change Always On",
                request.SiteId(site.Name),
                RoleRules.WebsiteContributor));
        }
    }

    private static void AddSchedule(SetupRequest request, SetupState state, List<SetupChange> changes, List<string> blockers)
    {
        var name = request.Schedule.Name;
        var pair = new[] { $"{name}-up", $"{name}-down" };
        var present = pair.Where(p => state.Schedules.Any(s => string.Equals(s.Name, p, StringComparison.OrdinalIgnoreCase))).ToList();

        if (request.Schedule.IsNew && present.Count > 0)
        {
            blockers.Add($"The account already has {string.Join(" and ", present)}. Pick '{name}' as an existing schedule, or use another name.");
        }

        if (!request.Schedule.IsNew && present.Count < 2)
        {
            blockers.Add($"The schedule '{name}' was chosen as existing, but {pair.Length - present.Count} of its two Automation schedules is missing.");
        }

        foreach (var part in pair)
        {
            // Two schedulers must never act on one plan: a schedule linked to another runbook is a stop.
            var others = state.Links
                .Where(l => string.Equals(l.ScheduleName, part, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(l.RunbookName, RunbookName, StringComparison.OrdinalIgnoreCase))
                .Select(l => l.RunbookName)
                .ToList();
            if (others.Count > 0)
            {
                blockers.Add($"'{part}' already runs the runbook {string.Join(", ", others)}. Use another schedule name, or move it from there.");
            }

            var exists = present.Contains(part, StringComparer.OrdinalIgnoreCase);
            var linked = state.Links.Any(l =>
                string.Equals(l.ScheduleName, part, StringComparison.OrdinalIgnoreCase)
                && string.Equals(l.RunbookName, RunbookName, StringComparison.OrdinalIgnoreCase));
            var up = part.EndsWith("-up", StringComparison.Ordinal);
            var time = up ? request.Schedule.UpTime : request.Schedule.DownTime;
            var direction = up ? "Up" : "Down";
            changes.Add(new(
                ChangeKind.Schedule,
                part,
                exists ? ChangeState.Exists : ChangeState.Pending,
                exists ? "Days and time stay as they are" : $"{time:HH\\:mm} {request.Schedule.TimeZone}",
                part,
                direction));
            changes.Add(new(
                ChangeKind.ScheduleLink,
                $"{part} to {RunbookName}",
                linked ? ChangeState.Exists : ChangeState.Pending,
                "After both test jobs pass",
                part,
                direction));
        }
    }
}
