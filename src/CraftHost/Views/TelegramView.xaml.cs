using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using CraftHost.ViewModels;
using CraftHost.Views.Dialogs;

namespace CraftHost.Views;

public partial class TelegramView : UserControl
{
    private TelegramViewModel? _viewModel;
    private bool _syncing;

    public TelegramView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => SyncFromViewModel();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _viewModel = DataContext as TelegramViewModel;
        SyncFromViewModel();
    }

    private void SyncFromViewModel()
    {
        if (_viewModel == null || TokenPasswordBox == null) return;
        _syncing = true;
        try
        {
            string token = _viewModel.BotToken ?? "";
            if (!TokenPasswordBox.Password.Equals(token, StringComparison.Ordinal)) TokenPasswordBox.Password = token;
            if (!TokenTextBox.Text.Equals(token, StringComparison.Ordinal)) TokenTextBox.Text = token;
            string proxyPassword = _viewModel.ProxyPassword ?? "";
            if (ProxyPasswordBox != null && !ProxyPasswordBox.Password.Equals(proxyPassword, StringComparison.Ordinal)) ProxyPasswordBox.Password = proxyPassword;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _viewModel == null) return;
        _syncing = true;
        try
        {
            _viewModel.BotToken = TokenPasswordBox.Password;
            if (ShowTokenCheck.IsChecked == true) TokenTextBox.Text = TokenPasswordBox.Password;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnProxyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || _viewModel == null) return;
        _viewModel.ProxyPassword = ProxyPasswordBox.Password;
    }

    private void OnTokenTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing || _viewModel == null) return;
        _syncing = true;
        try
        {
            _viewModel.BotToken = TokenTextBox.Text;
            TokenPasswordBox.Password = TokenTextBox.Text;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnShowTokenChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || TokenPasswordBox == null || TokenTextBox == null) return;
        _syncing = true;
        try
        {
            if (ShowTokenCheck.IsChecked == true)
            {
                TokenTextBox.Text = _viewModel.BotToken ?? "";
                TokenPasswordBox.Visibility = Visibility.Collapsed;
                TokenTextBox.Visibility = Visibility.Visible;
            }
            else
            {
                TokenPasswordBox.Password = _viewModel.BotToken ?? "";
                TokenPasswordBox.Visibility = Visibility.Visible;
                TokenTextBox.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnUserRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TelegramUserItemViewModel item } || _viewModel == null) return;
        var dialog = new TelegramUserDialog(_viewModel.Users, item) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
    }

    private void OnOpenBotFather(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://t.me/BotFather") { UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }
}
