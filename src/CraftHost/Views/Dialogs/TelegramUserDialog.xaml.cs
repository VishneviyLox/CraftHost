using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CraftHost.ViewModels;

namespace CraftHost.Views.Dialogs;

public partial class TelegramUserDialog : Window
{
    private readonly TelegramUsersViewModel _users;
    private readonly TelegramUserItemViewModel _item;

    public TelegramUserDialog(TelegramUsersViewModel users, TelegramUserItemViewModel item)
    {
        InitializeComponent();
        _users = users;
        _item = item;
        DataContext = item;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private async void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action }) return;
        IsEnabled = false;
        try
        {
            switch (action)
            {
                case "approve":
                    await _users.ApproveAsync(_item);
                    break;
                case "reject":
                    await _users.RejectAsync(_item);
                    break;
                case "promote":
                    await _users.PromoteAsync(_item);
                    break;
                case "demote":
                    await _users.DemoteAsync(_item);
                    break;
                case "beta":
                    await _users.ToggleBetaAsync(_item);
                    break;
                case "remove":
                    await _users.RemoveAsync(_item);
                    break;
                case "block":
                    await _users.BlockAsync(_item, "🚫 Пользователь заблокирован.");
                    break;
                case "unblock":
                    await _users.UnblockAsync(_item);
                    break;
            }
        }
        finally
        {
            IsEnabled = true;
            Close();
        }
    }
}
