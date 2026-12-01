using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Scaler.Wpf.Views;

/// <summary>
/// A table inside a scrolling page would otherwise swallow the mouse wheel. With
/// Enabled set, the wheel scrolls the page.
/// </summary>
public static class WheelPassThrough
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled",
        typeof(bool),
        typeof(WheelPassThrough),
        new PropertyMetadata(false, OnChanged));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not UIElement element)
        {
            return;
        }

        element.PreviewMouseWheel -= OnWheel;
        if ((bool)e.NewValue)
        {
            element.PreviewMouseWheel += OnWheel;
        }
    }

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        for (var parent = VisualTreeHelper.GetParent((DependencyObject)sender);
             parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollViewer page)
            {
                page.ScrollToVerticalOffset(page.VerticalOffset - e.Delta / 3.0);
                e.Handled = true;
                return;
            }
        }
    }
}
