using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;
using CraftHost.Views.Dialogs;

namespace CraftHost.ViewModels;

public sealed class ServerCardViewModel : ObservableObject
{
    public ServerProfile Profile { get; }
    public string Id => Profile.Id;
    public string Name => Profile.Name;
    public MahApps.Metro.IconPacks.PackIconMaterialKind IconKind =>
        Enum.TryParse<MahApps.Metro.IconPacks.PackIconMaterialKind>(Profile.IconKind, out var kind)
            ? kind : MahApps.Metro.IconPacks.PackIconMaterialKind.Server;
    public string Subtitle => $"{Profile.Settings.CoreType.ToDisplayName()} {Profile.Settings.MinecraftVersion} · порт {Profile.Settings.Port}";
    public string Directory => Profile.Settings.ServerDirectory;
    public System.Windows.Media.ImageSource? AvatarImage => ServerIconService.LoadForUi(Profile.Settings.ServerDirectory);
    public bool HasAvatarImage => AvatarImage != null;
    public string MemoryText => $"{Profile.Settings.MaxMemoryMb / 1024.0:0.#} ГБ ОЗУ · до {Profile.Settings.MaxPlayers} игроков";
    public string ModpackBadge => !string.IsNullOrWhiteSpace(Profile.Modpack.GitHubUrl)
        ? (Profile.Modpack.UpdateAvailable ? $"Обновление {Profile.Modpack.LatestTag}" : $"GitHub · {Profile.Modpack.InstalledTag}")
        : "Локальный сервер";
    public string NetworkBadge
    {
        get
        {
            var modes = Profile.NetworkModes;
            if (modes == null || modes.Count == 0) return "Локальная сеть";
            var labels = new List<string>();
            if (modes.Contains("Radmin")) labels.Add("Radmin");
            if (modes.Contains("Hamachi")) labels.Add("Hamachi");
            if (modes.Contains("PortForward")) labels.Add("Проброс порта");
            return labels.Count > 0 ? string.Join(" + ", labels) : "Локальная сеть";
        }
    }

    private ServerStatus _status;
    public ServerStatus Status { get => _status; set { if (SetProperty(ref _status, value)) { OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(ToggleText)); } } }
    public string StatusText => Status switch { ServerStatus.Running => "● Работает", ServerStatus.Starting => "● Запускается…", ServerStatus.Stopping => "● Останавливается…", ServerStatus.Crashed => "● Сбой", _ => "● Остановлен" };
    public string ToggleText => Status is ServerStatus.Running or ServerStatus.Starting ? "Остановить" : "Запустить";

    private string _progressText = "";
    public string ProgressText { get => _progressText; set { if (SetProperty(ref _progressText, value)) OnPropertyChanged(nameof(HasProgress)); } }
    public bool HasProgress => !string.IsNullOrWhiteSpace(ProgressText);
    public string AllowedText => Profile.MembersExplicitlyConfigured || Profile.AllowedTelegramUserIds.Count > 0
        ? $"Игроков Telegram в списке: {Profile.AllowedTelegramUserIds.Count}"
        : "Telegram: старый общий список (настройте участников)";

    private long _lastAvatarStamp = long.MinValue;
    public void RefreshAvatar()
    {
        string path = ServerIconService.GetIconPath(Profile.Settings.ServerDirectory);
        long stamp = System.IO.File.Exists(path) ? System.IO.File.GetLastWriteTimeUtc(path).Ticks : 0L;
        if (stamp == _lastAvatarStamp) return;
        _lastAvatarStamp = stamp;
        OnPropertyChanged(nameof(AvatarImage));
        OnPropertyChanged(nameof(HasAvatarImage));
    }
    public ServerCardViewModel(ServerProfile profile) { Profile = profile; }
}

public sealed class AddServerCardItem { }

