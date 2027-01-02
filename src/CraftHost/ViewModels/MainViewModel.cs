using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed class NavigationItem : ObservableObject
{
    private bool _isSelected;

    public string Title { get; init; } = "";
    public string Glyph { get; init; } = "";
    public string PageKey { get; init; } = "";
    public MahApps.Metro.IconPacks.PackIconMaterialKind IconKind { get; init; } = MahApps.Metro.IconPacks.PackIconMaterialKind.CircleOutline;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly SettingsService _settingsService;
    private readonly ServerManager _server;
    private readonly IDialogService _dialogs;
    private readonly AppLog _appLog;
    private readonly CancellationTokenSource _lifetimeCts = new();

    private object _currentPage;
    private ServerStatus _status = ServerStatus.Stopped;
    private bool _isBusy;
    private string _sidebarMemoryText = "";
    private string _sidebarJavaText = "";
    private string _sidebarPortText = "";
    private string _sidebarWorldText = "";
    private string _sidebarCoreText = "";
    private string _snackbarMessage = "";
    private Visibility _snackbarVisibility = Visibility.Collapsed;
    private Brush _snackbarBrush = Brushes.SteelBlue;
    private CancellationTokenSource? _snackbarCts;

    public ConsoleViewModel Console { get; }
    public DashboardViewModel Dashboard { get; }
    public PlayersViewModel Players { get; }
    public MapViewModel Map { get; }
    public VanillaMapViewModel VanillaMap { get; }
    public SchedulerViewModel Scheduler { get; }
    public CommandsViewModel Commands { get; }
    public SettingsViewModel Settings { get; }
    public BackupsViewModel Backups { get; }
    public TelegramViewModel Telegram { get; }
    public ModsViewModel Mods { get; }
    public ServersViewModel Servers { get; }
    public ServerTelegramViewModel ServerTelegram { get; }

    public ObservableCollection<NavigationItem> NavigationItems { get; } = new();

    public object CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!SetProperty(ref _currentPage, value)) return;
            OnPropertyChanged(nameof(IsServerHome));
            OnPropertyChanged(nameof(SidebarVisibility));
            OnPropertyChanged(nameof(SidebarColumnWidth));
        }
    }
    public bool IsServerHome => CurrentPage is ServersViewModel;

    public void OpenOfflineMap()
    {
        CurrentPage = VanillaMap;
        foreach (NavigationItem item in NavigationItems) item.IsSelected = item.PageKey == "map";
        VanillaMap.OnNavigatedTo();
    }

    public void OpenBlueMapPage()
    {
        CurrentPage = Map;
        foreach (NavigationItem item in NavigationItems) item.IsSelected = item.PageKey == "map";
        Map.OnNavigatedTo();
    }
    public Visibility SidebarVisibility => IsServerHome ? Visibility.Collapsed : Visibility.Visible;
    public GridLength SidebarColumnWidth => IsServerHome ? new GridLength(0) : new GridLength(238);

    public void OpenGlobalBotSettings()
    {
        Navigate("servers");
        Servers.SelectHomeTab("telegram");
    }

    public ServerStatus Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            StartServerCommand.RaiseCanExecuteChanged();
            StopServerCommand.RaiseCanExecuteChanged();
            RestartServerCommand.RaiseCanExecuteChanged();
            Dashboard.RefreshCommands();
        }
    }

    public string SidebarMemoryText { get => _sidebarMemoryText; private set => SetProperty(ref _sidebarMemoryText, value); }
    public string SidebarJavaText { get => _sidebarJavaText; private set => SetProperty(ref _sidebarJavaText, value); }
    public string SidebarPortText { get => _sidebarPortText; private set => SetProperty(ref _sidebarPortText, value); }
    public string SidebarWorldText { get => _sidebarWorldText; private set => SetProperty(ref _sidebarWorldText, value); }
    public string SidebarCoreText { get => _sidebarCoreText; private set => SetProperty(ref _sidebarCoreText, value); }

    public string SnackbarMessage { get => _snackbarMessage; private set => SetProperty(ref _snackbarMessage, value); }
    public Visibility SnackbarVisibility { get => _snackbarVisibility; private set => SetProperty(ref _snackbarVisibility, value); }
    public Brush SnackbarBrush { get => _snackbarBrush; private set => SetProperty(ref _snackbarBrush, value); }

    public RelayCommand<string> SelectPageCommand { get; }
    public AsyncRelayCommand StartServerCommand { get; }
    public AsyncRelayCommand StopServerCommand { get; }
    public AsyncRelayCommand RestartServerCommand { get; }

    public MainViewModel(AppServices services)
    {
        _services = services;
        _settingsService = services.SettingsService;
        _server = services.ServerManager;
        _dialogs = services.Dialogs;
        _appLog = services.AppLog;
        _status = _server.Status;

        Console = new ConsoleViewModel(_server, Notify);
        Dashboard = new DashboardViewModel(this, services.Monitor, _server, Console, _settingsService, services.Addresses, services.PingService, services.Firewall, _dialogs);
        Players = new PlayersViewModel(this, _server, services.Players, services.Bans, services.ItemIcons, services.ItemCatalog, _dialogs, _settingsService, services.PlayerVisuals);
        Map = new MapViewModel(this, _server, services.BlueMap, _settingsService, _dialogs);
        VanillaMap = new VanillaMapViewModel(this, _settingsService, _server, services.VanillaMaps, _dialogs);
        Scheduler = new SchedulerViewModel(this, services.Scheduler, _dialogs);
        Commands = new CommandsViewModel(this, services.CustomCommands, _settingsService, _dialogs);
        Settings = new SettingsViewModel(this, _settingsService, services.PropertiesService, services.JavaLocator, services.CoreDownloadService, _dialogs, services.AutoStart, _appLog, services.TelegramUsers);
        Mods = new ModsViewModel(this, services);
        Servers = new ServersViewModel(this, services);
        ServerTelegram = new ServerTelegramViewModel(this, services);
        Backups = new BackupsViewModel(this, _server, services.BackupService, _settingsService, _dialogs);
        Telegram = new TelegramViewModel(this, _settingsService, services.TelegramBot, _dialogs, services.TelegramUsers, services.BlueMap);

        NavigationItems.Add(new NavigationItem { Title = "Обзор", PageKey = "dashboard", IsSelected = true, IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.ViewDashboard });
        NavigationItems.Add(new NavigationItem { Title = "Игроки", PageKey = "players", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.AccountGroup });
        NavigationItems.Add(new NavigationItem { Title = "Карта", PageKey = "map", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.MapOutline });
        NavigationItems.Add(new NavigationItem { Title = "Планировщик", PageKey = "scheduler", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.CalendarClockOutline });
        NavigationItems.Add(new NavigationItem { Title = "Моды", PageKey = "mods", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.PuzzleOutline });
        NavigationItems.Add(new NavigationItem { Title = "Команды", PageKey = "commands", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.Console });
        NavigationItems.Add(new NavigationItem { Title = "Консоль", PageKey = "console", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.Console });
        NavigationItems.Add(new NavigationItem { Title = "Резервные копии", PageKey = "backups", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.DatabaseOutline });
        NavigationItems.Add(new NavigationItem { Title = "Telegram участники", PageKey = "telegram", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.SendCircleOutline });
        NavigationItems.Add(new NavigationItem { Title = "Настройки", PageKey = "settings", IconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.CogOutline });

        _currentPage = Servers;
        SelectPageCommand = new RelayCommand<string>(key => { if (key != null) Navigate(key); });
        StartServerCommand = new AsyncRelayCommand(StartServerAsync, () => !IsBusy && Status is ServerStatus.Stopped or ServerStatus.Crashed);
        StopServerCommand = new AsyncRelayCommand(StopServerAsync, () => !IsBusy && Status is ServerStatus.Running or ServerStatus.Starting);
        RestartServerCommand = new AsyncRelayCommand(RestartServerAsync, () => !IsBusy && Status is ServerStatus.Running or ServerStatus.Starting);

        _server.StatusChanged += OnServerStatusChanged;
        RefreshSummary();
    }

    public async Task InitializeAsync()
    {
        await Settings.InitializeAsync();
        RefreshSummary();
        Dashboard.RefreshServerInfo();
        await Telegram.ApplyFromSettingsAsync();
    }

    private void OnServerStatusChanged(ServerStatusChangedEventArgs args)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Status = args.NewStatus;
            StartServerCommand.RaiseCanExecuteChanged();
            StopServerCommand.RaiseCanExecuteChanged();
            RestartServerCommand.RaiseCanExecuteChanged();
            Dashboard.RefreshCommands();
        });
    }

    public void Navigate(string key)
    {
        object? page = key switch
        {
            "servers" => Servers,
            "dashboard" => Dashboard,
            "players" => Players,
            "map" => VanillaMap,
            "scheduler" => Scheduler,
            "mods" => Mods,
            "commands" => Commands,
            "console" => Console,
            "backups" => Backups,
            "telegram" => ServerTelegram,
            "settings" => Settings,
            _ => null
        };
        if (page == null) return;

        CurrentPage = page;
        foreach (NavigationItem item in NavigationItems) item.IsSelected = item.PageKey == key;

        switch (page)
        {
            case DashboardViewModel dashboard: dashboard.OnNavigatedTo(); break;
            case PlayersViewModel players: players.OnNavigatedTo(); break;
            case MapViewModel map: map.OnNavigatedTo(); break;
            case VanillaMapViewModel vanillaMap: vanillaMap.OnNavigatedTo(); break;
            case SchedulerViewModel scheduler: scheduler.OnNavigatedTo(); break;
            case CommandsViewModel commands: commands.OnNavigatedTo(); break;
            case ConsoleViewModel console: console.OnNavigatedTo(); break;
            case BackupsViewModel backups: backups.OnNavigatedTo(); break;
            case ModsViewModel mods: mods.OnNavigatedTo(); break;
            case ServerTelegramViewModel members: members.Refresh(); break;
            case ServersViewModel servers: servers.RefreshCards(); break;
        }
    }

    public void RefreshSummary()
    {
        ServerSettings s = _settingsService.Settings.Server;
        SidebarMemoryText = $"{s.MaxMemoryMb / 1024.0:0.#} ГБ";
        SidebarPortText = s.Port.ToString();
        SidebarWorldText = string.IsNullOrWhiteSpace(s.LevelName) ? "world" : s.LevelName;
        SidebarCoreText = $"{s.CoreType.ToDisplayName()} {s.MinecraftVersion}".Trim();

        if (s.CoreType == ServerCoreType.Script)
        {
            SidebarJavaText = "Не требуется (скрипт)";
        }
        else
        {
            JavaInfo? java = Settings.DetectedJavas.FirstOrDefault(j => string.Equals(j.Path, s.JavaPath, StringComparison.OrdinalIgnoreCase));
            if (java != null) SidebarJavaText = $"Java {java.Major} ({java.Version})";
            else if (!string.IsNullOrWhiteSpace(s.JavaPath) && File.Exists(s.JavaPath)) SidebarJavaText = "Java указана вручную";
            else SidebarJavaText = "Java не найдена";
        }

        Dashboard.RefreshServerInfo();
        Dashboard.RefreshCommands();
    }

    public async Task AfterServerSettingsSavedAsync()
    {
        RefreshSummary();
        Servers.RefreshCards();
        Dashboard.RefreshServerInfo();
        // Серверные настройки не должны перезапускать polling/HTTP Telegram-бота (потеря уведомлений об остановке).
        _services.ItemCatalog.Invalidate(_settingsService.Settings.Server.ServerDirectory);
        _services.ItemIcons.Invalidate(_settingsService.Settings.Server.ServerDirectory);
        await Task.CompletedTask;
    }

    public async Task OnActiveProfileChangedAsync(bool navigateToDashboard)
    {
        Settings.LoadFromSettings();
        RefreshSummary();
        Dashboard.RefreshServerInfo();
        Mods.OnNavigatedTo();
        Servers.RefreshCards();
        ServerTelegram.Refresh();
        _services.ItemCatalog.Invalidate(_settingsService.Settings.Server.ServerDirectory);
        _services.ItemIcons.Invalidate(_settingsService.Settings.Server.ServerDirectory);
        if (navigateToDashboard) Navigate("dashboard");
        await Task.CompletedTask;
    }

    private async Task<bool> EnsureConfiguredAsync()
    {
        string? issue = _server.ValidateConfiguration();
        if (issue == null) return true;
        await _dialogs.AlertAsync("Сервер ещё не готов к запуску",
            issue + "\n\nОткройте раздел «Настройки»: укажите папку сервера, Java и скачайте ядро (или выберите существующий JAR/скрипт).");
        Navigate("settings");
        return false;
    }

    private async Task<bool> StartWithEulaAsync()
    {
        try
        {
            await _server.StartAsync(eulaAccepted: _settingsService.Settings.Server.EulaAccepted);
            return true;
        }
        catch (EulaRequiredException)
        {
            bool accepted = await _dialogs.ConfirmAsync(
                "Minecraft EULA",
                "Для запуска сервера необходимо принять лицензионное соглашение Minecraft (EULA).\n\nНажимая «Принять и запустить», вы подтверждаете, что ознакомились с условиями и принимаете их.",
                "Принять и запустить", "Отмена",
                "Открыть текст Minecraft EULA", "https://www.minecraft.net/en-us/eula");
            if (!accepted)
            {
                Notify("Запуск отменён: Minecraft EULA не принята.", SnackbarKind.Info);
                return false;
            }

            _settingsService.Settings.Server.EulaAccepted = true;
            _settingsService.Save(_settingsService.Settings);
            await _server.StartAsync(eulaAccepted: true);
            return true;
        }
    }

    public async Task StartServerAsync()
    {
        if (IsBusy || _server.Status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping) return;
        if (!await EnsureConfiguredAsync()) return;

        IsBusy = true;
        try
        {
            if (await StartWithEulaAsync())
                Notify("Сервер запускается…", SnackbarKind.Info);
        }
        catch (Exception ex)
        {
            _appLog.Write("Ошибка запуска сервера: " + ex.Message);
            await _dialogs.AlertAsync("Не удалось запустить сервер", ex.Message);
            Notify("Ошибка запуска: " + ex.Message, SnackbarKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task StopServerAsync()
    {
        if (IsBusy) return;
        if (_server.Status is not (ServerStatus.Running or ServerStatus.Starting)) return;

        IsBusy = true;
        try
        {
            await _server.StopAsync();
            Notify("Сервер остановлен.", SnackbarKind.Info);
        }
        catch (Exception ex)
        {
            _appLog.Write("Ошибка остановки сервера: " + ex.Message);
            await _dialogs.AlertAsync("Не удалось остановить сервер", ex.Message);
            Notify("Ошибка остановки: " + ex.Message, SnackbarKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RestartServerAsync()
    {
        if (IsBusy) return;
        if (!await EnsureConfiguredAsync()) return;

        IsBusy = true;
        try
        {
            if (_server.Status is ServerStatus.Running or ServerStatus.Starting)
            {
                await _server.StopAsync();
            }
            if (_server.Status is ServerStatus.Stopped or ServerStatus.Crashed)
            {
                if (await StartWithEulaAsync())
                    Notify("Сервер перезапускается…", SnackbarKind.Info);
            }
        }
        catch (Exception ex)
        {
            _appLog.Write("Ошибка перезапуска сервера: " + ex.Message);
            await _dialogs.AlertAsync("Не удалось перезапустить сервер", ex.Message);
            Notify("Ошибка перезапуска: " + ex.Message, SnackbarKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Notify(string message, SnackbarKind kind)
    {
        if (!Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.BeginInvoke(() => Notify(message, kind));
            return;
        }

        SnackbarMessage = message;
        SnackbarBrush = kind switch
        {
            SnackbarKind.Success => BrushLookup.Get("AccentBrush", Brushes.MediumSeaGreen),
            SnackbarKind.Warning => BrushLookup.Get("WarningBrush", Brushes.Orange),
            SnackbarKind.Error => BrushLookup.Get("DangerBrush", Brushes.IndianRed),
            _ => BrushLookup.Get("SkyBrush", Brushes.SteelBlue)
        };
        SnackbarVisibility = Visibility.Visible;

        _snackbarCts?.Cancel();
        _snackbarCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _snackbarCts = cts;
        _ = HideSnackbarLaterAsync(cts.Token);
    }

    private async Task HideSnackbarLaterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4.5), ct);
            Application.Current?.Dispatcher.BeginInvoke(() => SnackbarVisibility = Visibility.Collapsed);
        }
        catch (OperationCanceledException)
        {
            // Показано новое уведомление или приложение закрывается.
        }
    }

    public async Task ShutdownAsync()
    {
        try { _lifetimeCts.Cancel(); } catch { }
        try
        {
            await _services.Runtimes.StopAllAsync();
            if (_server.Status is ServerStatus.Running or ServerStatus.Starting)
            {
                await _server.StopAsync();
            }
        }
        catch (Exception ex)
        {
            _appLog.Write("Ошибка остановки сервера при выходе: " + ex.Message);
        }
    }

    public void Dispose()
    {
        _server.StatusChanged -= OnServerStatusChanged;
        Dashboard.Dispose();
        Players.Dispose();
        Map.Dispose();
        Console.Dispose();
        Backups.Dispose();
        Map.Dispose();
        Scheduler.Dispose();
        Commands.Dispose();
        Telegram.Dispose();
        Servers.Dispose();
        ServerTelegram.Dispose();
        _services.Bans.Dispose();
        _services.Scheduler.Dispose();
        _services.CustomCommands.Dispose();
        _services.AutoShutdown.Dispose();
        _snackbarCts?.Cancel();
        _snackbarCts?.Dispose();
        _lifetimeCts.Dispose();
    }
}
