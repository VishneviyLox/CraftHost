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
                        Normalize(loaded);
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
            Normalize(settings);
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
        return settings;
    }

    private static void Normalize(AppSettings settings)
    {
        settings.Server ??= new ServerSettings();
        settings.Telegram ??= new TelegramSettings();
        settings.Preferences ??= new AppPreferences();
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
        if (string.IsNullOrWhiteSpace(settings.Server.ServerDirectory))
        {
            settings.Server.ServerDirectory = "";
        }
        if (string.IsNullOrWhiteSpace(settings.Server.JarPath))
        {
            settings.Server.JarPath = "server.jar";
        }
        if (string.IsNullOrWhiteSpace(settings.Server.LevelName))
        {
            settings.Server.LevelName = "world";
        }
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
