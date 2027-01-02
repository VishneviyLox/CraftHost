using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CraftHost.Views.Dialogs;

public partial class DeletePlayerDialog : Window
{
    public DeletePlayerDialog(string playerName)
        : this($"Удалить игрока {playerName}?",
               $"Вы действительно хотите удалить игрока {playerName}? Чтобы подтвердить, введите УДАЛИТЬ.",
               "Будут удалены playerdata (инвентарь и характеристики), достижения, статистика, квесты, команда, а также записи в ops/whitelist/banned/usercache. Действие необратимо.")
    { }

    public DeletePlayerDialog(string title, string message, string warning)
    {
        InitializeComponent();
        TitleText.Text = title;
        MessageText.Text = message;
        WarningText.Text = warning;
        Loaded += (_, _) => ConfirmBox.Focus();
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ConfirmButton != null) ConfirmButton.IsEnabled = string.Equals((ConfirmBox.Text ?? "").Trim(), "УДАЛИТЬ", StringComparison.Ordinal);
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (!string.Equals((ConfirmBox.Text ?? "").Trim(), "УДАЛИТЬ", StringComparison.Ordinal)) return;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ConfirmButton.IsEnabled)
        {
            DialogResult = true;
            e.Handled = true;
        }
    }
}
