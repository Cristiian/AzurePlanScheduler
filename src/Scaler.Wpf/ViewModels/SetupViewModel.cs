using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Core.Setup;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <summary>An Automation account to use: one that exists, or one to create.</summary>
public sealed record AccountChoice(string Label, AutomationDetails? Existing)
{
    public bool IsNew => Existing is null;

    public override string ToString() => Label;
}

public sealed record TierChoice(string Sku, string Tier, string Label)
{
    public override string ToString() => Label;
}

public sealed record OtherTierChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>An app whose plan an Automation account already schedules: the setup edits it.</summary>
public sealed record ManagedSetup(AutomationDetails Account, ManagedPlan Plan);

public sealed record StepItem(string Text, bool IsCurrent);

public sealed record ScheduleOption(string Name, string Summary)
{
    public override string ToString() => $"{Name} · {Summary}";
}

/// <summary>One line of the review and of the apply step.</summary>
public sealed partial class ChangeRow(SetupChange change) : ObservableObject
{
    public SetupChange Change { get; } = change;

    public string Title => Change.Kind switch
    {
        ChangeKind.RegisterProvider => $"Register {Change.Target}",
        ChangeKind.AutomationAccount => $"Automation account {Change.Target}",
        ChangeKind.Role => Change.Target,
        ChangeKind.AppsVariable => "Application list (ScalerApps)",
        ChangeKind.StateVariable => "Saved settings (ScalerState)",
        ChangeKind.RuntimeEnvironment => $"Runtime {Change.Target}",
        ChangeKind.Runbook => $"Runbook {Change.Target}",
        ChangeKind.Schedule => $"Schedule {Change.Target}",
        ChangeKind.ScheduleOff => Change.Target,
        _ => $"Link {Change.Target}",
    };

    public string StateText => Change.State switch
    {
        ChangeState.Create => "To create",
        ChangeState.Update => "To update",
        _ => "Exists",
    };

    public string Note => Change.Note;

    [ObservableProperty]
    private string _result = "";

    /// <summary>Named State so the result tag of the check rows can show it.</summary>
    public CheckState State => ResultState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(State))]
    private CheckState _resultState = CheckState.Info;
}

public sealed partial class DayChoice(DayOfWeek day, bool selected) : ObservableObject
{
    public DayOfWeek Day { get; } = day;

    public string Label { get; } = day.ToString()[..3];

    [ObservableProperty]
    private bool _isSelected = selected;
}

/// <summary>
/// The four steps that put one app on a schedule: application and Automation account,
/// schedule, review, apply and test. Nothing is written to Azure before the third step is
/// accepted, and each write asks first.
/// </summary>
public sealed partial class SetupViewModel : PageViewModel
{
    public static readonly IReadOnlyList<string> StepTitles =
        ["Application", "Schedule", "Review changes", "Apply and test"];

    private static readonly IReadOnlyList<TierChoice> UpTiers =
    [
        new("B1", "Basic", "B1 Basic"),
        new("B2", "Basic", "B2 Basic"),
        new("B3", "Basic", "B3 Basic"),
        new("S1", "Standard", "S1 Standard"),
        new("S2", "Standard", "S2 Standard"),
        new("S3", "Standard", "S3 Standard"),
        new("P1v3", "PremiumV3", "P1v3 Premium"),
    ];

    private static readonly IReadOnlyList<TierChoice> DownTiers =
    [
        // No D1 Shared: that tier exists only for Windows plans, and the app does not know the plan's system yet.
        new("F1", "Free", "F1 Free"),
        new("B1", "Basic", "B1 Basic"),
    ];

    private readonly AppServiceInfo _app;
    private readonly IReadOnlyList<AppServiceInfo> _appsOnPlan;
    private readonly SubscriptionInfo _subscription;
    private readonly IResourceDetailsReader _details;
    private readonly AutomationStore _automation;
    private readonly ISetupStateReader _state;
    private readonly SetupApplier _applier;
    private readonly IConfirmService _confirm;
    private readonly INavigator _navigator;
    private readonly ILogger _log;
    private readonly ManagedSetup? _managed;
    private readonly IPlaceReader? _places;
    private readonly ISettingsService? _settings;
    private AppDetails? _read;
    private SetupConfirmation? _confirmation;
    private readonly List<TierChoice> _upChoices = [.. UpTiers];
    private readonly List<TierChoice> _downChoices = [.. DownTiers];

