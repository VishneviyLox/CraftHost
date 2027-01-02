using CraftHost.Models;

namespace CraftHost.Services;

public sealed class ServerPropertiesService
{
    public static string GetPath(string serverDirectory) => Path.Combine(serverDirectory, "server.properties");

    /// <summary>Читает server.properties и переносит известные значения в настройки приложения.</summary>
    public bool SyncSettingsFromFile(ServerSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ServerDirectory)) return false;
        string path = GetPath(settings.ServerDirectory);
        if (!File.Exists(path)) return false;

        try
        {
            var doc = new ServerPropertiesDocument(File.ReadAllText(path));
            settings.Port = Clamp(doc.GetInt("server-port", settings.Port), 1, 65535);
            settings.LevelName = (doc.Get("level-name", "world") ?? "world").Trim();
            if (string.IsNullOrWhiteSpace(settings.LevelName)) settings.LevelName = "world";
            settings.Motd = doc.Get("motd", settings.Motd) ?? settings.Motd;
            settings.MaxPlayers = Clamp(doc.GetInt("max-players", settings.MaxPlayers), 1, 10000);
            settings.Difficulty = doc.Get("difficulty", settings.Difficulty) ?? settings.Difficulty;
            settings.Gamemode = doc.Get("gamemode", settings.Gamemode) ?? settings.Gamemode;
            settings.OnlineMode = doc.GetBool("online-mode", settings.OnlineMode);
            settings.Pvp = doc.GetBool("pvp", settings.Pvp);
            settings.WhiteList = doc.GetBool("white-list", settings.WhiteList);
            settings.ViewDistance = Clamp(doc.GetInt("view-distance", settings.ViewDistance), 3, 32);
            settings.SimulationDistance = Clamp(doc.GetInt("simulation-distance", settings.SimulationDistance), 3, 32);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Записывает параметры из настроек в server.properties, сохраняя остальные ключи и комментарии.</summary>
    public void WriteFromSettings(ServerSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ServerDirectory)) return;
        Directory.CreateDirectory(settings.ServerDirectory);
        string path = GetPath(settings.ServerDirectory);
        ServerPropertiesDocument doc = File.Exists(path)
            ? new ServerPropertiesDocument(File.ReadAllText(path))
            : new ServerPropertiesDocument();

        doc.Set("server-port", Clamp(settings.Port, 1, 65535));
        doc.Set("level-name", string.IsNullOrWhiteSpace(settings.LevelName) ? "world" : settings.LevelName.Trim());
        if (!string.IsNullOrWhiteSpace(settings.LevelSeed)) doc.Set("level-seed", settings.LevelSeed.Trim());
        doc.Set("motd", settings.Motd ?? "");
        doc.Set("max-players", Math.Max(1, settings.MaxPlayers));
        doc.Set("difficulty", settings.Difficulty ?? "normal");
        doc.Set("gamemode", settings.Gamemode ?? "survival");
        doc.Set("online-mode", settings.OnlineMode);
        doc.Set("pvp", settings.Pvp);
        doc.Set("white-list", settings.WhiteList);
        doc.Set("view-distance", Clamp(settings.ViewDistance, 3, 32));
        doc.Set("simulation-distance", Clamp(settings.SimulationDistance, 3, 32));
        doc.Save(path);
    }

    private static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));
}
