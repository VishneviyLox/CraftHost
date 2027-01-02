using System.Text;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
    // ---------------------------------------------------------------------
    // Уведомления
    // ---------------------------------------------------------------------

    private void OnServerStatusChanged(ServerStatusChangedEventArgs args)
    {
        if (!_acceptNotifications || args.NewStatus != ServerStatus.Running || !_telegram.NotifyStartStop) return;
        string profileId = _settingsService.Settings.ActiveProfileId;
        _ = Task.Run(() => SafeNotifyAsync(() => NotifyStartedAsync(profileId, _server)));
    }

    private void OnServerProcessExited(ServerExitEventArgs args)
    {
        if (!_acceptNotifications) return;
        string profileId = _settingsService.Settings.ActiveProfileId;
        if (args.WasRequested)
        {
            if (_telegram.NotifyStartStop) _ = Task.Run(() => SafeNotifyAsync(() => NotifyStoppedAsync(args, profileId)));
        }
        else if (_telegram.NotifyCrash)
        {
            _ = Task.Run(() => SafeNotifyAsync(() => NotifyCrashedAsync(args, profileId)));
        }
    }

    private void OnPlayerJoined(string player)
    {
        if (!_acceptNotifications || !_telegram.NotifyPlayers || _server.Status != ServerStatus.Running) return;
        _ = Task.Run(() => SafeNotifyAsync(() => NotifyPlayerAsync(player, joined: true, _settingsService.Settings.ActiveProfileId, _server)));
    }

    private void OnPlayerLeft(string player)
    {
        if (!_acceptNotifications || !_telegram.NotifyPlayers || _server.Status != ServerStatus.Running) return;
        _ = Task.Run(() => SafeNotifyAsync(() => NotifyPlayerAsync(player, joined: false, _settingsService.Settings.ActiveProfileId, _server)));
    }

    private void OnBackupCreated(BackupInfo info)
    {
        if (!_acceptNotifications || !_telegram.NotifyBackups) return;
        _ = Task.Run(() => NotifyBackupAsync(info));
    }

    private void OnSnapshotUpdated(ResourceSnapshot snapshot)
    {
        if (!_acceptNotifications || !_telegram.NotifyResourceAlerts) return;
        if (_server.Status != ServerStatus.Running || !snapshot.ServerRunning) return;

        bool cpuHigh = snapshot.CpuPercent >= _telegram.CpuAlertThreshold;
        bool ramHigh = snapshot.RamPercent >= _telegram.RamAlertThreshold;
        if (!cpuHigh && !ramHigh) return;
        if (DateTime.UtcNow - _lastResourceAlertUtc < TimeSpan.FromMinutes(Math.Max(1, _telegram.AlertCooldownMinutes))) return;
        if (Interlocked.Exchange(ref _resourceAlertInProgress, 1) != 0) return;

        _lastResourceAlertUtc = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try { await NotifyResourceAlertAsync(snapshot).ConfigureAwait(false); }
            finally { Interlocked.Exchange(ref _resourceAlertInProgress, 0); }
        });
    }

    private async Task NotifyStartedAsync(string? serverId = null, ServerManager? manager = null)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        ServerProfile? profile = _settingsService.Settings.Profiles.FirstOrDefault(p => p.Id == serverId);
        ServerSettings s = profile?.Settings ?? _settingsService.Settings.Server;
        string effectiveServerId = profile?.Id ?? serverId ?? "";
        string localIp = _addresses.GetLocalAddress();
        string publicIp = await _addresses.GetPublicIpAsync().ConfigureAwait(false) ?? localIp;
        string? radmin = _addresses.GetRadminAddress();
        string? hamachi = _addresses.GetHamachiAddress();
        // Администраторы видят полную картину (включая локальную сеть и 127.0.0.1),
        // обычные получатели уведомлений — только адреса для подключения.
        var adminSb = new StringBuilder();
        var publicSb = new StringBuilder();
        foreach (StringBuilder sb in new[] { adminSb, publicSb })
        {
            sb.AppendLine("🚀 <b>Сервер запущен!</b>");
            sb.AppendLine();
            sb.AppendLine($"🏷 <b>Название:</b> {Html(s.ServerDisplayName)}");
            sb.AppendLine($"🧩 <b>Ядро:</b> {Html(s.CoreType.ToDisplayName())} {Html(s.MinecraftVersion)}");
        }

        if (!string.IsNullOrWhiteSpace(radmin))
        {
            string radminLine = $"🌐 <b>Radmin VPN:</b> <code>{Html(radmin)}:{s.Port}</code>";
            adminSb.AppendLine(radminLine);
            adminSb.AppendLine($"🌍 <b>Публичный IP:</b> <code>{Html(publicIp)}:{s.Port}</code> (нужен проброс порта)");
            publicSb.AppendLine(radminLine);
            publicSb.AppendLine($"🌍 <b>Публичный IP:</b> <code>{Html(publicIp)}:{s.Port}</code> (нужен проброс порта)");
        }
        else
        {
            string publicLine = $"🌐 <b>Адрес для друзей:</b> <code>{Html(publicIp)}:{s.Port}</code>";
            adminSb.AppendLine(publicLine);
            publicSb.AppendLine(publicLine);
        }
        if (!string.IsNullOrWhiteSpace(hamachi))
        {
            string hamachiLine = $"🔗 <b>Hamachi:</b> <code>{Html(hamachi)}:{s.Port}</code>";
            adminSb.AppendLine(hamachiLine);
            publicSb.AppendLine(hamachiLine);
        }

        adminSb.AppendLine($"🏠 <b>Локальная сеть:</b> <code>{Html(localIp)}:{s.Port}</code>");
        adminSb.AppendLine($"💻 <b>На этом ПК:</b> <code>127.0.0.1:{s.Port}</code>");

        foreach (StringBuilder sb in new[] { adminSb, publicSb })
        {
            sb.AppendLine($"🔌 <b>Порт:</b> <code>{s.Port}</code>");
            sb.AppendLine($"👥 <b>Слоты:</b> 0/{s.MaxPlayers}");
            sb.AppendLine($"🕒 <b>Время запуска:</b> {DateTime.Now:HH:mm:ss}");
            sb.AppendLine();
            sb.Append("Приятной игры! 🎮");
        }

        await SendToAdminsOnlyAsync(_telegram.BotToken, adminSb.ToString(), serverId: effectiveServerId).ConfigureAwait(false);
        await SendToNonAdminRecipientsAsync(_telegram.BotToken, publicSb.ToString(), effectiveServerId).ConfigureAwait(false);
    }

    private async Task NotifyStoppedAsync(ServerExitEventArgs args, string? serverId = null)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        ServerProfile? profile = _settingsService.Settings.Profiles.FirstOrDefault(p => p.Id == serverId);
        string text = $"🛑 <b>Сервер остановлен</b>\n\n🏷 <b>{Html(profile?.Name ?? _settingsService.Settings.Server.ServerDisplayName)}</b>\n" +
                      $"⏱ <b>Аптайм:</b> {FormatUptime(args.Uptime)}\n" +
                      $"🔚 <b>Код выхода:</b> {args.ExitCode}\n\n" +
                      "Запустить сервер снова может администратор — из приложения CraftHost или командой в Telegram.";
        await SendToRecipientsAsync(_telegram.BotToken, text, serverId: serverId).ConfigureAwait(false);
    }

    private async Task NotifyCrashedAsync(ServerExitEventArgs args, string? serverId = null)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        string tail = args.LastLog ?? "";
        if (!string.IsNullOrWhiteSpace(tail))
        {
            string[] tailLines = tail.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            tail = string.Join("\n", tailLines.TakeLast(12));
            if (tail.Length > 1500) tail = tail[^1500..];
        }
        var sb = new StringBuilder();
        sb.AppendLine("⚠️ <b>Сервер аварийно завершился!</b>");
        sb.AppendLine();
        sb.AppendLine($"🔚 <b>Код выхода:</b> {args.ExitCode}");
        sb.AppendLine($"⏱ <b>Аптайм:</b> {FormatUptime(args.Uptime)}");
        if (!string.IsNullOrWhiteSpace(tail))
        {
            sb.AppendLine();
            sb.AppendLine("<b>Последние строки лога:</b>");
            sb.AppendLine("<pre>" + Html(tail) + "</pre>");
        }
        sb.AppendLine();
        sb.Append("Проверьте консоль в CraftHost. Сервер может перезапустить администратор.");
        string prefix = string.IsNullOrWhiteSpace(serverId) ? "" : $"🏷 <b>{Html(_settingsService.Settings.Profiles.FirstOrDefault(p => p.Id == serverId)?.Name ?? "Сервер")}</b>\n\n";
        sb.Insert(0, prefix);
        await SendToAdminsOnlyAsync(_telegram.BotToken, sb.ToString(), new object[][]
        {
            [Button("🔄 Перезапустить", "restart"), Button("📜 Логи", "logs")]
        }, serverId).ConfigureAwait(false);
        await SendToNonAdminRecipientsAsync(_telegram.BotToken, sb.ToString(), serverId).ConfigureAwait(false);
    }

    private async Task NotifyPlayerAsync(string player, bool joined, string? serverId = null, ServerManager? manager = null)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        int online = (manager ?? _server).GetPlayerCount();
        string text = joined
            ? $"➕ <b>{Html(player)}</b> подключился к серверу.\n👥 Сейчас онлайн: {online}"
            : $"➖ <b>{Html(player)}</b> покинул сервер.\n👥 Сейчас онлайн: {Math.Max(0, online)}";
        // Информация о входе/выходе игроков — только администраторам, не обычным получателям.
        await SendToAdminsOnlyAsync(_telegram.BotToken, text, serverId: serverId).ConfigureAwait(false);
    }

    private async Task NotifyBackupAsync(BackupInfo info)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        string text = $"💾 <b>Резервная копия создана</b>\n\n📦 <code>{Html(info.FileName)}</code>\n📏 Размер: {info.SizeText}";
        await SendToRecipientsAsync(_telegram.BotToken, text).ConfigureAwait(false);
    }

    private async Task NotifyResourceAlertAsync(ResourceSnapshot snapshot)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        var sb = new StringBuilder();
        sb.AppendLine("⚠️ <b>Высокая нагрузка на компьютер</b>");
        sb.AppendLine();
        sb.AppendLine($"⚙️ CPU: <b>{snapshot.CpuPercent:0}%</b> (порог {_telegram.CpuAlertThreshold}%)");
        sb.AppendLine($"🧠 RAM: <b>{snapshot.RamPercent:0}%</b> — {FormatBytes(snapshot.RamUsedBytes)} из {FormatBytes(snapshot.RamTotalBytes)}");
        if (snapshot.ServerRunning)
        {
            sb.AppendLine($"🎮 Сервер использует: CPU {snapshot.ServerCpuPercent:0.0}%, RAM {FormatBytes(snapshot.ServerMemoryBytes)}");
        }
        sb.AppendLine();
        sb.Append("Если нагрузка сохраняется, попробуйте выделить серверу меньше ОЗУ или закрыть лишние программы.");
        await SendToRecipientsAsync(_telegram.BotToken, sb.ToString()).ConfigureAwait(false);
    }

    private Task SendToAdminsOnlyAsync(string token, string text, object[][]? keyboard = null, string? serverId = null)
    {
        return SendToIdsAsync(token, FilterRecipientsForServer(GetAdminIds(), serverId), text, keyboard);
    }

    private Task SendToNonAdminRecipientsAsync(string token, string text, string? serverId = null)
    {
        // Во время технического обслуживания обычные пользователи не получают уведомлений,
        // но beta-тестеры продолжают получать служебные сообщения (сервер запущен, остановлен и т.п.).
        List<long> admins = GetAdminIds();
        List<long> recipients = IsMaintenanceActive
            ? GetBetaIds()
            : GetNotificationRecipientIds(includeAdmins: false, includeRegular: true);
        recipients = FilterRecipientsForServer(recipients.Where(id => !admins.Contains(id)), serverId);
        return SendToIdsAsync(token, recipients, text, null);
    }

    private async Task<int> SendToIdsAsync(string token, IReadOnlyCollection<long> recipientIds, string text, object[][]? keyboard)
    {
        if (string.IsNullOrWhiteSpace(token) || recipientIds.Count == 0) return 0;
        int delivered = 0;
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (long recipientId in recipientIds.Distinct())
            {
                try
                {
                    await SendMessageAsync(token, recipientId, text, keyboard, CancellationToken.None).ConfigureAwait(false);
                    delivered++;
                }
                catch (Exception ex)
                {
                    Log($"Не удалось отправить уведомление получателю {recipientId}: {Friendly(ex, token)}");
                }
            }
        }
        finally
        {
            _sendLock.Release();
        }
        return delivered;
    }

    private async Task SendToRecipientsAsync(string token, string text, object[][]? keyboard = null, string? serverId = null)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        // При техническом обслуживании — администраторы и beta-тестеры, без обычных пользователей.
        bool maintenance = IsMaintenanceActive;
        List<long> recipients = GetNotificationRecipientIds(includeAdmins: true, includeRegular: !maintenance);
        if (maintenance) recipients = recipients.Concat(GetBetaIds()).Distinct().ToList();
        recipients = FilterRecipientsForServer(recipients, serverId);
        if (recipients.Count == 0) return;
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (long recipientId in recipients)
            {
                try
                {
                    await SendMessageAsync(token, recipientId, text, keyboard, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log($"Не удалось отправить уведомление получателю {recipientId}: {Friendly(ex, token)}");
                }
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Ловит строки-маркеры от KubeJS-скрипта команды /admin send и пересылает сообщение администраторам.</summary>
    private void OnServerLogReceived(LogEntry entry)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        string message = entry.Message ?? "";
        int index = message.IndexOf(ServerCommandHelper.AdminMessageMarker, StringComparison.Ordinal);
        if (index < 0) return;
        string payload = message[(index + ServerCommandHelper.AdminMessageMarker.Length)..].Trim();
        int separator = payload.IndexOf('|');
        if (separator <= 0) return;
        string player = payload[..separator].Trim();
        string text = payload[(separator + 1)..].Trim();
        if (player.Length == 0 || text.Length == 0) return;
        _ = Task.Run(() => NotifyAdminMessageFromPlayerAsync(player, text));
    }

    private async Task NotifyAdminMessageFromPlayerAsync(string player, string text)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        if (text.Length > 1500) text = text[..1500] + "…";

        // Каждое входящее сообщение получает свой id; кнопка «Ответить» привязана именно к нему и к его отправителю.
        long id = Interlocked.Increment(ref _incomingMessageSeq);
        _incomingAdminMessages[id] = new AdminIncomingMessage(id, player, text);
        if (_incomingAdminMessages.Count > 200)
        {
            foreach (long old in _incomingAdminMessages.Keys.OrderBy(k => k).Take(_incomingAdminMessages.Count - 200).ToList())
                _incomingAdminMessages.TryRemove(old, out _);
        }

        string message =
            $"📨 <b>Сообщение от игрока</b> <b>{Html(player)}</b>\n\n{Html(text)}";
        object[][] keyboard =
        [
            [Button($"✍️ Ответить игроку {player}", $"ar:{id}")]
        ];
        await SendToAdminsOnlyAsync(_telegram.BotToken, message, keyboard).ConfigureAwait(false);
    }

    private async Task SetCommandsAsync(string token, CancellationToken ct)
    {
        object[] publicCommands =
        [
            Cmd("start", "Главное меню"),
            Cmd("status", "Статус сервера"),
            Cmd("players", "Игроки онлайн"),
            Cmd("addresses", "Адреса для подключения"),
            Cmd("info", "О сервере"),
            Cmd("help", "Помощь")
        ];
        await CallAsync(token, "setMyCommands", new { commands = publicCommands }, ct).ConfigureAwait(false);

        object[] adminCommands =
        [
            Cmd("start", "Главное меню"),
            Cmd("status", "Статус сервера"),
            Cmd("players", "Игроки онлайн и управление ими"),
            Cmd("addresses", "Адреса для подключения"),
            Cmd("info", "О сервере"),
            Cmd("startserver", "Запустить сервер"),
            Cmd("stopserver", "Остановить сервер"),
            Cmd("restart", "Перезапустить сервер"),
            Cmd("backup", "Создать резервную копию"),
            Cmd("backups", "Список резервных копий"),
            Cmd("logs", "Последние строки лога"),
            Cmd("resources", "Ресурсы компьютера"),
            Cmd("console", "Быстрые команды консоли"),
            Cmd("settings", "Уведомления и обслуживание"),
            Cmd("maintenance", "Техническое обслуживание сервера"),
            Cmd("say", "Сообщение в игровой чат"),
            Cmd("notify", "Уведомление всем в Telegram"),
            Cmd("cmd", "Команда в консоль сервера"),
            Cmd("kick", "Кикнуть игрока"),
            Cmd("ban", "Забанить игрока (срок и причина)"),
            Cmd("pardon", "Разбанить игрока"),
            Cmd("bans", "Список забаненных игроков"),
            Cmd("schedule", "Планировщик напоминаний"),
            Cmd("op", "Выдать OP"),
            Cmd("deop", "Снять OP"),
            Cmd("whitelist", "Управление whitelist"),
            Cmd("gamemode", "Сменить режим игры игроку"),
            Cmd("give", "Выдать предмет игроку"),
            Cmd("time", "Установить время суток"),
            Cmd("weather", "Установить погоду"),
            Cmd("tp", "Телепортировать игрока"),
            Cmd("msg", "Личное сообщение игроку"),
            Cmd("help", "Помощь")
        ];
        foreach (long adminId in GetAdminIds())
        {
            await CallAsync(token, "setMyCommands", new
            {
                commands = adminCommands,
                scope = new { type = "chat", chat_id = adminId }
            }, ct).ConfigureAwait(false);
        }
    }

    private static object Cmd(string command, string description) => new { command, description };
}
