using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CraftHost.Services;

namespace CraftHost.Views.Dialogs;

public partial class BanDialog : Window
{
    public BanDialogResult? Result { get; private set; }

    public BanDialog(string playerName)
    {
        InitializeComponent();
        TitleText.Text = $"Забанить игрока {playerName}?";
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnDurationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomDurationPanel == null) return;
        CustomDurationPanel.Visibility = DurationCombo.SelectedIndex == 5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        TimeSpan? duration = null;
        switch (DurationCombo.SelectedIndex)
        {
            case 0: duration = null; break;
            case 1: duration = TimeSpan.FromHours(1); break;
            case 2: duration = TimeSpan.FromDays(1); break;
            case 3: duration = TimeSpan.FromDays(7); break;
            case 4: duration = TimeSpan.FromDays(30); break;
            default:
                if (!int.TryParse((CustomAmountBox.Text ?? "").Trim(), out int amount) || amount is < 1 or > 3650)
                {
                    ShowError("Введите целое количество от 1 до 3650.");
                    return;
                }
                duration = CustomUnitCombo.SelectedIndex switch
                {
                    0 => TimeSpan.FromMinutes(amount),
                    1 => TimeSpan.FromHours(amount),
                    _ => TimeSpan.FromDays(amount)
                };
                break;
        }
        string reason = (ReasonBox.Text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (reason.Length == 0) reason = "Заблокирован администратором";
        if (reason.Length > 150) reason = reason[..150];
        Result = new BanDialogResult(duration, reason);
        DialogResult = true;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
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
        else if (e.Key == Key.Enter && Keyboard.FocusedElement is not TextBox)
        {
            OnConfirm(sender, e);
            e.Handled = true;
        }
    }
}
