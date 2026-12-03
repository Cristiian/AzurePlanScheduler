using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Core.Setup;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

public sealed record ScheduleAccountChoice(string Label, AutomationDetails Account)
{
    public override string ToString() => Label;
}

/// <summary>
/// Makes a schedule with no plan yet, in an account that has the app's runbook. It is created
/// switched off: a plan is added first (Set up on an app, or Reconfigure) and then it is switched on.
/// </summary>
public sealed partial class ScheduleNewViewModel : PageViewModel
{
    private readonly IScheduleCreator _creator;
    private readonly AutomationStore _automation;
    private readonly IConfirmService _confirm;
    private readonly INavigator _navigator;
    private readonly ILogger _log;
    private readonly ISettingsService? _settings;

    public ScheduleNewViewModel(
        AutomationStore automation,
        IScheduleCreator creator,
        IConfirmService confirm,
        INavigator navigator,
        ILogger log,
        ISettingsService? settings = null)
        : base("New schedule")
    {
        _settings = settings;
        _automation = automation;
        _creator = creator;
        _confirm = confirm;
        _navigator = navigator;
        _log = log;

        var usable = automation.Accounts
            .Where(ScheduleCreator.HasRunbook)
            .OrderBy(a => a.Reference.Account.Name, StringComparer.OrdinalIgnoreCase)
            .Select(a => new ScheduleAccountChoice($"{a.Reference.Account.Name} · {a.Reference.Subscription.Name}", a))
            .ToList();
        Accounts = usable;
        // An account with room first, so the screen opens on one that can take the schedule.
        _selectedAccount = usable.FirstOrDefault(c => LimitProblem(c.Account) is null) ?? usable.FirstOrDefault();
        var without = automation.Accounts.Count - usable.Count;
        Note = usable.Count == 0
            ? "No Automation account has the app's runbook yet. Set up an app first (Set up on the Resources screen): that creates the account's runbook."
            : without > 0
                ? $"{without} other account(s) are not offered: they do not have the app's runbook yet."
                : "";

        _name = "weekday";
        Days = [.. new[]
        {
            DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
            DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
        }.Select(d => new DayChoice(d, d is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))];
    }

    public IReadOnlyList<ScheduleAccountChoice> Accounts { get; }

    public IReadOnlyList<DayChoice> Days { get; }

    /// <summary>Why some accounts are missing, or why none is offered.</summary>
    public string Note { get; }

    public bool HasNote => Note.Length > 0;

    // A list the window refreshes answers with an empty choice: keep the old one.
    private ScheduleAccountChoice? _selectedAccount;

    public ScheduleAccountChoice? SelectedAccount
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
                OnPropertyChanged(nameof(LimitText));
                OnPropertyChanged(nameof(CanSave));
            }
        }
    }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string _upTime = "07:00";

    [ObservableProperty]
    private string _downTime = "21:00";

    [ObservableProperty]
    private string _timeZone = "America/Mexico_City";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    private string _problem = "";

    public bool HasProblem => Problem.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(IsWorking))]
    private bool _isBusy;

    /// <summary>What the progress bar watches.</summary>
    public bool IsWorking => IsBusy;

    public bool CanSave => !IsBusy && SelectedAccount is not null && LimitProblem(SelectedAccount.Account) is null;

    /// <summary>How full the chosen account is, or why it cannot take a schedule.</summary>
    public string LimitText => SelectedAccount is not { Account: var account }
        ? ""
        : LimitProblem(account)
          ?? $"{ScheduleLimits.Used(account)} of {Maximum(account)} schedules used in this account.";

    private int Maximum(AutomationDetails account) =>
        _settings?.Current.LimitsFor(account.Reference.Id).MaxSchedules ?? AutomationLimits.DefaultMaximum;

    private string? LimitProblem(AutomationDetails account) => ScheduleLimits.Problem(account, Maximum(account));

    /// <summary>What is wrong with the values, or null.</summary>
    public string? Check(out ScheduleEdit? edit)
    {
        edit = null;
        if (SelectedAccount is null)
        {
            return "No account can take a schedule yet.";
        }

        if (LimitProblem(SelectedAccount.Account) is { } full)
        {
            return full;
        }

        if (!SetupViewModel.TryTime(UpTime, out var up) || !SetupViewModel.TryTime(DownTime, out var down))
        {
            return "Write the times as hours and minutes, such as 07:00.";
        }

        var candidate = new ScheduleEdit([.. Days.Where(d => d.IsSelected).Select(d => d.Day)], up, down, TimeZone.Trim(), false);
        if (ScheduleCreator.Problem(SelectedAccount.Account, Name.Trim(), candidate) is { } problem)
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
        if (edit is null || SelectedAccount is null)
        {
            return;
        }

        var name = Name.Trim();
        var account = SelectedAccount.Account;
        if (!_confirm.Confirm(
                "Create the schedule?",
                $"This creates {name}-up and {name}-down in {account.Reference.Account.Name} and links them to {SetupPlanner.RunbookName}: "
                + $"scale up {edit.UpTime:HH\\:mm}, scale down {edit.DownTime:HH\\:mm} ({edit.TimeZone}), "
                + $"{string.Join(", ", edit.Days.Select(d => d.ToString()[..3]))}."
                + $"{Environment.NewLine}{Environment.NewLine}It is created switched off, and it cannot be switched on until a plan is on it."))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await Task.Run(() => _creator.CreateAsync(account, name, edit));
            await _automation.RefreshAsync();
            _navigator.Back();
        }
        catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
        {
            _log.LogWarning(error, "The schedule could not be created");
            Problem = "The schedule could not be created: "
                + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error));
        }
        finally
        {
            IsBusy = false;
        }
    }
}
