using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using CraftHost.ViewModels;

namespace CraftHost;

public partial class MainWindow : Window
{
    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();
    }

    public void AllowClose()
    {
        _allowClose = true;
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton { IsChecked: true, DataContext: NavigationItem item } &&
            DataContext is MainViewModel vm)
        {
            vm.SelectPageCommand.Execute(item.PageKey);
        }
    }

    private void OnBackToServersClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.Navigate("servers");
    }

    private void OnOpenServerHome(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.Navigate("servers");
    }

    private void OnMinimize(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaximize(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (MaxGlyph == null) return;
        MaxGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        BorderThickness = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;

        e.Cancel = true;
        if (DataContext is not MainViewModel vm) return;

        if (Application.Current is App app && (app.Services?.SettingsService.Settings.Preferences.MinimizeToTrayOnClose ?? true))
        {
            Hide();
            app.ShowTrayHint();
        }
        else if (Application.Current is App app2)
        {
            _ = app2.ShutdownGracefullyAsync();
        }
    }
}
