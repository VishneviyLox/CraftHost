using System.Text;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
    // ---------------------------------------------------------------------
    // Пользователи Telegram (заявки, админы, чёрный список) и карта
    // ---------------------------------------------------------------------

    private static string ShortUserLabel(TelegramUser u, string prefix = "")
    {
        string label = prefix + u.DisplayNameWithUsername;
        return label.Length > 34 ? label[..33] + "…" : label;
    }

    private async Task ShowUsersAsync(string token, long chatId, int messageId, string? prefix, CancellationToken ct)
    {
        if (_users == null)
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Управление пользователями недоступно.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        IReadOnlyList<TelegramUser> all = _users.GetUsers();
        var pending = all.Where(u => u.Status == TelegramUserStatus.Pending).ToList();
        var approved = all.Where(u => u.Status == TelegramUserStatus.Approved).ToList();
        var admins = all.Where(u => u.Status == TelegramUserStatus.Admin).ToList();
        var blocked = all.Where(u => u.Status == TelegramUserStatus.Blocked).ToList();
        int betaCount = all.Count(u => u.IsBetaTester && u.CanBeBetaTester);

        var sb = new StringBuilder();
        sb.AppendLine("👥 <b>Пользователи бота</b>");
        sb.AppendLine();
        sb.AppendLine($"⏳ Ожидают: <b>{pending.Count}</b> · 👤 Пользователи: <b>{approved.Count}</b> · ⭐ Админы: <b>{admins.Count}</b> · 🧪 Beta: <b>{betaCount}</b> · 🚫 Блок: <b>{blocked.Count}</b>");
        if (pending.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<b>Ожидают одобрения:</b>");
            foreach (TelegramUser u in pending.Take(10))
                sb.AppendLine($"• {Html(u.DisplayNameWithUsername)} · <code>{u.Id}</code>");
        }
        if (approved.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<b>Пользователи:</b>");
            foreach (TelegramUser u in approved.Take(12))
                sb.AppendLine($"• {Html(u.DisplayNameWithUsername)}" + (u.IsBetaTester ? " 🧪" : "") + (u.HasContacted ? "" : " ⚠️ не писал боту"));
        }
        if (admins.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<b>Администраторы:</b>");
            foreach (TelegramUser u in admins.Take(12))
                sb.AppendLine($"• ⭐ {Html(u.DisplayNameWithUsername)}" + (u.IsBetaTester ? " 🧪" : ""));
        }
        if (blocked.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"<b>Заблокированы:</b> {blocked.Count}");
        }
        sb.AppendLine();
        sb.Append("Нажмите на пользователя, чтобы открыть карточку: одобрить, назначить администратором, добавить в beta-тест или удалить.");
        string text = string.IsNullOrWhiteSpace(prefix) ? sb.ToString().TrimEnd() : prefix + "\n\n" + sb.ToString().TrimEnd();

        var rows = new List<object[]>();
        foreach (TelegramUser u in pending.Take(5))
            rows.Add([Button(ShortUserLabel(u, "⏳ "), $"users:u:{u.Id}")]);
        foreach (TelegramUser u in approved.Take(8))
            rows.Add([Button(ShortUserLabel(u, "👤 "), $"users:u:{u.Id}")]);
        foreach (TelegramUser u in admins.Take(8))
            rows.Add([Button(ShortUserLabel(u, "⭐ "), $"users:u:{u.Id}")]);
        foreach (TelegramUser u in blocked.Take(5))
            rows.Add([Button(ShortUserLabel(u, "🚫 "), $"users:u:{u.Id}")]);
        rows.Add([Button("➕ Добавить по ID / @username", "users:add"), Button("🔄 Обновить", "users")]);
        rows.Add([Button("◀️ В меню", "menu")]);
        await EditOrSendAsync(token, chatId, messageId, text, rows.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task ShowUserCardAsync(string token, long chatId, int messageId, long id, string? prefix, CancellationToken ct)
    {
        if (_users == null)
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Управление пользователями недоступно.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        TelegramUser? user = _users.GetUser(id);
        if (user == null)
        {
            await ShowUsersAsync(token, chatId, messageId, prefix ?? "⚠️ Пользователь не найден — возможно, он уже удалён.", ct).ConfigureAwait(false);
            return;
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            sb.AppendLine(prefix);
            sb.AppendLine();
        }
        sb.AppendLine("👤 <b>Карточка пользователя</b>");
        sb.AppendLine();
        sb.AppendLine($"🏷 <b>Имя:</b> {Html(user.DisplayName)}");
        sb.AppendLine($"🔗 <b>Username:</b> {(string.IsNullOrWhiteSpace(user.Username) ? "не указан" : "<code>@" + Html(user.Username) + "</code>")}");
        sb.AppendLine($"🆔 <b>ID:</b> <code>{user.Id}</code>");
        sb.AppendLine($"📌 <b>Статус:</b> {Html(user.StatusText)}");
        sb.AppendLine($"🧪 <b>Beta-тест:</b> {(user.IsBetaTester ? "✅ участвует" : "❌ нет")}");
        sb.AppendLine($"📨 <b>Писал боту:</b> {(user.HasContacted ? "да" : "нет — должен нажать /start")}");
        string text = sb.ToString().TrimEnd();

        var rows = new List<object[]>();
        switch (user.Status)
        {
            case TelegramUserStatus.Pending:
                rows.Add([Button("✅ Одобрить", $"users:ok:{id}"), Button("❌ Отклонить", $"users:no:{id}")]);
                rows.Add([Button("🚫 Заблокировать", $"users:blk:{id}")]);
                break;
            case TelegramUserStatus.Approved:
                rows.Add([Button("⭐ Сделать админом", $"users:adm:{id}")]);
                rows.Add([Button(user.IsBetaTester ? "🚪 Убрать из beta-теста" : "🧪 Добавить в beta-тест", $"users:{(user.IsBetaTester ? "beta_off" : "beta_on")}:{id}")]);
                rows.Add([Button("🗑 Удалить", $"users:del:{id}"), Button("🚫 Заблокировать", $"users:blk:{id}")]);
                break;
            case TelegramUserStatus.Admin:
                rows.Add([Button("👤 Снять админа", $"users:dem:{id}")]);
                rows.Add([Button(user.IsBetaTester ? "🚪 Убрать из beta-теста" : "🧪 Добавить в beta-тест", $"users:{(user.IsBetaTester ? "beta_off" : "beta_on")}:{id}")]);
                rows.Add([Button("🗑 Удалить", $"users:del:{id}"), Button("🚫 Заблокировать", $"users:blk:{id}")]);
                break;
            case TelegramUserStatus.Blocked:
                rows.Add([Button("♻️ Разблокировать", $"users:unblk:{id}"), Button("🗑 Удалить", $"users:del:{id}")]);
                break;
        }
        rows.Add([Button("👥 К пользователям", "users"), Button("◀️ В меню", "menu")]);
        await EditOrSendAsync(token, chatId, messageId, text, rows.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task HandleUsersCallbackAsync(string token, long chatId, int messageId, string[] parts, CancellationToken ct)
    {
        if (_users == null)
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Управление пользователями недоступно.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        string action = parts.Length > 1 ? parts[1] : "";
        if (action == "add")
        {
            _pendingInputs[chatId] = new PendingInput { Kind = "adduser" };
            await EditOrSendAsync(token, chatId, messageId,
                "➕ <b>Добавить пользователя</b>\n\nОтправьте ID или @username пользователя следующим сообщением. Если пользователь ещё не писал боту, он сможет получать сообщения только после команды /start.",
                new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
            return;
        }
        if (action == "u" && parts.Length >= 3 && long.TryParse(parts[2], out long viewId))
        {
            await ShowUserCardAsync(token, chatId, messageId, viewId, null, ct).ConfigureAwait(false);
            return;
        }
        if (parts.Length < 3 || !long.TryParse(parts[2], out long id))
        {
            await ShowUsersAsync(token, chatId, messageId, null, ct).ConfigureAwait(false);
            return;
        }
        TelegramUser? user = _users.GetUser(id);
        string name = user?.DisplayName ?? ("ID " + id);
        string prefix;
        bool returnToList = false;
        switch (action)
        {
            case "ok":
                _users.Approve(id);
                bool sent = user?.HasContacted == true && await SendTextToUserAsync(id, BuildWelcomeText(_settingsService.Settings.Server.ServerDisplayName, false), ct).ConfigureAwait(false);
                prefix = $"✅ Пользователь <b>{Html(name)}</b> одобрен." + (sent ? " Приветственное сообщение отправлено." : (user?.HasContacted == true ? " Сообщение не доставлено." : " ⚠️ Пользователь ещё не писал боту — должен нажать /start."));
                break;
            case "no":
                _users.Reject(id);
                if (user?.HasContacted == true)
                    await SendTextToUserAsync(id, "❌ Ваша заявка на доступ к серверу отклонена.", ct).ConfigureAwait(false);
                prefix = $"❌ Заявка пользователя <b>{Html(name)}</b> отклонена.";
                returnToList = true;
                break;
            case "del":
                _users.Remove(id);
                if (user?.HasContacted == true)
                    await SendTextToUserAsync(id, "❌ Вас удалили из списка пользователей сервера.", ct).ConfigureAwait(false);
                prefix = $"🗑 Пользователь <b>{Html(name)}</b> удалён из списка (не заблокирован).";
                returnToList = true;
                break;
            case "blk":
                _users.Block(id);
                if (user?.HasContacted == true)
                    await SendTextToUserAsync(id, "🚫 Вы заблокированы. Свяжитесь с администрацией для разблокировки.", ct).ConfigureAwait(false);
                prefix = $"🚫 Пользователь <b>{Html(name)}</b> заблокирован.";
                break;
            case "unblk":
                _users.Unblock(id);
                if (user?.HasContacted == true)
                    await SendTextToUserAsync(id, "♻️ Вы разблокированы. Доступ появится после одобрения администрации.", ct).ConfigureAwait(false);
                prefix = $"♻️ Пользователь <b>{Html(name)}</b> разблокирован и перемещён в ожидающие одобрения.";
                break;
            case "adm":
                _users.Promote(id);
                if (user?.HasContacted == true)
                    await SendTextToUserAsync(id, "⭐ Вам выданы права администратора сервера.", ct).ConfigureAwait(false);
                prefix = $"⭐ Пользователь <b>{Html(name)}</b> назначен администратором.";
                break;
            case "dem":
                _users.Demote(id);
                if (user?.HasContacted == true)
                    await SendTextToUserAsync(id, "Права администратора сняты.", ct).ConfigureAwait(false);
                prefix = $"👤 Пользователь <b>{Html(name)}</b> больше не администратор.";
                break;
            case "beta_on":
                bool betaOn = _users.SetBeta(id, true);
                if (betaOn && user?.HasContacted == true)
                    await SendTextToUserAsync(id, "🧪 Вы добавлены в beta-тест. Теперь вам будут приходить уведомления о техническом обслуживании сервера.", ct).ConfigureAwait(false);
                prefix = betaOn
                    ? $"🧪 Пользователь <b>{Html(name)}</b> добавлен в beta-тест."
                    : $"⚠️ Не удалось добавить <b>{Html(name)}</b> в beta-тест: участвовать могут только одобренные пользователи и администраторы.";
                break;
            case "beta_off":
                bool betaOff = _users.SetBeta(id, false);
                if (betaOff && user?.HasContacted == true)
                    await SendTextToUserAsync(id, "👋 Вы больше не участвуете в beta-тесте.", ct).ConfigureAwait(false);
                prefix = betaOff
                    ? $"🚪 Пользователь <b>{Html(name)}</b> убран из beta-теста."
                    : $"ℹ️ Пользователь <b>{Html(name)}</b> не участвует в beta-тесте.";
                break;
            default:
                prefix = "";
                break;
        }
        if (returnToList) await ShowUsersAsync(token, chatId, messageId, prefix, ct).ConfigureAwait(false);
        else await ShowUserCardAsync(token, chatId, messageId, id, prefix, ct).ConfigureAwait(false);
    }

    private async Task HandleMapCallbackAsync(string token, long chatId, int messageId, string[] parts, CancellationToken ct)
    {
        string action = parts.Length > 1 ? parts[1] : "";
        if (action is "on" or "off")
        {
            if (_server.Status != ServerStatus.Running)
            {
                await EditOrSendAsync(token, chatId, messageId, "⚪ Сервер не запущен — управлять картой BlueMap нельзя.", BackKeyboard(), ct).ConfigureAwait(false);
                return;
            }
            try { await _server.SendCommandAsync(action == "on" ? "bluemap start" : "bluemap stop").ConfigureAwait(false); } catch { /* ignore */ }
        }
        var sb = new StringBuilder();
        sb.AppendLine("🗺 <b>Карта мира (BlueMap)</b>");
        sb.AppendLine();
        BlueMapStatus? status = _blueMap?.Detect();
        if (status == null || !status.Installed)
        {
            sb.AppendLine("BlueMap не установлен. Установите его во вкладке «Карта» в приложении CraftHost.");
        }
        else
        {
            sb.AppendLine($"✅ BlueMap {Html(status.Version ?? "")} · порт <code>{status.Port}</code>");
            sb.AppendLine($"🖥 Локально: <code>{Html(status.LocalUrl)}</code>");
            if (!string.IsNullOrWhiteSpace(status.RemoteUrl)) sb.AppendLine($"🌐 Для друзей: <code>{Html(status.RemoteUrl)}</code>");
            else sb.AppendLine("🌐 Внешний адрес не найден (Radmin VPN/Hamachi не активны).");
            sb.AppendLine();
            sb.AppendLine("Кнопки ниже включают/выключают рендер BlueMap (команды /bluemap start и /bluemap stop). Веб-версия карты открывается по ссылке.");
        }
        string text = action switch
        {
            "on" => "🟢 Рендер карты включён.\n\n" + sb.ToString().TrimEnd(),
            "off" => "🔴 Рендер карты приостановлен.\n\n" + sb.ToString().TrimEnd(),
            _ => sb.ToString().TrimEnd()
        };
        var rows = new List<object[]>();
        if (status is { Installed: true })
        {
            rows.Add([Button("🟢 Включить карту", "map:on"), Button("🔴 Выключить карту", "map:off")]);
            string url = !string.IsNullOrWhiteSpace(status.RemoteUrl) ? status.RemoteUrl! : status.LocalUrl;
            rows.Add([new { text = "🌐 Открыть веб-версию карты", url }]);
        }
        rows.Add([Button("🔄 Обновить", "map"), Button("◀️ В меню", "menu")]);
        await EditOrSendAsync(token, chatId, messageId, text, rows.ToArray(), ct).ConfigureAwait(false);
    }

    private object[][] SettingsKeyboard() =>
    [
        [Button($"🛠 Техническое обслуживание: {OnOff(IsMaintenanceActive)}", "mnt")],
        [Button($"🔔 Запуск/остановка: {OnOff(_telegram.NotifyStartStop)}", "cfg:startstop")],
        [Button($"👋 Вход/выход игроков: {OnOff(_telegram.NotifyPlayers)}", "cfg:players")],
        [Button($"💥 Аварийное завершение: {OnOff(_telegram.NotifyCrash)}", "cfg:crash")],
        [Button($"💾 Резервные копии: {OnOff(_telegram.NotifyBackups)}", "cfg:backups")],
        [Button($"🔥 Высокая нагрузка: {OnOff(_telegram.NotifyResourceAlerts)}", "cfg:alerts")],
        [Button($"⏳ Скорое выключение сервера: {OnOff(_telegram.NotifyAutoShutdown)}", "cfg:autoshutdown")],
        [Button("🔄 Обновить", "settings"), Button("◀️ В меню", "menu")]
    ];

    private static TimeSpan? ParseMaintenanceKey(string key) => key switch
    {
        "1m" => TimeSpan.FromMinutes(1),
        "5m" => TimeSpan.FromMinutes(5),
        "30m" => TimeSpan.FromMinutes(30),
        "1h" => TimeSpan.FromHours(1),
        "6h" => TimeSpan.FromHours(6),
        "1d" => TimeSpan.FromDays(1),
        _ => null
    };

    private async Task HandleMaintenanceCommandAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string arg = (arguments ?? "").Trim().ToLowerInvariant();
        if (arg.Length == 0)
        {
            await ShowMaintenanceScreenAsync(token, chatId, 0, null, ct).ConfigureAwait(false);
            return;
        }
        if (arg is "off" or "stop" or "выкл" or "стоп" or "завершить")
        {
            (bool wasActive, int delivered, int total) = await StopMaintenanceAsync(ct).ConfigureAwait(false);
            string prefix = wasActive
                ? $"✅ Техническое обслуживание завершено.\n📨 Уведомление получили: <b>{delivered}</b> из {total} пользователей."
                : "ℹ️ Техническое обслуживание уже было выключено.";
            await ShowMaintenanceScreenAsync(token, chatId, 0, prefix, ct).ConfigureAwait(false);
            return;
        }
        TimeSpan? duration;
        if (int.TryParse(arg, out int minutes) && minutes > 0) duration = TimeSpan.FromMinutes(minutes);
        else if (BanService.TryParseDuration(arg, out TimeSpan? parsed) && parsed != null) duration = parsed;
        else duration = null;
        if (duration == null)
        {
            await SendMessageAsync(token, chatId,
                "Использование: <code>/maintenance</code> — открыть экран обслуживания; <code>/maintenance 1h</code> — включить на час; <code>/maintenance off</code> — завершить.\nСрок: <code>30m</code>, <code>2h</code>, <code>1d</code> или число минут.",
                BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        if (duration < TimeSpan.FromMinutes(1)) duration = TimeSpan.FromMinutes(1);
        if (duration > TimeSpan.FromDays(30)) duration = TimeSpan.FromDays(30);
        (DateTimeOffset until, int deliveredCount, int totalCount) = await StartMaintenanceAsync(duration.Value, ct).ConfigureAwait(false);
        string startedPrefix = $"✅ Техническое обслуживание включено до <b>{until.LocalDateTime:dd.MM.yyyy HH:mm}</b>.\n" +
                               $"📨 Уведомление с временем и сообщением получили: <b>{deliveredCount}</b> из {totalCount} пользователей.";
        await ShowMaintenanceScreenAsync(token, chatId, 0, startedPrefix, ct).ConfigureAwait(false);
    }

    private async Task HandleMaintenanceCallbackAsync(string token, long chatId, int messageId, string[] parts, CancellationToken ct)
    {
        string action = parts.Length > 1 ? parts[1] : "";
        if (action == "start" && parts.Length > 2)
        {
            TimeSpan? duration = ParseMaintenanceKey(parts[2]);
            if (duration == null)
            {
                await ShowMaintenanceScreenAsync(token, chatId, messageId, null, ct).ConfigureAwait(false);
                return;
            }
            (DateTimeOffset until, int delivered, int total) = await StartMaintenanceAsync(duration.Value, ct).ConfigureAwait(false);
            string prefix = $"✅ Техническое обслуживание включено до <b>{until.LocalDateTime:dd.MM.yyyy HH:mm}</b>.\n" +
                            $"📨 Уведомление с временем и сообщением получили: <b>{delivered}</b> из {total} пользователей.";
            await ShowMaintenanceScreenAsync(token, chatId, messageId, prefix, ct).ConfigureAwait(false);
            return;
        }
        if (action == "custom")
        {
            _pendingInputs[chatId] = new PendingInput { Kind = "mnt_time" };
            await EditOrSendAsync(token, chatId, messageId,
                "✏️ <b>Своё время обслуживания</b>\n\nОтправьте длительность следующим сообщением: <code>10m</code>, <code>2h</code>, <code>1d</code> или просто число минут (например, <code>45</code>). Максимум — 30 дней.",
                new object[][] { [Button("❌ Отмена", "mnt")] }, ct).ConfigureAwait(false);
            return;
        }
        if (action == "note")
        {
            _pendingInputs[chatId] = new PendingInput { Kind = "mnt_note" };
            string current = CleanMaintenanceMessage(MaintenanceMessage);
            await EditOrSendAsync(token, chatId, messageId,
                "✏️ <b>Сообщение к техническому обслуживанию</b>\n\n" +
                "Отправьте текст следующим сообщением (до 600 символов). Его увидят все пользователи в уведомлении о начале обслуживания и в статусе сервера.\n\n" +
                (current.Length > 0 ? $"Сейчас: <blockquote>{Html(current)}</blockquote>\n\n" : "") +
                "Чтобы очистить сообщение (будет использован текст по умолчанию), отправьте <code>-</code>.",
                new object[][] { [Button("❌ Отмена", "mnt")] }, ct).ConfigureAwait(false);
            return;
        }
        if (action == "stop")
        {
            _pendingInputs.TryRemove(chatId, out _);
            (bool wasActive, int delivered, int total) = await StopMaintenanceAsync(ct).ConfigureAwait(false);
            string prefix = wasActive
                ? $"✅ Техническое обслуживание завершено.\n📨 Уведомление получили: <b>{delivered}</b> из {total} пользователей."
                : "ℹ️ Техническое обслуживание уже было выключено.";
            await ShowMaintenanceScreenAsync(token, chatId, messageId, prefix, ct).ConfigureAwait(false);
            return;
        }
        if (action == "")
        {
            _pendingInputs.TryRemove(chatId, out _);
            await ShowMaintenanceScreenAsync(token, chatId, messageId, null, ct).ConfigureAwait(false);
            return;
        }
        await ShowMaintenanceScreenAsync(token, chatId, messageId, null, ct).ConfigureAwait(false);
    }

    private async Task ShowMaintenanceScreenAsync(string token, long chatId, int messageId, string? prefix, CancellationToken ct)
    {
        bool active = IsMaintenanceActive;
        DateTimeOffset? until = MaintenanceUntil;
        DateTimeOffset? startedAt;
        lock (_maintenanceSync) { startedAt = _settingsService.Settings.Telegram.MaintenanceStartedAt; }
        string note = CleanMaintenanceMessage(MaintenanceMessage);
        string shownNote = note.Length > 0 ? note : DefaultMaintenanceMessage;
        int adminCount = GetAdminIds().Count;
        int betaCount = _users?.GetBetaTesterIds().Count ?? 0;
        int allCount = GetAllNotificationAudienceIds().Count;

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            sb.AppendLine(prefix);
            sb.AppendLine();
        }
        sb.AppendLine("🛠 <b>Техническое обслуживание</b>");
        sb.AppendLine();
        sb.AppendLine($"📌 Статус: {(active ? "✅ включено" : "❌ выключено")}");
        if (active)
        {
            if (startedAt is DateTimeOffset st) sb.AppendLine($"🕒 Начало: {st.LocalDateTime:dd.MM.yyyy HH:mm}");
            if (until is DateTimeOffset u)
            {
                TimeSpan left = u - DateTimeOffset.Now;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                sb.AppendLine($"⏳ Осталось: {FormatMaintenanceDuration(left)} · окончание {u.LocalDateTime:dd.MM.yyyy HH:mm}");
            }
            else
            {
                sb.AppendLine("⏳ Окончание: вручную");
            }
        }
        sb.AppendLine();
        sb.AppendLine($"📝 <b>Сообщение:</b>{(note.Length > 0 ? "" : " <i>по умолчанию</i>")}");
        sb.AppendLine($"<blockquote>{Html(shownNote)}</blockquote>");
        sb.AppendLine();
        sb.AppendLine($"📣 Видят все пользователи ({allCount}).");
        sb.AppendLine($"🔔 Во время обслуживания уведомления получают администраторы ({adminCount}) и beta-тестеры ({betaCount}).");
        if (active) sb.Append("Завершить можно досрочно кнопкой ниже или /maintenance off.");
        else sb.Append("Выберите срок — уведомление с временем и сообщением получат все пользователи.");

        var rows = new List<object[]>();
        if (active)
        {
            rows.Add([Button("⏹ Завершить обслуживание", "mnt:stop")]);
            rows.Add([Button("✏️ Сообщение обслуживания", "mnt:note")]);
        }
        else
        {
            rows.Add([Button("⏱ 1 минута", "mnt:start:1m"), Button("⏱ 5 минут", "mnt:start:5m"), Button("⏱ 30 минут", "mnt:start:30m")]);
            rows.Add([Button("⏱ 1 час", "mnt:start:1h"), Button("⏱ 6 часов", "mnt:start:6h"), Button("⏱ 1 день", "mnt:start:1d")]);
            rows.Add([Button("✏️ Своё время", "mnt:custom"), Button("✏️ Сообщение обслуживания", "mnt:note")]);
        }
        rows.Add([Button("🔄 Обновить", "mnt"), Button("◀️ В меню", "menu")]);
        await EditOrSendAsync(token, chatId, messageId, sb.ToString().TrimEnd(), rows.ToArray(), ct).ConfigureAwait(false);
    }

    private static string OnOff(bool value) => value ? "✅ вкл" : "❌ выкл";

    private static string Bar(double percent)
    {
        int filled = (int)Math.Round(Math.Clamp(percent, 0, 100) / 10.0);
        return new string('▰', filled) + new string('▱', 10 - filled);
    }

    private static object[][] NavKeyboard() =>
    [
        [Button("◀️ В меню", "menu")]
    ];

    private static object[][] ConfirmKeyboardTo(string confirmData, string cancelData) =>
    [
        [Button("✅ Да, подтверждаю", confirmData), Button("❌ Отмена", cancelData)]
    ];

    private object[][] BuildBackupsKeyboard(IReadOnlyList<BackupInfo> backups)
    {
        var rows = new List<object[]>();
        int count = Math.Min(backups.Count, 5);
        for (int i = 0; i < count; i++)
        {
            rows.Add([Button($"↩️ Восстановить #{i + 1}", $"bk:r:{i}"), Button($"🗑 Удалить #{i + 1}", $"bk:d:{i}")]);
        }
        rows.Add([Button("➕ Создать копию", "bk:new"), Button("🔄 Обновить", "backups")]);
        rows.Add([Button("◀️ В меню", "menu")]);
        return rows.ToArray();
    }

    private string BuildBackupsText(IReadOnlyList<BackupInfo> backups)
    {
        ServerSettings s = _settingsService.Settings.Server;
        var sb = new StringBuilder();
        sb.AppendLine("💾 <b>Резервные копии</b>");
        sb.AppendLine();
        sb.AppendLine($"📁 Папка: <code>{Html(BackupService.GetBackupDirectory(s.ServerDirectory))}</code>");
        sb.AppendLine($"📦 Всего копий: <b>{backups.Count}</b> · хранить последних: {s.BackupRetentionCount}");
        sb.AppendLine();
        if (backups.Count == 0)
        {
            sb.AppendLine("Копий пока нет. Нажмите «➕ Создать копию».");
            return sb.ToString().TrimEnd();
        }

        int shown = Math.Min(backups.Count, 5);
        for (int i = 0; i < shown; i++)
        {
            BackupInfo b = backups[i];
            sb.AppendLine($"<b>#{i + 1}</b> · <code>{Html(b.FileName)}</code>");
            sb.AppendLine($"      {Html(b.CreatedText)} · {b.SizeText}");
        }
        if (backups.Count > shown) sb.AppendLine($"…и ещё {backups.Count - shown} более старых.");
        sb.AppendLine();
        sb.Append("Восстановление доступно только при остановленном сервере. Перед восстановлением автоматически создаётся страховочная копия.");
        return sb.ToString().TrimEnd();
    }

    private string BuildAddressesText(bool forAdmin = true, ServerProfile? profile = null)
    {
        ServerSettings s = profile?.Settings ?? _settingsService.Settings.Server;
        string lan = _addresses.GetLocalAddress();
        string? radmin = _addresses.GetRadminAddress();
        string? hamachi = _addresses.GetHamachiAddress();
        string publicIp = _addresses.GetCachedPublicIp();
        var sb = new StringBuilder();
        sb.AppendLine($"🌐 <b>Адреса для подключения</b> — {Html(profile?.Name ?? s.ServerDisplayName)}");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(radmin))
            sb.AppendLine($"🟣 <b>Radmin VPN:</b> <code>{Html(radmin)}:{s.Port}</code> — рекомендуется для друзей");
        if (!string.IsNullOrWhiteSpace(hamachi))
            sb.AppendLine($"🟡 <b>Hamachi:</b> <code>{Html(hamachi)}:{s.Port}</code>");
        if (forAdmin)
        {
            sb.AppendLine($"🏠 <b>Локальная сеть:</b> <code>{Html(lan)}:{s.Port}</code>");
            sb.AppendLine($"💻 <b>На этом ПК:</b> <code>127.0.0.1:{s.Port}</code>");
        }
        sb.AppendLine($"🌍 <b>Публичный IP:</b> <code>{Html(publicIp)}:{s.Port}</code>");
        sb.AppendLine();
        sb.Append("Публичный IP работает только при проброшенном на роутере порте. Если проброса нет — подключайтесь через Radmin VPN или Hamachi.");
        return sb.ToString().TrimEnd();
    }

    private string BuildInfoText(bool forAdmin = true, ServerProfile? profile = null)
    {
        ServerSettings s = profile?.Settings ?? _settingsService.Settings.Server;
        var sb = new StringBuilder();
        sb.AppendLine("ℹ️ <b>О сервере</b>");
        sb.AppendLine();
        sb.AppendLine($"🏷 <b>Название:</b> {Html(s.ServerDisplayName)}");
        sb.AppendLine($"🧩 <b>Ядро:</b> {Html(s.CoreType.ToDisplayName())} {Html(s.MinecraftVersion)}");
        sb.AppendLine($"🗺 <b>Мир:</b> <code>{Html(s.LevelName)}</code>");
        if (forAdmin)
            sb.AppendLine($"📁 <b>Папка:</b> <code>{Html(s.ServerDirectory)}</code>");
        sb.AppendLine($"🔌 <b>Порт:</b> <code>{s.Port}</code>");
        sb.AppendLine($"👥 <b>Слоты:</b> {s.MaxPlayers}");
        if (forAdmin)
        {
            sb.AppendLine($"💾 <b>ОЗУ:</b> {s.MinMemoryMb}–{s.MaxMemoryMb} МБ");
            sb.AppendLine($"🔐 <b>Online-mode:</b> {(s.OnlineMode ? "включён" : "выключен")}");
        }
        sb.AppendLine($"🎮 <b>Режим:</b> {Html(s.Gamemode)} · сложность {Html(s.Difficulty)}");
        sb.AppendLine($"👁 <b>Дистанции:</b> прорисовка {s.ViewDistance}, симуляция {s.SimulationDistance}");
        if (forAdmin)
        {
            sb.AppendLine($"♻️ <b>Автоперезапуск:</b> {(s.AutoRestart ? "включён" : "выключен")}");
            sb.AppendLine($"🗄 <b>Бэкапы:</b> {(s.BackupBeforeStart ? "перед запуском" : "перед запуском выкл.")}, {(s.BackupOnStop ? "после остановки" : "после остановки выкл.")}, хранить {s.BackupRetentionCount}");
            sb.AppendLine();
            sb.Append("Настройки сервера меняются в приложении CraftHost → «Настройки».");
        }
        else
        {
            sb.AppendLine();
            sb.Append("Приятной игры!");
        }
        return sb.ToString().TrimEnd();
    }

    private string BuildSettingsText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("⚙️ <b>Уведомления Telegram</b>");
        sb.AppendLine();
        sb.AppendLine($"🛠 Техническое обслуживание: {(IsMaintenanceActive ? "✅ включено" : "❌ выключено")}" +
                      (IsMaintenanceActive && MaintenanceUntil is DateTimeOffset mu ? $" (до {mu.LocalDateTime:dd.MM.yyyy HH:mm})" : ""));
        sb.AppendLine("   Время и сообщение обслуживания видят все пользователи; во время обслуживания уведомления получают администраторы и beta-тестеры.");
        sb.AppendLine($"🔔 Запуск и остановка сервера: {OnOff(_telegram.NotifyStartStop)}");
        sb.AppendLine($"👋 Вход и выход игроков: {OnOff(_telegram.NotifyPlayers)}");
        sb.AppendLine($"💥 Аварийное завершение: {OnOff(_telegram.NotifyCrash)}");
        sb.AppendLine($"💾 Резервные копии: {OnOff(_telegram.NotifyBackups)}");
        sb.AppendLine($"🔥 Высокая нагрузка: {OnOff(_telegram.NotifyResourceAlerts)}");
        sb.AppendLine($"⏳ Скорое выключение пустого сервера: {OnOff(_telegram.NotifyAutoShutdown)}");
        sb.AppendLine();
        sb.AppendLine($"Порог CPU: {_telegram.CpuAlertThreshold}% · порог RAM: {_telegram.RamAlertThreshold}% · пауза: {_telegram.AlertCooldownMinutes} мин");
        sb.AppendLine($"Администраторы: {_telegram.AdminIds.Count} · получатели уведомлений: {_telegram.NotificationChatIds.Count}");
        sb.AppendLine();
        sb.Append("Нажимайте на кнопки, чтобы включать и выключать уведомления — изменения сохраняются сразу. Пороги и списки ID меняются в приложении CraftHost.");
        return sb.ToString().TrimEnd();
    }

    private static string BuildConsoleText() =>
        "🎮 <b>Консоль сервера</b>\n\n" +
        "Нажимайте кнопки, чтобы отправить готовую команду. Для произвольных команд используйте:\n" +
        "• <code>/cmd &lt;команда&gt;</code> — например, <code>/cmd list</code>, <code>/cmd weather clear</code>\n" +
        "• <code>/say &lt;текст&gt;</code> — сообщение в игровой чат\n\n" +
        "Команда <code>stop</code> через консоль запрещена — останавливайте сервер кнопкой «⏹ Остановить», чтобы мир сохранился корректно.";

    private static string BuildHelpText(bool forAdmin)
    {
        if (!forAdmin)
        {
            return "❓ <b>Помощь</b>\n\n" +
                   "Вы можете смотреть информацию о сервере:\n" +
                   "/menu — главное меню\n" +
                   "/status — статус сервера и адрес\n" +
                   "/players — кто сейчас онлайн\n" +
                   "/addresses — адреса для подключения\n" +
                   "/world — активный мир\n" +
                   "/info — информация о сервере\n" +
                   "/id — узнать свой Telegram ID\n" +
                   "/help — эта справка\n\n" +
                   "Кнопки меню находятся под сообщением /start. Кнопка «🧪 Beta-тест» позволяет подписаться на служебные уведомления во время технического обслуживания сервера. Управление сервером доступно только администраторам.";
        }
        return "❓ <b>Помощь</b>\n\n" +
               "<b>Кнопки</b> в меню /start заменяют команды: статус, игроки, запуск и остановка с подтверждением, перезапуск, сообщение в игру, уведомление, настройки и помощь. Все экраны открываются в одном сообщении и не засоряют чат. Остальные разделы (ресурсы, логи, бэкапы, игроки, whitelist, планировщик, пользователи, карта, адреса) — в кнопке «📂 Ещё».\n\n" +
               "<b>Сервер:</b>\n" +
               "/status — статус сервера\n" +
               "/startserver — запустить\n" +
               "/stopserver — остановить\n" +
               "/restart — перезапустить\n" +
               "/backup — создать резервную копию\n" +
               "/backups — список копий\n" +
               "/logs [N] — последние N строк лога\n" +
               "/resources — ресурсы ПК\n" +
               "/console — подсказка по консоли\n" +
               "/cmd &lt;команда&gt; — команда в консоль\n" +
               "/save — сохранить мир (save-all)\n" +
               "/settings — уведомления и техническое обслуживание\n" +
               "/maintenance [срок|off] — техническое обслуживание (например, <code>/maintenance 1h</code>)\n\n" +
               "<b>Игроки:</b>\n" +
               "/players — игроки онлайн (с кнопками управления)\n" +
               "/kick &lt;ник&gt; [причина] — кикнуть\n" +
               "/ban &lt;ник&gt; — бан кнопками: выбрать срок и причину (рекомендуется)\n" +
               "/ban &lt;ник&gt; &lt;срок&gt; [причина] — сразу на срок: <code>30m</code>, <code>2h</code>, <code>7d</code>, <code>1w</code>, <code>навсегда</code>; например <code>/ban Steve 7d гриферство</code>\n" +
               "/pardon &lt;ник&gt; — разбанить\n" +
               "/bans — список забаненных с кнопками «Разбанить»\n" +
               "/schedule — планировщик напоминаний: сообщение, время и куда отправить (в игру и/или в Telegram)\n" +
               "/op &lt;ник&gt;, /deop &lt;ник&gt; — права оператора\n" +
               "/gamemode &lt;режим&gt; &lt;ник&gt; — режим игры\n" +
               "/give &lt;ник&gt; &lt;предмет&gt; [кол-во] — выдать предмет\n" +
               "/tp &lt;ник&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt; — телепорт\n" +
               "/whitelist add|remove &lt;ник&gt;, list, on, off, reload\n" +
               "/msg &lt;ник&gt; &lt;текст&gt; — личное сообщение игроку\n\n" +
               "<b>Чат и уведомления:</b>\n" +
               "/say &lt;текст&gt; — сообщение в игровой чат от имени сервера (или кнопка «📣 Написать в игру»)\n" +
               "/notify &lt;текст&gt; — уведомление всем в Telegram (или кнопка «📢 Уведомление»)\n" +
               "/time day|noon|night|midnight|set &lt;тики&gt;|add &lt;тики&gt;\n" +
               "/weather clear|rain|thunder [секунды]\n" +
               "/addresses — адреса для подключения\n" +
               "/world — активный мир\n" +
               "/info — параметры сервера\n" +
               "/cancel — отменить ответ игроку, если вы уже нажали «Ответить»\n" +
               "/id — узнать свой Telegram ID\n" +
               "/help — эта справка\n\n" +
               "Под каждым сообщением игрока из <code>/admin send</code> есть кнопка «✍️ Ответить игроку»: нажмите её и просто напишите текст ответа следующим сообщением — команды вводить не нужно.";
    }

    private string BuildWorldText(bool forAdmin = true)
    {
        ServerSettings s = _settingsService.Settings.Server;
        string worldPath = Path.Combine(s.ServerDirectory, string.IsNullOrWhiteSpace(s.LevelName) ? "world" : s.LevelName);
        bool exists = File.Exists(Path.Combine(worldPath, "level.dat"));
        var sb = new StringBuilder();
        sb.AppendLine("🗺 <b>Активный мир</b>");
        sb.AppendLine();
        sb.AppendLine($"<b>level-name:</b> <code>{Html(s.LevelName)}</code>");
        if (forAdmin)
        {
            sb.AppendLine($"<b>Папка:</b> <code>{Html(worldPath)}</code>");
            sb.AppendLine(exists ? "✅ Файл <code>level.dat</code> найден — мир существует." : "⚠️ Папка мира с <code>level.dat</code> не найдена — при запуске сервер создаст новый мир.");
            sb.AppendLine();
            sb.Append("Сменить мир можно в CraftHost → «Настройки» → «Мир (level-name)» (после перезапуска сервера).");
        }
        return sb.ToString().TrimEnd();
    }
}
