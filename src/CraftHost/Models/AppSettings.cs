using System.Text.Json.Serialization;

namespace CraftHost.Models;

public sealed class AppSettings
{
    public ServerSettings Server { get; set; } = new();
    public TelegramSettings Telegram { get; set; } = new();
    public AppPreferences Preferences { get; set; } = new();
}

public sealed class ServerSettings
{
    public string ServerDirectory { get; set; } = "";
    public ServerCoreType CoreType { get; set; } = ServerCoreType.Vanilla;
    public string MinecraftVersion { get; set; } = "1.20.1";
    public string JarPath { get; set; } = "server.jar";
    public string JavaPath { get; set; } = "";
    public int MinMemoryMb { get; set; } = 1024;
    public int MaxMemoryMb { get; set; } = 4096;
    public string JvmArguments { get; set; } = "-XX:+UseG1GC -XX:+ParallelRefProcEnabled -XX:MaxGCPauseMillis=200";
    public string ProgramArguments { get; set; } = "nogui";
    public int Port { get; set; } = 25565;
    public string LevelName { get; set; } = "world";
    public string ServerDisplayName { get; set; } = "Мой Minecraft-сервер";

    public string Motd { get; set; } = "Добро пожаловать на сервер!";
    public int MaxPlayers { get; set; } = 20;
    public string Difficulty { get; set; } = "normal";
    public string Gamemode { get; set; } = "survival";
    public bool OnlineMode { get; set; } = true;
    public bool Pvp { get; set; } = true;
    public bool WhiteList { get; set; } = false;
    public int ViewDistance { get; set; } = 10;
    public int SimulationDistance { get; set; } = 10;

    public bool EulaAccepted { get; set; } = false;
    public int StopTimeoutSeconds { get; set; } = 30;
    public bool AutoRestart { get; set; } = false;
    public bool BackupBeforeStart { get; set; } = false;
    public bool BackupOnStop { get; set; } = false;
    public int BackupRetentionCount { get; set; } = 10;
}

public sealed class TelegramSettings
{
    public bool Enabled { get; set; } = false;

    /// <summary>Токен в зашифрованном виде (DPAPI). В JSON открытый токен не попадает.</summary>
    public string BotTokenProtected { get; set; } = "";

    public List<long> AdminIds { get; set; } = new();

    /// <summary>Получатели уведомлений, которые не могут управлять сервером (друзья, каналы).</summary>
    public List<long> NotificationChatIds { get; set; } = new();

    public bool NotifyStartStop { get; set; } = true;
    public bool NotifyPlayers { get; set; } = true;
    public bool NotifyCrash { get; set; } = true;
    public bool NotifyBackups { get; set; } = true;
    public bool NotifyResourceAlerts { get; set; } = false;
    public bool NotifyAutoShutdown { get; set; } = true;

    /// <summary>Техническое обслуживание: обычные пользователи не получают уведомлений, кроме администраторов и beta-тестеров (только о обслуживании).</summary>
    public bool MaintenanceEnabled { get; set; } = false;
    public DateTimeOffset? MaintenanceStartedAt { get; set; }
    public DateTimeOffset? MaintenanceUntil { get; set; }

    /// <summary>Сообщение администратора к техническому обслуживанию (показывается всем пользователям в уведомлении и статусе).</summary>
    public string MaintenanceMessage { get; set; } = "";

    public int CpuAlertThreshold { get; set; } = 90;
    public int RamAlertThreshold { get; set; } = 92;
    public int AlertCooldownMinutes { get; set; } = 10;

    /// <summary>Открытый токен. Используется только в памяти, в JSON не сериализуется.</summary>
    [JsonIgnore]
    public string BotToken { get; set; } = "";

    /// <summary>Прокси для трафика Telegram Bot API: None, Socks5 или Http. Нужен, если api.telegram.org недоступен напрямую.</summary>
    public TelegramProxyType ProxyType { get; set; } = TelegramProxyType.None;
    public string ProxyHost { get; set; } = "127.0.0.1";
    public int ProxyPort { get; set; } = 1080;
    public string ProxyUsername { get; set; } = "";

    /// <summary>Пароль прокси в зашифрованном виде (DPAPI).</summary>
    public string ProxyPasswordProtected { get; set; } = "";

    [JsonIgnore]
    public string ProxyPassword { get; set; } = "";
}

public sealed class AppPreferences
{
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool RunAtStartup { get; set; } = false;

    /// <summary>Ставить рендер BlueMap на паузу (/bluemap stop), пока карта не открыта в CraftHost.</summary>
    public bool PauseBlueMapWhenClosed { get; set; } = true;

    /// <summary>Цвет префикса [Server] в сообщениях сервера в Minecraft (tellraw).</summary>
    public string ServerMessagePrefixColor { get; set; } = "gold";

    /// <summary>Цвет текста сообщений сервера в Minecraft (tellraw).</summary>
    public string ServerMessageTextColor { get; set; } = "yellow";

    // Автовыключение пустого сервера
    public bool AutoShutdownEnabled { get; set; } = false;
    public int AutoShutdownIdleMinutes { get; set; } = 10;
    public int AutoShutdownIdleSeconds { get; set; } = 600;
    public int AutoShutdownCountdownSeconds { get; set; } = 60;

    // Лимиты ресурсов, выделенных серверу (мониторинг только в их пределах)
    public int CpuLimitPercent { get; set; } = 30;
    public int RamLimitGb { get; set; } = 12;
    public int DiskLimitGb { get; set; } = 50;
    public int NetworkLimitMbps { get; set; } = 50;
}
