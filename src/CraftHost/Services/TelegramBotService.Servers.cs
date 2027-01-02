using System.Text;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
    private readonly SemaphoreSlim _packBuildGate = new(1, 1);

    private ServerProfile GetSelectedProfile(long userId = 0)
    {
        var profiles = _settingsService.Settings.Profiles;
        string selectedId = userId > 0 ? GetSelectedServerId(userId) : "";
        ServerProfile? selected = !string.IsNullOrWhiteSpace(selectedId)
            ? profiles.FirstOrDefault(p => p.Id == selectedId && CanAccessProfile(p, userId, userId > 0 && IsAdmin(userId)))
            : null;
        List<ServerProfile> accessible = userId > 0 ? GetAccessibleProfiles(userId, IsAdmin(userId)) : profiles.ToList();
        return selected
            ?? accessible.FirstOrDefault(p => p.Id == _settingsService.Settings.ActiveProfileId)
            ?? accessible.FirstOrDefault()
            ?? new ServerProfile { Settings = _settingsService.Settings.Server, Name = _settingsService.Settings.Server.ServerDisplayName };
    }

    private string GetSelectedServerId(long userId)
    {
        string id = _users?.GetUser(userId)?.SelectedServerId ?? "";
        if (!string.IsNullOrWhiteSpace(id)) return id;
        return _selectedServers.TryGetValue(userId, out string? cached) ? cached : "";
    }

    private bool CanAccessProfile(ServerProfile profile, long userId, bool isAdmin)
    {
        if (isAdmin) return true;
        if (profile.MembersExplicitlyConfigured) return profile.AllowedTelegramUserIds.Contains(userId);
        // Мигрированный профиль 1.x до явного сохранения списка участников сохраняет старый публичный доступ одобренным.
        return true;
    }

    private ServerProfile? FindProfileById(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : _settingsService.Settings.Profiles.FirstOrDefault(p => p.Id == id);

    private ServerProfile? ResolveAdminActionProfile(string? explicitId, long userId)
    {
        ServerProfile? explicitProfile = FindProfileById(explicitId);
        if (explicitProfile != null) return explicitProfile;
        if (_settingsService.Settings.Profiles.Count <= 1) return null; // null = активный профиль (совместимость с legacy callback)
        ServerProfile selected = GetSelectedProfile(userId);
        return selected.Id == _settingsService.Settings.ActiveProfileId ? null : selected;
    }

    private string TargetSuffix(ServerProfile? profile) =>
        profile == null || profile.Id == _settingsService.Settings.ActiveProfileId ? "" : ":" + profile.Id;

    private List<ServerProfile> GetAccessibleProfiles(long userId, bool isAdmin)
    {
        List<ServerProfile> fromProfiles = _settingsService.Settings.Profiles.Where(p => CanAccessProfile(p, userId, isAdmin)).ToList();
        if (fromProfiles.Count > 0 || _settingsService.Settings.Profiles.Count > 0) return fromProfiles;
        // Режим совместимости: сервер описан напрямую в Settings.Server без записи в Profiles (тесты/ранние конфиги 1.x).
        return new List<ServerProfile>
        {
            new() { Id = _settingsService.Settings.ActiveProfileId, Name = _settingsService.Settings.Server.ServerDisplayName, Settings = _settingsService.Settings.Server, MembersExplicitlyConfigured = false }
        };
    }

    private ServerManager GetManagerForProfile(ServerProfile? profile) =>
        profile == null || profile.Id == _settingsService.Settings.ActiveProfileId || _runtimes == null
            ? _server
            : _runtimes.GetManager(profile.Id);

    private void OnSecondaryRuntimeCreated(string profileId, ServerManager manager)
    {
        Action<ServerStatusChangedEventArgs> onStatus = args =>
        {
            if (!_acceptNotifications || args.NewStatus != ServerStatus.Running || !_telegram.NotifyStartStop) return;
            _ = Task.Run(() => SafeNotifyAsync(() => NotifyStartedAsync(profileId, manager)));
        };
        Action<ServerExitEventArgs> onExit = args =>
        {
            if (!_acceptNotifications) return;
            if (args.WasRequested && _telegram.NotifyStartStop)
                _ = Task.Run(() => SafeNotifyAsync(() => NotifyStoppedAsync(args, profileId)));
            else if (!args.WasRequested && _telegram.NotifyCrash)
                _ = Task.Run(() => SafeNotifyAsync(() => NotifyCrashedAsync(args, profileId)));
        };
        Action<string> onJoin = player =>
        {
            if (_acceptNotifications && _telegram.NotifyPlayers && manager.Status == ServerStatus.Running)
                _ = Task.Run(() => SafeNotifyAsync(() => NotifyPlayerAsync(player, true, profileId, manager)));
        };
        Action<string> onLeave = player =>
        {
            if (_acceptNotifications && _telegram.NotifyPlayers && manager.Status == ServerStatus.Running)
                _ = Task.Run(() => SafeNotifyAsync(() => NotifyPlayerAsync(player, false, profileId, manager)));
        };
        manager.StatusChanged += onStatus;
        manager.ProcessExited += onExit;
        manager.PlayerJoined += onJoin;
        manager.PlayerLeft += onLeave;
        _secondarySubscriptions.Add((manager, onStatus, onExit, onJoin, onLeave));
    }

    private async Task SafeNotifyAsync(Func<Task> action)
    {
        try { await action().ConfigureAwait(false); }
        catch (Exception ex) { Log("Ошибка отправки уведомления: " + Friendly(ex, _telegram.BotToken)); }
    }

    /// <summary>Фильтр по подписке, а не по открытому в данный момент экрану бота: админ получает все серверы, игрок — только списки своих серверов.</summary>
    private List<long> FilterRecipientsForServer(IEnumerable<long> ids, string? serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId)) return ids.Distinct().ToList();
        ServerProfile? profile = _settingsService.Settings.Profiles.FirstOrDefault(p => p.Id == serverId);
        if (profile == null) return ids.Distinct().ToList();
        bool explicitMembers = profile.MembersExplicitlyConfigured || profile.AllowedTelegramUserIds.Count > 0;
        return ids.Distinct().Where(id =>
        {
            if (IsAdmin(id)) return true; // администраторы получают уведомления всех серверов независимо от выбранного экрана
            if (!explicitMembers) return true; // legacy-профиль без явного списка
            return profile.AllowedTelegramUserIds.Contains(id);
        }).ToList();
    }

    private async Task ShowServerPickerAsync(string token, long chatId, long fromId, int messageId, bool isAdmin, CancellationToken ct)
    {
        List<ServerProfile> profiles = GetAccessibleProfiles(fromId, isAdmin);
        string selectedId = GetSelectedProfile(fromId).Id;
        var sb = new StringBuilder();
        sb.AppendLine(isAdmin ? "🖥 <b>Серверы — выбор для управления</b>" : "🖥 <b>Ваши серверы</b>");
        sb.AppendLine();
        sb.AppendLine(isAdmin
            ? "Выберите сервер, чтобы управлять им и писать в его чат. Уведомления о всех серверах вы получаете как администратор."
            : "Откройте сервер, чтобы посмотреть его статус, адрес или скачать сборку. Уведомления зависят от того, в списках каких серверов вы состоите.");
        sb.AppendLine();
        foreach (ServerProfile p in profiles)
        {
            ServerStatus st = GetManagerForProfile(p).Status;
            string dot = st == ServerStatus.Running ? "🟢" : st is ServerStatus.Starting or ServerStatus.Stopping ? "🟡" : "⚪";
            string mark = p.Id == selectedId ? " ✅" : "";
            sb.AppendLine($"{dot} {Html(p.Icon)} <b>{Html(p.Name)}</b>{mark} — порт {p.Settings.Port}");
        }

        var rows = new List<object[]>();
        foreach (ServerProfile p in profiles.Take(20))
        {
            if (isAdmin)
            {
                rows.Add([
                    Button("🛠 " + ShortButtonLabel(p.Name), $"u:srv:{p.Id}"),
                    Button("▶️ Запустить", $"srvstart:{p.Id}")
                ]);
            }
            else
            {
                rows.Add([Button($"{p.Icon} {ShortButtonLabel(p.Name)}", $"u:srv:{p.Id}")]);
            }
        }
        rows.Add([Button("◀️ В меню", isAdmin ? "menu" : "u:menu")]);
        string text = sb.ToString();
        if (messageId > 0) await EditOrSendAsync(token, chatId, messageId, text, rows.ToArray(), ct).ConfigureAwait(false);
        else await SendMessageAsync(token, chatId, text, rows.ToArray(), ct).ConfigureAwait(false);
    }

    private static string ShortButtonLabel(string value) =>
        value.Length <= 24 ? value : value[..23] + "…";

    private async Task SelectServerInBotAsync(string token, long chatId, long fromId, int messageId, string profileId, bool isAdmin, CancellationToken ct)
    {
        ServerProfile? profile = GetAccessibleProfiles(fromId, isAdmin).FirstOrDefault(p => p.Id == profileId);
        if (profile == null)
        {
            await SendMessageAsync(token, chatId, "⛔ У вас нет доступа к этому серверу. Выберите другой сервер.", null, ct).ConfigureAwait(false);
            return;
        }
        _selectedServers[fromId] = profile.Id;
        _users?.SelectServer(fromId, profile.Id);
        // Сразу открываем меню нужной роли — никакого лишнего промежуточного экрана и никакого u:menu для администратора.
        string targetText = isAdmin
            ? $"✅ Выбран сервер <b>{Html(profile.Name)}</b> для управления.\n\n" + await BuildMainMenuTextAsync(ct, fromId).ConfigureAwait(false)
            : $"✅ Открыт сервер <b>{Html(profile.Name)}</b>.\n\n" + await BuildUserMenuTextAsync(ct, fromId).ConfigureAwait(false);
        object[][] keyboard = isAdmin ? MainMenuKeyboard() : UserMenuKeyboard();
        if (messageId > 0) await EditOrSendAsync(token, chatId, messageId, targetText, keyboard, ct).ConfigureAwait(false);
        else await SendMessageAsync(token, chatId, targetText, keyboard, ct).ConfigureAwait(false);
    }

    private async Task ShowModpackScreenAsync(string token, long chatId, long fromId, int messageId, CancellationToken ct)
    {
        ServerProfile profile = GetSelectedProfile(fromId);
        ModpackSourceSettings m = profile.Modpack;
        string version = string.IsNullOrWhiteSpace(m.InstalledTag) ? "не указана" : m.InstalledTag;
        string source = string.IsNullOrWhiteSpace(m.GitHubUrl) ? "локальная папка сервера" : m.GitHubUrl;
        var sb = new StringBuilder();
        sb.AppendLine("📦 <b>Сборка сервера</b>");
        sb.AppendLine();
        sb.AppendLine($"🏷 Сервер: <b>{Html(profile.Name)}</b>");
        sb.AppendLine($"🧩 Версия сборки: <code>{Html(version)}</code>");
        if (m.UpdateAvailable && !string.IsNullOrWhiteSpace(m.LatestTag))
            sb.AppendLine($"🆕 Доступна новая версия: <b>{Html(m.LatestTag)}</b> — попросите администратора обновить сервер.");
        sb.AppendLine($"🔗 Источник: {Html(source)}");
        sb.AppendLine();
        sb.Append("Нажмите кнопку ниже, и я пришлю ZIP-архив с актуальными модами, конфигами и инструкцией. Файл не отправляется другим игрокам без их запроса.");
        var rows = new object[][]
        {
            [Button("📥 Скачать архив сборки", "u:pack:send")],
            [Button("📊 Статус сервера", "u:status"), Button("◀️ В меню", "u:menu")]
        };
        await EditOrSendAsync(token, chatId, messageId, sb.ToString(), rows, ct).ConfigureAwait(false);
    }

    private async Task SendModpackArchiveToRequesterAsync(string token, long chatId, long fromId, CancellationToken ct)
    {
        ServerProfile profile = GetSelectedProfile(fromId);
        await SendMessageAsync(token, chatId, $"⏳ Собираю актуальный архив для «{Html(profile.Name)}» — обычно это занимает до минуты…", null, ct).ConfigureAwait(false);
        try
        {
            string path;
            await _packBuildGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ModpackService service = _modpacks ?? new ModpackService();
                path = await Task.Run(() => service.ExportClientPack(profile.Settings), ct).ConfigureAwait(false);
            }
            finally { _packBuildGate.Release(); }

            var info = new FileInfo(path);
            string caption = $"📦 Сборка «{profile.Name}» · версия {(string.IsNullOrWhiteSpace(profile.Modpack.InstalledTag) ? profile.Settings.MinecraftVersion : profile.Modpack.InstalledTag)}\n" +
                             "Распакуйте архив в папку вашей сборки (.minecraft или папку лаунчера), предварительно закрыв игру.";
            await SendDocumentAsync(token, chatId, path, caption, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            string github = string.IsNullOrWhiteSpace(profile.Modpack.GitHubUrl) ? "" :
                $"\n\nТакже архив можно скачать со страницы сборки: {Html(profile.Modpack.GitHubUrl)}";
            await SendMessageAsync(token, chatId, "⚠️ Не удалось отправить архив через Telegram: " + Html(ex.Message) + github,
                new object[][] { [Button("📦 Открыть страницу сборки", "u:pack")] }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Выгружает клиентский архив из приложения подписчикам выбранного сервера (не других серверов).</summary>
    public async Task<int> PublishModpackToServerAsync(string profileId, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_telegram.BotToken) || !_telegram.Enabled)
            throw new InvalidOperationException("Сначала включите и сохраните Telegram-бота в разделе «Telegram-бот».");
        ServerProfile profile = _settingsService.Settings.Profiles.FirstOrDefault(p => p.Id == profileId)
            ?? throw new InvalidOperationException("Сервер не найден.");
        progress?.Report("Упаковка модов и конфигов…");
        ModpackService service = _modpacks ?? new ModpackService();
        string path = await Task.Run(() => service.ExportClientPack(profile.Settings), ct).ConfigureAwait(false);
        var ids = new List<long>();
        foreach (long id in GetNotificationRecipientIds(includeAdmins: true, includeRegular: true))
        {
            string selected = GetSelectedServerId(id);
            if (!CanAccessProfile(profile, id, IsAdmin(id))) continue;
            if (selected == profile.Id || (string.IsNullOrWhiteSpace(selected) && profile.Id == _settingsService.Settings.ActiveProfileId))
                ids.Add(id);
        }
        ids = ids.Distinct().ToList();
        if (ids.Count == 0) throw new InvalidOperationException("У этого сервера пока нет получателей уведомлений. Игрок должен выбрать сервер в боте.");

        string caption = $"📦 Обновление сборки «{profile.Name}» ({profile.Modpack.InstalledTag})\n" +
                         "Закройте Minecraft и распакуйте содержимое архива в папку вашей сборки с заменой файлов.";
        int sent = 0;
        foreach (long id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await SendDocumentAsync(_telegram.BotToken, id, path, caption, ct).ConfigureAwait(false);
                sent++;
                progress?.Report($"Отправлено: {sent} из {ids.Count}");
            }
            catch (Exception ex)
            {
                Log($"Не удалось отправить архив сборки пользователю {id}: {Friendly(ex, _telegram.BotToken)}");
            }
        }
        return sent;
    }
}