public sealed class ServersViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly AppServices _services;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, string> _progressById = new();

    public ObservableCollection<ServerCardViewModel> Cards { get; } = new();
    public ObservableCollection<object> HomeTiles { get; } = new();
    public bool HasCards => Cards.Count > 0;
    public bool HasNoCards => Cards.Count == 0;
    public TelegramViewModel GlobalTelegram => _main.Telegram;
    public GlobalAppSettingsViewModel GlobalAppSettings { get; }
    public RelayCommand<string> SelectHomeTabCommand { get; }

    private string _selectedHomeTab = "servers";
    public string SelectedHomeTab { get => _selectedHomeTab; private set { if (SetProperty(ref _selectedHomeTab, value)) { OnPropertyChanged(nameof(IsServersTab)); OnPropertyChanged(nameof(IsTelegramTab)); OnPropertyChanged(nameof(IsAppSettingsTab)); } } }
    public bool IsServersTab => SelectedHomeTab == "servers";
    public bool IsTelegramTab => SelectedHomeTab == "telegram";
    public bool IsAppSettingsTab => SelectedHomeTab == "app";

    public void SelectHomeTab(string tab)
    {
        SelectedHomeTab = tab is "telegram" or "app" ? tab : "servers";
        if (IsTelegramTab) _main.Telegram.LoadFromSettings();
        else if (IsAppSettingsTab) GlobalAppSettings.Load();
    }

    public AsyncRelayCommand CreateServerCommand { get; }
    public RelayCommand<string> OpenServerCommand { get; }
    public AsyncRelayCommand<string> ToggleServerCommand { get; }
    public AsyncRelayCommand<string> DeleteServerCommand { get; }
    public RelayCommand<string> CopyInviteCommand { get; }
    public RelayCommand<string> OpenModsCommand { get; }

    public ServersViewModel(MainViewModel main, AppServices services)
    {
        _main = main;
        _services = services;
        GlobalAppSettings = new GlobalAppSettingsViewModel(services);
        SelectHomeTabCommand = new RelayCommand<string>(tab => { if (tab != null) SelectHomeTab(tab); });
        CreateServerCommand = new AsyncRelayCommand(CreateServerAsync);
        OpenServerCommand = new RelayCommand<string>(id => { if (id != null) OpenServer(id); });
        ToggleServerCommand = new AsyncRelayCommand<string>(ToggleServerAsync);
        DeleteServerCommand = new AsyncRelayCommand<string>(DeleteServerAsync);
        CopyInviteCommand = new RelayCommand<string>(id => { if (id != null) CopyInvite(id); });
        OpenModsCommand = new RelayCommand<string>(id =>
        {
            if (id == null) return;
            if (OpenServer(id)) _main.Navigate("mods");
        });

        RefreshCards();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => RefreshLiveStatuses();
        _timer.Start();
    }

    public void RefreshCards()
    {
        var current = Cards.ToDictionary(c => c.Id);
        Cards.Clear();
        foreach (ServerProfile p in _services.SettingsService.Settings.Profiles)
        {
            var card = current.TryGetValue(p.Id, out var old) ? old : new ServerCardViewModel(p);
            if (_progressById.TryGetValue(p.Id, out string? progress)) card.ProgressText = progress;
            Cards.Add(card);
        }
        HomeTiles.Clear();
        foreach (ServerCardViewModel card in Cards) HomeTiles.Add(card);
        HomeTiles.Add(new AddServerCardItem());
        OnPropertyChanged(nameof(HasCards)); OnPropertyChanged(nameof(HasNoCards));
        RefreshLiveStatuses();
    }

    public void RefreshLiveStatuses()
    {
        foreach (ServerCardViewModel card in Cards)
        {
            card.Status = _services.Runtimes.GetStatus(card.Id);
            card.RefreshAvatar();
            if (card.Id == _services.SettingsService.Settings.ActiveProfileId && !_progressById.ContainsKey(card.Id))
                card.ProgressText = "";
        }
    }

    public async Task CreateServerAsync()
    {
        int nextPort = ServerWizardViewModel.SuggestFreePort(_services.SettingsService.Settings.Profiles.Select(p => p.Settings.Port));
        var vm = new ServerWizardViewModel(_services.Paths, _services.SettingsService.Settings.Profiles.Select(p => p.Settings.Port)) { Port = nextPort };
        vm.SetDefaultDirectoryRoot(_services.Paths.ServersRootDirectory);
        var dialog = new ServerWizardDialog(vm);
        Window? owner = Application.Current?.MainWindow;
        if (owner is { IsVisible: true }) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (dialog.ShowDialog() != true || dialog.Result == null) return;

        (ServerProfile profile, ProvisioningOptions options) = dialog.Result.Value;
        string fullDir = Path.GetFullPath(profile.Settings.ServerDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (_services.SettingsService.Settings.Profiles.Any(p => string.Equals(Path.GetFullPath(p.Settings.ServerDirectory).TrimEnd(Path.DirectorySeparatorChar), fullDir, StringComparison.OrdinalIgnoreCase)))
        {
            await _services.Dialogs.AlertAsync("Папка уже используется", "У каждого сервера должна быть своя папка. Выберите другую папку в мастере — файлы существующего сервера не будут перезаписаны.");
            return;
        }

        // Профиль сразу появляется на главной; основная панель переключается на него, когда сервер остановлен.
        if (_services.ServerManager.Status is ServerStatus.Stopped or ServerStatus.Crashed)
        {
            _services.SettingsService.AddProfile(profile, makeActive: true);
            await _main.OnActiveProfileChangedAsync(navigateToDashboard: false);
        }
        else
        {
            _services.SettingsService.AddProfile(profile, makeActive: false);
            _services.SettingsService.Save(_services.SettingsService.Settings);
        }
        RefreshCards();

        System.Windows.Threading.Dispatcher ui = Application.Current?.Dispatcher ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;
        _ = Task.Run(async () =>
        {
            var progress = new Progress<string>(message =>
            {
                _progressById[profile.Id] = message;
                ServerCardViewModel? card = Cards.FirstOrDefault(c => c.Id == profile.Id);
                if (card != null) card.ProgressText = message;
            });
            try
            {
                await _services.Provisioning.PrepareAsync(profile, options, progress, _lifetime.Token).ConfigureAwait(false);
                try
                {
                    await Task.WhenAll(
                        _services.ItemCatalog.EnsureBuiltForAsync(profile.Settings.ServerDirectory, profile.Settings.LevelName, profile.Settings.MinecraftVersion, false, _lifetime.Token),
                        _services.ItemIcons.EnsureIndexForAsync(profile.Settings.ServerDirectory, false, _lifetime.Token));
                }
                catch { /* каталог перестроится лениво при открытии инвентаря */ }
                await ui.InvokeAsync(() =>
                {
                    _progressById.Remove(profile.Id);
                    _services.SettingsService.Save(_services.SettingsService.Settings);
                    RefreshCards();
                    _main.Notify($"Сервер «{profile.Name}» готов к первому запуску!", SnackbarKind.Success);
                });
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _services.AppLog.Write($"Ошибка подготовки сервера {profile.Name}: {ex.Message}");
                await ui.InvokeAsync(() =>
                {
                    string shortError = ex.Message.Length > 180 ? ex.Message[..180] + "…" : ex.Message;
                    _progressById.Remove(profile.Id);
                    _main.Notify("Подготовка сервера: " + shortError, SnackbarKind.Error);
                    RefreshCards();
                    if (Cards.FirstOrDefault(c => c.Id == profile.Id) is { } failed)
                    {
                        failed.ProgressText = "Ошибка подготовки: " + shortError;
                        _progressById[profile.Id] = failed.ProgressText;
                    }
                });
            }
        });
    }

    public bool OpenServer(string profileId)
    {
        if (profileId == _services.SettingsService.Settings.ActiveProfileId)
        {
            _main.Navigate("dashboard");
            return true;
        }
        if (_services.ServerManager.Status is not (ServerStatus.Stopped or ServerStatus.Crashed))
        {
            _main.Notify("Основная панель занята работающим сервером. Запускать, останавливать и смотреть другие серверы можно прямо с этой страницы или в Telegram.", SnackbarKind.Warning);
            return false;
        }
        if (!_services.SettingsService.SwitchProfile(profileId)) return false;
        ServerProfile? p = _services.SettingsService.ActiveProfile;
        if (p != null)
        {
            _services.PropertiesService.SyncSettingsFromFile(p.Settings);
            _services.SettingsService.Save(_services.SettingsService.Settings);
        }
        _ = _main.OnActiveProfileChangedAsync(navigateToDashboard: true);
        RefreshCards();
        return true;
    }

    private async Task ToggleServerAsync(string? profileId)
    {
        if (profileId == null) return;
        ServerProfile? profile = _services.SettingsService.Settings.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile == null) return;
        ServerManager manager = _services.Runtimes.GetManager(profileId);
        try
        {
            if (manager.Status is ServerStatus.Running or ServerStatus.Starting)
            {
                await manager.StopAsync();
                return;
            }
            string? issue = manager.ValidateConfiguration();
            if (issue != null)
            {
                bool open = await _services.Dialogs.ConfirmAsync("Сервер ещё не готов", issue + "\n\nОткрыть настройки этого сервера? (если сейчас работает другой сервер в основной панели — сначала остановите его)", "Открыть настройки");
                if (open && OpenServer(profileId)) _main.Navigate("settings");
                return;
            }
            if (!profile.Settings.EulaAccepted)
            {
                bool accepted = await _services.Dialogs.ConfirmAsync("Minecraft EULA", $"Для запуска «{profile.Name}» нужно принять лицензионное соглашение Minecraft (EULA).", "Принять и запустить", "Отмена", "Текст EULA", "https://www.minecraft.net/en-us/eula");
                if (!accepted) return;
                profile.Settings.EulaAccepted = true;
                _services.SettingsService.Save(_services.SettingsService.Settings);
            }
            await manager.StartAsync(profile.Settings.EulaAccepted);
        }
        catch (Exception ex)
        {
            await _services.Dialogs.AlertAsync($"Не удалось запустить «{profile.Name}»", ex.Message);
        }
        finally { RefreshLiveStatuses(); }
    }

    private async Task DeleteServerAsync(string? profileId)
    {
        if (profileId == null) return;
        if (_services.Runtimes.GetManager(profileId).Status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping)
        {
            await _services.Dialogs.AlertAsync("Сервер запущен", "Сначала остановите этот сервер, затем удалите его из списка.");
            return;
        }
        await DeleteServerWithConfirmationAsync(profileId);
    }

    /// <summary>Общее удаление сервера (карточка и «Настройки»): требует ввода слова УДАЛИТЬ, файлы мира на диске сохраняются.</summary>
    public async Task<bool> DeleteServerWithConfirmationAsync(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return false;
        if (_services.Runtimes.GetManager(profileId).Status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping)
        {
            await _services.Dialogs.AlertAsync("Сервер запущен", "Сначала остановите этот сервер, затем удалите его.");
            return false;
        }
        ServerProfile? profile = _services.SettingsService.Settings.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile == null) return false;

        var dialog = new DeletePlayerDialog(
            $"Удалить сервер «{profile.Name}»?",
            $"Сервер будет удалён из CraftHost. Для подтверждения введите УДАЛИТЬ.",
            $"Файлы на диске НЕ удаляются: папка, мир, моды и бэкапы останутся в {profile.Settings.ServerDirectory}. При необходимости вы сможете удалить эту папку вручную.");
        Window? owner = Application.Current?.MainWindow;
        if (owner is { IsVisible: true }) { dialog.Owner = owner; dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (dialog.ShowDialog() != true) return false;

        bool wasActive = _services.SettingsService.Settings.ActiveProfileId == profileId;
        _services.SettingsService.RemoveProfile(profileId);
        if (wasActive) await _main.OnActiveProfileChangedAsync(navigateToDashboard: false);
        RefreshCards();
        return true;
    }

    private void CopyInvite(string profileId)
    {
        ServerProfile? p = _services.SettingsService.Settings.Profiles.FirstOrDefault(x => x.Id == profileId);
        if (p == null) return;
        var modes = p.NetworkModes ?? new List<string>();
        var lines = new List<string>
        {
            $"🎮 Приглашаю на сервер «{p.Name}»!",
            $"Версия: {p.Settings.MinecraftVersion} ({p.Settings.CoreType.ToDisplayName()})"
        };
        string networkCreds = string.IsNullOrWhiteSpace(p.NetworkName) ? "уточните у друга" : p.NetworkName;
        if (!string.IsNullOrWhiteSpace(p.NetworkPassword)) networkCreds += " / пароль: " + p.NetworkPassword;
        bool listed = false;
        if (modes.Contains("Radmin"))
        {
            string ip = _services.Addresses.GetRadminAddress() ?? _services.Addresses.GetLocalAddress();
            lines.Add($"🟣 Radmin VPN: {ip}:{p.Settings.Port} (сеть «{networkCreds}», radmin-vpn.com)");
            listed = true;
        }
        if (modes.Contains("Hamachi"))
        {
            string ip = _services.Addresses.GetHamachiAddress() ?? _services.Addresses.GetLocalAddress();
            lines.Add($"🟡 Hamachi: {ip}:{p.Settings.Port} (сеть «{networkCreds}», vpn.net)");
            listed = true;
        }
        if (modes.Contains("PortForward") || !listed)
        {
            string ip = modes.Contains("PortForward") ? _services.Addresses.GetCachedPublicIp() : _services.Addresses.GetLocalAddress();
            lines.Add($"🌐 {(modes.Contains("PortForward") ? "Публичный IP (проброс порта)" : "Локальная сеть")}: {ip}:{p.Settings.Port}");
        }
        lines.Add("В Minecraft: Сетевая игра → Прямое подключение → вставьте нужный адрес.");
        if (!string.IsNullOrWhiteSpace(p.Modpack.GitHubUrl))
            lines.Add($"Сборка / обновление: {p.Modpack.GitHubUrl}");
        try { Clipboard.SetText(string.Join("\n", lines)); _main.Notify("Инвайт с адресом и инструкцией скопирован в буфер обмена.", SnackbarKind.Success); }
        catch (Exception ex) { _main.Notify("Не удалось скопировать в буфер: " + ex.Message, SnackbarKind.Warning); }
    }

    public void ChangeAvatar(string profileId)
    {
        ServerProfile? p = _services.SettingsService.Settings.Profiles.FirstOrDefault(x => x.Id == profileId);
        if (p == null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Аватар сервера для списка Minecraft", Filter = "Изображения (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|PNG (*.png)|*.png|Все файлы (*.*)|*.*" };
        if (dialog.ShowDialog(Application.Current?.MainWindow) != true) return;
        try
        {
            ServerIconService.SaveAsMinecraftIcon(dialog.FileName, p.Settings.ServerDirectory);
            ServersRefreshProfileCards();
            _main.Notify("Аватар сохранён как server-icon.png (64×64). В списке серверов Minecraft он обновится после перезапуска сервера.", SnackbarKind.Success);
        }
        catch (Exception ex) { _main.Notify("Не удалось сохранить аватар: " + ex.Message, SnackbarKind.Error); }
    }

    public void RemoveAvatar(string profileId)
    {
        ServerProfile? p = _services.SettingsService.Settings.Profiles.FirstOrDefault(x => x.Id == profileId);
        if (p == null) return;
        try { ServerIconService.RemoveIcon(p.Settings.ServerDirectory); RefreshCards(); _main.Notify("Аватар убран — снова отображается векторная иконка сервера.", SnackbarKind.Info); }
        catch (Exception ex) { _main.Notify("Не удалось удалить аватар: " + ex.Message, SnackbarKind.Error); }
    }

    private void ServersRefreshProfileCards() => RefreshCards();

    public Task ToggleServerAsyncPublic(string id) => ToggleServerAsync(id);
    public Task DeleteServerAsyncPublic(string id) => DeleteServerAsync(id);
    public void CopyInvitePublic(string id) => CopyInvite(id);
    public void OpenModsPublic(string id) { if (OpenServer(id)) _main.Navigate("mods"); }

    public void Dispose()
    {
        _timer.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
