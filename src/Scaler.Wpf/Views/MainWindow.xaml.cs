using System.Windows;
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
    }

    public MainViewModel Model { get; }
}
