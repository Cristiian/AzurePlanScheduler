using CommunityToolkit.Mvvm.ComponentModel;

namespace Scaler.Wpf.ViewModels;

/// <summary>A screen reached from the side menu.</summary>
public abstract class PageViewModel(string title) : ObservableObject
{
    public string Title { get; } = title;

    public override string ToString() => Title;
}

/// <summary>A screen whose content arrives in a later phase.</summary>
public abstract class PlaceholderViewModel(string title, string emptyTitle, string emptyDetail) : PageViewModel(title)
{
    public string EmptyTitle { get; } = emptyTitle;

    public string EmptyDetail { get; } = emptyDetail;
}

public sealed class SchedulesViewModel() : PlaceholderViewModel(
    "Schedules",
    "No schedules yet",
    "Schedules and the resources that follow them will be listed here.");

public sealed class AlertsViewModel() : PlaceholderViewModel(
    "Alerts",
    "No alerts yet",
    "Email per resource and backup alerts will be managed here.");

public sealed class UsageViewModel() : PlaceholderViewModel(
    "Usage and limits",
    "No usage yet",
    "Job minutes and limits will be shown here.");
