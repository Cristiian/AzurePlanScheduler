using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <summary>
/// Changes the days, times, time zone and on/off state of one schedule of the app. Every
/// plan on the schedule follows the change, so they are listed before it is saved.
/// </summary>
public sealed partial class ScheduleEditViewModel : PageViewModel
{
    private readonly AutomationDetails _account;
    private readonly string _schedule;
    private readonly IScheduleEditor _editor;
    private readonly AutomationStore _automation;
    private readonly IConfirmService _confirm;
    private readonly INavigator _navigator;
    private readonly ILogger _log;
    private readonly bool _wasOn;

    public ScheduleEditViewModel(
        AutomationDetails account,
        string schedule,
        IScheduleEditor editor,
        AutomationStore automation,
        IConfirmService confirm,
        INavigator navigator,
        ILogger log)
        : base($"Edit {schedule}")
    {
        _account = account;
        _schedule = schedule;
        _editor = editor;
        _automation = automation;
        _confirm = confirm;
        _navigator = navigator;
        _log = log;

        var group = ScheduleGroup.From(account.Schedules).First(g => g.Name.Equals(schedule, StringComparison.OrdinalIgnoreCase));
        var up = group.Up!;
        var down = group.Down!;
        var days = up.Days
            .Select(d => Enum.TryParse<DayOfWeek>(d, true, out var day) ? (DayOfWeek?)day : null)
            .OfType<DayOfWeek>()
            .ToHashSet();
        Days = [.. new[]
        {
            DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
            DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
        }.Select(d => new DayChoice(d, days.Contains(d)))];
        _upTime = Format.Clock(up.TimeOfDay);
        _downTime = Format.Clock(down.TimeOfDay);
        _timeZone = up.TimeZone;
        _enabled = up.Enabled && down.Enabled;
        _wasOn = _enabled;

        Facts =
        [
            new("Schedule", schedule),
            new("Automation account", $"{account.Reference.Account.Name} ({account.Reference.Subscription.User})"),
        ];
        Plans = [.. account.Managed
            .Where(m => m.Version == 2 && m.Entry is not null && m.Schedule.Equals(schedule, StringComparison.OrdinalIgnoreCase))
            .Select(m => $"{m.Entry!.Plan} ({string.Join(", ", m.Entry.Sites.Select(s => s.Name))})")];
    }

    public IReadOnlyList<Fact> Facts { get; }

    public IReadOnlyList<string> Plans { get; }

    public IReadOnlyList<DayChoice> Days { get; }

    [ObservableProperty]
    private string _upTime;

    [ObservableProperty]
    private string _downTime;

    [ObservableProperty]
    private string _timeZone;

    [ObservableProperty]
    private bool _enabled;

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

    /// <summary>What is wrong with the values, or null.</summary>
    public string? Check(out ScheduleEdit? edit)
    {
        edit = null;
        if (!SetupViewModel.TryTime(UpTime, out var up) || !SetupViewModel.TryTime(DownTime, out var down))
        {
            return "Write the times as hours and minutes, such as 07:00.";
        }

        var candidate = new ScheduleEdit([.. Days.Where(d => d.IsSelected).Select(d => d.Day)], up, down, TimeZone.Trim(), Enabled);
        if (ScheduleEditor.Problem(candidate) is { } problem)
        {
            return problem;
        }

        edit = candidate;
        return null;
    }

    [RelayCommand]
    private void Cancel() => _navigator.Back();

    [RelayCommand]
    private async Task SaveAsync()
    {
        Problem = Check(out var edit) ?? "";
        if (edit is null)
        {
            return;
        }

        var plans = Plans.Count == 0 ? "no plan the app knows of" : string.Join(", ", Plans);
        var message = $"The schedule '{_schedule}' in {_account.Reference.Account.Name} changes for every plan on it: {plans}.{Environment.NewLine}{Environment.NewLine}"
            + $"Scale up {edit.UpTime:HH\\:mm}, scale down {edit.DownTime:HH\\:mm} ({edit.TimeZone}), "
            + $"{string.Join(", ", edit.Days.Select(d => d.ToString()[..3]))}."
            + (_wasOn && !edit.Enabled
                ? $"{Environment.NewLine}{Environment.NewLine}Switching it off leaves the plans on the tier they have now: nothing scales them back down."
                : "");
        if (!_confirm.Confirm("Change the schedule?", message))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await Task.Run(() => _editor.SaveAsync(_account, _schedule, edit));
            await _automation.RefreshAsync();
            _navigator.Back();
        }
        catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
        {
            _log.LogWarning(error, "The schedule could not be saved");
            Problem = "The schedule could not be saved: "
                + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error));
        }
        finally
        {
            IsBusy = false;
        }
    }
}
