using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using Scaler.Core;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;
using Scaler.Wpf.Views;

namespace Scaler.Wpf.Services;

/// <summary>
/// Used by the release pipeline: builds the main window and every screen without showing
/// anything, signing in or running the Azure CLI. It uses a temporary folder, so user
/// settings are not touched.
/// </summary>
public static class SmokeTest
{
    public const string Argument = "--smoke-test";

    public static int Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"AzurePlanScheduler-smoke-{Guid.NewGuid():N}");
        try
        {
            using var services = Composition.Build(new AppPaths(folder));
            var window = services.GetRequiredService<MainWindow>();
            var model = window.Model;
            var navigator = services.GetRequiredService<INavigator>();

            foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Dark })
            {
                model.Theme = theme;
                foreach (var page in model.Pages)
                {
                    model.GoTo(page);
                    Verify(window);
                }

                // The screens that are not in the menu.
                navigator.OpenSignIn();
                Verify(window);
                navigator.Open(SampleDetail());
                Verify(window);
                navigator.Open(SampleSetup(services));
                Verify(window);
                navigator.Open(new SettingsEditViewModel(
                    new AppServiceInfo("sub", "group", "sample-app", "sample-plan", "F1 Free", 2, "Running", "/plan"),
                    new SubscriptionInfo("sub", "Sample", "tenant", "you@example.com", "Enabled"),
                    "/plan",
                    "/site",
                    new EditableSettings("F1", "Free", 1, false, true, "1.2", false, false, "", "FtpsOnly"),
                    "sample",
                    services.GetRequiredService<ISettingsEditor>(),
                    navigator,
                    () => Task.CompletedTask,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
                Verify(window);
                navigator.Open(new AlertEditViewModel(
                    new AutomationDetails(
                        new AutomationRef(
                            new SubscriptionInfo("sub", "Sample", "tenant", "you@example.com", "Enabled"),
                            new AutomationAccountInfo("sub", "group", "sample-account")),
                        "identity", [], [], [], [], [], []),
                    null,
                    services.GetRequiredService<IAlertEditor>(),
                    services.GetRequiredService<AutomationStore>(),
                    services.GetRequiredService<IConfirmService>(),
                    navigator,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
                Verify(window);
                navigator.Open(SampleScheduleEdit(services));
                Verify(window);
                navigator.Open(new ScheduleNewViewModel(
                    services.GetRequiredService<AutomationStore>(),
                    services.GetRequiredService<IScheduleCreator>(),
                    services.GetRequiredService<IConfirmService>(),
                    navigator,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
                Verify(window);
            }

            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    // Made-up content, so the card templates are created too.
    private static DetailViewModel SampleDetail() => new("Sample", () => Task.FromResult(new SectionResult(
        [
            new DetailSection(
                "Sample",
                [new Fact("Label", "Value")],
                [
                    new Check("One", "OK", CheckState.Ok),
                    new Check("Two", "Review", CheckState.Attention),
                    new Check("Three", "Unknown", CheckState.Info),
                ],
                "Note"),
        ],
        ["Sample problem"],
        [new PageAction("Sample action", "Sample?", "Sample.", "Working…", () => Task.FromResult<string?>(null))])));

    // The setup reads the app when it is shown, so it gets a reader that never calls Azure.
    private static SetupViewModel SampleSetup(IServiceProvider services)
    {
        var subscription = new SubscriptionInfo("sub", "Sample", "tenant", "you@example.com", "Enabled");
        var app = new AppServiceInfo("sub", "group", "sample-app", "sample-plan", "F1 Free", 1, "Running", "/plan");
        return new SetupViewModel(
            app,
            [app],
            subscription,
            new SampleDetailsReader(),
            services.GetRequiredService<AutomationStore>(),
            services.GetRequiredService<ISetupStateReader>(),
            services.GetRequiredService<SetupApplier>(),
            services.GetRequiredService<IConfirmService>(),
            services.GetRequiredService<INavigator>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    private static ScheduleEditViewModel SampleScheduleEdit(IServiceProvider services)
    {
        var subscription = new SubscriptionInfo("sub", "Sample", "tenant", "you@example.com", "Enabled");
        var zone = "America/Mexico_City";
        var account = new AutomationDetails(
            new AutomationRef(subscription, new AutomationAccountInfo("sub", "group", "sample-account")),
            "identity",
            [
                new ScheduleInfo("sample-up", true, "Week", 1, ["Monday", "Friday"], null, new DateTimeOffset(2026, 12, 2, 7, 0, 0, TimeSpan.FromHours(-6)), zone),
                new ScheduleInfo("sample-down", true, "Week", 1, ["Monday", "Friday"], null, new DateTimeOffset(2026, 12, 2, 21, 0, 0, TimeSpan.FromHours(-6)), zone),
            ],
            [], [], [], [], []);
        return new ScheduleEditViewModel(
            account,
            "sample",
            services.GetRequiredService<IScheduleEditor>(),
            services.GetRequiredService<AutomationStore>(),
            services.GetRequiredService<IConfirmService>(),
            services.GetRequiredService<INavigator>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    private sealed class SampleDetailsReader : IResourceDetailsReader
    {
        public Task<AppDetails> ReadAppAsync(SubscriptionInfo subscription, AppServiceInfo app, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDetails("/site", "/plan", false, true, "1.2", true, false, "", "FtpsOnly", 1, [], 0, false, [], [], [])
            {
                PlanLocation = "eastus",
            });

        public Task<DatabaseDetails> ReadDatabaseAsync(SubscriptionInfo subscription, SqlDatabaseInfo database, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DatabaseDetails(false, "Geo", 7, 24, []));
    }

    private static void Verify(MainWindow window)
    {
        // Forces templates and styles to be created.
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(window.Width, window.Height));
        content.Arrange(new Rect(content.DesiredSize));
        content.UpdateLayout();

        // A view without its XAML loaded stays blank without raising any error.
        var page = window.Model.CurrentPage.Title;
        var view = FindView(content) ?? throw new InvalidOperationException($"The page '{page}' has no view.");
        if (view.Content is null)
        {
            throw new InvalidOperationException($"The view of '{page}' is empty: {view.GetType().Name}.");
        }
    }

    private static UserControl? FindView(DependencyObject element)
    {
        if (element is UserControl view)
        {
            return view;
        }

        return Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(element))
            .Select(i => FindView(VisualTreeHelper.GetChild(element, i)))
            .FirstOrDefault(found => found is not null);
    }
}
