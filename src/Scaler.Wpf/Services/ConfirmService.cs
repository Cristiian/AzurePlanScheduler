using System.Windows;
using Scaler.Core.Cloud;

namespace Scaler.Wpf.Services;

/// <summary>Asks before anything that changes something in Azure or Entra ID.</summary>
public interface IConfirmService
{
    bool Confirm(string title, string message);
}

public sealed class ConfirmService : IConfirmService
{
    // "No" is the default, so pressing Enter changes nothing.
    public bool Confirm(string title, string message) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
        == MessageBoxResult.Yes;
}

public interface ICliLocator
{
    /// <summary>Looks for the file only; it does not run it.</summary>
    bool IsInstalled();
}

public sealed class CliLocator : ICliLocator
{
    public bool IsInstalled() => AzureCliSubscriptionSource.FindCli(
        Environment.GetEnvironmentVariable("PATH"), System.IO.File.Exists) is not null;
}
