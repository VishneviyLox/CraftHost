using System.Text;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
    /// <summary>
    /// Рассылает напоминание получателям (администраторы и получатели уведомлений). Возвращает число доставленных.
    /// Во время технического обслуживания сообщение получают администраторы и beta-тестеры, обычные пользователи — нет.
    /// </summary>
    public async Task<int> BroadcastToAllAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(_telegram.BotToken)) return 0;
        List<long> recipients = GetNotificationRecipientIds(includeAdmins: true, includeRegular: !IsMaintenanceActive);
        if (IsMaintenanceActive) recipients = recipients.Concat(GetBetaIds()).Distinct().ToList();
        if (recipients.Count == 0) return 0;
        string message = $"📢 <b>Напоминание</b>\n\n{Html(text)}";
        return await SendToIdsAsync(_telegram.BotToken, recipients, message, null).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------
    // Техническое обслуживание
    // ---------------------------------------------------------------------

    private const string DefaultMaintenanceMessage = "Проводятся технические работы. Спасибо за понимание!";

    /// <summary>Активно ли техническое обслуживание прямо сейчас (с учётом времени окончания).</summary>
    public bool IsMaintenanceActive
    {
        get
        {
            lock (_maintenanceSync)
            {
                TelegramSettings t = _settingsService.Settings.Telegram;
                return t.MaintenanceEnabled && (t.MaintenanceUntil is not DateTimeOffset until || until > DateTimeOffset.Now);
            }
        }
    }

    public DateTimeOffset? MaintenanceUntil
    {
        get
        {
            lock (_maintenanceSync)
            {
                TelegramSettings t = _settingsService.Settings.Telegram;
                return t.MaintenanceEnabled ? t.MaintenanceUntil : null;
            }
        }
    }

    /// <summary>Текст сообщения к техническому обслуживанию (черновик или активное сообщение).</summary>
    public string MaintenanceMessage
    {
        get
        {
            lock (_maintenanceSync)
            {
                return _settingsService.Settings.Telegram.MaintenanceMessage ?? "";
            }
        }
    }

    private static string CleanMaintenanceMessage(string? message)
    {
        string clean = (message ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (clean.Length > 600) clean = clean[..600];
        return clean;
    }

    /// <summary>Сохраняет сообщение к техническому обслуживанию (показывается всем пользователям в уведомлении и статусе).</summary>
    public void SetMaintenanceMessage(string? message)
    {
        lock (_maintenanceSync)
        {
            TelegramSettings t = _settingsService.Settings.Telegram;
            t.MaintenanceMessage = CleanMaintenanceMessage(message);
            try { _settingsService.Save(_settingsService.Settings); } catch { /* ignore */ }
        }
        RaiseMaintenanceChanged();
    }

    /// <summary>
    /// Включает техническое обслуживание на указанный срок и рассылает уведомление с временем и сообщением администратора
    /// всем пользователям. Во время обслуживания обычные уведомления получают только администраторы и beta-тестеры.
    /// </summary>
    public Task<(DateTimeOffset Until, int Delivered, int Total)> StartMaintenanceAsync(TimeSpan duration, CancellationToken ct = default)
        => StartMaintenanceAsync(duration, null, ct);

    public async Task<(DateTimeOffset Until, int Delivered, int Total)> StartMaintenanceAsync(TimeSpan duration, string? message, CancellationToken ct = default)
    {
        if (duration < TimeSpan.FromMinutes(1)) duration = TimeSpan.FromMinutes(1);
        if (duration > TimeSpan.FromDays(30)) duration = TimeSpan.FromDays(30);
        DateTimeOffset now = DateTimeOffset.Now;
        DateTimeOffset until = now + duration;
        string effectiveMessage;

        await _maintenanceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_maintenanceSync)
            {
                TelegramSettings t = _settingsService.Settings.Telegram;
                t.MaintenanceEnabled = true;
                t.MaintenanceStartedAt = now;
                t.MaintenanceUntil = until;
                if (message != null) t.MaintenanceMessage = CleanMaintenanceMessage(message);
                effectiveMessage = t.MaintenanceMessage ?? "";
                try { _settingsService.Save(_settingsService.Settings); } catch { /* ignore */ }
            }
            RaiseMaintenanceChanged();
            Log($"Техническое обслуживание включено до {until.LocalDateTime:dd.MM.yyyy HH:mm}.");
            (int delivered, int total) = await NotifyMaintenanceAsync(started: true, until, duration, effectiveMessage, now, ct).ConfigureAwait(false);
            return (until, delivered, total);
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    /// <summary>Досрочно завершает техническое обслуживание и сообщает об этом всем пользователям.</summary>
    public async Task<(bool WasActive, int Delivered, int Total)> StopMaintenanceAsync(CancellationToken ct = default)
    {
        await _maintenanceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool wasActive;
            DateTimeOffset? until;
            DateTimeOffset? startedAt;
            string message;
            lock (_maintenanceSync)
            {
                TelegramSettings t = _settingsService.Settings.Telegram;
                wasActive = t.MaintenanceEnabled;
                until = t.MaintenanceUntil;
                startedAt = t.MaintenanceStartedAt;
                message = t.MaintenanceMessage ?? "";
                t.MaintenanceEnabled = false;
                t.MaintenanceStartedAt = null;
                t.MaintenanceUntil = null;
                try { _settingsService.Save(_settingsService.Settings); } catch { /* ignore */ }
            }
            if (!wasActive) return (false, 0, 0);
            RaiseMaintenanceChanged();
            Log("Техническое обслуживание завершено.");
            (int delivered, int total) = await NotifyMaintenanceAsync(started: false, until, null, message, startedAt, ct).ConfigureAwait(false);
            return (true, delivered, total);
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    private async Task CheckMaintenanceExpiryAsync()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _maintenanceCheckInProgress, 1) != 0) return;
        try
        {
            bool expired;
            DateTimeOffset? until;
            DateTimeOffset? startedAt;
            string message;
            lock (_maintenanceSync)
            {
                TelegramSettings t = _settingsService.Settings.Telegram;
                expired = t.MaintenanceEnabled && t.MaintenanceUntil is DateTimeOffset u && u <= DateTimeOffset.Now;
                until = t.MaintenanceUntil;
                startedAt = t.MaintenanceStartedAt;
                message = t.MaintenanceMessage ?? "";
                if (expired)
                {
                    t.MaintenanceEnabled = false;
                    t.MaintenanceStartedAt = null;
                    t.MaintenanceUntil = null;
                    try { _settingsService.Save(_settingsService.Settings); } catch { /* ignore */ }
                }
            }
            if (!expired) return;
            RaiseMaintenanceChanged();
            Log("Техническое обслуживание завершено по истечении времени.");
            await NotifyMaintenanceAsync(started: false, until, null, message, startedAt, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Таймер не должен ронять приложение из-за разовых ошибок сохранения/отправки.
        }
        finally
        {
            Interlocked.Exchange(ref _maintenanceCheckInProgress, 0);
        }
    }

    private async Task<(int Delivered, int Total)> NotifyMaintenanceAsync(bool started, DateTimeOffset? until, TimeSpan? duration, string message, DateTimeOffset? startedAt, CancellationToken ct)
    {
        string token = (_telegram.BotToken ?? "").Trim();
        if (token.Length == 0) token = (_settingsService.Settings.Telegram.BotToken ?? "").Trim();
        // Время и сообщение обслуживания видят все пользователи: администраторы, beta-тестеры, получатели и обычные пользователи.
        List<long> recipients = GetAllNotificationAudienceIds();
        if (token.Length == 0 || recipients.Count == 0) return (0, recipients.Count);

        string cleanMessage = CleanMaintenanceMessage(message);
        if (cleanMessage.Length == 0) cleanMessage = DefaultMaintenanceMessage;
        DateTimeOffset now = DateTimeOffset.Now;

        var sb = new StringBuilder();
        if (started)
        {
            sb.AppendLine("🛠 <b>Техническое обслуживание</b>");
            sb.AppendLine();
            sb.AppendLine("Сервер закрыт на техническое обслуживание.");
            sb.AppendLine();
            sb.AppendLine("📝 <b>Сообщение администратора:</b>");
            sb.AppendLine($"<blockquote>{Html(cleanMessage)}</blockquote>");
            sb.AppendLine();
            if (duration is TimeSpan d) sb.AppendLine($"⏳ <b>Планируемое время:</b> {FormatMaintenanceDuration(d)}");
            if (until is DateTimeOffset u) sb.AppendLine($"🕒 <b>Окончание примерно в:</b> {u.LocalDateTime:dd.MM.yyyy HH:mm}");
            sb.AppendLine($"📌 <b>Начало:</b> {now:dd.MM.yyyy HH:mm}");
            sb.AppendLine();
            sb.AppendLine("ℹ️ Время обслуживания видят все пользователи. Пока идёт обслуживание, обычные уведомления получают только администраторы и beta-тестеры.");
            sb.Append("Мы пришлём сообщение, когда сервер снова будет доступен. Спасибо за понимание!");
        }
        else
        {
            sb.AppendLine("✅ <b>Техническое обслуживание завершено</b>");
            sb.AppendLine();
            sb.AppendLine("Сервер снова доступен — можно заходить в игру!");
            sb.AppendLine();
            if (until is DateTimeOffset u && u <= now) sb.AppendLine($"🕒 <b>Плановое окончание:</b> {u.LocalDateTime:dd.MM.yyyy HH:mm}");
            sb.AppendLine($"🕒 <b>Фактическое завершение:</b> {now:dd.MM.yyyy HH:mm}");
            if (startedAt is DateTimeOffset s)
            {
                TimeSpan actual = now - s;
                if (actual < TimeSpan.Zero) actual = TimeSpan.Zero;
                string actualText = actual.TotalMinutes < 1 ? "менее минуты" : FormatMaintenanceDuration(actual);
                sb.AppendLine($"⏱ <b>Длительность:</b> {actualText}");
            }
            if (cleanMessage.Length > 0 && !string.Equals(cleanMessage, DefaultMaintenanceMessage, StringComparison.Ordinal))
                sb.AppendLine($"📝 <b>Сообщение:</b> {Html(cleanMessage)}");
            sb.AppendLine();
            sb.Append("Обычные уведомления снова приходят всем пользователям.");
        }

        string text = sb.ToString().TrimEnd();
        int delivered = 0;
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (long recipientId in recipients)
            {
                try
                {
                    await SendMessageAsync(token, recipientId, text, null, ct).ConfigureAwait(false);
                    delivered++;
                }
                catch (Exception ex)
                {
                    Log($"Не удалось отправить уведомление об обслуживании получателю {recipientId}: {Friendly(ex, token)}");
                }
            }
        }
        finally
        {
            _sendLock.Release();
        }
        return (delivered, recipients.Count);
    }

    private static string FormatMaintenanceDuration(TimeSpan d)
    {
        if (d.TotalDays >= 1 && d.TotalDays == Math.Floor(d.TotalDays)) return $"{(int)d.TotalDays} дн.";
        if (d.TotalHours >= 1)
        {
            int h = (int)d.TotalHours;
            int m = d.Minutes;
            return m > 0 ? $"{h} ч {m} мин" : $"{h} ч";
        }
        return $"{Math.Max(1, (int)Math.Round(d.TotalMinutes))} мин";
    }

    private void RaiseMaintenanceChanged()
    {
        try { MaintenanceChanged?.Invoke(); } catch { }
    }

    // ---------------------------------------------------------------------
    // Получатели уведомлений (всегда читаем актуальные списки, чтобы новые
    // пользователи и администраторы сразу получали сообщения)
    // ---------------------------------------------------------------------

    private List<long> GetAdminIds()
    {
        var ids = new List<long>(_settingsService.Settings.Telegram.AdminIds);
        if (_users != null)
        {
            foreach (TelegramUser user in _users.GetUsers())
                if (user.Status == TelegramUserStatus.Admin) ids.Add(user.Id);
        }
        return ids.Distinct().ToList();
    }

    private List<long> GetBetaIds()
    {
        return _users?.GetBetaTesterIds().ToList() ?? new List<long>();
    }

    private List<long> GetNotificationRecipientIds(bool includeAdmins, bool includeRegular)
    {
        var ids = new List<long>();
        if (includeAdmins) ids.AddRange(GetAdminIds());
        if (includeRegular)
        {
            ids.AddRange(_settingsService.Settings.Telegram.NotificationChatIds);
            if (_users != null)
            {
                foreach (TelegramUser user in _users.GetUsers())
                    if (user.Status == TelegramUserStatus.Approved) ids.Add(user.Id);
            }
        }
        return ids.Distinct().ToList();
    }

    /// <summary>Все получатели уведомлений об обслуживании: администраторы, получатели, обычные пользователи и beta-тестеры.</summary>
    private List<long> GetAllNotificationAudienceIds()
    {
        var ids = new List<long>(GetNotificationRecipientIds(includeAdmins: true, includeRegular: true));
        ids.AddRange(GetBetaIds());
        return ids.Distinct().ToList();
    }
}
