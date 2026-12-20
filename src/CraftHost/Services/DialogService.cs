using System.Diagnostics;
using System.IO;
using System.Windows;
using CraftHost.Views.Dialogs;
using Microsoft.Win32;

namespace CraftHost.Services;

public sealed record BanDialogResult(TimeSpan? Duration, string Reason);

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "Подтвердить", string? cancelText = "Отмена", string? linkText = null, string? linkUrl = null);
    BanDialogResult? ShowBanDialog(string playerName);
    bool ConfirmDeletePlayer(string playerName);
    Task AlertAsync(string title, string message);
    string? PickFolder(string title, string? initialDirectory = null);
    string? PickFile(string title, string filter, string? initialDirectory = null);
    void OpenFolder(string path);
    void OpenUrl(string url);
}

public sealed class DialogService : IDialogService
{
    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Подтвердить", string? cancelText = "Отмена", string? linkText = null, string? linkUrl = null)
    {
        var dialog = new ConfirmDialog(title, message, confirmText, cancelText, linkText, linkUrl);
        Window? owner = Application.Current?.MainWindow;
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        bool? result = dialog.ShowDialog();
        return Task.FromResult(result == true);
    }

    public BanDialogResult? ShowBanDialog(string playerName)
    {
        var dialog = new BanDialog(playerName);
        Window? owner = Application.Current?.MainWindow;
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    public bool ConfirmDeletePlayer(string playerName)
    {
        var dialog = new DeletePlayerDialog(playerName);
        Window? owner = Application.Current?.MainWindow;
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        return dialog.ShowDialog() == true;
    }

    public Task AlertAsync(string title, string message) => ConfirmAsync(title, message, "Понятно", null);

    public string? PickFolder(string title, string? initialDirectory = null)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            dialog.InitialDirectory = initialDirectory;
        return dialog.ShowDialog(Application.Current?.MainWindow) == true ? dialog.FolderName : null;
    }

    public string? PickFile(string title, string filter, string? initialDirectory = null)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            dialog.InitialDirectory = initialDirectory;
        return dialog.ShowDialog(Application.Current?.MainWindow) == true ? dialog.FileName : null;
    }

    public void OpenFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }

    public void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }
}
