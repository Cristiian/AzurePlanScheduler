using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Scaler.Wpf.ViewModels;

public enum CheckState
{
    Ok,
    Attention,
    Info,
}

public sealed record Fact(string Label, string Value);

public sealed record Check(string Title, string Result, CheckState State);

/// <summary>One card of a screen: named values, results and a note.</summary>
/// <param name="Command">An action on the card, such as Edit, with its label in <paramref name="CommandText"/>.</param>
public sealed record DetailSection(
    string Title,
    IReadOnlyList<Fact> Facts,
    IReadOnlyList<Check> Checks,
    string? Note = null,
    System.Windows.Input.ICommand? Command = null,
    string? CommandText = null,
    System.Windows.Input.ICommand? SecondCommand = null,
    string? SecondCommandText = null)
{
    public bool HasCommand => Command is not null;

    public bool HasSecondCommand => SecondCommand is not null;
}

/// <summary>A button of a screen that changes Azure, with what it asks before and says meanwhile.</summary>
/// <param name="Run">Does it; returns why it could not, or null.</param>
/// <param name="Enabled">False when it would change nothing; <paramref name="Hint"/> then says why.</param>
public sealed record PageAction(
    string Text,
    string Title,
    string Message,
    string Working,
    Func<Task<string?>> Run,
    string? Hint = null,
    bool Enabled = true);

/// <summary>A screen made of cards that are read from Azure.</summary>
public abstract partial class SectionsPageViewModel(string title) : PageViewModel(title)
{
    /// <summary>A button next to Refresh, such as New schedule; none by default.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToolbarCommand))]
    private System.Windows.Input.ICommand? _toolbarCommand;

    [ObservableProperty]
    private string _toolbarText = "";

    /// <summary>Why the toolbar button is off, or what it does.</summary>
    [ObservableProperty]
    private string? _toolbarHint;

    public bool HasToolbarCommand => ToolbarCommand is not null;

    /// <summary>True while the screen is changing Azure; its buttons are off until it ends.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isWorking;

    /// <summary>What is being done, shown while it is.</summary>
    [ObservableProperty]
    private string _workingText = "";

    public bool IsIdle => !IsWorking;

    [ObservableProperty]
    private IReadOnlyList<PageAction> _actions = [];

    /// <summary>What asks before an action runs; a screen without it runs none.</summary>
    protected Services.IConfirmService? Asks { get; set; }

    [RelayCommand]
    private async Task RunActionAsync(PageAction action)
    {
        if (IsWorking || !action.Enabled || Asks is null || !Asks.Confirm(action.Title, action.Message))
        {
            return;
        }

        WorkingText = action.Working;
        IsWorking = true;
        try
        {
            string? problem;
            try
            {
                problem = await action.Run();
            }
            catch (Exception error) when (Core.Cloud.CloudErrors.IsExpected(error) || error is InvalidOperationException)
            {
                problem = error is Core.Cloud.ArmRequestException or InvalidOperationException
                    ? error.Message
                    : Core.Cloud.CloudErrors.Explain(error);
            }

            // The screen shows what Azure says now, whatever happened.
            await ReloadAsync();
            if (problem is not null)
            {
                Problems = [$"{action.Text}: {problem}", .. Problems];
            }
        }
        finally
        {
            IsWorking = false;
            WorkingText = "";
        }
    }

    [ObservableProperty]
    private IReadOnlyList<DetailSection> _sections = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _status = "Not read yet";

    /// <summary>Shown while there is no card.</summary>
    [ObservableProperty]
    private string _emptyText = "Not read yet.";

    [ObservableProperty]
    private IReadOnlyList<string> _problems = [];

    protected abstract Task ReloadAsync();

    [RelayCommand]
    private Task RefreshAsync() => ReloadAsync();
}
