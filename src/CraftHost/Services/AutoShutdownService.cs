using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>
/// Автовыключение пустого сервера: если на сервере никого нет дольше заданного времени,
/// отправляет предупреждение в игру и (если включено) в Telegram и запускает обратный отсчёт.
/// Если игрок заходит во время отсчёта — выключение отменяется.
/// </summary>
public sealed class AutoShutdownService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly ServerManager _server;
    private readonly Func<string, Task<int>>? _telegramBroadcast;
    private readonly Timer _timer;
    private readonly object _sync = new();
    private DateTimeOffset? _emptySince;
    private DateTimeOffset? _shutdownAt;
    private bool _stopping;
    private bool _disposed;

    public event Action<string>? StatusChanged;

    public AutoShutdownService(SettingsService settings, ServerManager server, Func<string, Task<int>>? telegramBroadcast = null)
    {
        _settings = settings;
        _server = server;
        _telegramBroadcast = telegramBroadcast;
        _timer = new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public string StatusText
    {
        get
        {
            lock (_sync)
            {
                if (_shutdownAt is DateTimeOffset at) return $"Выключение через {Math.Max(0, (int)Math.Ceiling((at - DateTimeOffset.Now).TotalSeconds))} с";
                if (_emptySince is DateTimeOffset since)
                {
                    double left = Math.Max(0, _settings.Settings.Preferences.AutoShutdownIdleSeconds - (DateTimeOffset.Now - since).TotalSeconds);
                    return left >= 60 ? $"Сервер пуст: предупреждение через {(int)Math.Ceiling(left / 60)} мин" : $"Сервер пуст: предупреждение через {(int)Math.Ceiling(left)} с";
                }
                return "Сервер пуст: ожидание игроков";
            }
        }
    }

    public async Task TickAsync()
    {
        if (_disposed) return;
        PreferencesSnapshot prefs = Snapshot();
        if (!prefs.Enabled || _server.Status != ServerStatus.Running)
        {
            lock (_sync) { _emptySince = null; _shutdownAt = null; }
            return;
        }
        int players = _server.GetPlayerCount();
        if (players > 0)
        {
            bool wasCountingDown;
            lock (_sync)
            {
                wasCountingDown = _shutdownAt != null;
                _emptySince = null;
                _shutdownAt = null;
            }
            if (wasCountingDown)
            {
                try { await _server.SendCommandAsync(ServerCommandHelper.BuildServerTellraw("Игрок зашёл на сервер — выключение отменено.")).ConfigureAwait(false); } catch { }
                StatusChanged?.Invoke("Выключение отменено: игрок в сети");
            }
            return;
        }

        DateTimeOffset now = DateTimeOffset.Now;
        bool startCountdown = false;
        bool doStop = false;
        int countdown = prefs.CountdownSeconds;
        lock (_sync)
        {
            _emptySince ??= now;
            if (_shutdownAt == null)
            {
                if ((now - _emptySince.Value).TotalSeconds >= prefs.IdleSeconds)
                {
                    _shutdownAt = now.AddSeconds(countdown);
                    startCountdown = true;
                }
            }
            else if (now >= _shutdownAt.Value && !_stopping)
            {
                _stopping = true;
                doStop = true;
            }
        }

        if (startCountdown)
        {
            string idleText = prefs.IdleSeconds >= 3600 && prefs.IdleSeconds % 3600 == 0 ? $"{prefs.IdleSeconds / 3600} ч" : prefs.IdleSeconds >= 60 && prefs.IdleSeconds % 60 == 0 ? $"{prefs.IdleSeconds / 60} мин" : $"{prefs.IdleSeconds} с";
            string text = $"Сервер пуст уже {idleText} и будет выключен через {countdown} с. Зайдите в игру, чтобы отменить выключение.";
            try { await _server.SendCommandAsync(ServerCommandHelper.BuildServerTellraw(text)).ConfigureAwait(false); } catch { }
            if (_telegramBroadcast != null)
            {
                try { await _telegramBroadcast($"⏳ <b>Сервер скоро будет выключен</b>\n\n{text}").ConfigureAwait(false); } catch { }
            }
            StatusChanged?.Invoke(StatusText);
        }

        if (doStop)
        {
            try
            {
                if (_server.Status == ServerStatus.Running) await _server.StopAsync().ConfigureAwait(false);
            }
            catch { /* ignore */ }
            finally
            {
                lock (_sync) { _emptySince = null; _shutdownAt = null; _stopping = false; }
                StatusChanged?.Invoke("Сервер выключен: не было игроков");
            }
        }
    }

    private PreferencesSnapshot Snapshot()
    {
        AppPreferences p = _settings.Settings.Preferences;
        int idle = p.AutoShutdownIdleSeconds > 0 ? p.AutoShutdownIdleSeconds : Math.Max(1, p.AutoShutdownIdleMinutes) * 60;
        return new PreferencesSnapshot(p.AutoShutdownEnabled, Math.Clamp(idle, 1, 604800), Math.Clamp(p.AutoShutdownCountdownSeconds, 5, 86400));
    }

    private sealed record PreferencesSnapshot(bool Enabled, int IdleSeconds, int CountdownSeconds);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
    }
}
