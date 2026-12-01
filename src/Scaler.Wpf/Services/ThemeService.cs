using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Scaler.Core.Settings;

namespace Scaler.Wpf.Services;

public interface IThemeService
{
    void Apply(ThemePreference preference);

    /// <summary>Keeps a window's title bar in step with the theme.</summary>
    void Track(Window window);
}

/// <summary>Swaps the color dictionary. Styles refer to the colors with DynamicResource.</summary>
public sealed class ThemeService : IThemeService, IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const int DarkTitleBarAttribute = 20;

    private readonly List<Window> _windows = [];
    private ThemePreference _preference = ThemePreference.System;
    private bool _dark;

    public ThemeService() => SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

    public static Uri ColorsFor(bool dark) =>
        new($"/AzurePlanScheduler;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative);

    public void Apply(ThemePreference preference)
    {
        _preference = preference;
        _dark = preference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => SystemUsesDarkTheme(),
        };

        var dictionaries = Application.Current.Resources.MergedDictionaries;
        dictionaries[0] = new ResourceDictionary { Source = ColorsFor(_dark) };
        _windows.ForEach(ColorTitleBar);
    }

    public void Track(Window window)
    {
        _windows.Add(window);
        window.SourceInitialized += (_, _) => ColorTitleBar(window);
        window.Closed += (_, _) => _windows.Remove(window);
    }

    public void Dispose() => SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;

    private static bool SystemUsesDarkTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
        return key?.GetValue("AppsUseLightTheme") is 0;
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_preference == ThemePreference.System)
        {
            Application.Current?.Dispatcher.BeginInvoke(() => Apply(ThemePreference.System));
        }
    }

    private void ColorTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        // Ignored by Windows versions without the attribute.
        var value = _dark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, DarkTitleBarAttribute, ref value, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
