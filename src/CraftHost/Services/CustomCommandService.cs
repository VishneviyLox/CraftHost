using System.Text;
using System.Text.Json;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed class CustomCommandDef
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>Дополнительные фиксированные аргументы (всего с именем не более 3 полей).</summary>
    public List<string> Args { get; set; } = new();
    public string Description { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>APP:STOP, APP:RESTART:секунды, CMD:команда или SCRIPT:исходный_код.</summary>
    public string Action { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public string CommandText => "/" + string.Join(" ", new[] { Name }.Concat(Args ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)));
}

/// <summary>Пользовательское действие, добавленное в словарь подсказок.</summary>
public sealed class CustomActionPreset
{
    public string Value { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>
/// Пользовательские команды Minecraft: хранит определения в %AppData%\CraftHost\custom-commands.json,
/// генерирует KubeJS-скрипт kubejs/server_scripts/crafthost_custom_commands.js и выполняет действие команды,
/// когда игрок вводит её в игре (маркер [CraftHost:CustomCommand] в логе сервера).
/// </summary>
public sealed class CustomCommandService : IDisposable
{
    public const string Marker = "[CraftHost:CustomCommand]";
    private readonly SettingsService _settings;
    private readonly ServerManager _server;
    private readonly string _file;
    private readonly string _actionsFile;
    private readonly object _sync = new();
    private List<CustomCommandDef> _commands = new();
    private List<CustomActionPreset> _customActions = new();
    private bool _disposed;

    public event Action? CommandsChanged;

    public CustomCommandService(SettingsService settings, ServerManager server, AppPaths paths)
    {
        _settings = settings;
        _server = server;
        Directory.CreateDirectory(paths.AppDataDirectory);
        _file = Path.Combine(paths.AppDataDirectory, "custom-commands.json");
        _actionsFile = Path.Combine(paths.AppDataDirectory, "custom-actions.json");
        Load();
        _server.LogReceived += OnLogReceived;
    }

    public string StoragePath => _file;

    /// <summary>Пользовательские действия из словаря подсказок (хранятся в custom-actions.json).</summary>
    public IReadOnlyList<CustomActionPreset> GetCustomActions()
    {
        lock (_sync) return _customActions.Select(a => new CustomActionPreset { Value = a.Value, Description = a.Description, CreatedAt = a.CreatedAt }).ToList();
    }

    public CustomActionPreset AddCustomAction(string value, string? description)
    {
        string v = (value ?? "").Trim();
        if (v.Length == 0) throw new InvalidOperationException("Укажите действие, которое нужно сохранить в словарь.");
        string d = (description ?? "").Trim();
        if (d.Length == 0) d = "своё действие";
        if (d.Length > 60) d = d[..60];
        CustomActionPreset result;
        lock (_sync)
        {
            CustomActionPreset? existing = _customActions.FirstOrDefault(a => a.Value.Equals(v, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Value = v;
                existing.Description = d;
                result = existing;
            }
            else
            {
                result = new CustomActionPreset { Value = v, Description = d };
                _customActions.Add(result);
            }
            SaveActionsLocked();
        }
        return new CustomActionPreset { Value = result.Value, Description = result.Description, CreatedAt = result.CreatedAt };
    }

    public bool RemoveCustomAction(string value)
    {
        string v = (value ?? "").Trim();
        if (v.Length == 0) return false;
        bool removed;
        lock (_sync)
        {
            removed = _customActions.RemoveAll(a => a.Value.Equals(v, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) SaveActionsLocked();
        }
        return removed;
    }

    private void LoadCustomActions()
    {
        try
        {
            if (File.Exists(_actionsFile)) _customActions = JsonSerializer.Deserialize<List<CustomActionPreset>>(File.ReadAllText(_actionsFile), JsonOptions) ?? new List<CustomActionPreset>();
        }
        catch { _customActions = new List<CustomActionPreset>(); }
    }

    private void SaveActionsLocked()
    {
        try { File.WriteAllText(_actionsFile, JsonSerializer.Serialize(_customActions, JsonOptions), new UTF8Encoding(false)); } catch { /* ignore */ }
    }

    public IReadOnlyList<CustomCommandDef> GetCommands()
    {
        lock (_sync) return _commands.OrderBy(c => c.CreatedAt).Select(Clone).ToList();
    }

    public CustomCommandDef Save(CustomCommandDef def)
    {
        def.Name = CleanToken(def.Name).TrimStart('/');
        def.Args = (def.Args ?? new List<string>()).Select(CleanToken).Where(a => a.Length > 0).Take(2).ToList();
        def.Description = (def.Description ?? "").Trim();
        if (def.Description.Length > 50) def.Description = def.Description[..50];
        def.Action = NormalizeAction(def.Action);
        if (def.Name.Length == 0) throw new InvalidOperationException("Укажите имя команды (первое поле после «/»).");
        if (def.Name.Any(char.IsWhiteSpace)) throw new InvalidOperationException("Имя команды не должно содержать пробелы — для аргументов используйте кнопку «+».");
        lock (_sync)
        {
            if (_commands.Any(c => c.Id != def.Id && c.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase) && c.Args.SequenceEqual(def.Args, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Команда с таким именем и аргументами уже существует.");
            int index = _commands.FindIndex(c => c.Id == def.Id);
            if (index >= 0) _commands[index] = Clone(def);
            else _commands.Add(Clone(def));
            SaveLocked();
        }
        Regenerate();
        Raise();
        return Clone(def);
    }

    public bool Delete(Guid id)
    {
        bool removed;
        lock (_sync)
        {
            removed = _commands.RemoveAll(c => c.Id == id) > 0;
            if (removed) SaveLocked();
        }
        if (removed)
        {
            Regenerate();
            Raise();
        }
        return removed;
    }

    public bool SetEnabled(Guid id, bool enabled)
    {
        bool changed = false;
        lock (_sync)
        {
            CustomCommandDef? c = _commands.FirstOrDefault(x => x.Id == id);
            if (c != null && c.Enabled != enabled)
            {
                c.Enabled = enabled;
                SaveLocked();
                changed = true;
            }
        }
        if (changed)
        {
            Regenerate();
            Raise();
        }
        return changed;
    }

    private static string CleanToken(string? value) => (value ?? "").Trim().Replace('|', '/').Replace("\r", "").Replace("\n", "");

    /// <summary>Словарь действий: простые алиасы (shutdown, restart, shutdown_delay…) превращаются в APP:-действия.</summary>
    public static string NormalizeAction(string? raw)
    {
        string a = (raw ?? "").Trim();
        if (a.Length == 0) return "";
        if (a.StartsWith("SCRIPT:", StringComparison.OrdinalIgnoreCase)) return "SCRIPT:" + a["SCRIPT:".Length..];
        if (a.StartsWith("APP:", StringComparison.OrdinalIgnoreCase))
        {
            string rest = a[4..].Trim();
            string upper = rest.ToUpperInvariant();
            string[] parts = rest.Split(':', StringSplitOptions.RemoveEmptyEntries);
            if (upper.StartsWith("RESTART", StringComparison.Ordinal))
            {
                int sec = parts.Length >= 2 && int.TryParse(parts[1], out int s) ? Math.Clamp(s, 0, 3600) : 60;
                return $"APP:RESTART:{sec}";
            }
            if (upper.StartsWith("SHUTDOWN", StringComparison.Ordinal))
            {
                int sec = parts.Length >= 2 && int.TryParse(parts[1], out int s) ? Math.Clamp(s, 0, 3600) : 60;
                return $"APP:SHUTDOWN:{sec}";
            }
            if (upper.StartsWith("STOP", StringComparison.Ordinal)) return "APP:STOP";
            return "APP:" + upper;
        }
        string lower = a.ToLowerInvariant();
        if (lower is "shutdown" or "stop" or "stopserver" or "выключить" or "выключить сервер" or "выключение")
            return "APP:STOP";
        if (lower is "restart" or "перезапустить" or "перезапуск")
            return "APP:RESTART:60";
        if (lower is "shutdown_delay" or "shutdown-delay" or "stopdelay" or "выключить с задержкой")
            return "APP:SHUTDOWN:60";
        if (lower is "stopserver" or "stop_server" or "stopsrv")
            return "APP:STOP";
        if (lower is "restartserver" or "restart_server" or "restartsrv")
            return "APP:RESTART:60";
        if (lower is "shutdownserver" or "shutdown_server" or "shutdownsrv")
            return "APP:SHUTDOWN:60";
        if (lower.StartsWith("restartserver ", StringComparison.Ordinal) || lower.StartsWith("restart_server ", StringComparison.Ordinal) || lower.StartsWith("restart ", StringComparison.Ordinal))
        {
            string[] parts = lower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 && int.TryParse(parts[1], out int sec) ? $"APP:RESTART:{Math.Clamp(sec, 0, 3600)}" : "APP:RESTART:60";
        }
        if (lower.StartsWith("shutdownserver ", StringComparison.Ordinal) || lower.StartsWith("shutdown_server ", StringComparison.Ordinal) ||
            lower.StartsWith("shutdown ", StringComparison.Ordinal) || lower.StartsWith("shutdown_delay ", StringComparison.Ordinal) || lower.StartsWith("stopdelay ", StringComparison.Ordinal))
        {
            string[] parts = lower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 && int.TryParse(parts[1], out int sec) ? $"APP:SHUTDOWN:{Math.Clamp(sec, 0, 3600)}" : "APP:SHUTDOWN:60";
        }
        if (a.StartsWith("CMD:", StringComparison.OrdinalIgnoreCase)) return "CMD:" + a[4..].Trim();
        return a;
    }

    /// <summary>Генерирует KubeJS-скрипт для включённых команд и скрипты из загруженных файлов.</summary>
    public void Regenerate()
    {
        string serverDir = _settings.Settings.Server.ServerDirectory;
        if (string.IsNullOrWhiteSpace(serverDir) || !Directory.Exists(Path.Combine(serverDir, "kubejs"))) return;
        try
        {
            string scriptsDir = Path.Combine(serverDir, "kubejs", "server_scripts");
            Directory.CreateDirectory(scriptsDir);
            // Удаляем старые сгенерированные скрипты-вложения
            foreach (string old in Directory.EnumerateFiles(scriptsDir, "crafthost_custom_*.js", SearchOption.TopDirectoryOnly).ToList())
            {
                try { File.Delete(old); } catch { }
            }

            List<CustomCommandDef> commands;
            lock (_sync) commands = _commands.Select(Clone).ToList();
            var sb = new StringBuilder();
            sb.AppendLine("// CraftHost: пользовательские команды. Файл генерируется автоматически — изменения будут перезаписаны.");
            sb.AppendLine("ServerEvents.commandRegistry(event => {");
            sb.AppendLine("  const { commands: Commands } = event");
            foreach (CustomCommandDef cmd in commands.Where(c => c.Enabled))
            {
                if (cmd.Action.StartsWith("SCRIPT:", StringComparison.OrdinalIgnoreCase))
                {
                    string code = cmd.Action["SCRIPT:".Length..];
                    if (!string.IsNullOrWhiteSpace(code))
                        File.WriteAllText(Path.Combine(scriptsDir, $"crafthost_custom_{cmd.Id:N}.js"), code, new UTF8Encoding(false));
                    continue;
                }
                bool opOnly = cmd.Action.StartsWith("APP:", StringComparison.OrdinalIgnoreCase);
                var literals = new List<string> { cmd.Name };
                literals.AddRange(cmd.Args);
                sb.Append("  event.register(Commands.literal(").Append(Js(literals[0])).Append(')');
                if (opOnly) sb.Append(".requires(src => src.hasPermission(2))");
                for (int i = 1; i < literals.Count; i++)
                    sb.Append(".then(Commands.literal(").Append(Js(literals[i])).Append("))");
                sb.Append(".executes(ctx => { const p = ctx.source.player; if (p) console.info(")
                    .Append(Js($"{Marker} {cmd.Id:N}|")).Append(" + String(p.username)); return 1; }));");
                sb.AppendLine();
            }
            sb.AppendLine("})");
            File.WriteAllText(Path.Combine(scriptsDir, "crafthost_custom_commands.js"), sb.ToString(), new UTF8Encoding(false));
        }
        catch { /* ignore */ }
    }

    private static string Js(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    private void OnLogReceived(LogEntry entry)
    {
        string message = entry.Message ?? "";
        int idx = message.IndexOf(Marker, StringComparison.Ordinal);
        if (idx < 0) return;
        string payload = message[(idx + Marker.Length)..].Trim();
        string[] parts = payload.Split('|');
        if (parts.Length < 2 || !Guid.TryParse(parts[0].Trim(), out Guid id)) return;
        string player = parts[1].Trim();
        CustomCommandDef? cmd;
        lock (_sync) cmd = _commands.FirstOrDefault(c => c.Id == id && c.Enabled);
        if (cmd == null) return;
        _ = Task.Run(() => ExecuteAsync(cmd, player));
    }

    private async Task ExecuteAsync(CustomCommandDef cmd, string player)
    {
        string action = cmd.Action ?? "";
        try
        {
            if (action.Equals("APP:STOP", StringComparison.OrdinalIgnoreCase))
            {
                if (_server.Status == ServerStatus.Running)
                {
                    try { await _server.SendCommandAsync(ServerCommandHelper.BuildPrivateTellraw("@a", $"Команда /{cmd.Name}: сервер выключается…")); } catch { }
                    await _server.StopAsync().ConfigureAwait(false);
                }
                return;
            }
            if (action.StartsWith("APP:SHUTDOWN", StringComparison.OrdinalIgnoreCase))
            {
                int delay = 0;
                string[] ap = action.Split(':');
                if (ap.Length >= 3) int.TryParse(ap[2], out delay);
                delay = Math.Clamp(delay, 0, 3600);
                if (_server.Status == ServerStatus.Running)
                {
                    try { await _server.SendCommandAsync($"say Сервер будет выключен через {delay} с (/{cmd.Name})."); } catch { }
                }
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
                if (_server.Status == ServerStatus.Running) await _server.StopAsync().ConfigureAwait(false);
                return;
            }
            if (action.StartsWith("APP:RESTART", StringComparison.OrdinalIgnoreCase))
            {
                int delay = 0;
                string[] ap = action.Split(':');
                if (ap.Length >= 3) int.TryParse(ap[2], out delay);
                delay = Math.Clamp(delay, 0, 3600);
                if (_server.Status == ServerStatus.Running)
                {
                    try { await _server.SendCommandAsync($"say Сервер будет перезапущен через {delay} с (/{cmd.Name})."); } catch { }
                }
                await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
                if (_server.Status is ServerStatus.Running or ServerStatus.Stopped or ServerStatus.Crashed)
                    await _server.RestartAsync(_settings.Settings.Server.EulaAccepted).ConfigureAwait(false);
                return;
            }
            if (action.StartsWith("CMD:", StringComparison.OrdinalIgnoreCase)) action = action[4..].Trim();
            if (action.Length > 0 && _server.Status is ServerStatus.Running or ServerStatus.Starting)
            {
                if (action.Equals("stop", StringComparison.OrdinalIgnoreCase)) return;
                await _server.SendCommandAsync(action).ConfigureAwait(false);
            }
        }
        catch { /* ignore */ }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_file)) _commands = JsonSerializer.Deserialize<List<CustomCommandDef>>(File.ReadAllText(_file), JsonOptions) ?? new List<CustomCommandDef>();
        }
        catch { _commands = new List<CustomCommandDef>(); }
        LoadCustomActions();
    }

    private void SaveLocked()
    {
        try { File.WriteAllText(_file, JsonSerializer.Serialize(_commands, JsonOptions), new UTF8Encoding(false)); } catch { /* ignore */ }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static CustomCommandDef Clone(CustomCommandDef c) => new()
    {
        Id = c.Id, Name = c.Name, Args = (c.Args ?? new List<string>()).ToList(), Description = c.Description,
        Enabled = c.Enabled, Action = c.Action, CreatedAt = c.CreatedAt
    };

    private void Raise()
    {
        try { CommandsChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _server.LogReceived -= OnLogReceived;
    }
}
