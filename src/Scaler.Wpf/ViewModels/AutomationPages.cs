using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Core.Setup;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <summary>A screen built from the Automation accounts.</summary>
public abstract class AutomationPageViewModel : SectionsPageViewModel
{
    private readonly InventoryStore _inventory;
    private readonly AutomationStore _automation;

    protected AutomationPageViewModel(string title, InventoryStore inventory, AutomationStore automation)
        : base(title)
    {
        _inventory = inventory;
        _automation = automation;
        _inventory.Changed += (_, _) => Rebuild();
        _automation.Changed += (_, _) => Rebuild();
    }

    /// <summary>The last thing an action on this screen could not do; kept across re-reads, cleared by the next action.</summary>
    protected string? ActionProblem { get; set; }

    protected abstract string NothingFound { get; }

    protected abstract IEnumerable<DetailSection> Build(IReadOnlyList<AutomationDetails> accounts);

    protected override Task ReloadAsync() =>
        _inventory.LastRefresh is null ? _inventory.RefreshAsync() : _automation.RefreshAsync();

    protected static string AccountLabel(AutomationDetails account) =>
        $"{account.Reference.Account.Name} ({account.Reference.Subscription.User})";

    private void Rebuild()
    {
        var accounts = _automation.Accounts;
        IsLoading = _inventory.IsLoading || _automation.IsLoading;
        Sections = [.. Build(accounts)];
        Problems = [.. accounts.SelectMany(a => a.Problems), .. ActionProblem is null ? [] : new[] { ActionProblem }];
        EmptyText = IsLoading ? "Reading…"
            : _automation.LastRefresh is null ? "Not read yet."
            : accounts.Count == 0 ? "No Automation account was found in your subscriptions."
            : NothingFound;
        Status = IsLoading ? "Reading Azure…"
            : _automation.LastRefresh is { } time
                ? $"Read at {time.ToString("HH:mm", CultureInfo.InvariantCulture)}"
                : "Not read yet";
    }
}

