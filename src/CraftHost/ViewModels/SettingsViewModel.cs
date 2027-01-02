using System.Collections.ObjectModel;
using System.IO;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed record ColorOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record TimeUnitOption(string Label, int Seconds)
{
    public override string ToString() => Label;
}

public sealed class ServerAccessUserItem : ObservableObject
{
    private bool _isAllowed;
    public long Id { get; init; }
    public string DisplayName { get; init; } = "";
    public string RoleText { get; init; } = "";
    public bool IsAllowed { get => _isAllowed; set => SetProperty(ref _isAllowed, value); }
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly SettingsService _settingsService;
    private readonly ServerPropertiesService _propertiesService;
    private readonly JavaLocator _javaLocator;
    private readonly CoreDownloadService _downloadService;
    private readonly IDialogService _dialogs;
    private readonly AutoStartService _autoStart;
    private readonly AppLog _appLog;
    private readonly TelegramUserStore? _userStore;
    public ObservableCollection<ServerAccessUserItem> TelegramAccessUsers { get; } = new();

    private bool _loading;
    private string _serverDirectory = "";
    private ColorOption _selectedPrefixColor = new("gold", "Золотой");
    private ColorOption _selectedTextColor = new("yellow", "Жёлтый");

    public IReadOnlyList<ColorOption> ServerMessageColors { get; } =
    [
        new("gold", "Золотой"),
        new("yellow", "Жёлтый"),
        new("aqua", "Бирюзовый"),
        new("green", "Зелёный"),
        new("red", "Красный"),
        new("light_purple", "Розовый"),
        new("white", "Белый"),
        new("gray", "Серый"),
        new("dark_aqua", "Тёмно-бирюзовый"),
        new("dark_green", "Тёмно-зелёный"),
        new("dark_blue", "Тёмно-синий"),
        new("dark_purple", "Тёмно-фиолетовый"),
        new("dark_red", "Тёмно-красный"),
        new("dark_gray", "Тёмно-серый"),
        new("blue", "Синий"),
        new("black", "Чёрный")
    ];

    public ColorOption SelectedPrefixColor { get => _selectedPrefixColor; set => SetProperty(ref _selectedPrefixColor, value); }
    public ColorOption SelectedTextColor { get => _selectedTextColor; set => SetProperty(ref _selectedTextColor, value); }
    private CoreTypeOption? _selectedCoreType;
    private string _minecraftVersion = "";
    private string _jarPath = "";
    private string _javaPath = "";
    private JavaInfo? _selectedDetectedJava;
    private string _minMemoryText = "";
    private string _maxMemoryText = "";
    private string _jvmArguments = "";
    private string _programArguments = "";
    private string _portText = "";
    private string _levelName = "world";
    private string? _selectedWorldFolder;
    private string _serverDisplayName = "";
    private string _motd = "";
    private string _maxPlayersText = "";
    private string _difficulty = "normal";
    private string _gamemode = "survival";
    private bool _onlineMode;
    private bool _pvp;
    private bool _whiteList;
    private string _viewDistanceText = "";
    private string _simulationDistanceText = "";
    private string _stopTimeoutText = "";
    private bool _autoRestart;
    private bool _backupBeforeStart;
    private bool _backupOnStop;
    private string _backupRetentionText = "";
    private bool _minimizeToTray;
    private bool _runAtStartup;
    private bool _autoShutdownEnabled;
    private string _autoShutdownIdleText = "10";
    private string _autoShutdownCountdownText = "60";
    private string _autoShutdownIdleValueText = "10";
    private string _autoShutdownCountdownValueText = "60";
    private TimeUnitOption? _selectedIdleUnit;
    private TimeUnitOption? _selectedCountdownUnit;
    private string _cpuLimitText = "30";
    private string _ramLimitText = "12";
    private string _diskLimitText = "50";
    private string _networkLimitText = "50";

    private DownloadCoreOption? _selectedDownloadCore;
    private string? _selectedDownloadVersion;
    private bool _isLoadingVersions;
    private bool _isDownloading;
    private double _downloadProgress;
    private string _downloadStatus = "";
    private string _propertiesStatus = "";
    private int _loadVersionsGeneration;

    public IReadOnlyList<CoreTypeOption> CoreTypes { get; } = Enum.GetValues<ServerCoreType>()
        .Select(t => new CoreTypeOption(t, t.ToDisplayName())).ToList();

    public IReadOnlyList<DownloadCoreOption> DownloadCores { get; } = Enum.GetValues<DownloadCore>()
        .Select(c => new DownloadCoreOption(c, c.ToDisplayName())).ToList();

    public IReadOnlyList<string> DifficultyOptions { get; } = ["peaceful", "easy", "normal", "hard"];
    public IReadOnlyList<string> GamemodeOptions { get; } = ["survival", "creative", "adventure", "spectator"];

    public ObservableCollection<string> DownloadVersions { get; } = new();
    public ObservableCollection<JavaInfo> DetectedJavas { get; } = new();
    public ObservableCollection<string> WorldFolders { get; } = new();

    public int TotalRamMb { get; } = (int)Math.Min(int.MaxValue, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024);
    public string TotalRamText => $"Всего ОЗУ на ПК: {TotalRamMb / 1024.0:0.#} ГБ";

