using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;

namespace Scaler.Wpf.ViewModels;

/// <summary>The limits of one Automation account. Changing a limit saves it on this PC.</summary>
public sealed partial class LimitRow : ObservableObject
{
    private const int Highest = 1000;

    private readonly string _accountId;
    private readonly Action<AutomationLimits> _save;

    private int _maxSchedules;
    private int _maxAlerts;

    public LimitRow(
        string accountName,
        int schedulesUsed,
        int alertsUsed,
        AutomationLimits limits,
        Action<AutomationLimits> save)
    {
        AccountName = accountName;
        SchedulesUsed = schedulesUsed;
        AlertsUsed = alertsUsed;
        _accountId = limits.AutomationAccountId;
        _maxSchedules = limits.MaxSchedules;
        _maxAlerts = limits.MaxAlerts;
        _save = save;
    }

    public string AccountName { get; }

    public int SchedulesUsed { get; }

    public int AlertsUsed { get; }

    public int MaxSchedules
    {
        get => _maxSchedules;
        set => Change(ref _maxSchedules, value, nameof(MaxSchedules), nameof(ScheduleState), nameof(ScheduleFull));
    }

    public int MaxAlerts
    {
        get => _maxAlerts;
        set => Change(ref _maxAlerts, value, nameof(MaxAlerts), nameof(AlertState), nameof(AlertFull));
    }

    public bool ScheduleFull => SchedulesUsed >= MaxSchedules;

    public bool AlertFull => AlertsUsed >= MaxAlerts;

    public string ScheduleState => ScheduleFull ? "Limit reached" : "Available";

    public string AlertState => AlertFull ? "Limit reached" : "Available";

    private void Change(ref int field, int value, params string[] changed)
    {
        var allowed = Math.Clamp(value, 0, Highest);
        if (field != allowed)
        {
            field = allowed;
            _save(new AutomationLimits(_accountId, _maxSchedules, _maxAlerts));
        }

        // Also raised when the value was clamped, so the box shows what was kept.
        foreach (var name in changed)
        {
            OnPropertyChanged(name);
        }
    }
}

/// <summary>Job minutes of one subscription that hosts Automation accounts.</summary>
public sealed record UsageCard(
    string Title,
    double Minutes,
    string Summary,
    string State,
    CheckState StateKind,
    string History,
    IReadOnlyList<LimitRow> Limits)
{
    public int FreeMinutes => JobUsage.FreeMinutes;
}

public sealed partial class UsageViewModel : PageViewModel
{
    private const int MonthsShown = 6;

    private readonly InventoryStore _inventory;
    private readonly AutomationStore _automation;
    private readonly ISettingsService _settings;
    private readonly TimeProvider _clock;

    [ObservableProperty]
    private IReadOnlyList<UsageCard> _cards = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _status = "Not read yet";

    [ObservableProperty]
    private string _emptyText = "Not read yet.";

    [ObservableProperty]
    private IReadOnlyList<string> _problems = [];

    private string? _saveProblem;

    public UsageViewModel(
        InventoryStore inventory,
        AutomationStore automation,
        ISettingsService settings,
        TimeProvider clock)
        : base("Usage and limits")
    {
        _inventory = inventory;
        _automation = automation;
        _settings = settings;
        _clock = clock;
        _inventory.Changed += (_, _) => Rebuild();
        _automation.Changed += (_, _) => Rebuild();
    }

    [RelayCommand]
    private Task RefreshAsync() =>
        _inventory.LastRefresh is null ? _inventory.RefreshAsync() : _automation.RefreshAsync();

    private void Rebuild()
    {
        IsLoading = _inventory.IsLoading || _automation.IsLoading;
        var now = _clock.GetUtcNow();
        _saveProblem = null;

        Cards = [.. _automation.Accounts
            .GroupBy(a => a.Reference.Subscription.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => CardFor([.. group], now))];

        var problems = _automation.Accounts.SelectMany(a => a.Problems).ToList();
        if (_saveProblem is not null)
        {
            problems.Add(_saveProblem);
        }

        Problems = problems;
        EmptyText = IsLoading ? "Reading…"
            : _automation.LastRefresh is null ? "Not read yet."
            : "No Automation account was found in your subscriptions.";
        Status = IsLoading ? "Reading Azure…"
            : $"{now.ToString("MMMM yyyy", CultureInfo.InvariantCulture)} (UTC)";
    }

