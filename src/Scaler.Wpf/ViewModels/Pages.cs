using CommunityToolkit.Mvvm.ComponentModel;

namespace Scaler.Wpf.ViewModels;

/// <summary>A screen reached from the side menu. Each one gets its own content in later phases.</summary>
public abstract class PageViewModel(string title, string emptyTitle, string emptyDetail) : ObservableObject
{
    public string Title { get; } = title;

    public string EmptyTitle { get; } = emptyTitle;

    public string EmptyDetail { get; } = emptyDetail;

    public override string ToString() => Title;
}

public sealed class ResourcesViewModel() : PageViewModel(
    "Resources",
    "No resources yet",
    "App Services and databases will be listed here once sign-in is available.");

public sealed class SchedulesViewModel() : PageViewModel(
    "Schedules",
    "No schedules yet",
    "Schedules and the resources that follow them will be listed here.");

public sealed class AlertsViewModel() : PageViewModel(
    "Alerts",
    "No alerts yet",
    "Email per resource and backup alerts will be managed here.");

public sealed class UsageViewModel() : PageViewModel(
    "Usage and limits",
    "No usage yet",
    "Job minutes and limits will be shown here.");

public sealed class AccountsViewModel() : PageViewModel(
    "Accounts",
    "No accounts yet",
    "Signing in arrives in the next phase.");
