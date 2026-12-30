using System.Text;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
    // ---------------------------------------------------------------------
    // Планировщик задач в Telegram
    // ---------------------------------------------------------------------

    private async Task ShowSchedulerAsync(string token, long chatId, int messageId, string? prefix, CancellationToken ct)
    {
        IReadOnlyList<ScheduledTask> tasks = _scheduler?.GetTasks() ?? Array.Empty<ScheduledTask>();
        var sb = new StringBuilder();
        sb.AppendLine("🗓 <b>Планировщик задач</b>");
        sb.AppendLine();
        if (tasks.Count == 0)
        {
            sb.AppendLine("Задач пока нет. Нажмите «➕ Создать задачу», чтобы запланировать напоминание в игру и/или в Telegram.");
        }
        else
        {
            int i = 1;
            foreach (ScheduledTask task in tasks.Take(12))
            {
                string targets = (task.SendToMinecraft ? "🌍 игра" : "") + (task.SendToMinecraft && task.SendToTelegram ? " · " : "") + (task.SendToTelegram ? "✈️ Telegram" : "");
                string preview = task.Message.Replace('\n', ' ');
                if (preview.Length > 120) preview = preview[..120] + "…";
                sb.AppendLine($"<b>#{i}</b> · 🕒 {task.SendAt.LocalDateTime:dd.MM.yyyy HH:mm} ({Html(FormatScheduleRemaining(task.SendAt))})");
                sb.AppendLine($"   📍 {targets}");
                sb.AppendLine($"   📝 {Html(preview)}");
                i++;
            }
            if (tasks.Count > 12) sb.AppendLine($"…и ещё {tasks.Count - 12}.");
            sb.AppendLine();
            sb.Append("После отправки задача автоматически исчезает из списка.");
        }
        string text = string.IsNullOrWhiteSpace(prefix) ? sb.ToString().TrimEnd() : prefix + "\n\n" + sb.ToString().TrimEnd();

        var rows = new List<object[]>();
        int idx = 1;
        foreach (ScheduledTask task in tasks.Take(10))
        {
            rows.Add([Button($"🗑 Удалить #{idx} ({task.SendAt.LocalDateTime:dd.MM HH:mm})", $"sch:d:{task.Id}")]);
            idx++;
        }
        rows.Add([Button("➕ Создать задачу", "sch:new"), Button("🔄 Обновить", "sch")]);
        rows.Add([Button("◀️ В меню", "menu")]);
        await EditOrSendAsync(token, chatId, messageId, text, rows.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task HandleScheduleCallbackAsync(string token, long chatId, int messageId, string[] parts, CancellationToken ct)
    {
        if (_scheduler == null)
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Планировщик недоступен.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        string action = parts.Length > 1 ? parts[1] : "";

        if (action == "new")
        {
            _pendingReplies.TryRemove(chatId, out _);
            _scheduleDrafts[chatId] = new ScheduleDraft { AwaitingText = true };
            await SendMessageAsync(token, chatId,
                "➕ <b>Новая задача</b>\n\nОтправьте текст напоминания следующим сообщением (например: «Через 10 минут начинаем ивент!»).",
                new object[][] { [Button("❌ Отмена", "sch:cancel")] }, ct).ConfigureAwait(false);
            return;
        }

        if (action == "cancel")
        {
            _scheduleDrafts.TryRemove(chatId, out _);
            await EditOrSendAsync(token, chatId, messageId, "❌ Создание задачи отменено.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        if (action == "d" && parts.Length > 2 && Guid.TryParse(parts[2], out Guid id))
        {
            bool removed = _scheduler.Remove(id);
            await ShowSchedulerAsync(token, chatId, messageId, removed ? "✅ Задача удалена." : "⚠️ Задача уже была удалена.", ct).ConfigureAwait(false);
            return;
        }

        if (!_scheduleDrafts.TryGetValue(chatId, out ScheduleDraft? draft))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Черновик задачи не найден. Создайте задачу заново.",
                new object[][] { [Button("➕ Создать задачу", "sch:new"), Button("◀️ К списку", "sch")] }, ct).ConfigureAwait(false);
            return;
        }

        if (action == "tg" && parts.Length > 2)
        {
            if (parts[2] == "mc") draft.ToMinecraft = !draft.ToMinecraft;
            else if (parts[2] == "tg") draft.ToTelegram = !draft.ToTelegram;
            draft.AwaitingTime = false;
            await EditOrSendAsync(token, chatId, messageId, BuildScheduleDraftText(draft), BuildScheduleDraftKeyboard(draft), ct).ConfigureAwait(false);
            return;
        }

        if (action == "at" && parts.Length > 2)
        {
            TimeSpan? offset = parts[2] switch
            {
                "5m" => TimeSpan.FromMinutes(5),
                "15m" => TimeSpan.FromMinutes(15),
                "30m" => TimeSpan.FromMinutes(30),
                "1h" => TimeSpan.FromHours(1),
                "3h" => TimeSpan.FromHours(3),
                "1d" => TimeSpan.FromDays(1),
                _ => null
            };
            if (offset == null)
            {
                await EditOrSendAsync(token, chatId, messageId, BuildScheduleDraftText(draft), BuildScheduleDraftKeyboard(draft), ct).ConfigureAwait(false);
                return;
            }
            draft.SendAt = DateTimeOffset.Now + offset.Value;
            draft.AwaitingTime = false;
            await EditOrSendAsync(token, chatId, messageId, BuildScheduleDraftText(draft), BuildScheduleDraftKeyboard(draft), ct).ConfigureAwait(false);
            return;
        }

        if (action == "custom")
        {
            draft.AwaitingTime = true;
            await EditOrSendAsync(token, chatId, messageId,
                "🕒 <b>Своё время</b>\n\nОтправьте дату и время следующим сообщением.\nФорматы: <code>ДД.ММ.ГГГГ ЧЧ:ММ</code> (например, <code>25.12.2026 20:00</code>), <code>ДД.ММ ЧЧ:ММ</code> или <code>ЧЧ:ММ</code> (сегодня/завтра).",
                new object[][] { [Button("❌ Отмена", "sch:cancel")] }, ct).ConfigureAwait(false);
            return;
        }

        if (action == "save")
        {
            string? error = null;
            if (draft.SendAt == null) error = "Сначала выберите время отправки (кнопки «Через …», «1 час» и т.д. или «🕒 Своё время»).";
            else if (draft.SendAt <= DateTimeOffset.Now) error = "Это время уже прошло — выберите время в будущем.";
            else if (!draft.ToMinecraft && !draft.ToTelegram) error = "Выберите хотя бы один способ отправки: 🌍 в игру или ✈️ в Telegram.";
            if (error != null)
            {
                await EditOrSendAsync(token, chatId, messageId, $"⚠️ {error}\n\n" + BuildScheduleDraftText(draft), BuildScheduleDraftKeyboard(draft), ct).ConfigureAwait(false);
                return;
            }
            ScheduledTask created = _scheduler.Add(draft.Text, draft.SendAt!.Value, draft.ToMinecraft, draft.ToTelegram);
            _scheduleDrafts.TryRemove(chatId, out _);
            await ShowSchedulerAsync(token, chatId, messageId, $"✅ Задача создана: 🕒 {created.SendAt.LocalDateTime:dd.MM.yyyy HH:mm}", ct).ConfigureAwait(false);
            return;
        }

        await EditOrSendAsync(token, chatId, messageId, BuildScheduleDraftText(draft), BuildScheduleDraftKeyboard(draft), ct).ConfigureAwait(false);
    }

    private async Task HandleScheduleDraftTextAsync(string token, long chatId, ScheduleDraft draft, string text, CancellationToken ct)
    {
        if (draft.AwaitingText)
        {
            string clean = text.Replace("\r\n", "\n").Trim();
            if (clean.Length > 1000) clean = clean[..1000];
            draft.Text = clean;
            draft.AwaitingText = false;
            await SendMessageAsync(token, chatId, BuildScheduleDraftText(draft), BuildScheduleDraftKeyboard(draft), ct).ConfigureAwait(false);
            return;
        }
        if (draft.AwaitingTime)
        {
            if (!TryParseScheduleTime(text, out DateTimeOffset when))
            {
                await SendMessageAsync(token, chatId,
                    "⚠️ Не удалось распознать дату и время. Примеры: <code>25.12.2026 20:00</code>, <code>25.12 20:00</code>, <code>20:00</code>.",
                    new object[][] { [Button("❌ Отмена", "sch:cancel")] }, ct).ConfigureAwait(false);
                return;
            }
            if (when <= DateTimeOffset.Now)
            {
                await SendMessageAsync(token, chatId, "⚠️ Это время уже прошло. Укажите время в будущем.",
                    new object[][] { [Button("❌ Отмена", "sch:cancel")] }, ct).ConfigureAwait(false);
                return;
            }
            draft.SendAt = when;
            draft.AwaitingTime = false;
            await SendMessageAsync(token, chatId, BuildScheduleDraftText(draft), BuildScheduleDraftKeyboard(draft), ct).ConfigureAwait(false);
        }
    }

    private static string BuildScheduleDraftText(ScheduleDraft draft)
    {
        string time = draft.SendAt is DateTimeOffset d ? d.LocalDateTime.ToString("dd.MM.yyyy HH:mm") : "не выбрано";
        string targets = (draft.ToMinecraft ? "🌍 в игру" : "") + (draft.ToMinecraft && draft.ToTelegram ? " · " : "") + (draft.ToTelegram ? "✈️ в Telegram" : "");
        if (targets.Length == 0) targets = "не выбрано";
        return $"🗓 <b>Новая задача</b>\n\n📝 <b>Текст:</b> {Html(draft.Text)}\n🕒 <b>Время:</b> {time}\n📍 <b>Куда:</b> {targets}\n\nВыберите время и способ отправки, затем нажмите «✅ Сохранить».";
    }

    private static object[][] BuildScheduleDraftKeyboard(ScheduleDraft draft) =>
    [
        [Button($"🌍 В игру: {(draft.ToMinecraft ? "✅" : "❌")}", "sch:tg:mc"), Button($"✈️ В Telegram: {(draft.ToTelegram ? "✅" : "❌")}", "sch:tg:tg")],
        [Button("Через 5 мин", "sch:at:5m"), Button("15 мин", "sch:at:15m"), Button("30 мин", "sch:at:30m")],
        [Button("1 час", "sch:at:1h"), Button("3 часа", "sch:at:3h"), Button("1 день", "sch:at:1d")],
        [Button("🕒 Своё время", "sch:custom")],
        [Button("✅ Сохранить", "sch:save"), Button("❌ Отмена", "sch:cancel")]
    ];

    private static bool TryParseScheduleTime(string text, out DateTimeOffset when)
    {
        when = default;
        string value = (text ?? "").Trim();
        if (value.Length == 0) return false;
        string[] formats = ["dd.MM.yyyy HH:mm", "d.M.yyyy H:mm", "dd.MM.yyyy H:mm", "d.M.yyyy HH:mm", "yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm", "dd.MM HH:mm", "d.M H:mm", "HH:mm", "H:mm"];
        string[] exact = ["dd.MM.yyyy HH:mm", "d.M.yyyy H:mm", "dd.MM.yyyy H:mm", "d.M.yyyy HH:mm", "yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm"];
        if (DateTime.TryParseExact(value, exact, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime full))
        {
            when = new DateTimeOffset(full, TimeZoneInfo.Local.GetUtcOffset(full));
            return true;
        }
        if (DateTime.TryParseExact(value, ["dd.MM HH:mm", "d.M H:mm"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime partial))
        {
            int year = DateTime.Now.Year;
            var dt = new DateTime(year, partial.Month, partial.Day, partial.Hour, partial.Minute, 0);
            if (dt < DateTime.Now.AddMinutes(-1)) dt = dt.AddYears(1);
            when = new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
            return true;
        }
        if (TimeSpan.TryParseExact(value, [@"hh\:mm", @"h\:mm"], System.Globalization.CultureInfo.InvariantCulture, out TimeSpan time))
        {
            DateTime dt = DateTime.Today + time;
            if (dt <= DateTime.Now) dt = dt.AddDays(1);
            when = new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
            return true;
        }
        _ = formats;
        return false;
    }

    private static string FormatScheduleRemaining(DateTimeOffset sendAt)
    {
        TimeSpan left = sendAt - DateTimeOffset.Now;
        if (left <= TimeSpan.Zero) return "отправляется";
        if (left.TotalDays >= 1) return $"через {(int)left.TotalDays} д {left.Hours} ч";
        if (left.TotalHours >= 1) return $"через {(int)left.TotalHours} ч {left.Minutes} мин";
        return $"через {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} мин";
    }

    private static string BuildNotifyPromptText() =>
        "📢 <b>Уведомление всем в Telegram</b>\n\n" +
        "Отправьте текст уведомления следующим сообщением — команду вводить не нужно.\n\n" +
        "Сообщение получат все администраторы и получатели уведомлений. Например: «Сегодня в 20:00 собираемся на ивент!».";
}
