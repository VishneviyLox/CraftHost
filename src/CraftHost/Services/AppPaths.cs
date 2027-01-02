namespace CraftHost.Services;

/// <summary>Пути приложения. Все данные хранятся в %AppData%\CraftHost, сервер по умолчанию — в Documents\CraftHost\Server.</summary>
public sealed class AppPaths
{
    public string AppDataDirectory { get; }
    public string SettingsFile { get; }
    public string LogsDirectory { get; }
    public string AppLogFile { get; }
    public string DefaultServerDirectory { get; }
    public string ServersRootDirectory { get; }
    public string ModpackCacheDirectory { get; }

    public AppPaths(string? appDataRoot = null, string? documentsRoot = null)
    {
        AppDataDirectory = appDataRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CraftHost");
        SettingsFile = Path.Combine(AppDataDirectory, "settings.json");
        LogsDirectory = Path.Combine(AppDataDirectory, "logs");
        AppLogFile = Path.Combine(LogsDirectory, "crafthost.log");
        string documents = documentsRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        DefaultServerDirectory = Path.Combine(documents, "CraftHost", "Server");
        ServersRootDirectory = Path.Combine(documents, "CraftHost", "Servers");
        ModpackCacheDirectory = Path.Combine(AppDataDirectory, "modpack-cache");
    }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }
}
