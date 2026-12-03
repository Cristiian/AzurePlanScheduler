using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Scaler.Core;
using Scaler.Core.Cloud;
using Scaler.Core.Logging;
using Scaler.Core.Settings;
using Scaler.Core.Setup;
using Scaler.Core.SignIn;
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
        services.AddSingleton(TimeProvider.System);
        services.AddLogging(logging => logging.AddProvider(new FileLoggerProvider(paths.LogFolder)));
        services.AddSingleton<ISettingsStore>(_ => new SettingsStore(paths.SettingsFile));
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IClipboardService, ClipboardService>();
        services.AddSingleton<IConfirmService, ConfirmService>();
        services.AddSingleton<ICliLocator, CliLocator>();
        services.AddSingleton<INavigator, Navigator>();

        // Sign-in
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(100) });
        services.AddSingleton<IBrowserSignIn, BrowserSignIn>();
        services.AddSingleton<ICredentialFactory, CredentialFactory>();
        services.AddSingleton<ICliSubscriptionSource, AzureCliSubscriptionSource>();
        services.AddSingleton<ICliRunner>(_ => new CliRunner());
        services.AddSingleton<ICliLogin, AzureCliLogin>();
        services.AddSingleton<AddAccountViewModel>();
        services.AddSingleton<ISubscriptionSource>(provider => new SignInSubscriptionSource(
            provider.GetRequiredService<ISettingsService>(),
            provider.GetRequiredService<ICliSubscriptionSource>(),
            provider.GetRequiredService<IArmRest>(),
            provider.GetRequiredService<ILogger<SignInSubscriptionSource>>()));
        services.AddSingleton<IAppRegistrationService>(provider => new AppRegistrationService(
            provider.GetRequiredService<HttpClient>(),
            CredentialFactory.Cli));

        // Nothing here contacts Azure until InventoryStore.RefreshAsync is called.
        services.AddSingleton<IArmRest, ArmRest>();
        services.AddSingleton<IResourceReader, AzureResourceReader>();
        services.AddSingleton<IAutomationReader, AutomationReader>();
        services.AddSingleton<IResourceDetailsReader, ResourceDetailsReader>();
        services.AddSingleton<IDirectoryReader>(provider => new DirectoryReader(
            provider.GetRequiredService<HttpClient>(),
            CredentialFactory.Cli,
            provider.GetRequiredService<ILogger<DirectoryReader>>()));
        services.AddSingleton<InventoryStore>();
        services.AddSingleton<AutomationStore>();
        services.AddSingleton<IDetailPages, DetailPages>();

        // Changing Azure: only the setup uses these, and only for a plan the person confirmed.
        services.AddSingleton<IArmWriter, ArmWriter>();
        services.AddSingleton<IRunbookSource, EmbeddedRunbook>();
        services.AddSingleton<ISetupStateReader, SetupStateReader>();
        services.AddSingleton<IPlaceReader, PlaceReader>();
        services.AddSingleton<IScheduleSwitch, ScheduleSwitch>();
        services.AddSingleton<IAlertEditor, AlertEditor>();
        services.AddSingleton<IPlanEntryEditor, PlanEntryEditor>();
        services.AddSingleton<ISettingsEditor>(provider => new SettingsEditor(
            provider.GetRequiredService<IArmRest>(), provider.GetRequiredService<IArmWriter>()));
        services.AddSingleton<IAppOperator>(provider => new AppOperator(
            provider.GetRequiredService<IArmRest>(), provider.GetRequiredService<IArmWriter>()));
        services.AddSingleton<IScheduleDeleter>(provider => new ScheduleDeleter(provider.GetRequiredService<IArmWriter>()));
        services.AddSingleton<IScheduleCreator>(provider => new ScheduleCreator(provider.GetRequiredService<IArmWriter>()));
        services.AddSingleton<IAutomationRemover, AutomationRemover>();
        services.AddSingleton<IScheduleEditor>(provider => new ScheduleEditor(provider.GetRequiredService<IArmWriter>()));
        services.AddSingleton<SetupApplier>();
        services.AddSingleton<ISetupPages, SetupPages>();

        // The order here is the order of the side menu.
        services.AddSingleton<PageViewModel, ResourcesViewModel>();
        services.AddSingleton<PageViewModel, SchedulesViewModel>();
        services.AddSingleton<PageViewModel, AlertsViewModel>();
        services.AddSingleton<PageViewModel, UsageViewModel>();
        services.AddSingleton<PageViewModel, AccountsViewModel>();

        services.AddSingleton<SignInViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }
}
