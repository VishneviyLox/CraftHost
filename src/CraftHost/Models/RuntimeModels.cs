using System.Collections.ObjectModel;

namespace CraftHost.Models;

public sealed class LogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string Message { get; init; } = "";
    public LogLevel Level { get; init; } = LogLevel.Info;

    /// <summary>Для строк вывода команды help: сама команда (например, /list) и её описание.</summary>
    public string? HelpCommand { get; init; }
    public string? HelpDescription { get; init; }
    public bool IsHelpCommand => !string.IsNullOrEmpty(HelpCommand);

    public string TimeText => Timestamp.ToString("HH:mm:ss");
    public string FullText => $"[{TimeText}] {Message}";
}

public sealed class ResourceSnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public double CpuPercent { get; init; }
    public long RamUsedBytes { get; init; }
    public long RamTotalBytes { get; init; }
    public double RamPercent => RamTotalBytes > 0 ? RamUsedBytes * 100.0 / RamTotalBytes : 0;
    public long DiskUsedBytes { get; init; }
    public long DiskTotalBytes { get; init; }
    public double DiskPercent => DiskTotalBytes > 0 ? DiskUsedBytes * 100.0 / DiskTotalBytes : 0;
    public string DiskName { get; init; } = "";
    public double NetworkDownBytesPerSec { get; init; }
    public double NetworkUpBytesPerSec { get; init; }
    public bool ServerRunning { get; init; }
    public double ServerCpuPercent { get; init; }
    public long ServerMemoryBytes { get; init; }
    public int ProcessorCount { get; init; }
    public string CpuName { get; init; } = "";
}

public sealed class ServerPingResult
{
    public int OnlinePlayers { get; init; }
    public int MaxPlayers { get; init; }
    public string VersionName { get; init; } = "";
    public string Motd { get; init; } = "";
    public IReadOnlyList<string> SamplePlayers { get; init; } = Array.Empty<string>();
}

public sealed class BackupInfo
{
    public string FileName { get; init; } = "";
    public string FullPath { get; init; } = "";
    public DateTime CreatedAt { get; init; }
    public long SizeBytes { get; init; }
    public string SizeText => FormatBytes(SizeBytes);
    public string CreatedText => CreatedAt.ToString("dd.MM.yyyy HH:mm:ss");

    public static string FormatBytes(long bytes)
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
}

public sealed class ServerStatusChangedEventArgs : EventArgs
{
    public ServerStatus OldStatus { get; init; }
    public ServerStatus NewStatus { get; init; }
    public string? Detail { get; init; }
}

public sealed class ServerExitEventArgs : EventArgs
{
    public int ExitCode { get; init; }
    public bool WasRequested { get; init; }
    public ServerStatus NewStatus { get; init; }
    public string? LastLog { get; init; }
    public TimeSpan Uptime { get; init; }
}

public sealed class EulaRequiredException : Exception
{
    public EulaRequiredException()
        : base("Для запуска сервера необходимо принять Minecraft EULA (eula.txt).")
    {
    }
}
