using System.Text;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
    private static readonly IReadOnlyDictionary<string, string> QuickCommands = new Dictionary<string, string>
    {
        ["list"] = "list",
        ["save"] = "save-all",
        ["wl"] = "whitelist reload",
        ["wlreload"] = "whitelist reload",
        ["wllist"] = "whitelist list",
        ["wlon"] = "whitelist on",
        ["wloff"] = "whitelist off",
        ["weather"] = "weather clear",
        ["rain"] = "weather rain",
        ["thunder"] = "weather thunder",
        ["day"] = "time set day",
        ["noon"] = "time set noon",
        ["night"] = "time set night",
        ["seed"] = "seed",
        ["tps"] = "forge tps"
    };

    // ---------------------------------------------------------------------
    // Кнопочный интерфейс: роутер callback-кнопок
    // ---------------------------------------------------------------------

    private async Task HandleCallbackDataAsync(string token, long chatId, int messageId, string data, bool isAdmin, CancellationToken ct)
    {
        string[] parts = data.Split(':');
        string action = parts[0];

        switch (action)
        {
            case "u":
                await HandleUserCallbackAsync(token, chatId, messageId, parts.Length > 1 ? parts[1] : "menu", ct).ConfigureAwait(false);
                break;

            case "notify":
                await EditOrSendAsync(token, chatId, messageId,
                    "📢 <b>Уведомление всем в Telegram</b>\n\n" +
                    "Отправьте команду:\n<code>/notify текст уведомления</code>\n\n" +
                    "Сообщение получат все администраторы и получатели уведомлений. Например:\n<code>/notify Сегодня в 20:00 собираемся на ивент!</code>",
                    BackKeyboard(), ct).ConfigureAwait(false);
                break;

            case "pl":
                await HandlePlayersCallbackAsync(token, chatId, messageId, parts, ct).ConfigureAwait(false);
                break;

            case "ar":
                await HandleAdminReplyCallbackAsync(token, chatId, messageId, parts, ct).ConfigureAwait(false);
                break;

            case "bans":
                await ShowBansAsync(token, chatId, messageId, null, ct).ConfigureAwait(false);
                break;

            case "unban":
                await UnbanFromUiAsync(token, chatId, messageId, parts.Length > 1 ? parts[1] : "", ct).ConfigureAwait(false);
                break;

            case "sch":
                await HandleScheduleCallbackAsync(token, chatId, messageId, parts, ct).ConfigureAwait(false);
                break;

            case "users":
                await HandleUsersCallbackAsync(token, chatId, messageId, parts, ct).ConfigureAwait(false);
                break;

            case "map":
                await HandleMapCallbackAsync(token, chatId, messageId, parts, ct).ConfigureAwait(false);
                break;

            case "say":
                _pendingInputs[chatId] = new PendingInput { Kind = "say" };
                await EditOrSendAsync(token, chatId, messageId,
                    "📣 <b>Сообщение в игру</b>\n\nОтправьте текст сообщения следующим сообщением — он уйдёт в чат Minecraft от имени сервера цветным <b>[Server]</b> (цвета настраиваются в CraftHost → Настройки).",
                    new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
                break;

            case "input" when parts.Length > 1 && parts[1] == "cancel":
                _pendingInputs.TryRemove(chatId, out _);
                _scheduleDrafts.TryRemove(chatId, out _);
                await EditOrSendAsync(token, chatId, messageId, "❌ Действие отменено.", BackKeyboard(), ct).ConfigureAwait(false);
                break;

            case "wl":
                if (parts.Length > 1 && (parts[1] == "add" || parts[1] == "rem"))
                {
                    _pendingInputs[chatId] = new PendingInput { Kind = parts[1] == "add" ? "wladd" : "wlrem" };
                    await EditOrSendAsync(token, chatId, messageId,
                        parts[1] == "add"
                            ? "➕ <b>Добавить в whitelist</b>\n\nОтправьте ник игрока следующим сообщением."
                            : "➖ <b>Убрать из whitelist</b>\n\nОтправьте ник игрока следующим сообщением.",
                        new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
                }
                else
                {
                    await EditOrSendAsync(token, chatId, messageId,
                        "📋 <b>Whitelist</b>\n\nВыберите действие кнопкой — для добавления или удаления ника бот попросит ввести его следующим сообщением.",
                        WhitelistKeyboard(), ct).ConfigureAwait(false);
                }
                break;

            case "menu":
            case "main":
            case "cancel":
                await EditOrSendAsync(token, chatId, messageId, await BuildMainMenuTextAsync(ct).ConfigureAwait(false), MainMenuKeyboard(), ct).ConfigureAwait(false);
                break;

            case "status":
            case "server":
                await EditOrSendAsync(token, chatId, messageId, await BuildStatusTextAsync(ct).ConfigureAwait(false) + "\n\nВыберите действие:", ServerControlKeyboard(), ct).ConfigureAwait(false);
                break;

            case "resources":
            case "monitor":
                await EditOrSendAsync(token, chatId, messageId, BuildResourcesText(), MonitorKeyboard(), ct).ConfigureAwait(false);
                break;

            case "players":
                await EditOrSendAsync(token, chatId, messageId, await BuildPlayersTextAsync(ct).ConfigureAwait(false),
                    BuildPlayersAdminKeyboard(await GetOnlinePlayerNamesAsync(ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
                break;

            case "logs":
            {
                int count = parts.Length > 1 && int.TryParse(parts[1], out int n) ? Math.Clamp(n, 1, 40) : 15;
                await EditOrSendAsync(token, chatId, messageId, BuildLogsText(count), LogsKeyboard(count), ct).ConfigureAwait(false);
                break;
            }

            case "backups":
                await ShowBackupsAsync(token, chatId, messageId, null, ct).ConfigureAwait(false);
                break;

            case "backup":
            case "bk" when parts.Length > 1 && parts[1] == "new":
                await CreateBackupFromUiAsync(token, chatId, messageId, ct).ConfigureAwait(false);
                break;

            case "bk" when parts.Length >= 3 && parts[1] == "r":
                await ConfirmRestoreFromUiAsync(token, chatId, messageId, parts[2], ct).ConfigureAwait(false);
                break;

            case "bk" when parts.Length >= 3 && parts[1] == "ry":
                await RestoreFromUiAsync(token, chatId, messageId, parts[2], ct).ConfigureAwait(false);
                break;

            case "bk" when parts.Length >= 3 && parts[1] == "d":
                await ConfirmDeleteBackupAsync(token, chatId, messageId, parts[2], ct).ConfigureAwait(false);
                break;

            case "bk" when parts.Length >= 3 && parts[1] == "dy":
                await DeleteBackupFromUiAsync(token, chatId, messageId, parts[2], ct).ConfigureAwait(false);
                break;

            case "start":
                await EditOrSendAsync(token, chatId, messageId, "⏳ Запускаю сервер…", BackKeyboard(), ct).ConfigureAwait(false);
                await HandleStartAsync(token, chatId, ct).ConfigureAwait(false);
                break;

            case "stop":
                await EditOrSendAsync(token, chatId, messageId,
                    "⚠️ <b>Остановить сервер?</b>\n\nИгроки будут отключены, мир сохранится. Сервер можно снова запустить из меню.",
                    ConfirmKeyboardTo("stop_yes", "menu"), ct).ConfigureAwait(false);
                break;

            case "stop_yes":
                await EditOrSendAsync(token, chatId, messageId, "⏹ Останавливаю сервер…", BackKeyboard(), ct).ConfigureAwait(false);
                await HandleStopAsync(token, chatId, ct, quiet: true).ConfigureAwait(false);
                break;

            case "restart":
                await EditOrSendAsync(token, chatId, messageId,
                    "🔄 <b>Перезапустить сервер?</b>\n\nТекущая игровая сессия будет прервана.",
                    ConfirmKeyboardTo("restart_yes", "menu"), ct).ConfigureAwait(false);
                break;

            case "restart_yes":
                await EditOrSendAsync(token, chatId, messageId, "🔄 Перезапускаю сервер…", BackKeyboard(), ct).ConfigureAwait(false);
                await HandleRestartAsync(token, chatId, ct, quiet: true).ConfigureAwait(false);
                break;

            case "eula_accept":
                _settingsService.Settings.Server.EulaAccepted = true;
                _settingsService.Save(_settingsService.Settings);
                await EditOrSendAsync(token, chatId, messageId, "✅ Minecraft EULA принята. Запускаю сервер…", BackKeyboard(), ct).ConfigureAwait(false);
                await HandleStartAsync(token, chatId, ct).ConfigureAwait(false);
                break;

            case "console":
                await EditOrSendAsync(token, chatId, messageId, BuildConsoleText(), ConsoleKeyboard(), ct).ConfigureAwait(false);
                break;

            case "cmd":
                if (parts.Length > 1 && parts[1] == "custom")
                {
                    _pendingInputs[chatId] = new PendingInput { Kind = "cmd" };
                    await EditOrSendAsync(token, chatId, messageId,
                        "⌨️ <b>Произвольная команда</b>\n\nОтправьте команду следующим сообщением (без ведущего слэша или со слэшем — например, <code>list</code> или <code>weather clear</code>). Команда <code>stop</code> запрещена.",
                        new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
                }
                else
                {
                    await RunQuickCommandAsync(token, chatId, messageId, parts.Length > 1 ? parts[1] : "", ct).ConfigureAwait(false);
                }
                break;

            case "addresses":
                await EditOrSendAsync(token, chatId, messageId, BuildAddressesText(true), NavKeyboard(), ct).ConfigureAwait(false);
                break;

            case "info":
                await EditOrSendAsync(token, chatId, messageId, BuildInfoText(true), NavKeyboard(), ct).ConfigureAwait(false);
                break;

            case "settings":
                await EditOrSendAsync(token, chatId, messageId, BuildSettingsText(), SettingsKeyboard(), ct).ConfigureAwait(false);
                break;

            case "cfg":
                await ToggleNotificationAsync(parts.Length > 1 ? parts[1] : "").ConfigureAwait(false);
                await EditOrSendAsync(token, chatId, messageId, BuildSettingsText(), SettingsKeyboard(), ct).ConfigureAwait(false);
                break;

            case "help":
                await EditOrSendAsync(token, chatId, messageId, BuildHelpText(true), NavKeyboard(), ct).ConfigureAwait(false);
                break;

            default:
                await EditOrSendAsync(token, chatId, messageId, await BuildMainMenuTextAsync(ct).ConfigureAwait(false), MainMenuKeyboard(), ct).ConfigureAwait(false);
                break;
        }
    }

    // ---------------------------------------------------------------------
    // Постоянная клавиатура внизу экрана и публичные экраны обычных пользователей
    // ---------------------------------------------------------------------

    private async Task HandleTextButtonAsync(string token, long chatId, long fromId, string text, CancellationToken ct)
    {
        bool isAdmin = IsAdmin(fromId);
        string key = text.Trim();
        switch (key)
        {
            case "📊 Статус":
                await SendMessageAsync(token, chatId,
                    await BuildStatusTextAsync(ct, isAdmin).ConfigureAwait(false) + (isAdmin ? "\n\nВыберите действие:" : ""),
                    isAdmin ? ServerControlKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "👥 Игроки":
                await SendMessageAsync(token, chatId, await BuildPlayersTextAsync(ct).ConfigureAwait(false),
                    isAdmin ? BuildPlayersAdminKeyboard(await GetOnlinePlayerNamesAsync(ct).ConfigureAwait(false)) : UserNavKeyboard("u:players"), ct).ConfigureAwait(false);
                return;
            case "🌐 Адреса":
                await SendMessageAsync(token, chatId, BuildAddressesText(isAdmin), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "ℹ️ О сервере":
                await SendMessageAsync(token, chatId, BuildInfoText(isAdmin), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "❓ Помощь":
                await SendMessageAsync(token, chatId, BuildHelpText(isAdmin), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "🖥 Ресурсы":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await SendMessageAsync(token, chatId, BuildResourcesText(), MonitorKeyboard(), ct).ConfigureAwait(false);
                return;
            case "▶️ Запустить":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await HandleStartAsync(token, chatId, ct).ConfigureAwait(false);
                return;
            case "⏹ Остановить":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await SendMessageAsync(token, chatId,
                    "⚠️ <b>Остановить сервер?</b>\n\nИгроки будут отключены, мир сохранится. Сервер можно снова запустить из меню.",
                    ConfirmKeyboardTo("stop_yes", "menu"), ct).ConfigureAwait(false);
                return;
            case "🔄 Перезапустить":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await SendMessageAsync(token, chatId,
                    "🔄 <b>Перезапустить сервер?</b>\n\nТекущая игровая сессия будет прервана.",
                    ConfirmKeyboardTo("restart_yes", "menu"), ct).ConfigureAwait(false);
                return;
            case "💾 Бэкапы":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await ShowBackupsAsync(token, chatId, 0, null, ct).ConfigureAwait(false);
                return;
            case "📜 Логи":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await SendMessageAsync(token, chatId, BuildLogsText(15), LogsKeyboard(15), ct).ConfigureAwait(false);
                return;
            case "🎮 Консоль":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await SendMessageAsync(token, chatId, BuildConsoleText(), ConsoleKeyboard(), ct).ConfigureAwait(false);
                return;
            case "⚙️ Настройки":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await SendMessageAsync(token, chatId, BuildSettingsText(), SettingsKeyboard(), ct).ConfigureAwait(false);
                return;
            case "⚔️ Управление игроками":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await HandlePlayersCallbackAsync(token, chatId, 0, ["pl"], ct).ConfigureAwait(false);
                return;
            case "📢 Уведомление":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await SendMessageAsync(token, chatId, BuildNotifyPromptText(), BackKeyboard(), ct).ConfigureAwait(false);
                return;
            default:
                if (isAdmin) await SendMenuAsync(token, chatId, ct).ConfigureAwait(false);
                else await SendUserMenuAsync(token, chatId, ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleUserCallbackAsync(string token, long chatId, int messageId, string action, CancellationToken ct)
    {
        switch (action)
        {
            case "status":
                await EditOrSendAsync(token, chatId, messageId, await BuildStatusTextAsync(ct, forAdmin: false).ConfigureAwait(false), UserNavKeyboard(), ct).ConfigureAwait(false);
                break;
            case "players":
                await EditOrSendAsync(token, chatId, messageId, await BuildPlayersTextAsync(ct).ConfigureAwait(false), UserNavKeyboard("u:players"), ct).ConfigureAwait(false);
                break;
            case "addresses":
                await EditOrSendAsync(token, chatId, messageId, BuildAddressesText(false), UserNavKeyboard(), ct).ConfigureAwait(false);
                break;
            case "info":
                await EditOrSendAsync(token, chatId, messageId, BuildInfoText(false), UserNavKeyboard(), ct).ConfigureAwait(false);
                break;
            case "help":
                await EditOrSendAsync(token, chatId, messageId, BuildHelpText(false), UserNavKeyboard(), ct).ConfigureAwait(false);
                break;
            default:
                await EditOrSendAsync(token, chatId, messageId, await BuildUserMenuTextAsync(ct).ConfigureAwait(false), UserMenuKeyboard(), ct).ConfigureAwait(false);
                break;
        }
    }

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
        "📊 Статус", "👥 Игроки", "🖥 Ресурсы", "▶️ Запустить", "⏹ Остановить", "🔄 Перезапустить",
        "💾 Бэкапы", "📜 Логи", "🎮 Консоль", "⚔️ Управление игроками", "📢 Уведомление",
        "🌐 Адреса", "⚙️ Настройки", "ℹ️ О сервере", "❓ Помощь"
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
            "Выберите действие — команда уйдёт в консоль сервера:\n" +
            "• <b>Кикнуть</b> — отключить от сервера;\n" +
            "• <b>Забанить</b> — навсегда или на срок (кнопки 1/7 дней, либо команда <code>/ban {Html(name)} 7d причина</code>);\n" +
            "• <b>OP / Deop</b> — выдать или снять права оператора;\n" +
            "• <b>Режим игры</b> — выживание, креатив, приключение, наблюдатель.";
        object[][] keyboard =
        [
            [Button("👢 Кикнуть", $"pl:a:kick:{name}"), Button("🚫 Забанить", $"pl:a:ban:{name}")],
            [Button("⭐ Выдать OP", $"pl:a:op:{name}"), Button("☆ Снять OP", $"pl:a:deop:{name}")],
            [Button("🌿 Выживание", $"pl:a:gm0:{name}"), Button("🎨 Креатив", $"pl:a:gm1:{name}")],
            [Button("🧭 Приключение", $"pl:a:gm2:{name}"), Button("👻 Наблюдатель", $"pl:a:gm3:{name}")],
            [Button("⏱ Бан на 1 день", $"pl:a:ban1d:{name}"), Button("⏱ Бан на 7 дней", $"pl:a:ban7d:{name}")],
            [Button("✅ В whitelist", $"pl:a:wladd:{name}"), Button("❌ Из whitelist", $"pl:a:wlrem:{name}")],
            [Button("✍️ Написать игроку", $"pl:m:{name}")],
            [Button("🚫 Забаненные", "bans"), Button("👥 К игрокам", "pl"), Button("◀️ В меню", "menu")]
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
        if (action is "ban" or "ban1d" or "ban7d")
        {
            TimeSpan? duration = action switch
            {
                "ban1d" => TimeSpan.FromDays(1),
                "ban7d" => TimeSpan.FromDays(7),
                _ => null
            };
            BanResult banResult = _bans != null
                ? await _bans.BanAsync(name, "Заблокирован администратором", duration).ConfigureAwait(false)
                : new BanResult(false, "Сервис банов недоступен.");
            string banText = banResult.Success
                ? $"✅ <b>Готово</b>\n\nИгрок: <b>{Html(name)}</b>\n{banResult.Message}"
                : "❌ " + Html(banResult.Message);
            object[][] banKeyboard =
            [
                [Button("🚫 Забаненные", "bans"), Button("◀️ К игроку", $"pl:v:{name}")],
                [Button("◀️ В меню", "menu")]
            ];
            await EditOrSendAsync(token, chatId, messageId, banText, banKeyboard, ct).ConfigureAwait(false);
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

    private async Task HandlePlayerCommandAsync(string token, long chatId, string arguments, PlayerCommand cmd, CancellationToken ct)
    {
        string usage = cmd switch
        {
            PlayerCommand.Kick => "Использование: <code>/kick &lt;ник&gt; [причина]</code>",
            PlayerCommand.Ban => "Использование: <code>/ban &lt;ник&gt; [срок] [причина]</code>\nСрок: <code>навсегда</code> (или без срока), <code>30m</code>, <code>2h</code>, <code>7d</code>, <code>1w</code>.\nПримеры: <code>/ban Steve 7d гриферство</code>, <code>/ban Steve навсегда читы</code>",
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
            TimeSpan? duration = null;
            string reason = "";
            string rest = tokens.Length > 1 ? tokens[1].Trim() : "";
            if (rest.Length > 0)
            {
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
            }
            reason = CleanUserText(reason, 120);
            if (reason.Length == 0) reason = "Заблокирован администратором";
            BanResult ban = _bans != null
                ? await _bans.BanAsync(name, reason, duration).ConfigureAwait(false)
                : new BanResult(false, "Сервис банов недоступен.");
            string text = ban.Success
                ? $"✅ Игрок <b>{Html(name)}</b> забанен ({BanService.FormatDuration(duration)}).\nПричина: {Html(reason)}\n\nКоманда: <code>ban {Html(name)} {Html(reason)}</code>"
                : "❌ " + Html(ban.Message);
            object[][] keyboard =
            [
                [Button("🚫 Забаненные", "bans"), Button("◀️ В меню", "menu")]
            ];
            await SendMessageAsync(token, chatId, text, ban.Success ? keyboard : null, ct).ConfigureAwait(false);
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
        List<long> recipients = _telegram.AdminIds.Concat(_telegram.NotificationChatIds).Distinct().ToList();
        if (recipients.Count == 0)
        {
            await SendMessageAsync(token, chatId, "⚠️ Нет получателей: добавьте администраторов или ID для уведомлений в настройках CraftHost.", null, ct).ConfigureAwait(false);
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
        "Отправьте команду:\n<code>/notify текст уведомления</code>\n\n" +
        "Сообщение получат все администраторы и получатели уведомлений. Например:\n<code>/notify Сегодня в 20:00 собираемся на ивент!</code>";

    // ---------------------------------------------------------------------
    // Действия из кнопок
    // ---------------------------------------------------------------------

    private async Task ShowBackupsAsync(string token, long chatId, int messageId, string? prefix, CancellationToken ct)
    {
        IReadOnlyList<BackupInfo> backups = GetBackups();
        string text = BuildBackupsText(backups);
        if (!string.IsNullOrWhiteSpace(prefix)) text = prefix + "\n\n" + text;
        await EditOrSendAsync(token, chatId, messageId, text, BuildBackupsKeyboard(backups), ct).ConfigureAwait(false);
    }

    private IReadOnlyList<BackupInfo> GetBackups()
    {
        string dir = _settingsService.Settings.Server.ServerDirectory;
        if (string.IsNullOrWhiteSpace(dir)) return Array.Empty<BackupInfo>();
        return _backupService.ListBackups(BackupService.GetBackupDirectory(dir));
    }

    private async Task CreateBackupFromUiAsync(string token, long chatId, int messageId, CancellationToken ct)
    {
        await EditOrSendAsync(token, chatId, messageId, "💾 Создаю резервную копию…\nЭто может занять некоторое время.", BackKeyboard(), ct).ConfigureAwait(false);
        try
        {
            BackupInfo info = await _server.CreateBackupAsync().ConfigureAwait(false);
            await ShowBackupsAsync(token, chatId, messageId, $"✅ Создана резервная копия <code>{Html(info.FileName)}</code> ({info.SizeText}).", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ShowBackupsAsync(token, chatId, messageId, "❌ Не удалось создать копию: " + Html(ex.Message), ct).ConfigureAwait(false);
        }
    }

    private async Task ConfirmRestoreFromUiAsync(string token, long chatId, int messageId, string indexText, CancellationToken ct)
    {
        IReadOnlyList<BackupInfo> backups = GetBackups();
        if (!int.TryParse(indexText, out int index) || index < 0 || index >= backups.Count)
        {
            await ShowBackupsAsync(token, chatId, messageId, "⚠️ Список копий изменился. Выберите копию заново.", ct).ConfigureAwait(false);
            return;
        }
        if (_server.Status != ServerStatus.Stopped)
        {
            await ShowBackupsAsync(token, chatId, messageId, "⚠️ <b>Сначала остановите сервер</b> — восстанавливать копию на работающем сервере опасно.", ct).ConfigureAwait(false);
            return;
        }

        BackupInfo info = backups[index];
        await EditOrSendAsync(token, chatId, messageId,
            $"⚠️ <b>Восстановить резервную копию?</b>\n\n📦 <code>{Html(info.FileName)}</code>\n📅 {Html(info.CreatedText)} · {info.SizeText}\n\nТекущие файлы мира, конфиги и моды будут перезаписаны. Перед восстановлением CraftHost создаст страховочную копию.",
            ConfirmKeyboardTo($"bk:ry:{index}", "backups"), ct).ConfigureAwait(false);
    }

    private async Task RestoreFromUiAsync(string token, long chatId, int messageId, string indexText, CancellationToken ct)
    {
        IReadOnlyList<BackupInfo> backups = GetBackups();
        if (!int.TryParse(indexText, out int index) || index < 0 || index >= backups.Count)
        {
            await ShowBackupsAsync(token, chatId, messageId, "⚠️ Список копий изменился. Выберите копию заново.", ct).ConfigureAwait(false);
            return;
        }
        if (_server.Status != ServerStatus.Stopped)
        {
            await ShowBackupsAsync(token, chatId, messageId, "⚠️ Сервер уже запущен — восстановление отменено.", ct).ConfigureAwait(false);
            return;
        }

        BackupInfo info = backups[index];
        await EditOrSendAsync(token, chatId, messageId, $"⏳ Создаю страховочную копию и восстанавливаю <code>{Html(info.FileName)}</code>…", BackKeyboard(), ct).ConfigureAwait(false);
        try
        {
            string serverDir = _settingsService.Settings.Server.ServerDirectory;
            await _server.CreateBackupAsync("pre-restore").ConfigureAwait(false);
            await _backupService.RestoreAsync(info.FullPath, serverDir, ct).ConfigureAwait(false);
            await ShowBackupsAsync(token, chatId, messageId, $"✅ Копия <code>{Html(info.FileName)}</code> восстановлена. Запустите сервер, чтобы проверить мир.", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ShowBackupsAsync(token, chatId, messageId, "❌ Не удалось восстановить копию: " + Html(ex.Message), ct).ConfigureAwait(false);
        }
    }

    private async Task ConfirmDeleteBackupAsync(string token, long chatId, int messageId, string indexText, CancellationToken ct)
    {
        IReadOnlyList<BackupInfo> backups = GetBackups();
        if (!int.TryParse(indexText, out int index) || index < 0 || index >= backups.Count)
        {
            await ShowBackupsAsync(token, chatId, messageId, "⚠️ Список копий изменился. Выберите копию заново.", ct).ConfigureAwait(false);
            return;
        }
        BackupInfo info = backups[index];
        await EditOrSendAsync(token, chatId, messageId,
            $"🗑 <b>Удалить резервную копию?</b>\n\n📦 <code>{Html(info.FileName)}</code>\n📅 {Html(info.CreatedText)} · {info.SizeText}\n\nФайл будет удалён без возможности восстановления.",
            ConfirmKeyboardTo($"bk:dy:{index}", "backups"), ct).ConfigureAwait(false);
    }

    private async Task DeleteBackupFromUiAsync(string token, long chatId, int messageId, string indexText, CancellationToken ct)
    {
        IReadOnlyList<BackupInfo> backups = GetBackups();
        if (!int.TryParse(indexText, out int index) || index < 0 || index >= backups.Count)
        {
            await ShowBackupsAsync(token, chatId, messageId, "⚠️ Список копий изменился. Выберите копию заново.", ct).ConfigureAwait(false);
            return;
        }
        BackupInfo info = backups[index];
        try
        {
            _backupService.DeleteBackup(info.FullPath);
            await ShowBackupsAsync(token, chatId, messageId, $"✅ Копия <code>{Html(info.FileName)}</code> удалена.", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ShowBackupsAsync(token, chatId, messageId, "❌ Не удалось удалить копию: " + Html(ex.Message), ct).ConfigureAwait(false);
        }
    }

    private async Task RunQuickCommandAsync(string token, long chatId, int messageId, string key, CancellationToken ct)
    {
        if (!QuickCommands.TryGetValue(key, out string? command))
        {
            await EditOrSendAsync(token, chatId, messageId, BuildConsoleText(), ConsoleKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        if (_server.Status is not (ServerStatus.Running or ServerStatus.Starting))
        {
            await EditOrSendAsync(token, chatId, messageId, "⚪ <b>Сервер не запущен.</b>\n\nЗапустите его, чтобы отправлять команды в консоль.", ConsoleKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        try
        {
            await _server.SendCommandAsync(command).ConfigureAwait(false);
            await EditOrSendAsync(token, chatId, messageId,
                $"✅ Команда отправлена в консоль:\n<code>{Html(command)}</code>\n\nРезультат смотрите в разделе «📜 Логи» или в консоли CraftHost.",
                ConsoleKeyboard(), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await EditOrSendAsync(token, chatId, messageId, "❌ Не удалось отправить команду: " + Html(ex.Message), ConsoleKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private Task ToggleNotificationAsync(string key)
    {
        TelegramSettings t = _settingsService.Settings.Telegram;
        switch (key)
        {
            case "startstop":
                t.NotifyStartStop = !t.NotifyStartStop;
                _telegram.NotifyStartStop = t.NotifyStartStop;
                break;
            case "players":
                t.NotifyPlayers = !t.NotifyPlayers;
                _telegram.NotifyPlayers = t.NotifyPlayers;
                break;
            case "crash":
                t.NotifyCrash = !t.NotifyCrash;
                _telegram.NotifyCrash = t.NotifyCrash;
                break;
            case "backups":
                t.NotifyBackups = !t.NotifyBackups;
                _telegram.NotifyBackups = t.NotifyBackups;
                break;
            case "alerts":
                t.NotifyResourceAlerts = !t.NotifyResourceAlerts;
                _telegram.NotifyResourceAlerts = t.NotifyResourceAlerts;
                break;
            case "autoshutdown":
                t.NotifyAutoShutdown = !t.NotifyAutoShutdown;
                _telegram.NotifyAutoShutdown = t.NotifyAutoShutdown;
                break;
            default:
                return Task.CompletedTask;
        }
        _settingsService.Save(_settingsService.Settings);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------------
    // Тексты экранов
    // ---------------------------------------------------------------------

    private async Task<string> BuildMainMenuTextAsync(CancellationToken ct)
    {
        ServerSettings s = _settingsService.Settings.Server;
        ServerStatus status = _server.Status;
        string statusLine = status switch
        {
            ServerStatus.Running => "🟢 Сервер работает",
            ServerStatus.Starting => "🟡 Сервер запускается…",
            ServerStatus.Stopping => "🟠 Сервер останавливается…",
            ServerStatus.Crashed => "🔴 Сервер аварийно завершился",
            _ => "⚪ Сервер остановлен"
        };

        var sb = new StringBuilder();
        sb.AppendLine("🎮 <b>CraftHost — панель управления</b>");
        sb.AppendLine();
        sb.AppendLine($"🏷 <b>{Html(s.ServerDisplayName)}</b>");
        sb.AppendLine(statusLine);
        sb.AppendLine($"🧩 {Html(s.CoreType.ToDisplayName())} {Html(s.MinecraftVersion)} · мир <code>{Html(s.LevelName)}</code>");
        string primary = _addresses.GetRadminAddress() ?? _addresses.GetCachedPublicIp();
        sb.AppendLine($"🌐 Адрес: <code>{Html(primary)}:{s.Port}</code>");
        if (status is ServerStatus.Running or ServerStatus.Starting)
        {
            sb.AppendLine($"👥 Игроки: {await GetPlayersShortTextAsync(ct).ConfigureAwait(false)} · ⏱ {FormatUptime(DateTime.UtcNow - _server.StartedAt)}");
        }
        sb.AppendLine();
        sb.Append("Выберите раздел кнопками ниже. Текстовые команды тоже работают — их список в разделе «❓ Помощь».");
        return sb.ToString();
    }

    private async Task<string> BuildUserMenuTextAsync(CancellationToken ct)
    {
        ServerSettings s = _settingsService.Settings.Server;
        ServerStatus status = _server.Status;
        string statusLine = status switch
        {
            ServerStatus.Running => "🟢 Сервер работает",
            ServerStatus.Starting => "🟡 Сервер запускается…",
            ServerStatus.Stopping => "🟠 Сервер останавливается…",
            ServerStatus.Crashed => "🔴 Сервер аварийно завершился",
            _ => "⚪ Сервер остановлен"
        };

        var sb = new StringBuilder();
        sb.AppendLine("👋 <b>Добро пожаловать!</b>");
        sb.AppendLine();
        sb.AppendLine("🎮 <b>CraftHost</b>");
        sb.AppendLine();
        sb.AppendLine($"🏷 <b>{Html(s.ServerDisplayName)}</b>");
        sb.AppendLine(statusLine);
        sb.AppendLine($"🧩 {Html(s.CoreType.ToDisplayName())} {Html(s.MinecraftVersion)} · мир <code>{Html(s.LevelName)}</code>");
        string primary = _addresses.GetRadminAddress() ?? _addresses.GetHamachiAddress() ?? _addresses.GetCachedPublicIp();
        sb.AppendLine($"🌐 Адрес: <code>{Html(primary)}:{s.Port}</code>");
        if (status is ServerStatus.Running or ServerStatus.Starting)
        {
            sb.AppendLine($"👥 Игроки: {await GetPlayersShortTextAsync(ct).ConfigureAwait(false)} · ⏱ {FormatUptime(DateTime.UtcNow - _server.StartedAt)}");
        }
        sb.AppendLine();
        sb.Append("Выберите раздел кнопками ниже.");
        return sb.ToString();
    }

    private static object[][] MainMenuKeyboard() =>
    [
        [Button("📊 Статус", "status"), Button("🖥 Ресурсы", "resources"), Button("👥 Игроки", "players")],
        [Button("▶️ Запустить", "start"), Button("⏹ Остановить", "stop"), Button("🔄 Перезапустить", "restart")],
        [Button("💾 Бэкапы", "backups"), Button("📜 Логи", "logs"), Button("🎮 Консоль", "console")],
        [Button("⚔️ Управление игроками", "pl"), Button("🚫 Забаненные", "bans"), Button("📢 Уведомление", "notify")],
        [Button("📣 Написать в игру", "say"), Button("📋 Whitelist", "wl"), Button("🗓 Планировщик", "sch")],
        [Button("👥 Пользователи", "users"), Button("🗺 Карта", "map")],
        [Button("🌐 Адреса", "addresses"), Button("⚙️ Настройки", "settings")],
        [Button("ℹ️ О сервере", "info"), Button("❓ Помощь", "help")]
    ];

    private static object[][] UserMenuKeyboard() =>
    [
        [Button("📊 Статус", "u:status"), Button("👥 Игроки", "u:players")],
        [Button("🌐 Адреса", "u:addresses"), Button("ℹ️ О сервере", "u:info")],
        [Button("❓ Помощь", "u:help")]
    ];

    private static object[][] UserNavKeyboard(string refreshAction = "u:menu") =>
    [
        [Button("🔄 Обновить", refreshAction), Button("◀️ В меню", "u:menu")]
    ];

    private static string[][] AdminReplyKeyboard() =>
    [
        ["📊 Статус", "👥 Игроки", "🖥 Ресурсы"],
        ["▶️ Запустить", "⏹ Остановить", "🔄 Перезапустить"],
        ["💾 Бэкапы", "📜 Логи", "🎮 Консоль"],
        ["⚔️ Управление игроками", "📢 Уведомление"],
        ["🌐 Адреса", "⚙️ Настройки", "ℹ️ О сервере"],
        ["❓ Помощь"]
    ];

    private static string[][] UserReplyKeyboard() =>
    [
        ["📊 Статус", "👥 Игроки"],
        ["🌐 Адреса", "ℹ️ О сервере"],
        ["❓ Помощь"]
    ];

    private object[][] ServerControlKeyboard()
    {
        var rows = new List<object[]>();
        if (_server.Status is ServerStatus.Stopped or ServerStatus.Crashed)
            rows.Add([Button("▶️ Запустить", "start"), Button("🔄 Перезапустить", "restart")]);
        else
            rows.Add([Button("⏹ Остановить", "stop"), Button("🔄 Перезапустить", "restart")]);
        rows.Add([Button("🔄 Обновить", "server"), Button("📜 Логи", "logs")]);
        rows.Add([Button("◀️ В меню", "menu")]);
        return rows.ToArray();
    }

    private static object[][] MonitorKeyboard() =>
    [
        [Button("🔄 Обновить", "resources"), Button("◀️ В меню", "menu")]
    ];

    private object[][] BuildPlayersAdminKeyboard(IReadOnlyList<string> names)
    {
        var rows = new List<object[]>();
        foreach (string name in names.Where(IsValidPlayerName).Take(15))
            rows.Add([Button("⚔️ " + name, $"pl:v:{name}")]);
        int bannedCount = _bans?.GetBans().Count ?? 0;
        rows.Add([Button($"🚫 Забаненные ({bannedCount})", "bans"), Button("🔄 Обновить", "pl")]);
        rows.Add([Button("◀️ В меню", "menu")]);
        return rows.ToArray();
    }

    private static object[][] LogsKeyboard(int count) =>
    [
        [Button("🔄 Обновить", $"logs:{count}"), Button("📜 Ещё 40 строк", "logs:40")],
        [Button("◀️ В меню", "menu")]
    ];

    private static object[][] ConsoleKeyboard() =>
    [
        [Button("📋 Список игроков", "cmd:list"), Button("💾 Сохранить мир", "cmd:save")],
        [Button("☀️ Ясно", "cmd:weather"), Button("🌧 Дождь", "cmd:rain"), Button("⛈ Гроза", "cmd:thunder")],
        [Button("🕒 День", "cmd:day"), Button("🌙 Ночь", "cmd:night"), Button("⏱ TPS", "cmd:tps")],
        [Button("🌱 Seed", "cmd:seed"), Button("⌨️ Своя команда", "cmd:custom")],
        [Button("📋 Whitelist", "wl"), Button("🔄 Обновить", "console"), Button("◀️ В меню", "menu")]
    ];

    private static object[][] WhitelistKeyboard() =>
    [
        [Button("➕ Добавить игрока", "wl:add"), Button("➖ Убрать игрока", "wl:rem")],
        [Button("📋 Список", "cmd:wllist"), Button("🔄 Перечитать", "cmd:wlreload")],
        [Button("🟢 Включить", "cmd:wlon"), Button("🔴 Выключить", "cmd:wloff")],
        [Button("◀️ В меню", "menu")]
    ];

    private async Task HandlePendingInputAsync(string token, long chatId, string kind, string text, CancellationToken ct)
    {
        string clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0)
        {
            await SendMessageAsync(token, chatId, "⚠️ Пустой ввод — действие отменено.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        switch (kind)
        {
            case "say":
            {
                if (_server.Status != ServerStatus.Running)
                {
                    await SendMessageAsync(token, chatId, "⚪ Сервер не запущен — сообщение отправить нельзя.", BackKeyboard(), ct).ConfigureAwait(false);
                    return;
                }
                if (clean.Length > 250) clean = clean[..250];
                try
                {
                    await _server.SendCommandAsync("say " + clean).ConfigureAwait(false);
                    await SendMessageAsync(token, chatId, "✅ Сообщение отправлено в чат сервера.", BackKeyboard(), ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await SendMessageAsync(token, chatId, "❌ " + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
                }
                return;
            }
            case "cmd":
                if (clean.StartsWith('/')) clean = clean[1..];
                await HandleConsoleCommandAsync(token, chatId, clean, ct).ConfigureAwait(false);
                return;
            case "wladd":
            case "wlrem":
            {
                if (!IsValidPlayerName(clean))
                {
                    await SendMessageAsync(token, chatId, "⚠️ Некорректный ник игрока. Попробуйте снова через меню Whitelist.", BackKeyboard(), ct).ConfigureAwait(false);
                    return;
                }
                string command = $"whitelist {(kind == "wladd" ? "add" : "remove")} {clean}";
                await RunAdminServerCommandAsync(token, chatId, command, null, ct).ConfigureAwait(false);
                return;
            }
            case "adduser":
            {
                if (_users == null)
                {
                    await SendMessageAsync(token, chatId, "⚠️ Хранилище пользователей недоступно.", BackKeyboard(), ct).ConfigureAwait(false);
                    return;
                }
                TelegramUser? info = await ResolveUserAsync(clean, ct).ConfigureAwait(false);
                if (info == null)
                {
                    await SendMessageAsync(token, chatId, "⚠️ Пользователь не найден. Проверьте ID или @username (пользователь должен хотя бы раз запустить бота).", BackKeyboard(), ct).ConfigureAwait(false);
                    return;
                }
                TelegramUser added = _users.AddManual(info.Id, info.FirstName, info.LastName, info.Username);
                bool delivered = false;
                if (info.HasContacted)
                {
                    delivered = await SendTextToUserAsync(added.Id,
                        BuildWelcomeText(_settingsService.Settings.Server.ServerDisplayName, added.Status == TelegramUserStatus.Admin),
                        ct).ConfigureAwait(false);
                }
                string warning = added.HasContacted
                    ? (delivered ? "Сообщение отправлено пользователю." : "Пользователь добавлен, но сообщение сейчас не доставлено (проверьте, что он не блокировал бота).")
                    : "⚠️ Пользователь ещё не писал боту — он должен нажать /start в боте, чтобы получать сообщения.";
                await SendMessageAsync(token, chatId,
                    $"✅ Пользователь <b>{Html(added.DisplayName)}</b> ({Html(added.UsernameText)}, ID <code>{added.Id}</code>) добавлен в список.\n\n{warning}",
                    new object[][] { [Button("👥 Пользователи", "users"), Button("◀️ В меню", "menu")] }, ct).ConfigureAwait(false);
                return;
            }
        }
    }

    // ---------------------------------------------------------------------
    // Пользователи Telegram (заявки, админы, чёрный список) и карта
    // ---------------------------------------------------------------------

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

        var sb = new StringBuilder();
        sb.AppendLine("👥 <b>Пользователи бота</b>");
        sb.AppendLine();
        sb.AppendLine($"⏳ Ожидают одобрения: <b>{pending.Count}</b> · 👤 Пользователи: <b>{approved.Count}</b> · ⭐ Админы: <b>{admins.Count}</b> · 🚫 Заблокированы: <b>{blocked.Count}</b>");
        if (pending.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<b>Ожидают одобрения:</b>");
            foreach (TelegramUser u in pending.Take(10))
                sb.AppendLine($"• {Html(u.DisplayName)} ({Html(u.UsernameText)}) · <code>{u.Id}</code>");
        }
        if (approved.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<b>Пользователи:</b>");
            foreach (TelegramUser u in approved.Take(10))
                sb.AppendLine($"• {Html(u.DisplayName)} ({Html(u.UsernameText)})" + (u.HasContacted ? "" : " ⚠️ не писал боту"));
        }
        if (admins.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("<b>Администраторы:</b>");
            foreach (TelegramUser u in admins.Take(10)) sb.AppendLine($"• ⭐ {Html(u.DisplayName)} ({Html(u.UsernameText)})");
        }
        if (blocked.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"<b>Заблокированы:</b> {blocked.Count}");
        }
        string text = string.IsNullOrWhiteSpace(prefix) ? sb.ToString().TrimEnd() : prefix + "\n\n" + sb.ToString().TrimEnd();

        var rows = new List<object[]>();
        foreach (TelegramUser u in pending.Take(5))
        {
            string label = u.DisplayName.Length > 18 ? u.DisplayName[..18] : u.DisplayName;
            rows.Add([Button($"✅ {label}", $"users:ok:{u.Id}"), Button("❌ Отклонить", $"users:no:{u.Id}"), Button("🚫", $"users:blk:{u.Id}")]);
        }
        foreach (TelegramUser u in approved.Take(5))
        {
            string label = u.DisplayName.Length > 18 ? u.DisplayName[..18] : u.DisplayName;
            rows.Add([Button($"⭐ Сделать админом {label}", $"users:adm:{u.Id}"), Button("🗑", $"users:del:{u.Id}"), Button("🚫", $"users:blk:{u.Id}")]);
        }
        foreach (TelegramUser u in admins.Take(5))
        {
            string label = u.DisplayName.Length > 18 ? u.DisplayName[..18] : u.DisplayName;
            rows.Add([Button($"👤 Снять админа {label}", $"users:dem:{u.Id}"), Button("🗑", $"users:del:{u.Id}"), Button("🚫", $"users:blk:{u.Id}")]);
        }
        foreach (TelegramUser u in blocked.Take(5))
        {
            string label = u.DisplayName.Length > 18 ? u.DisplayName[..18] : u.DisplayName;
            rows.Add([Button($"♻️ Разблокировать {label}", $"users:unblk:{u.Id}")]);
        }
        rows.Add([Button("➕ Добавить по ID / @username", "users:add"), Button("🔄 Обновить", "users")]);
        rows.Add([Button("◀️ В меню", "menu")]);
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
        if (parts.Length < 3 || !long.TryParse(parts[2], out long id))
        {
            await ShowUsersAsync(token, chatId, messageId, null, ct).ConfigureAwait(false);
            return;
        }
        TelegramUser? user = _users.GetUser(id);
        string name = user?.DisplayName ?? ("ID " + id);
        string serverName = Html(_settingsService.Settings.Server.ServerDisplayName);
        string prefix;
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
                break;
            case "del":
                _users.Remove(id);
                if (user?.HasContacted == true)
                    await SendTextToUserAsync(id, "❌ Вас удалили из списка пользователей сервера.", ct).ConfigureAwait(false);
                prefix = $"🗑 Пользователь <b>{Html(name)}</b> удалён из списка (не заблокирован).";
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
            default:
                prefix = "";
                break;
        }
        await ShowUsersAsync(token, chatId, messageId, prefix, ct).ConfigureAwait(false);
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
        [Button($"🔔 Запуск/остановка: {OnOff(_telegram.NotifyStartStop)}", "cfg:startstop")],
        [Button($"👋 Вход/выход игроков: {OnOff(_telegram.NotifyPlayers)}", "cfg:players")],
        [Button($"💥 Аварийное завершение: {OnOff(_telegram.NotifyCrash)}", "cfg:crash")],
        [Button($"💾 Резервные копии: {OnOff(_telegram.NotifyBackups)}", "cfg:backups")],
        [Button($"🔥 Высокая нагрузка: {OnOff(_telegram.NotifyResourceAlerts)}", "cfg:alerts")],
        [Button($"⏳ Скорое выключение сервера: {OnOff(_telegram.NotifyAutoShutdown)}", "cfg:autoshutdown")],
        [Button("🔄 Обновить", "settings"), Button("◀️ В меню", "menu")]
    ];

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

    private string BuildAddressesText(bool forAdmin = true)
    {
        ServerSettings s = _settingsService.Settings.Server;
        string lan = _addresses.GetLocalAddress();
        string? radmin = _addresses.GetRadminAddress();
        string? hamachi = _addresses.GetHamachiAddress();
        string publicIp = _addresses.GetCachedPublicIp();
        var sb = new StringBuilder();
        sb.AppendLine("🌐 <b>Адреса для подключения</b>");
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

    private string BuildInfoText(bool forAdmin = true)
    {
        ServerSettings s = _settingsService.Settings.Server;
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
                   "Кнопки меню находятся внизу экрана. Управление сервером доступно только администраторам.";
        }
        return "❓ <b>Помощь</b>\n\n" +
               "<b>Кнопки</b> в меню /start и постоянная клавиатура внизу экрана заменяют команды: статус, ресурсы, игроки, логи, запуск и остановка с подтверждением, перезапуск, резервные копии, быстрые команды консоли, управление игроками, уведомление всем, адреса, настройки уведомлений и информация о сервере.\n\n" +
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
               "/settings — уведомления\n\n" +
               "<b>Игроки:</b>\n" +
               "/players — игроки онлайн (с кнопками управления)\n" +
               "/kick &lt;ник&gt; [причина] — кикнуть\n" +
               "/ban &lt;ник&gt; [срок] [причина] — забанить: <code>навсегда</code> или <code>30m</code>, <code>2h</code>, <code>7d</code>, <code>1w</code>; например <code>/ban Steve 7d гриферство</code>\n" +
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
               "/say &lt;текст&gt; — сообщение в игровой чат от имени сервера\n" +
               "/notify &lt;текст&gt; — уведомление всем в Telegram\n" +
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
