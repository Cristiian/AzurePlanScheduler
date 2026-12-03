using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

public sealed record FtpChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>The schedule a plan is on: what it will make of a change, and how to keep one.</summary>
public sealed record ScheduleContext(AutomationDetails Account, PlanEntry Entry, bool On, IPlanEntryEditor Editor);

/// <summary>
/// The tier and instance count of a plan and the settings of one app. Nothing is written until
/// the page has listed every change as old and new, naming the app and plan, and Save is
/// pressed under that list: it is the confirmation of this change.
/// </summary>
public sealed partial class SettingsEditViewModel : PageViewModel
{
    private static readonly IReadOnlyList<TierChoice> Known =
    [
        new("F1", "Free", "F1 Free"),
        new("B1", "Basic", "B1 Basic"),
        new("B2", "Basic", "B2 Basic"),
        new("B3", "Basic", "B3 Basic"),
        new("S1", "Standard", "S1 Standard"),
        new("S2", "Standard", "S2 Standard"),
        new("S3", "Standard", "S3 Standard"),
        new("P1v3", "PremiumV3", "P1v3 Premium"),
    ];

    private readonly AppServiceInfo _app;
    private readonly SubscriptionInfo _subscription;
    private readonly string _planId;
    private readonly string _siteId;
    private readonly EditableSettings _old;
    private readonly string? _schedule;
    private readonly ISettingsEditor _editor;
    private readonly INavigator _navigator;
    private readonly Func<Task> _readAgain;
    private readonly ILogger _log;
    private readonly ScheduleContext? _context;

    /// <param name="schedule">The schedule the plan is on, or null.</param>
    public SettingsEditViewModel(
        AppServiceInfo app,
        SubscriptionInfo subscription,
        string planId,
        string siteId,
        EditableSettings current,
        string? schedule,
        ISettingsEditor editor,
        INavigator navigator,
        Func<Task> readAgain,
        ILogger log,
        ScheduleContext? context = null)
        : base($"Settings of {app.Name}")
    {
        _context = context;
        _app = app;
        _subscription = subscription;
        _planId = planId;
        _siteId = siteId;
        _old = current;
        _schedule = schedule;
        _editor = editor;
        _navigator = navigator;
        _readAgain = readAgain;
        _log = log;

        // The tier the plan is on is always offered, so nothing changes by accident.
        var here = Known.FirstOrDefault(t => t.Sku.Equals(current.Sku, StringComparison.OrdinalIgnoreCase));
        Tiers = here is null ? [.. Known, new TierChoice(current.Sku, current.Tier, $"{current.Sku} {current.Tier}")] : Known;
        _selectedTier = Tiers.First(t => t.Sku.Equals(current.Sku, StringComparison.OrdinalIgnoreCase));
        _instances = current.Instances.ToString(CultureInfo.InvariantCulture);
        _alwaysOn = current.AlwaysOn;
        _httpsOnly = current.HttpsOnly;
        _selectedTls = current.MinimumTls;
        TlsChoices = new[] { "1.2", "1.3", current.MinimumTls }.Distinct().Where(v => v.Length > 0).Order(StringComparer.Ordinal).ToList();
        _http2 = current.Http2;
        _sessionAffinity = current.SessionAffinity;
        _healthCheckPath = current.HealthCheckPath;
        var ftp = new List<FtpChoice> { new("FtpsOnly", "FTPS only"), new("Disabled", "Disabled"), new("AllAllowed", "FTP and FTPS") };
        if (ftp.All(f => f.Value != current.FtpAccess))
        {
            ftp.Add(new FtpChoice(current.FtpAccess, current.FtpAccess));
        }

        FtpChoices = ftp;
        _selectedFtp = ftp.First(f => f.Value == current.FtpAccess);
    }

    public IReadOnlyList<TierChoice> Tiers { get; }

    public IReadOnlyList<string> TlsChoices { get; }

    public IReadOnlyList<FtpChoice> FtpChoices { get; }

    public string PlanName => _app.PlanName;

    public string PlanNote => _app.AppsOnPlan > 1
        ? $"The tier and instances belong to the plan: they change for its {_app.AppsOnPlan} apps."
        : "The tier and instances belong to the plan.";

    public string ScheduleNote => _schedule is null
        ? ""
        : $"The plan is on the schedule '{_schedule}'. While it is on, its next run sets the tier again.";

    public bool HasScheduleNote => ScheduleNote.Length > 0;

    private TierChoice _selectedTier;