    private bool _netRadmin = true, _netHamachi, _netPortForward;
    private string _networkName = "", _networkPassword = "";
    public bool UseRadmin { get => _netRadmin; set => SetProperty(ref _netRadmin, value); }
    public bool UseHamachi { get => _netHamachi; set => SetProperty(ref _netHamachi, value); }
    public bool UsePortForward { get => _netPortForward; set => SetProperty(ref _netPortForward, value); }
    public string NetworkName { get => _networkName; set => SetProperty(ref _networkName, value); }
    public string NetworkPassword { get => _networkPassword; set => SetProperty(ref _networkPassword, value); }

    public string ServerDirectory
    {
        get => _serverDirectory;
        set
        {
            if (SetProperty(ref _serverDirectory, value))
            {
                DownloadCoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public CoreTypeOption? SelectedCoreType
    {
        get => _selectedCoreType;
        set
        {
            if (!SetProperty(ref _selectedCoreType, value)) return;
            if (!_loading && value != null)
            {
                if (value.Value == ServerCoreType.Fabric && (JarPath == "server.jar" || string.IsNullOrWhiteSpace(JarPath)))
                    JarPath = "fabric-server-launch.jar";
                else if (value.Value != ServerCoreType.Fabric && JarPath == "fabric-server-launch.jar")
                    JarPath = "server.jar";
            }
            OnPropertyChanged(nameof(IsScriptCore));
            OnPropertyChanged(nameof(CorePathLabel));
            OnPropertyChanged(nameof(CorePathHint));
            OnPropertyChanged(nameof(ProgramArgumentsHint));
        }
    }

    public bool IsScriptCore => SelectedCoreType?.Value == ServerCoreType.Script;
    public string CorePathLabel => IsScriptCore ? "Скрипт запуска" : "Файл ядра (JAR или run.bat)";
    public string CorePathHint => SelectedCoreType?.Value switch
    {
        ServerCoreType.Script => "Поддерживаются .bat, .cmd, .ps1, .exe, .jar и .sh (для .sh нужен bash в PATH).",
        ServerCoreType.Forge or ServerCoreType.NeoForge => "Можно оставить server.jar или указать run.bat: CraftHost сам найдёт libraries/.../win_args.txt и запустит Forge/NeoForge напрямую.",
        ServerCoreType.CustomJar => "Путь к JAR относительно папки сервера или абсолютный. Аргументы запуска можно изменить ниже.",
        _ => "Файл в папке сервера. Для Vanilla/Paper/Purpur обычно server.jar, для Fabric — fabric-server-launch.jar."
    };
    public string ProgramArgumentsHint => IsScriptCore
        ? "Аргументы, которые будут переданы скрипту (можно оставить пустыми)."
        : "Аргументы после JAR. Для большинства серверов оставьте «nogui».";

    public string MinecraftVersion
    {
        get => _minecraftVersion;
        set => SetProperty(ref _minecraftVersion, value);
    }

    public string JarPath
    {
        get => _jarPath;
        set => SetProperty(ref _jarPath, value);
    }

    public string JavaPath
    {
        get => _javaPath;
        set
        {
            if (SetProperty(ref _javaPath, value) && !_loading)
            {
                JavaInfo? match = DetectedJavas.FirstOrDefault(j => string.Equals(j.Path, value, StringComparison.OrdinalIgnoreCase));
                if (!ReferenceEquals(_selectedDetectedJava, match))
                {
                    _selectedDetectedJava = match;
                    OnPropertyChanged(nameof(SelectedDetectedJava));
                }
            }
        }
    }

    public JavaInfo? SelectedDetectedJava
    {
        get => _selectedDetectedJava;
        set
        {
            if (!SetProperty(ref _selectedDetectedJava, value)) return;
            if (value != null && !_loading)
            {
                _javaPath = value.Path;
                OnPropertyChanged(nameof(JavaPath));
            }
        }
    }

    public string MinMemoryText { get => _minMemoryText; set => SetProperty(ref _minMemoryText, value); }
    public string MaxMemoryText { get => _maxMemoryText; set => SetProperty(ref _maxMemoryText, value); }
    public string JvmArguments { get => _jvmArguments; set => SetProperty(ref _jvmArguments, value); }
    public string ProgramArguments { get => _programArguments; set => SetProperty(ref _programArguments, value); }
    public string PortText { get => _portText; set => SetProperty(ref _portText, value); }

    /// <summary>Имя активного мира — ключ level-name в server.properties.</summary>
    public string LevelName
    {
        get => _levelName;
        set
        {
            if (!SetProperty(ref _levelName, value) || _loading) return;
            string? match = WorldFolders.FirstOrDefault(w => string.Equals(w, (value ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
            if (!string.Equals(_selectedWorldFolder, match, StringComparison.Ordinal))
            {
                _selectedWorldFolder = match;
                OnPropertyChanged(nameof(SelectedWorldFolder));
            }
        }
    }

    public string? SelectedWorldFolder
    {
        get => _selectedWorldFolder;
        set
        {
            if (!SetProperty(ref _selectedWorldFolder, value) || _loading) return;
            if (!string.IsNullOrWhiteSpace(value)) LevelName = value;
        }
    }

    public string ServerDisplayName { get => _serverDisplayName; set => SetProperty(ref _serverDisplayName, value); }
    public string Motd { get => _motd; set => SetProperty(ref _motd, value); }
    public string MaxPlayersText { get => _maxPlayersText; set => SetProperty(ref _maxPlayersText, value); }
    public string Difficulty { get => _difficulty; set => SetProperty(ref _difficulty, value); }
    public string Gamemode { get => _gamemode; set => SetProperty(ref _gamemode, value); }
    public bool OnlineMode { get => _onlineMode; set => SetProperty(ref _onlineMode, value); }
    public bool Pvp { get => _pvp; set => SetProperty(ref _pvp, value); }
    public bool WhiteList { get => _whiteList; set => SetProperty(ref _whiteList, value); }
    public string ViewDistanceText { get => _viewDistanceText; set => SetProperty(ref _viewDistanceText, value); }
    public string SimulationDistanceText { get => _simulationDistanceText; set => SetProperty(ref _simulationDistanceText, value); }
    public string StopTimeoutText { get => _stopTimeoutText; set => SetProperty(ref _stopTimeoutText, value); }
    public bool AutoRestart { get => _autoRestart; set => SetProperty(ref _autoRestart, value); }
    public bool BackupBeforeStart { get => _backupBeforeStart; set => SetProperty(ref _backupBeforeStart, value); }
    public bool BackupOnStop { get => _backupOnStop; set => SetProperty(ref _backupOnStop, value); }
    public string BackupRetentionText { get => _backupRetentionText; set => SetProperty(ref _backupRetentionText, value); }
    public bool MinimizeToTray { get => _minimizeToTray; set => SetProperty(ref _minimizeToTray, value); }
    public bool RunAtStartup { get => _runAtStartup; set => SetProperty(ref _runAtStartup, value); }
    public bool AutoShutdownEnabled { get => _autoShutdownEnabled; set => SetProperty(ref _autoShutdownEnabled, value); }
    public string AutoShutdownIdleText { get => _autoShutdownIdleText; set => SetProperty(ref _autoShutdownIdleText, value); }
    public string AutoShutdownCountdownText { get => _autoShutdownCountdownText; set => SetProperty(ref _autoShutdownCountdownText, value); }
    public IReadOnlyList<TimeUnitOption> TimeUnits { get; } = [new("Секунды", 1), new("Минуты", 60), new("Часы", 3600)];
    public string AutoShutdownIdleValueText { get => _autoShutdownIdleValueText; set => SetProperty(ref _autoShutdownIdleValueText, value); }
    public string AutoShutdownCountdownValueText { get => _autoShutdownCountdownValueText; set => SetProperty(ref _autoShutdownCountdownValueText, value); }
    public TimeUnitOption? SelectedIdleUnit { get => _selectedIdleUnit; set => SetProperty(ref _selectedIdleUnit, value); }
    public TimeUnitOption? SelectedCountdownUnit { get => _selectedCountdownUnit; set => SetProperty(ref _selectedCountdownUnit, value); }
    public string CpuLimitText { get => _cpuLimitText; set => SetProperty(ref _cpuLimitText, value); }
    public string RamLimitText { get => _ramLimitText; set => SetProperty(ref _ramLimitText, value); }
    public string DiskLimitText { get => _diskLimitText; set => SetProperty(ref _diskLimitText, value); }
    public string NetworkLimitText { get => _networkLimitText; set => SetProperty(ref _networkLimitText, value); }

    public DownloadCoreOption? SelectedDownloadCore
    {
        get => _selectedDownloadCore;
        set
        {
            if (!SetProperty(ref _selectedDownloadCore, value)) return;
            if (!_loading && value != null)
            {
                _ = LoadDownloadVersionsAsync(forceRefresh: false);
            }
        }
    }

    public string? SelectedDownloadVersion
    {
        get => _selectedDownloadVersion;
        set
        {
            if (SetProperty(ref _selectedDownloadVersion, value))
            {
                DownloadCoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsLoadingVersions
    {
        get => _isLoadingVersions;
        private set
        {
            if (SetProperty(ref _isLoadingVersions, value))
            {
                DownloadCoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (SetProperty(ref _isDownloading, value))
            {
                DownloadCoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public double DownloadProgress { get => _downloadProgress; private set => SetProperty(ref _downloadProgress, value); }
    public string DownloadStatus { get => _downloadStatus; private set => SetProperty(ref _downloadStatus, value); }
    public string PropertiesStatus { get => _propertiesStatus; set => SetProperty(ref _propertiesStatus, value); }

    public RelayCommand BrowseFolderCommand { get; }
    public RelayCommand BrowseJarCommand { get; }
    public RelayCommand BrowseJavaCommand { get; }
    public AsyncRelayCommand DetectJavaCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }
    public RelayCommand LoadPropertiesCommand { get; }
    public RelayCommand RefreshWorldsCommand { get; }
    public RelayCommand<string> SetMemoryPresetCommand { get; }
    public AsyncRelayCommand RefreshDownloadVersionsCommand { get; }
    public AsyncRelayCommand DownloadCoreCommand { get; }
    public RelayCommand<string> OpenManualDownloadCommand { get; }
    public AsyncRelayCommand DeleteServerCommand { get; }

    public SettingsViewModel(
        MainViewModel main,
        SettingsService settingsService,
        ServerPropertiesService propertiesService,
        JavaLocator javaLocator,
        CoreDownloadService downloadService,
        IDialogService dialogs,
        AutoStartService autoStart,
        AppLog appLog,
        TelegramUserStore? userStore = null)
    {
        _main = main;
        _settingsService = settingsService;
        _propertiesService = propertiesService;
        _javaLocator = javaLocator;
        _downloadService = downloadService;
        _dialogs = dialogs;
        _autoStart = autoStart;
        _appLog = appLog;
        _userStore = userStore;
        SelectAllTelegramUsersCommand = new RelayCommand(() => { foreach (var item in TelegramAccessUsers) item.IsAllowed = true; });

        BrowseFolderCommand = new RelayCommand(BrowseFolder);
        BrowseJarCommand = new RelayCommand(BrowseCoreFile);
        BrowseJavaCommand = new RelayCommand(BrowseJava);
        DetectJavaCommand = new AsyncRelayCommand(() => DetectJavaAsync(showMessage: true));
        SaveCommand = new AsyncRelayCommand(() => SaveAsync(showMessage: true));
        LoadPropertiesCommand = new RelayCommand(LoadPropertiesFromFolder);
        RefreshWorldsCommand = new RelayCommand(() => { RefreshWorlds(); _main.Notify(WorldFolders.Count > 0 ? $"Найдено миров: {WorldFolders.Count}." : "В папке сервера пока нет миров с level.dat — сервер создаст новый мир.", SnackbarKind.Info); });
        SetMemoryPresetCommand = new RelayCommand<string>(ApplyMemoryPreset);
        RefreshDownloadVersionsCommand = new AsyncRelayCommand(() => LoadDownloadVersionsAsync(forceRefresh: true));
        DownloadCoreCommand = new AsyncRelayCommand(DownloadCoreAsync, () => !IsDownloading && !IsLoadingVersions && SelectedDownloadVersion != null && !string.IsNullOrWhiteSpace(ServerDirectory));
        OpenManualDownloadCommand = new RelayCommand<string>(url => { if (!string.IsNullOrWhiteSpace(url)) _dialogs.OpenUrl(url); });
        DeleteServerCommand = new AsyncRelayCommand(DeleteCurrentServerAsync);

        LoadFromSettings();
    }

    private async Task DeleteCurrentServerAsync()
    {
        string? id = _settingsService.ActiveProfile?.Id
            ?? _settingsService.Settings.Profiles.FirstOrDefault(p => string.Equals(p.Settings.ServerDirectory, ServerDirectory, StringComparison.OrdinalIgnoreCase))?.Id;
        bool removed = await _main.Servers.DeleteServerWithConfirmationAsync(id);
        if (removed)
        {
            LoadFromSettings();
            _main.Navigate("servers");
        }
    }

    public void LoadFromSettings()
    {
        _loading = true;
        try
        {
            ServerSettings s = _settingsService.Settings.Server;
            ServerDirectory = s.ServerDirectory;
            SelectedCoreType = CoreTypes.FirstOrDefault(c => c.Value == s.CoreType) ?? CoreTypes[0];
            MinecraftVersion = s.MinecraftVersion;
            JarPath = s.JarPath;
            JavaPath = s.JavaPath;
            MinMemoryText = s.MinMemoryMb.ToString();
            MaxMemoryText = s.MaxMemoryMb.ToString();
            JvmArguments = s.JvmArguments;
            ProgramArguments = s.ProgramArguments;
            PortText = s.Port.ToString();
            LevelName = s.LevelName;
            ServerDisplayName = s.ServerDisplayName;
            Motd = s.Motd;
            ServerProfile? netProfile = _settingsService.ActiveProfile;
            List<string> modes = netProfile?.NetworkModes ?? new List<string> { "Radmin" };
            UseRadmin = modes.Contains("Radmin");
            UseHamachi = modes.Contains("Hamachi");
            UsePortForward = modes.Contains("PortForward");
            NetworkName = netProfile?.NetworkName ?? "";
            NetworkPassword = netProfile?.NetworkPassword ?? "";
            AppPreferences prefs = _settingsService.Settings.Preferences;
            SelectedPrefixColor = ServerMessageColors.FirstOrDefault(c => c.Value.Equals(prefs.ServerMessagePrefixColor, StringComparison.OrdinalIgnoreCase)) ?? ServerMessageColors[0];
            SelectedTextColor = ServerMessageColors.FirstOrDefault(c => c.Value.Equals(prefs.ServerMessageTextColor, StringComparison.OrdinalIgnoreCase)) ?? ServerMessageColors[1];
            MaxPlayersText = s.MaxPlayers.ToString();
            Difficulty = DifficultyOptions.Contains(s.Difficulty) ? s.Difficulty : "normal";
            Gamemode = GamemodeOptions.Contains(s.Gamemode) ? s.Gamemode : "survival";
            OnlineMode = s.OnlineMode;
            Pvp = s.Pvp;
            WhiteList = s.WhiteList;
            ViewDistanceText = s.ViewDistance.ToString();
            SimulationDistanceText = s.SimulationDistance.ToString();
            StopTimeoutText = s.StopTimeoutSeconds.ToString();
            AutoRestart = s.AutoRestart;
            BackupBeforeStart = s.BackupBeforeStart;
            BackupOnStop = s.BackupOnStop;
            BackupRetentionText = s.BackupRetentionCount.ToString();
            MinimizeToTray = _settingsService.Settings.Preferences.MinimizeToTrayOnClose;
            RunAtStartup = _settingsService.Settings.Preferences.RunAtStartup;
            AutoShutdownEnabled = prefs.AutoShutdownEnabled;
            int idleSeconds = prefs.AutoShutdownIdleSeconds > 0 ? prefs.AutoShutdownIdleSeconds : Math.Max(1, prefs.AutoShutdownIdleMinutes) * 60;
            TimeUnitOption idleUnit = idleSeconds >= 3600 && idleSeconds % 3600 == 0 ? TimeUnits[2] : idleSeconds >= 60 && idleSeconds % 60 == 0 ? TimeUnits[1] : TimeUnits[0];
            SelectedIdleUnit = idleUnit;
            AutoShutdownIdleValueText = (idleSeconds / idleUnit.Seconds).ToString();
            int countdownSeconds = Math.Max(5, prefs.AutoShutdownCountdownSeconds);
            TimeUnitOption countdownUnit = countdownSeconds >= 3600 && countdownSeconds % 3600 == 0 ? TimeUnits[2] : countdownSeconds >= 60 && countdownSeconds % 60 == 0 ? TimeUnits[1] : TimeUnits[0];
            SelectedCountdownUnit = countdownUnit;
            AutoShutdownCountdownValueText = (countdownSeconds / countdownUnit.Seconds).ToString();
            CpuLimitText = prefs.CpuLimitPercent.ToString();
            RamLimitText = prefs.RamLimitGb.ToString();
            DiskLimitText = prefs.DiskLimitGb.ToString();
            NetworkLimitText = prefs.NetworkLimitMbps.ToString();
            DownloadCore matching = s.CoreType.ToDownloadCore() ?? DownloadCore.Vanilla;
            SelectedDownloadCore = DownloadCores.FirstOrDefault(c => c.Value == matching) ?? DownloadCores[0];
            _selectedDetectedJava = DetectedJavas.FirstOrDefault(j => string.Equals(j.Path, s.JavaPath, StringComparison.OrdinalIgnoreCase));
            OnPropertyChanged(nameof(SelectedDetectedJava));
        }
        finally
        {
            _loading = false;
        }
        RefreshWorlds();
        RefreshTelegramAccessUsers();
    }

    private void RefreshTelegramAccessUsers()
    {
        TelegramAccessUsers.Clear();
        if (_userStore == null) return;
        ServerProfile? active = _settingsService.ActiveProfile;
        HashSet<long> allowed = new(active?.AllowedTelegramUserIds ?? new List<long>());
        bool all = active == null || active.AllowedTelegramUserIds.Count == 0;
        foreach (TelegramUser user in _userStore.GetUsers().Where(u => u.Status is TelegramUserStatus.Approved or TelegramUserStatus.Admin).OrderBy(u => u.DisplayName))
        {
            TelegramAccessUsers.Add(new ServerAccessUserItem
            {
                Id = user.Id,
                DisplayName = user.DisplayNameWithUsername,
                RoleText = user.Status == TelegramUserStatus.Admin ? "Админ" : "Игрок",
                IsAllowed = all || allowed.Contains(user.Id)
            });
        }
    }

    public RelayCommand SelectAllTelegramUsersCommand { get; }

    public async Task InitializeAsync()
    {
        await DetectJavaAsync(showMessage: false);
        await LoadDownloadVersionsAsync(forceRefresh: false);
    }

    private async Task DetectJavaAsync(bool showMessage)
    {
        try
        {
            IReadOnlyList<JavaInfo> javas = await _javaLocator.DiscoverAsync(forceRefresh: showMessage);
            DetectedJavas.Clear();
            foreach (JavaInfo info in javas) DetectedJavas.Add(info);

            if (DetectedJavas.Count == 0)
            {
                if (showMessage)
                    await _dialogs.AlertAsync("Java не найдена", "Не удалось найти java.exe. Установите Java 17 или 21 и укажите путь к java.exe вручную.");
                return;
            }

            JavaInfo? current = DetectedJavas.FirstOrDefault(j => string.Equals(j.Path, JavaPath, StringComparison.OrdinalIgnoreCase));
            JavaInfo? recommended = JavaLocator.PickRecommended(DetectedJavas, MinecraftVersion);
            JavaInfo? chosen = current ?? recommended;
            _loading = true;
            try
            {
                _selectedDetectedJava = chosen;
                OnPropertyChanged(nameof(SelectedDetectedJava));
                if (chosen != null)
                {
                    _javaPath = chosen.Path;
                    OnPropertyChanged(nameof(JavaPath));
                }
            }
            finally
            {
                _loading = false;
            }

            if (showMessage)
            {
                int target = JavaLocator.RequiredJavaMajor(MinecraftVersion);
                _main.Notify($"Найдено Java: {DetectedJavas.Count}. Для {MinecraftVersion} рекомендуется Java {target}.", SnackbarKind.Success);
            }
        }
        catch (Exception ex)
        {
            if (showMessage) await _dialogs.AlertAsync("Ошибка поиска Java", ex.Message);
        }
    }

    private async Task LoadDownloadVersionsAsync(bool forceRefresh)
    {
        DownloadCoreOption? option = SelectedDownloadCore;
        if (option == null) return;
        int generation = ++_loadVersionsGeneration;
        IsLoadingVersions = true;
        DownloadCoreCommand.RaiseCanExecuteChanged();
        string? preferred = MinecraftVersion;
        try
        {
            IReadOnlyList<string> versions = await _downloadService.GetVersionsAsync(option.Value, forceRefresh);
            if (generation != _loadVersionsGeneration) return;
            DownloadVersions.Clear();
            foreach (string version in versions) DownloadVersions.Add(version);
            string? pick = DownloadVersions.FirstOrDefault(v => string.Equals(v, preferred, StringComparison.OrdinalIgnoreCase)) ?? DownloadVersions.FirstOrDefault();
            SelectedDownloadVersion = pick;
            DownloadStatus = versions.Count > 0 ? $"Доступно версий: {versions.Count}" : "Список версий пуст.";
        }
        catch (Exception ex)
        {
            if (generation != _loadVersionsGeneration) return;
            DownloadVersions.Clear();
            SelectedDownloadVersion = null;
            DownloadStatus = "Не удалось загрузить список версий: " + ex.Message;
        }
        finally
        {
            if (generation == _loadVersionsGeneration)
            {
                IsLoadingVersions = false;
                DownloadCoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private async Task DownloadCoreAsync()
    {
        DownloadCoreOption? coreOption = SelectedDownloadCore;
        string? version = SelectedDownloadVersion;
        if (coreOption == null || string.IsNullOrWhiteSpace(version)) return;

        string dir = Environment.ExpandEnvironmentVariables((ServerDirectory ?? "").Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(dir))
        {
            await _dialogs.AlertAsync("Не указана папка", "Сначала выберите папку сервера.");
            return;
        }

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось создать папку", ex.Message);
            return;
        }

        IsDownloading = true;
        DownloadProgress = 0;
        DownloadStatus = "Подготовка к загрузке…";
        DownloadCoreCommand.RaiseCanExecuteChanged();
        var progress = new Progress<CoreDownloadProgress>(p =>
        {
            DownloadProgress = p.Percent < 0 ? 0 : p.Percent;
            DownloadStatus = p.Message;
        });

        try
        {
            CoreDownloadResult result = await _downloadService.DownloadAsync(coreOption.Value, version, dir, progress);
            _loading = true;
            try
            {
                SelectedCoreType = CoreTypes.FirstOrDefault(c => c.Value == result.CoreType) ?? SelectedCoreType;
                JarPath = result.FileName;
                MinecraftVersion = result.Version;
                ServerDirectory = dir;
            }
            finally
            {
                _loading = false;
            }

            DownloadProgress = 100;
            DownloadStatus = $"Готово: {result.DisplayName} → {result.FileName}";
            _appLog.Write($"Загружено ядро {result.DisplayName} в {dir}.");
            await SaveAsync(showMessage: false);
            _main.Notify($"Ядро {result.DisplayName} загружено и выбрано. Можно запускать сервер.", SnackbarKind.Success);
        }
        catch (Exception ex)
        {
            DownloadStatus = "Ошибка: " + ex.Message;
            await _dialogs.AlertAsync("Не удалось скачать ядро", ex.Message);
        }
        finally
        {
            IsDownloading = false;
            DownloadCoreCommand.RaiseCanExecuteChanged();
        }
    }

    private void ApplyMemoryPreset(string? preset)
    {
        if (!int.TryParse(preset, out int gb) || gb <= 0) return;
        int max = gb * 1024;
        int min = Math.Min(1024, Math.Max(256, max / 2));
        MinMemoryText = min.ToString();
        MaxMemoryText = max.ToString();
    }

    private void BrowseFolder()
    {
        string? selected = _dialogs.PickFolder("Выберите папку сервера", ServerDirectory);
        if (selected == null) return;
        ServerDirectory = selected;
        LoadPropertiesFromFolder();
    }

    private void LoadPropertiesFromFolder()
    {
        if (string.IsNullOrWhiteSpace(ServerDirectory)) return;
        string dir = Environment.ExpandEnvironmentVariables(ServerDirectory.Trim().Trim('"'));
        string path = ServerPropertiesService.GetPath(dir);
        if (!File.Exists(path))
        {
            PropertiesStatus = "Файл server.properties ещё не создан — параметры будут записаны при сохранении.";
            RefreshWorlds();
            return;
        }

        try
        {
            var doc = new ServerPropertiesDocument(File.ReadAllText(path));
            PortText = doc.GetInt("server-port", 25565).ToString();
            string levelName = (doc.Get("level-name", "world") ?? "world").Trim();
            LevelName = string.IsNullOrWhiteSpace(levelName) ? "world" : levelName;
            Motd = doc.Get("motd", Motd) ?? Motd;
            MaxPlayersText = doc.GetInt("max-players", 20).ToString();
            Difficulty = DifficultyOptions.Contains(doc.Get("difficulty", "normal") ?? "normal") ? doc.Get("difficulty", "normal")! : "normal";
            Gamemode = GamemodeOptions.Contains(doc.Get("gamemode", "survival") ?? "survival") ? doc.Get("gamemode", "survival")! : "survival";
            OnlineMode = doc.GetBool("online-mode", true);
            Pvp = doc.GetBool("pvp", true);
            WhiteList = doc.GetBool("white-list", false);
            ViewDistanceText = doc.GetInt("view-distance", 10).ToString();
            SimulationDistanceText = doc.GetInt("simulation-distance", 10).ToString();
            PropertiesStatus = "Параметры загружены из server.properties.";
            RefreshWorlds();
        }
        catch (Exception ex)
        {
            PropertiesStatus = "Не удалось прочитать server.properties: " + ex.Message;
            RefreshWorlds();
        }
    }

    private void RefreshWorlds()
    {
        string dir = Environment.ExpandEnvironmentVariables((ServerDirectory ?? "").Trim().Trim('"'));
        var found = new List<string>();
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            try
            {
                found.AddRange(Directory.EnumerateDirectories(dir)
                    .Where(d => File.Exists(Path.Combine(d, "level.dat")))
                    .Select(d => Path.GetFileName(d))
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            }
            catch
            {
                // Папка может быть недоступна — список просто останется пустым.
            }
        }

        WorldFolders.Clear();
        foreach (string name in found) WorldFolders.Add(name);

        string current = (LevelName ?? "").Trim();
        _selectedWorldFolder = WorldFolders.FirstOrDefault(w => string.Equals(w, current, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(SelectedWorldFolder));
    }

    private void BrowseCoreFile()
    {
        string initial = ServerDirectory;
        string filter = IsScriptCore
            ? "Скрипты (*.bat;*.cmd;*.ps1;*.exe;*.jar;*.sh)|*.bat;*.cmd;*.ps1;*.exe;*.jar;*.sh|Все файлы (*.*)|*.*"
            : "Серверные ядра (*.jar)|*.jar|Все файлы (*.*)|*.*";
        string? file = _dialogs.PickFile("Выберите файл ядра или скрипт", filter, initial);
        if (file == null) return;

        try
        {
            string dir = Path.GetFullPath(ServerDirectory);
            string relative = Path.GetRelativePath(dir, file);
            JarPath = !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative) ? relative : file;
        }
        catch
        {
            JarPath = file;
        }
    }

    private void BrowseJava()
    {
        string? file = _dialogs.PickFile("Выберите java.exe", "Java (*.exe)|java.exe;javaw.exe|Все файлы (*.*)|*.*", JavaPath);
        if (file != null) JavaPath = file;
    }

    private bool TryApplyFields(out string error)
    {
        error = "";
        string dir = Environment.ExpandEnvironmentVariables((ServerDirectory ?? "").Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(dir))
        {
            error = "Укажите папку сервера.";
            return false;
        }
        if (!Path.IsPathFullyQualified(dir))
        {
            error = "Путь к папке сервера должен быть полным (например, C:\\Servers\\Minecraft).";
            return false;
        }

        if (!TryParseInt(PortText, 1, 65535, "Порт", out int port, out error)) return false;
        string levelName = (LevelName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(levelName)) levelName = "world";
        if (levelName is "." or ".." || levelName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            levelName.Contains('/') || levelName.Contains('\\') || Path.IsPathRooted(levelName))
        {
            error = "Поле «Мир (level-name)» должно быть именем папки внутри папки сервера, например world или my_world (без слэшей и двоеточий).";
            return false;
        }
        if (!TryParseInt(MinMemoryText, 128, 1_048_576, "Минимальное ОЗУ", out int minMem, out error)) return false;
        if (!TryParseInt(MaxMemoryText, 256, 1_048_576, "Максимальное ОЗУ", out int maxMem, out error)) return false;
        if (minMem > maxMem)
        {
            error = "Минимальное ОЗУ не может быть больше максимального.";
            return false;
        }
        if (TotalRamMb > 0 && maxMem > TotalRamMb)
        {
            error = $"Максимальное ОЗУ ({maxMem} МБ) превышает объём памяти ПК ({TotalRamMb} МБ).";
            return false;
        }
        if (!TryParseInt(MaxPlayersText, 1, 10000, "Максимум игроков", out int maxPlayers, out error)) return false;
        if (!TryParseInt(ViewDistanceText, 3, 32, "Дистанция прорисовки", out int viewDistance, out error)) return false;
        if (!TryParseInt(SimulationDistanceText, 3, 32, "Дистанция симуляции", out int simulationDistance, out error)) return false;
        if (!TryParseInt(StopTimeoutText, 5, 300, "Таймаут остановки", out int stopTimeout, out error)) return false;
        if (!TryParseInt(BackupRetentionText, 1, 200, "Хранить резервных копий", out int retention, out error)) return false;

        ServerCoreType core = SelectedCoreType?.Value ?? ServerCoreType.Vanilla;
        string jarPath = (JarPath ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(jarPath))
        {
            jarPath = core == ServerCoreType.Script ? "" : core == ServerCoreType.Fabric ? "fabric-server-launch.jar" : "server.jar";
        }
        if (core == ServerCoreType.Script && string.IsNullOrWhiteSpace(jarPath))
        {
            error = "Укажите скрипт запуска (.bat, .cmd, .ps1, .exe или .jar).";
            return false;
        }

        string version = (MinecraftVersion ?? "").Trim();
        if (string.IsNullOrWhiteSpace(version)) version = "custom";

        string programArgs = (ProgramArguments ?? "").Trim();
        if (string.IsNullOrWhiteSpace(programArgs) && core is not (ServerCoreType.CustomJar or ServerCoreType.Script))
            programArgs = "nogui";

        string displayName = (ServerDisplayName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(displayName)) displayName = "Мой Minecraft-сервер";

        ServerSettings s = _settingsService.Settings.Server;
        s.ServerDirectory = dir;
        s.CoreType = core;
        s.MinecraftVersion = version;
        s.JarPath = jarPath;
        s.JavaPath = (JavaPath ?? "").Trim().Trim('"');
        s.MinMemoryMb = minMem;
        s.MaxMemoryMb = maxMem;
        s.JvmArguments = (JvmArguments ?? "").Trim();
        s.ProgramArguments = programArgs;
        s.Port = port;
        s.LevelName = levelName;
        s.ServerDisplayName = displayName;
        if (_settingsService.ActiveProfile is { } profile)
        {
            profile.Name = displayName;
            var modes = new List<string>();
            if (UseRadmin) modes.Add("Radmin");
            if (UseHamachi) modes.Add("Hamachi");
            if (UsePortForward) modes.Add("PortForward");
            profile.NetworkModes = modes;
            profile.NetworkMode = modes.Count > 0 ? modes[0] : "None";
            profile.NetworkName = (NetworkName ?? "").Trim();
            profile.NetworkPassword = NetworkPassword ?? "";
        }
        s.Motd = (Motd ?? "").Trim();
        s.MaxPlayers = maxPlayers;
        s.Difficulty = Difficulty;
        s.Gamemode = Gamemode;
        s.OnlineMode = OnlineMode;
        s.Pvp = Pvp;
        s.WhiteList = WhiteList;
        s.ViewDistance = viewDistance;
        s.SimulationDistance = simulationDistance;
        s.StopTimeoutSeconds = stopTimeout;
        s.AutoRestart = AutoRestart;
        s.BackupBeforeStart = BackupBeforeStart;
        s.BackupOnStop = BackupOnStop;
        s.BackupRetentionCount = retention;

        if (!int.TryParse((AutoShutdownIdleValueText ?? "").Trim(), out int idleValue) || idleValue < 1)
        {
            error = "Пустое время до предупреждения должно быть целым положительным числом.";
            return false;
        }
        int idleSec = checked(idleValue * (SelectedIdleUnit?.Seconds ?? 60));
        if (idleSec is < 1 or > 604800)
        {
            error = "Пустое время до предупреждения должно быть от 1 секунды до 7 дней.";
            return false;
        }
        if (!int.TryParse((AutoShutdownCountdownValueText ?? "").Trim(), out int countdownValue) || countdownValue < 1)
        {
            error = "Таймер до выключения должен быть целым положительным числом.";
            return false;
        }
        int countdownSec = checked(countdownValue * (SelectedCountdownUnit?.Seconds ?? 1));
        if (countdownSec is < 5 or > 86400)
        {
            error = "Таймер до выключения должен быть от 5 секунд до 24 часов.";
            return false;
        }
        if (!TryParseInt(CpuLimitText, 1, 100, "Лимит CPU (%)", out int cpuLimit, out error)) return false;
        if (!TryParseInt(RamLimitText, 1, 1024, "Лимит ОЗУ (ГБ)", out int ramLimit, out error)) return false;
        if (!TryParseInt(DiskLimitText, 1, 100000, "Лимит диска (ГБ)", out int diskLimit, out error)) return false;
        if (!TryParseInt(NetworkLimitText, 1, 100000, "Лимит интернета (Мбит/с)", out int netLimit, out error)) return false;
        _settingsService.Settings.Preferences.MinimizeToTrayOnClose = MinimizeToTray;
        _settingsService.Settings.Preferences.RunAtStartup = RunAtStartup;
        _settingsService.Settings.Preferences.AutoShutdownEnabled = AutoShutdownEnabled;
        _settingsService.Settings.Preferences.AutoShutdownIdleSeconds = idleSec;
        _settingsService.Settings.Preferences.AutoShutdownIdleMinutes = Math.Max(1, idleSec / 60);
        _settingsService.Settings.Preferences.AutoShutdownCountdownSeconds = countdownSec;
        _settingsService.Settings.Preferences.CpuLimitPercent = cpuLimit;
        _settingsService.Settings.Preferences.RamLimitGb = ramLimit;
        _settingsService.Settings.Preferences.DiskLimitGb = diskLimit;
        _settingsService.Settings.Preferences.NetworkLimitMbps = netLimit;
        _settingsService.Settings.Preferences.ServerMessagePrefixColor = SelectedPrefixColor.Value;
        _settingsService.Settings.Preferences.ServerMessageTextColor = SelectedTextColor.Value;
        return true;
    }

    public async Task<bool> SaveAsync(bool showMessage)
    {
        if (!TryApplyFields(out string error))
        {
            await _dialogs.AlertAsync("Проверьте настройки", error);
            return false;
        }

        try
        {
            ServerSettings s = _settingsService.Settings.Server;
            Directory.CreateDirectory(s.ServerDirectory);
            _propertiesService.WriteFromSettings(s);
            _settingsService.Save(_settingsService.Settings);
            _autoStart.SetEnabled(_settingsService.Settings.Preferences.RunAtStartup);
            PropertiesStatus = "Параметры сохранены в server.properties.";
            RefreshWorlds();
            await _main.AfterServerSettingsSavedAsync();
            if (showMessage) _main.Notify("Настройки сохранены.", SnackbarKind.Success);
            return true;
        }
        catch (Exception ex)
        {
            _appLog.Write("Ошибка сохранения настроек: " + ex.Message);
            await _dialogs.AlertAsync("Не удалось сохранить настройки", ex.Message);
            return false;
        }
    }

    private static bool TryParseInt(string? text, int min, int max, string fieldName, out int value, out string error)
    {
        error = "";
        if (!int.TryParse((text ?? "").Trim(), out value))
        {
            error = $"Поле «{fieldName}» должно быть целым числом.";
            return false;
        }
        if (value < min || value > max)
        {
            error = $"Поле «{fieldName}» должно быть в диапазоне от {min} до {max}.";
            return false;
        }
        return true;
    }
}
