using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed class TelegramUserItemViewModel
{
    public long Id { get; init; }
    public string DisplayName { get; init; } = "";
    public string UsernameText { get; init; } = "";
    public string StatusText { get; init; } = "";
    public TelegramUserStatus Status { get; init; }
    public bool HasContacted { get; init; }
    public bool IsBetaTester { get; init; }
    public bool CanBeBetaTester { get; init; }
    public bool CanJoinBeta => CanBeBetaTester && !IsBetaTester;
    public bool CanLeaveBeta => CanBeBetaTester && IsBetaTester;
    public bool ShowWarning => !HasContacted;
    public ImageSource? Avatar { get; init; }
    public bool HasAvatar => Avatar != null;
    public string Initial { get; init; } = "?";
    public Brush Background { get; init; } = Brushes.SteelBlue;
    public bool IsPending => Status == TelegramUserStatus.Pending;
    public bool IsApproved => Status == TelegramUserStatus.Approved;
    public bool IsAdmin => Status == TelegramUserStatus.Admin;
    public bool IsBlocked => Status == TelegramUserStatus.Blocked;
    public bool CanRemove => IsApproved || IsAdmin;
    public bool CanBlock => !IsBlocked;
}

public sealed class TelegramUsersViewModel : ObservableObject, IDisposable
{
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x2E, 0x6B, 0x8A), Color.FromRgb(0x3B, 0x7A, 0x5A), Color.FromRgb(0x7A, 0x4E, 0x9A),
        Color.FromRgb(0x9A, 0x5B, 0x3B), Color.FromRgb(0x8A, 0x3B, 0x5A), Color.FromRgb(0x4E, 0x5F, 0x9A),
        Color.FromRgb(0x6B, 0x7A, 0x2E), Color.FromRgb(0x2E, 0x7A, 0x7A)
    ];

    private readonly MainViewModel _main;
    private readonly TelegramUserStore _store;
    private readonly TelegramBotService _bot;
    private readonly IDialogService _dialogs;
    private readonly SettingsService _settings;

    private string _filter = "all";
    private string _searchText = "";
    private string _searchUserIdText = "";
    private string _lookupStatus = "";
    private TelegramUserItemViewModel? _foundUser;
    private TelegramUser? _resolvedUser;
    private string _addStatus = "";
    private int _pendingCount;
    private readonly HashSet<long> _enriching = new();

    public ObservableCollection<TelegramUserItemViewModel> FilteredUsers { get; } = new();
    public string Filter { get => _filter; private set { if (SetProperty(ref _filter, value)) { OnPropertyChanged(nameof(IsAllFilter)); OnPropertyChanged(nameof(IsPendingFilter)); OnPropertyChanged(nameof(IsBlockedFilter)); Refresh(); } } }
    public bool IsAllFilter => _filter == "all";
    public bool IsPendingFilter => _filter == "pending";
    public bool IsBlockedFilter => _filter == "blocked";
    public string SearchText { get => _searchText; set { if (SetProperty(ref _searchText, value)) Refresh(); } }
    public int PendingCount { get => _pendingCount; private set { if (SetProperty(ref _pendingCount, value)) OnPropertyChanged(nameof(PendingTabText)); } }
    public string PendingTabText => PendingCount > 0 ? $"Ожидают одобрения ({PendingCount})" : "Ожидают одобрения";
    public bool HasUsers => FilteredUsers.Count > 0;
    public bool HasNoUsers => FilteredUsers.Count == 0;

    // Ручное добавление по ID / @username
    public string SearchUserIdText { get => _searchUserIdText; set { if (SetProperty(ref _searchUserIdText, value)) { LookupStatus = ""; FoundUser = null; _resolvedUser = null; AddStatus = ""; } } }
    public string LookupStatus { get => _lookupStatus; private set { if (SetProperty(ref _lookupStatus, value)) OnPropertyChanged(nameof(HasLookupStatus)); } }
    public bool HasLookupStatus => !string.IsNullOrWhiteSpace(LookupStatus);
    public string AddStatus { get => _addStatus; private set { if (SetProperty(ref _addStatus, value)) OnPropertyChanged(nameof(HasAddStatus)); } }
    public bool HasAddStatus => !string.IsNullOrWhiteSpace(AddStatus);
    public TelegramUserItemViewModel? FoundUser { get => _foundUser; private set { if (SetProperty(ref _foundUser, value)) OnPropertyChanged(nameof(HasFoundUser)); } }
    public bool HasFoundUser => _foundUser != null;

    public RelayCommand<string> SetFilterCommand { get; }
    public AsyncRelayCommand SearchUserCommand { get; }
    public RelayCommand AddFoundUserCommand { get; }
    public AsyncRelayCommand<TelegramUserItemViewModel> ApproveCommand { get; }
    public AsyncRelayCommand<TelegramUserItemViewModel> DenyCommand { get; }
    public AsyncRelayCommand<TelegramUserItemViewModel> BlockCommand { get; }
    public AsyncRelayCommand<TelegramUserItemViewModel> UnblockCommand { get; }
    public AsyncRelayCommand<TelegramUserItemViewModel> PromoteCommand { get; }
    public AsyncRelayCommand<TelegramUserItemViewModel> DemoteCommand { get; }
    public AsyncRelayCommand<TelegramUserItemViewModel> ToggleBetaCommand { get; }
    public AsyncRelayCommand<TelegramUserItemViewModel> RemoveCommand { get; }

    public TelegramUsersViewModel(MainViewModel main, TelegramUserStore store, TelegramBotService bot, IDialogService dialogs, SettingsService settings)
    {
        _main = main;
        _store = store;
        _bot = bot;
        _dialogs = dialogs;
        _settings = settings;
        SetFilterCommand = new RelayCommand<string>(key => { if (!string.IsNullOrWhiteSpace(key)) Filter = key; });
        SearchUserCommand = new AsyncRelayCommand(SearchUserAsync);
        AddFoundUserCommand = new RelayCommand(AddFoundUser, () => _resolvedUser != null);
        ApproveCommand = new AsyncRelayCommand<TelegramUserItemViewModel>(u => ApproveAsync(u));
        DenyCommand = new AsyncRelayCommand<TelegramUserItemViewModel>(u => RejectAsync(u));
        BlockCommand = new AsyncRelayCommand<TelegramUserItemViewModel>(u => BlockAsync(u, "🚫 Пользователь заблокирован."));
        UnblockCommand = new AsyncRelayCommand<TelegramUserItemViewModel>(u => UnblockAsync(u));
        PromoteCommand = new AsyncRelayCommand<TelegramUserItemViewModel>(u => PromoteAsync(u));
        DemoteCommand = new AsyncRelayCommand<TelegramUserItemViewModel>(u => DemoteAsync(u));
        ToggleBetaCommand = new AsyncRelayCommand<TelegramUserItemViewModel>(u => ToggleBetaAsync(u));
        RemoveCommand = new AsyncRelayCommand<TelegramUserItemViewModel>(u => RemoveAsync(u));
        _store.UsersChanged += OnChanged;
        Refresh();
    }

    private void OnChanged() => Application.Current?.Dispatcher.BeginInvoke(Refresh);

    public void Refresh()
    {
        IReadOnlyList<TelegramUser> all = _store.GetUsers();
        PendingCount = all.Count(u => u.Status == TelegramUserStatus.Pending);
        IEnumerable<TelegramUser> filtered = all;
        if (_filter == "pending") filtered = filtered.Where(u => u.Status == TelegramUserStatus.Pending);
        else if (_filter == "blocked") filtered = filtered.Where(u => u.Status == TelegramUserStatus.Blocked);
        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            string q = _searchText.Trim().TrimStart('@').ToLowerInvariant();
            filtered = filtered.Where(u => u.Id.ToString().Contains(q) || u.DisplayName.ToLowerInvariant().Contains(q) || u.Username.ToLowerInvariant().Contains(q));
        }
        FilteredUsers.Clear();
        foreach (TelegramUser u in filtered) FilteredUsers.Add(ToItem(u));
        OnPropertyChanged(nameof(HasUsers));
        OnPropertyChanged(nameof(HasNoUsers));

        // Для пользователей без имени/username (например, добавленных по ID или из старых настроек)
        // запрашиваем профиль через getChat в фоне.
        foreach (TelegramUser u in all.Where(NeedsEnrichment))
            _ = EnrichAsync(u.Id);
    }

    private static bool NeedsEnrichment(TelegramUser u) =>
        string.IsNullOrWhiteSpace(u.Username) &&
        (string.IsNullOrWhiteSpace(u.FirstName) || u.FirstName.StartsWith("Пользователь", StringComparison.OrdinalIgnoreCase) ||
         u.FirstName is "Администратор" or "Получатель");

    private async Task EnrichAsync(long id)
    {
        if (!_enriching.Add(id)) return;
        try
        {
            TelegramUser? info = await _bot.ResolveUserAsync(id.ToString());
            if (info != null && (!string.IsNullOrWhiteSpace(info.Username) || (!string.IsNullOrWhiteSpace(info.FirstName) && !info.FirstName.StartsWith("Пользователь", StringComparison.OrdinalIgnoreCase))))
                _store.UpdateProfile(id, info.FirstName, info.LastName, info.Username);
            await _bot.RefreshAvatarAsync(id);
        }
        catch { /* ignore */ }
        finally { _enriching.Remove(id); }
    }

    private TelegramUserItemViewModel ToItem(TelegramUser u)
    {
        ImageSource? avatar = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(u.AvatarFile) && File.Exists(u.AvatarFile))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(File.ReadAllBytes(u.AvatarFile));
                bmp.EndInit();
                bmp.Freeze();
                avatar = bmp;
            }
        }
        catch { /* ignore */ }
        string name = u.DisplayName;
        string initial = string.IsNullOrWhiteSpace(name) ? "?" : char.ToUpperInvariant(name.TrimStart('@')[0]).ToString();
        Color c = Palette[(int)(Math.Abs(u.Id) % Palette.Length)];
        return new TelegramUserItemViewModel
        {
            Id = u.Id,
            DisplayName = name,
            UsernameText = u.UsernameText,
            StatusText = u.StatusText,
            Status = u.Status,
            HasContacted = u.HasContacted,
            IsBetaTester = u.IsBetaTester,
            CanBeBetaTester = u.CanBeBetaTester,
            Avatar = avatar,
            Initial = initial,
            Background = new SolidColorBrush(c)
        };
    }

    private async Task SearchUserAsync()
    {
        string query = (SearchUserIdText ?? "").Trim();
        if (query.Length == 0)
        {
            LookupStatus = "Введите ID (например, 123456789) или @username.";
            return;
        }
        LookupStatus = "Ищем пользователя в Telegram…";
        FoundUser = null;
        _resolvedUser = null;
        AddFoundUserCommand.RaiseCanExecuteChanged();
        TelegramUser? user = await _bot.ResolveUserAsync(query);
        if (user == null)
        {
            LookupStatus = "Пользователь не найден. Проверьте ID или @username.";
            return;
        }
        _resolvedUser = user;
        FoundUser = ToItem(user);
        LookupStatus = user.HasContacted
            ? "Пользователь найден в Telegram."
            : "Telegram не отдаёт имя и username для этого ID, пока пользователь не нажмёт /start в боте. Добавить можно по ID.";
        AddFoundUserCommand.RaiseCanExecuteChanged();
    }

    private void AddFoundUser()
    {
        if (_resolvedUser == null) return;
        TelegramUser added = _store.AddManual(_resolvedUser.Id, _resolvedUser.FirstName, _resolvedUser.LastName, _resolvedUser.Username, _resolvedUser.HasContacted);
        if (!string.IsNullOrWhiteSpace(_resolvedUser.AvatarFile)) _store.SetAvatar(added.Id, _resolvedUser.AvatarFile);
        if (_resolvedUser.HasContacted)
            _ = _bot.SendTextToUserAsync(added.Id, TelegramBotService.BuildWelcomeText(ServerName, added.Status == TelegramUserStatus.Admin));
        AddStatus = added.HasContacted
            ? $"Пользователь {added.DisplayName} добавлен в список.{(added.HasContacted ? "" : "")}"
            : $"⚠️ Пользователь {added.DisplayName} добавлен, но он ещё не писал боту — он должен нажать /start, чтобы получать сообщения.";
        FoundUser = null;
        _resolvedUser = null;
        SearchUserIdText = "";
        AddFoundUserCommand.RaiseCanExecuteChanged();
        Refresh();
    }

    private string ServerName => _settings.Settings.Server.ServerDisplayName;

    public async Task ApproveAsync(TelegramUserItemViewModel? item)
    {
        if (item == null) return;
        _store.Approve(item.Id);
        bool sent = false;
        if (item.HasContacted)
            sent = await _bot.SendTextToUserAsync(item.Id, TelegramBotService.BuildWelcomeText(ServerName, item.IsAdmin));
        _main.Notify(sent || !item.HasContacted
            ? $"Пользователь {item.DisplayName} одобрен."
            : $"Пользователь {item.DisplayName} одобрен, но сообщение не доставлено (возможно, он не запускал бота).", sent || !item.HasContacted ? SnackbarKind.Success : SnackbarKind.Warning);
        Refresh();
    }

    public async Task BlockAsync(TelegramUserItemViewModel? item, string message)
    {
        if (item == null) return;
        bool ok = await _dialogs.ConfirmAsync("Заблокировать пользователя?", $"Заблокировать {item.DisplayName} ({item.UsernameText})?\nБот будет отвечать ему: «Вы заблокированы, свяжитесь с администрацией для разблокировки» и не будет присылать уведомления.", "Заблокировать", "Отмена");
        if (!ok) return;
        _store.Block(item.Id);
        if (item.HasContacted) await _bot.SendTextToUserAsync(item.Id, "🚫 Вы заблокированы. Свяжитесь с администрацией для разблокировки.");
        _main.Notify(message + $" ({item.DisplayName})", SnackbarKind.Info);
        Refresh();
    }

    public async Task RejectAsync(TelegramUserItemViewModel? item)
    {
        if (item == null) return;
        _store.Reject(item.Id);
        if (item.HasContacted)
            await _bot.SendTextToUserAsync(item.Id, "❌ Ваша заявка на доступ к серверу отклонена.");
        _main.Notify($"Заявка пользователя {item.DisplayName} отклонена.", SnackbarKind.Info);
        Refresh();
    }

    public async Task RemoveAsync(TelegramUserItemViewModel? item)
    {
        if (item == null) return;
        bool ok = await _dialogs.ConfirmAsync("Удалить пользователя?", $"Удалить {item.DisplayName} ({item.UsernameText}) из списка пользователей?\nПользователь не будет заблокирован, но перестанет получать уведомления. Чтобы вернуть доступ, его нужно будет снова добавить или одобрить заявку.", "Удалить", "Отмена");
        if (!ok) return;
        _store.Remove(item.Id);
        if (item.HasContacted) await _bot.SendTextToUserAsync(item.Id, "❌ Вас удалили из списка пользователей сервера.");
        _main.Notify($"Пользователь {item.DisplayName} удалён из списка.", SnackbarKind.Info);
        Refresh();
    }

    public async Task UnblockAsync(TelegramUserItemViewModel? item)
    {
        if (item == null) return;
        _store.Unblock(item.Id);
        if (item.HasContacted) await _bot.SendTextToUserAsync(item.Id, "♻️ Вы разблокированы. Доступ появится после одобрения администрации.");
        _main.Notify($"Пользователь {item.DisplayName} разблокирован и перемещён в ожидающие одобрения.", SnackbarKind.Info);
        Refresh();
    }

    public async Task PromoteAsync(TelegramUserItemViewModel? item)
    {
        if (item == null) return;
        _store.Promote(item.Id);
        if (item.HasContacted) await _bot.SendTextToUserAsync(item.Id, "⭐ Вам выданы права администратора сервера.");
        _main.Notify($"Пользователь {item.DisplayName} назначен администратором.", SnackbarKind.Success);
        Refresh();
    }

    public async Task DemoteAsync(TelegramUserItemViewModel? item)
    {
        if (item == null) return;
        _store.Demote(item.Id);
        if (item.HasContacted) await _bot.SendTextToUserAsync(item.Id, "Права администратора сняты.");
        _main.Notify($"Пользователь {item.DisplayName} больше не администратор.", SnackbarKind.Info);
        Refresh();
    }

    public async Task ToggleBetaAsync(TelegramUserItemViewModel? item)
    {
        if (item == null) return;
        if (!item.CanBeBetaTester)
        {
            _main.Notify("В beta-тест можно добавить только одобренного пользователя или администратора.", SnackbarKind.Warning);
            return;
        }
        bool enable = !item.IsBetaTester;
        if (!_store.SetBeta(item.Id, enable))
        {
            Refresh();
            return;
        }
        if (item.HasContacted)
        {
            await _bot.SendTextToUserAsync(item.Id, enable
                ? "🧪 Вы добавлены в beta-тест. Теперь вам будут приходить уведомления о техническом обслуживании сервера."
                : "👋 Вы больше не участвуете в beta-тесте.");
        }
        _main.Notify(enable
            ? $"Пользователь {item.DisplayName} добавлен в beta-тест."
            : $"Пользователь {item.DisplayName} убран из beta-теста.", enable ? SnackbarKind.Success : SnackbarKind.Info);
        Refresh();
    }

    public void Dispose()
    {
        _store.UsersChanged -= OnChanged;
    }
}
