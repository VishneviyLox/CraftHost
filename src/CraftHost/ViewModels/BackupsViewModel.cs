using System.Collections.ObjectModel;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed class BackupsViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly ServerManager _server;
    private readonly BackupService _backupService;
    private readonly SettingsService _settingsService;
    private readonly IDialogService _dialogs;

    private bool _isBusy;
    private string _statusText = "";
    private string _backupDirectoryText = "";

    public ObservableCollection<BackupInfo> Backups { get; } = new();

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            CreateBackupCommand.RaiseCanExecuteChanged();
            RestoreCommand.RaiseCanExecuteChanged();
            DeleteCommand.RaiseCanExecuteChanged();
        }
    }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string BackupDirectoryText { get => _backupDirectoryText; private set => SetProperty(ref _backupDirectoryText, value); }
    public bool HasBackups => Backups.Count > 0;

    public AsyncRelayCommand CreateBackupCommand { get; }
    public AsyncRelayCommand<BackupInfo> RestoreCommand { get; }
    public AsyncRelayCommand<BackupInfo> DeleteCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public BackupsViewModel(
        MainViewModel main,
        ServerManager server,
        BackupService backupService,
        SettingsService settingsService,
        IDialogService dialogs)
    {
        _main = main;
        _server = server;
        _backupService = backupService;
        _settingsService = settingsService;
        _dialogs = dialogs;

        CreateBackupCommand = new AsyncRelayCommand(CreateBackupAsync, () => !IsBusy);
        RestoreCommand = new AsyncRelayCommand<BackupInfo>(RestoreAsync, _ => !IsBusy);
        DeleteCommand = new AsyncRelayCommand<BackupInfo>(DeleteAsync, _ => !IsBusy);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        RefreshCommand = new RelayCommand(Refresh);

        _backupService.BackupCreated += OnBackupCreated;
        Refresh();
    }

    private void OnBackupCreated(BackupInfo info)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(Refresh);
    }

    public void Refresh()
    {
        string dir = _settingsService.Settings.Server.ServerDirectory;
        string backupDir = string.IsNullOrWhiteSpace(dir) ? "" : BackupService.GetBackupDirectory(dir);
        BackupDirectoryText = backupDir;

        IReadOnlyList<BackupInfo> items = string.IsNullOrWhiteSpace(backupDir)
            ? Array.Empty<BackupInfo>()
            : _backupService.ListBackups(backupDir);

        Backups.Clear();
        foreach (BackupInfo item in items) Backups.Add(item);
        OnPropertyChanged(nameof(HasBackups));

        if (IsBusy) return;
        StatusText = items.Count == 0
            ? "Резервных копий пока нет. Создайте первую кнопкой «Создать копию»."
            : $"Файлов: {items.Count} · общий размер: {BackupInfo.FormatBytes(items.Sum(i => i.SizeBytes))}";
    }

    private async Task CreateBackupAsync()
    {
        if (string.IsNullOrWhiteSpace(_settingsService.Settings.Server.ServerDirectory))
        {
            await _dialogs.AlertAsync("Папка сервера не выбрана", "Сначала укажите папку сервера во вкладке «Настройки».");
            return;
        }

        IsBusy = true;
        StatusText = _server.Status == ServerStatus.Running
            ? "Приостанавливаю запись мира и создаю резервную копию…"
            : "Создаю резервную копию…";
        try
        {
            BackupInfo info = await _server.CreateBackupAsync();
            Refresh();
            _main.Notify($"Резервная копия создана: {info.FileName} ({info.SizeText})", SnackbarKind.Success);
        }
        catch (Exception ex)
        {
            StatusText = "Ошибка: " + ex.Message;
            await _dialogs.AlertAsync("Не удалось создать резервную копию", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreAsync(BackupInfo? info)
    {
        if (info == null) return;
        if (_server.Status != ServerStatus.Stopped)
        {
            await _dialogs.AlertAsync("Сервер должен быть остановлен",
                "Восстановление резервной копии на работающем сервере может повредить мир. Остановите сервер кнопкой «Остановить» на главной странице и повторите попытку.");
            return;
        }

        bool confirmed = await _dialogs.ConfirmAsync(
            "Восстановить резервную копию?",
            $"Файл: {info.FileName}\nДата: {info.CreatedText}\n\nФайлы мира, конфигурации и моды будут перезаписаны содержимым копии. Перед восстановлением CraftHost автоматически создаст страховочную копию текущего состояния.",
            "Восстановить", "Отмена");
        if (!confirmed) return;

        string serverDir = _settingsService.Settings.Server.ServerDirectory;
        if (string.IsNullOrWhiteSpace(serverDir) || !Directory.Exists(serverDir))
        {
            await _dialogs.AlertAsync("Папка сервера не найдена", "Укажите существующую папку сервера в настройках.");
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "Создаю страховочную копию текущего состояния…";
            await _server.CreateBackupAsync("pre-restore");
            StatusText = $"Восстанавливаю {info.FileName}…";
            await _backupService.RestoreAsync(info.FullPath, serverDir);
            Refresh();
            _main.Notify($"Резервная копия {info.FileName} восстановлена.", SnackbarKind.Success);
        }
        catch (Exception ex)
        {
            StatusText = "Ошибка восстановления: " + ex.Message;
            await _dialogs.AlertAsync("Не удалось восстановить резервную копию", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteAsync(BackupInfo? info)
    {
        if (info == null) return;
        bool confirmed = await _dialogs.ConfirmAsync(
            "Удалить резервную копию?",
            $"Файл {info.FileName} ({info.SizeText}) будет удалён без возможности восстановления.",
            "Удалить", "Отмена");
        if (!confirmed) return;

        try
        {
            _backupService.DeleteBackup(info.FullPath);
            Refresh();
            _main.Notify("Резервная копия удалена.", SnackbarKind.Info);
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось удалить файл", ex.Message);
        }
    }

    private void OpenFolder()
    {
        string dir = _settingsService.Settings.Server.ServerDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            _main.Notify("Папка сервера не выбрана.", SnackbarKind.Warning);
            return;
        }
        string backupDir = BackupService.GetBackupDirectory(dir);
        try { Directory.CreateDirectory(backupDir); } catch { }
        _dialogs.OpenFolder(backupDir);
    }

    public void OnNavigatedTo() => Refresh();

    public void Dispose()
    {
        _backupService.BackupCreated -= OnBackupCreated;
    }
}
