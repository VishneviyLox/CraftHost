using System.Text.Json.Serialization;

namespace CraftHost.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ServerCoreType
{
    Vanilla,
    Paper,
    Purpur,
    Fabric,
    Forge,
    NeoForge,
    Quilt,
    CustomJar,
    Script
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DownloadCore
{
    Vanilla,
    Paper,
    Purpur,
    Fabric
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TelegramProxyType
{
    None,
    Socks5,
    Http
}

public sealed record ProxyTypeOption(TelegramProxyType Value, string Title)
{
    public override string ToString() => Title;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ServerStatus
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Crashed
}

public enum BotStatus
{
    Disabled,
    Connecting,
    Running,
    Error
}

public enum LogLevel
{
    Info,
    Warn,
    Error,
    Command,
    System,
    ServerMessage
}

public enum SnackbarKind
{
    Info,
    Success,
    Warning,
    Error
}

public static class ServerCoreTypeExtensions
{
    public static string ToDisplayName(this ServerCoreType type) => type switch
    {
        ServerCoreType.Vanilla => "Vanilla",
        ServerCoreType.Paper => "Paper",
        ServerCoreType.Purpur => "Purpur",
        ServerCoreType.Fabric => "Fabric",
        ServerCoreType.Forge => "Forge",
        ServerCoreType.NeoForge => "NeoForge",
        ServerCoreType.Quilt => "Quilt",
        ServerCoreType.CustomJar => "Свой JAR",
        ServerCoreType.Script => "Скрипт запуска",
        _ => type.ToString()
    };

    /// <summary>Ядра, которые запускаются как обычный Minecraft-сервер и требуют eula.txt.</summary>
    public static bool IsMinecraftJarCore(this ServerCoreType type) => type is
        ServerCoreType.Vanilla or ServerCoreType.Paper or ServerCoreType.Purpur or
        ServerCoreType.Fabric or ServerCoreType.Forge or ServerCoreType.NeoForge or ServerCoreType.Quilt or
        ServerCoreType.CustomJar;

    public static bool UsesJava(this ServerCoreType type) => type != ServerCoreType.Script;

    public static DownloadCore? ToDownloadCore(this ServerCoreType type) => type switch
    {
        ServerCoreType.Vanilla => DownloadCore.Vanilla,
        ServerCoreType.Paper => DownloadCore.Paper,
        ServerCoreType.Purpur => DownloadCore.Purpur,
        ServerCoreType.Fabric => DownloadCore.Fabric,
        _ => null
    };

    public static ServerCoreType ToServerCoreType(this DownloadCore core) => core switch
    {
        DownloadCore.Vanilla => ServerCoreType.Vanilla,
        DownloadCore.Paper => ServerCoreType.Paper,
        DownloadCore.Purpur => ServerCoreType.Purpur,
        DownloadCore.Fabric => ServerCoreType.Fabric,
        _ => ServerCoreType.Vanilla
    };

    public static string ToDisplayName(this DownloadCore core) => core switch
    {
        DownloadCore.Vanilla => "Vanilla (Mojang)",
        DownloadCore.Paper => "Paper (PaperMC)",
        DownloadCore.Purpur => "Purpur",
        DownloadCore.Fabric => "Fabric",
        _ => core.ToString()
    };
}

public sealed record CoreTypeOption(ServerCoreType Value, string Title)
{
    public override string ToString() => Title;
}

public sealed record DownloadCoreOption(DownloadCore Value, string Title)
{
    public override string ToString() => Title;
}

public sealed record JavaInfo(string Path, int Major, string Version, string Display)
{
    public override string ToString() => Display;
}

public sealed record CoreDownloadProgress(double Percent, string Message, long BytesReceived = 0, long? TotalBytes = null);

public sealed record CoreDownloadResult(ServerCoreType CoreType, string Version, string FileName, string DisplayName, long SizeBytes);

public sealed record BotIdentity(long Id, string Username, string? FirstName);
