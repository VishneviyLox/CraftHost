using System.Text;
using System.Text.Json;
using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>
/// Планировщик напоминаний: хранит задачи в %AppData%\CraftHost\scheduled-tasks.json,
/// каждые несколько секунд проверяет наступившие и отправляет сообщение в чат Minecraft
/// (цветной tellraw) и/или всем получателям Telegram. Отправленная задача удаляется из списка.
/// </summary>
public sealed class SchedulerService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly ServerManager _server;
    private readonly string _file;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _timer;
    private List<ScheduledTask> _tasks = new();
    private bool _disposed;

    public event Action? TasksChanged;
    public event Action<ScheduledTaskResult>? TaskSent;

    /// <summary>Отправка в Telegram (задаётся после создания Telegram-бота). Возвращает число доставленных получателей.</summary>
    public Func<string, Task<int>>? TelegramBroadcast { get; set; }

    public string StoragePath => _file;

    public SchedulerService(SettingsService settings, ServerManager server, AppPaths paths)
    {
        _settings = settings;
        _server = server;
        Directory.CreateDirectory(paths.AppDataDirectory);
        _file = Path.Combine(paths.AppDataDirectory, "scheduled-tasks.json");
        Load();
        _timer = new Timer(_ => _ = CheckNowAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public IReadOnlyList<ScheduledTask> GetTasks()
    {
        lock (_sync)
        {
            return _tasks.OrderBy(t => t.SendAt).Select(Clone).ToList();
        }
    }

    public ScheduledTask Add(string message, DateTimeOffset sendAt, bool sendToMinecraft, bool sendToTelegram)
    {
        string clean = (message ?? "").Replace("\r\n", "\n").Trim();
        if (clean.Length == 0) throw new InvalidOperationException("Текст сообщения не может быть пустым.");
        if (clean.Length > 1000) clean = clean[..1000];
        if (!sendToMinecraft && !sendToTelegram) throw new InvalidOperationException("Выберите хотя бы один способ отправки: в Minecraft или в Telegram.");
        var task = new ScheduledTask
        {
            Id = Guid.NewGuid(),
            Message = clean,
            SendAt = sendAt,
            SendToMinecraft = sendToMinecraft,
            SendToTelegram = sendToTelegram,
            CreatedAt = DateTimeOffset.Now
        };
        lock (_sync)
        {
            _tasks.Add(task);
            SaveLocked();
        }
        RaiseTasksChanged();
        return Clone(task);
    }

    public bool Remove(Guid id)
    {
        bool removed;
        lock (_sync)
        {
            removed = _tasks.RemoveAll(t => t.Id == id) > 0;
            if (removed) SaveLocked();
        }
        if (removed) RaiseTasksChanged();
        return removed;
    }

    /// <summary>Проверяет задачи и отправляет наступившие. Возвращает результаты отправки.</summary>
    public async Task<IReadOnlyList<ScheduledTaskResult>> CheckNowAsync()
    {
        if (_disposed) return Array.Empty<ScheduledTaskResult>();
        var results = new List<ScheduledTaskResult>();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            List<ScheduledTask> due;
            lock (_sync)
            {
                due = _tasks.Where(t => t.SendAt <= DateTimeOffset.Now).Select(Clone).ToList();
            }
            if (due.Count == 0) return results;

            foreach (ScheduledTask task in due)
            {
                ScheduledTaskResult result = await DeliverAsync(task).ConfigureAwait(false);
                lock (_sync)
                {
                    _tasks.RemoveAll(t => t.Id == task.Id);
                    SaveLocked();
                }
                results.Add(result);
                try { TaskSent?.Invoke(result); } catch { }
            }
            RaiseTasksChanged();
        }
        finally
        {
            _gate.Release();
        }
        return results;
    }

    private async Task<ScheduledTaskResult> DeliverAsync(ScheduledTask task)
    {
        bool mcSent = false;
        bool tgSent = false;
        int delivered = 0;
        string? error = null;

        if (task.SendToMinecraft)
        {
            if (_server.Status is ServerStatus.Running or ServerStatus.Starting)
            {
                try
                {
                    await _server.SendCommandAsync(ServerCommandHelper.BuildServerTellraw(task.Message)).ConfigureAwait(false);
                    mcSent = true;
                }
                catch (Exception ex)
                {
                    error = "Minecraft: " + ex.Message;
                }
            }
            else
            {
                error = "Minecraft: сервер не запущен — сообщение в игру не отправлено";
            }
        }

        if (task.SendToTelegram && TelegramBroadcast != null)
        {
            try
            {
                delivered = await TelegramBroadcast(task.Message).ConfigureAwait(false);
                tgSent = delivered > 0;
                if (!tgSent && error == null) error = "Telegram: нет получателей или бот не подключён";
            }
            catch (Exception ex)
            {
                error = (error == null ? "" : error + "; ") + "Telegram: " + ex.Message;
            }
        }
        else if (task.SendToTelegram)
        {
            error = (error == null ? "" : error + "; ") + "Telegram: сервис недоступен";
        }

        return new ScheduledTaskResult(task, mcSent, tgSent, delivered, error);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_file)) return;
            List<ScheduledTask>? loaded = JsonSerializer.Deserialize<List<ScheduledTask>>(File.ReadAllText(_file), JsonOptions);
            if (loaded != null) _tasks = loaded.Where(t => t != null && t.Id != Guid.Empty && !string.IsNullOrWhiteSpace(t.Message)).ToList();
        }
        catch
        {
            _tasks = new List<ScheduledTask>();
        }
    }

    private void SaveLocked()
    {
        try
        {
            File.WriteAllText(_file, JsonSerializer.Serialize(_tasks.OrderBy(t => t.SendAt).ToList(), JsonOptions), new UTF8Encoding(false));
        }
        catch { /* ignore */ }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static ScheduledTask Clone(ScheduledTask t) => new()
    {
        Id = t.Id,
        Message = t.Message,
        SendAt = t.SendAt,
        SendToMinecraft = t.SendToMinecraft,
        SendToTelegram = t.SendToTelegram,
        CreatedAt = t.CreatedAt
    };

    private void RaiseTasksChanged()
    {
        try { TasksChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        _gate.Dispose();
    }
}
