using Scaler.Wpf.ViewModels;

namespace Scaler.Wpf.Services;

/// <summary>Lets a screen ask for another one without knowing the main window.</summary>
public interface INavigator
{
    event EventHandler<PageViewModel>? PageRequested;

    event EventHandler? SignInRequested;

    event EventHandler? BackRequested;

    void Open(PageViewModel page);

    void OpenSignIn();

    void Back();
}

public sealed class Navigator : INavigator
{
    public event EventHandler<PageViewModel>? PageRequested;

    public event EventHandler? SignInRequested;

    public event EventHandler? BackRequested;

    public void Open(PageViewModel page) => PageRequested?.Invoke(this, page);

    public void OpenSignIn() => SignInRequested?.Invoke(this, EventArgs.Empty);

    public void Back() => BackRequested?.Invoke(this, EventArgs.Empty);
}
