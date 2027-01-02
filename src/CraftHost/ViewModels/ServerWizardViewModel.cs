using System.Net;
using System.Net.NetworkInformation;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed record WizardCoreOption(string Title, string Description, ServerCoreType CoreType);

public sealed class ServerWizardViewModel : ObservableObject
{
    private int _step;
    public int Step { get => _step; private set { if (SetProperty(ref _step, value)) { RaiseStepProperties(); } } }

    public IReadOnlyList<WizardCoreOption> CoreOptions { get; } =
    [
        new("Vanilla", "Официальный сервер без модов и плагинов — проще всего для первого запуска.", ServerCoreType.Vanilla),
        new("Forge", "Загрузчик модов. Подходит для большинства модпаков и самостоятельного набора модов.", ServerCoreType.Forge),
        new("Paper", "Ванильная игра с плагинами (Bukkit/Spigot), высокая производительность.", ServerCoreType.Paper),
        new("Fabric", "Лёгкий и современный загрузчик модов.", ServerCoreType.Fabric),
        new("Purpur", "Paper с расширенными настройками геймплея.", ServerCoreType.Purpur),
        new("NeoForge", "Современная ветка Forge для новых модпаков.", ServerCoreType.NeoForge)
    ];
    private WizardCoreOption _selectedCore;
    public WizardCoreOption SelectedCore { get => _selectedCore; set { if (SetProperty(ref _selectedCore, value)) { OnPropertyChanged(nameof(CoreType)); OnPropertyChanged(nameof(SupportsModLoader)); OnPropertyChanged(nameof(MapCapabilityHint)); } } }
    public ServerCoreType CoreType => SelectedCore.CoreType;

    public IReadOnlyList<string> VersionPresets { get; } = ["1.21.4", "1.21.1", "1.20.6", "1.20.4", "1.20.1", "1.19.2", "1.18.2", "1.16.5"];
    private string _minecraftVersion = "1.20.1";
    public string MinecraftVersion { get => _minecraftVersion; set => SetProperty(ref _minecraftVersion, value); }

    /// <summary>Core — чистое ядро, GitHub — релиз сборки, LocalZip — свой архив, Existing — готовая папка.</summary>
    private string _sourceKind = "Core";
    public string SourceKind
    {
        get => _sourceKind;
        set { if (SetProperty(ref _sourceKind, value)) { OnPropertyChanged(nameof(IsCoreSource)); OnPropertyChanged(nameof(IsGitHubSource)); OnPropertyChanged(nameof(IsZipSource)); OnPropertyChanged(nameof(IsExistingSource)); } }
    }
    public bool IsCoreSource => SourceKind == "Core";
    public bool IsGitHubSource => SourceKind == "GitHub";
    public bool IsZipSource => SourceKind == "LocalZip";
    public bool IsExistingSource => SourceKind == "Existing";

    private string _githubUrl = "";
    public string GitHubUrl { get => _githubUrl; set => SetProperty(ref _githubUrl, value); }
    private string _assetPattern = "";
    public string AssetPattern { get => _assetPattern; set => SetProperty(ref _assetPattern, value); }
    private string _localArchivePath = "";
    public string LocalArchivePath { get => _localArchivePath; set => SetProperty(ref _localArchivePath, value); }
    private bool _downloadCore = true;
    public bool DownloadCore { get => _downloadCore; set => SetProperty(ref _downloadCore, value); }

