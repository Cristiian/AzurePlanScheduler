using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using Scaler.Core;
using Scaler.Core.Settings;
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
        ["Sample problem"])));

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
