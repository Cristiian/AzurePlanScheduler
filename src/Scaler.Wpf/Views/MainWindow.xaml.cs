using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Scaler.Wpf.Services;
using Scaler.Wpf.ViewModels;

namespace Scaler.Wpf.Views;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel model, IThemeService themes)
    {
        InitializeComponent();
        Model = model;
        DataContext = model;
        themes.Track(this);

        // Each screen starts at its top.
        model.PropertyChanged += OnModelChanged;
    }

    public MainViewModel Model { get; }

    // The highlighted entry does not raise a selection change, yet clicking it must
    // leave a screen that was opened from it.
    private void OnMenuClick(object sender, MouseButtonEventArgs e) => ShowEntry(e.OriginalSource);

    private void OnMenuKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            ShowEntry(e.OriginalSource);
        }
    }

    private void ShowEntry(object source)
    {
        if (source is DependencyObject element
            && ItemsControl.ContainerFromElement(Menu, element) is ListBoxItem { DataContext: PageViewModel page }
            && Model.CurrentPage != page)
        {
            Model.GoTo(page);
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage))
        {
            PageScroller.ScrollToTop();
        }
    }
}
