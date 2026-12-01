using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Scaler.Core;
using Scaler.Core.Cloud;
using Scaler.Core.Logging;
using Scaler.Core.Settings;
using Scaler.Wpf.ViewModels;
using Scaler.Wpf.Views;

namespace Scaler.Wpf.Services;

/// <summary>Registers everything the app is made of.</summary>
public static class Composition
{
    public static ServiceProvider Build(AppPaths paths)
    {
        var services = new ServiceCollection();

        services.AddSingleton(paths);
        services.AddLogging(logging => logging.AddProvider(new FileLoggerProvider(paths.LogFolder)));
        services.AddSingleton<ISettingsStore>(_ => new SettingsStore(paths.SettingsFile));
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IClipboardService, ClipboardService>();

        // Nothing here contacts Azure until InventoryStore.RefreshAsync is called.
        services.AddSingleton<ISubscriptionSource, AzureCliSubscriptionSource>();
        services.AddSingleton<IResourceReader, AzureResourceReader>();
        services.AddSingleton<InventoryStore>();

        // The order here is the order of the side menu.
        services.AddSingleton<PageViewModel, ResourcesViewModel>();
        services.AddSingleton<PageViewModel, SchedulesViewModel>();
        services.AddSingleton<PageViewModel, AlertsViewModel>();
        services.AddSingleton<PageViewModel, UsageViewModel>();
        services.AddSingleton<PageViewModel, AccountsViewModel>();

        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }
}