    public TierChoice SelectedTier
    {
        get => _selectedTier;
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else if (SetProperty(ref _selectedTier, value))
            {
                // What the new tier does not offer is switched to what it allows.
                if (!SettingsRules.SupportsAlwaysOn(value.Tier))
                {
                    AlwaysOn = false;
                    Instances = "1";
                }

                OnPropertyChanged(nameof(CanAlwaysOn));
                OnPropertyChanged(nameof(AlwaysOnNote));
                OnPropertyChanged(nameof(CanChangeInstances));
            }
        }
    }

    public bool CanAlwaysOn => SettingsRules.SupportsAlwaysOn(SelectedTier.Tier);

    public bool CanChangeInstances => SettingsRules.MaximumInstances(SelectedTier.Tier) > 1;

    public string AlwaysOnNote => CanAlwaysOn ? "" : $"{SelectedTier.Sku} does not offer Always On.";

    [ObservableProperty]
    private string _instances;

    [ObservableProperty]
    private bool _alwaysOn;

    [ObservableProperty]
    private bool _httpsOnly;

    private string _selectedTls;

    public string SelectedTls
    {
        get => _selectedTls;
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else
            {
                SetProperty(ref _selectedTls, value);
            }
        }
    }

    [ObservableProperty]
    private bool _http2;

    [ObservableProperty]
    private bool _sessionAffinity;

    [ObservableProperty]
    private string _healthCheckPath;

    private FtpChoice _selectedFtp;

    public FtpChoice SelectedFtp
    {
        get => _selectedFtp;
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else
            {
                SetProperty(ref _selectedFtp, value);
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    private string _problem = "";

    public bool HasProblem => Problem.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(IsWorking))]
    private bool _isBusy;

    /// <summary>What the progress bar watches.</summary>
    public bool IsWorking => IsBusy;

    public bool CanSave => !IsBusy;

    /// <summary>What the fields hold, or why they cannot be saved.</summary>
    public string? Check(out EditableSettings? next)
    {
        next = null;
        if (!int.TryParse(Instances, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            return "The number of instances must be a whole number.";
        }

        var values = new EditableSettings(
            SelectedTier.Sku, SelectedTier.Tier, count, AlwaysOn, HttpsOnly, SelectedTls, Http2, SessionAffinity,
            HealthCheckPath.Trim(), SelectedFtp.Value);
        if (SettingsRules.Problem(values) is { } problem)
        {
            return problem;
        }

        next = values;
        return null;
    }

    [RelayCommand]
    private void Cancel() => _navigator.Back();

    /// <summary>The values under review: what Save writes, whatever the fields hold by then.</summary>
    private EditableSettings? _reviewed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing))]
    private bool _isReviewing;

    public bool IsEditing => !IsReviewing;

    [ObservableProperty]
    private IReadOnlyList<string> _changes = [];

    public string ReviewTitle => $"Changes to {_app.Name} and its plan {_app.PlanName} ({_subscription.Name})";

    /// <summary>What else the person should know before saving: cost, other apps, the schedule.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReviewNote))]
    private string _reviewNote = "";

    public bool HasReviewNote => ReviewNote.Length > 0;

    [RelayCommand]
    private void Review()
    {
        Problem = Check(out var next) ?? "";
        if (next is null)
        {
            return;
        }

        var changes = SettingsRules.Changes(_old, next);
        if (changes.Count == 0)
        {
            Problem = "Nothing was changed.";
            return;
        }

        _reviewed = next;
        Changes = changes;
        var planChanges = _old.Sku != next.Sku || _old.Instances != next.Instances;
        OffersKeep = planChanges && _context is not null && ScheduleOutlook.CanKeep(_context.Entry, next.Sku, next.Instances);
        KeepTier = false;
        KeepText = OffersKeep ? $"Use {next.Sku}{(next.Instances > 1 ? $" with {next.Instances} instances" : "")} during hours from now on" : "";
        Describe();
        IsReviewing = true;
    }

    /// <summary>True when the new tier or count could become what the schedule uses during hours.</summary>
    [ObservableProperty]
    private bool _offersKeep;

    [ObservableProperty]
    private bool _keepTier;

    [ObservableProperty]
    private string _keepText = "";

    partial void OnKeepTierChanged(bool value) => Describe();

    // The note under the list: what it costs, who it reaches and what the schedule will do next.
    private void Describe()
    {
        if (_reviewed is not { } next || (_old.Sku == next.Sku && _old.Instances == next.Instances))
        {
            ReviewNote = "";
            return;
        }

        var notes = new List<string> { "Changing the tier or the instances changes what the plan costs." };
        if (_app.AppsOnPlan > 1)
        {
            notes.Add($"It affects all {_app.AppsOnPlan} apps on the plan.");
        }

        if (_context is { } context)
        {
            notes.Add(KeepTier && OffersKeep
                ? $"The entry of the plan changes too: the schedule '{context.Entry.Schedule}' then scales up to {next.Sku} and down to {context.Entry.Down.Sku}."
                : ScheduleOutlook.Describe(context.Entry, context.On, next.Sku, next.Instances));
        }
        else if (HasScheduleNote)
        {
            notes.Add(ScheduleNote);
        }

        ReviewNote = string.Join(" ", notes);
    }

    [RelayCommand]
    private void BackToEditing()
    {
        _reviewed = null;
        IsReviewing = false;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy || !IsReviewing || _reviewed is not { } next)
        {
            return;
        }

        Problem = "";
        IsBusy = true;
        try
        {
            var result = await Task.Run(() => _editor.SaveAsync(_subscription, _planId, _siteId, _old, next));

            // The entry changes only once the plan really has the tier.
            if (result.Succeeded && KeepTier && OffersKeep && _context is { } context)
            {
                try
                {
                    await Task.Run(() => context.Editor.SetDuringHoursAsync(
                        context.Account, context.Entry.Key, new TierEntry(next.Sku, next.Tier, next.Instances)));
                }
                catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
                {
                    _log.LogWarning(error, "The entry of the plan could not be updated");
                    result = new ScaleResult(false, "The settings were saved, but the schedule's tier was not changed: "
                        + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error))
                        + " Use Reconfigure for it.");
                }
            }

            await _readAgain();
            if (result.Succeeded)
            {
                _navigator.Back();
            }
            else
            {
                Problem = result.Message;
                BackToEditing();
            }
        }
        catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
        {
            _log.LogWarning(error, "The settings could not be saved");
            Problem = "The settings could not be saved: "
                + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error));
            BackToEditing();
        }
        finally
        {
            IsBusy = false;
        }
    }
}