public sealed class SchedulesViewModel(
    InventoryStore inventory,
    AutomationStore automation,
    INavigator? navigator = null,
    IScheduleEditor? editor = null,
    IConfirmService? confirm = null,
    ILoggerFactory? loggers = null,
    IScheduleCreator? creator = null,
    IScheduleDeleter? deleter = null,
    ISettingsService? settings = null)
    : AutomationPageViewModel("Schedules", inventory, automation)
{
    private readonly AutomationStore _automation = automation;

    /// <summary>Opens the screen that makes a schedule; built here so the page can offer it.</summary>
    public ScheduleNewViewModel? NewSchedule() =>
        navigator is not null && creator is not null && confirm is not null
            ? new ScheduleNewViewModel(
                _automation, creator, confirm, navigator, (loggers ?? NullLoggerFactory.Instance).CreateLogger<ScheduleNewViewModel>(), settings)
            : null;

    private async Task DeleteAsync(AutomationDetails account, string schedule, IScheduleDeleter deleter, IConfirmService ask)
    {
        if (IsWorking)
        {
            return;
        }

        ActionProblem = null;
        if (!ask.Confirm(
                "Delete the schedule?",
                $"This deletes {schedule}-up and {schedule}-down from {account.Reference.Account.Name}, with their links to the runbook. "
                + $"No plan is on it.{Environment.NewLine}{Environment.NewLine}This cannot be undone."))
        {
            return;
        }

        WorkingText = $"Deleting the schedule '{schedule}'…";
        IsWorking = true;
        try
        {
            try
            {
                await Task.Run(() => deleter.DeleteAsync(account, schedule));
            }
            catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
            {
                ActionProblem = $"The schedule '{schedule}' could not be deleted: "
                    + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error));
            }

            await _automation.RefreshAsync();
        }
        finally
        {
            IsWorking = false;
            WorkingText = "";
        }
    }

    private RelayCommand? _newCommand;

    private bool _roomForOne = true;

    // The limits may have changed on the Usage screen since the accounts were read.
    public override Task ShownAsync()
    {
        UpdateToolbar(_automation.Accounts);
        return base.ShownAsync();
    }

    // The button is there only when an account could take the schedule: with none that has
    // the runbook, it could do nothing.
    private void UpdateToolbar(IReadOnlyList<AutomationDetails> accounts)
    {
        var usable = accounts.Where(ScheduleCreator.HasRunbook).ToList();
        var offered = navigator is not null && creator is not null && confirm is not null && usable.Count > 0;

        // At the limit of every account that could take one, the button stays and says why it is off.
        var full = usable
            .Select(a => ScheduleLimits.Problem(a, settings?.Current.LimitsFor(a.Reference.Id).MaxSchedules ?? AutomationLimits.DefaultMaximum))
            .ToList();
        _roomForOne = full.Any(p => p is null);
        ToolbarText = offered ? "New schedule" : "";
        ToolbarHint = offered && !_roomForOne ? string.Join(" ", full) : null;
        ToolbarCommand = offered ? _newCommand ??= new RelayCommand(() => navigator!.Open(NewSchedule()!), () => _roomForOne) : null;
        _newCommand?.NotifyCanExecuteChanged();
    }

    protected override string NothingFound => "The Automation accounts have no schedules.";

    protected override IEnumerable<DetailSection> Build(IReadOnlyList<AutomationDetails> accounts)
    {
        UpdateToolbar(accounts);
        return accounts.SelectMany(account => ScheduleGroup.From(account.Schedules)
            .Select(group => Section(account, group)));
    }

    private DetailSection Section(AutomationDetails account, ScheduleGroup group)
    {
        var first = group.Parts.First();
        var facts = new List<Fact>
        {
            new("Automation account", AccountLabel(account)),
            new("Time zone", Format.Text(first.TimeZone)),
            new("Days", string.Join(" / ", group.Parts.Select(Days).Distinct())),
        };

        if (group.Single is { } single)
        {
            facts.Add(new("Runs at", Format.Clock(single.TimeOfDay)));
            facts.Add(new("Next run", Format.Time(single.NextRun)));
        }

        if (group.Up is { } up)
        {
            facts.Add(new("Scale up at", Format.Clock(up.TimeOfDay)));
            facts.Add(new("Next scale up", Format.Time(up.NextRun)));
        }

        if (group.Down is { } down)
        {
            facts.Add(new("Scale down at", Format.Clock(down.TimeOfDay)));
            facts.Add(new("Next scale down", Format.Time(down.NextRun)));
        }

        // Version 2 accounts keep the plans of each schedule in the ScalerApps variable.
        var plans = account.Managed
            .Where(m => m.Version == 2 && m.Entry is not null && m.Schedule.Equals(group.Name, StringComparison.OrdinalIgnoreCase))
            .Select(m => $"{m.Entry!.Plan} ({string.Join(", ", m.Entry.Sites.Select(s => s.Name))})")
            .ToList();
        if (plans.Count > 0)
        {
            facts.Add(new("Plans and apps on it", string.Join("; ", plans)));
        }

        return new DetailSection(
            group.Name,
            facts,
            [.. group.Parts.Select(part => CheckOf(account, part))],
            plans.Count > 0
                ? "Times are in the schedule's time zone."
                : "Times are in the schedule's time zone. The apps a schedule changes are written in the "
                  + "runbook; they are listed here for accounts that use runbook version 2.",
            // Only a schedule that runs the version 2 runbook is the app's to edit.
            navigator is not null && editor is not null && confirm is not null
                && ScheduleStates.Of(account, group.Name) is ScheduleState.On or ScheduleState.Off
                ? new RelayCommand(() => navigator.Open(new ScheduleEditViewModel(
                    account, group.Name, editor, _automation, confirm, navigator,
                    (loggers ?? NullLoggerFactory.Instance).CreateLogger<ScheduleEditViewModel>())))
                : null,
            "Edit",
            // Only a schedule with no plan and nothing else running on it can be deleted.
            deleter is not null && confirm is not null && ScheduleDeleter.Problem(account, group.Name) is null
                ? new AsyncRelayCommand(() => DeleteAsync(account, group.Name, deleter, confirm))
                : null,
            "Delete");
    }

    private static string Days(ScheduleInfo schedule)
    {
        if (schedule.Days.Count > 0)
        {
            return string.Join(", ", schedule.Days.Select(d => d.Length > 3 ? d[..3] : d));
        }

        return schedule.Interval > 1 ? $"Every {schedule.Interval} × {schedule.Frequency}" : schedule.Frequency;
    }

    private static Check CheckOf(AutomationDetails account, ScheduleInfo schedule)
    {
        var links = account.Links
            .Where(l => string.Equals(l.ScheduleName, schedule.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var runs = links
            .Select(l => l.Parameters.Count == 0
                ? l.RunbookName
                : $"{l.RunbookName}, {string.Join(", ", l.Parameters.Select(p => $"{p.Key} {p.Value}"))}")
            .ToList();

        // A runbook that is not published does not run what its editor shows.
        var unpublished = account.Runbooks
            .Where(r => r.State != "Published" && links.Any(l =>
                string.Equals(l.RunbookName, r.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(r => r.State == "Edit"
                ? $"{r.Name} has an unpublished draft: jobs run the published version"
                : $"{r.Name} is in state {r.State}")
            .ToList();

        var state = schedule.Enabled ? "Enabled" : "Disabled";
        var result = runs.Count == 0 ? $"{state}, no runbook linked" : $"{state}, runs {string.Join("; ", runs)}";
        if (unpublished.Count > 0)
        {
            result += $". {string.Join("; ", unpublished)}";
        }

        return new Check(
            schedule.Name,
            result,
            schedule.Enabled && runs.Count > 0 && unpublished.Count == 0 ? CheckState.Ok : CheckState.Attention);
    }
}

public sealed class AlertsViewModel(
    InventoryStore inventory,
    AutomationStore automation,
    INavigator? navigator = null,
    IAlertEditor? editor = null,
    IConfirmService? confirm = null,
    ILoggerFactory? loggers = null,
    ISettingsService? settings = null)
    : AutomationPageViewModel("Alerts", inventory, automation)
{
    private readonly AutomationStore _automation = automation;

    protected override string NothingFound => "No alert rule watches your Automation accounts.";

    private bool CanChange => navigator is not null && editor is not null && confirm is not null;

    protected override IEnumerable<DetailSection> Build(IReadOnlyList<AutomationDetails> accounts) =>
        accounts.SelectMany(account => account.Alerts.Count > 0
            ? account.Alerts.Select(alert => Card(account, alert))
            : Missing(account));

    private DetailSection Card(AutomationDetails account, AlertInfo alert)
    {
        var editable = CanChange && alert.Id.Length > 0;
        return new DetailSection(
            alert.Name,
            [
                new("Automation account", AccountLabel(account)),
                new("Job results", All(alert.Statuses, "All results")),
                new("Runbooks", All(alert.Runbooks, "All runbooks")),
                new("Email recipients", Format.Text(string.Join(", ", alert.Recipients))),
            ],
            [
                new("Alert rule", alert.Enabled ? "Enabled" : "Disabled",
                    alert.Enabled ? CheckState.Ok : CheckState.Attention),
                .. alert.Recipients.Count == 0
                    ? new[] { new Check("Email", "Nobody is notified by email", CheckState.Attention) }
                    : [],
                .. alert.Unverified.Select(a => new Check($"Email to {a}", "Waiting for verification", CheckState.Attention)),
            ],
            string.Join(" ", new[]
            {
                alert.Enabled ? "" : "With this backup alert off, you may get no email when a run fails.",
                alert.Unverified.Count == 0 ? "" : AlertRules.Waiting(alert.Unverified),
            }.Where(t => t.Length > 0)) is { Length: > 0 } note ? note : null,
            editable ? new RelayCommand(() => navigator!.Open(Editor(account, alert))) : null,
            "Edit",
            editable && alert.Recipients.Count > 0 && alert.ActionGroups.Count == 1
                ? new AsyncRelayCommand(() => TestAsync(account, alert))
                : null,
            "Test email");
    }

    // An account that runs the app's runbook and has no alert is offered one.
    private IEnumerable<DetailSection> Missing(AutomationDetails account)
    {
        if (!CanChange || !ScheduleCreator.HasRunbook(account))
        {
            return [];
        }

        var maximum = settings?.Current.LimitsFor(account.Reference.Id).MaxAlerts ?? AutomationLimits.DefaultMaximum;
        var full = account.Alerts.Count >= maximum;
        return
        [
            new DetailSection(
                $"{account.Reference.Account.Name}: no backup alert",
                [new("Automation account", AccountLabel(account))],
                [new("Failed runs", "Nobody is told", CheckState.Attention)],
                full
                    ? $"The account is at its limit of {maximum} alerts. Raise the limit on Usage and limits to create one."
                    : "A backup alert emails you when a run fails.",
                full ? null : new RelayCommand(() => navigator!.Open(Editor(account, null))),
                "Create"),
        ];
    }

    private AlertEditViewModel Editor(AutomationDetails account, AlertInfo? alert) => new(
        account, alert, editor!, _automation, confirm!, navigator!,
        (loggers ?? NullLoggerFactory.Instance).CreateLogger<AlertEditViewModel>());

    private async Task TestAsync(AutomationDetails account, AlertInfo alert)
    {
        if (IsWorking)
        {
            return;
        }

        var to = string.Join(", ", alert.Recipients);
        if (!confirm!.Confirm("Send a test email?", $"This asks Azure to send a test notification of {alert.Name} to {to}."))
        {
            return;
        }

        ActionProblem = null;
        WorkingText = "Asking Azure to send the test email…";
        IsWorking = true;
        try
        {
            try
            {
                await Task.Run(() => editor!.TestEmailAsync(account, alert));
                ActionProblem = $"Azure accepted the test of {alert.Name}. It can take a few minutes to reach {to}; check the spam folder too.";
            }
            catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
            {
                ActionProblem = $"The test email of {alert.Name} could not be sent: "
                    + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error));
            }

            await _automation.RefreshAsync();
        }
        finally
        {
            IsWorking = false;
            WorkingText = "";
        }
    }

    // No filter, or the wildcard, both mean everything.
    private static string All(IReadOnlyList<string> values, string everything) =>
        values.Count == 0 || values.Contains("*") ? everything : string.Join(", ", values);
}
