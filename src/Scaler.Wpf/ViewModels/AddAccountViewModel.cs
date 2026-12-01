using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Scaler.Core.Cloud;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <summary>
/// Signs the Azure CLI in to another account from the app, so no tenant ID has to be found
/// or typed. Offered only where the CLI is installed. Shared by the screens that show it.
/// </summary>
public sealed partial class AddAccountViewModel(
    ICliLogin login,
    ICliLocator cli,
    InventoryStore inventory,
    ILogger<AddAccountViewModel> log) : ObservableObject
{
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(5);

    [ObservableProperty]
    private bool _isAvailable = cli.IsInstalled();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _message;

    private CancellationTokenSource? _waiting;
    private bool _cancelled;

    /// <summary>Raised after a sign-in that worked; the command waits for each listener.</summary>
    public event Func<Task>? Added;

    public bool IsIdle => !IsBusy;

    /// <summary>The CLI may have been installed since the app started.</summary>
    public void Refresh() => IsAvailable = cli.IsInstalled();

    [RelayCommand]
    private async Task AddAsync()
    {
        if (IsBusy)
        {
            return;
        }

        using var limit = new CancellationTokenSource(Wait);
        _waiting = limit;
        _cancelled = false;
        IsBusy = true;
        Message = "Finish signing in with the browser window that opens.";
        try
        {
            var progress = new Progress<string>(text =>
            {
                // A late report must not replace the result.
                if (IsBusy)
                {
                    Message = text;
                }
            });
            var result = await Task.Run(() => login.LoginAsync(progress, limit.Token), limit.Token)
                .WaitAsync(limit.Token);
            IsBusy = false;
            if (!result.Succeeded)
            {
                log.LogWarning("Adding an account failed: {Problem}", result.Problem);
                Message = result.Problem;
                return;
            }

            Message = Describe(result);
            var listeners = Added?.GetInvocationList().Cast<Func<Task>>() ?? [];
            await Task.WhenAll([inventory.RestartAsync(), .. listeners.Select(listener => listener())]);
        }
        catch (OperationCanceledException)
        {
            Message = _cancelled ? "The sign-in was cancelled." : "It took too long and was stopped.";
        }
        catch (Exception error)
        {
            log.LogError(error, "Adding an account failed");
            Message = "The Azure CLI sign-in failed. The log has the details.";
        }
        finally
        {
            IsBusy = false;
            _waiting = null;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _cancelled = true;
        _waiting?.Cancel();
    }

    private static string Describe(CliLoginResult result)
    {
        var text = result.Added.Count == 0
            ? "Signed in. No new subscription: it was already listed, or the account has none."
            : $"Added {string.Join(", ", result.Added.Select(s => $"{s.Name} ({s.User})"))}.";
        return result.Problem is null ? text : $"{text} {result.Problem}";
    }
}
