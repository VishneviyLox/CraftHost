using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed class GlobalAppSettingsViewModel : ObservableObject
{
    private readonly AppServices _services;
    private bool _minimizeToTray;
    private bool _runAtStartup;
    private const string DefaultRepository = "VishneviyLox/CraftHost";
    private string _updateRepository = DefaultRepository;
    private string _updateStatusText = "При запуске CraftHost проверяет наличие новой версии автоматически.";
    private bool _initialized;
    private string _progressText = "";
    private int _progressValue;
    private bool _isBusy;
    private AppUpdateCheckResult? _lastCheck;

    public string AppDirectory => AppContext.BaseDirectory;
    public string AppDataDirectory => _services.Paths.AppDataDirectory;
    public string CurrentVersion => AppUpdateService.GetCurrentVersion();
    public string ProgressPercentText => $"{ProgressValue}%";

    public bool MinimizeToTray { get => _minimizeToTray; set { if (SetProperty(ref _minimizeToTray, value) && _initialized) SavePreferences(silent: true); } }
    public bool RunAtStartup { get => _runAtStartup; set { if (SetProperty(ref _runAtStartup, value) && _initialized) SavePreferences(silent: true); } }
    public string UpdateRepository { get => _updateRepository; set => SetProperty(ref _updateRepository, value); }
    public string UpdateStatusText { get => _updateStatusText; private set => SetProperty(ref _updateStatusText, value); }
    public string ProgressText { get => _progressText; private set { if (SetProperty(ref _progressText, value)) OnPropertyChanged(nameof(HasProgress)); } }
    public bool HasProgress => !string.IsNullOrWhiteSpace(ProgressText);
    public int ProgressValue { get => _progressValue; private set { if (SetProperty(ref _progressValue, value)) OnPropertyChanged(nameof(ProgressPercentText)); } }
    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) { OnPropertyChanged(nameof(IsIdle)); RaiseCommands(); } } }
    public bool IsIdle => !IsBusy;
    public bool HasUpdateToDownload => _lastCheck?.InstallerAssetUrl != null;

    public RelayCommand SaveCommand { get; }
    public AsyncRelayCommand CheckUpdatesCommand { get; }
    public AsyncRelayCommand DownloadUpdateCommand { get; }
    public RelayCommand OpenReleasePageCommand { get; }
    public RelayCommand OpenAppFolderCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }

    public GlobalAppSettingsViewModel(AppServices services)
    {
        _services = services;
        Load();
        SaveCommand = new RelayCommand(Save);
        CheckUpdatesCommand = new AsyncRelayCommand(CheckAsync, () => !IsBusy);
        DownloadUpdateCommand = new AsyncRelayCommand(DownloadAsync, () => !IsBusy);
        OpenReleasePageCommand = new RelayCommand(() =>
        {
            string url = _lastCheck?.ReleaseUrl ?? $"https://github.com/{UpdateRepository.Trim()}/releases";
            _services.Dialogs.OpenUrl(url);
        });
        OpenAppFolderCommand = new RelayCommand(() => _services.Dialogs.OpenFolder(AppDirectory));
        OpenDataFolderCommand = new RelayCommand(() => _services.Dialogs.OpenFolder(AppDataDirectory));
    }

    public void Load()
    {
        AppPreferences p = _services.SettingsService.Settings.Preferences;
        MinimizeToTray = p.MinimizeToTrayOnClose;
        RunAtStartup = p.RunAtStartup;
        UpdateRepository = string.IsNullOrWhiteSpace(p.UpdateRepository) ? DefaultRepository : p.UpdateRepository;
        _initialized = true;
    }

    private void SavePreferences(bool silent)
    {
        AppPreferences p = _services.SettingsService.Settings.Preferences;
        p.MinimizeToTrayOnClose = MinimizeToTray;
        p.RunAtStartup = RunAtStartup;
        p.UpdateRepository = string.IsNullOrWhiteSpace(UpdateRepository) ? DefaultRepository : UpdateRepository.Trim();
        try { _services.AutoStart.SetEnabled(p.RunAtStartup); } catch { }
        _services.SettingsService.Save(_services.SettingsService.Settings);
        if (!silent) UpdateStatusText = "Общие настройки приложения сохранены.";
    }

    private void Save() => SavePreferences(silent: false);

    /// <summary>Фоновая проверка обновлений при старте приложения — без всплывающих окон и перезаписи настроек.</summary>
    public async Task AutoCheckOnStartupAsync()
    {
        if (Environment.GetEnvironmentVariable("CRAFTHOST_CAPTURE_APP_UI") != null) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (IsBusy) return;
            IsBusy = true;
            _lastCheck = await _services.AppUpdate.CheckLatestAsync(UpdateRepository);
            UpdateStatusText = _lastCheck.IsUpdateAvailable
                ? $"Доступна новая версия {_lastCheck.LatestVersion}. Нажмите «Скачать и установить», чтобы обновить CraftHost."
                : $"У вас актуальная версия {_lastCheck.CurrentVersion}. Обновлений нет.";
            OnPropertyChanged(nameof(HasUpdateToDownload));
        }
        catch
        {
            UpdateStatusText = "Автопроверка обновлений сейчас недоступна (нет связи с GitHub). Нажмите «Проверить обновление», чтобы повторить попытку.";
        }
        finally { IsBusy = false; ProgressText = ""; }
    }

    private async Task CheckAsync()
    {
        IsBusy = true;
        ProgressText = "Запрос последнего релиза GitHub…";
        try
        {
            _lastCheck = await _services.AppUpdate.CheckLatestAsync(UpdateRepository);
            UpdateStatusText = _lastCheck.IsUpdateAvailable
                ? $"Доступна новая версия {_lastCheck.LatestVersion} (у вас {_lastCheck.CurrentVersion}). Можно скачать и установить."
                : $"У вас актуальная версия {_lastCheck.CurrentVersion}. Это последний стабильный релиз.";
            OnPropertyChanged(nameof(HasUpdateToDownload));
        }
        catch (Exception ex)
        {
            UpdateStatusText = "Не удалось проверить GitHub: " + ex.Message;
        }
        finally { IsBusy = false; ProgressText = ""; }
    }

    private async Task DownloadAsync()
    {
        if (_lastCheck == null)
        {
            await CheckAsync();
            if (_lastCheck == null || _lastCheck.InstallerAssetUrl == null)
            {
                UpdateStatusText = "В релизе пока нет установщика для автоматической загрузки. Дождитесь публикации файлов релиза или повторите позже.";
                return;
            }
        }
        bool confirm = await _services.Dialogs.ConfirmAsync("Обновление CraftHost", $"Будет скачан файл {_lastCheck.InstallerFileName} из релиза {_lastCheck.LatestTag}. Перед установкой CraftHost корректно остановит работающие серверы и закроется. Продолжить?", "Скачать и установить");
        if (!confirm) return;

        IsBusy = true;
        ProgressValue = 0;
        ProgressText = "Скачивание обновления…";
        try
        {
            string file = await _services.AppUpdate.DownloadVerifiedAssetAsync(_lastCheck, new Progress<int>(p => { ProgressValue = p; ProgressText = $"Скачивание: {p}%"; }));
            ProgressText = "Проверка завершена — запуск установки.";
            if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                if (System.Windows.Application.Current is App app) _ = app.ShutdownGracefullyAsync();
            }
            else
            {
                await InstallPortableZipAsync(file);
            }
        }
        catch (Exception ex)
        {
            await _services.Dialogs.AlertAsync("Обновление не выполнено", ex.Message);
            ProgressText = "";
        }
        finally { IsBusy = false; }
    }

    private async Task InstallPortableZipAsync(string zipPath)
    {
        string extractDir = Path.Combine(Path.GetDirectoryName(zipPath)!, "extracted");
        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
        ZipFile.ExtractToDirectory(zipPath, extractDir);
        string exePath = Path.Combine(extractDir, "CraftHost.exe");
        if (!File.Exists(exePath)) throw new InvalidOperationException("В архиве обновления не найден CraftHost.exe.");

        // Помощник ждёт завершения процесса CraftHost, копирует файлы и запускает новую версию.
        string helper = Path.Combine(Path.GetDirectoryName(zipPath)!, "apply-update.ps1");
        string targetDir = AppContext.BaseDirectory.TrimEnd('\\');
        string script = $"$pidToWait = {Environment.ProcessId}\n" +
                        $"while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) {{ Start-Sleep -Milliseconds 500 }}\n" +
                        $"Copy-Item -LiteralPath '{EscapePs(extractDir)}\\*' -Destination '{EscapePs(targetDir)}' -Recurse -Force\n" +
                        $"Start-Process -FilePath '{EscapePs(Path.Combine(targetDir, "CraftHost.exe"))}'\n";
        await File.WriteAllTextAsync(helper, script, new UTF8Encoding(true)); // BOM — для корректных кириллических путей в PowerShell 5.1

        Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{helper}\"") { UseShellExecute = false, CreateNoWindow = true });
        if (System.Windows.Application.Current is App app) _ = app.ShutdownGracefullyAsync();
    }

    private static string EscapePs(string path) => path.Replace("'", "''");
    private void RaiseCommands() { CheckUpdatesCommand.RaiseCanExecuteChanged(); DownloadUpdateCommand.RaiseCanExecuteChanged(); }
}