    public SetupViewModel(
        AppServiceInfo app,
        IReadOnlyList<AppServiceInfo> appsOnPlan,
        SubscriptionInfo subscription,
        IResourceDetailsReader details,
        AutomationStore automation,
        ISetupStateReader state,
        SetupApplier applier,
        IConfirmService confirm,
        INavigator navigator,
        ILogger log,
        ManagedSetup? managed = null,
        IPlaceReader? places = null,
        ISettingsService? settings = null)
        : base($"{(managed is null ? "Set up" : "Reconfigure")} {app.Name}")
    {
        _managed = managed;
        _places = places;
        _settings = settings;
        _app = app;
        _appsOnPlan = appsOnPlan;
        _subscription = subscription;
        _details = details;
        _automation = automation;
        _state = state;
        _applier = applier;
        _confirm = confirm;
        _navigator = navigator;
        _log = log;

        Facts =
        [
            new("App", app.Name),
            new("Plan", app.PlanName),
            new("Current tier", app.Tier),
            new("Apps on the plan", appsOnPlan.Count.ToString(CultureInfo.InvariantCulture)),
            new("Resource group", app.ResourceGroup),
            new("Subscription", $"{subscription.Name} ({subscription.User})"),
        ];

        _newName = $"{app.PlanName}-automation".ToLowerInvariant();
        _newResourceGroup = app.ResourceGroup;
        _scheduleName = "weekday";
        _selectedUp = _upChoices[0];
        _selectedDown = _downChoices[0];
        _selectedOther = OtherTiers[0];
        Days = [.. new[]
        {
            DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
            DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
        }.Select(d => new DayChoice(d, d is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))];
        foreach (var day in Days)
        {
            day.PropertyChanged += (_, _) => UpdateCost();
        }

        _accounts = [new AccountChoice("Create a new Automation account", null)];
        _selectedAccount = _accounts[0];
        UpdateCost();
    }

    public IReadOnlyList<Fact> Facts { get; }

    /// <summary>
    /// Raised after the setup changed something in Azure, so the screens that list resources
    /// read them again.
    /// </summary>
    public event EventHandler? AzureChanged;

    private void ReportChange() => AzureChanged?.Invoke(this, EventArgs.Empty);

    public IReadOnlyList<TierChoice> UpChoices => _upChoices;

    public IReadOnlyList<TierChoice> DownChoices => _downChoices;

    /// <summary>False when reconfiguring: the account that runs the plan is the one to use.</summary>
    public bool CanChooseAccount => _managed is null;

    /// <summary>The schedule can be changed when reconfiguring: that moves the plan to another schedule.</summary>
    public bool CanChooseSchedule => true;

    /// <summary>When reconfiguring: the schedule the plan is on now, or empty.</summary>
    private string CurrentSchedule => _managed?.Plan.Entry?.Schedule ?? "";

    /// <summary>True when the chosen schedule is not the one the plan is on.</summary>
    public bool IsMoving
    {
        get
        {
            var name = UsesNewSchedule ? ScheduleName.Trim() : SelectedExisting?.Name ?? "";
            return CurrentSchedule.Length > 0 && name.Length > 0
                && !name.Equals(CurrentSchedule, StringComparison.OrdinalIgnoreCase);
        }
    }

    public string MoveNote => IsMoving
        ? $"This moves the plan from the schedule '{CurrentSchedule}' to '{(UsesNewSchedule ? ScheduleName.Trim() : SelectedExisting?.Name)}'. "
          + "It follows the new schedule's days and times. If nothing else uses the old one, it is switched off."
        : "";

    public bool HasMoveNote => IsMoving;

    public bool IsReconfiguring => _managed is not null;

    public IReadOnlyList<OtherTierChoice> OtherTiers { get; } =
    [
        new("Skip", "Skip and notify"),
        new("RestoreLater", "Scale down, restore that tier later"),
        new("Apply", "Always apply the schedule"),
    ];

    public IReadOnlyList<DayChoice> Days { get; }

    public ObservableCollection<ChangeRow> Rows { get; } = [];

    public ObservableCollection<string> Blockers { get; } = [];

    public ObservableCollection<string> Log { get; } = [];

