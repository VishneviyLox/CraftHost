using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;
using CraftHost.Infrastructure;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed class SettingsService
{
    private readonly AppPaths _paths;
    private readonly object _sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public AppSettings Settings { get; private set; } = new();

    public SettingsService(AppPaths paths)
    {
        _paths = paths;
    }

    public AppSettings Load()
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(_paths.SettingsFile))
                {
                    string json = File.ReadAllText(_paths.SettingsFile);
                    AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    if (loaded != null)
                    {
                        bool hasProfilesArray;
                        using (JsonDocument probe = JsonDocument.Parse(json))
                            hasProfilesArray = probe.RootElement.ValueKind == JsonValueKind.Object && probe.RootElement.TryGetProperty("Profiles", out _);
                        Normalize(loaded, migrateLegacyServer: !hasProfilesArray);
                        loaded.Telegram.BotToken = DpapiProtector.Unprotect(loaded.Telegram.BotTokenProtected);
                        loaded.Telegram.ProxyPassword = DpapiProtector.Unprotect(loaded.Telegram.ProxyPasswordProtected);
                        Settings = loaded;
                        return Settings;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                TryBackupCorruptFile();
            }

            Settings = CreateDefaults();
            return Settings;
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_sync)
        {
            settings.Profiles ??= new List<ServerProfile>();
            ServerProfile? activeBeforeNormalize = settings.Profiles.FirstOrDefault(p => p.Id == settings.ActiveProfileId);
            if (activeBeforeNormalize != null && !ReferenceEquals(activeBeforeNormalize.Settings, settings.Server))
                activeBeforeNormalize.Settings = settings.Server;
            Normalize(settings, migrateLegacyServer: false);
            settings.Telegram.BotTokenProtected = DpapiProtector.Protect(settings.Telegram.BotToken ?? "");
            settings.Telegram.ProxyPasswordProtected = DpapiProtector.Protect(settings.Telegram.ProxyPassword ?? "");
            _paths.EnsureCreated();
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string temp = _paths.SettingsFile + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _paths.SettingsFile, overwrite: true);
        }
    }

    private AppSettings CreateDefaults()
    {
        var settings = new AppSettings();
        settings.Server.ServerDirectory = _paths.DefaultServerDirectory;
        Normalize(settings, migrateLegacyServer: false);
        return settings;
    }

    public ServerProfile? ActiveProfile
    {
        get
        {
            lock (_sync)
            {
                return Settings.Profiles.FirstOrDefault(p => p.Id == Settings.ActiveProfileId) ?? Settings.Profiles.FirstOrDefault();
            }
        }
    }

    public bool SwitchProfile(string profileId)
    {
        lock (_sync)
        {
            ServerProfile? profile = Settings.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile == null) return false;
            Settings.ActiveProfileId = profile.Id;
            Settings.Server = profile.Settings;
            Save(Settings);
            return true;
        }
    }

    public ServerProfile AddProfile(ServerProfile profile, bool makeActive = true)
    {
        lock (_sync)
        {
            NormalizeServer(profile.Settings);
            profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Settings.ServerDisplayName : profile.Name.Trim();
            if (Settings.Profiles.All(p => p.Id != profile.Id)) Settings.Profiles.Add(profile);
            profile.MembersExplicitlyConfigured = true;
            if (makeActive || string.IsNullOrWhiteSpace(Settings.ActiveProfileId))
            {
                Settings.ActiveProfileId = profile.Id;
                Settings.Server = profile.Settings;
            }
            Save(Settings);
            return profile;
        }
    }

    public bool RemoveProfile(string profileId)
    {
        lock (_sync)
        {
            ServerProfile? profile = Settings.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile == null) return false;
            Settings.Profiles.Remove(profile);
            if (Settings.ActiveProfileId == profileId)
            {
                if (Settings.Profiles.Count > 0)
                {
                    Settings.ActiveProfileId = Settings.Profiles[0].Id;
                    Settings.Server = Settings.Profiles[0].Settings;
                }
                else
                {
                    Settings.ActiveProfileId = "";
                    Settings.Server = new ServerSettings { ServerDirectory = _paths.DefaultServerDirectory };
                }
            }
            Save(Settings);
            return true;
        }
    }

    private static void Normalize(AppSettings settings, bool migrateLegacyServer)
    {
        settings.Server ??= new ServerSettings();
        settings.Profiles ??= new List<ServerProfile>();
        settings.Profiles.RemoveAll(p => p == null);
        if (settings.Profiles.Count == 0 && migrateLegacyServer)
        {
            settings.Profiles.Add(new ServerProfile
            {
                Name = string.IsNullOrWhiteSpace(settings.Server.ServerDisplayName) ? "Основной сервер" : settings.Server.ServerDisplayName,
                Settings = settings.Server,
                Modpack = new ModpackSourceSettings(),
                NetworkModes = new List<string> { "Radmin" },
                NetworkMode = "Radmin",
                MembersExplicitlyConfigured = false
            });
            settings.ActiveProfileId = settings.Profiles[0].Id;
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (ServerProfile p in settings.Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || !ids.Add(p.Id)) p.Id = Guid.NewGuid().ToString("N")[..8];
            p.Settings ??= new ServerSettings();
            p.Modpack ??= new ModpackSourceSettings();
            p.Icon = string.IsNullOrWhiteSpace(p.Icon) ? "⛏" : p.Icon;
            p.IconKind = p.Icon switch
            {
                "🧱" => "CubeOutline", "⚔️" => "SwordCross", "🌲" => "PineTree", "🔥" => "Fire",
                "💎" => "DiamondStone", "🐉" => "Earth", "🚀" => "RocketLaunch", "🍄" => "MushroomOutline",
                _ when string.IsNullOrWhiteSpace(p.IconKind) || p.IconKind == "Server" => p.Icon == "⛏" ? "Pickaxe" : p.IconKind,
                _ => p.IconKind
            };
            p.NetworkModes ??= new List<string>();
            p.NetworkModes = p.NetworkModes.Where(m => m is "Radmin" or "Hamachi" or "PortForward").Distinct().ToList();
            if (p.NetworkModes.Count == 0 && string.IsNullOrWhiteSpace(p.NetworkMode) || (p.NetworkModes.Count == 0 && p.NetworkMode != "None"))
                p.NetworkModes = new List<string> { "Radmin" };
            p.NetworkMode = p.NetworkModes.Count > 0 ? p.NetworkModes[0] : "None";
            p.AllowedTelegramUserIds ??= new List<long>();
            p.AllowedTelegramUserIds = p.AllowedTelegramUserIds.Distinct().ToList();
            p.MembersExplicitlyConfigured = p.MembersExplicitlyConfigured || p.AllowedTelegramUserIds.Count > 0;
        }
        if (settings.Profiles.Count > 0)
        {
            ServerProfile active = settings.Profiles.FirstOrDefault(p => p.Id == settings.ActiveProfileId) ?? settings.Profiles[0];
            settings.ActiveProfileId = active.Id;
            settings.Server = active.Settings;
        }
        else
        {
            settings.ActiveProfileId = "";
        }
        NormalizeServer(settings.Server);
        foreach (ServerProfile p in settings.Profiles) NormalizeServer(p.Settings);
        settings.Telegram ??= new TelegramSettings();
        settings.Preferences ??= new AppPreferences();
        if (string.IsNullOrWhiteSpace(settings.Preferences.UpdateRepository)) settings.Preferences.UpdateRepository = "VishneviyLox/CraftHost";
        settings.Telegram.AdminIds ??= new List<long>();
        settings.Telegram.NotificationChatIds ??= new List<long>();
        settings.Telegram.MaintenanceMessage ??= "";
        if (!settings.Telegram.MaintenanceEnabled)
        {
            settings.Telegram.MaintenanceStartedAt = null;
            settings.Telegram.MaintenanceUntil = null;
        }
        settings.Telegram.BotTokenProtected ??= "";
        settings.Telegram.ProxyPasswordProtected ??= "";
        if (string.IsNullOrWhiteSpace(settings.Telegram.ProxyHost)) settings.Telegram.ProxyHost = "127.0.0.1";
        if (settings.Telegram.ProxyPort is < 1 or > 65535) settings.Telegram.ProxyPort = 1080;
    }

    private static void NormalizeServer(ServerSettings server)
    {
        if (string.IsNullOrWhiteSpace(server.ServerDirectory)) server.ServerDirectory = "";
        if (string.IsNullOrWhiteSpace(server.JarPath)) server.JarPath = "server.jar";
        if (string.IsNullOrWhiteSpace(server.LevelName)) server.LevelName = "world";
    }

    private void TryBackupCorruptFile()
    {
        try
        {
            if (File.Exists(_paths.SettingsFile))
            {
                File.Copy(_paths.SettingsFile, _paths.SettingsFile + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
            }
        }
        catch
        {
            // Резервная копия повреждённого файла — best effort.
        }
    }
}
