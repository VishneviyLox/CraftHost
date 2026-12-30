using System.Text;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
    // ---------------------------------------------------------------------
    // Управление игроками (кнопки и команды)
    // ---------------------------------------------------------------------

    private enum PlayerCommand { Kick, Ban, Pardon, Op, Deop }

    private static bool IsValidPlayerName(string? name) => !string.IsNullOrWhiteSpace(name) && System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_]{1,16}$");

    private static bool IsValidItemId(string? id) => !string.IsNullOrWhiteSpace(id) && System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-z0-9_.-]+:[a-z0-9_./-]+$");

    private static string CleanUserText(string text, int max = 200)
    {
        string clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > max ? clean[..max] : clean;
    }

    // ---------------------------------------------------------------------
    // Ответ игроку из Telegram (кнопка под сообщением /admin send и карточка игрока)
    // ---------------------------------------------------------------------

    private static readonly HashSet<string> ReplyKeyboardButtons = new(StringComparer.Ordinal)
    {
        "📊 Статус", "👥 Игроки", "📣 Написать в игру", "📢 Уведомление", "⚙️ Настройки", "❓ Помощь",
        "🌐 Адреса", "ℹ️ О сервере", "🧪 Beta-тест",
        // Кнопки старых клавиатур — чтобы они продолжали работать после обновления.
        "🖥 Ресурсы", "▶️ Запустить", "⏹ Остановить", "🔄 Перезапустить",
        "💾 Бэкапы", "📜 Логи", "🎮 Консоль", "⚔️ Управление игроками"
    };

    private static bool IsReplyKeyboardButton(string text) => ReplyKeyboardButtons.Contains(text.Trim());

    private async Task HandleAdminReplyCallbackAsync(string token, long chatId, int messageId, string[] parts, CancellationToken ct)
    {
        string arg = parts.Length > 1 ? parts[1] : "";
        if (arg == "cancel")
        {
            _pendingReplies.TryRemove(chatId, out _);
            await EditOrSendAsync(token, chatId, messageId, "❌ Ответ игроку отменён.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        if (!long.TryParse(arg, out long id) || !_incomingAdminMessages.TryGetValue(id, out AdminIncomingMessage? incoming))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Это сообщение уже устарело. Попросите игрока написать ещё раз.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        await StartReplyToPlayerAsync(token, chatId, incoming.Player, incoming.Text, ct).ConfigureAwait(false);
    }

    /// <summary>Запоминает, какому игроку администратор сейчас отвечает, и присылает подсказку с кнопкой отмены.</summary>
    private async Task StartReplyToPlayerAsync(string token, long chatId, string player, string? originalText, CancellationToken ct)
    {
        if (!IsValidPlayerName(player))
        {
            await SendMessageAsync(token, chatId, "⚠️ Некорректное имя игрока.", null, ct).ConfigureAwait(false);
            return;
        }

        _pendingReplies[chatId] = new AdminPendingReply(player, Interlocked.Increment(ref _incomingMessageSeq));

        var sb = new StringBuilder();
        sb.AppendLine($"✍️ <b>Ответ игроку {Html(player)}</b>");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(originalText))
        {
            sb.AppendLine("Сообщение игрока:");
            sb.AppendLine($"<blockquote>{Html(originalText)}</blockquote>");
            sb.AppendLine();
        }
        sb.AppendLine("Напишите текст ответа следующим сообщением — он уйдёт этому игроку в игру от имени <b>[CraftHost]</b>.");
        sb.Append("Отменить ответ можно кнопкой ниже или командой /cancel.");

        object[][] keyboard =
        [
            [Button("❌ Отменить ответ", "ar:cancel")]
        ];
        await SendMessageAsync(token, chatId, sb.ToString(), keyboard, ct).ConfigureAwait(false);
    }

    private async Task SendReplyToPlayerAsync(string token, long chatId, AdminPendingReply pending, string text, CancellationToken ct)
    {
        string clean = CleanUserText(text, 250);
        if (clean.Length == 0)
        {
            await SendMessageAsync(token, chatId, "⚠️ Пустое сообщение не отправлено. Напишите текст ответа или /cancel.", null, ct).ConfigureAwait(false);
            return;
        }
        if (_server.Status is not (ServerStatus.Running or ServerStatus.Starting))
        {
            await SendMessageAsync(token, chatId,
                $"⚠️ Сервер не запущен — ответ игроку <b>{Html(pending.Player)}</b> не отправлен.",
                BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await _server.SendCommandAsync(ServerCommandHelper.BuildPrivateTellraw(pending.Player, clean)).ConfigureAwait(false);
            await SendMessageAsync(token, chatId,
                $"✅ Ответ отправлен игроку <b>{Html(pending.Player)}</b>:\n<blockquote>{Html(clean)}</blockquote>",
                null, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Не удалось отправить ответ: " + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private async Task HandlePlayersCallbackAsync(string token, long chatId, int messageId, string[] parts, CancellationToken ct)
    {
        if (parts.Length >= 3 && parts[1] == "m")
        {
            await StartReplyToPlayerAsync(token, chatId, parts[2], null, ct).ConfigureAwait(false);
            return;
        }
        if (parts.Length >= 4 && parts[1] == "a")
        {
            await ExecutePlayerActionAsync(token, chatId, messageId, parts[2], parts[3], ct).ConfigureAwait(false);
            return;
        }
        if (parts.Length >= 3 && parts[1] == "v")
        {
            await ShowPlayerCardAsync(token, chatId, messageId, parts[2], ct).ConfigureAwait(false);
            return;
        }
        if (parts.Length >= 3 && parts[1] == "gm")
        {
            await ShowGameModeMenuAsync(token, chatId, messageId, parts[2], ct).ConfigureAwait(false);
            return;
        }
        if (parts.Length >= 3 && parts[1] == "wl")
        {
            await ShowWhitelistPlayerMenuAsync(token, chatId, messageId, parts[2], ct).ConfigureAwait(false);
            return;
        }

        List<string> names = await GetOnlinePlayerNamesAsync(ct).ConfigureAwait(false);
        string text = await BuildPlayersTextAsync(ct).ConfigureAwait(false);
        if (_server.Status != ServerStatus.Running)
            text += "\n\n⚪ Управление игроками доступно, когда сервер запущен.";
        else if (names.Count == 0)
            text += "\n\nСейчас никого нет в сети. Нажмите «🔄 Обновить», когда игроки зайдут.";
        else
            text += "\n\nВыберите игрока, чтобы управлять им:";
        await EditOrSendAsync(token, chatId, messageId, text, BuildPlayersAdminKeyboard(names), ct).ConfigureAwait(false);
    }

    private async Task ShowPlayerCardAsync(string token, long chatId, int messageId, string name, CancellationToken ct)
    {
        if (!IsValidPlayerName(name))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Некорректное имя игрока.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        string text =
            $"👤 <b>{Html(name)}</b>\n\n" +
            "Выберите действие кнопкой ниже. Команды уходят в консоль сервера, вводить их вручную не нужно.";
        object[][] keyboard =
        [
            [Button("👢 Кикнуть", $"pl:a:kick:{name}"), Button("🚫 Забанить", $"pl:a:ban:{name}")],
            [Button("⭐ Выдать OP", $"pl:a:op:{name}"), Button("☆ Снять OP", $"pl:a:deop:{name}")],
            [Button("🎮 Режим игры", $"pl:gm:{name}"), Button("📋 Whitelist", $"pl:wl:{name}")],
            [Button("✍️ Написать игроку", $"pl:m:{name}")],
            [Button("👥 К игрокам", "pl"), Button("◀️ В меню", "menu")]
        ];
        await EditOrSendAsync(token, chatId, messageId, text, keyboard, ct).ConfigureAwait(false);
    }

    private async Task ShowGameModeMenuAsync(string token, long chatId, int messageId, string name, CancellationToken ct)
    {
        if (!IsValidPlayerName(name))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Некорректное имя игрока.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        string text = $"🎮 <b>Режим игры для {Html(name)}</b>\n\nВыберите режим:";
        object[][] keyboard =
        [
            [Button("🌿 Выживание", $"pl:a:gm0:{name}"), Button("🎨 Креатив", $"pl:a:gm1:{name}")],
            [Button("🧭 Приключение", $"pl:a:gm2:{name}"), Button("👻 Наблюдатель", $"pl:a:gm3:{name}")],
            [Button("◀️ К игроку", $"pl:v:{name}"), Button("◀️ В меню", "menu")]
        ];
        await EditOrSendAsync(token, chatId, messageId, text, keyboard, ct).ConfigureAwait(false);
    }

    private async Task ShowWhitelistPlayerMenuAsync(string token, long chatId, int messageId, string name, CancellationToken ct)
    {
        if (!IsValidPlayerName(name))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Некорректное имя игрока.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        string text = $"📋 <b>Whitelist для {Html(name)}</b>\n\nВыберите действие:";
        object[][] keyboard =
        [
            [Button("✅ Добавить в whitelist", $"pl:a:wladd:{name}"), Button("❌ Убрать из whitelist", $"pl:a:wlrem:{name}")],
            [Button("◀️ К игроку", $"pl:v:{name}"), Button("◀️ В меню", "menu")]
        ];
        await EditOrSendAsync(token, chatId, messageId, text, keyboard, ct).ConfigureAwait(false);
    }

    private async Task ExecutePlayerActionAsync(string token, long chatId, int messageId, string action, string name, CancellationToken ct)
    {
        if (!IsValidPlayerName(name))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Некорректное имя игрока.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        if (action == "ban")
        {
            await ShowBanDurationAsync(token, chatId, messageId, name, null, ct).ConfigureAwait(false);
            return;
        }

        string? command = action switch
        {
            "kick" => $"kick {name} Кикнут администратором",
            "pardon" => $"pardon {name}",
            "op" => $"op {name}",
            "deop" => $"deop {name}",
            "wladd" => $"whitelist add {name}",
            "wlrem" => $"whitelist remove {name}",
            "gm0" => $"gamemode survival {name}",
            "gm1" => $"gamemode creative {name}",
            "gm2" => $"gamemode adventure {name}",
            "gm3" => $"gamemode spectator {name}",
            _ => null
        };
        if (command == null)
        {
            await ShowPlayerCardAsync(token, chatId, messageId, name, ct).ConfigureAwait(false);
            return;
        }
        if (_server.Status != ServerStatus.Running)
        {
            await EditOrSendAsync(token, chatId, messageId, "⚪ <b>Сервер не запущен.</b>\n\nЗапустите сервер, чтобы управлять игроками.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await _server.SendCommandAsync(command).ConfigureAwait(false);
            string result = $"✅ <b>Готово</b>\n\nИгрок: <b>{Html(name)}</b>\nКоманда: <code>{Html(command)}</code>";
            object[][] keyboard =
            [
                [Button("◀️ К игроку", $"pl:v:{name}"), Button("👥 К игрокам", "pl")],
                [Button("◀️ В меню", "menu")]
            ];
            await EditOrSendAsync(token, chatId, messageId, result, keyboard, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await EditOrSendAsync(token, chatId, messageId, "❌ Не удалось выполнить команду: " + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private static readonly (string Key, string Label)[] BanDurations =
    [
        ("1h", "⏱ 1 час"),
        ("1d", "⏱ 1 день"),
        ("7d", "⏱ 7 дней"),
        ("30d", "⏱ 30 дней"),
        ("perm", "♾ Навсегда")
    ];

    private static TimeSpan? ParseBanDurationKey(string key) => key switch
    {
        "1h" => TimeSpan.FromHours(1),
        "1d" => TimeSpan.FromDays(1),
        "7d" => TimeSpan.FromDays(7),
        "30d" => TimeSpan.FromDays(30),
        _ => null
    };

    private static string FormatBanDuration(TimeSpan? duration) => duration switch
    {
        null => "навсегда",
        TimeSpan d when d.TotalDays >= 1 => $"{(int)d.TotalDays} дн.",
        TimeSpan d when d.TotalHours >= 1 => $"{(int)d.TotalHours} ч",
        _ => $"{Math.Max(1, (int)Math.Round(duration!.Value.TotalMinutes))} мин"
    };

    private async Task ShowBanDurationAsync(string token, long chatId, int messageId, string name, string? prefix, CancellationToken ct)
    {
        if (!IsValidPlayerName(name))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Некорректное имя игрока.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        _banDrafts.TryRemove(chatId, out _);
        _pendingInputs.TryRemove(chatId, out _);
        var rows = new List<object[]>();
        for (int i = 0; i < BanDurations.Length; i += 2)
        {
            if (i + 1 < BanDurations.Length)
                rows.Add([Button(BanDurations[i].Label, $"ban:d:{BanDurations[i].Key}:{name}"), Button(BanDurations[i + 1].Label, $"ban:d:{BanDurations[i + 1].Key}:{name}")]);
            else
                rows.Add([Button(BanDurations[i].Label, $"ban:d:{BanDurations[i].Key}:{name}")]);
        }
        rows.Add([Button("✏️ Свой срок", $"ban:d:custom:{name}"), Button("◀️ К игроку", $"pl:v:{name}")]);
        rows.Add([Button("◀️ В меню", "menu")]);
        string text = (string.IsNullOrWhiteSpace(prefix) ? "" : prefix + "\n\n") +
            $"🚫 <b>Забанить игрока {Html(name)}</b>\n\n" +
            "Шаг 1 из 2 — выберите срок блокировки. После этого бот попросит указать причину (или нажать «Без причины»).";
        await EditOrSendAsync(token, chatId, messageId, text, rows.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task HandleBanCallbackAsync(string token, long chatId, int messageId, string[] parts, CancellationToken ct)
    {
        string action = parts.Length > 1 ? parts[1] : "";
        if (action == "r" && parts.Length > 2 && parts[2] == "default")
        {
            _pendingInputs.TryRemove(chatId, out _);
            if (!_banDrafts.TryRemove(chatId, out BanDraft? draft))
            {
                await EditOrSendAsync(token, chatId, messageId, "⚠️ Заявка на бан устарела. Начните заново из карточки игрока.", BackKeyboard(), ct).ConfigureAwait(false);
                return;
            }
            await ExecuteBanAndShowAsync(token, chatId, messageId, draft.Player, "Заблокирован администратором", draft.Duration, ct).ConfigureAwait(false);
            return;
        }
        if (action == "d" && parts.Length > 3)
        {
            string key = parts[2];
            string name = parts[3];
            if (!IsValidPlayerName(name))
            {
                await EditOrSendAsync(token, chatId, messageId, "⚠️ Некорректное имя игрока.", BackKeyboard(), ct).ConfigureAwait(false);
                return;
            }
            if (key == "custom")
            {
                _pendingInputs[chatId] = new PendingInput { Kind = "ban_duration", Data = name };
                await EditOrSendAsync(token, chatId, messageId,
                    $"✏️ <b>Свой срок бана для {Html(name)}</b>\n\nОтправьте срок следующим сообщением: <code>30m</code>, <code>2h</code>, <code>7d</code>, <code>1w</code> или просто число минут (например, <code>45</code>).",
                    new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
                return;
            }
            TimeSpan? duration = ParseBanDurationKey(key);
            await ShowBanReasonPromptAsync(token, chatId, messageId, name, duration, null, ct).ConfigureAwait(false);
        }
    }

    private async Task ShowBanReasonPromptAsync(string token, long chatId, int messageId, string name, TimeSpan? duration, string? prefix, CancellationToken ct)
    {
        if (!IsValidPlayerName(name))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Некорректное имя игрока.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        _banDrafts[chatId] = new BanDraft { Player = name, Duration = duration };
        _pendingInputs[chatId] = new PendingInput { Kind = "ban_reason", Data = name };
        string text = (string.IsNullOrWhiteSpace(prefix) ? "" : prefix + "\n\n") +
            $"🚫 <b>Забанить игрока {Html(name)}</b>\n" +
            $"⏳ Срок: <b>{FormatBanDuration(duration)}</b>\n\n" +
            "Шаг 2 из 2 — отправьте причину бана следующим сообщением или нажмите «Без причины».";
        object[][] keyboard =
        [
            [Button("✅ Без причины", "ban:r:default")],
            [Button("❌ Отмена", "input:cancel")]
        ];
        await EditOrSendAsync(token, chatId, messageId, text, keyboard, ct).ConfigureAwait(false);
    }

    private async Task ExecuteBanAndShowAsync(string token, long chatId, int messageId, string name, string reason, TimeSpan? duration, CancellationToken ct)
    {
        reason = CleanUserText(reason, 120);
        if (reason.Length == 0) reason = "Заблокирован администратором";
        BanResult ban = _bans != null
            ? await _bans.BanAsync(name, reason, duration).ConfigureAwait(false)
            : new BanResult(false, "Сервис банов недоступен.");
        string text = ban.Success
            ? $"✅ <b>Игрок {Html(name)} забанен</b>\n\n⏳ Срок: {FormatBanDuration(duration)}\n📝 Причина: {Html(reason)}\n\n{Html(ban.Message)}"
            : "❌ " + Html(ban.Message);
        object[][] keyboard =
        [
            [Button("🚫 Забаненные", "bans"), Button("◀️ К игроку", $"pl:v:{name}")],
            [Button("◀️ В меню", "menu")]
        ];
        await EditOrSendAsync(token, chatId, messageId, text, ban.Success ? keyboard : BackKeyboard(), ct).ConfigureAwait(false);
    }

    private async Task HandlePlayerCommandAsync(string token, long chatId, string arguments, PlayerCommand cmd, CancellationToken ct)
    {
        string usage = cmd switch
        {
            PlayerCommand.Kick => "Использование: <code>/kick &lt;ник&gt; [причина]</code>",
            PlayerCommand.Ban => "Использование: <code>/ban &lt;ник&gt; [причина]</code> — навсегда, или <code>/ban &lt;ник&gt; &lt;срок&gt; [причина]</code> — на время.\nСрок: <code>30m</code>, <code>2h</code>, <code>7d</code>, <code>1w</code>, <code>навсегда</code>.\nПроще всего: отправьте <code>/ban &lt;ник&gt;</code> без аргументов — бот сам предложит выбрать срок и причину кнопками.",
            PlayerCommand.Pardon => "Использование: <code>/pardon &lt;ник&gt;</code>",
            PlayerCommand.Op => "Использование: <code>/op &lt;ник&gt;</code>",
            _ => "Использование: <code>/deop &lt;ник&gt;</code>"
        };
        string[] tokens = arguments.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0 || !IsValidPlayerName(tokens[0]))
        {
            await SendMessageAsync(token, chatId, usage, null, ct).ConfigureAwait(false);
            return;
        }
        string name = tokens[0];

        if (cmd == PlayerCommand.Pardon)
        {
            BanResult pardon = _bans != null ? await _bans.PardonAsync(name).ConfigureAwait(false) : new BanResult(false, "Сервис банов недоступен.");
            string text = pardon.Success
                ? $"✅ {Html(pardon.Message)}"
                : "❌ " + Html(pardon.Message);
            if (pardon.Success && _bans != null) text += $"\n\nКоманда: <code>pardon {Html(name)}</code> · список: /bans";
            await SendMessageAsync(token, chatId, text, pardon.Success ? new object[][] { [Button("🚫 Забаненные", "bans"), Button("◀️ В меню", "menu")] } : null, ct).ConfigureAwait(false);
            return;
        }

        if (cmd == PlayerCommand.Ban)
        {
            string rest = tokens.Length > 1 ? tokens[1].Trim() : "";
            if (rest.Length == 0)
            {
                // Короткая команда /ban <ник>: дальше всё кнопками — срок и причина.
                await ShowBanDurationAsync(token, chatId, 0, name, null, ct).ConfigureAwait(false);
                return;
            }
            TimeSpan? duration = null;
            string reason;
            string[] parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length > 0 && BanService.TryParseDuration(parts[0], out TimeSpan? parsed))
            {
                duration = parsed;
                reason = parts.Length > 1 ? parts[1] : "";
            }
            else
            {
                reason = rest;
            }
            await ExecuteBanAndShowAsync(token, chatId, 0, name, reason, duration, ct).ConfigureAwait(false);
            return;
        }

        string kickReason = tokens.Length > 1 ? CleanUserText(tokens[1], 120) : "";
        string command = cmd switch
        {
            PlayerCommand.Kick => kickReason.Length > 0 ? $"kick {name} {kickReason}" : $"kick {name}",
            PlayerCommand.Op => $"op {name}",
            _ => $"deop {name}"
        };
        await RunAdminServerCommandAsync(token, chatId, command, null, ct).ConfigureAwait(false);
    }

    private async Task ShowBansAsync(string token, long chatId, int messageId, string? prefix, CancellationToken ct)
    {
        IReadOnlyList<BanRecord> bans = _bans?.GetBans() ?? Array.Empty<BanRecord>();
        var sb = new StringBuilder();
        sb.AppendLine("🚫 <b>Забаненные игроки</b>");
        sb.AppendLine();
        if (bans.Count == 0)
        {
            sb.AppendLine("Список пуст — никто не забанен.");
        }
        else
        {
            foreach (BanRecord ban in bans.Take(20))
            {
                string remaining = ban.IsPermanent ? "" : $" · {ban.RemainingText}";
                sb.AppendLine($"• <b>{Html(ban.Name)}</b> — {Html(ban.Reason)}");
                sb.AppendLine($"   ⏳ {Html(ban.ExpiresText)}{Html(remaining)}");
            }
            if (bans.Count > 20) sb.AppendLine($"…и ещё {bans.Count - 20}.");
            sb.AppendLine();
            sb.Append("Нажмите «Разбанить», чтобы снять блокировку. Временные баны снимаются автоматически по истечении срока.");
        }
        string text = string.IsNullOrWhiteSpace(prefix) ? sb.ToString().TrimEnd() : prefix + "\n\n" + sb.ToString().TrimEnd();

        var rows = new List<object[]>();
        foreach (BanRecord ban in bans.Take(20).Where(b => IsValidPlayerName(b.Name)))
            rows.Add([Button($"✅ Разбанить {ban.Name}", $"unban:{ban.Name}")]);
        rows.Add([Button("🔄 Обновить", "bans"), Button("◀️ В меню", "menu")]);
        await EditOrSendAsync(token, chatId, messageId, text, rows.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task UnbanFromUiAsync(string token, long chatId, int messageId, string name, CancellationToken ct)
    {
        if (!IsValidPlayerName(name))
        {
            await ShowBansAsync(token, chatId, messageId, "⚠️ Некорректное имя игрока.", ct).ConfigureAwait(false);
            return;
        }
        BanResult result = _bans != null ? await _bans.PardonAsync(name).ConfigureAwait(false) : new BanResult(false, "Сервис банов недоступен.");
        string prefix = result.Success ? $"✅ Игрок <b>{Html(name)}</b> разбанен." : "❌ " + Html(result.Message);
        await ShowBansAsync(token, chatId, messageId, prefix, ct).ConfigureAwait(false);
    }

    private async Task HandleWhitelistAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string[] tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            await SendMessageAsync(token, chatId,
                "Использование:\n<code>/whitelist add &lt;ник&gt;</code>\n<code>/whitelist remove &lt;ник&gt;</code>\n<code>/whitelist list</code>\n<code>/whitelist on</code> / <code>/whitelist off</code> / <code>/whitelist reload</code>",
                null, ct).ConfigureAwait(false);
            return;
        }
        string sub = tokens[0].ToLowerInvariant();
        string command;
        if (sub is "add" or "remove")
        {
            if (tokens.Length < 2 || !IsValidPlayerName(tokens[1]))
            {
                await SendMessageAsync(token, chatId, $"Использование: <code>/whitelist {sub} &lt;ник&gt;</code>", null, ct).ConfigureAwait(false);
                return;
            }
            command = $"whitelist {sub} {tokens[1]}";
        }
        else if (sub is "list" or "on" or "off" or "reload")
        {
            command = $"whitelist {sub}";
        }
        else
        {
            await SendMessageAsync(token, chatId, "Неизвестное действие. Доступно: add, remove, list, on, off, reload.", null, ct).ConfigureAwait(false);
            return;
        }
        await RunAdminServerCommandAsync(token, chatId, command, null, ct).ConfigureAwait(false);
    }

    private async Task HandleGameModeAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string[] tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2 || !IsValidPlayerName(tokens[1]))
        {
            await SendMessageAsync(token, chatId,
                "Использование: <code>/gamemode &lt;survival|creative|adventure|spectator&gt; &lt;ник&gt;</code>",
                null, ct).ConfigureAwait(false);
            return;
        }
        string? mode = tokens[0].ToLowerInvariant() switch
        {
            "survival" or "0" or "s" => "survival",
            "creative" or "1" or "c" => "creative",
            "adventure" or "2" or "a" => "adventure",
            "spectator" or "3" or "sp" => "spectator",
            _ => null
        };
        if (mode == null)
        {
            await SendMessageAsync(token, chatId, "Неизвестный режим. Доступно: survival, creative, adventure, spectator.", null, ct).ConfigureAwait(false);
            return;
        }
        await RunAdminServerCommandAsync(token, chatId, $"gamemode {mode} {tokens[1]}", null, ct).ConfigureAwait(false);
    }

    private async Task HandleGiveAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string[] tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2 || !IsValidPlayerName(tokens[0]) || !IsValidItemId(tokens[1].ToLowerInvariant()))
        {
            await SendMessageAsync(token, chatId,
                "Использование: <code>/give &lt;ник&gt; &lt;предмет&gt; [количество]</code>\nНапример: <code>/give Steve minecraft:diamond 16</code>",
                null, ct).ConfigureAwait(false);
            return;
        }
        int count = 1;
        if (tokens.Length >= 3 && (!int.TryParse(tokens[2], out count) || count is < 1 or > 6400))
        {
            await SendMessageAsync(token, chatId, "Количество должно быть числом от 1 до 6400.", null, ct).ConfigureAwait(false);
            return;
        }
        string command = count > 1 ? $"give {tokens[0]} {tokens[1].ToLowerInvariant()} {count}" : $"give {tokens[0]} {tokens[1].ToLowerInvariant()}";
        await RunAdminServerCommandAsync(token, chatId, command, null, ct).ConfigureAwait(false);
    }

    private async Task HandleTimeAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string[] tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? command = null;
        if (tokens.Length == 1 && tokens[0].ToLowerInvariant() is "day" or "noon" or "night" or "midnight")
            command = "time set " + tokens[0].ToLowerInvariant();
        else if (tokens.Length == 2 && tokens[0].ToLowerInvariant() is "set" or "add" && int.TryParse(tokens[1], out int value) && value >= 0)
            command = $"time {tokens[0].ToLowerInvariant()} {value}";
        if (command == null)
        {
            await SendMessageAsync(token, chatId,
                "Использование:\n<code>/time day</code> · <code>/time noon</code> · <code>/time night</code> · <code>/time midnight</code>\n<code>/time set &lt;тики&gt;</code> · <code>/time add &lt;тики&gt;</code>",
                null, ct).ConfigureAwait(false);
            return;
        }
        await RunAdminServerCommandAsync(token, chatId, command, null, ct).ConfigureAwait(false);
    }

    private async Task HandleWeatherAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string[] tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? weather = tokens.Length > 0 ? tokens[0].ToLowerInvariant() switch
        {
            "clear" or "sun" or "sunny" => "clear",
            "rain" or "rainy" => "rain",
            "thunder" or "storm" => "thunder",
            _ => null
        } : null;
        if (weather == null)
        {
            await SendMessageAsync(token, chatId, "Использование: <code>/weather clear|rain|thunder [длительность в секундах]</code>", null, ct).ConfigureAwait(false);
            return;
        }
        string command = $"weather {weather}";
        if (tokens.Length > 1)
        {
            if (!int.TryParse(tokens[1], out int duration) || duration is < 1 or > 1000000)
            {
                await SendMessageAsync(token, chatId, "Длительность должна быть числом от 1 до 1000000 секунд.", null, ct).ConfigureAwait(false);
                return;
            }
            command += " " + duration;
        }
        await RunAdminServerCommandAsync(token, chatId, command, null, ct).ConfigureAwait(false);
    }

    private async Task HandleTeleportAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string[] tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? command = null;
        if (tokens.Length == 4 && IsValidPlayerName(tokens[0]) &&
            int.TryParse(tokens[1], out int x) && int.TryParse(tokens[2], out int y) && int.TryParse(tokens[3], out int z))
            command = $"tp {tokens[0]} {x} {y} {z}";
        else if (tokens.Length == 2 && IsValidPlayerName(tokens[0]) && IsValidPlayerName(tokens[1]))
            command = $"tp {tokens[0]} {tokens[1]}";
        if (command == null)
        {
            await SendMessageAsync(token, chatId,
                "Использование:\n<code>/tp &lt;ник&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt;</code>\n<code>/tp &lt;ник&gt; &lt;ник цели&gt;</code>",
                null, ct).ConfigureAwait(false);
            return;
        }
        await RunAdminServerCommandAsync(token, chatId, command, null, ct).ConfigureAwait(false);
    }

    private async Task HandleMsgAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string[] tokens = arguments.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2 || !IsValidPlayerName(tokens[0]))
        {
            await SendMessageAsync(token, chatId, "Использование: <code>/msg &lt;ник&gt; &lt;текст&gt;</code>", null, ct).ConfigureAwait(false);
            return;
        }
        string text = CleanUserText(tokens[1], 250);
        if (text.Length == 0)
        {
            await SendMessageAsync(token, chatId, "Использование: <code>/msg &lt;ник&gt; &lt;текст&gt;</code>", null, ct).ConfigureAwait(false);
            return;
        }
        string command = ServerCommandHelper.BuildPrivateTellraw(tokens[0], text);
        await RunAdminServerCommandAsync(token, chatId, command, $"✅ Сообщение отправлено игроку <b>{Html(tokens[0])}</b>:\n{Html(text)}", ct).ConfigureAwait(false);
    }

    private async Task HandleNotifyAsync(string token, long chatId, string arguments, CancellationToken ct)
    {
        string text = CleanUserText(arguments, 1000);
        if (text.Length == 0)
        {
            await SendMessageAsync(token, chatId,
                "Использование: <code>/notify &lt;текст уведомления&gt;</code>\n\nСообщение получат все администраторы и получатели уведомлений.",
                null, ct).ConfigureAwait(false);
            return;
        }
        List<long> recipients = GetNotificationRecipientIds(includeAdmins: true, includeRegular: true);
        if (recipients.Count == 0)
        {
            await SendMessageAsync(token, chatId, "⚠️ Нет получателей: добавьте администраторов или пользователей в настройках CraftHost.", null, ct).ConfigureAwait(false);
            return;
        }
        string message = $"📢 <b>Уведомление</b>\n\n{Html(text)}";
        int sent = await SendToIdsAsync(_telegram.BotToken, recipients, message, null).ConfigureAwait(false);
        await SendMessageAsync(token, chatId, $"✅ Уведомление отправлено. Доставлено получателям: <b>{sent}</b> из {recipients.Count}.", null, ct).ConfigureAwait(false);
    }

    private async Task RunAdminServerCommandAsync(string token, long chatId, string command, string? successText, CancellationToken ct)
    {
        if (_server.Status is not (ServerStatus.Running or ServerStatus.Starting))
        {
            await SendMessageAsync(token, chatId, "⚪ Сервер не запущен — команду отправить нельзя.", null, ct).ConfigureAwait(false);
            return;
        }
        try
        {
            await _server.SendCommandAsync(command).ConfigureAwait(false);
            string text = successText ?? $"✅ Команда отправлена: <code>{Html(command)}</code>";
            await SendMessageAsync(token, chatId, text, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Не удалось выполнить команду: " + Html(ex.Message), null, ct).ConfigureAwait(false);
        }
    }
}
