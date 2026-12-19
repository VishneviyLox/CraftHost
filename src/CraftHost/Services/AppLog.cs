namespace CraftHost.Services;

/// <summary>Простой потокобезопасный журнал действий приложения.</summary>
public sealed class AppLog
{
    private readonly string _path;
    private readonly object _sync = new();

    public AppLog(string path)
    {
        _path = path;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        catch
        {
            // ignored
        }
    }

    public void Write(string message)
    {
        try
        {
            lock (_sync)
            {
                File.AppendAllText(_path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Журнал не должен ронять приложение.
        }
    }
}
