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
        ["weather"] = "weather clear",
        ["day"] = "time set day",
        ["seed"] = "seed",
        ["tps"] = "forge tps"
    };

    // ---------------------------------------------------------------------
    // Кнопочный интерфейс: роутер callback-кнопок
    // ---------------------------------------------------------------------

    private async Task HandleCallbackDataAsync(string token, long chatId, int messageId, string data, CancellationToken ct)
    {
        string[] parts = data.Split(':');
        string action = parts[0];

        switch (action)
        {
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
                await EditOrSendAsync(token, chatId, messageId, await BuildPlayersTextAsync(ct).ConfigureAwait(false), PlayersKeyboard(), ct).ConfigureAwait(false);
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
                await RunQuickCommandAsync(token, chatId, messageId, parts.Length > 1 ? parts[1] : "", ct).ConfigureAwait(false);
                break;

            case "addresses":
                await EditOrSendAsync(token, chatId, messageId, BuildAddressesText(), NavKeyboard(), ct).ConfigureAwait(false);
                break;

            case "info":
                await EditOrSendAsync(token, chatId, messageId, BuildInfoText(), NavKeyboard(), ct).ConfigureAwait(false);
                break;

            case "settings":
                await EditOrSendAsync(token, chatId, messageId, BuildSettingsText(), SettingsKeyboard(), ct).ConfigureAwait(false);
                break;

            case "cfg":
                await ToggleNotificationAsync(parts.Length > 1 ? parts[1] : "").ConfigureAwait(false);
                await EditOrSendAsync(token, chatId, messageId, BuildSettingsText(), SettingsKeyboard(), ct).ConfigureAwait(false);
                break;

            case "help":
                await EditOrSendAsync(token, chatId, messageId, BuildHelpText(), NavKeyboard(), ct).ConfigureAwait(false);
                break;

            default:
                await EditOrSendAsync(token, chatId, messageId, await BuildMainMenuTextAsync(ct).ConfigureAwait(false), MainMenuKeyboard(), ct).ConfigureAwait(false);
                break;
        }
    }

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

    private static object[][] MainMenuKeyboard() =>
    [
        [Button("📊 Статус", "status"), Button("🖥 Ресурсы", "resources"), Button("👥 Игроки", "players")],
        [Button("▶️ Запустить", "start"), Button("⏹ Остановить", "stop"), Button("🔄 Перезапустить", "restart")],
        [Button("💾 Бэкапы", "backups"), Button("📜 Логи", "logs"), Button("🎮 Консоль", "console")],
        [Button("🌐 Адреса", "addresses"), Button("⚙️ Настройки", "settings"), Button("ℹ️ О сервере", "info")],
        [Button("❓ Помощь", "help")]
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

    private static object[][] PlayersKeyboard() =>
    [
        [Button("🔄 Обновить", "players"), Button("◀️ В меню", "menu")]
    ];

    private static object[][] LogsKeyboard(int count) =>
    [
        [Button("🔄 Обновить", $"logs:{count}"), Button("📜 Ещё 40 строк", "logs:40")],
        [Button("◀️ В меню", "menu")]
    ];

    private static object[][] ConsoleKeyboard() =>
    [
        [Button("📋 Список игроков", "cmd:list"), Button("💾 Сохранить мир", "cmd:save")],
        [Button("✅ Перечитать whitelist", "cmd:wl"), Button("☀️ Ясная погода", "cmd:weather")],
        [Button("🕒 День", "cmd:day"), Button("🌱 Seed", "cmd:seed"), Button("⏱ TPS", "cmd:tps")],
        [Button("🔄 Обновить", "console"), Button("◀️ В меню", "menu")]
    ];

    private object[][] SettingsKeyboard() =>
    [
        [Button($"🔔 Запуск/остановка: {OnOff(_telegram.NotifyStartStop)}", "cfg:startstop")],
        [Button($"👋 Вход/выход игроков: {OnOff(_telegram.NotifyPlayers)}", "cfg:players")],
        [Button($"💥 Аварийное завершение: {OnOff(_telegram.NotifyCrash)}", "cfg:crash")],
        [Button($"💾 Резервные копии: {OnOff(_telegram.NotifyBackups)}", "cfg:backups")],
        [Button($"🔥 Высокая нагрузка: {OnOff(_telegram.NotifyResourceAlerts)}", "cfg:alerts")],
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

    private string BuildAddressesText()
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
        sb.AppendLine($"🏠 <b>Локальная сеть:</b> <code>{Html(lan)}:{s.Port}</code>");
        sb.AppendLine($"💻 <b>На этом ПК:</b> <code>127.0.0.1:{s.Port}</code>");
        sb.AppendLine($"🌍 <b>Публичный IP:</b> <code>{Html(publicIp)}:{s.Port}</code>");
        sb.AppendLine();
        sb.Append("Публичный IP работает только при проброшенном на роутере порте. Если проброса нет — друзья подключаются через Radmin VPN (вступив в вашу сеть) или Hamachi.");
        return sb.ToString().TrimEnd();
    }

    private string BuildInfoText()
    {
        ServerSettings s = _settingsService.Settings.Server;
        var sb = new StringBuilder();
        sb.AppendLine("ℹ️ <b>О сервере</b>");
        sb.AppendLine();
        sb.AppendLine($"🏷 <b>Название:</b> {Html(s.ServerDisplayName)}");
        sb.AppendLine($"🧩 <b>Ядро:</b> {Html(s.CoreType.ToDisplayName())} {Html(s.MinecraftVersion)}");
        sb.AppendLine($"🗺 <b>Мир:</b> <code>{Html(s.LevelName)}</code>");
        sb.AppendLine($"📁 <b>Папка:</b> <code>{Html(s.ServerDirectory)}</code>");
        sb.AppendLine($"🔌 <b>Порт:</b> <code>{s.Port}</code>");
        sb.AppendLine($"👥 <b>Слоты:</b> {s.MaxPlayers}");
        sb.AppendLine($"💾 <b>ОЗУ:</b> {s.MinMemoryMb}–{s.MaxMemoryMb} МБ");
        sb.AppendLine($"🔐 <b>Online-mode:</b> {(s.OnlineMode ? "включён" : "выключен")}");
        sb.AppendLine($"🎮 <b>Режим:</b> {Html(s.Gamemode)} · сложность {Html(s.Difficulty)}");
        sb.AppendLine($"👁 <b>Дистанции:</b> прорисовка {s.ViewDistance}, симуляция {s.SimulationDistance}");
        sb.AppendLine($"♻️ <b>Автоперезапуск:</b> {(s.AutoRestart ? "включён" : "выключен")}");
        sb.AppendLine($"🗄 <b>Бэкапы:</b> {(s.BackupBeforeStart ? "перед запуском" : "перед запуском выкл.")}, {(s.BackupOnStop ? "после остановки" : "после остановки выкл.")}, хранить {s.BackupRetentionCount}");
        sb.AppendLine();
        sb.Append("Настройки сервера меняются в приложении CraftHost → «Настройки».");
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

    private static string BuildHelpText() =>
        "❓ <b>Помощь</b>\n\n" +
        "<b>Кнопки</b> в меню /start полностью заменяют команды: статус, ресурсы, игроки, логи, запуск и остановка с подтверждением, перезапуск, резервные копии (создание, восстановление, удаление), быстрые команды консоли, адреса, настройки уведомлений и информация о сервере.\n\n" +
        "<b>Команды на случай, если кнопки недоступны:</b>\n" +
        "/menu — главное меню\n" +
        "/status — статус сервера\n" +
        "/startserver — запустить\n" +
        "/stopserver — остановить\n" +
        "/restart — перезапустить\n" +
        "/backup — создать резервную копию\n" +
        "/backups — список копий\n" +
        "/players — игроки онлайн\n" +
        "/logs [N] — последние N строк лога\n" +
        "/resources — ресурсы ПК\n" +
        "/addresses — адреса для подключения\n" +
        "/world — активный мир\n" +
        "/info — параметры сервера\n" +
        "/console — подсказка по консоли\n" +
        "/say &lt;текст&gt; — сообщение в чат сервера\n" +
        "/cmd &lt;команда&gt; — команда в консоль\n" +
        "/settings — уведомления\n" +
        "/id — узнать свой Telegram ID\n" +
        "/help — эта справка";

    private string BuildWorldText()
    {
        ServerSettings s = _settingsService.Settings.Server;
        string worldPath = Path.Combine(s.ServerDirectory, string.IsNullOrWhiteSpace(s.LevelName) ? "world" : s.LevelName);
        bool exists = File.Exists(Path.Combine(worldPath, "level.dat"));
        var sb = new StringBuilder();
        sb.AppendLine("🗺 <b>Активный мир</b>");
        sb.AppendLine();
        sb.AppendLine($"<b>level-name:</b> <code>{Html(s.LevelName)}</code>");
        sb.AppendLine($"<b>Папка:</b> <code>{Html(worldPath)}</code>");
        sb.AppendLine(exists ? "✅ Файл <code>level.dat</code> найден — мир существует." : "⚠️ Папка мира с <code>level.dat</code> не найдена — при запуске сервер создаст новый мир.");
        sb.AppendLine();
        sb.Append("Сменить мир можно в CraftHost → «Настройки» → «Мир (level-name)» (после перезапуска сервера).");
        return sb.ToString().TrimEnd();
    }
}
