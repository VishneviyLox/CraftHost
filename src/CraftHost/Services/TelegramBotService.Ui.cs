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

    private async Task HandleCallbackDataAsync(string token, long chatId, long fromId, int messageId, string data, bool isAdmin, CancellationToken ct)
    {
        string[] parts = data.Split(':');
        string action = parts[0];

        switch (action)
        {
            case "u":
                await HandleUserCallbackAsync(token, chatId, fromId, messageId, parts.Length > 1 ? parts[1] : "menu", parts.Length > 2 ? parts[2] : "", isAdmin, ct).ConfigureAwait(false);
                break;

            case "srv":
                await ShowServerPickerAsync(token, chatId, fromId, messageId, isAdmin, ct).ConfigureAwait(false);
                break;

            case "srvstart" when parts.Length > 1:
            {
                ServerProfile? profile = _settingsService.Settings.Profiles.FirstOrDefault(p => p.Id == parts[1]);
                if (profile == null)
                    await EditOrSendAsync(token, chatId, messageId, "⚠️ Сервер не найден или был удалён.", BackKeyboard(), ct).ConfigureAwait(false);
                else
                {
                    await EditOrSendAsync(token, chatId, messageId, $"⏳ Запускаю «{Html(profile.Name)}»…", BackKeyboard(), ct).ConfigureAwait(false);
                    await HandleStartAsync(token, chatId, ct, profile).ConfigureAwait(false);
                }
                break;
            }

            case "more":
                await EditOrSendAsync(token, chatId, messageId, BuildMoreMenuText(), MoreMenuKeyboard(), ct).ConfigureAwait(false);
                break;

            case "notify":
                _pendingInputs[chatId] = new PendingInput { Kind = "notify" };
                await EditOrSendAsync(token, chatId, messageId, BuildNotifyPromptText(),
                    new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
                break;

            case "mnt":
                await HandleMaintenanceCallbackAsync(token, chatId, messageId, parts, ct).ConfigureAwait(false);
                break;

            case "ban":
                await HandleBanCallbackAsync(token, chatId, messageId, parts, ct).ConfigureAwait(false);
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
                await PromptSayAsync(token, chatId, messageId, ct, ResolveAdminActionProfile(parts.Length > 1 ? parts[1] : null, fromId) ?? GetSelectedProfile(fromId)).ConfigureAwait(false);
                break;

            case "input" when parts.Length > 1 && parts[1] == "cancel":
                _pendingInputs.TryRemove(chatId, out _);
                _scheduleDrafts.TryRemove(chatId, out _);
                _banDrafts.TryRemove(chatId, out _);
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
                await EditOrSendAsync(token, chatId, messageId, await BuildMainMenuTextAsync(ct, fromId).ConfigureAwait(false), MainMenuKeyboard(), ct).ConfigureAwait(false);
                break;

            case "status":
            case "server":
                ServerProfile statusProfile = FindProfileById(parts.Length > 1 ? parts[1] : null) ?? GetSelectedProfile(fromId);
                await EditOrSendAsync(token, chatId, messageId, await BuildStatusTextAsync(ct, true, statusProfile).ConfigureAwait(false) + "\n\nВыберите действие:", ServerControlKeyboard(GetManagerForProfile(statusProfile), TargetSuffix(statusProfile)), ct).ConfigureAwait(false);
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
            {
                ServerProfile? target = ResolveAdminActionProfile(parts.Length > 1 ? parts[1] : null, fromId);
                string label = target?.Name ?? _settingsService.Settings.Server.ServerDisplayName;
                await EditOrSendAsync(token, chatId, messageId, $"⏳ Запускаю «{Html(label)}»…", BackKeyboard(), ct).ConfigureAwait(false);
                await HandleStartAsync(token, chatId, ct, target).ConfigureAwait(false);
                break;
            }

            case "stop":
            {
                ServerProfile? target = ResolveAdminActionProfile(parts.Length > 1 ? parts[1] : null, fromId);
                string extra = target == null ? "" : $"\n🏷 <b>{Html(target.Name)}</b> (порт {target.Settings.Port})\n";
                await EditOrSendAsync(token, chatId, messageId,
                    "⚠️ <b>Остановить сервер?</b>\n" + extra + "\nИгроки будут отключены, мир сохранится. Сервер можно снова запустить из меню.",
                    ConfirmKeyboardTo("stop_yes" + TargetSuffix(target), "menu"), ct).ConfigureAwait(false);
                break;
            }

            case "stop_yes":
                await EditOrSendAsync(token, chatId, messageId, "⏹ Останавливаю сервер…", BackKeyboard(), ct).ConfigureAwait(false);
                await HandleStopAsync(token, chatId, ct, quiet: true, profile: ResolveAdminActionProfile(parts.Length > 1 ? parts[1] : null, fromId)).ConfigureAwait(false);
                break;

            case "restart":
            {
                ServerProfile? target = ResolveAdminActionProfile(parts.Length > 1 ? parts[1] : null, fromId);
                string extra = target == null ? "" : $"\n🏷 <b>{Html(target.Name)}</b>\n";
                await EditOrSendAsync(token, chatId, messageId,
                    "🔄 <b>Перезапустить сервер?</b>\n" + extra + "\nТекущая игровая сессия будет прервана.",
                    ConfirmKeyboardTo("restart_yes" + TargetSuffix(target), "menu"), ct).ConfigureAwait(false);
                break;
            }

            case "restart_yes":
                await EditOrSendAsync(token, chatId, messageId, "🔄 Перезапускаю сервер…", BackKeyboard(), ct).ConfigureAwait(false);
                await HandleRestartAsync(token, chatId, ct, quiet: true, profile: ResolveAdminActionProfile(parts.Length > 1 ? parts[1] : null, fromId)).ConfigureAwait(false);
                break;

            case "eula_accept":
            {
                ServerProfile? target = parts.Length > 1
                    ? _settingsService.Settings.Profiles.FirstOrDefault(p => p.Id == parts[1])
                    : null;
                (target?.Settings ?? _settingsService.Settings.Server).EulaAccepted = true;
                _settingsService.Save(_settingsService.Settings);
                await EditOrSendAsync(token, chatId, messageId, "✅ Minecraft EULA принята. Запускаю сервер…", BackKeyboard(), ct).ConfigureAwait(false);
                await HandleStartAsync(token, chatId, ct, target).ConfigureAwait(false);
                break;
            }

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
                await EditOrSendAsync(token, chatId, messageId, await BuildMainMenuTextAsync(ct, fromId).ConfigureAwait(false), MainMenuKeyboard(), ct).ConfigureAwait(false);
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
            case "📣 Написать в игру":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                await PromptSayAsync(token, chatId, 0, ct, GetSelectedProfile(fromId)).ConfigureAwait(false);
                return;
            case "📢 Уведомление":
                if (!isAdmin) { await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false); return; }
                _pendingInputs[chatId] = new PendingInput { Kind = "notify" };
                await SendMessageAsync(token, chatId, BuildNotifyPromptText(),
                    new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
                return;
            case "🧪 Beta-тест":
                await HandleBetaCallbackAsync(token, chatId, fromId, 0, "", ct).ConfigureAwait(false);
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
            default:
                if (isAdmin) await SendMenuAsync(token, chatId, ct).ConfigureAwait(false);
                else await SendUserMenuAsync(token, chatId, ct, fromId).ConfigureAwait(false);
                return;
        }
    }

    private async Task PromptSayAsync(string token, long chatId, int messageId, CancellationToken ct, ServerProfile? profile = null)
    {
        ServerProfile? storedTarget = profile != null && profile.Id != _settingsService.Settings.ActiveProfileId ? profile : null;
        _pendingInputs[chatId] = new PendingInput { Kind = "say", Data = storedTarget?.Id ?? "" };
        string targetLine = storedTarget != null ? $"\n\n🎯 Сервер: <b>{Html(storedTarget.Name)}</b> (порт {storedTarget.Settings.Port})" : "";
        await EditOrSendAsync(token, chatId, messageId,
            "📣 <b>Сообщение в игру</b>" + targetLine + "\n\nОтправьте текст следующим сообщением — он уйдёт в чат Minecraft выбранного сервера цветным <b>[Server]</b>.",
            new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
    }

    private async Task HandleUserCallbackAsync(string token, long chatId, long fromId, int messageId, string action, string subAction, bool isAdmin, CancellationToken ct)
    {
        if (GetAccessibleProfiles(fromId, isAdmin).Count == 0)
        {
            await SendMessageAsync(token, chatId, "⛔ Администратор не назначил вам доступный сервер. Передайте ему ваш Telegram ID.", null, ct).ConfigureAwait(false);
            return;
        }
        switch (action)
        {
            case "srv" when !string.IsNullOrWhiteSpace(subAction):
                await SelectServerInBotAsync(token, chatId, fromId, messageId, subAction, isAdmin, ct).ConfigureAwait(false);
                break;
            case "srv":
                await ShowServerPickerAsync(token, chatId, fromId, messageId, isAdmin, ct).ConfigureAwait(false);
                break;
            case "pack" when subAction == "send":
                await SendModpackArchiveToRequesterAsync(token, chatId, fromId, ct).ConfigureAwait(false);
                break;
            case "pack":
                await ShowModpackScreenAsync(token, chatId, fromId, messageId, ct).ConfigureAwait(false);
                break;
            case "status":
            {
                ServerProfile selected = GetSelectedProfile(fromId);
                await EditOrSendAsync(token, chatId, messageId, await BuildStatusTextAsync(ct, forAdmin: false, selected).ConfigureAwait(false), UserNavKeyboard(), ct).ConfigureAwait(false);
                break;
            }
            case "players":
                await EditOrSendAsync(token, chatId, messageId, await BuildPlayersTextAsync(ct).ConfigureAwait(false), UserNavKeyboard("u:players"), ct).ConfigureAwait(false);
                break;
            case "addresses":
                await EditOrSendAsync(token, chatId, messageId, BuildAddressesText(false, GetSelectedProfile(fromId)), UserNavKeyboard(), ct).ConfigureAwait(false);
                break;
            case "info":
                await EditOrSendAsync(token, chatId, messageId, BuildInfoText(false, GetSelectedProfile(fromId)), UserNavKeyboard(), ct).ConfigureAwait(false);
                break;
            case "help":
                await EditOrSendAsync(token, chatId, messageId, BuildHelpText(false), UserNavKeyboard(), ct).ConfigureAwait(false);
                break;
            case "beta":
                await HandleBetaCallbackAsync(token, chatId, fromId, messageId, subAction, ct).ConfigureAwait(false);
                break;
            default:
                if (isAdmin)
                    await EditOrSendAsync(token, chatId, messageId, await BuildMainMenuTextAsync(ct, fromId).ConfigureAwait(false), MainMenuKeyboard(), ct).ConfigureAwait(false);
                else
                    await EditOrSendAsync(token, chatId, messageId, await BuildUserMenuTextAsync(ct, fromId).ConfigureAwait(false), UserMenuKeyboard(), ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleBetaCallbackAsync(string token, long chatId, long fromId, int messageId, string action, CancellationToken ct)
    {
        if (_users == null)
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Beta-тест сейчас недоступен.", UserNavKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        TelegramUser? user = _users.GetUser(fromId);
        if (user == null)
        {
            await EditOrSendAsync(token, chatId, messageId, "⚠️ Профиль не найден. Отправьте /start и попробуйте снова.", UserNavKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        string prefix = "";
        if (action == "on")
        {
            if (_users.SetBeta(fromId, true)) prefix = "✅ Вы добавлены в beta-тест.\n\n";
            else if (!user.IsBetaTester) prefix = "⚠️ Участвовать в beta-тесте могут только одобренные пользователи.\n\n";
        }
        else if (action == "off")
        {
            if (_users.SetBeta(fromId, false)) prefix = "👋 Вы больше не участвуете в beta-тесте.\n\n";
        }
        user = _users.GetUser(fromId) ?? user;
        bool isBeta = user.IsBetaTester;
        bool maintenance = IsMaintenanceActive;
        string text = prefix +
            "🧪 <b>Beta-тест</b>\n\n" +
            "Участники beta-теста во время <b>технического обслуживания</b> продолжают получать служебные уведомления (сервер запущен, остановлен, резервные копии и т.п.).\n" +
            "Время и сообщение обслуживания при этом видят все пользователи.\n\n" +
            $"Ваш статус: {(isBeta ? "✅ участвуете в beta-тесте" : "❌ не участвуете")}";
        if (maintenance && MaintenanceUntil is DateTimeOffset until)
        {
            text += $"\n\n🛠 Сейчас идёт обслуживание до {until.LocalDateTime:dd.MM.yyyy HH:mm}.";
            string betaNote = CleanMaintenanceMessage(MaintenanceMessage);
            if (betaNote.Length > 0) text += $"\n📝 {Html(betaNote)}";
        }
        object[][] keyboard = isBeta
            ? new object[][] { [Button("🚪 Убрать из beta-теста", "u:beta:off")], [Button("🔄 Обновить", "u:beta"), Button("◀️ В меню", "u:menu")] }
            : new object[][] { [Button("🧪 Добавить в beta-тест", "u:beta:on")], [Button("🔄 Обновить", "u:beta"), Button("◀️ В меню", "u:menu")] };
        await EditOrSendAsync(token, chatId, messageId, text, keyboard, ct).ConfigureAwait(false);
    }




    // ---------------------------------------------------------------------
    // Тексты экранов
    // ---------------------------------------------------------------------

    private async Task<string> BuildMainMenuTextAsync(CancellationToken ct, long userId = 0)
    {
        ServerProfile? targetProfile = userId > 0 ? GetSelectedProfile(userId) : null;
        ServerSettings s = targetProfile?.Settings ?? _settingsService.Settings.Server;
        ServerManager menuManager = GetManagerForProfile(targetProfile);
        ServerStatus status = menuManager.Status;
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
        if (_settingsService.Settings.Profiles.Count > 1) sb.AppendLine("🎯 <b>Целевой сервер</b> (кнопка «Серверы» — сменить):");
        sb.AppendLine($"🏷 <b>{Html(s.ServerDisplayName)}</b>");
        sb.AppendLine(statusLine);
        sb.AppendLine($"🧩 {Html(s.CoreType.ToDisplayName())} {Html(s.MinecraftVersion)} · 👥 {await GetPlayersShortTextAsync(ct, s, menuManager).ConfigureAwait(false)}");
        string primary = _addresses.GetRadminAddress() ?? _addresses.GetCachedPublicIp();
        sb.AppendLine($"🌐 <code>{Html(primary)}:{s.Port}</code>");
        if (IsMaintenanceActive)
        {
            string untilText = MaintenanceUntil is DateTimeOffset until ? $" до {until.LocalDateTime:HH:mm}" : "";
            sb.AppendLine();
            sb.AppendLine($"🛠 <b>Техническое обслуживание</b>{untilText}");
        }
        sb.AppendLine();
        sb.Append("Основные действия — кнопками ниже, остальные разделы — в «📂 Ещё».");
        return sb.ToString();
    }

    private async Task<string> BuildUserMenuTextAsync(CancellationToken ct, long userId = 0)
    {
        ServerProfile? selectedProfile = userId > 0 ? GetSelectedProfile(userId) : null;
        ServerSettings s = selectedProfile?.Settings ?? _settingsService.Settings.Server;
        ServerManager manager = GetManagerForProfile(selectedProfile);
        ServerStatus status = manager.Status;
        string statusLine = status switch
        {
            ServerStatus.Running => "🟢 Сервер работает",
            ServerStatus.Starting => "🟡 Сервер запускается…",
            ServerStatus.Stopping => "🟠 Сервер останавливается…",
            ServerStatus.Crashed => "🔴 Сервер аварийно завершился",
            _ => "⚪ Сервер остановлен"
        };

        var sb = new StringBuilder();
        string? firstName = userId > 0 ? _users?.GetUser(userId)?.FirstName : null;
        sb.AppendLine(string.IsNullOrWhiteSpace(firstName) ? "👋 <b>Добро пожаловать!</b>" : $"👋 <b>Привет, {Html(firstName)}!</b>");
        sb.AppendLine();
        sb.AppendLine("🎮 <b>CraftHost</b> · выбранный сервер");
        sb.AppendLine();
        sb.AppendLine($"🏷 <b>{Html(s.ServerDisplayName)}</b>");
        sb.AppendLine(statusLine);
        sb.AppendLine($"🧩 {Html(s.CoreType.ToDisplayName())} {Html(s.MinecraftVersion)} · 👥 {await GetPlayersShortTextAsync(ct, s, manager).ConfigureAwait(false)}");
        string primary = _addresses.GetRadminAddress() ?? _addresses.GetHamachiAddress() ?? _addresses.GetCachedPublicIp();
        sb.AppendLine($"🌐 <code>{Html(primary)}:{s.Port}</code>");
        if (IsMaintenanceActive)
        {
            string untilText = MaintenanceUntil is DateTimeOffset until ? $" до {until.LocalDateTime:HH:mm}" : "";
            sb.AppendLine();
            sb.AppendLine($"🛠 <b>Техническое обслуживание</b>{untilText}");
        }
        sb.AppendLine();
        sb.Append("Выберите раздел кнопками ниже.");
        return sb.ToString();
    }

    private static string BuildMoreMenuText() =>
        "📂 <b>Дополнительные разделы</b>\n\n" +
        "Резервные копии, логи, управление игроками и банами, whitelist, планировщик, пользователи, карта и адреса.";

    private static object[][] MainMenuKeyboard() =>
    [
        [Button("📊 Статус", "status"), Button("👥 Игроки", "players"), Button("🖥 Ресурсы", "resources")],
        [Button("▶️ Запустить", "start"), Button("⏹ Остановить", "stop"), Button("🔄 Перезапустить", "restart")],
        [Button("🖥 Серверы", "srv"), Button("📣 В игру", "say"), Button("📂 Ещё", "more")],
        [Button("📢 Уведомление", "notify"), Button("⚙️ Настройки", "settings"), Button("❓ Помощь", "help")]
    ];

    private static object[][] MoreMenuKeyboard() =>
    [
        [Button("💾 Бэкапы", "backups"), Button("📜 Логи", "logs"), Button("🎮 Консоль", "console")],
        [Button("🚫 Забаненные", "bans"), Button("📋 Whitelist", "wl"), Button("🗓 Планировщик", "sch")],
        [Button("👥 Пользователи", "users"), Button("🗺 Карта", "map"), Button("🌐 Адреса", "addresses")],
        [Button("ℹ️ О сервере", "info"), Button("◀️ В меню", "menu")]
    ];

    private static object[][] UserMenuKeyboard() =>
    [
        [Button("📊 Статус", "u:status"), Button("👥 Игроки", "u:players"), Button("🌐 Адреса", "u:addresses")],
        [Button("🖥 Серверы", "u:srv"), Button("📦 Сборка", "u:pack"), Button("ℹ️ О сервере", "u:info")],
        [Button("🧪 Beta-тест", "u:beta"), Button("❓ Помощь", "u:help")]
    ];

    private static object[][] UserNavKeyboard(string refreshAction = "u:menu") =>
    [
        [Button("🔄 Обновить", refreshAction), Button("◀️ В меню", "u:menu")]
    ];

    private object[][] ServerControlKeyboard(ServerManager? manager = null, string suffix = "")
    {
        manager ??= _server;
        var rows = new List<object[]>();
        if (manager.Status is ServerStatus.Stopped or ServerStatus.Crashed)
            rows.Add([Button("▶️ Запустить", "start" + suffix)]);
        else
            rows.Add([Button("⏹ Остановить", "stop" + suffix)]);
        rows.Add([Button("🔄 Обновить", "server" + suffix), Button("◀️ В меню", "menu")]);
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

    private async Task HandlePendingInputAsync(string token, long chatId, string kind, string data, string text, CancellationToken ct)
    {
        string clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0)
        {
            await SendMessageAsync(token, chatId, "⚠️ Пустой ввод — действие отменено.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        switch (kind)
        {
            case "mnt_time":
            {
                TimeSpan? duration;
                if (int.TryParse(clean, out int minutes) && minutes > 0)
                {
                    duration = TimeSpan.FromMinutes(minutes);
                }
                else if (BanService.TryParseDuration(clean, out TimeSpan? parsed) && parsed != null)
                {
                    duration = parsed;
                }
                else
                {
                    _pendingInputs[chatId] = new PendingInput { Kind = "mnt_time" };
                    await SendMessageAsync(token, chatId,
                        "⚠️ Не удалось распознать время. Введите, например, <code>10m</code>, <code>2h</code>, <code>1d</code> или число минут.",
                        new object[][] { [Button("❌ Отмена", "mnt")] }, ct).ConfigureAwait(false);
                    return;
                }
                if (duration < TimeSpan.FromMinutes(1)) duration = TimeSpan.FromMinutes(1);
                if (duration > TimeSpan.FromDays(30)) duration = TimeSpan.FromDays(30);
                (DateTimeOffset until, int delivered, int total) = await StartMaintenanceAsync(duration.Value, ct).ConfigureAwait(false);
                string prefix = $"✅ Техническое обслуживание включено до <b>{until.LocalDateTime:dd.MM.yyyy HH:mm}</b>.\n" +
                                $"📨 Уведомление с временем и сообщением получили: <b>{delivered}</b> из {total} пользователей.";
                await ShowMaintenanceScreenAsync(token, chatId, 0, prefix, ct).ConfigureAwait(false);
                return;
            }
            case "mnt_note":
            {
                string raw = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                if (raw == "-") raw = "";
                SetMaintenanceMessage(raw);
                string prefix = raw.Length > 0 ? "✅ Сообщение к техническому обслуживанию сохранено." : "✅ Сообщение очищено — будет использован текст по умолчанию.";
                await ShowMaintenanceScreenAsync(token, chatId, 0, prefix, ct).ConfigureAwait(false);
                return;
            }
            case "notify":
                await HandleNotifyAsync(token, chatId, clean, ct).ConfigureAwait(false);
                return;
            case "ban_duration":
            {
                TimeSpan? duration;
                if (int.TryParse(clean, out int minutes) && minutes > 0)
                {
                    duration = TimeSpan.FromMinutes(minutes);
                }
                else if (BanService.TryParseDuration(clean, out TimeSpan? parsed) && parsed != null)
                {
                    duration = parsed;
                }
                else
                {
                    _pendingInputs[chatId] = new PendingInput { Kind = "ban_duration", Data = data };
                    await SendMessageAsync(token, chatId,
                        "⚠️ Не удалось распознать срок. Введите, например, <code>30m</code>, <code>2h</code>, <code>7d</code> или число минут.",
                        new object[][] { [Button("❌ Отмена", "input:cancel")] }, ct).ConfigureAwait(false);
                    return;
                }
                if (duration < TimeSpan.FromMinutes(1)) duration = TimeSpan.FromMinutes(1);
                if (duration > TimeSpan.FromDays(3650)) duration = TimeSpan.FromDays(3650);
                await ShowBanReasonPromptAsync(token, chatId, 0, data, duration, null, ct).ConfigureAwait(false);
                return;
            }
            case "ban_reason":
            {
                _banDrafts.TryRemove(chatId, out BanDraft? draft);
                if (draft == null)
                {
                    await SendMessageAsync(token, chatId, "⚠️ Заявка на бан устарела. Начните заново из карточки игрока.", BackKeyboard(), ct).ConfigureAwait(false);
                    return;
                }
                await ExecuteBanAndShowAsync(token, chatId, 0, draft.Player, clean, draft.Duration, ct).ConfigureAwait(false);
                return;
            }
            case "say":
            {
                ServerProfile? sayProfile = FindProfileById(data);
                ServerManager sayManager = GetManagerForProfile(sayProfile);
                if (sayManager.Status != ServerStatus.Running)
                {
                    await SendMessageAsync(token, chatId, "⚪ Сервер не запущен — сообщение отправить нельзя.", BackKeyboard(), ct).ConfigureAwait(false);
                    return;
                }
                if (clean.Length > 250) clean = clean[..250];
                try
                {
                    await sayManager.SendCommandAsync("say " + clean).ConfigureAwait(false);
                    string sentText = sayProfile != null && sayProfile.Id != _settingsService.Settings.ActiveProfileId
                        ? $"✅ Сообщение отправлено в чат сервера «{Html(sayProfile.Name)}»."
                        : "✅ Сообщение отправлено в чат сервера.";
                    await SendMessageAsync(token, chatId, sentText, BackKeyboard(), ct).ConfigureAwait(false);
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

}
