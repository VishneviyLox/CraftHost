using System.Collections.ObjectModel;
using System.Windows;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;
using Microsoft.Win32;

namespace CraftHost.ViewModels;

public sealed class ModsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly AppServices _services;
    private List<ModItem> _allMods = new();
    private string _searchText = "";
    private string _statusText = "";
    private string _progressText = "";
    private bool _isBusy;
    private string _githubUrl = "";
    private string _assetPattern = "";
    private bool _autoCheckOnOpen = true;

    public ObservableCollection<ModItem> Mods { get; } = new();
    public string ModsDirectory => _services.Mods.GetModsDirectory(ActiveSettings.ServerDirectory);
    public string SummaryText => $"Всего: {_allMods.Count}  ·  включено: {_allMods.Count(m => m.IsEnabled)}  ·  выключено: {_allMods.Count(m => !m.IsEnabled)}";
    public bool HasMods => Mods.Count > 0;
    public bool HasNoMods => Mods.Count == 0;
    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) { OnPropertyChanged(nameof(IsIdle)); RefreshCommands(); } } }
    public bool IsIdle => !IsBusy;
    private ServerSettings ActiveSettings => _services.SettingsService.Settings.Server;
    private readonly ServerProfile _emptyProfile = new();
    private ServerProfile ActiveProfile => _services.SettingsService.ActiveProfile ?? _emptyProfile;

    public string SearchText { get => _searchText; set { if (SetProperty(ref _searchText, value)) ApplyFilter(); } }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ProgressText { get => _progressText; private set { if (SetProperty(ref _progressText, value)) OnPropertyChanged(nameof(HasProgress)); } }
    public bool HasProgress => !string.IsNullOrWhiteSpace(ProgressText);
    public string GitHubUrl { get => _githubUrl; set => SetProperty(ref _githubUrl, value); }
    public string AssetPattern { get => _assetPattern; set => SetProperty(ref _assetPattern, value); }
    public string ModpackVersionText { get { var m = ActiveProfile.Modpack; return string.IsNullOrWhiteSpace(m.InstalledTag) ? "Версия сборки ещё не зафиксирована" : $"Установлена: {m.InstalledTag}" + (m.UpdateAvailable ? $"  →  доступна {m.LatestTag}" : ""); } }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand AddModsCommand { get; }
    public RelayCommand<ModItem> ToggleModCommand { get; }
    public AsyncRelayCommand<ModItem> DeleteModCommand { get; }
    public RelayCommand OpenModsFolderCommand { get; }
    public AsyncRelayCommand SaveModpackSourceCommand { get; }
    public AsyncRelayCommand CheckUpdatesCommand { get; }
    public AsyncRelayCommand InstallUpdateCommand { get; }
    public AsyncRelayCommand ImportLocalPackCommand { get; }
    public AsyncRelayCommand PublishPackCommand { get; }
    public RelayCommand OpenGitHubCommand { get; }

    public ModsViewModel(MainViewModel main, AppServices services)
    {
        _main = main;
        _services = services;
        RefreshCommand = new RelayCommand(Refresh);
        AddModsCommand = new RelayCommand(AddMods);
        ToggleModCommand = new RelayCommand<ModItem>(ToggleMod);
        DeleteModCommand = new AsyncRelayCommand<ModItem>(DeleteModAsync);
        OpenModsFolderCommand = new RelayCommand(() => _services.Dialogs.OpenFolder(ModsDirectory));
        SaveModpackSourceCommand = new AsyncRelayCommand(SaveModpackSourceAsync);
        CheckUpdatesCommand = new AsyncRelayCommand(() => CheckUpdatesAsync(false), () => !IsBusy);
        InstallUpdateCommand = new AsyncRelayCommand(() => InstallGitHubUpdateAsync(false), () => !IsBusy);
        ImportLocalPackCommand = new AsyncRelayCommand(ImportLocalPackAsync, () => !IsBusy);
        PublishPackCommand = new AsyncRelayCommand(PublishPackAsync, () => !IsBusy);
        OpenGitHubCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(GitHubUrl)) _services.Dialogs.OpenUrl(GitHubUrl);
        });
        LoadProfileFields();
        Refresh();
    }

    private ServerSettings? _loadedServerRef;

    public void OnNavigatedTo()
    {
        if (!ReferenceEquals(_loadedServerRef, ActiveSettings)) LoadProfileFields();
        Refresh();
        if (_autoCheckOnOpen && !string.IsNullOrWhiteSpace(GitHubUrl))
        {
            _autoCheckOnOpen = false;
            _ = CheckUpdatesAsync(true);
        }
    }

    private void LoadProfileFields()
    {
        ServerProfile p = ActiveProfile;
        _loadedServerRef = p.Settings;
        GitHubUrl = p.Modpack.GitHubUrl;
        AssetPattern = p.Modpack.AssetPattern;
        _autoCheckOnOpen = !string.IsNullOrWhiteSpace(GitHubUrl);
        OnPropertyChanged(nameof(ModpackVersionText));
    }

    public void Refresh()
    {
        _allMods = _services.Mods.GetMods(ActiveSettings.ServerDirectory).ToList();
        ApplyFilter();
        OnPropertyChanged(nameof(ModsDirectory));
        OnPropertyChanged(nameof(SummaryText));
    }

    private void ApplyFilter()
    {
        string query = SearchText.Trim();
        Mods.Clear();
        foreach (ModItem m in _allMods.Where(m => query.Length == 0 || m.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) || m.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)))
            Mods.Add(m);
        OnPropertyChanged(nameof(HasMods)); OnPropertyChanged(nameof(HasNoMods));
        OnPropertyChanged(nameof(SummaryText));
    }

    private void AddMods()
    {
        var dialog = new OpenFileDialog { Title = "Добавить моды (.jar)", Filter = "Моды Minecraft (*.jar)|*.jar", Multiselect = true };
        if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return;
        try
        {
            IReadOnlyList<string> added = _services.Mods.AddModFiles(ActiveSettings.ServerDirectory, dialog.FileNames);
            Refresh();
            _main.Notify($"Добавлено модов: {added.Count}. Перезапустите сервер, если он был включён.", SnackbarKind.Success);
        }
        catch (Exception ex) { StatusText = "Ошибка добавления: " + ex.Message; }
    }

    private void ToggleMod(ModItem? mod)
    {
        if (mod == null) return;
        try
        {
            _services.Mods.SetEnabled(mod.FilePath, !mod.IsEnabled);
            Refresh();
            StatusText = $"{mod.DisplayName}: {(mod.IsEnabled ? "выключен" : "включён")}. При работающем сервере изменения вступят в силу после перезапуска.";
        }
        catch (Exception ex) { StatusText = "Не удалось изменить мод: " + ex.Message; }
    }

    private async Task DeleteModAsync(ModItem? mod)
    {
        if (mod == null) return;
        bool confirm = await _services.Dialogs.ConfirmAsync("Удалить мод?", $"Мод «{mod.DisplayName}» ({mod.FileName}) будет удалён из папки сервера.\n\nРекомендуется предварительно остановить сервер.", "Удалить мод");
        if (!confirm) return;
        try { _services.Mods.DeleteMod(mod.FilePath); Refresh(); StatusText = $"Мод {mod.FileName} удалён."; }
        catch (Exception ex) { await _services.Dialogs.AlertAsync("Не удалось удалить мод", ex.Message); }
    }

    private async Task SaveModpackSourceAsync()
    {
        ActiveProfile.Modpack.GitHubUrl = GitHubUrl.Trim();
        ActiveProfile.Modpack.AssetPattern = AssetPattern.Trim();
        _services.SettingsService.Save(_services.SettingsService.Settings);
        OnPropertyChanged(nameof(ModpackVersionText));
        _main.Notify("Источник сборки GitHub сохранён для этого сервера.", SnackbarKind.Success);
        await CheckUpdatesAsync(false);
    }

    private async Task CheckUpdatesAsync(bool silent)
    {
        if (string.IsNullOrWhiteSpace(GitHubUrl) || !ModpackService.TryParseGitHubUrl(GitHubUrl, out _, out _, out _))
        {
            if (!silent) StatusText = "Укажите корректную ссылку GitHub и сохраните источник.";
            return;
        }
        IsBusy = true;
        ProgressText = "Проверяю последний релиз GitHub…";
        try
        {
            ActiveProfile.Modpack.GitHubUrl = GitHubUrl.Trim();
            ActiveProfile.Modpack.AssetPattern = AssetPattern.Trim();
            ModpackReleaseInfo release = await _services.Modpacks.CheckGitHubAsync(ActiveProfile.Modpack);
            _services.SettingsService.Save(_services.SettingsService.Settings);
            StatusText = release.Tag.Equals(ActiveProfile.Modpack.InstalledTag, StringComparison.OrdinalIgnoreCase)
                ? $"✅ Установлена актуальная версия {release.Tag} ({release.AssetName})."
                : $"🆕 Доступен релиз {release.Tag} ({release.AssetName}). Нажмите «Установить обновление» — мир и настройки будут сохранены.";
            OnPropertyChanged(nameof(ModpackVersionText));
            if (!silent) _main.Notify(StatusText, SnackbarKind.Success);
        }
        catch (Exception ex)
        {
            StatusText = "Проверка обновлений: " + ex.Message;
            if (!silent) await _services.Dialogs.AlertAsync("Не удалось проверить GitHub", ex.Message);
        }
        finally { IsBusy = false; ProgressText = ""; }
    }

    private async Task<bool> EnsureStoppedForUpdateAsync()
    {
        if (_services.Runtimes.GetStatus(ActiveProfile.Id) is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping)
        {
            await _services.Dialogs.AlertAsync("Остановите сервер перед обновлением", "Нельзя заменять моды и библиотеки работающего сервера — игра может зависнуть или повредить мир. Остановите сервер на главной странице и повторите.");
            return false;
        }
        return true;
    }

    private async Task CreateSafetyBackupAsync()
    {
        string dir = ActiveSettings.ServerDirectory;
        if (!Directory.Exists(dir)) return;
        ProgressText = "Создаю резервную копию перед обновлением…";
        string backupDir = BackupService.GetBackupDirectory(dir);
        await _services.BackupService.CreateBackupAsync(dir, backupDir, "before-modpack-update", ActiveSettings.BackupRetentionCount);
    }

    private async Task InstallGitHubUpdateAsync(bool forceConfirm)
    {
        if (!await EnsureStoppedForUpdateAsync()) return;
        if (string.IsNullOrWhiteSpace(GitHubUrl)) { StatusText = "Сначала укажите ссылку GitHub и сохраните источник."; return; }
        if (!forceConfirm)
        {
            bool ok = await _services.Dialogs.ConfirmAsync("Обновить сборку с GitHub?", "CraftHost скачает последний подходящий релиз, создаст бэкап и обновит файлы сервера. Мир, server.properties (порт!), eula.txt, whitelist, ops и баны сохранятся.", "Скачать и обновить");
            if (!ok) return;
        }
        IsBusy = true;
        try
        {
            await CreateSafetyBackupAsync();
            ActiveProfile.Modpack.GitHubUrl = GitHubUrl.Trim();
            ActiveProfile.Modpack.AssetPattern = AssetPattern.Trim();
            var progress = new Progress<string>(m => ProgressText = m);
            string tag = await _services.Modpacks.DownloadAndInstallAsync(ActiveSettings, ActiveProfile.Modpack, progress);
            await _services.Provisioning.EnsureCompatibleLaunchTargetAsync(ActiveSettings, progress);
            _services.PropertiesService.WriteFromSettings(ActiveSettings);
            ProgressText = "Обновляю каталог предметов сборки…";
            await Task.WhenAll(
                _services.ItemCatalog.EnsureBuiltForAsync(ActiveSettings.ServerDirectory, ActiveSettings.LevelName, ActiveSettings.MinecraftVersion, false),
                _services.ItemIcons.EnsureIndexForAsync(ActiveSettings.ServerDirectory, false));
            _services.SettingsService.Save(_services.SettingsService.Settings);
            Refresh();
            OnPropertyChanged(nameof(ModpackVersionText));
            _main.Notify($"Сборка обновлена до {tag}.", SnackbarKind.Success);
        }
        catch (Exception ex) { await _services.Dialogs.AlertAsync("Обновление не завершено", ex.Message + "\n\nЕсли часть файлов уже была скопирована — восстановите предварительную копию из раздела «Резервные копии»."); }
        finally { IsBusy = false; ProgressText = ""; }
    }

    private async Task ImportLocalPackAsync()
    {
        if (!await EnsureStoppedForUpdateAsync()) return;
        var dialog = new OpenFileDialog { Filter = "Сборки (*.zip;*.mrpack)|*.zip;*.mrpack|ZIP (*.zip)|*.zip|Modrinth (*.mrpack)|*.mrpack" };
        if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return;
        IsBusy = true;
        try
        {
            await CreateSafetyBackupAsync();
            string tag = await _services.Modpacks.ImportLocalArchiveAsync(dialog.FileName, ActiveSettings, new Progress<string>(m => ProgressText = m));
            await _services.Provisioning.EnsureCompatibleLaunchTargetAsync(ActiveSettings, new Progress<string>(m => ProgressText = m));
            ActiveProfile.Modpack.InstalledTag = tag;
            _services.PropertiesService.WriteFromSettings(ActiveSettings);
            _services.SettingsService.Save(_services.SettingsService.Settings);
            await Task.WhenAll(
                _services.ItemCatalog.EnsureBuiltForAsync(ActiveSettings.ServerDirectory, ActiveSettings.LevelName, ActiveSettings.MinecraftVersion, false),
                _services.ItemIcons.EnsureIndexForAsync(ActiveSettings.ServerDirectory, false));
            Refresh();
            _main.Notify($"Сборка «{tag}» импортирована.", SnackbarKind.Success);
        }
        catch (Exception ex) { await _services.Dialogs.AlertAsync("Не удалось импортировать сборку", ex.Message); }
        finally { IsBusy = false; ProgressText = ""; }
    }

    private async Task PublishPackAsync()
    {
        IsBusy = true;
        ProgressText = "Подготовка архива для Telegram…";
        try
        {
            int sent = await _services.TelegramBot.PublishModpackToServerAsync(ActiveProfile.Id, new Progress<string>(m => ProgressText = m));
            _main.Notify($"Архив сборки отправлен игрокам в Telegram: {sent}.", SnackbarKind.Success);
        }
        catch (Exception ex) { await _services.Dialogs.AlertAsync("Не удалось разослать сборку", ex.Message); }
        finally { IsBusy = false; ProgressText = ""; }
    }

    private void RefreshCommands()
    {
        CheckUpdatesCommand.RaiseCanExecuteChanged(); InstallUpdateCommand.RaiseCanExecuteChanged();
        ImportLocalPackCommand.RaiseCanExecuteChanged(); PublishPackCommand.RaiseCanExecuteChanged();
    }
}
