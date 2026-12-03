using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Core.Setup;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

public sealed record ResultsChoice(AlertResults Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The backup alert of an Automation account: on or off, which job results it sends and to
/// whom. Without an alert yet, the same screen makes one.
/// </summary>
public sealed partial class AlertEditViewModel : PageViewModel
{
    private const string OffWarning = "With this backup alert off, you may get no email when a run fails.";

    private readonly AutomationDetails _account;
    private readonly AlertInfo? _alert;
    private readonly IAlertEditor _editor;
    private readonly AutomationStore _automation;
    private readonly IConfirmService _confirm;
    private readonly INavigator _navigator;
    private readonly ILogger _log;

    public AlertEditViewModel(
        AutomationDetails account,
        AlertInfo? alert,
        IAlertEditor editor,
        AutomationStore automation,
        IConfirmService confirm,
        INavigator navigator,
        ILogger log)
        : base(alert is null ? "New backup alert" : $"Edit alert {alert.Name}")
    {
        _account = account;
        _alert = alert;
        _editor = editor;
        _automation = automation;
        _confirm = confirm;
        _navigator = navigator;
        _log = log;

        var current = alert is null ? new AlertSettings(true, AlertResults.Failures, []) : AlertRules.Of(alert);
        var choices = new List<ResultsChoice>
        {
            new(AlertResults.Failures, AlertRules.Name(AlertResults.Failures)),
            new(AlertResults.All, AlertRules.Name(AlertResults.All)),
        };
        if (current.Results == AlertResults.Other)
        {
            choices.Add(new ResultsChoice(AlertResults.Other, $"{AlertRules.Name(AlertResults.Other)}: {string.Join(", ", alert!.Statuses)}"));
        }

        Choices = choices;
        _selected = choices.First(c => c.Value == current.Results);
        _enabled = current.Enabled;
        _recipients = string.Join(Environment.NewLine, current.Recipients);

        Facts =
        [
            new("Automation account", $"{account.Reference.Account.Name} ({account.Reference.Subscription.User})"),
            new("Alert rule", alert?.Name ?? AlertEditor.RuleName(account)),
        ];
    }

    public IReadOnlyList<Fact> Facts { get; }

    public IReadOnlyList<ResultsChoice> Choices { get; }

    public bool IsNew => _alert is null;

    /// <summary>False when the rule notifies several groups, or none: then only the portal can say who.</summary>
    public bool CanChangeRecipients => _alert is null || _alert.ActionGroups.Count == 1;

    private ResultsChoice _selected;

    public ResultsChoice Selected
    {
        get => _selected;
        set
        {
            if (value is null)
            {
                OnPropertyChanged();
            }
            else
            {
                SetProperty(ref _selected, value);
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Warning), nameof(HasWarning))]
    private bool _enabled;

    [ObservableProperty]
    private string _recipients;

    /// <summary>Who else the recipients belong to.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Warning), nameof(HasWarning))]
    private string _sharedNote = "";

    public string Warning => string.Join(" ", new[] { Enabled ? "" : OffWarning, SharedNote }.Where(t => t.Length > 0));

    public bool HasWarning => Warning.Length > 0;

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

    public override async Task ShownAsync()
    {
        if (_alert is null)
        {
            return;
        }

        if (!CanChangeRecipients)
        {
            SharedNote = "This alert notifies no single action group. Change who gets it in the portal.";
            return;
        }

        try
        {
            var others = await Task.Run(() => _editor.SharedWithAsync(_account, _alert));
            SharedNote = others.Count == 0
                ? ""
                : $"The recipients are shared: changing them also changes who gets {string.Join(", ", others)}.";
        }
        catch (Exception error) when (CloudErrors.IsExpected(error))
        {
            _log.LogWarning(error, "Other alerts could not be read");
            SharedNote = "Whether other alerts share these recipients could not be read.";
        }
    }

    [RelayCommand]
    private void Cancel() => _navigator.Back();

    [RelayCommand]
    private async Task SaveAsync()
    {
        var addresses = AlertRules.Addresses(Recipients);
        var next = new AlertSettings(Enabled, Selected.Value, addresses);
        Problem = CanChangeRecipients ? AlertRules.Problem(next) ?? "" : "";
        if (Problem.Length > 0)
        {
            return;
        }

        string message;
        if (_alert is null)
        {
            message = $"This creates the alert {AlertEditor.RuleName(_account)} and the action group {AlertEditor.GroupName(_account)} "
                + $"for {_account.Reference.Account.Name}: {AlertRules.Name(next.Results).ToLowerInvariant()}, to {string.Join(", ", next.Recipients)}, "
                + $"{(next.Enabled ? "switched on" : "switched off")}. Azure may charge for alert rules beyond the free allowance."
                + $"{Environment.NewLine}{Environment.NewLine}{AlertRules.HowToVerify}";
        }
        else
        {
            var old = AlertRules.Of(_alert);
            if (!CanChangeRecipients)
            {
                next = next with { Recipients = old.Recipients };
            }

            var changes = AlertRules.Changes(old, next);
            if (changes.Count == 0)
            {
                Problem = "Nothing was changed.";
                return;
            }

            message = $"This changes the alert {_alert.Name} of {_account.Reference.Account.Name}:{Environment.NewLine}"
                + string.Join(Environment.NewLine, changes.Select(c => $"• {c}"));
            if (!AlertRules.SameAddresses(old.Recipients, next.Recipients) && SharedNote.Length > 0)
            {
                message += $"{Environment.NewLine}{Environment.NewLine}{SharedNote}";
            }

            if (next.Recipients.Except(old.Recipients, StringComparer.OrdinalIgnoreCase).Any())
            {
                message += $"{Environment.NewLine}{Environment.NewLine}{AlertRules.HowToVerify}";
            }

            if (old.Enabled && !next.Enabled)
            {
                message += $"{Environment.NewLine}{Environment.NewLine}{OffWarning}";
            }
        }

        if (!_confirm.Confirm(_alert is null ? "Create the alert?" : "Change the alert?", message))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await Task.Run(() => _alert is null ? _editor.CreateAsync(_account, next) : _editor.SaveAsync(_account, _alert, next));
            await _automation.RefreshAsync();
            _navigator.Back();
        }
        catch (Exception error) when (CloudErrors.IsExpected(error) || error is InvalidOperationException)
        {
            _log.LogWarning(error, "The alert could not be saved");
            Problem = "The alert could not be saved: "
                + (error is ArmRequestException or InvalidOperationException ? error.Message : CloudErrors.Explain(error));
        }
        finally
        {
            IsBusy = false;
        }
    }
}
