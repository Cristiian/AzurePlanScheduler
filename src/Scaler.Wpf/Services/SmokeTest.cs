using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Scaler.Core;
using Scaler.Core.Settings;
using Scaler.Wpf.Views;

namespace Scaler.Wpf.Services;

/// <summary>
/// Used by the release pipeline: builds the main window and every page without showing
/// anything or signing in. It uses a temporary folder, so user settings are not touched.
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

            foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Dark })
            {
                model.Theme = theme;
                foreach (var page in model.Pages)
                {
                    model.SelectedPage = page;
                    Lay(window);
                }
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

    // Forces templates and styles to be created.
    private static void Lay(Window window)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(window.Width, window.Height));
        content.Arrange(new Rect(content.DesiredSize));
        content.UpdateLayout();
    }
}
