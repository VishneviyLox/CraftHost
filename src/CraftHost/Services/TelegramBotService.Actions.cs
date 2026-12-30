using System.Text;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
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
}
