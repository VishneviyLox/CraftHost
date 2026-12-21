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
    private BlueMapService? _blueMap;
    private SchedulerService? _scheduler;
    private readonly string _apiBase;
    private readonly ConcurrentDictionary<long, ScheduleDraft> _scheduleDrafts = new();
    private readonly ConcurrentDictionary<long, PendingInput> _pendingInputs = new();

    private sealed class PendingInput
    {
        public string Kind { get; init; } = "";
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
    private readonly SemaphoreSlim _sendLock = new(1, 1);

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

    public TelegramBotService(
        SettingsService settingsService,
        ServerManager server,
        SystemMonitorService monitor,
        BackupService backupService,
        NetworkAddressResolver addresses,
        AppLog appLog,
        string apiBase = DefaultApiBase,
        BanService? bans = null,
        TelegramUserStore? users = null)
    {
        _settingsService = settingsService;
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
    }

    /// <summary>Применяет настройки: перезапускает long polling при необходимости.</summary>
    public async Task ApplyAsync(TelegramSettings settings)
    {
        TelegramSettings clone = Clone(settings);
        await StopLoopInternalAsync().ConfigureAwait(false);
        HttpClient newHttp = CreateHttpClient(clone);
        HttpClient oldHttp = _http;
        _http = newHttp;
        oldHttp.Dispose();
        _telegram = clone;
        _acceptNotifications = clone.Enabled && !string.IsNullOrWhiteSpace(clone.BotToken);
        _botUsername = null;
        _offset = 0;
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
            }
            // Ожидание текста для кнопочных действий (сообщение в игру, команда консоли, whitelist).
            if (isAdmin && !IsReplyKeyboardButton(text) && _pendingInputs.TryRemove(chatId, out PendingInput? pendingInput))
            {
                await HandlePendingInputAsync(token, chatId, pendingInput.Kind, text, ct).ConfigureAwait(false);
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
                if (isAdmin) await SendMenuAsync(token, chatId, ct).ConfigureAwait(false);
                else await SendUserMenuAsync(token, chatId, ct).ConfigureAwait(false);
                return;
            case "/help":
                await SendMessageAsync(token, chatId, BuildHelpText(isAdmin), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "/status":
                await SendMessageAsync(token, chatId,
                    await BuildStatusTextAsync(ct, isAdmin).ConfigureAwait(false) + (isAdmin ? "\n\nВыберите действие:" : ""),
                    isAdmin ? ServerControlKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
                return;
            case "/players":
                await SendMessageAsync(token, chatId, await BuildPlayersTextAsync(ct).ConfigureAwait(false),
                    isAdmin ? BuildPlayersAdminKeyboard(await GetOnlinePlayerNamesAsync(ct).ConfigureAwait(false)) : UserNavKeyboard("u:players"), ct).ConfigureAwait(false);
                return;
            case "/address":
            case "/addresses":
            case "/ip":
                await SendMessageAsync(token, chatId, BuildAddressesText(isAdmin), isAdmin ? NavKeyboard() : UserNavKeyboard(), ct).ConfigureAwait(false);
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
            case "/help":
                break;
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

        await HandleCallbackDataAsync(token, chatId, messageId, data, isAdmin, ct).ConfigureAwait(false);
    }

    private async Task HandleStartAsync(string token, long chatId, CancellationToken ct)
    {
        ServerStatus status = _server.Status;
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
            await _server.StartAsync(eulaAccepted: _settingsService.Settings.Server.EulaAccepted).ConfigureAwait(false);
            await SendMessageAsync(token, chatId,
                "⏳ Процесс запущен. Когда сервер будет готов принимать игроков, я пришлю адрес и порт.",
                BackKeyboard(), ct).ConfigureAwait(false);
        }
        catch (EulaRequiredException)
        {
            await SendMessageAsync(token, chatId,
                "📜 <b>Нужно принять Minecraft EULA</b>\n\nБез согласия с лицензионным соглашением Mojang сервер запустить нельзя. Нажмите кнопку ниже — это будет считаться принятием EULA.",
                EulaKeyboard(), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Не удалось запустить сервер:\n" + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private async Task HandleStopAsync(string token, long chatId, CancellationToken ct, bool quiet = false)
    {
        ServerStatus status = _server.Status;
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
            await _server.StopAsync().ConfigureAwait(false);
            if (!_telegram.NotifyStartStop)
            {
                await SendMessageAsync(token, chatId, "✅ Сервер остановлен.", BackKeyboard(), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Ошибка остановки: " + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
        }
    }

    private async Task HandleRestartAsync(string token, long chatId, CancellationToken ct, bool quiet = false)
    {
        ServerStatus status = _server.Status;
        if (status is ServerStatus.Stopped or ServerStatus.Crashed)
        {
            await HandleStartAsync(token, chatId, ct).ConfigureAwait(false);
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
            await _server.RestartAsync(eulaAccepted: _settingsService.Settings.Server.EulaAccepted).ConfigureAwait(false);
            await SendMessageAsync(token, chatId, "⏳ Сервер перезапускается. Пришлю уведомление, когда он будет готов.", BackKeyboard(), ct).ConfigureAwait(false);
        }
        catch (EulaRequiredException)
        {
            await SendMessageAsync(token, chatId, "📜 Для запуска нужно принять Minecraft EULA.", EulaKeyboard(), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendMessageAsync(token, chatId, "❌ Не удалось перезапустить сервер:\n" + Html(ex.Message), BackKeyboard(), ct).ConfigureAwait(false);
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

    private async Task SendMenuAsync(string token, long chatId, CancellationToken ct)
    {
        await SendMessageAsync(token, chatId, await BuildMainMenuTextAsync(ct).ConfigureAwait(false), MainMenuKeyboard(), ct).ConfigureAwait(false);
        await SendReplyKeyboardAsync(token, chatId, isAdmin: true, ct).ConfigureAwait(false);
    }

    private async Task SendUserMenuAsync(string token, long chatId, CancellationToken ct)
    {
        await SendMessageAsync(token, chatId, await BuildUserMenuTextAsync(ct).ConfigureAwait(false), UserMenuKeyboard(), ct).ConfigureAwait(false);
        await SendReplyKeyboardAsync(token, chatId, isAdmin: false, ct).ConfigureAwait(false);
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
                    Status = known.Status, HasContacted = known.HasContacted,
                    AvatarFile = !string.IsNullOrWhiteSpace(avatar) ? avatar : known.AvatarFile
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

    /// <summary>Рассылает напоминание всем администраторам и получателям уведомлений. Возвращает число доставленных.</summary>
    public async Task<int> BroadcastToAllAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(_telegram.BotToken)) return 0;
        List<long> recipients = _telegram.AdminIds.Concat(_telegram.NotificationChatIds).Distinct().ToList();
        if (recipients.Count == 0) return 0;
        string message = $"📢 <b>Напоминание</b>\n\n{Html(text)}";
        return await SendToIdsAsync(_telegram.BotToken, recipients, message, null).ConfigureAwait(false);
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

    private static string MenuText() =>
        "🎮 <b>CraftHost — панель управления сервером</b>\n\n" +
        "Выберите действие кнопкой ниже или используйте команды:\n" +
        "/status — состояние сервера\n" +
        "/startserver — запустить\n" +
        "/stopserver — остановить\n" +
        "/restart — перезапустить\n" +
        "/backup — резервная копия\n" +
        "/players — игроки онлайн\n" +
        "/logs — последние строки лога\n" +
        "/resources — ресурсы ПК\n" +
        "/say текст — сообщение в чат сервера\n" +
        "/cmd команда — команда в консоль сервера";

    private async Task<string> BuildStatusTextAsync(CancellationToken ct, bool forAdmin = true)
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
        sb.AppendLine("📊 <b>Статус сервера</b>");
        sb.AppendLine();
        sb.AppendLine($"🏷 <b>Название:</b> {Html(s.ServerDisplayName)}");
        sb.AppendLine(statusLine);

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
            sb.AppendLine($"👥 <b>Игроки:</b> {await GetPlayersShortTextAsync(ct).ConfigureAwait(false)}");
            sb.AppendLine($"⏱ <b>Аптайм:</b> {FormatUptime(DateTime.UtcNow - _server.StartedAt)}");
            ResourceSnapshot? snapshot = _monitor.Latest;
            if (snapshot != null && snapshot.ServerRunning)
            {
                sb.AppendLine($"⚙️ <b>CPU сервера:</b> {snapshot.ServerCpuPercent:0.0}%");
                sb.AppendLine($"💾 <b>RAM сервера:</b> {FormatBytes(snapshot.ServerMemoryBytes)} из {s.MaxMemoryMb / 1024.0:0.#} ГБ");
            }
        }
        else if (status == ServerStatus.Crashed && _server.LastExitCode is int code)
        {
            sb.AppendLine($"⚠️ <b>Код выхода:</b> {code}");
        }

        return sb.ToString().TrimEnd();
    }

    private async Task<string> GetPlayersShortTextAsync(CancellationToken ct)
    {
        ServerSettings s = _settingsService.Settings.Server;
        if (_server.Status != ServerStatus.Running) return $"0/{s.MaxPlayers}";
        ServerPingResult? ping = await new MinecraftPingService().PingAsync("127.0.0.1", s.Port, ct).ConfigureAwait(false);
        int online = ping?.OnlinePlayers ?? _server.GetPlayerCount();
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

        ServerPingResult? ping = await new MinecraftPingService().PingAsync("127.0.0.1", s.Port, ct).ConfigureAwait(false);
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

    private static object[][] MenuKeyboard() =>
    [
        [Button("📊 Статус", "status"), Button("🖥 Ресурсы", "resources")],
        [Button("▶️ Запустить", "start"), Button("⏹ Остановить", "stop")],
        [Button("🔄 Перезапустить", "restart"), Button("💾 Бэкап", "backup")],
        [Button("👥 Игроки", "players"), Button("📜 Логи", "logs")]
    ];

    private static object[][] StatusKeyboard() =>
    [
        [Button("🔄 Обновить", "status"), Button("◀️ Меню", "menu")]
    ];

    private static object[][] BackKeyboard() =>
    [
        [Button("◀️ Меню", "menu")]
    ];

    private static object[][] ConfirmKeyboard(string confirmData) =>
    [
        [Button("✅ Да, подтверждаю", confirmData), Button("❌ Отмена", "menu")]
    ];

    private static object[][] EulaKeyboard() =>
    [
        [Button("✅ Принять EULA и запустить", "eula_accept")],
        [new { text = "📄 Текст Minecraft EULA", url = "https://www.minecraft.net/en-us/eula" }]
    ];

    private static object Button(string text, string data) => new { text, callback_data = data };

    // ---------------------------------------------------------------------
    // Уведомления
    // ---------------------------------------------------------------------

    private void OnServerStatusChanged(ServerStatusChangedEventArgs args)
    {
        if (!_acceptNotifications || args.NewStatus != ServerStatus.Running || !_telegram.NotifyStartStop) return;
        _ = Task.Run(NotifyStartedAsync);
    }

    private void OnServerProcessExited(ServerExitEventArgs args)
    {
        if (!_acceptNotifications) return;
        if (args.WasRequested)
        {
            if (_telegram.NotifyStartStop) _ = Task.Run(() => NotifyStoppedAsync(args));
        }
        else if (_telegram.NotifyCrash)
        {
            _ = Task.Run(() => NotifyCrashedAsync(args));
        }
    }

    private void OnPlayerJoined(string player)
    {
        if (!_acceptNotifications || !_telegram.NotifyPlayers || _server.Status != ServerStatus.Running) return;
        _ = Task.Run(() => NotifyPlayerAsync(player, joined: true));
    }

    private void OnPlayerLeft(string player)
    {
        if (!_acceptNotifications || !_telegram.NotifyPlayers || _server.Status != ServerStatus.Running) return;
        _ = Task.Run(() => NotifyPlayerAsync(player, joined: false));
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

    private async Task NotifyStartedAsync()
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        ServerSettings s = _settingsService.Settings.Server;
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

        await SendToAdminsOnlyAsync(_telegram.BotToken, adminSb.ToString()).ConfigureAwait(false);
        await SendToNonAdminRecipientsAsync(_telegram.BotToken, publicSb.ToString()).ConfigureAwait(false);
    }

    private async Task NotifyStoppedAsync(ServerExitEventArgs args)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        string text = "🛑 <b>Сервер остановлен</b>\n\n" +
                      $"⏱ <b>Аптайм:</b> {FormatUptime(args.Uptime)}\n" +
                      $"🔚 <b>Код выхода:</b> {args.ExitCode}\n\n" +
                      "Запустить сервер снова может администратор — из приложения CraftHost или командой в Telegram.";
        await SendToRecipientsAsync(_telegram.BotToken, text).ConfigureAwait(false);
    }

    private async Task NotifyCrashedAsync(ServerExitEventArgs args)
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
        await SendToAdminsOnlyAsync(_telegram.BotToken, sb.ToString(), new object[][]
        {
            [Button("🔄 Перезапустить", "restart"), Button("📜 Логи", "logs")]
        }).ConfigureAwait(false);
        await SendToNonAdminRecipientsAsync(_telegram.BotToken, sb.ToString()).ConfigureAwait(false);
    }

    private async Task NotifyPlayerAsync(string player, bool joined)
    {
        if (!_acceptNotifications || !_telegram.Enabled) return;
        int online = _server.GetPlayerCount();
        string text = joined
            ? $"➕ <b>{Html(player)}</b> подключился к серверу.\n👥 Сейчас онлайн: {online}"
            : $"➖ <b>{Html(player)}</b> покинул сервер.\n👥 Сейчас онлайн: {Math.Max(0, online)}";
        // Информация о входе/выходе игроков — только администраторам, не обычным получателям.
        await SendToAdminsOnlyAsync(_telegram.BotToken, text).ConfigureAwait(false);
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

    private Task SendToAdminsOnlyAsync(string token, string text, object[][]? keyboard = null)
    {
        return SendToIdsAsync(token, _telegram.AdminIds, text, keyboard);
    }

    private Task SendToNonAdminRecipientsAsync(string token, string text)
    {
        List<long> recipients = _telegram.NotificationChatIds
            .Where(id => !_telegram.AdminIds.Contains(id))
            .Distinct()
            .ToList();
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

    private async Task SendToRecipientsAsync(string token, string text, object[][]? keyboard = null)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        List<long> recipients = _telegram.AdminIds.Concat(_telegram.NotificationChatIds).Distinct().ToList();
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
            Cmd("settings", "Уведомления"),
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
        foreach (long adminId in _telegram.AdminIds.Distinct())
        {
            await CallAsync(token, "setMyCommands", new
            {
                commands = adminCommands,
                scope = new { type = "chat", chat_id = adminId }
            }, ct).ConfigureAwait(false);
        }
    }

    private static object Cmd(string command, string description) => new { command, description };

    private async Task SendReplyKeyboardAsync(string token, long chatId, bool isAdmin, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["text"] = isAdmin
                ? "⌨️ Кнопки управления закреплены внизу экрана — ими можно пользоваться вместо команд."
                : "⌨️ Кнопки меню закреплены внизу экрана.",
            ["reply_markup"] = new
            {
                keyboard = isAdmin ? AdminReplyKeyboard() : UserReplyKeyboard(),
                resize_keyboard = true,
                is_persistent = true,
                input_field_placeholder = "Выберите раздел или введите команду"
            }
        };
        await CallAsync(token, "sendMessage", payload, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------
    // Telegram Bot API
    // ---------------------------------------------------------------------

    private async Task SendMessageAsync(string token, long chatId, string text, object[][]? keyboard, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["text"] = TrimText(text, 4096),
            ["parse_mode"] = "HTML",
            ["link_preview_options"] = new { is_disabled = true }
        };
        if (keyboard != null) payload["reply_markup"] = new { inline_keyboard = keyboard };
        await CallAsync(token, "sendMessage", payload, ct).ConfigureAwait(false);
    }

    private async Task EditOrSendAsync(string token, long chatId, int messageId, string text, object[][]? keyboard, CancellationToken ct)
    {
        if (messageId > 0)
        {
            try
            {
                var payload = new Dictionary<string, object?>
                {
                    ["chat_id"] = chatId,
                    ["message_id"] = messageId,
                    ["text"] = TrimText(text, 4096),
                    ["parse_mode"] = "HTML",
                    ["link_preview_options"] = new { is_disabled = true }
                };
                if (keyboard != null) payload["reply_markup"] = new { inline_keyboard = keyboard };
                await CallAsync(token, "editMessageText", payload, ct).ConfigureAwait(false);
                return;
            }
            catch (TelegramApiException ex) when (ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            catch (TelegramApiException)
            {
                // Сообщение слишком старое или удалено — отправим новое.
            }
        }
        await SendMessageAsync(token, chatId, text, keyboard, ct).ConfigureAwait(false);
    }

    private async Task AnswerCallbackAsync(string token, string callbackId, string text, CancellationToken ct)
    {
        try
        {
            await CallAsync(token, "answerCallbackQuery", new { callback_query_id = callbackId, text }, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ответ на callback не критичен.
        }
    }

    private static HttpClient CreateHttpClient(TelegramSettings settings)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        if (settings.ProxyType != TelegramProxyType.None)
        {
            string host = (settings.ProxyHost ?? "").Trim();
            if (string.IsNullOrWhiteSpace(host) || settings.ProxyPort is < 1 or > 65535)
                throw new InvalidOperationException("Некорректный адрес или порт прокси. Укажите, например, 127.0.0.1 и 1080.");

            string scheme = settings.ProxyType == TelegramProxyType.Socks5 ? "socks5" : "http";
            var proxy = new WebProxy($"{scheme}://{host}:{settings.ProxyPort}");
            string user = (settings.ProxyUsername ?? "").Trim();
            string password = settings.ProxyPassword ?? "";
            if (user.Length > 0 || password.Length > 0)
                proxy.Credentials = new NetworkCredential(user, password);

            handler.Proxy = proxy;
            handler.UseProxy = true;
        }
        else
        {
            // Прямое подключение с автоматическим резервным IP для api.telegram.org:
            // на некоторых провайдерах основной IP Telegram заблокирован, а 149.154.167.220 доступен.
            handler.ConnectCallback = ConnectToTelegramAsync;
        }

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    // Резервные IP-адреса дата-центров Telegram, обслуживающие api.telegram.org.
    // TLS-соединение всё равно проверяет сертификат api.telegram.org (SNI и Host не меняются).
    private static readonly string[] TelegramFallbackIps = ["149.154.167.220", "149.154.166.110"];

    private static async ValueTask<Stream> ConnectToTelegramAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;
        Exception? lastError = null;

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            addresses = Array.Empty<IPAddress>();
            lastError = ex;
        }

        // Сначала пробуем обычный DNS с коротким таймаутом (на случай медленной блокировки).
        foreach (IPAddress address in addresses)
        {
            Socket? socket = await TryConnectAsync(address, port, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            if (socket != null) return new NetworkStream(socket, ownsSocket: true);
            lastError = new SocketException((int)SocketError.TimedOut);
        }

        // Если основной адрес недоступен, пробуем известные IP Telegram с тем же SNI api.telegram.org.
        if (host.Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string fallbackIp in TelegramFallbackIps)
            {
                if (!IPAddress.TryParse(fallbackIp, out IPAddress? address)) continue;
                if (addresses.Contains(address)) continue;
                Socket? socket = await TryConnectAsync(address, port, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                if (socket != null) return new NetworkStream(socket, ownsSocket: true);
            }
        }

        throw new IOException($"Не удалось подключиться к {host}:{port}. Проверьте интернет или укажите SOCKS5/HTTP-прокси в настройках Telegram-бота.", lastError);
    }

    private static async Task<Socket?> TryConnectAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            await socket.ConnectAsync(new IPEndPoint(address, port), cts.Token).ConfigureAwait(false);
            return socket;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            return null;
        }
        catch
        {
            socket.Dispose();
            return null;
        }
    }

    private async Task<JsonElement> CallAsync(string token, string method, object? payload, CancellationToken ct, HttpClient? http = null)
    {
        string json = payload == null ? "{}" : JsonSerializer.Serialize(payload);
        HttpClient client = http ?? _http;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_apiBase}{token}/{method}")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            JsonElement root;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                root = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Telegram API вернул некорректный ответ.");
            }

            if (root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.True)
            {
                return root.TryGetProperty("result", out JsonElement result) ? result : default;
            }

            int errorCode = root.TryGetProperty("error_code", out JsonElement codeEl) && codeEl.TryGetInt32(out int c) ? c : 0;
            string description = root.TryGetProperty("description", out JsonElement descEl) ? descEl.GetString() ?? "Неизвестная ошибка" : "Неизвестная ошибка";
            throw new TelegramApiException(description, errorCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("Telegram API не ответил вовремя. Проверьте подключение к интернету.");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Нет связи с Telegram API. Проверьте подключение к интернету.");
        }
    }

    private void SetStatus(BotStatus status, string detail)
    {
        _status = status;
        _statusDetail = detail;
        try { StatusChanged?.Invoke(status, detail); } catch { }
    }

    private void Log(string message)
    {
        try { BotLog?.Invoke(message); } catch { }
    }

    private static TelegramSettings Clone(TelegramSettings s) => new()
    {
        Enabled = s.Enabled,
        BotToken = s.BotToken?.Trim() ?? "",
        AdminIds = s.AdminIds?.ToList() ?? new List<long>(),
        NotificationChatIds = s.NotificationChatIds?.ToList() ?? new List<long>(),
        NotifyStartStop = s.NotifyStartStop,
        NotifyPlayers = s.NotifyPlayers,
        NotifyCrash = s.NotifyCrash,
        NotifyBackups = s.NotifyBackups,
        NotifyResourceAlerts = s.NotifyResourceAlerts,
        NotifyAutoShutdown = s.NotifyAutoShutdown,
        CpuAlertThreshold = s.CpuAlertThreshold,
        RamAlertThreshold = s.RamAlertThreshold,
        AlertCooldownMinutes = s.AlertCooldownMinutes,
        ProxyType = s.ProxyType,
        ProxyHost = (s.ProxyHost ?? "127.0.0.1").Trim(),
        ProxyPort = s.ProxyPort,
        ProxyUsername = (s.ProxyUsername ?? "").Trim(),
        ProxyPassword = s.ProxyPassword ?? ""
    };

    private static int ParseLogCount(string arguments)
    {
        return int.TryParse(arguments.Trim(), out int count) ? Math.Clamp(count, 1, 40) : 15;
    }

    private static string Html(string? text) => WebUtility.HtmlEncode(CleanText(text ?? ""));

    /// <summary>Убирает управляющие символы и символы замены, которые могут выглядеть как артефакты в Telegram.</summary>
    private static string CleanText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '\n' || c == '\t') { sb.Append(c); continue; }
            if (c < 0x20 || c == 0x7F || c == '\uFFFD' || c == '\uFEFF') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string TrimText(string text, int max)
    {
        if (text.Length <= max) return text;
        int cut = Math.Max(0, max - 1);
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "…";
    }

    private static string Friendly(Exception ex, string token)
    {
        string message = ex is TelegramApiException ? $"Telegram: {ex.Message}" : ex.Message;
        if (!string.IsNullOrEmpty(token)) message = message.Replace(token, "***", StringComparison.Ordinal);
        return message;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        return FormatBytes((long)Math.Max(0, bytesPerSecond)) + "/с";
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        if (uptime.TotalSeconds < 1) return "меньше секунды";
        if (uptime.TotalMinutes < 1) return $"{(int)uptime.TotalSeconds} с";
        if (uptime.TotalHours < 1) return $"{(int)uptime.TotalMinutes} мин {uptime.Seconds} с";
        if (uptime.TotalDays < 1) return $"{(int)uptime.TotalHours} ч {uptime.Minutes} мин";
        return $"{(int)uptime.TotalDays} д {uptime.Hours} ч {uptime.Minutes} мин";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _acceptNotifications = false;
        _server.StatusChanged -= OnServerStatusChanged;
        _server.ProcessExited -= OnServerProcessExited;
        _server.PlayerJoined -= OnPlayerJoined;
        _server.PlayerLeft -= OnPlayerLeft;
        _server.LogReceived -= OnServerLogReceived;
        _backupService.BackupCreated -= OnBackupCreated;
        _monitor.SnapshotUpdated -= OnSnapshotUpdated;
        try { _cts?.Cancel(); } catch { }
        _http.Dispose();
        _sendLock.Dispose();
    }
}
