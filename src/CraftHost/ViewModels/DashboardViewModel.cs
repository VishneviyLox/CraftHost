using System.Collections.ObjectModel;
using System.Windows;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed class DashboardViewModel : ObservableObject, IDisposable
{
    private const int HistoryLength = 60;

    private readonly MainViewModel _main;
    private readonly SystemMonitorService _monitor;
    private readonly ServerManager _server;
    private readonly ConsoleViewModel _console;
    private readonly SettingsService _settingsService;
    private readonly NetworkAddressResolver _addresses;
    private readonly MinecraftPingService _ping;
    private readonly FirewallService _firewall;
    private readonly IDialogService _dialogs;

    private ServerStatus _status = ServerStatus.Stopped;
    private bool _isConfigured;
    private string _configurationIssue = "";
    private string _serverName = "";
    private string _coreDisplay = "";
    private string _versionDisplay = "";
    private string _addressDisplay = "";
    private string _connectionAddressesText = "";
    private string _localAddressDisplay = "";
    private string _portText = "";
    private string _worldDisplay = "world";
    private string _playersText = "—";
    private string _playersSubText = "";
    private string _uptimeText = "—";
    private string _allocatedMemoryText = "";
    private string _allocatedMemorySubText = "";
    private string _serverCpuText = "—";
    private string _serverMemoryText = "—";
    private string _serverMemoryBarText = "";
    private double _processMemoryPercent;

    private double _cpuPercent;
    private string _cpuPercentText = "0%";
    private string _cpuSubText = "";
    private double[] _cpuHistory = new double[HistoryLength];

    private double _ramPercent;
    private string _ramPercentText = "0%";
    private string _ramSubText = "";
    private double[] _ramHistory = new double[HistoryLength];

    private string _diskTitle = "Диск";
    private double _diskPercent;
    private string _diskPercentText = "0%";
    private string _diskSubText = "";
    private double[] _diskHistory = new double[HistoryLength];

    private string _networkText = "0 Б/с";
    private string _networkSubText = "↓ 0 Б/с   ↑ 0 Б/с";
    private double[] _networkHistory = new double[HistoryLength];

    private DateTime _lastPing = DateTime.MinValue;
    private DateTime _lastPublicIpCheck = DateTime.MinValue;
    private bool _pingInFlight;
    private LogEntry? _lastRecentEntry;
    private int _lastRecentCount;

    public ObservableCollection<LogEntry> RecentEvents { get; } = new();
    public bool HasRecentEvents => RecentEvents.Count > 0;

    public ServerStatus Status => _status;
    public bool IsRunning => _status == ServerStatus.Running;
    public bool IsStarting => _status == ServerStatus.Starting;
    public bool IsStopping => _status == ServerStatus.Stopping;
    public bool IsCrashed => _status == ServerStatus.Crashed;
    public bool IsStopped => _status is ServerStatus.Stopped or ServerStatus.Crashed;
    public bool IsActive => _status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping;
    public bool ShowStopButton => _status is ServerStatus.Running or ServerStatus.Starting;
    public bool IsConfigured { get => _isConfigured; private set => SetProperty(ref _isConfigured, value); }
    public bool HasConfigurationIssue => !IsConfigured;
    public string ConfigurationIssue { get => _configurationIssue; private set => SetProperty(ref _configurationIssue, value); }
    public string ServerName { get => _serverName; private set => SetProperty(ref _serverName, value); }
    public string CoreDisplay { get => _coreDisplay; private set => SetProperty(ref _coreDisplay, value); }
    public string VersionDisplay { get => _versionDisplay; private set => SetProperty(ref _versionDisplay, value); }
    public string AddressDisplay { get => _addressDisplay; private set => SetProperty(ref _addressDisplay, value); }
    public string ConnectionAddressesText { get => _connectionAddressesText; private set => SetProperty(ref _connectionAddressesText, value); }
    public string LocalAddressDisplay { get => _localAddressDisplay; private set => SetProperty(ref _localAddressDisplay, value); }
    public string PortText { get => _portText; private set => SetProperty(ref _portText, value); }
    public string WorldDisplay { get => _worldDisplay; private set => SetProperty(ref _worldDisplay, value); }
    public string PlayersText { get => _playersText; private set => SetProperty(ref _playersText, value); }
    public string PlayersSubText { get => _playersSubText; private set => SetProperty(ref _playersSubText, value); }
    public string UptimeText { get => _uptimeText; private set => SetProperty(ref _uptimeText, value); }
    public string AllocatedMemoryText { get => _allocatedMemoryText; private set => SetProperty(ref _allocatedMemoryText, value); }
    public string AllocatedMemorySubText { get => _allocatedMemorySubText; private set => SetProperty(ref _allocatedMemorySubText, value); }
    public string ServerCpuText { get => _serverCpuText; private set => SetProperty(ref _serverCpuText, value); }
    public string ServerMemoryText { get => _serverMemoryText; private set => SetProperty(ref _serverMemoryText, value); }
    public string ServerMemoryBarText { get => _serverMemoryBarText; private set => SetProperty(ref _serverMemoryBarText, value); }
    public double ProcessMemoryPercent { get => _processMemoryPercent; private set => SetProperty(ref _processMemoryPercent, value); }

    public double CpuPercent { get => _cpuPercent; private set => SetProperty(ref _cpuPercent, value); }
    public string CpuPercentText { get => _cpuPercentText; private set => SetProperty(ref _cpuPercentText, value); }
    public string CpuSubText { get => _cpuSubText; private set => SetProperty(ref _cpuSubText, value); }
    public double[] CpuHistory { get => _cpuHistory; private set => SetProperty(ref _cpuHistory, value); }

    public double RamPercent { get => _ramPercent; private set => SetProperty(ref _ramPercent, value); }
    public string RamPercentText { get => _ramPercentText; private set => SetProperty(ref _ramPercentText, value); }
    public string RamSubText { get => _ramSubText; private set => SetProperty(ref _ramSubText, value); }
    public double[] RamHistory { get => _ramHistory; private set => SetProperty(ref _ramHistory, value); }

    public string DiskTitle { get => _diskTitle; private set => SetProperty(ref _diskTitle, value); }
    public double DiskPercent { get => _diskPercent; private set => SetProperty(ref _diskPercent, value); }
    public string DiskPercentText { get => _diskPercentText; private set => SetProperty(ref _diskPercentText, value); }
    public string DiskSubText { get => _diskSubText; private set => SetProperty(ref _diskSubText, value); }
    public double[] DiskHistory { get => _diskHistory; private set => SetProperty(ref _diskHistory, value); }

    public string NetworkText { get => _networkText; private set => SetProperty(ref _networkText, value); }
    public string NetworkSubText { get => _networkSubText; private set => SetProperty(ref _networkSubText, value); }
    public double[] NetworkHistory { get => _networkHistory; private set => SetProperty(ref _networkHistory, value); }

    public AsyncRelayCommand StartCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand RestartCommand { get; }
    public RelayCommand CopyAddressCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand ConfigureCommand { get; }
    public RelayCommand OpenConsoleCommand { get; }
    public RelayCommand OpenTelegramCommand { get; }
    public AsyncRelayCommand AllowFirewallCommand { get; }

    public DashboardViewModel(
        MainViewModel main,
        SystemMonitorService monitor,
        ServerManager server,
        ConsoleViewModel console,
        SettingsService settingsService,
        NetworkAddressResolver addresses,
        MinecraftPingService ping,
        FirewallService firewall,
        IDialogService dialogs)
    {
        _main = main;
        _monitor = monitor;
        _server = server;
        _console = console;
        _settingsService = settingsService;
        _addresses = addresses;
        _ping = ping;
        _firewall = firewall;
        _dialogs = dialogs;

        StartCommand = new AsyncRelayCommand(() => _main.StartServerAsync(), () => IsStopped && IsConfigured && !_main.IsBusy);
        StopCommand = new AsyncRelayCommand(() => _main.StopServerAsync(), () => _status is ServerStatus.Running or ServerStatus.Starting && !_main.IsBusy);
        RestartCommand = new AsyncRelayCommand(() => _main.RestartServerAsync(), () => IsConfigured && _status is ServerStatus.Running or ServerStatus.Starting && !_main.IsBusy);
        CopyAddressCommand = new RelayCommand(CopyAddress);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        ConfigureCommand = new RelayCommand(() => _main.Navigate("settings"));
        OpenConsoleCommand = new RelayCommand(() => _main.Navigate("console"));
        OpenTelegramCommand = new RelayCommand(() => _main.Navigate("telegram"));
        AllowFirewallCommand = new AsyncRelayCommand(AllowFirewallAsync);

        _monitor.SnapshotUpdated += OnSnapshotUpdated;
        _server.StatusChanged += OnStatusChanged;

        RefreshServerInfo();
        ApplyStatus(_server.Status);
        if (_monitor.Latest is { } snapshot) ApplySnapshot(snapshot);
    }

    private void OnSnapshotUpdated(ResourceSnapshot snapshot)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
    }

    private void OnStatusChanged(ServerStatusChangedEventArgs args)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            ApplyStatus(args.NewStatus);
            RefreshServerInfo();
            if (args.NewStatus == ServerStatus.Running)
            {
                _lastPing = DateTime.MinValue;
                _lastPublicIpCheck = DateTime.MinValue;
                _ = RefreshPublicIpAsync();
            }
        });
    }

    public void RefreshServerInfo()
    {
        ServerSettings s = _settingsService.Settings.Server;
        ServerName = s.ServerDisplayName;
        CoreDisplay = $"{s.CoreType.ToDisplayName()} {s.MinecraftVersion}".Trim();
        VersionDisplay = s.MinecraftVersion;
        PortText = s.Port.ToString();
        WorldDisplay = string.IsNullOrWhiteSpace(s.LevelName) ? "world" : s.LevelName;
        AllocatedMemoryText = $"{s.MaxMemoryMb / 1024.0:0.#} ГБ";
        AllocatedMemorySubText = $"мин. {s.MinMemoryMb} МБ · макс. {s.MaxMemoryMb} МБ";

        // Адреса для подключения: если запущен Radmin VPN, он удобнее публичного IP
        // (не требует проброса порта на роутере). Остальные адреса показываем подсказкой.
        string lan = _addresses.GetLocalAddress();
        string? radmin = _addresses.GetRadminAddress();
        string? hamachi = _addresses.GetHamachiAddress();
        string publicIp = _addresses.GetCachedPublicIp();
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(radmin))
        {
            AddressDisplay = $"{radmin}:{s.Port}";
            lines.Add($"Публичный IP: {publicIp}:{s.Port} (нужен проброс порта)");
        }
        else
        {
            AddressDisplay = $"{publicIp}:{s.Port}";
        }
        if (!string.IsNullOrWhiteSpace(hamachi)) lines.Add($"Hamachi: {hamachi}:{s.Port}");
        lines.Add($"Локальная сеть: {lan}:{s.Port}");
        lines.Add($"На этом ПК: 127.0.0.1:{s.Port}");
        ConnectionAddressesText = string.Join("\n", lines);
        LocalAddressDisplay = $"127.0.0.1:{s.Port}";

        string? issue = _server.ValidateConfiguration();
        IsConfigured = issue == null;
        ConfigurationIssue = issue ?? "";
        OnPropertyChanged(nameof(HasConfigurationIssue));
        OnPropertyChanged(nameof(IsConfigured));

        if (!IsActive)
        {
            PlayersSubText = "Сервер остановлен";
        }
        else
        {
            PlayersSubText = $"макс. {s.MaxPlayers}";
        }

        StartCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        RestartCommand.RaiseCanExecuteChanged();
    }

    private void ApplyStatus(ServerStatus status)
    {
        _status = status;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsStarting));
        OnPropertyChanged(nameof(IsStopping));
        OnPropertyChanged(nameof(IsCrashed));
        OnPropertyChanged(nameof(IsStopped));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(ShowStopButton));

        ServerSettings s = _settingsService.Settings.Server;
        if (status == ServerStatus.Running)
        {
            PlayersText = $"{_server.GetPlayerCount()}/{s.MaxPlayers}";
            PlayersSubText = $"макс. {s.MaxPlayers}";
            UptimeText = FormatUptime(DateTime.UtcNow - _server.StartedAt);
        }
        else if (status == ServerStatus.Starting)
        {
            PlayersText = $"0/{s.MaxPlayers}";
            PlayersSubText = "Сервер запускается…";
            UptimeText = FormatUptime(DateTime.UtcNow - _server.StartedAt);
            ServerCpuText = "—";
            ServerMemoryText = "—";
            ServerMemoryBarText = $"0 из {s.MaxMemoryMb / 1024.0:0.#} ГБ";
            ProcessMemoryPercent = 0;
        }
        else
        {
            PlayersText = "—";
            PlayersSubText = status == ServerStatus.Stopping ? "Сервер останавливается…" : "Сервер остановлен";
            UptimeText = "—";
            ServerCpuText = "—";
            ServerMemoryText = "—";
            ServerMemoryBarText = $"0 из {s.MaxMemoryMb / 1024.0:0.#} ГБ";
            ProcessMemoryPercent = 0;
        }

        StartCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        RestartCommand.RaiseCanExecuteChanged();
    }

    private void ApplySnapshot(ResourceSnapshot snapshot)
    {
        CpuPercent = snapshot.CpuPercent;
        CpuPercentText = $"{snapshot.CpuPercent:0}%";
        CpuSubText = $"{snapshot.ProcessorCount} потоков · {snapshot.CpuName}";
        CpuHistory = Push(CpuHistory, snapshot.CpuPercent);

        RamPercent = snapshot.RamPercent;
        RamPercentText = $"{snapshot.RamPercent:0}%";
        RamSubText = $"{FormatBytes(snapshot.RamUsedBytes)} из {FormatBytes(snapshot.RamTotalBytes)}";
        RamHistory = Push(RamHistory, snapshot.RamPercent);

        if (snapshot.DiskTotalBytes > 0)
        {
            DiskTitle = snapshot.DiskName;
            DiskPercent = snapshot.DiskPercent;
            DiskPercentText = $"{snapshot.DiskPercent:0}%";
            DiskSubText = $"{FormatBytes(snapshot.DiskUsedBytes)} из {FormatBytes(snapshot.DiskTotalBytes)}";
            DiskHistory = Push(DiskHistory, snapshot.DiskPercent);
        }

        NetworkText = FormatSpeed(snapshot.NetworkDownBytesPerSec + snapshot.NetworkUpBytesPerSec);
        NetworkSubText = $"↓ {FormatSpeed(snapshot.NetworkDownBytesPerSec)}   ↑ {FormatSpeed(snapshot.NetworkUpBytesPerSec)}";
        NetworkHistory = Push(NetworkHistory, snapshot.NetworkDownBytesPerSec + snapshot.NetworkUpBytesPerSec);

        ServerSettings s = _settingsService.Settings.Server;
        if (_status is ServerStatus.Running or ServerStatus.Starting)
        {
            UptimeText = FormatUptime(DateTime.UtcNow - _server.StartedAt);
            if (snapshot.ServerRunning)
            {
                ServerCpuText = $"{snapshot.ServerCpuPercent:0.0}%";
                ServerMemoryText = FormatBytes(snapshot.ServerMemoryBytes);
                ServerMemoryBarText = $"{FormatBytes(snapshot.ServerMemoryBytes)} из {s.MaxMemoryMb / 1024.0:0.#} ГБ";
                double maxBytes = Math.Max(1, s.MaxMemoryMb * 1024.0 * 1024.0);
                ProcessMemoryPercent = Math.Clamp(snapshot.ServerMemoryBytes * 100.0 / maxBytes, 0, 100);
            }
        }

        UpdateRecentEvents();

        if (_status == ServerStatus.Running && !_pingInFlight && DateTime.UtcNow - _lastPing > TimeSpan.FromSeconds(5))
        {
            _ = PingAsync();
        }
    }

    private void UpdateRecentEvents()
    {
        int count = _console.Entries.Count;
        if (count == 0)
        {
            if (RecentEvents.Count > 0)
            {
                RecentEvents.Clear();
                OnPropertyChanged(nameof(HasRecentEvents));
            }
            _lastRecentEntry = null;
            _lastRecentCount = 0;
            return;
        }

        LogEntry? last = _console.Entries[^1];
        if (ReferenceEquals(last, _lastRecentEntry) && count == _lastRecentCount) return;
        _lastRecentEntry = last;
        _lastRecentCount = count;

        RecentEvents.Clear();
        foreach (LogEntry entry in _console.Entries.Reverse().Take(7)) RecentEvents.Add(entry);
        OnPropertyChanged(nameof(HasRecentEvents));
    }

    private async Task PingAsync()
    {
        if (_pingInFlight) return;
        _pingInFlight = true;
        _lastPing = DateTime.UtcNow;
        try
        {
            ServerSettings s = _settingsService.Settings.Server;
            ServerPingResult? result = await _ping.PingAsync("127.0.0.1", s.Port);
            if (_status != ServerStatus.Running) return;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_status != ServerStatus.Running) return;
                if (result != null)
                {
                    PlayersText = $"{result.OnlinePlayers}/{Math.Max(1, result.MaxPlayers)}";
                    PlayersSubText = string.IsNullOrWhiteSpace(result.VersionName)
                        ? $"макс. {result.MaxPlayers}"
                        : $"макс. {result.MaxPlayers} · {result.VersionName}";
                }
                else
                {
                    PlayersText = $"{_server.GetPlayerCount()}/{s.MaxPlayers}";
                    PlayersSubText = $"макс. {s.MaxPlayers} · сервер ещё не отвечает";
                }
            });
        }
        catch
        {
            // Ping — необязательная функция, ошибки не показываем.
        }
        finally
        {
            _pingInFlight = false;
        }
    }

    private async Task RefreshPublicIpAsync()
    {
        if (DateTime.UtcNow - _lastPublicIpCheck < TimeSpan.FromMinutes(3)) return;
        _lastPublicIpCheck = DateTime.UtcNow;
        try
        {
            string? ip = await _addresses.GetPublicIpAsync();
            if (ip != null)
            {
                Application.Current?.Dispatcher.BeginInvoke(RefreshServerInfo);
            }
        }
        catch
        {
            // ignore
        }
    }

    private void CopyAddress()
    {
        try
        {
            Clipboard.SetText(AddressDisplay);
            _main.Notify($"Адрес скопирован: {AddressDisplay}", SnackbarKind.Success);
        }
        catch
        {
            _main.Notify("Не удалось скопировать адрес в буфер обмена.", SnackbarKind.Warning);
        }
    }

    private async Task AllowFirewallAsync()
    {
        ServerSettings s = _settingsService.Settings.Server;
        int? voicePort = _firewall.GetVoiceChatUdpPort(s.ServerDirectory);
        if (_firewall.IsRulePresent() && _firewall.IsVoiceRulePresent(voicePort))
        {
            _main.Notify("Правила брандмауэра для сервера уже добавлены.", SnackbarKind.Success);
            return;
        }

        try
        {
            _main.Notify("Подтвердите запрос Windows (UAC) на добавление правил брандмауэра…", SnackbarKind.Info);
            bool ok = await _firewall.EnsureRuleAsync(s.Port, s.JavaPath, voicePort);
            string voiceNote = voicePort is int vp ? $", voice chat UDP {vp}" : "";
            _main.Notify(ok ? $"Доступ разрешён в брандмауэре Windows (TCP {s.Port}{voiceNote})." : "Правила брандмауэра не добавлены.", ok ? SnackbarKind.Success : SnackbarKind.Warning);
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось настроить брандмауэр", ex.Message);
        }
    }

    private async void OpenFolder()
    {
        string dir = _settingsService.Settings.Server.ServerDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            await _dialogs.AlertAsync("Папка сервера ещё не создана",
                "Скачайте ядро во вкладке «Настройки» или укажите существующую папку сервера.");
            return;
        }
        _dialogs.OpenFolder(dir);
    }

    public void OnNavigatedTo()
    {
        RefreshServerInfo();
        ApplyStatus(_server.Status);
        _lastPublicIpCheck = DateTime.MinValue;
        _ = RefreshPublicIpAsync();
    }

    public void RefreshCommands()
    {
        StartCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        RestartCommand.RaiseCanExecuteChanged();
    }

    private static double[] Push(double[] source, double value)
    {
        var next = new double[source.Length];
        Array.Copy(source, 1, next, 0, source.Length - 1);
        next[^1] = value;
        return next;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        return FormatBytes((long)Math.Max(0, bytesPerSecond)) + "/с";
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        if (uptime.TotalSeconds < 1) return "меньше секунды";
        if (uptime.TotalMinutes < 1) return $"{(int)uptime.TotalSeconds} с";
        if (uptime.TotalHours < 1) return $"{(int)uptime.TotalMinutes} мин {uptime.Seconds} с";
        if (uptime.TotalDays < 1) return $"{(int)uptime.TotalHours} ч {uptime.Minutes} мин";
        return $"{(int)uptime.TotalDays} д {uptime.Hours} ч {uptime.Minutes} мин";
    }

    public void Dispose()
    {
        _monitor.SnapshotUpdated -= OnSnapshotUpdated;
        _server.StatusChanged -= OnStatusChanged;
    }
}