    private UsageCard CardFor(IReadOnlyList<AutomationDetails> accounts, DateTimeOffset now)
    {
        var subscription = accounts[0].Reference.Subscription;
        var complete = accounts.All(a => a.JobsRead);
        var usage = JobUsage.ForMonth(accounts.SelectMany(a => a.Jobs), now.Year, now.Month);

        // An incomplete total would replace a good one, so it is not kept.
        if (complete && !_automation.IsLoading)
        {
            Save(s => s.RecordUsage(new MonthlyUsage(subscription.Id, now.Year, now.Month, Math.Round(usage.Minutes, 1))));
            KeepLastMonth(subscription.Id, accounts.SelectMany(a => a.Jobs), now.AddMonths(-1));
        }

        var earlier = _settings.Current.Usage
            .Where(u => string.Equals(u.SubscriptionId, subscription.Id, StringComparison.OrdinalIgnoreCase)
                        && (u.Year, u.Month) != (now.Year, now.Month))
            .OrderByDescending(u => (u.Year, u.Month))
            .Take(MonthsShown)
            .Select(u => $"{new DateTime(u.Year, u.Month, 1).ToString("MMM yyyy", CultureInfo.InvariantCulture)}: "
                         + $"{Format.Number(u.JobMinutes)} min")
            .ToList();

        var summary = complete
            ? $"{Format.Number(usage.Minutes)} of {JobUsage.FreeMinutes} free job minutes · "
              + $"{Format.Count(usage.Runs, "run")} · average {Format.Number(usage.AverageSeconds)} s"
            : "The job history could not be read completely.";
        var (state, kind) = !complete ? (Format.Unknown, CheckState.Attention)
            : usage.Minutes > JobUsage.FreeMinutes ? ("Over the free minutes", CheckState.Attention)
            : ("Within free minutes", CheckState.Ok);

        return new UsageCard(
            $"{subscription.Name} ({subscription.User})",
            complete ? usage.Minutes : 0,
            summary,
            state,
            kind,
            earlier.Count == 0 ? "No earlier month saved on this PC yet." : $"Earlier: {string.Join("   ", earlier)}",
            [.. accounts.Select(a => new LimitRow(
                a.Reference.Account.Name,
                ScheduleGroup.From(a.Schedules).Count,
                a.Alerts.Count,
                _settings.Current.LimitsFor(a.Reference.Id),
                SaveLimits))]);
    }

    // Azure keeps job history only for a while, so a total read later can be smaller
    // than one saved earlier. The larger one is the better estimate.
    private void KeepLastMonth(string subscriptionId, IEnumerable<JobInfo> jobs, DateTimeOffset month)
    {
        var usage = JobUsage.ForMonth(jobs, month.Year, month.Month);
        var minutes = Math.Round(usage.Minutes, 1);
        var saved = _settings.Current.Usage.FirstOrDefault(u =>
            string.Equals(u.SubscriptionId, subscriptionId, StringComparison.OrdinalIgnoreCase)
            && (u.Year, u.Month) == (month.Year, month.Month));
        if (usage.Runs > 0 && (saved is null || minutes > saved.JobMinutes))
        {
            Save(s => s.RecordUsage(new MonthlyUsage(subscriptionId, month.Year, month.Month, minutes)));
        }
    }

    private void SaveLimits(AutomationLimits limits)
    {
        _saveProblem = null;
        Save(s =>
        {
            s.Limits.RemoveAll(l =>
                string.Equals(l.AutomationAccountId, limits.AutomationAccountId, StringComparison.OrdinalIgnoreCase));
            s.Limits.Add(limits);
        });

        if (_saveProblem is not null)
        {
            Problems = [.. Problems, _saveProblem];
        }
    }

    private void Save(Action<AppSettings> change)
    {
        try
        {
            _settings.Update(change);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _saveProblem = $"The settings could not be saved: {error.Message}";
        }
    }
}
