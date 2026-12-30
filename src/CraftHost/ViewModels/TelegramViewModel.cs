using System.Collections.ObjectModel;
using System.Windows;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed record MaintenanceDurationOption(TimeSpan? Duration, string Title)
{
    public override string ToString() => Title;
}

public sealed class TelegramViewModel : ObservableObject, IDisposable
{
    private const int MaxBotEvents = 100;

    private readonly MainViewModel _main;
    private readonly SettingsService _settingsService;
    private readonly TelegramBotService _bot;
    private readonly IDialogService _dialogs;
    private readonly TelegramUsersViewModel _usersViewModel;
    public TelegramUsersViewModel Users => _usersViewModel;
    public bool NotifyAutoShutdown { get; set; }

    private bool _enabled;
    private string _botToken = "";
    private string _adminIdsText = "";
    private string _notificationIdsText = "";
    private ProxyTypeOption? _selectedProxyType;
    private string _proxyHost = "127.0.0.1";
    private string _proxyPortText = "1080";
    private string _proxyUsername = "";
    private string _proxyPassword = "";
    private bool _notifyStartStop;
    private bool _notifyPlayers;
    private bool _notifyCrash;
    private bool _notifyBackups;
    private bool _notifyResourceAlerts;
    private string _cpuThresholdText = "";
    private string _ramThresholdText = "";
    private string _cooldownText = "";
    private BotStatus _botStatus = BotStatus.Disabled;
    private string _statusDetail = "Бот выключен";
    private string _botUsernameText = "не подключён";
    private bool _isTesting;
    private bool _maintenanceActive;
    private bool _maintenanceBusy;
    private string _maintenanceStatusText = "Обслуживание не активно";
    private string _maintenanceDetailText = "Обслуживание не активно.";
    private string _maintenanceMessageText = "";
    private MaintenanceDurationOption? _selectedMaintenanceDuration;
    private string _maintenanceCustomDurationText = "30m";

