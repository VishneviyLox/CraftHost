using System.Windows;
using System.Windows.Input;

namespace CraftHost.Views.Dialogs;

public partial class ConfirmDialog : Window
{
    private readonly string? _linkUrl;

    public ConfirmDialog(string title, string message, string confirmText, string? cancelText, string? linkText, string? linkUrl)
    {
        InitializeComponent();
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        CancelButton.Content = cancelText ?? "Отмена";
        CancelButton.Visibility = string.IsNullOrWhiteSpace(cancelText) ? Visibility.Collapsed : Visibility.Visible;
        _linkUrl = linkUrl;
        if (!string.IsNullOrWhiteSpace(linkText) && !string.IsNullOrWhiteSpace(linkUrl))
        {
            LinkButton.Content = linkText;
            LinkButton.Visibility = Visibility.Visible;
        }
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnLink(object sender, RoutedEventArgs e)
    {
        if (_linkUrl == null) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_linkUrl) { UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ConfirmButton.IsFocused)
        {
            DialogResult = true;
            e.Handled = true;
        }
    }
}