    // ---- steps

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsApplication), nameof(IsSchedule), nameof(IsReview), nameof(IsApply), nameof(IsNotApply), nameof(Steps), nameof(CanGoBack), nameof(CanGoNext), nameof(NextText))]
    private int _step;

    public bool IsApplication => Step == 0;

    public bool IsSchedule => Step == 1;

    public bool IsReview => Step == 2;

    public bool IsApply => Step == 3;

    public bool IsNotApply => Step != 3;

    public IReadOnlyList<StepItem> Steps => [.. StepTitles.Select((t, i) => new StepItem($"{i + 1}. {t}", i == Step))];

    public bool HasCostNotice => CostNotice.Length > 0;

    /// <summary>Said when the plan is on neither of the chosen tiers; empty otherwise.</summary>
    public string CurrentTierNote => OtherTierNote.Describe(_app.Tier, SelectedUp.Sku, SelectedDown.Sku, SelectedOther.Value);

    public bool HasCurrentTierNote => CurrentTierNote.Length > 0;

    private void TierNoteChanged()
    {
        OnPropertyChanged(nameof(CurrentTierNote));
        OnPropertyChanged(nameof(HasCurrentTierNote));
    }

    public bool HasCostText => CostText.Length > 0;

    public bool HasProblem => Problem.Length > 0;

    public bool CanGoBack => Step > 0 && Step < 3 && !IsBusy;

    public bool CanGoNext => Step < 2 && !IsBusy || (Step == 2 && Blockers.Count == 0 && Rows.Count > 0 && !IsBusy);

    public string NextText => Step == 2 ? "Accept and continue" : "Next";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(CanGoNext))]
    private bool _isBusy;

    /// <summary>Why the person cannot go on, in words; empty when they can.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    private string _problem = "";

    [ObservableProperty]
    private string _status = "";

    // ---- step 1

    [ObservableProperty]
    private IReadOnlyList<Check> _freeChecks = [];

    [ObservableProperty]
    private IReadOnlyList<AccountChoice> _accounts;

    // A list that is replaced makes its combo box answer with a null selection. These
    // choices are never empty, so a null is refused and the box shows the old one again.
    private AccountChoice _selectedAccount;

    public AccountChoice SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else if (SetProperty(ref _selectedAccount, value))
            {
                OnPropertyChanged(nameof(CreatesAccount));
                LoadExistingSchedules();
            }
        }
    }

    public bool CreatesAccount => SelectedAccount.IsNew;

    [ObservableProperty]
    private string _newName;

    /// <summary>The resource groups of the subscription; the setup can only use one that exists.</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _resourceGroups = [];

    private string _newResourceGroup;

    public string NewResourceGroup
    {
        get => _newResourceGroup;
        set
        {
            // Replacing the list behind a combo box clears its selection: keep the choice.
            if (value is null)
            {
                OnPropertyChanged();
            }
            else
            {
                SetProperty(ref _newResourceGroup, value);
            }
        }
    }

    /// <summary>The regions that offer Automation accounts.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedRegion))]
    private IReadOnlyList<Region> _regions = [];

    private string _newLocation = "";

    /// <summary>The region's name as a request writes it, such as "eastus".</summary>
    public string NewLocation
    {
        get => _newLocation;
        set
        {
            if (SetProperty(ref _newLocation, value ?? ""))
            {
                OnPropertyChanged(nameof(SelectedRegion));
            }
        }
    }

    public Region? SelectedRegion
    {
        get => Regions.FirstOrDefault(r => r.Name.Equals(NewLocation, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else
            {
                NewLocation = value.Name;
            }
        }
    }

    /// <summary>Why the plan's own region is not the default, when it is not.</summary>
    [ObservableProperty]
    private string _regionNote = "";

    // ---- step 2

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesExisting), nameof(IsMoving), nameof(MoveNote), nameof(HasMoveNote))]
    private bool _usesNewSchedule = true;

    public bool UsesExisting
    {
        get => !UsesNewSchedule;
        set => UsesNewSchedule = !value;
    }

    public bool HasExistingSchedules => ExistingSchedules.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExistingSchedules))]
    private IReadOnlyList<ScheduleOption> _existingSchedules = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMoving), nameof(MoveNote), nameof(HasMoveNote))]
    private ScheduleOption? _selectedExisting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMoving), nameof(MoveNote), nameof(HasMoveNote))]
    private string _scheduleName;

    /// <summary>True when reconfiguring a plan whose schedule is only named in the list: the name stays.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditScheduleName))]
    private bool _scheduleNameLocked;

    public bool CanEditScheduleName => !ScheduleNameLocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScheduleNote))]
    private string _scheduleNote = "";

    public bool HasScheduleNote => ScheduleNote.Length > 0;

    [ObservableProperty]
    private string _upTime = "07:00";

    [ObservableProperty]
    private string _downTime = "21:00";

    [ObservableProperty]
    private string _timeZone = "America/Mexico_City";

    private TierChoice _selectedUp;

    public TierChoice SelectedUp
    {
        get => _selectedUp;
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else if (SetProperty(ref _selectedUp, value))
            {
                UpdateCost();
                TierNoteChanged();
            }
        }
    }

    private TierChoice _selectedDown;

    public TierChoice SelectedDown
    {
        get => _selectedDown;
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else if (SetProperty(ref _selectedDown, value))
            {
                UpdateCost();
                TierNoteChanged();
            }
        }
    }

    [ObservableProperty]
    private string _instances = "1";

    private OtherTierChoice _selectedOther;

    public OtherTierChoice SelectedOther
    {
        get => _selectedOther;
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else if (SetProperty(ref _selectedOther, value))
            {
                TierNoteChanged();
            }
        }
    }

    [ObservableProperty]
    private bool _alwaysOn = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCostNotice))]
    private string _costNotice = "";

    // ---- step 3 and 4

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCostText))]
    private string _costText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTestUp), nameof(CanChangeSwitch))]
    private bool _applied;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTestDown))]
    private bool _upPassed;

    [ObservableProperty]
    private bool _downPassed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyChanges), nameof(CanTestUp), nameof(CanTestDown), nameof(CanChangeSwitch), nameof(CanFinish))]
    private bool _scheduleDone;

    [ObservableProperty]
    private string _upResult = "";

    [ObservableProperty]
    private string _downResult = "";

    [ObservableProperty]
    private string _scheduleResult = "";

    /// <summary>Whether the schedule is switched on once both tests pass. It is created off either way.</summary>
    [ObservableProperty]
    private bool _switchOn = true;

    /// <summary>True when this setup creates the schedule; false when it already exists and stays as it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeSwitch))]
    private bool _needsSchedule;

    public bool CanApplyChanges => !Applied && !IsBusy;

    public bool CanTestUp => Applied && !UpPassed && !IsBusy;

    public bool CanTestDown => UpPassed && !DownPassed && !IsBusy;

    public bool CanChangeSwitch => NeedsSchedule && !ScheduleDone && !IsBusy;

    /// <summary>Done is for when the setup is complete: the tests passed and the schedule is on or left off as chosen. Back, at the top, leaves earlier.</summary>
    public bool CanFinish => ScheduleDone && !IsBusy;

    /// <summary>What the progress bar watches.</summary>
    public bool IsWorking => IsBusy;

    partial void OnIsBusyChanged(bool value) =>
        OnPropertyChanged(string.Empty);

    partial void OnUpTimeChanged(string value) => UpdateCost();

    partial void OnDownTimeChanged(string value) => UpdateCost();

    public override async Task ShownAsync()
    {
        if (_read is not null)
        {
            return;
        }

        IsBusy = true;
        Status = "Reading the app and your Automation accounts…";
        try
        {
            await _automation.WhenIdleAsync();
            _read = await Task.Run(() => _details.ReadAppAsync(_subscription, _app));
            FreeChecks =
            [
                .. FreeTierRules.Check(_read, _appsOnPlan.Count).Select(c => new Check(
                    c.Name,
                    c.Blocks switch { true => "May block F1", false => "OK", null => Format.Unknown },
                    c.Blocks switch { false => CheckState.Ok, true => CheckState.Attention, null => CheckState.Info })),
            ];
            await ReadPlacesAsync();

            // The accounts of this tenant, as the list of accounts the app already knows.
            var inTenant = _automation.Accounts
                .Where(a => string.Equals(a.Reference.Subscription.TenantId, _subscription.TenantId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.Reference.Account.Name, StringComparer.OrdinalIgnoreCase)
                .Select(a => new AccountChoice($"{a.Reference.Account.Name} · {a.Reference.Subscription.Name}", a))
                .ToList();
            if (_managed is { } managed)
            {
                var own = new AccountChoice(
                    $"{managed.Account.Reference.Account.Name} · {managed.Account.Reference.Subscription.Name}",
                    managed.Account);
                Accounts = [own];
                SelectedAccount = own;
                Prefill(managed);
            }
            else
            {
                Accounts = [.. inTenant, new AccountChoice("Create a new Automation account", null)];
                SelectedAccount = Accounts[0];
            }

            Status = "";
        }
        catch (Exception error) when (CloudErrors.IsExpected(error))
        {
            _log.LogWarning(error, "The setup could not read the app");
            Problem = $"The app could not be read: {CloudErrors.Explain(error)}";
            Status = "";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Only real groups and regions are offered. If they cannot be read the lists stay with
    // the defaults, and the person is told.
    private async Task ReadPlacesAsync()
    {
        var plan = _read?.PlanLocation ?? "";
        var groups = new List<string> { _app.ResourceGroup };
        var regions = new List<Region>();
        if (_places is not null)
        {
            try
            {
                var found = await Task.Run(() => _places.ReadAsync(_subscription));
                groups = [.. found.ResourceGroups];
                regions = [.. found.Regions];
            }
            catch (Exception error) when (CloudErrors.IsExpected(error))
            {
                _log.LogWarning(error, "The setup could not read the resource groups and regions");
                Problem = $"The resource groups and regions could not be read: {CloudErrors.Explain(error)}";
            }
        }

        ResourceGroups = groups;
        Regions = regions;
        var own = groups.FirstOrDefault(g => g.Equals(_app.ResourceGroup, StringComparison.OrdinalIgnoreCase));
        NewResourceGroup = own ?? groups.FirstOrDefault() ?? "";

        // The plan's region is the natural place, if Automation accounts can be created there.
        if (_places is null)
        {
            NewLocation = plan;
        }
        else if (regions.Any(r => r.Name.Equals(plan, StringComparison.OrdinalIgnoreCase)))
        {
            NewLocation = plan;
            RegionNote = "";
        }
        else
        {
            NewLocation = "";
            RegionNote = plan.Length > 0 && regions.Count > 0
                ? $"The plan's region ({plan}) does not offer Automation accounts. Pick another."
                : "";
        }
    }

    /// <summary>Starts from what the account has for this plan, so only changes are made.</summary>
    private void Prefill(ManagedSetup managed)
    {
        var entry = managed.Plan.Entry;
        if (entry is null)
        {
            return;
        }

        var found = ExistingSchedules.FirstOrDefault(s => s.Name.Equals(entry.Schedule, StringComparison.OrdinalIgnoreCase));
        if (found is not null)
        {
            UsesExisting = true;
            SelectedExisting = found;
        }
        else
        {
            // The list names a schedule that was never created in the account (the schedule
            // was not enabled after the tests). It is created here, under the same name.
            UsesNewSchedule = true;
            ScheduleName = entry.Schedule;
            ScheduleNameLocked = true;
            ScheduleNote = $"The schedule '{entry.Schedule}' of this plan has not been created in the account yet "
                + $"({entry.Schedule}-up and {entry.Schedule}-down). Set its days and times; it is created switched off with the other changes.";
        }

        SelectedUp = Choice(_upChoices, entry.Up, nameof(UpChoices));
        SelectedDown = Choice(_downChoices, entry.Down, nameof(DownChoices));
        Instances = (entry.Up.Instances ?? 1).ToString(CultureInfo.InvariantCulture);
        SelectedOther = OtherTiers.FirstOrDefault(o => o.Value == entry.OtherTier) ?? OtherTiers[0];
        AlwaysOn = entry.Sites.Count == 0 || entry.Sites.Any(s => s.AlwaysOn);
    }

    // A tier the lists do not offer is added, so reconfiguring never changes it by accident.
    private TierChoice Choice(List<TierChoice> choices, TierEntry tier, string property)
    {
        var found = choices.FirstOrDefault(c => c.Sku.Equals(tier.Sku, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            found = new TierChoice(tier.Sku, tier.Tier, $"{tier.Sku} {tier.Tier}");
            choices.Add(found);
            OnPropertyChanged(property);
        }

        return found;
    }

    /// <summary>Why the chosen account cannot take another schedule; empty when it can.</summary>
    public string ScheduleLimitProblem
    {
        get
        {
            if (SelectedAccount?.Existing is not { } account)
            {
                return "";
            }

            var maximum = _settings?.Current.LimitsFor(account.Reference.Id).MaxSchedules ?? AutomationLimits.DefaultMaximum;
            return ScheduleLimits.Problem(account, maximum) ?? "";
        }
    }

    public bool CanCreateNewSchedule => ScheduleLimitProblem.Length == 0;

    public bool HasScheduleLimitProblem => !CanCreateNewSchedule;

    private void LoadExistingSchedules()
    {
        var found = SelectedAccount?.Existing is { } existing
            ? ScheduleGroup.From(existing.Schedules)
                .Where(g => g is { Up: not null, Down: not null })
                .Select(g => new ScheduleOption(g.Name, $"{Format.Clock(g.Up!.TimeOfDay)}–{Format.Clock(g.Down!.TimeOfDay)}"))
                .ToList()
            : [];
        ExistingSchedules = found;
        SelectedExisting = found.FirstOrDefault();
        if (found.Count == 0)
        {
            UsesNewSchedule = true;
        }
        else if (!CanCreateNewSchedule)
        {
            UsesNewSchedule = false;
        }

        OnPropertyChanged(nameof(ScheduleLimitProblem));
        OnPropertyChanged(nameof(CanCreateNewSchedule));
        OnPropertyChanged(nameof(HasScheduleLimitProblem));
    }

    // ---- validation and the request

    public static string? AccountNameProblem(string name) =>
        name.Length is < 6 or > 50 ? "The account name needs 6 to 50 characters."
        : !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? "Use letters, digits and hyphens in the account name."
        : !char.IsAsciiLetter(name[0]) ? "The account name must start with a letter."
        : name[^1] == '-' ? "The account name must not end with a hyphen."
        : null;

    public static bool TryTime(string text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>The hours a week the plan stays on its higher tier.</summary>
    public static double HoursUp(IEnumerable<DayOfWeek> days, TimeOnly up, TimeOnly down)
    {
        var perDay = (down.ToTimeSpan() - up.ToTimeSpan()).TotalHours;
        if (perDay < 0)
        {
            perDay += 24;
        }

        return days.Distinct().Count() * perDay;
    }

    private void UpdateCost()
    {
        if (!TryTime(UpTime, out var up) || !TryTime(DownTime, out var down) || Days is null)
        {
            CostNotice = "";
            return;
        }

        var hours = HoursUp(Days.Where(d => d.IsSelected).Select(d => d.Day), up, down);
        var always = SelectedDown.Tier is "Free" or "Shared";
        CostNotice = always
            ? $"This keeps the plan on {SelectedUp.Label} for about {Format.Number(hours)} of 168 hours a week. On {SelectedDown.Sku} all the time it costs nothing extra, so this adds cost."
            : $"This keeps the plan on {SelectedUp.Label} for about {Format.Number(hours)} of 168 hours a week, and on {SelectedDown.Label} for the rest.";
    }

    /// <summary>What step 1 still needs, or null.</summary>
    public string? ApplicationProblem()
    {
        if (_read is null)
        {
            return "The app has not been read yet.";
        }

        if (_appsOnPlan.Any(a => !a.ResourceGroup.Equals(PlanGroup, StringComparison.OrdinalIgnoreCase)))
        {
            return "The plan and its apps are in different resource groups. The runbook does not handle that yet.";
        }

        if (SelectedAccount.IsNew)
        {
            if (AccountNameProblem(NewName) is { } name)
            {
                return name;
            }

            if (string.IsNullOrWhiteSpace(NewResourceGroup))
            {
                return "Pick the resource group for the new account.";
            }

            if (string.IsNullOrWhiteSpace(NewLocation))
            {
                return "Pick the region of the new account.";
            }
        }

        return null;
    }

    /// <summary>What step 2 still needs, or null.</summary>
    public string? ScheduleProblem()
    {
        if (UsesNewSchedule)
        {
            if (!CanCreateNewSchedule)
            {
                return ScheduleLimitProblem;
            }

            if (string.IsNullOrWhiteSpace(ScheduleName))
            {
                return "Name the schedule.";
            }

            if (!ScheduleName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                return "Use letters, digits, - and _ in the schedule name.";
            }

            if (!Days.Any(d => d.IsSelected))
            {
                return "Pick at least one day.";
            }

            if (!TryTime(UpTime, out var up) || !TryTime(DownTime, out var down))
            {
                return "Write the times as hours and minutes, such as 07:00.";
            }

            if (up == down)
            {
                return "Scaling up and down at the same time does nothing.";
            }

            try
            {
                _ = TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
            }
            catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return $"Windows does not know the time zone '{TimeZone}'.";
            }
        }
        else if (SelectedExisting is null)
        {
            return "Pick a schedule.";
        }

        if (!int.TryParse(Instances, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1)
        {
            return "The number of instances must be 1 or more.";
        }

        return SelectedUp.Sku == SelectedDown.Sku ? "The tiers during and outside hours must differ." : null;
    }

    private string PlanGroup => AppServices.PlanParts(_app)?.Group ?? _app.ResourceGroup;

    public SetupRequest BuildRequest()
    {
        var account = SelectedAccount.Existing?.Reference.Account;
        var target = account is not null
            ? new AutomationTarget(account.SubscriptionId, account.ResourceGroup, account.Name, "")
            : new AutomationTarget(_app.SubscriptionId, NewResourceGroup.Trim(), NewName.Trim(), NewLocation.Trim());

        ScheduleRequest schedule;
        if (UsesNewSchedule)
        {
            TryTime(UpTime, out var up);
            TryTime(DownTime, out var down);
            schedule = new ScheduleRequest(
                ScheduleName.Trim(), true, [.. Days.Where(d => d.IsSelected).Select(d => d.Day)], up, down, TimeZone.Trim());
        }
        else
        {
            var group = SelectedAccount.Existing!.Schedules;
            var existing = ScheduleGroup.From(group).First(g => g.Name == SelectedExisting!.Name);
            schedule = new ScheduleRequest(
                existing.Name, false, [], TimeOnly.FromTimeSpan(existing.Up!.TimeOfDay ?? TimeSpan.Zero),
                TimeOnly.FromTimeSpan(existing.Down!.TimeOfDay ?? TimeSpan.Zero), existing.Up.TimeZone);
        }

        var sites = _appsOnPlan.Select(a => new SiteEntry(a.Name, AlwaysOn)).ToList();
        var plan = AppServices.PlanParts(_app);
        return new SetupRequest(
            plan?.Subscription ?? _app.SubscriptionId,
            plan?.Group ?? _app.ResourceGroup,
            plan?.Plan ?? _app.PlanName,
            [.. _appsOnPlan.Select(a => a.Name)],
            sites,
            target,
            schedule,
            new TierEntry(SelectedUp.Sku, SelectedUp.Tier, int.Parse(Instances, CultureInfo.InvariantCulture)),
            new TierEntry(SelectedDown.Sku, SelectedDown.Tier),
            SelectedOther.Value,
            IsMoving);
    }

    // ---- moving between steps

    [RelayCommand]
    private void Cancel() => _navigator.Back();

    [RelayCommand]
    private void GoBack()
    {
        Problem = "";
        if (Step > 0)
        {
            Step--;
        }
    }

    [RelayCommand]
    private async Task GoNextAsync()
    {
        Problem = "";
        switch (Step)
        {
            case 0:
                Problem = ApplicationProblem() ?? "";
                if (Problem.Length == 0)
                {
                    Step = 1;
                }

                break;
            case 1:
                Problem = ScheduleProblem() ?? "";
                if (Problem.Length == 0)
                {
                    Step = 2;
                    await BuildReviewAsync();
                }

                break;
            case 2:
                if (_confirmation is not null)
                {
                    Step = 3;

                    // A schedule that exists already stays as it is: nothing to switch on after the tests.
                    NeedsSchedule = _confirmation.Plan.Changes.Any(c => c.Kind == ChangeKind.Schedule && c.State == ChangeState.Create);
                }

                break;
        }
    }

    private async Task BuildReviewAsync()
    {
        Rows.Clear();
        Blockers.Clear();
        _confirmation = null;
        IsBusy = true;
        Status = "Reading what already exists in Azure…";
        try
        {
            var request = BuildRequest();
            var automationSubscription = SubscriptionFor(request.Automation.SubscriptionId);
            var state = await Task.Run(() => _state.ReadAsync(request, _subscription, automationSubscription));
            var plan = SetupPlanner.Build(request, state);

            foreach (var change in plan.Changes)
            {
                Rows.Add(new ChangeRow(change));
            }

            foreach (var blocker in plan.Blockers)
            {
                Blockers.Add(blocker);
            }

            CostText = CostNotice;
            if (plan.CanApply)
            {
                _confirmation = SetupConfirmation.Confirm(plan);
            }
        }
        catch (Exception error) when (error is SetupStateException || CloudErrors.IsExpected(error))
        {
            _log.LogWarning(error, "The setup could not read Azure");
            Blockers.Add(error is SetupStateException ? error.Message : $"Azure could not be read: {CloudErrors.Explain(error)}");
        }
        finally
        {
            Status = "";
            IsBusy = false;
            OnPropertyChanged(string.Empty);
        }
    }

    private SubscriptionInfo SubscriptionFor(string id) =>
        _automation.Accounts.Select(a => a.Reference.Subscription).FirstOrDefault(s => s.Id == id) ?? _subscription;

    // ---- apply and test

    [RelayCommand]
    private async Task ApplyChangesAsync()
    {
        if (_confirmation is not { } confirmation)
        {
            return;
        }

        var writes = confirmation.Plan.Now.Where(c => c.WritesAzure).ToList();
        var lines = string.Join(Environment.NewLine, writes.Select(c => $"• {new ChangeRow(c).Title}"));
        if (!_confirm.Confirm(
                "Apply changes in Azure?",
                $"This changes Azure for {_app.PlanName} ({_subscription.Name}):{Environment.NewLine}{lines}{Environment.NewLine}{Environment.NewLine}"
                + "Nothing is scheduled yet."))
        {
            return;
        }

        IsBusy = true;
        Log.Clear();
        var request = confirmation.Plan.Request;
        // Reports arrive from another thread: they are shown as they come and all of them
        // are applied again at the end, so the last state shown is always the final one.
        var reports = new System.Collections.Concurrent.ConcurrentQueue<SetupProgress>();
        var progress = new Progress<SetupProgress>(Show);
        try
        {
            var outcome = await Task.Run(() => _applier.ApplyAsync(
                confirmation, _subscription, SubscriptionFor(request.Automation.SubscriptionId), new Recorder(reports, progress)));
            foreach (var report in reports)
            {
                Show(report);
            }

            Applied = outcome.Succeeded;
            if (outcome.Succeeded && !NeedsSchedule)
            {
                ScheduleDone = true;
                ScheduleResult = "The schedule already exists and is not changed.";
            }

            // A step that failed may still have written the ones before it.
            ReportChange();
            Status = outcome.Succeeded
                ? (NeedsSchedule ? "The changes are in place; the schedule was created switched off. Next, test the scaling." : "The changes are in place. Next, test the scaling.")
                : $"Stopped: {outcome.Message}";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(string.Empty);
        }
    }

    private void Show(SetupProgress p)
    {
        var row = Rows.FirstOrDefault(r => r.Change == p.Change);
        if (row is null)
        {
            return;
        }

        row.Result = p.Status switch { StepStatus.Running => "Working…", StepStatus.Done => "Done", _ => p.Message };
        row.ResultState = p.Status switch { StepStatus.Done => CheckState.Ok, StepStatus.Failed => CheckState.Attention, _ => CheckState.Info };
    }

    private sealed class Recorder(System.Collections.Concurrent.ConcurrentQueue<SetupProgress> into, IProgress<SetupProgress> inner)
        : IProgress<SetupProgress>
    {
        public void Report(SetupProgress value)
        {
            into.Enqueue(value);
            inner.Report(value);
        }
    }

    [RelayCommand]
    private Task TestUpAsync() => TestAsync("Up");

    [RelayCommand]
    private Task TestDownAsync() => TestAsync("Down");

    private async Task TestAsync(string direction)
    {
        if (_confirmation is not { } confirmation)
        {
            return;
        }

        var target = direction == "Up" ? confirmation.Plan.Request.Up : confirmation.Plan.Request.Down;
        if (!_confirm.Confirm(
                $"Test scale {direction.ToLowerInvariant()}?",
                $"This runs the runbook once and really changes {_app.PlanName}: it goes to {target.Sku}"
                + (direction == "Up" && AlwaysOn ? ", and Always On is turned on." : ".")
                + $"{Environment.NewLine}{Environment.NewLine}The plan stays on {target.Sku} until the next change."))
        {
            return;
        }

        IsBusy = true;
        var line = direction == "Up" ? "UpResult" : "DownResult";
        var both = false;
        SetResult(direction, "Running the runbook… this takes a minute or two.");
        try
        {
            var request = confirmation.Plan.Request;
            var result = await Task.Run(() => _applier.RunTestAsync(
                confirmation.Plan, SubscriptionFor(request.Automation.SubscriptionId), direction));
            SetResult(direction, result.Passed
                ? $"Passed: {result.Result}, {result.Before} to {result.After}."
                : $"Did not pass ({result.Status}{(result.Result.Length > 0 ? $", {result.Result}" : "")}): {result.Reason}");
            if (direction == "Up")
            {
                UpPassed = result.Passed;
            }
            else
            {
                DownPassed = result.Passed;
            }

            // The test really scaled the plan.
            ReportChange();
            both = UpPassed && DownPassed;
        }
        catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
        {
            _log.LogWarning(error, "The {Direction} test failed", line);
            SetResult(direction, $"The test could not run: {(error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error))}");
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(string.Empty);
        }

        if (both)
        {
            await AfterTestsAsync();
        }
    }

    private void SetResult(string direction, string text)
    {
        if (direction == "Up")
        {
            UpResult = text;
        }
        else
        {
            DownResult = text;
        }
    }

    /// <summary>
    /// What follows two passed tests: the schedule, created off with the other changes, is switched
    /// on if the box is ticked and the person agrees. Either way the setup is then complete.
    /// </summary>
    public async Task AfterTestsAsync()
    {
        if (_confirmation is not { } confirmation || ScheduleDone)
        {
            return;
        }

        var schedule = confirmation.Plan.Request.Schedule;
        const string Off = "The schedule is off. Switch it on with Enable on the Resources screen.";
        if (!NeedsSchedule || !SwitchOn)
        {
            ScheduleDone = true;
            ScheduleResult = NeedsSchedule ? Off : "The schedule already exists and is not changed.";
            return;
        }

        var up = schedule.UpTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        var down = schedule.DownTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (!_confirm.Confirm(
                "Switch the schedule on?",
                $"Both tests passed. From now on {_app.PlanName} scales up at {up} and down at {down} ({schedule.TimeZone}) on the schedule '{schedule.Name}'."
                + $"{Environment.NewLine}{Environment.NewLine}{CostNotice}"))
        {
            ScheduleDone = true;
            ScheduleResult = Off;
            return;
        }

        IsBusy = true;
        try
        {
            var request = confirmation.Plan.Request;
            var outcome = await Task.Run(() => _applier.SwitchScheduleOnAsync(
                confirmation, SubscriptionFor(request.Automation.SubscriptionId)));
            ScheduleDone = outcome.Succeeded;
            ReportChange();
            ScheduleResult = outcome.Succeeded
                ? "The schedule is on. Check the first runs on the Schedules screen."
                : $"Stopped: {outcome.Message}. The schedule stays off; switch it on with Enable on the Resources screen.";
            if (!outcome.Succeeded)
            {
                // The setup itself is complete: only the switch failed.
                ScheduleDone = true;
            }
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(string.Empty);
        }
    }

    [RelayCommand]
    private void Done() => _navigator.Back();
}

public interface ISetupPages
{
    /// <param name="managed">Set when the plan is already scheduled: the setup then edits it.</param>
    SetupViewModel For(AppServiceInfo app, ManagedSetup? managed = null);
}

/// <summary>Builds the Setup screen of one app.</summary>
public sealed class SetupPages(
    InventoryStore inventory,
    IResourceDetailsReader details,
    AutomationStore automation,
    ISetupStateReader state,
    SetupApplier applier,
    IConfirmService confirm,
    INavigator navigator,
    ILoggerFactory loggers,
    IPlaceReader places,
    ISettingsService settings) : ISetupPages
{
    public SetupViewModel For(AppServiceInfo app, ManagedSetup? managed = null)
    {
        var subscription = inventory.Subscriptions.FirstOrDefault(s => s.Id == app.SubscriptionId)
            ?? throw new InvalidOperationException("The subscription of the app is not signed in.");

        // Every app on the plan goes into the setup: the tier belongs to the plan.
        var onPlan = inventory.Inventories
            .SelectMany(i => i.Apps)
            .Where(a => app.PlanId.Length > 0 && string.Equals(a.PlanId, app.PlanId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var model = new SetupViewModel(
            app,
            onPlan.Count > 0 ? onPlan : [app],
            subscription,
            details,
            automation,
            state,
            applier,
            confirm,
            navigator,
            loggers.CreateLogger<SetupViewModel>(),
            managed,
            places,
            settings);

        // What the setup writes shows up in Resources without a manual refresh.
        model.AzureChanged += (_, _) => _ = inventory.RestartAsync();
        return model;
    }
}