    public ObservableCollection<string> BotEvents { get; } = new();

    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }
    public string BotToken { get => _botToken; set => SetProperty(ref _botToken, value); }
    public string AdminIdsText { get => _adminIdsText; set => SetProperty(ref _adminIdsText, value); }
    public string NotificationIdsText { get => _notificationIdsText; set => SetProperty(ref _notificationIdsText, value); }

    public IReadOnlyList<ProxyTypeOption> ProxyTypes { get; } =
    [
        new ProxyTypeOption(TelegramProxyType.None, "Без прокси"),
        new ProxyTypeOption(TelegramProxyType.Socks5, "SOCKS5"),
        new ProxyTypeOption(TelegramProxyType.Http, "HTTP")
    ];

    public ProxyTypeOption? SelectedProxyType
    {
        get => _selectedProxyType;
        set
        {
            if (SetProperty(ref _selectedProxyType, value)) OnPropertyChanged(nameof(IsProxyEnabled));
        }
    }

    public bool IsProxyEnabled => SelectedProxyType?.Value is TelegramProxyType.Socks5 or TelegramProxyType.Http;
    public string ProxyHost { get => _proxyHost; set => SetProperty(ref _proxyHost, value); }
    public string ProxyPortText { get => _proxyPortText; set => SetProperty(ref _proxyPortText, value); }
    public string ProxyUsername { get => _proxyUsername; set => SetProperty(ref _proxyUsername, value); }
    public string ProxyPassword { get => _proxyPassword; set => SetProperty(ref _proxyPassword, value); }

    public bool NotifyStartStop { get => _notifyStartStop; set => SetProperty(ref _notifyStartStop, value); }
    public bool NotifyPlayers { get => _notifyPlayers; set => SetProperty(ref _notifyPlayers, value); }
    public bool NotifyCrash { get => _notifyCrash; set => SetProperty(ref _notifyCrash, value); }
    public bool NotifyBackups { get => _notifyBackups; set => SetProperty(ref _notifyBackups, value); }
    public bool NotifyResourceAlerts { get => _notifyResourceAlerts; set => SetProperty(ref _notifyResourceAlerts, value); }
    public string CpuThresholdText { get => _cpuThresholdText; set => SetProperty(ref _cpuThresholdText, value); }
    public string RamThresholdText { get => _ramThresholdText; set => SetProperty(ref _ramThresholdText, value); }
    public string CooldownText { get => _cooldownText; set => SetProperty(ref _cooldownText, value); }

    public BotStatus BotStatus
    {
        get => _botStatus;
        private set
        {
            if (SetProperty(ref _botStatus, value)) OnPropertyChanged(nameof(IsBotRunning));
        }
    }

    public bool IsBotRunning => BotStatus == BotStatus.Running;
    public string StatusDetail { get => _statusDetail; private set => SetProperty(ref _statusDetail, value); }
    public string BotUsernameText { get => _botUsernameText; private set => SetProperty(ref _botUsernameText, value); }
    public bool HasBotEvents => BotEvents.Count > 0;

    // Техническое обслуживание
    public IReadOnlyList<MaintenanceDurationOption> MaintenanceDurations { get; } =
    [
        new MaintenanceDurationOption(TimeSpan.FromMinutes(1), "1 минута"),
        new MaintenanceDurationOption(TimeSpan.FromMinutes(5), "5 минут"),
        new MaintenanceDurationOption(TimeSpan.FromMinutes(15), "15 минут"),
        new MaintenanceDurationOption(TimeSpan.FromMinutes(30), "30 минут"),
        new MaintenanceDurationOption(TimeSpan.FromHours(1), "1 час"),
        new MaintenanceDurationOption(TimeSpan.FromHours(6), "6 часов"),
        new MaintenanceDurationOption(TimeSpan.FromDays(1), "1 день"),
        new MaintenanceDurationOption(null, "Своё время…")
    ];

    public MaintenanceDurationOption? SelectedMaintenanceDuration
    {
        get => _selectedMaintenanceDuration;
        set
        {
            if (SetProperty(ref _selectedMaintenanceDuration, value)) OnPropertyChanged(nameof(IsMaintenanceCustom));
        }
    }

    public bool IsMaintenanceCustom => SelectedMaintenanceDuration is { Duration: null };
    public string MaintenanceCustomDurationText { get => _maintenanceCustomDurationText; set => SetProperty(ref _maintenanceCustomDurationText, value); }
    public bool MaintenanceActive
    {
        get => _maintenanceActive;
        private set
        {
            if (SetProperty(ref _maintenanceActive, value))
            {
                OnPropertyChanged(nameof(MaintenanceButtonText));
                OnPropertyChanged(nameof(MaintenanceToggleText));
            }
        }
    }
    public string MaintenanceStatusText { get => _maintenanceStatusText; private set => SetProperty(ref _maintenanceStatusText, value); }
    public string MaintenanceDetailText { get => _maintenanceDetailText; private set => SetProperty(ref _maintenanceDetailText, value); }
    public string MaintenanceMessageText { get => _maintenanceMessageText; set => SetProperty(ref _maintenanceMessageText, value); }
    public string MaintenanceButtonText => MaintenanceActive ? "⏹ Завершить обслуживание" : "🛠 Включить обслуживание";
    public string MaintenanceToggleText => MaintenanceActive ? "Завершить обслуживание" : "Включить обслуживание";
    public bool MaintenanceBusy
    {
        get => _maintenanceBusy;
        private set
        {
            if (SetProperty(ref _maintenanceBusy, value)) ToggleMaintenanceCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsTesting
    {
        get => _isTesting;
        private set
        {
            if (SetProperty(ref _isTesting, value)) TestConnectionCommand.RaiseCanExecuteChanged();
        }
    }

    public AsyncRelayCommand SaveAndApplyCommand { get; }
    public AsyncRelayCommand TestConnectionCommand { get; }
    public AsyncRelayCommand ToggleMaintenanceCommand { get; }
    public RelayCommand ClearLogCommand { get; }

    public TelegramViewModel(MainViewModel main, SettingsService settingsService, TelegramBotService bot, IDialogService dialogs, TelegramUserStore users, BlueMapService blueMap)
    {
        _main = main;
        _settingsService = settingsService;
        _bot = bot;
        _dialogs = dialogs;
        _usersViewModel = new TelegramUsersViewModel(main, users, bot, dialogs, settingsService);

        SaveAndApplyCommand = new AsyncRelayCommand(SaveAndApplyAsync);
        TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync, () => !IsTesting);
        ToggleMaintenanceCommand = new AsyncRelayCommand(ToggleMaintenanceAsync, () => !MaintenanceBusy);
        ClearLogCommand = new RelayCommand(() =>
        {
            BotEvents.Clear();
            OnPropertyChanged(nameof(HasBotEvents));
        });

        _bot.StatusChanged += OnBotStatusChanged;
        _bot.BotLog += OnBotLog;
        _bot.MaintenanceChanged += OnMaintenanceChanged;
        LoadFromSettings();
        UpdateBotState(_bot.Status, _bot.StatusDetail, _bot.BotUsername);
    }

    public void LoadFromSettings()
    {
        TelegramSettings t = _settingsService.Settings.Telegram;
        Enabled = t.Enabled;
        BotToken = t.BotToken;
        AdminIdsText = string.Join(", ", t.AdminIds);
        NotificationIdsText = string.Join(", ", t.NotificationChatIds);
        SelectedProxyType = ProxyTypes.FirstOrDefault(p => p.Value == t.ProxyType) ?? ProxyTypes[0];
        ProxyHost = string.IsNullOrWhiteSpace(t.ProxyHost) ? "127.0.0.1" : t.ProxyHost;
        ProxyPortText = (t.ProxyPort is >= 1 and <= 65535 ? t.ProxyPort : 1080).ToString();
        ProxyUsername = t.ProxyUsername ?? "";
        ProxyPassword = t.ProxyPassword ?? "";
        NotifyStartStop = t.NotifyStartStop;
        NotifyPlayers = t.NotifyPlayers;
        NotifyCrash = t.NotifyCrash;
        NotifyBackups = t.NotifyBackups;
        NotifyResourceAlerts = t.NotifyResourceAlerts;
        NotifyAutoShutdown = t.NotifyAutoShutdown;
        CpuThresholdText = t.CpuAlertThreshold.ToString();
        RamThresholdText = t.RamAlertThreshold.ToString();
        CooldownText = t.AlertCooldownMinutes.ToString();
        SelectedMaintenanceDuration ??= MaintenanceDurations[3];
        RefreshMaintenanceState();
    }

    private void OnMaintenanceChanged()
    {
        Application.Current?.Dispatcher.BeginInvoke(RefreshMaintenanceState);
    }

    private void RefreshMaintenanceState()
    {
        bool active = _bot.IsMaintenanceActive;
        DateTimeOffset? until = _bot.MaintenanceUntil;
        MaintenanceActive = active;
        string note = _bot.MaintenanceMessage ?? "";
        if (!string.Equals(_maintenanceMessageText, note, StringComparison.Ordinal)) MaintenanceMessageText = note;
        if (active)
        {
            MaintenanceStatusText = until is DateTimeOffset u
                ? $"Идёт обслуживание до {u.LocalDateTime:dd.MM.yyyy HH:mm}"
                : "Идёт обслуживание (завершение вручную)";
            string left = "";
            if (until is DateTimeOffset end)
            {
                TimeSpan rest = end - DateTimeOffset.Now;
                if (rest < TimeSpan.Zero) rest = TimeSpan.Zero;
                left = rest.TotalHours >= 1 ? $" Осталось: {(int)rest.TotalHours} ч {rest.Minutes} мин." : $" Осталось: {Math.Max(1, (int)Math.Ceiling(rest.TotalMinutes))} мин.";
            }
            MaintenanceDetailText = "Видят все. Служебные уведомления получают администраторы и beta-тестеры." + left;
        }
        else
        {
            MaintenanceStatusText = "Обслуживание не активно";
            MaintenanceDetailText = "При включении уведомление с временем и сообщением получат все пользователи.";
        }
    }

    private async Task ToggleMaintenanceAsync()
    {
        if (MaintenanceBusy) return;
        MaintenanceBusy = true;
        try
        {
            if (_bot.IsMaintenanceActive)
            {
                bool ok = await _dialogs.ConfirmAsync("Завершить техническое обслуживание?",
                    "Сервер снова станет доступен, обычные уведомления вернутся всем пользователям. Всем придёт сообщение о завершении обслуживания с временем и длительностью.",
                    "Завершить", "Отмена");
                if (!ok) return;
                (bool wasActive, int delivered, int total) = await _bot.StopMaintenanceAsync();
                RefreshMaintenanceState();
                if (wasActive)
                    _main.Notify(delivered > 0 ? $"Обслуживание завершено. Уведомление получили {delivered} из {total} пользователей." : "Обслуживание завершено. Уведомление не доставлено (бот выключен или нет получателей).",
                        delivered > 0 ? SnackbarKind.Success : SnackbarKind.Warning);
                return;
            }

            TimeSpan? duration = SelectedMaintenanceDuration?.Duration;
            if (duration == null)
            {
                string raw = (MaintenanceCustomDurationText ?? "").Trim();
                if (int.TryParse(raw, out int minutes) && minutes > 0) duration = TimeSpan.FromMinutes(minutes);
                else if (BanService.TryParseDuration(raw, out TimeSpan? parsed) && parsed != null) duration = parsed;
                if (duration == null)
                {
                    await _dialogs.AlertAsync("Проверьте время обслуживания",
                        "Введите время, например 30m, 2h, 1d или просто число минут (45). Допустимый срок — от 1 минуты до 30 дней.");
                    return;
                }
                if (duration < TimeSpan.FromMinutes(1) || duration > TimeSpan.FromDays(30))
                {
                    await _dialogs.AlertAsync("Проверьте время обслуживания", "Допустимый срок технического обслуживания — от 1 минуты до 30 дней.");
                    return;
                }
            }

            (DateTimeOffset until, int deliveredCount, int totalCount) = await _bot.StartMaintenanceAsync(duration.Value, MaintenanceMessageText);
            MaintenanceMessageText = _bot.MaintenanceMessage;
            RefreshMaintenanceState();
            if (deliveredCount > 0)
                _main.Notify($"Техническое обслуживание включено до {until.LocalDateTime:HH:mm}. Уведомление с временем и сообщением получили {deliveredCount} из {totalCount} пользователей.", SnackbarKind.Success);
            else
                _main.Notify($"Техническое обслуживание включено до {until.LocalDateTime:HH:mm}, но уведомление не доставлено: бот выключен или нет получателей.", SnackbarKind.Warning);
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось изменить режим обслуживания", ex.Message);
        }
        finally
        {
            MaintenanceBusy = false;
        }
    }

    public async Task ApplyFromSettingsAsync()
    {
        await _bot.ApplyAsync(_settingsService.Settings.Telegram);
    }

    private void OnBotStatusChanged(BotStatus status, string detail)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => UpdateBotState(status, detail, _bot.BotUsername));
    }

    private void OnBotLog(string message)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            BotEvents.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
            while (BotEvents.Count > MaxBotEvents) BotEvents.RemoveAt(0);
            OnPropertyChanged(nameof(HasBotEvents));
        });
    }

    private void UpdateBotState(BotStatus status, string detail, string? username)
    {
        BotStatus = status;
        StatusDetail = detail;
        BotUsernameText = string.IsNullOrWhiteSpace(username) ? "не подключён" : "@" + username;
    }

    private bool TryParseFields(out List<long> adminIds, out List<long> notificationIds, out string error)
    {
        error = "";
        adminIds = new List<long>();
        notificationIds = new List<long>();

        // Списки администраторов и получателей управляются через карточки пользователей (TelegramUserStore),
        // поля ручного ввода ID из интерфейса убраны — сохраняем актуальные списки из настроек как есть.
        adminIds = _settingsService.Settings.Telegram.AdminIds.ToList();
        notificationIds = _settingsService.Settings.Telegram.NotificationChatIds.ToList();

        string token = (BotToken ?? "").Trim();
        if (Enabled && string.IsNullOrWhiteSpace(token))
        {
            error = "Для включения бота укажите токен, полученный у @BotFather.";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(token) && !token.Contains(':'))
        {
            error = "Токен бота должен иметь вид 123456789:AA... — скопируйте его из @BotFather целиком.";
            return false;
        }

        if (!TryParseProxy(out _, out _, out _, out error)) return false;

        if (!TryParseInt(CpuThresholdText, 10, 100, "Порог CPU", out int cpu, out error)) return false;
        if (!TryParseInt(RamThresholdText, 10, 100, "Порог RAM", out int ram, out error)) return false;
        if (!TryParseInt(CooldownText, 1, 1440, "Пауза между уведомлениями", out int cooldown, out error)) return false;
        return true;
    }

    private bool TryParseProxy(out TelegramProxyType proxyType, out string proxyHost, out int proxyPort, out string error)
    {
        error = "";
        proxyType = SelectedProxyType?.Value ?? TelegramProxyType.None;
        proxyHost = (ProxyHost ?? "").Trim();
        proxyPort = 0;

        if (proxyType == TelegramProxyType.None)
        {
            proxyHost = string.IsNullOrWhiteSpace(proxyHost) ? "127.0.0.1" : proxyHost;
            proxyPort = int.TryParse((ProxyPortText ?? "").Trim(), out int p) && p is >= 1 and <= 65535 ? p : 1080;
            return true;
        }

        if (string.IsNullOrWhiteSpace(proxyHost))
        {
            error = "Укажите адрес прокси, например 127.0.0.1.";
            return false;
        }
        if (proxyHost.Contains("://", StringComparison.Ordinal) || proxyHost.Contains('/') || proxyHost.Contains('\\') || proxyHost.Any(char.IsWhiteSpace))
        {
            error = "В поле «Адрес прокси» укажите только IP или имя хоста, например 127.0.0.1 (без socks5:// и без порта). Порт указывается в соседнем поле.";
            return false;
        }
        if (!int.TryParse((ProxyPortText ?? "").Trim(), out proxyPort) || proxyPort is < 1 or > 65535)
        {
            error = "Порт прокси должен быть числом от 1 до 65535 (например, 1080 для SOCKS5 или 8080 для HTTP).";
            return false;
        }
        return true;
    }

    private static bool TryParseIdList(string? text, string fieldName, out List<long> ids, out string error)
    {
        error = "";
        ids = new List<long>();
        string[] parts = (text ?? "").Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (!long.TryParse(part.Trim(), out long id) || id == 0)
            {
                error = $"Поле «{fieldName}»: «{part}» не похоже на Telegram ID. ID — это число, например 123456789 или -1001234567890 для канала. Узнать свой ID можно командой /id в боте.";
                return false;
            }
            ids.Add(id);
        }
        ids = ids.Distinct().ToList();
        return true;
    }

    private async Task SaveAndApplyAsync()
    {
        if (!TryParseFields(out List<long> adminIds, out List<long> notificationIds, out string error))
        {
            await _dialogs.AlertAsync("Проверьте настройки Telegram", error);
            return;
        }

        if (!TryParseProxy(out TelegramProxyType proxyType, out string proxyHost, out int proxyPort, out error))
        {
            await _dialogs.AlertAsync("Проверьте настройки прокси", error);
            return;
        }

        TelegramSettings t = _settingsService.Settings.Telegram;
        t.Enabled = Enabled;
        t.BotToken = (BotToken ?? "").Trim();
        t.AdminIds = adminIds;
        t.NotificationChatIds = notificationIds;
        t.ProxyType = proxyType;
        t.ProxyHost = proxyHost;
        t.ProxyPort = proxyPort;
        t.ProxyUsername = (ProxyUsername ?? "").Trim();
        t.ProxyPassword = ProxyPassword ?? "";
        t.NotifyStartStop = NotifyStartStop;
        t.NotifyPlayers = NotifyPlayers;
        t.NotifyCrash = NotifyCrash;
        t.NotifyBackups = NotifyBackups;
        t.NotifyResourceAlerts = NotifyResourceAlerts;
        t.NotifyAutoShutdown = NotifyAutoShutdown;
        t.CpuAlertThreshold = int.Parse(CpuThresholdText.Trim());
        t.RamAlertThreshold = int.Parse(RamThresholdText.Trim());
        t.AlertCooldownMinutes = int.Parse(CooldownText.Trim());

        try
        {
            _settingsService.Save(_settingsService.Settings);
            await _bot.ApplyAsync(t);
            if (Enabled && adminIds.Count == 0)
                _main.Notify("Настройки сохранены. Бот запускается, но список администраторов пуст — отправьте боту /id и добавьте свой ID.", SnackbarKind.Warning);
            else if (Enabled)
                _main.Notify("Настройки Telegram сохранены. Бот подключается…", SnackbarKind.Success);
            else
                _main.Notify("Настройки Telegram сохранены. Бот выключен.", SnackbarKind.Info);
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось сохранить настройки Telegram", ex.Message);
        }
    }

    private async Task TestConnectionAsync()
    {
        string token = (BotToken ?? "").Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            await _dialogs.AlertAsync("Не указан токен", "Введите токен бота, полученный у @BotFather.");
            return;
        }

        if (!TryParseProxy(out TelegramProxyType proxyType, out string proxyHost, out int proxyPort, out string proxyError))
        {
            await _dialogs.AlertAsync("Проверьте настройки прокси", proxyError);
            return;
        }

        IsTesting = true;
        try
        {
            var proxySettings = new TelegramSettings
            {
                ProxyType = proxyType,
                ProxyHost = proxyHost,
                ProxyPort = proxyPort,
                ProxyUsername = (ProxyUsername ?? "").Trim(),
                ProxyPassword = ProxyPassword ?? ""
            };
            BotIdentity identity = await _bot.TestConnectionAsync(token, proxySettings);
            await _dialogs.AlertAsync("Подключение успешно",
                $"Бот: @{identity.Username}\nID бота: {identity.Id}\n\nТеперь укажите ваш Telegram ID в поле «ID администраторов», включите бота и нажмите «Сохранить и применить».");
            _main.Notify($"Токен действителен: @{identity.Username}", SnackbarKind.Success);
        }
        catch (TelegramApiException ex) when (ex.ErrorCode is 401 or 404)
        {
            await _dialogs.AlertAsync("Неверный токен", "Telegram отклонил токен. Скопируйте токен из @BotFather ещё раз и проверьте, что он не содержит лишних пробелов.");
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось проверить токен", ex.Message);
        }
        finally
        {
            IsTesting = false;
        }
    }

    private static bool TryParseInt(string? text, int min, int max, string fieldName, out int value, out string error)
    {
        error = "";
        if (!int.TryParse((text ?? "").Trim(), out value))
        {
            error = $"Поле «{fieldName}» должно быть целым числом.";
            return false;
        }
        if (value < min || value > max)
        {
            error = $"Поле «{fieldName}» должно быть в диапазоне от {min} до {max}.";
            return false;
        }
        return true;
    }

    public void Dispose()
    {
        _bot.StatusChanged -= OnBotStatusChanged;
        _bot.BotLog -= OnBotLog;
        _bot.MaintenanceChanged -= OnMaintenanceChanged;
        _usersViewModel.Dispose();
    }
}
