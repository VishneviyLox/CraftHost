using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed class TelegramApiException : Exception
{
    public int ErrorCode { get; }

    public TelegramApiException(string description, int errorCode)
        : base(description)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// Telegram-бот на Bot API (long polling) без сторонних библиотек.
/// Работает, пока запущено приложение CraftHost (в том числе свёрнутое в трей).
/// </summary>
public sealed partial class TelegramBotService : IDisposable
{
    private const string DefaultApiBase = "https://api.telegram.org/bot";

    private readonly SettingsService _settingsService;
    private readonly ServerManager _server;
    private readonly SystemMonitorService _monitor;
    private readonly BackupService _backupService;
    private readonly NetworkAddressResolver _addresses;
    private readonly AppLog _appLog;
    private readonly BanService? _bans;
    private readonly TelegramUserStore? _users;
    private readonly ServerRuntimeRegistry? _runtimes;
    private readonly ModpackService? _modpacks;
    private readonly ConcurrentDictionary<long, string> _selectedServers = new();
    private readonly List<(ServerManager Manager, Action<ServerStatusChangedEventArgs> Status, Action<ServerExitEventArgs> Exit, Action<string> Join, Action<string> Leave)> _secondarySubscriptions = new();
    private BlueMapService? _blueMap;
    private SchedulerService? _scheduler;
    private readonly string _apiBase;
    private readonly ConcurrentDictionary<long, ScheduleDraft> _scheduleDrafts = new();
    private readonly ConcurrentDictionary<long, PendingInput> _pendingInputs = new();
    private readonly ConcurrentDictionary<long, BanDraft> _banDrafts = new();

    private sealed class PendingInput
    {
        public string Kind { get; init; } = "";
        public string Data { get; init; } = "";
    }

    private sealed class BanDraft
    {
        public string Player { get; init; } = "";
        public TimeSpan? Duration { get; init; }
    }

    private sealed class ScheduleDraft
    {
        public string Text { get; set; } = "";
        public bool ToMinecraft { get; set; } = true;
        public bool ToTelegram { get; set; } = true;
        public DateTimeOffset? SendAt { get; set; }
        public bool AwaitingText { get; set; }
        public bool AwaitingTime { get; set; }
    }
    private HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private static readonly MinecraftPingService SharedPingService = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private readonly object _maintenanceSync = new();
    private readonly Timer _maintenanceTimer;
    private int _maintenanceCheckInProgress;

    private TelegramSettings _telegram = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private BotStatus _status = BotStatus.Disabled;
    private string _statusDetail = "Включите бота и сохраните настройки — CraftHost подключится к Telegram";
    private string? _botUsername;
    private long _offset;
    private DateTime _lastResourceAlertUtc = DateTime.MinValue;
    private int _resourceAlertInProgress;
    private volatile bool _acceptNotifications;
    private bool _disposed;

    // Сообщения игроков из /admin send: id сообщения → игрок (для кнопки «Ответить»).
    private readonly ConcurrentDictionary<long, AdminIncomingMessage> _incomingAdminMessages = new();
    private long _incomingMessageSeq;
    // Ожидающий ответ администратора: чат → игрок. Ключ — чат, поэтому у каждого администратора свой независимый ответ.
    private readonly ConcurrentDictionary<long, AdminPendingReply> _pendingReplies = new();

    private sealed record AdminIncomingMessage(long Id, string Player, string Text);
    private sealed record AdminPendingReply(string Player, long Token);

    public BotStatus Status => _status;
    public string StatusDetail => _statusDetail;
    public string? BotUsername => _botUsername;

    public event Action<BotStatus, string>? StatusChanged;
    public event Action<string>? BotLog;
    public event Action? MaintenanceChanged;

    public TelegramBotService(
        SettingsService settingsService,
        ServerManager server,
        SystemMonitorService monitor,
        BackupService backupService,
        NetworkAddressResolver addresses,
        AppLog appLog,
        string apiBase = DefaultApiBase,
        BanService? bans = null,
        TelegramUserStore? users = null,
        ServerRuntimeRegistry? runtimes = null,
        ModpackService? modpacks = null)
    {
        _settingsService = settingsService;
        _runtimes = runtimes;
        _modpacks = modpacks;
        _server = server;
        _monitor = monitor;
        _backupService = backupService;
        _addresses = addresses;
        _appLog = appLog;
        _bans = bans;
        _users = users;
        // Telegram ожидает путь /bot<token>/<method> без слэша между "bot" и токеном.
        _apiBase = apiBase.TrimEnd('/');

        _server.StatusChanged += OnServerStatusChanged;
        _server.ProcessExited += OnServerProcessExited;
        _server.PlayerJoined += OnPlayerJoined;
        _server.PlayerLeft += OnPlayerLeft;
        _server.LogReceived += OnServerLogReceived;
        _backupService.BackupCreated += OnBackupCreated;
        _monitor.SnapshotUpdated += OnSnapshotUpdated;
        if (_runtimes != null) _runtimes.RuntimeCreated += OnSecondaryRuntimeCreated;
        _maintenanceTimer = new Timer(_ => _ = CheckMaintenanceExpiryAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Применяет настройки: перезапускает long polling при необходимости.</summary>
    public async Task ApplyAsync(TelegramSettings settings)
    {
        await _applyGate.WaitAsync().ConfigureAwait(false);
        try
        {
        TelegramSettings clone = Clone(settings);
        await StopLoopInternalAsync().ConfigureAwait(false);
        // Не меняем HttpClient посреди отправки уведомления: иначе Dispose() обрывает запрос и уведомление остановки теряется.
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            HttpClient newHttp = CreateHttpClient(clone);
            HttpClient oldHttp = _http;
            _http = newHttp;
            _telegram = clone;
            _acceptNotifications = clone.Enabled && !string.IsNullOrWhiteSpace(clone.BotToken);
            oldHttp.Dispose();
        }
        finally { _sendLock.Release(); }
        _botUsername = null;
        _lastResourceAlertUtc = DateTime.MinValue;

        if (!_telegram.Enabled)
        {
            SetStatus(BotStatus.Disabled, "Включите бота и сохраните настройки — CraftHost подключится к Telegram");
            Log("Telegram-бот выключен.");
            return;
        }
        if (string.IsNullOrWhiteSpace(_telegram.BotToken))
        {
            _acceptNotifications = false;
            SetStatus(BotStatus.Error, "Не указан токен бота");
            Log("Не указан токен Telegram-бота.");
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(_telegram.BotToken, token), token);
        }
        finally { _applyGate.Release(); }
    }

    public async Task StopAsync()
    {
        _acceptNotifications = false;
        await StopLoopInternalAsync().ConfigureAwait(false);
        SetStatus(BotStatus.Disabled, "Бот остановлен");
        Log("Telegram-бот остановлен.");
    }

    private async Task StopLoopInternalAsync()
    {
        CancellationTokenSource? cts = _cts;
        Task? loop = _loopTask;
        _cts = null;
        _loopTask = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (loop != null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        }
        cts?.Dispose();
    }

    public async Task<BotIdentity> TestConnectionAsync(string token, TelegramSettings? proxySettings = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Введите токен бота.");
        if (proxySettings == null)
        {
            return await GetMeAsync(token.Trim(), cancellationToken).ConfigureAwait(false);
        }
        using HttpClient testClient = CreateHttpClient(proxySettings);
        return await GetMeAsync(token.Trim(), cancellationToken, testClient).ConfigureAwait(false);
    }

    private async Task<BotIdentity> GetMeAsync(string token, CancellationToken ct, HttpClient? http = null)
    {
        JsonElement result = await CallAsync(token, "getMe", null, ct, http).ConfigureAwait(false);
        long id = result.TryGetProperty("id", out JsonElement idEl) ? idEl.GetInt64() : 0;
        string username = result.TryGetProperty("username", out JsonElement u) ? u.GetString() ?? "" : "";
        string? firstName = result.TryGetProperty("first_name", out JsonElement f) ? f.GetString() : null;
        return new BotIdentity(id, username, firstName);
    }

    private async Task RunLoopAsync(string token, CancellationToken ct)
    {
        SetStatus(BotStatus.Connecting, "Подключение к Telegram…");
        bool connected = false;
        int backoffSeconds = 3;

        while (!ct.IsCancellationRequested && !connected)
        {
            try
            {
                BotIdentity me = await GetMeAsync(token, ct).ConfigureAwait(false);
                _botUsername = me.Username;
                connected = true;
                SetStatus(BotStatus.Running, $"@{me.Username} на связи");
                Log($"Бот @{me.Username} подключён и ожидает команды.");
                _appLog.Write($"Telegram-бот @{me.Username} подключён.");
                try { await SetCommandsAsync(token, ct).ConfigureAwait(false); }
                catch (Exception ex) { Log("Не удалось обновить список команд Telegram: " + Friendly(ex, token)); }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (TelegramApiException ex) when (ex.ErrorCode is 401 or 404)
            {
                SetStatus(BotStatus.Error, "Неверный токен бота");
                Log("Telegram отклонил токен (Unauthorized). Проверьте токен в @BotFather.");
                _acceptNotifications = false;
                return;
            }
            catch (TelegramApiException ex)
            {
                SetStatus(BotStatus.Error, $"Ошибка Telegram: {ex.Message}");
                Log($"Не удалось подключиться: {ex.Message}. Повтор через {backoffSeconds} с.");
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                backoffSeconds = Math.Min(30, backoffSeconds * 2);
            }
            catch (Exception ex)
            {
                SetStatus(BotStatus.Error, "Нет связи с Telegram. Повтор…");
                Log($"Нет связи с Telegram: {Friendly(ex, token)}. Повтор через {backoffSeconds} с.");
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                backoffSeconds = Math.Min(30, backoffSeconds * 2);
            }
        }

        if (!connected) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                JsonElement updates = await CallAsync(token, "getUpdates", new
                {
                    offset = _offset,
                    timeout = 25,
                    allowed_updates = new[] { "message", "callback_query" }
                }, ct).ConfigureAwait(false);

                if (updates.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement update in updates.EnumerateArray())
                    {
                        if (update.TryGetProperty("update_id", out JsonElement updateId) && updateId.TryGetInt64(out long id))
                        {
                            _offset = Math.Max(_offset, id + 1);
                        }
                        try
                        {
                            await HandleUpdateAsync(token, update, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            Log("Ошибка обработки команды: " + Friendly(ex, token));
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (TelegramApiException ex) when (ex.ErrorCode == 401)
            {
                _acceptNotifications = false;
                SetStatus(BotStatus.Error, "Неверный токен бота");
                Log("Telegram отклонил токен (Unauthorized).");
                break;
            }
            catch (TelegramApiException ex) when (ex.ErrorCode == 409)
            {
                SetStatus(BotStatus.Error, "Конфликт getUpdates: webhook или второй экземпляр бота");
                Log("Telegram вернул 409 Conflict: у бота установлен webhook или тот же токен используется в другом приложении.");
                try { await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                SetStatus(BotStatus.Running, $"@{_botUsername} на связи");
            }
            catch (Exception ex)
            {
                Log("Ошибка получения обновлений: " + Friendly(ex, token) + ". Повтор через 5 с.");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    // ---------------------------------------------------------------------
    // Обработка сообщений и inline-кнопок
    // ---------------------------------------------------------------------

    private async Task HandleUpdateAsync(string token, JsonElement update, CancellationToken ct)
    {
        if (update.TryGetProperty("callback_query", out JsonElement callback))
        {
            await HandleCallbackAsync(token, callback, ct).ConfigureAwait(false);
        }
        else if (update.TryGetProperty("message", out JsonElement message))
        {
            await HandleMessageAsync(token, message, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleMessageAsync(string token, JsonElement message, CancellationToken ct)
    {
        if (!message.TryGetProperty("chat", out JsonElement chat) || !chat.TryGetProperty("id", out JsonElement chatIdEl)) return;
        if (!message.TryGetProperty("from", out JsonElement from) || !from.TryGetProperty("id", out JsonElement fromIdEl)) return;
        if (!message.TryGetProperty("text", out JsonElement textEl)) return;

        long chatId = chatIdEl.GetInt64();
        long fromId = fromIdEl.GetInt64();
        string text = (textEl.GetString() ?? "").Trim();
        if (text.Length == 0) return;

        if (!await CheckUserAccessAsync(token, chatId, from, fromId, ct).ConfigureAwait(false)) return;
        bool isAdmin = IsAdmin(fromId);

        // Кнопки постоянной клавиатуры внизу экрана приходят как обычный текст.
        if (!text.StartsWith('/'))
        {
            if (IsReplyKeyboardButton(text))
            {
                _pendingInputs.TryRemove(chatId, out _);
                _scheduleDrafts.TryRemove(chatId, out _);
                _banDrafts.TryRemove(chatId, out _);
            }
            // Ожидание текста для кнопочных действий (сообщение в игру, команда консоли, whitelist).
            if (isAdmin && !IsReplyKeyboardButton(text) && _pendingInputs.TryRemove(chatId, out PendingInput? pendingInput))
            {
                await HandlePendingInputAsync(token, chatId, pendingInput.Kind, pendingInput.Data, text, ct).ConfigureAwait(false);
                return;
            }
            // Если администратор вводит текст напоминания или своё время для планировщика — обрабатываем его.
            if (isAdmin && !IsReplyKeyboardButton(text) && _scheduleDrafts.TryGetValue(chatId, out ScheduleDraft? scheduleDraft) &&
                (scheduleDraft.AwaitingText || scheduleDraft.AwaitingTime))
            {
                await HandleScheduleDraftTextAsync(token, chatId, scheduleDraft, text, ct).ConfigureAwait(false);
                return;
            }
            // Если администратор выбрал «Ответить игроку» под сообщением, следующий текст уходит этому игроку.
            // Нажатие кнопки меню отменяет ожидающий ответ, чтобы сообщение не улетело игроку по ошибке.
            if (isAdmin && _pendingReplies.TryRemove(chatId, out AdminPendingReply? pending) && !IsReplyKeyboardButton(text))
            {
                await SendReplyToPlayerAsync(token, chatId, pending, text, ct).ConfigureAwait(false);
                return;
            }
            await HandleTextButtonAsync(token, chatId, fromId, text, ct).ConfigureAwait(false);
            return;
        }

        int space = text.IndexOfAny([' ', '\n', '\t']);
        string command = (space < 0 ? text : text[..space]).ToLowerInvariant();
        string arguments = space < 0 ? "" : text[(space + 1)..].Trim();
        int at = command.IndexOf('@');
        if (at > 0) command = command[..at];

        // Любая слэш-команда отменяет ожидающий ввод текста (сообщение в игру, уведомление, причина бана и т.п.).
        _pendingInputs.TryRemove(chatId, out _);
        _banDrafts.TryRemove(chatId, out _);
        _pendingReplies.TryRemove(chatId, out _);
        _scheduleDrafts.TryRemove(chatId, out _);

        if (command == "/id")
        {
            await SendMessageAsync(token, chatId,
                $"🆔 Ваш Telegram ID: <code>{fromId}</code>\nID этого чата: <code>{chatId}</code>\n\n" +
                "Передайте ID администратору сервера, чтобы получать уведомления.",
                null, ct).ConfigureAwait(false);
            return;
        }

        // Публичные команды: доступны всем, но обычные пользователи видят только публичную информацию.
        switch (command)
        {
            case "/start":
            case "/menu":
                if (isAdmin)
                {
                    await SendMenuAsync(token, chatId, ct, fromId).ConfigureAwait(false);
                }
                else if (GetAccessibleProfiles(fromId, false).Count > 1 && string.IsNullOrWhiteSpace(GetSelectedServerId(fromId)))
                {
                    await ShowServerPickerAsync(token, chatId, fromId, 0, isAdmin: false, ct).ConfigureAwait(false);
                }
                else
                {
                    await SendUserMenuAsync(token, chatId, ct, fromId).ConfigureAwait(false);
                }
                return;
            case "/help":
                await SendMessageAsync(token, chatId, BuildHelpText(isAdmin), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "/status":
                await SendMessageAsync(token, chatId,
                    await BuildStatusTextAsync(ct, isAdmin, GetSelectedProfile(fromId)).ConfigureAwait(false) + (isAdmin ? "\n\nВыберите действие:" : ""),
                    isAdmin ? ServerControlKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "/players":
                await SendMessageAsync(token, chatId, await BuildPlayersTextAsync(ct).ConfigureAwait(false),
                    isAdmin ? BuildPlayersAdminKeyboard(await GetOnlinePlayerNamesAsync(ct).ConfigureAwait(false)) : UserNavKeyboard("u:players"), ct).ConfigureAwait(false);
                return;
            case "/address":
            case "/addresses":
            case "/ip":
                await SendMessageAsync(token, chatId, BuildAddressesText(isAdmin, GetSelectedProfile(fromId)), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "/world":
                await SendMessageAsync(token, chatId, BuildWorldText(isAdmin), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "/info":
            case "/about":
                await SendMessageAsync(token, chatId, BuildInfoText(isAdmin), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
        }

        if (!isAdmin)
        {
            await SendAccessDeniedAsync(token, chatId, fromId, ct).ConfigureAwait(false);
            return;
        }

        switch (command)
        {
            case "/resources":
            case "/health":
                await SendMessageAsync(token, chatId, BuildResourcesText(), MonitorKeyboard(), ct).ConfigureAwait(false);
                break;
            case "/logs":
            {
                int count = ParseLogCount(arguments);
                await SendMessageAsync(token, chatId, BuildLogsText(count), LogsKeyboard(count), ct).ConfigureAwait(false);
                break;
            }
            case "/backups":
            {
                IReadOnlyList<BackupInfo> backups = GetBackups();
                await SendMessageAsync(token, chatId, BuildBackupsText(backups), BuildBackupsKeyboard(backups), ct).ConfigureAwait(false);
                break;
            }
            case "/backup":
                await HandleBackupAsync(token, chatId, ct).ConfigureAwait(false);
                break;
            case "/startserver":
                await HandleStartAsync(token, chatId, ct).ConfigureAwait(false);
                break;
            case "/stopserver":
                await HandleStopAsync(token, chatId, ct).ConfigureAwait(false);
                break;
            case "/restart":
                await HandleRestartAsync(token, chatId, ct).ConfigureAwait(false);
                break;
            case "/console":
                await SendMessageAsync(token, chatId, BuildConsoleText(), ConsoleKeyboard(), ct).ConfigureAwait(false);
                break;
            case "/settings":
                await SendMessageAsync(token, chatId, BuildSettingsText(), SettingsKeyboard(), ct).ConfigureAwait(false);
                break;
            case "/maintenance":
            case "/maint":
                await HandleMaintenanceCommandAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/say":
            case "/broadcast":
                await HandleSayAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/notify":
            case "/announce":
                await HandleNotifyAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/cmd":
                await HandleConsoleCommandAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/save":
                await HandleConsoleCommandAsync(token, chatId, "save-all", ct).ConfigureAwait(false);
                break;
            case "/cancel":
                _pendingReplies.TryRemove(chatId, out _);
                _pendingInputs.TryRemove(chatId, out _);
                _scheduleDrafts.TryRemove(chatId, out _);
                _banDrafts.TryRemove(chatId, out _);
                await SendMessageAsync(token, chatId, "❌ Действие отменено.", null, ct).ConfigureAwait(false);
                break;
            case "/kick":
                await HandlePlayerCommandAsync(token, chatId, arguments, PlayerCommand.Kick, ct).ConfigureAwait(false);
                break;
            case "/ban":
                await HandlePlayerCommandAsync(token, chatId, arguments, PlayerCommand.Ban, ct).ConfigureAwait(false);
                break;
            case "/pardon":
            case "/unban":
                await HandlePlayerCommandAsync(token, chatId, arguments, PlayerCommand.Pardon, ct).ConfigureAwait(false);
                break;
            case "/bans":
            case "/banned":
                await ShowBansAsync(token, chatId, 0, null, ct).ConfigureAwait(false);
                break;
            case "/schedule":
            case "/tasks":
            case "/reminders":
                await ShowSchedulerAsync(token, chatId, 0, null, ct).ConfigureAwait(false);
                break;
            case "/users":
            case "/userlist":
                await ShowUsersAsync(token, chatId, 0, null, ct).ConfigureAwait(false);
                break;
            case "/op":
                await HandlePlayerCommandAsync(token, chatId, arguments, PlayerCommand.Op, ct).ConfigureAwait(false);
                break;
            case "/deop":
                await HandlePlayerCommandAsync(token, chatId, arguments, PlayerCommand.Deop, ct).ConfigureAwait(false);
                break;
            case "/whitelist":
            case "/wl":
                await HandleWhitelistAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/gamemode":
            case "/gm":
                await HandleGameModeAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/give":
                await HandleGiveAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/time":
                await HandleTimeAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/weather":
                await HandleWeatherAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/tp":
            case "/teleport":
                await HandleTeleportAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/msg":
            case "/tell":
            case "/w":
                await HandleMsgAsync(token, chatId, arguments, ct).ConfigureAwait(false);
                break;
            case "/list":
                await SendMessageAsync(token, chatId, await BuildPlayersTextAsync(ct).ConfigureAwait(false),
                    BuildPlayersAdminKeyboard(await GetOnlinePlayerNamesAsync(ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
                break;
            default:
                await SendMessageAsync(token, chatId,
                    "🤔 Неизвестная команда. Откройте меню кнопкой ниже или посмотрите /help.",
                    MainMenuKeyboard(), ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleCallbackAsync(string token, JsonElement callback, CancellationToken ct)
    {
        if (!callback.TryGetProperty("id", out JsonElement callbackIdEl)) return;
        string callbackId = callbackIdEl.GetString() ?? "";
        string data = callback.TryGetProperty("data", out JsonElement dataEl) ? dataEl.GetString() ?? "" : "";
        if (!callback.TryGetProperty("from", out JsonElement from) || !from.TryGetProperty("id", out JsonElement fromIdEl)) return;
        long fromId = fromIdEl.GetInt64();

        if (!callback.TryGetProperty("message", out JsonElement message) ||
            !message.TryGetProperty("chat", out JsonElement chat) || !chat.TryGetProperty("id", out JsonElement chatIdEl))
        {
            await AnswerCallbackAsync(token, callbackId, "", ct).ConfigureAwait(false);
            return;
        }

        long chatId = chatIdEl.GetInt64();
        int messageId = message.TryGetProperty("message_id", out JsonElement mid) ? mid.GetInt32() : 0;

        await AnswerCallbackAsync(token, callbackId, "", ct).ConfigureAwait(false);

        if (!await CheckUserAccessAsync(token, chatId, from, fromId, ct).ConfigureAwait(false)) return;
        bool isAdmin = IsAdmin(fromId);
        // Обычным пользователям доступны только публичные экраны с префиксом "u:".
        if (!isAdmin && !data.StartsWith("u:", StringComparison.Ordinal))
        {
            await SendMessageAsync(token, chatId, "⛔ Недостаточно прав. Этот раздел доступен только администраторам.", null, ct).ConfigureAwait(false);
            return;
        }

        await HandleCallbackDataAsync(token, chatId, fromId, messageId, data, isAdmin, ct).ConfigureAwait(false);
    }

    private async Task HandleStartAsync(string token, long chatId, CancellationToken ct, ServerProfile? profile = null)
    {
        ServerManager manager = GetManagerForProfile(profile);
        ServerSettings targetSettings = profile?.Settings ?? _settingsService.Settings.Server;
        ServerStatus status = manager.Status;
        if (status == ServerStatus.Running)
        {
            await SendMessageAsync(token, chatId, "🟢 Сервер уже работает.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        if (status == ServerStatus.Starting)
        {
            await SendMessageAsync(token, chatId, "🟡 Сервер уже запускается. Дождитесь уведомления о готовности.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        if (status == ServerStatus.Stopping)
        {
            await SendMessageAsync(token, chatId, "🟠 Сервер сейчас останавливается. Попробуйте запустить его через несколько секунд.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        await SendMessageAsync(token, chatId, "▶️ Запускаю сервер…", null, ct).ConfigureAwait(false);
        try
        {
            await manager.StartAsync(eulaAccepted: targetSettings.EulaAccepted).ConfigureAwait(false);
            await SendMessageAsync(token, chatId,
                $"⏳ Процесс «{Html(profile?.Name ?? targetSettings.ServerDisplayName)}» запущен. Когда сервер будет готов принимать игроков, я пришлю адрес и порт.",
                BackKeyboard(), ct).ConfigureAwait(false);
        }
        catch (EulaRequiredException)
        {
            await SendMessageAsync(token, chatId,
                "📜 <b>Нужно принять Minecraft EULA</b>\n\nБез согласия с лицензионным соглашением Mojang сервер запустить нельзя. Нажмите кнопку ниже — это будет считаться принятием EULA.",
                EulaKeyboard(profile != null && profile.Id != _settingsService.Settings.ActiveProfileId ? profile.Id : null), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Не удалось запустить сервер:\n" + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private async Task HandleStopAsync(string token, long chatId, CancellationToken ct, bool quiet = false, ServerProfile? profile = null)
    {
        ServerManager manager = GetManagerForProfile(profile);
        ServerStatus status = manager.Status;
        if (status == ServerStatus.Stopped)
        {
            await SendMessageAsync(token, chatId, "⚪ Сервер уже остановлен.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        if (status == ServerStatus.Crashed)
        {
            await SendMessageAsync(token, chatId, "🔴 Сервер не работает (аварийное завершение). Его можно запустить заново.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }
        if (status == ServerStatus.Stopping)
        {
            await SendMessageAsync(token, chatId, "🟠 Сервер уже останавливается.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        if (!quiet)
        {
            await SendMessageAsync(token, chatId, "⏹ Останавливаю сервер…", null, ct).ConfigureAwait(false);
        }
        try
        {
            await manager.StopAsync().ConfigureAwait(false);
            if (!_settingsService.Settings.Telegram.NotifyStartStop || profile != null)
            {
                string done = profile != null ? $"✅ Сервер «{Html(profile.Name)}» остановлен." : "✅ Сервер остановлен.";
                await SendMessageAsync(token, chatId, done, BackKeyboard(), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Ошибка остановки: " + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private async Task HandleRestartAsync(string token, long chatId, CancellationToken ct, bool quiet = false, ServerProfile? profile = null)
    {
        ServerManager manager = GetManagerForProfile(profile);
        ServerSettings targetSettings = profile?.Settings ?? _settingsService.Settings.Server;
        ServerStatus status = manager.Status;
        if (status is ServerStatus.Stopped or ServerStatus.Crashed)
        {
            await HandleStartAsync(token, chatId, ct, profile).ConfigureAwait(false);
            return;
        }
        if (status == ServerStatus.Stopping)
        {
            await SendMessageAsync(token, chatId, "🟠 Сервер останавливается. Запустите его чуть позже.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        if (!quiet)
        {
            await SendMessageAsync(token, chatId, "🔄 Перезапускаю сервер…", null, ct).ConfigureAwait(false);
        }
        try
        {
            await manager.RestartAsync(eulaAccepted: targetSettings.EulaAccepted).ConfigureAwait(false);
            await SendMessageAsync(token, chatId, $"⏳ Сервер «{Html(profile?.Name ?? targetSettings.ServerDisplayName)}» перезапускается. Пришлю уведомление, когда он будет готов.", BackKeyboard(), ct).ConfigureAwait(false);
        }
        catch (EulaRequiredException)
        {
            await SendMessageAsync(token, chatId, "📜 Для запуска нужно принять Minecraft EULA.", EulaKeyboard(profile != null && profile.Id != _settingsService.Settings.ActiveProfileId ? profile.Id : null), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Ошибка перезапуска: " + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private async Task HandleBackupAsync(string token, long chatId, CancellationToken ct, bool quiet = false)
    {
        if (!quiet)
        {
            await SendMessageAsync(token, chatId, "💾 Создаю резервную копию…", null, ct).ConfigureAwait(false);
        }
        try
        {
            BackupInfo info = await _server.CreateBackupAsync().ConfigureAwait(false);
            await SendMessageAsync(token, chatId,
                $"✅ <b>Резервная копия создана</b>\n\n📦 <code>{Html(info.FileName)}</code>\n📏 Размер: {info.SizeText}",
                BackKeyboard(), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Не удалось создать резервную копию:\n" + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private async Task HandleSayAsync(string token, long chatId, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            await SendMessageAsync(token, chatId, "Использование: <code>/say Текст сообщения</code>", null, ct).ConfigureAwait(false);
            return;
        }
        if (_server.Status != ServerStatus.Running)
        {
            await SendMessageAsync(token, chatId, "⚪ Сервер не запущен — сообщение отправить нельзя.", null, ct).ConfigureAwait(false);
            return;
        }

        string clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length > 250) clean = clean[..250];
        try
        {
            await _server.SendCommandAsync("say " + clean).ConfigureAwait(false);
            await SendMessageAsync(token, chatId, "✅ Сообщение отправлено в чат сервера.", null, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ " + Html(ex.Message), null, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleConsoleCommandAsync(string token, long chatId, string command, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            await SendMessageAsync(token, chatId, "Использование: <code>/cmd команда</code>\nНапример: <code>/cmd list</code>, <code>/cmd weather clear</code>", null, ct).ConfigureAwait(false);
            return;
        }
        if (_server.Status is not (ServerStatus.Running or ServerStatus.Starting))
        {
            await SendMessageAsync(token, chatId, "⚪ Сервер не запущен — команду отправить нельзя.", null, ct).ConfigureAwait(false);
            return;
        }

        string clean = command.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Equals("stop", StringComparison.OrdinalIgnoreCase) || clean.StartsWith("stop ", StringComparison.OrdinalIgnoreCase))
        {
            await SendMessageAsync(token, chatId, "ℹ️ Для остановки используйте кнопку «Остановить» или команду /stopserver — так сервер завершится корректно.", BackKeyboard(), ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await _server.SendCommandAsync(clean).ConfigureAwait(false);
            await SendMessageAsync(token, chatId, $"✅ Команда отправлена: <code>{Html(clean)}</code>", null, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ " + Html(ex.Message), null, ct).ConfigureAwait(false);
        }
    }

    private async Task SendMenuAsync(string token, long chatId, CancellationToken ct, long userId = 0)
    {
        await RemoveReplyKeyboardAsync(token, chatId, ct).ConfigureAwait(false);
        await SendMessageAsync(token, chatId, await BuildMainMenuTextAsync(ct, userId).ConfigureAwait(false), MainMenuKeyboard(), ct).ConfigureAwait(false);
    }

    private async Task SendUserMenuAsync(string token, long chatId, CancellationToken ct, long userId = 0)
    {
        await RemoveReplyKeyboardAsync(token, chatId, ct).ConfigureAwait(false);
        await SendMessageAsync(token, chatId, await BuildUserMenuTextAsync(ct, userId).ConfigureAwait(false), UserMenuKeyboard(), ct).ConfigureAwait(false);
    }

    public void AttachScheduler(SchedulerService scheduler) => _scheduler = scheduler;
    public void AttachBlueMap(BlueMapService blueMap) => _blueMap = blueMap;

    private bool IsAdmin(long id) => _users?.IsAdmin(id) ?? _telegram.AdminIds.Contains(id);

    /// <summary>Приветственное сообщение пользователю, которого одобрили или добавили на сервер.</summary>
    public static string BuildWelcomeText(string serverName, bool isAdmin = false)
    {
        string name = string.IsNullOrWhiteSpace(serverName) ? "Minecraft-сервер" : serverName;
        var sb = new StringBuilder();
        sb.AppendLine($"👋 <b>Добро пожаловать на сервер «{Html(name)}»!</b>");
        sb.AppendLine();
        sb.AppendLine("✅ Вас добавили в список пользователей CraftHost — теперь сюда будут приходить уведомления о запуске, остановке и событиях сервера.");
        sb.AppendLine();
        sb.AppendLine("Что доступно в боте:");
        sb.AppendLine("📊 <b>Статус</b> — работает ли сервер и кто сейчас онлайн");
        sb.AppendLine("🌐 <b>Адреса</b> — куда подключаться друзьям");
        sb.AppendLine("ℹ️ <b>О сервере</b> — ядро, версия, мир и порт");
        sb.AppendLine("🧪 <b>Beta-тест</b> — служебные уведомления во время технического обслуживания сервера");
        sb.AppendLine("❓ <b>Помощь</b> — список всех команд");
        if (isAdmin)
        {
            sb.AppendLine();
            sb.AppendLine("⭐ У вас права администратора: доступны запуск и остановка сервера, консоль, резервные копии, управление игроками, команды Minecraft и настройки.");
        }
        sb.AppendLine();
        sb.AppendLine("Нажмите /start, чтобы открыть меню с кнопками.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Проверяет статус пользователя в магазине пользователей: блокировка/ожидание одобрения.</summary>
    private async Task<bool> CheckUserAccessAsync(string token, long chatId, JsonElement from, long fromId, CancellationToken ct)
    {
        if (_users == null) return true;
        string firstName = from.TryGetProperty("first_name", out JsonElement fn) ? fn.GetString() ?? "" : "";
        string lastName = from.TryGetProperty("last_name", out JsonElement ln) ? ln.GetString() ?? "" : "";
        string username = from.TryGetProperty("username", out JsonElement un) ? un.GetString() ?? "" : "";
        TelegramUser? before = _users.GetUser(fromId);
        bool wasUncontacted = before is { HasContacted: false };
        (TelegramUser user, bool isNew) = _users.EnsureProfile(fromId, firstName, lastName, username);
        if (string.IsNullOrEmpty(user.AvatarFile))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    string? file = await DownloadAvatarAsync(token, fromId, ct).ConfigureAwait(false);
                    if (file != null) _users.SetAvatar(fromId, file);
                }
                catch { /* ignore */ }
            });
        }
        if (user.Status == TelegramUserStatus.Blocked)
        {
            await SendMessageAsync(token, chatId, "🚫 Вы заблокированы. Свяжитесь с администрацией для разблокировки.", null, ct).ConfigureAwait(false);
            return false;
        }
        if (user.Status == TelegramUserStatus.Pending)
        {
            await SendMessageAsync(token, chatId, "⏳ Ожидайте одобрение администрации.", null, ct).ConfigureAwait(false);
            return false;
        }
        if (wasUncontacted && user.Status is TelegramUserStatus.Approved or TelegramUserStatus.Admin)
        {
            await SendMessageAsync(token, chatId,
                BuildWelcomeText(_settingsService.Settings.Server.ServerDisplayName, user.Status == TelegramUserStatus.Admin),
                null, ct).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>Скачивает аватар пользователя Telegram в %AppData%\CraftHost\avatars (если есть фото профиля).</summary>
    public async Task<string?> DownloadAvatarAsync(string token, long userId, CancellationToken ct = default)
    {
        if (_users == null) return null;
        try
        {
            string dir = _users.AvatarDirectory;
            string target = Path.Combine(dir, userId + ".jpg");
            if (File.Exists(target) && new FileInfo(target).Length > 500) return target;
            JsonElement photos = await CallAsync(token, "getUserProfilePhotos", new { user_id = userId, offset = 0, limit = 1 }, ct).ConfigureAwait(false);
            if (!photos.TryGetProperty("total_count", out JsonElement total) || total.GetInt32() <= 0) return null;
            if (!photos.TryGetProperty("photos", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0) return null;
            JsonElement sizes = arr[0];
            if (sizes.ValueKind != JsonValueKind.Array || sizes.GetArrayLength() == 0) return null;
            string? fileId = sizes[sizes.GetArrayLength() - 1].TryGetProperty("file_id", out JsonElement fid) ? fid.GetString() : null;
            if (string.IsNullOrWhiteSpace(fileId)) return null;
            JsonElement fileInfo = await CallAsync(token, "getFile", new { file_id = fileId }, ct).ConfigureAwait(false);
            string? filePath = fileInfo.TryGetProperty("file_path", out JsonElement fp) ? fp.GetString() : null;
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            string baseUrl = _apiBase;
            int idx = baseUrl.IndexOf("/bot", StringComparison.OrdinalIgnoreCase);
            string fileUrl = (idx > 0 ? baseUrl[..idx] : "https://api.telegram.org") + "/file/bot" + token + "/" + filePath;
            byte[] bytes = await _http.GetByteArrayAsync(fileUrl, ct).ConfigureAwait(false);
            if (bytes.Length > 500)
            {
                await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);
                return target;
            }
        }
        catch { /* ignore */ }
        return null;
    }

    /// <summary>Ищет пользователя Telegram по ID или @username через getChat (для ручного добавления в приложении).</summary>
    public async Task<TelegramUser?> ResolveUserAsync(string query, CancellationToken ct = default)
    {
        string q = (query ?? "").Trim();
        if (q.Length == 0) return null;
        string token = (_settingsService.Settings.Telegram.BotToken ?? "").Trim();
        if (token.Length == 0) return null;
        bool numeric = long.TryParse(q, out long id);
        string uname = q.TrimStart('@');
        TelegramUser? known = _users == null ? null : numeric
            ? _users.GetUser(id)
            : _users.GetUsers().FirstOrDefault(u => !string.IsNullOrWhiteSpace(u.Username) && u.Username.Equals(uname, StringComparison.OrdinalIgnoreCase));
        object chatId = numeric ? id : (q.StartsWith('@') ? q : "@" + q);
        try
        {
            JsonElement res = await CallAsync(token, "getChat", new { chat_id = chatId }, ct).ConfigureAwait(false);
            long resolvedId = res.TryGetProperty("id", out JsonElement idEl) ? idEl.GetInt64() : (numeric ? id : 0);
            if (resolvedId == 0) return known;
            string first = res.TryGetProperty("first_name", out JsonElement f) ? f.GetString() ?? "" : "";
            string last = res.TryGetProperty("last_name", out JsonElement l) ? l.GetString() ?? "" : "";
            string username = res.TryGetProperty("username", out JsonElement u) ? u.GetString() ?? "" : "";
            string? avatar = await DownloadAvatarAsync(token, resolvedId, ct).ConfigureAwait(false);
            if (known != null)
            {
                _users?.UpdateProfile(resolvedId, first, last, username);
                if (!string.IsNullOrWhiteSpace(avatar)) _users?.SetAvatar(resolvedId, avatar);
                return new TelegramUser
                {
                    Id = resolvedId, FirstName = first, LastName = last, Username = username,
                    Status = known.Status, HasContacted = known.HasContacted, IsBetaTester = known.IsBetaTester,
                    AvatarFile = !string.IsNullOrWhiteSpace(avatar) ? avatar : known.AvatarFile,
                    SelectedServerId = known.SelectedServerId
                };
            }
            return new TelegramUser
            {
                Id = resolvedId, FirstName = first, LastName = last, Username = username,
                Status = TelegramUserStatus.Approved, HasContacted = true, AvatarFile = avatar ?? ""
            };
        }
        catch
        {
            if (known != null)
            {
                if (string.IsNullOrWhiteSpace(known.AvatarFile))
                {
                    string? avatar = await DownloadAvatarAsync(token, known.Id, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(avatar))
                    {
                        _users?.SetAvatar(known.Id, avatar);
                        known.AvatarFile = avatar;
                    }
                }
                return known;
            }
            if (numeric)
            {
                string? avatar = await DownloadAvatarAsync(token, id, ct).ConfigureAwait(false);
                return new TelegramUser { Id = id, FirstName = "Пользователь " + id, Username = "", Status = TelegramUserStatus.Approved, HasContacted = false, AvatarFile = avatar ?? "" };
            }
            return null;
        }
    }

    /// <summary>Обновляет аватар пользователя в фоне (если есть фото профиля).</summary>
    public async Task RefreshAvatarAsync(long userId)
    {
        if (_users == null) return;
        string token = (_telegram.BotToken ?? "").Trim();
        if (token.Length == 0) return;
        string? file = await DownloadAvatarAsync(token, userId).ConfigureAwait(false);
        if (file != null) _users.SetAvatar(userId, file);
    }

    /// <summary>Отправляет текстовое сообщение пользователю по ID (например, при одобрении/блокировке).</summary>
    public async Task<bool> SendTextToUserAsync(long userId, string text, CancellationToken ct = default)
    {
        string token = (_telegram.BotToken ?? "").Trim();
        if (token.Length == 0) return false;
        try
        {
            await SendMessageAsync(token, userId, text, null, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }


    private async Task SendAccessDeniedAsync(string token, long chatId, long fromId, CancellationToken ct)
    {
        await SendMessageAsync(token, chatId,
            $"⛔ Это действие доступно только администраторам сервера.\n\nВаш Telegram ID: <code>{fromId}</code>\nПередайте его администратору, чтобы получать уведомления или получить доступ.",
            null, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------
    // Тексты сообщений и клавиатуры
    // ---------------------------------------------------------------------

    private async Task<string> BuildStatusTextAsync(CancellationToken ct, bool forAdmin = true, ServerProfile? profile = null)
    {
        ServerSettings s = profile?.Settings ?? _settingsService.Settings.Server;
        ServerManager manager = GetManagerForProfile(profile);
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
        sb.AppendLine("📊 <b>Статус сервера</b>");
        sb.AppendLine();
        sb.AppendLine($"🏷 <b>Название:</b> {Html(s.ServerDisplayName)}");
        sb.AppendLine(statusLine);
        if (IsMaintenanceActive)
        {
            string untilText = MaintenanceUntil is DateTimeOffset mu ? $" до {mu.LocalDateTime:dd.MM.yyyy HH:mm}" : "";
            string note = CleanMaintenanceMessage(MaintenanceMessage);
            if (note.Length == 0) note = DefaultMaintenanceMessage;
            sb.AppendLine();
            sb.AppendLine($"🛠 <b>Техническое обслуживание</b>{untilText}");
            sb.AppendLine($"📝 {Html(note)}");
            sb.AppendLine("ℹ️ Обычные уведомления временно не приходят; служебные — администраторам и beta-тестерам.");
            sb.AppendLine();
        }

        string lan = _addresses.GetLocalAddress();
        string? radmin = _addresses.GetRadminAddress();
        string? hamachi = _addresses.GetHamachiAddress();
        string publicIp = status is ServerStatus.Running or ServerStatus.Starting
            ? (await _addresses.GetPublicIpAsync(cancellationToken: ct).ConfigureAwait(false) ?? lan)
            : _addresses.GetCachedPublicIp();

        sb.AppendLine($"🗺 <b>Мир:</b> <code>{Html(s.LevelName)}</code>");
        sb.AppendLine($"🧩 <b>Ядро:</b> {Html(s.CoreType.ToDisplayName())} {Html(s.MinecraftVersion)}");
        if (!string.IsNullOrWhiteSpace(radmin))
            sb.AppendLine($"🟣 <b>Radmin VPN:</b> <code>{Html(radmin)}:{s.Port}</code>");
        if (!string.IsNullOrWhiteSpace(hamachi))
            sb.AppendLine($"🟡 <b>Hamachi:</b> <code>{Html(hamachi)}:{s.Port}</code>");
        sb.AppendLine($"🌐 <b>Публичный IP:</b> <code>{Html(publicIp)}:{s.Port}</code>");
        if (forAdmin)
            sb.AppendLine($"🏠 <b>Локальная сеть:</b> <code>{Html(lan)}:{s.Port}</code>");

        if (status is ServerStatus.Running or ServerStatus.Starting)
        {
            sb.AppendLine($"👥 <b>Игроки:</b> {await GetPlayersShortTextAsync(ct, s, manager).ConfigureAwait(false)}");
            sb.AppendLine($"⏱ <b>Аптайм:</b> {FormatUptime(DateTime.UtcNow - manager.StartedAt)}");
            ResourceSnapshot? snapshot = _monitor.Latest;
            if (snapshot != null && snapshot.ServerRunning)
            {
                sb.AppendLine($"⚙️ <b>CPU сервера:</b> {snapshot.ServerCpuPercent:0.0}%");
                sb.AppendLine($"💾 <b>RAM сервера:</b> {FormatBytes(snapshot.ServerMemoryBytes)} из {s.MaxMemoryMb / 1024.0:0.#} ГБ");
            }
        }
        else if (status == ServerStatus.Crashed && manager.LastExitCode is int code)
        {
            sb.AppendLine($"⚠️ <b>Код выхода:</b> {code}");
        }

        return sb.ToString().TrimEnd();
    }

    private async Task<string> GetPlayersShortTextAsync(CancellationToken ct, ServerSettings? settings = null, ServerManager? manager = null)
    {
        ServerSettings s = settings ?? _settingsService.Settings.Server;
        ServerManager srv = manager ?? _server;
        if (srv.Status != ServerStatus.Running) return $"0/{s.MaxPlayers}";
        ServerPingResult? ping = await SharedPingService.PingAsync("127.0.0.1", s.Port, ct).ConfigureAwait(false);
        int online = ping?.OnlinePlayers ?? srv.GetPlayerCount();
        int max = ping is { MaxPlayers: > 0 } ? ping.MaxPlayers : s.MaxPlayers;
        return $"{online}/{max}";
    }

    private async Task<(List<string> Names, int Online, int Max)> GetOnlinePlayersAsync(CancellationToken ct)
    {
        ServerSettings s = _settingsService.Settings.Server;
        if (_server.Status != ServerStatus.Running) return (new List<string>(), 0, s.MaxPlayers);

        // Если состав онлайн уже известен из лога входов/выходов, не ждём пинг сервера.
        List<string> known = _server.GetPlayerNames().ToList();
        if (known.Count > 0) return (known, known.Count, s.MaxPlayers);

        ServerPingResult? ping = await SharedPingService.PingAsync("127.0.0.1", s.Port, ct).ConfigureAwait(false);
        List<string> names = new();
        foreach (string sample in ping?.SamplePlayers ?? Array.Empty<string>())
        {
            if (!names.Contains(sample, StringComparer.OrdinalIgnoreCase)) names.Add(sample);
        }
        int online = ping?.OnlinePlayers ?? names.Count;
        int max = ping is { MaxPlayers: > 0 } ? ping.MaxPlayers : s.MaxPlayers;
        return (names, online, max);
    }

    private async Task<List<string>> GetOnlinePlayerNamesAsync(CancellationToken ct) => (await GetOnlinePlayersAsync(ct).ConfigureAwait(false)).Names;

    private async Task<string> BuildPlayersTextAsync(CancellationToken ct)
    {
        ServerSettings s = _settingsService.Settings.Server;
        if (_server.Status != ServerStatus.Running)
        {
            return _server.Status == ServerStatus.Crashed
                ? "🔴 Сервер не работает. Запустите его, чтобы увидеть игроков."
                : "⚪ Сервер остановлен.";
        }

        (List<string> names, int online, int max) = await GetOnlinePlayersAsync(ct).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.AppendLine("👥 <b>Игроки онлайн</b>");
        sb.AppendLine();
        sb.AppendLine($"Онлайн: <b>{online}</b> из <b>{max}</b>");
        if (names.Count > 0)
        {
            sb.AppendLine();
            foreach (string name in names.Take(50)) sb.AppendLine("• " + Html(name));
        }
        else if (online == 0)
        {
            sb.AppendLine();
            sb.AppendLine("На сервере пока никого нет.");
        }
        return sb.ToString().TrimEnd();
    }

    private string BuildLogsText(int count)
    {
        IReadOnlyList<string> lines = _server.GetRecentLogLines(Math.Clamp(count, 1, 40));
        if (lines.Count == 0) return "📜 Логов пока нет — сервер ещё не запускался.";

        // Берём строки с конца, пока помещаются в лимит Telegram, и не режем HTML-сущности посередине.
        const int budget = 3400;
        var selected = new List<string>();
        int used = 0;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string encoded = Html(lines[i]);
            if (selected.Count > 0 && used + encoded.Length + 1 > budget) break;
            if (encoded.Length > budget) encoded = TrimText(encoded, budget);
            selected.Insert(0, encoded);
            used += encoded.Length + 1;
        }

        return $"📜 <b>Последние строки лога</b> ({selected.Count})\n\n<pre>" + string.Join("\n", selected) + "</pre>";
    }

    private string BuildResourcesText()
    {
        ResourceSnapshot? snapshot = _monitor.Latest;
        if (snapshot == null) return "🖥 Данные мониторинга ещё собираются…";
        var sb = new StringBuilder();
        sb.AppendLine("🖥 <b>Ресурсы компьютера</b>");
        sb.AppendLine();
        sb.AppendLine($"⚙️ <b>CPU:</b> {Bar(snapshot.CpuPercent)} {snapshot.CpuPercent:0}%");
        sb.AppendLine($"   {Html(snapshot.CpuName)}");
        sb.AppendLine($"🧠 <b>RAM:</b> {Bar(snapshot.RamPercent)} {snapshot.RamPercent:0}%");
        sb.AppendLine($"   {FormatBytes(snapshot.RamUsedBytes)} из {FormatBytes(snapshot.RamTotalBytes)}");
        if (snapshot.DiskTotalBytes > 0)
        {
            sb.AppendLine($"💽 <b>{Html(snapshot.DiskName)}:</b> {Bar(snapshot.DiskPercent)} {snapshot.DiskPercent:0}%");
            sb.AppendLine($"   {FormatBytes(snapshot.DiskUsedBytes)} из {FormatBytes(snapshot.DiskTotalBytes)}");
        }
        sb.AppendLine($"🌐 <b>Сеть:</b> ↓ {FormatSpeed(snapshot.NetworkDownBytesPerSec)} · ↑ {FormatSpeed(snapshot.NetworkUpBytesPerSec)}");
        sb.AppendLine();
        if (snapshot.ServerRunning)
        {
            sb.AppendLine("🎮 <b>Процесс сервера:</b>");
            sb.AppendLine($"   CPU: {snapshot.ServerCpuPercent:0.0}%");
            sb.AppendLine($"   RAM: {FormatBytes(snapshot.ServerMemoryBytes)}");
        }
        else
        {
            sb.AppendLine("🎮 Процесс сервера не запущен.");
        }
        return sb.ToString().TrimEnd();
    }

    private static object[][] BackKeyboard() =>
    [
        [Button("◀️ Меню", "menu")]
    ];

    private static object[][] EulaKeyboard(string? profileId = null) =>
    [
        [Button("✅ Принять EULA и запустить", string.IsNullOrWhiteSpace(profileId) ? "eula_accept" : $"eula_accept:{profileId}")],
        [new { text = "📄 Текст Minecraft EULA", url = "https://www.minecraft.net/en-us/eula" }]
    ];

    private static object Button(string text, string data) => new { text, callback_data = data };



    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _acceptNotifications = false;
        try { _maintenanceTimer.Dispose(); } catch { }
        _server.StatusChanged -= OnServerStatusChanged;
        _server.ProcessExited -= OnServerProcessExited;
        _server.PlayerJoined -= OnPlayerJoined;
        _server.PlayerLeft -= OnPlayerLeft;
        _server.LogReceived -= OnServerLogReceived;
        _backupService.BackupCreated -= OnBackupCreated;
        _monitor.SnapshotUpdated -= OnSnapshotUpdated;
        if (_runtimes != null) _runtimes.RuntimeCreated -= OnSecondaryRuntimeCreated;
        foreach ((ServerManager manager, var status, var exit, var join, var leave) in _secondarySubscriptions)
        {
            manager.StatusChanged -= status;
            manager.ProcessExited -= exit;
            manager.PlayerJoined -= join;
            manager.PlayerLeft -= leave;
        }
        try { _cts?.Cancel(); } catch { }
        _http.Dispose();
        _sendLock.Dispose();
        _maintenanceGate.Dispose();
    }
}
