using System.Windows;
using System.Windows.Threading;
using CraftHost.Models;
using CraftHost.Services;
using CraftHost.ViewModels;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace CraftHost;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private WinForms.NotifyIcon? _tray;
    private bool _shutdownStarted;
    private bool _trayHintShown;

    public MainWindow? Shell { get; private set; }
    public MainViewModel? ViewModel { get; private set; }
    public AppServices? Services { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, @"Local\CraftHost.SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                MessageBox.Show("CraftHost уже запущен. Откройте его окно из значка в системном трее.", "CraftHost",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            string[] args = e.Args ?? Array.Empty<string>();
            bool startMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            string? dataDir = ReadOption(args, "--data-dir");

            var paths = new AppPaths(dataDir);
            paths.EnsureCreated();
            var appLog = new AppLog(paths.AppLogFile);
            var settingsService = new SettingsService(paths);
            AppSettings settings = settingsService.Load();
            var propertiesService = new ServerPropertiesService();
            propertiesService.SyncSettingsFromFile(settings.Server);

            var javaLocator = new JavaLocator();
            if (string.IsNullOrWhiteSpace(settings.Server.JavaPath) || !File.Exists(settings.Server.JavaPath))
            {
                IReadOnlyList<JavaInfo> javas = await javaLocator.DiscoverAsync();
                JavaInfo? recommended = JavaLocator.PickRecommended(javas, settings.Server.MinecraftVersion);
                if (recommended != null)
                {
                    settings.Server.JavaPath = recommended.Path;
                    appLog.Write($"Автоматически выбрана Java {recommended.Version}: {recommended.Path}");
                }
            }
            settingsService.Save(settings);

            var backupService = new BackupService();
            var launchBuilder = new LaunchPlanBuilder();
            var serverManager = new ServerManager(settingsService, paths, appLog, backupService, launchBuilder);
            var runtimes = new ServerRuntimeRegistry(settingsService, paths, appLog, backupService, launchBuilder, serverManager);
            var modsService = new ModsService();
            var modpackService = new ModpackService();
            var monitor = new SystemMonitorService(() => serverManager.ProcessId, () => settingsService.Settings.Server.ServerDirectory);
            var addresses = new NetworkAddressResolver();
            var pingService = new MinecraftPingService();
            var coreDownloadService = new CoreDownloadService();
            var banService = new BanService(settingsService, serverManager);
            var scheduler = new SchedulerService(settingsService, serverManager, paths);
            var telegramUsers = new TelegramUserStore(settingsService, paths);
            var customCommands = new CustomCommandService(settingsService, serverManager, paths);
            customCommands.Regenerate();
            var playerVisuals = new PlayerVisualService(paths);
            var telegramBot = new TelegramBotService(settingsService, serverManager, monitor, backupService, addresses, appLog, bans: banService, users: telegramUsers, runtimes: runtimes, modpacks: modpackService);
            var autoShutdown = new AutoShutdownService(settingsService, serverManager, text =>
            {
                if (settingsService.Settings.Telegram.Enabled && settingsService.Settings.Telegram.NotifyAutoShutdown)
                    return telegramBot.BroadcastToAllAsync(text);
                return Task.FromResult(0);
            });
            scheduler.TelegramBroadcast = text => telegramBot.BroadcastToAllAsync(text);
            telegramBot.AttachScheduler(scheduler);
            var autoStart = new AutoStartService(appLog);
            var firewall = new FirewallService();
            var blueMap = new BlueMapService(settingsService, addresses, javaLocator);
            telegramBot.AttachBlueMap(blueMap);
            var dialogs = new DialogService();

            Services = new AppServices
            {
                Paths = paths,
                AppLog = appLog,
                SettingsService = settingsService,
                PropertiesService = propertiesService,
                JavaLocator = javaLocator,
                CoreDownloadService = coreDownloadService,
                Addresses = addresses,
                PingService = pingService,
                BackupService = backupService,
                LaunchPlanBuilder = launchBuilder,
                ServerManager = serverManager,
                Players = new PlayerService(settingsService, serverManager),
                Bans = banService,
                ItemIcons = new ItemIconService(settingsService),
                ItemCatalog = new ItemCatalogService(settingsService),
                BlueMap = blueMap,
                Scheduler = scheduler,
                TelegramUsers = telegramUsers,
                CustomCommands = customCommands,
                AutoShutdown = autoShutdown,
                PlayerVisuals = playerVisuals,
                Monitor = monitor,
                TelegramBot = telegramBot,
                AutoStart = autoStart,
                Firewall = firewall,
                Dialogs = dialogs,
                Runtimes = runtimes,
                Mods = modsService,
                Modpacks = modpackService,
                Provisioning = new ServerProvisioningService(coreDownloadService, modpackService, propertiesService, javaLocator),
                AppUpdate = new AppUpdateService()
            };

            ViewModel = new MainViewModel(Services);
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;

            Shell = new MainWindow { DataContext = ViewModel };
            MainWindow = Shell;
            CreateTrayIcon();
            monitor.Start();

            if (!startMinimized)
            {
                Shell.Show();
            }
            else if (settings.Preferences.MinimizeToTrayOnClose)
            {
                ShowTrayHint();
            }
            else
            {
                Shell.Show();
            }

            _ = InitializeViewModelAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось запустить CraftHost:\n\n" + ex.Message, "CraftHost", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task InitializeViewModelAsync()
    {
        try
        {
            if (ViewModel != null) await ViewModel.InitializeAsync();
            if (ViewModel != null) _ = ViewModel.Servers.GlobalAppSettings.AutoCheckOnStartupAsync();
        }
        catch (Exception ex)
        {
            Services?.AppLog.Write("Ошибка инициализации: " + ex.Message);
        }
    }

    private static string? ReadOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }
        return null;
    }

    private void CreateTrayIcon()
    {
        Drawing.Icon icon;
        try
        {
            string? exe = Environment.ProcessPath;
            icon = (exe != null ? Drawing.Icon.ExtractAssociatedIcon(exe) : null) ?? Drawing.SystemIcons.Application;
        }
        catch
        {
            icon = Drawing.SystemIcons.Application;
        }

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Открыть CraftHost", null, (_, _) => Dispatcher.BeginInvoke(ShowShell));
        menu.Items.Add("Запустить сервер", null, (_, _) => Dispatcher.BeginInvoke(new Action(async () =>
        {
            ShowShell();
            if (ViewModel != null) await ViewModel.StartServerAsync();
        })));
        menu.Items.Add("Остановить сервер", null, (_, _) => Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (ViewModel != null) await ViewModel.StopServerAsync();
        })));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Dispatcher.BeginInvoke(new Action(async () => await ShutdownGracefullyAsync())));

        _tray = new WinForms.NotifyIcon
        {
            Icon = icon,
            Text = "CraftHost — сервер остановлен",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowShell);
        UpdateTrayStatus(Services?.ServerManager.Status ?? ServerStatus.Stopped);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Status) && ViewModel != null)
        {
            UpdateTrayStatus(ViewModel.Status);
        }
    }

    private void UpdateTrayStatus(ServerStatus status)
    {
        if (_tray == null) return;
        string text = status switch
        {
            ServerStatus.Running => "CraftHost — сервер работает",
            ServerStatus.Starting => "CraftHost — сервер запускается",
            ServerStatus.Stopping => "CraftHost — сервер останавливается",
            ServerStatus.Crashed => "CraftHost — аварийное завершение",
            _ => "CraftHost — сервер остановлен"
        };
        _tray.Text = text;
    }

    public void ShowShell()
    {
        if (Shell == null) return;
        if (!Shell.IsVisible) Shell.Show();
        if (Shell.WindowState == WindowState.Minimized) Shell.WindowState = WindowState.Normal;
        Shell.Activate();
        Shell.Topmost = true;
        Shell.Topmost = false;
        Shell.Focus();
    }

    public void ShowTrayHint()
    {
        if (_tray == null || _trayHintShown) return;
        _trayHintShown = true;
        try
        {
            _tray.ShowBalloonTip(3500, "CraftHost свёрнут в трей",
                "Приложение продолжает работать: сервер и Telegram-бот доступны. Нажмите на значок, чтобы открыть окно.",
                WinForms.ToolTipIcon.Info);
        }
        catch
        {
            // Balloon tips могут быть отключены в Windows.
        }
    }

    public async Task ShutdownGracefullyAsync()
    {
        if (_shutdownStarted) return;
        _shutdownStarted = true;

        try
        {
            if (_tray != null) _tray.Visible = false;
            if (Services != null)
            {
                try { await Services.TelegramBot.StopAsync(); } catch { }
            }
            if (ViewModel != null)
            {
                try { await ViewModel.ShutdownAsync(); } catch { }
            }
        }
        finally
        {
            Shell?.AllowClose();
            Shutdown();
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Services?.AppLog.Write("Необработанная ошибка: " + e.Exception);
        MessageBox.Show("Произошла непредвиденная ошибка:\n\n" + e.Exception.Message, "CraftHost",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _tray?.Dispose(); } catch { }
        try { ViewModel?.Dispose(); } catch { }
        try { Services?.Monitor.Dispose(); } catch { }
        try { Services?.ServerManager.Dispose(); } catch { }
        try { Services?.Runtimes.Dispose(); } catch { }
        try { Services?.Modpacks.Dispose(); } catch { }
        try { Services?.AppUpdate.Dispose(); } catch { }
        try { Services?.TelegramBot.Dispose(); } catch { }
        try
        {
            if (_instanceMutex != null)
            {
                _instanceMutex.ReleaseMutex();
                _instanceMutex.Dispose();
            }
        }
        catch
        {
            // ignore
        }
        base.OnExit(e);
    }
}
