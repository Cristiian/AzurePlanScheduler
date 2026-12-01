using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Scaler.Core;
using Scaler.Core.Cloud;
using Scaler.Wpf.Services;
using Scaler.Wpf.Views;

namespace Scaler.Wpf;

public partial class App : Application
{
    private ServiceProvider? _services;
    private ILogger<App>? _log;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Contains(SmokeTest.Argument, StringComparer.OrdinalIgnoreCase))
        {
            Shutdown(SmokeTest.Run());
            return;
        }

        var paths = AppPaths.ForCurrentUser();
        try
        {
            _services = Composition.Build(paths);
            _log = _services.GetRequiredService<ILogger<App>>();
            RegisterErrorHandlers();

            var window = _services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Show();
            _log.LogInformation("Started");
            _ = ReadAzureAsync(_services.GetRequiredService<InventoryStore>());
        }
        catch (Exception error)
        {
            _log?.LogCritical(error, "Startup failed");
            MessageBox.Show(
                $"The app could not start.\n\n{error.Message}\n\nFiles are in {paths.DataFolder}.",
                "Azure Plan Scheduler",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    // The window is already usable while Azure is read.
    private async Task ReadAzureAsync(InventoryStore store)
    {
        try
        {
            await store.RefreshAsync();
        }
        catch (Exception error)
        {
            _log?.LogError(error, "Reading Azure at startup failed");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    private void RegisterErrorHandlers()
    {
        DispatcherUnhandledException += OnUnhandledUiError;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            _log?.LogCritical(args.ExceptionObject as Exception, "Unhandled error");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _log?.LogError(args.Exception, "Unobserved task error");
            args.SetObserved();
        };
    }

    private void OnUnhandledUiError(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.LogError(e.Exception, "Unhandled error in the window");
        MessageBox.Show(
            "Something went wrong. The details are in the log folder.",
            "Azure Plan Scheduler",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