    private string _serverDirectory;
    private bool _suppressManualDirFlag;
    public string ServerDirectory
    {
        get => _serverDirectory;
        set
        {
            if (SetProperty(ref _serverDirectory, value))
            {
                if (!_suppressManualDirFlag && !string.Equals((value ?? "").Trim().TrimEnd('\\'), _defaultDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    _directoryManuallyEdited = true;
                OnPropertyChanged(nameof(IsDefaultDirectory));
            }
        }
    }
    public bool IsDefaultDirectory => _defaultDirectory.Equals(ServerDirectory, StringComparison.OrdinalIgnoreCase);
    private string _defaultDirectory;

    public IReadOnlyList<int> MemoryPresetsGb { get; } = [2, 4, 6, 8, 12, 16];
    private int _maxMemoryGb = 4;
    public int MaxMemoryGb
    {
        get => _maxMemoryGb;
        set { if (SetProperty(ref _maxMemoryGb, Math.Clamp(value, 1, 64))) OnPropertyChanged(nameof(MinMemoryMb)); }
    }
    public int MinMemoryMb => Math.Min(MaxMemoryGb * 512, MaxMemoryGb * 1024);
    private string _javaPath = "";
    public string JavaPath { get => _javaPath; set => SetProperty(ref _javaPath, value); }

    private string _avatarSourcePath = "";
    public string AvatarSourcePath { get => _avatarSourcePath; set { if (SetProperty(ref _avatarSourcePath, value)) { OnPropertyChanged(nameof(HasCustomAvatar)); OnPropertyChanged(nameof(AvatarPreview)); } } }
    public bool HasCustomAvatar => !string.IsNullOrWhiteSpace(AvatarSourcePath) && File.Exists(AvatarSourcePath);
    public System.Windows.Media.ImageSource? AvatarPreview => HasCustomAvatar ? LoadAvatarPreview(AvatarSourcePath) : null;

    private static System.Windows.Media.ImageSource? LoadAvatarPreview(string path)
    {
        try
        {
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private string _serverName = "Мой сервер";
    public string ServerName
    {
        get => _serverName;
        set { if (SetProperty(ref _serverName, value) && !_directoryManuallyEdited) UpdateSuggestedDirectory(); }
    }
    private MahApps.Metro.IconPacks.PackIconMaterialKind _selectedIconKind = MahApps.Metro.IconPacks.PackIconMaterialKind.Pickaxe;
    public MahApps.Metro.IconPacks.PackIconMaterialKind SelectedIconKind { get => _selectedIconKind; set => SetProperty(ref _selectedIconKind, value); }
    public IReadOnlyList<MahApps.Metro.IconPacks.PackIconMaterialKind> IconChoices { get; } =
    [
        MahApps.Metro.IconPacks.PackIconMaterialKind.Pickaxe, MahApps.Metro.IconPacks.PackIconMaterialKind.CubeOutline,
        MahApps.Metro.IconPacks.PackIconMaterialKind.SwordCross, MahApps.Metro.IconPacks.PackIconMaterialKind.PineTree,
        MahApps.Metro.IconPacks.PackIconMaterialKind.Fire, MahApps.Metro.IconPacks.PackIconMaterialKind.DiamondStone,
        MahApps.Metro.IconPacks.PackIconMaterialKind.Earth, MahApps.Metro.IconPacks.PackIconMaterialKind.RocketLaunch,
        MahApps.Metro.IconPacks.PackIconMaterialKind.ShieldCheckOutline
    ];

    private int _port;
    public int Port { get => _port; set => SetProperty(ref _port, value); }
    private int _maxPlayers = 20;
    public int MaxPlayers { get => _maxPlayers; set => SetProperty(ref _maxPlayers, value); }
    private string _motd = "Добро пожаловать на мой сервер!";
    public string Motd { get => _motd; set => SetProperty(ref _motd, value); }
    private string _levelName = "world";
    public string LevelName { get => _levelName; set => SetProperty(ref _levelName, value); }
    private string _levelSeed = "";
    public string LevelSeed { get => _levelSeed; set => SetProperty(ref _levelSeed, value); }

    private string _worldMode = "New";
    public string WorldMode { get => _worldMode; set { if (SetProperty(ref _worldMode, value)) { OnPropertyChanged(nameof(IsNewWorld)); OnPropertyChanged(nameof(IsArchiveWorld)); OnPropertyChanged(nameof(IsExistingWorld)); OnPropertyChanged(nameof(WorldSourceVisible)); } } }
    public bool IsNewWorld => WorldMode == "New";
    public bool WorldSourceVisible => WorldMode != "New";
    public bool IsArchiveWorld => WorldMode == "Archive";
    public bool IsExistingWorld => WorldMode == "Folder";
    private string _worldSourcePath = "";
    public string WorldSourcePath { get => _worldSourcePath; set => SetProperty(ref _worldSourcePath, value); }

    public string NetworkMode
    {
        get => UseRadmin ? "Radmin" : UseHamachi ? "Hamachi" : UsePortForward ? "PortForward" : "None";
        set
        {
            UseRadmin = value == "Radmin";
            UseHamachi = value == "Hamachi";
            UsePortForward = value == "PortForward";
            OnPropertyChanged();
            OnPropertyChanged(nameof(EnabledNetworkModes));
            OnPropertyChanged(nameof(NetworkHelpText));
            OnPropertyChanged(nameof(ShowNetworkCredentials));
            OnPropertyChanged(nameof(SummaryText));
        }
    }
    private bool _useRadmin = true;
    public bool UseRadmin { get => _useRadmin; set { if (SetProperty(ref _useRadmin, value)) RaiseNetworkChanged(); } }
    private bool _useHamachi;
    public bool UseHamachi { get => _useHamachi; set { if (SetProperty(ref _useHamachi, value)) RaiseNetworkChanged(); } }
    private bool _usePortForward;
    public bool UsePortForward { get => _usePortForward; set { if (SetProperty(ref _usePortForward, value)) RaiseNetworkChanged(); } }
    public List<string> EnabledNetworkModes
    {
        get
        {
            var list = new List<string>();
            if (UseRadmin) list.Add("Radmin");
            if (UseHamachi) list.Add("Hamachi");
            if (UsePortForward) list.Add("PortForward");
            return list;
        }
    }
    private void RaiseNetworkChanged()
    {
        OnPropertyChanged(nameof(NetworkMode)); OnPropertyChanged(nameof(EnabledNetworkModes));
        OnPropertyChanged(nameof(ShowNetworkCredentials)); OnPropertyChanged(nameof(NetworkHelpText)); OnPropertyChanged(nameof(SummaryText));
    }
    public bool ShowNetworkCredentials => UseRadmin || UseHamachi;
    public bool SupportsModLoader => SelectedCore.CoreType is ServerCoreType.Forge or ServerCoreType.NeoForge or ServerCoreType.Fabric or ServerCoreType.Quilt;
    public string MapCapabilityHint => SupportsModLoader
        ? "Для этого загрузчика доступны моды: можно поставить BlueMap (3D-карта) и использовать встроенную офлайн-карту мира."
        : "Чистая Vanilla без модов (у Paper/Purpur — только плагины): BlueMap-мод недоступен, поэтому в разделе «Карта» работает встроенная офлайн-карта мира из файлов чанков — без модов и плагинов.";
    private string _networkName = "";
    public string NetworkName { get => _networkName; set { if (SetProperty(ref _networkName, value)) OnPropertyChanged(nameof(NetworkHelpText)); } }
    private string _networkPassword = "";
    public string NetworkPassword { get => _networkPassword; set => SetProperty(ref _networkPassword, value); }
    private bool _onlineMode = true;
    public bool OnlineMode { get => _onlineMode; set => SetProperty(ref _onlineMode, value); }
    private bool _eulaAccepted;
    public bool EulaAccepted { get => _eulaAccepted; set => SetProperty(ref _eulaAccepted, value); }

    public string NetworkHelpText
    {
        get
        {
            var parts = new List<string>();
            if (UseRadmin) parts.Add("• Radmin VPN: друзья устанавливают Radmin VPN (radmin-vpn.com) и входят в сеть по названию/паролю — проброс портов не нужен.");
            if (UseHamachi) parts.Add("• Hamachi: друзья подключаются к сети Hamachi и заходят по вашему IPv4 Hamachi.");
            if (UsePortForward) parts.Add("• Проброс порта: для входа по публичному IP нужен проброс TCP-порта на роутере и правило брандмауэра Windows.");
            if (parts.Count == 0) parts.Add("• Локальная сеть: друзья в одной Wi-Fi/LAN-сети подключаются по вашему локальному IP и порту сервера.");
            return string.Join("\n", parts) + "\nВ Telegram-боте игрок увидит все включённые здесь адреса и выберет удобный.";
        }
    }

    public IReadOnlyList<string> StepTitles { get; } = ["Ядро", "Сборка", "Папка и ОЗУ", "Мир и слоты", "Доступ друзей", "Готово"];
    public string ProgressPercentText => $"{(Step + 1) * 100 / StepTitles.Count}%";
    public double ProgressValue => (Step + 1) * 100.0 / StepTitles.Count;
    public bool CanGoBack => Step > 0;
    public string NextButtonText => Step == StepTitles.Count - 1 ? "✨ Создать сервер" : "Далее →";
    public string CurrentStepTitle => StepTitles[Step];
    public bool IsStep0 => Step == 0;
    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool IsStep4 => Step == 4;
    public bool IsStep5 => Step == 5;

    public string SummaryText =>
        $"{SelectedCore.Title} {MinecraftVersion} · ОЗУ до {MaxMemoryGb} ГБ · порт {Port}\n" +
        $"Папка: {ServerDirectory}\n" +
        $"Мир: {(IsNewWorld ? "новый" : IsArchiveWorld ? "из архива " + WorldSourcePath : "из папки " + WorldSourcePath)} · до {MaxPlayers} игроков\n" +
        $"Доступ друзей: {(EnabledNetworkModes.Count > 0 ? string.Join(" + ", EnabledNetworkModes) : "Локальная сеть")} · EULA: {(EulaAccepted ? "принята" : "при запуске")}";

    private readonly IReadOnlyCollection<int> _reservedPorts;

    public ServerWizardViewModel(AppPaths paths, IEnumerable<int> reservedPorts)
    {
        _reservedPorts = reservedPorts.ToList();
        _port = SuggestFreePort(_reservedPorts);
        _defaultDirectory = Path.Combine(paths.ServersRootDirectory, CleanServerFolderName(_serverName));
        _serverDirectory = _defaultDirectory;
        _selectedCore = CoreOptions[1];
        SetMaxRamSuggestion();
    }

    private void SetMaxRamSuggestion()
    {
        long totalMb = (long)(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0));
        int recommended = totalMb is > 0 and < 16384 ? 2 : totalMb >= 32768 ? 6 : 4;
        MaxMemoryGb = Math.Clamp(recommended, 2, Math.Max(2, (int)(totalMb / 1024) - 2));
    }

    public void SuggestDirectoryIfDefault() => UpdateSuggestedDirectoryIfAuto();

    private bool _directoryManuallyEdited;

    /// <summary>Папка сервера совпадает с названием сервера (без замены пробелов дефисами), пока пользователь сам не изменил путь.</summary>
    private void UpdateSuggestedDirectoryIfAuto()
    {
        if (_directoryManuallyEdited) return;
        bool wasAuto = string.Equals(ServerDirectory, _defaultDirectory, StringComparison.OrdinalIgnoreCase) || IsDefaultDirectory;
        if (!wasAuto) return;
        UpdateSuggestedDirectory();
    }

    public void MarkDirectoryManuallyEdited() => _directoryManuallyEdited = true;

    private static string CleanServerFolderName(string? name)
    {
        string raw = string.IsNullOrWhiteSpace(name) ? "Server" : name.Trim();
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(raw.Where(c => !invalid.Contains(c) && c is not '/' and not '\\' and not ':' and not '*' and not '?' and not '"' and not '<' and not '>' and not '|').ToArray()).Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "Server" : cleaned;
    }

    private void UpdateSuggestedDirectory()
    {
        string cleaned = CleanServerFolderName(ServerName);
        string root = Path.GetDirectoryName(_defaultDirectory) ?? AppContext.BaseDirectory;
        if (string.IsNullOrWhiteSpace(root)) root = AppContext.BaseDirectory;
        string candidate = Path.Combine(root, cleaned);
        _defaultDirectory = candidate;
        _suppressManualDirFlag = true;
        try { ServerDirectory = candidate; }
        finally { _suppressManualDirFlag = false; }
        OnPropertyChanged(nameof(IsDefaultDirectory));
    }

    public void SetDefaultDirectoryRoot(string root)
    {
        _directoryManuallyEdited = false;
        _defaultDirectory = Path.Combine(root, CleanServerFolderName(ServerName));
        _suppressManualDirFlag = true;
        try { ServerDirectory = _defaultDirectory; }
        finally { _suppressManualDirFlag = false; }
    }

    public bool TryNext(out string error)
    {
        if (!ValidateStep(Step, out error)) return false;
        if (Step < StepTitles.Count - 1) Step++;
        return true;
    }

    public void Back() { if (Step > 0) Step--; }

    public bool ValidateStep(int step, out string error)
    {
        error = "";
        if (step == 0)
        {
            if (string.IsNullOrWhiteSpace(MinecraftVersion)) { error = "Укажите версию Minecraft."; return false; }
            if (!MinecraftVersion.All(c => char.IsDigit(c) || c == '.')) { error = "Версия Minecraft должна выглядеть как 1.20.1 или 1.21.4 (только цифры и точки)."; return false; }
        }
        else if (step == 1)
        {
            if (IsGitHubSource && !ModpackService.TryParseGitHubUrl(GitHubUrl, out _, out _, out _))
            { error = "Укажите ссылку вида https://github.com/автор/репозиторий (или ссылку на конкретный релиз)."; return false; }
            if (IsZipSource && (!File.Exists(LocalArchivePath) || !(LocalArchivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || LocalArchivePath.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))))
            { error = "Выберите существующий архив сборки .zip или .mrpack."; return false; }
        }
        else if (step == 2)
        {
            string dir = (ServerDirectory ?? "").Trim();
            if (!Path.IsPathFullyQualified(dir)) { error = "Укажите полный путь к папке сервера (например, C:\\Servers\\MyWorld)."; return false; }
            string full = Path.GetFullPath(dir);
            if (full.TrimEnd('\\') == Path.GetPathRoot(full)?.TrimEnd('\\'))
            { error = "Нельзя размещать сервер прямо в корне диска — выберите отдельную папку."; return false; }
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windowsDir) && full.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
            { error = "Не размещайте сервер внутри системной папки Windows."; return false; }
            ServerDirectory = full;
            if (Port is < 1024 or > 65535) { error = "Порт сервера должен быть в диапазоне 1024–65535."; return false; }
            if (_reservedPorts.Contains(Port)) { error = $"Порт {Port} уже указан в другом сервере CraftHost. Автовыбор подберёт свободный порт."; return false; }
            if (PortIsBusy(Port)) { error = $"Порт {Port} уже занят другой программой. Выберите другой порт."; return false; }
        }
        else if (step == 3)
        {
            if (string.IsNullOrWhiteSpace(ServerName)) { error = "Придумайте название сервера."; return false; }
            string lvl = (LevelName ?? "").Trim();
            if (lvl.Length == 0 || lvl is "." or ".." || lvl.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || lvl.Contains('/') || lvl.Contains('\\'))
            { error = "Некорректное имя папки мира (level-name)." ; return false; }
            if (MaxPlayers is < 1 or > 10000) { error = "Количество игроков — от 1 до 10000."; return false; }
            if (IsArchiveWorld && !File.Exists(WorldSourcePath)) { error = "Укажите существующий ZIP-архив мира."; return false; }
            if (IsExistingWorld && !Directory.Exists(WorldSourcePath)) { error = "Укажите существующую папку мира (внутри должен быть level.dat)."; return false; }
            if (IsExistingWorld && !File.Exists(Path.Combine(WorldSourcePath, "level.dat"))) { error = "В выбранной папке мира не найден level.dat — это не папка сохранённого мира."; return false; }
        }
        else if (step == 4)
        {
            if (!EulaAccepted && SelectedCore.CoreType != ServerCoreType.Script)
            {
                // Позволяем сохранить профиль без EULA: CraftHost спросит лицензию при первом запуске.
            }
        }
        return true;
    }

    public (ServerProfile Profile, ProvisioningOptions Options) BuildResult()
    {
        string coreJar = SelectedCore.CoreType switch
        {
            ServerCoreType.Fabric => "fabric-server-launch.jar",
            ServerCoreType.Vanilla or ServerCoreType.Paper or ServerCoreType.Purpur => "server.jar",
            _ => "server.jar"
        };
        var settings = new ServerSettings
        {
            ServerDirectory = Path.GetFullPath(ServerDirectory),
            CoreType = IsExistingSource ? SelectedCore.CoreType : SelectedCore.CoreType,
            MinecraftVersion = MinecraftVersion.Trim(),
            JarPath = coreJar,
            JavaPath = JavaPath.Trim(),
            MinMemoryMb = MinMemoryMb,
            MaxMemoryMb = MaxMemoryGb * 1024,
            Port = Port,
            LevelName = LevelName.Trim(),
            LevelSeed = LevelSeed.Trim(),
            ServerDisplayName = ServerName.Trim(),
            Motd = Motd.Trim(),
            MaxPlayers = MaxPlayers,
            OnlineMode = OnlineMode,
            EulaAccepted = EulaAccepted
        };
        var profile = new ServerProfile
        {
            Name = settings.ServerDisplayName,
            IconKind = SelectedIconKind.ToString(),
            Settings = settings,
            NetworkMode = NetworkMode,
            NetworkModes = EnabledNetworkModes,
            NetworkName = NetworkName.Trim(),
            NetworkPassword = NetworkPassword,
            Modpack = new ModpackSourceSettings { GitHubUrl = IsGitHubSource ? GitHubUrl.Trim() : "", AssetPattern = AssetPattern.Trim() }
        };
        var options = new ProvisioningOptions
        {
            DownloadCore = IsCoreSource && DownloadCore,
            LocalPackArchive = IsZipSource ? LocalArchivePath : "",
            WorldArchive = IsArchiveWorld ? WorldSourcePath : "",
            ExistingWorldDirectory = IsExistingWorld ? WorldSourcePath : "",
            AvatarSourcePath = HasCustomAvatar ? AvatarSourcePath : ""
        };
        if (IsExistingSource) options.DownloadCore = false;
        return (profile, options);
    }

    public static int SuggestFreePort(IEnumerable<int> reservedPorts)
    {
        HashSet<int> reserved = new(reservedPorts);
        try
        {
            foreach (IPEndPoint ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()) reserved.Add(ep.Port);
        }
        catch { }
        for (int port = 25565; port < 28000; port++)
            if (!reserved.Contains(port)) return port;
        return 25565;
    }

    public static bool PortIsBusy(int port)
    {
        try
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return false;
        }
        catch { return true; }
    }

    private void RaiseStepProperties()
    {
        OnPropertyChanged(nameof(ProgressPercentText)); OnPropertyChanged(nameof(ProgressValue)); OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(NextButtonText)); OnPropertyChanged(nameof(CurrentStepTitle)); OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(IsStep0)); OnPropertyChanged(nameof(IsStep1)); OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3)); OnPropertyChanged(nameof(IsStep4)); OnPropertyChanged(nameof(IsStep5));
    }
}
