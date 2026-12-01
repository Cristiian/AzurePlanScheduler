using CommunityToolkit.Mvvm.ComponentModel;

namespace Scaler.Wpf.ViewModels;

/// <summary>A screen: reached from the side menu, or opened from another screen.</summary>
public abstract class PageViewModel(string title) : ObservableObject
{
    public string Title { get; } = title;

    /// <summary>Called each time the screen is displayed.</summary>
    public virtual Task ShownAsync() => Task.CompletedTask;

    public override string ToString() => Title;
}
