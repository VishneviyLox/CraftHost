using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

/// <summary>Строка списка поиска предметов в редакторе инвентаря.</summary>
public sealed class ItemPickerEntry
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public ImageSource? Icon { get; init; }
    public bool HasIcon => Icon != null;
    public string IconLetter => string.IsNullOrEmpty(Name) ? "?" : char.ToUpperInvariant(Name[0]).ToString();
}

/// <summary>Слот инвентаря в сетке «как в игре»: иконка, количество, выделение.</summary>
public sealed class InventorySlotViewModel : ObservableObject
{
    private string _itemId = "";
    private int _count;
    private ImageSource? _icon;
    private bool _isSelected;
    private string _description = "";
    private string _displayName = "";

    public int Slot { get; init; }
    public string SlotLabel => PlayersViewModel.GetSlotLabel(Slot);
    public string ShortLabel { get; init; } = "";

    public bool HasItem => _count > 0 && !string.IsNullOrWhiteSpace(_itemId);
    public string ItemId => _itemId;
    public int Count => _count;
    public string CountText => _count > 1 ? _count.ToString() : "";
    public ImageSource? Icon => _icon;
    public bool HasIcon => _icon != null;
    public bool ShowLetter => HasItem && _icon == null;
    public string Description => _description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(_description);
    public string IconLetter
    {
        get
        {
            string name = DisplayName;
            return string.IsNullOrEmpty(name) ? "?" : char.ToUpperInvariant(name[0]).ToString();
        }
    }
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_displayName)) return _displayName;
            string id = _itemId ?? "";
            int colon = id.IndexOf(':');
            string path = colon >= 0 ? id[(colon + 1)..] : id;
            if (string.IsNullOrWhiteSpace(path)) return "";
            string pretty = path.Replace('_', ' ').Replace('/', ' ');
            return char.ToUpperInvariant(pretty[0]) + pretty[1..];
        }
    }

    public string Tooltip => HasItem
        ? $"{DisplayName} ×{_count}\n{_itemId}\nСлот {Slot} · {SlotLabel}"
        : $"Пусто · слот {Slot} · {SlotLabel}";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public void SetItem(string id, int count, ImageSource? icon, string description = "", string displayName = "")
    {
        _itemId = id;
        _count = count;
        _icon = icon;
        _description = description ?? "";
        _displayName = displayName ?? "";
        NotifyAll();
    }

    public void Clear()
    {
        _itemId = "";
        _count = 0;
        _icon = null;
        _description = "";
        _displayName = "";
        NotifyAll();
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(HasItem));
        OnPropertyChanged(nameof(ItemId));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(HasIcon));
        OnPropertyChanged(nameof(ShowLetter));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(IconLetter));
        OnPropertyChanged(nameof(Tooltip));
    }
}

public sealed partial class PlayersViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly ServerManager _server;
    private readonly PlayerService _players;
    private readonly BanService _bans;
    private readonly ItemIconService _itemIcons;
    private readonly ItemCatalogService _catalog;
    private readonly IDialogService _dialogs;
    private readonly SettingsService _settingsService;
    private readonly PlayerVisualService _visuals;
    private readonly Dictionary<string, ImageSource> _avatars = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _avatarLoading = new(StringComparer.OrdinalIgnoreCase);
    private ImageSource? _characterImage;
    private ImageSource? _selectedAvatar;

    private PlayerRecord? _selectedPlayer;
    private string _searchText = "";
    private bool _onlineOnly;
    private bool _onlyBanned;
    private int _onlineCount;
    private int _totalCount;
    private int _bannedCount;
    private string _selectedBanInfo = "";
    private bool _selectedAdminSendBlocked;
    private bool _suppressAdminSendBlock;

    private bool _selectedIsOnline;
    private bool _selectedIsBanned;
    private bool _selectedIsOp;
    private bool _selectedIsWhitelisted;
    private bool _selectedHasData;
    private string _selectedName = "";
    private string _selectedUuid = "";
    private string _selectedFlagsText = "";
    private string _selectedLastSeenText = "";
    private string _selectedInventoryText = "";
    private string _selectedGameModeName = "";
    private string _selectedXpLevelText = "";
    private string _selectedHealthText = "";
    private string _selectedFoodText = "";
    private string _selectedGameMode = "survival";

    private bool _isInventoryOpen;
    private string _inventoryTitle = "";
    private string _inventoryXpText = "0";
    private string _inventoryHealthText = "20";
    private string _inventoryFoodText = "20";
    private string _inventoryStatusText = "";
    private InventorySlotViewModel? _selectedSlot;
    private string _editItemId = "";
    private string _editItemCount = "1";
    private string _itemSearchText = "";
    private ItemPickerEntry? _selectedPickerItem;
    private string _itemPickerHint = "";
    private bool _suppressPickerSelection;
    private readonly DispatcherTimer _pickerDebounce;
    private CancellationTokenSource? _pickerCts;
    private int _pickerVersion;

    public ObservableCollection<ItemPickerEntry> ItemPickerResults { get; } = new();
    public string ItemSearchText
    {
        get => _itemSearchText;
        set
        {
            if (!SetProperty(ref _itemSearchText, value)) return;
            // Не ищем на каждую букву: ждём паузу 280 мс, затем ищем в фоне и догружаем список порциями.
            _pickerDebounce.Stop();
            _pickerDebounce.Start();
        }
    }
    public string ItemPickerHint { get => _itemPickerHint; private set => SetProperty(ref _itemPickerHint, value); }
    public ItemPickerEntry? SelectedPickerItem
    {
        get => _selectedPickerItem;
        set
        {
            if (!SetProperty(ref _selectedPickerItem, value)) return;
            if (_suppressPickerSelection || value == null) return;
            EditItemId = value.Id;
            InventoryStatusText = $"Выбран: {value.Name}";
        }
    }

    public ObservableCollection<PlayerRecord> Players { get; } = new();
    public ObservableCollection<InventorySlotViewModel> ArmorSlots { get; } = new();
    public ObservableCollection<InventorySlotViewModel> OffhandSlots { get; } = new();
    public ObservableCollection<InventorySlotViewModel> MainSlots { get; } = new();
    public ObservableCollection<InventorySlotViewModel> HotbarSlots { get; } = new();
    public ObservableCollection<InventorySlotViewModel> ExtraSlots { get; } = new();

    public IReadOnlyList<string> GameModeOptions { get; } = ["survival", "creative", "adventure", "spectator"];

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value)) Refresh();
        }
    }

    public bool OnlineOnly
    {
        get => _onlineOnly;
        set
        {
            if (!SetProperty(ref _onlineOnly, value)) return;
            if (value && _onlyBanned)
            {
                _onlyBanned = false;
                OnPropertyChanged(nameof(OnlyBanned));
            }
            Refresh();
        }
    }

    public bool OnlyBanned
    {
        get => _onlyBanned;
        set
        {
            if (!SetProperty(ref _onlyBanned, value)) return;
            if (value && _onlineOnly)
            {
                _onlineOnly = false;
                OnPropertyChanged(nameof(OnlineOnly));
            }
            Refresh();
        }
    }

    public int OnlineCount { get => _onlineCount; private set { if (SetProperty(ref _onlineCount, value)) OnPropertyChanged(nameof(SummaryText)); } }
    public int TotalCount { get => _totalCount; private set { if (SetProperty(ref _totalCount, value)) OnPropertyChanged(nameof(SummaryText)); } }
    public int BannedCount { get => _bannedCount; private set { if (SetProperty(ref _bannedCount, value)) OnPropertyChanged(nameof(SummaryText)); } }
    public string SummaryText => $"Онлайн: {OnlineCount} · Всего в мире: {TotalCount} · Забанено: {BannedCount}";
    public bool HasPlayers => Players.Count > 0;
    public string BannedListHeader => OnlyBanned ? $"ЗАБАНЕННЫЕ ИГРОКИ ({Players.Count})" : "СПИСОК ИГРОКОВ";

    private readonly PlayerStatisticsService _playerStatsService = new();
    private PlayerStatisticsViewModel? _playerStats;
    public PlayerStatisticsViewModel? PlayerStats { get => _playerStats; private set { if (SetProperty(ref _playerStats, value)) { OnPropertyChanged(nameof(HasPlayerStats)); OnPropertyChanged(nameof(ShowPlayerStatsEmpty)); } } }
    public bool HasPlayerStats => _playerStats?.HasData == true;
    public bool ShowPlayerStatsEmpty => SelectedPlayer != null && _playerStats is not { HasData: true };

    private bool _isPlayerStatsDetailOpen;
    private string _playerStatsDetailTitle = "";
    private string _playerStatsDetailSearch = "";
    private string _playerStatsDetailSummary = "";
    private string _statsDetailFootnote = "";
    private string _statsDetailTab = "kills";
    private string _statsDetailIconDir = "";
    private string _statsDetailIconVer = "";
    private PlayerStatisticsData? _detailData;
    private List<PlayerStatDetailRow> _detailMaster = new();

    public bool IsPlayerStatsDetailOpen { get => _isPlayerStatsDetailOpen; private set => SetProperty(ref _isPlayerStatsDetailOpen, value); }
    public string PlayerStatsDetailTitle { get => _playerStatsDetailTitle; private set => SetProperty(ref _playerStatsDetailTitle, value); }
    public string PlayerStatsDetailSearch { get => _playerStatsDetailSearch; set { if (SetProperty(ref _playerStatsDetailSearch, value)) ApplyStatsDetailFilter(); } }
    public string PlayerStatsDetailSummary { get => _playerStatsDetailSummary; private set => SetProperty(ref _playerStatsDetailSummary, value); }
    public string StatsDetailFootnote { get => _statsDetailFootnote; private set => SetProperty(ref _statsDetailFootnote, value); }
    public string StatsDetailTab { get => _statsDetailTab; private set => SetProperty(ref _statsDetailTab, value); }
    public ObservableCollection<PlayerStatDetailRow> PlayerStatsDetailRows { get; } = new();

    public RelayCommand OpenPlayerStatsDetailCommand { get; }
    public RelayCommand ClosePlayerStatsDetailCommand { get; }
    public RelayCommand<string> SelectStatsDetailTabCommand { get; }

    private void OpenPlayerStatsDetail()
    {
        if (SelectedPlayer == null) return;
        ServerSettings s = _settingsService.Settings.Server;
        _detailData = _playerStatsService.Load(s.ServerDirectory, s.LevelName, SelectedPlayer.Uuid);
        _statsDetailIconDir = s.ServerDirectory;
        _statsDetailIconVer = s.MinecraftVersion;
        PlayerStatsDetailTitle = $"Подробная статистика · {SelectedPlayer.Name}";
        _playerStatsDetailSearch = "";
        OnPropertyChanged(nameof(PlayerStatsDetailSearch));
        RebuildStatsDetailMaster();
        IsPlayerStatsDetailOpen = true;
        _ = WarmStatsDetailIconsAsync();
    }

    private void SelectStatsDetailTab(string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab) || _detailData == null) return;
        StatsDetailTab = tab;
        RebuildStatsDetailMaster();
        _ = WarmStatsDetailIconsAsync();
    }

    private void RebuildStatsDetailMaster()
    {
        if (_detailData == null) { _detailMaster = new List<PlayerStatDetailRow>(); return; }
        _detailMaster = PlayerStatDetailPresenter.BuildTabRows(_detailData, StatsDetailTab, _catalog);
        ApplyStatsDetailFilter();
    }

    private void ApplyStatsDetailFilter()
    {
        string q = (_playerStatsDetailSearch ?? "").Trim().ToLowerInvariant();
        IEnumerable<PlayerStatDetailRow> filtered = _detailMaster;
        foreach (string token in q.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string t = token;
            filtered = filtered.Where(r => r.Name.ToLowerInvariant().Contains(t, StringComparison.Ordinal) ||
                                           r.ItemId.ToLowerInvariant().Contains(t, StringComparison.Ordinal));
        }
        var list = filtered.ToList();
        PlayerStatsDetailRows.Clear();
        foreach (var r in list) PlayerStatsDetailRows.Add(r);

        if (StatsDetailTab == "custom")
            PlayerStatsDetailSummary = list.Count == _detailMaster.Count ? $"Параметров: {list.Count}" : $"Показано: {list.Count} из {_detailMaster.Count}";
        else
        {
            long sum = list.Sum(r => r.RawValue);
            string sumText = sum < 10000 ? PlayerStatisticsService.FormatExact(sum) : $"{PlayerStatisticsService.FormatCompact(sum)} ({PlayerStatisticsService.FormatExact(sum)})";
            PlayerStatsDetailSummary = $"Сумма: {sumText} · строк: {list.Count}";
        }

        StatsDetailFootnote = StatsDetailTab switch
        {
            "kills" => "Игра не хранит места и координаты убийств — группировка по существам и источнику (мод).",
            "mined" => "Счётчик mined — все сломанные блоки; сумма справа считается только по найденным строкам.",
            "used" => "Игра считает установку блоков вместе с использованием предметов (счётчик used).",
            "items" => "Крафт, подбор и выбрасывание — вид действия указан под названием предмета.",
            _ => ""
        };
    }

    private async Task WarmStatsDetailIconsAsync()
    {
        if (string.IsNullOrWhiteSpace(_statsDetailIconDir)) return;
        string dir = _statsDetailIconDir, ver = _statsDetailIconVer;
        var targets = _detailMaster.Where(r => r.IsItemRow).ToList();
        if (targets.Count == 0) return;
        try { await _itemIcons.EnsureIndexForAsync(dir, false, CancellationToken.None, ver); } catch { return; }
        await Task.Run(() =>
        {
            foreach (var row in targets)
            {
                ImageSource? img = _itemIcons.GetIconFor(row.ItemId, dir, false, ver);
                if (img == null) continue;
                Action set = () => row.Icon = img;
                var d = System.Windows.Application.Current?.Dispatcher;
                if (d != null && !d.CheckAccess()) d.BeginInvoke(set); else set();
            }
        });
    }

    private void LoadSelectedPlayerStats(PlayerRecord? p)
    {
        if (p == null || string.IsNullOrWhiteSpace(p.Uuid)) { PlayerStats = null; OnPropertyChanged(nameof(ShowPlayerStatsEmpty)); return; }
        ServerSettings s = _settingsService.Settings.Server;
        PlayerStatisticsData data = _playerStatsService.Load(s.ServerDirectory, s.LevelName, p.Uuid);
        PlayerStats = PlayerStatisticsViewModel.Build(data, _catalog);
        OnPropertyChanged(nameof(ShowPlayerStatsEmpty));
    }

    public PlayerRecord? SelectedPlayer
    {
        get => _selectedPlayer;
        set
        {
            if (!SetProperty(ref _selectedPlayer, value)) return;
            ApplySelectedPlayer(value);
        }
    }

    public bool SelectedIsOnline { get => _selectedIsOnline; private set { if (SetProperty(ref _selectedIsOnline, value)) { OnPropertyChanged(nameof(SelectedStatusText)); RefreshCommands(); } } }
    public bool SelectedIsBanned { get => _selectedIsBanned; private set { if (SetProperty(ref _selectedIsBanned, value)) { OnPropertyChanged(nameof(BanButtonText)); OnPropertyChanged(nameof(SelectedStatusText)); } } }
    public string SelectedBanInfo { get => _selectedBanInfo; private set { if (SetProperty(ref _selectedBanInfo, value)) OnPropertyChanged(nameof(HasSelectedBanInfo)); } }
    public bool HasSelectedBanInfo => !string.IsNullOrWhiteSpace(SelectedBanInfo);
    public ImageSource? SelectedAvatar { get => _selectedAvatar; private set { if (SetProperty(ref _selectedAvatar, value)) OnPropertyChanged(nameof(HasSelectedAvatar)); } }
    public bool HasSelectedAvatar => _selectedAvatar != null;
    public ImageSource? CharacterImage { get => _characterImage; private set { if (SetProperty(ref _characterImage, value)) OnPropertyChanged(nameof(HasCharacterImage)); } }
    public bool HasCharacterImage => _characterImage != null;

    public bool SelectedAdminSendBlocked
    {
        get => _selectedAdminSendBlocked;
        set
        {
            if (!SetProperty(ref _selectedAdminSendBlocked, value)) return;
            if (_suppressAdminSendBlock || SelectedPlayer == null) return;
            AdminCommandScript.SetBlocked(_settingsService.Settings.Server.ServerDirectory, SelectedPlayer.Name, value);
            _main.Notify(value
                ? $"Игроку {SelectedPlayer.Name} запрещено писать через /admin send."
                : $"Игроку {SelectedPlayer.Name} снова разрешено писать через /admin send.", SnackbarKind.Info);
            Refresh();
        }
    }
    public bool SelectedIsOp { get => _selectedIsOp; private set { if (SetProperty(ref _selectedIsOp, value)) OnPropertyChanged(nameof(OpButtonText)); } }
    public bool SelectedIsWhitelisted { get => _selectedIsWhitelisted; private set { if (SetProperty(ref _selectedIsWhitelisted, value)) OnPropertyChanged(nameof(WhitelistButtonText)); } }
    public bool SelectedHasData { get => _selectedHasData; private set { if (SetProperty(ref _selectedHasData, value)) RefreshCommands(); } }
    public string SelectedName { get => _selectedName; private set => SetProperty(ref _selectedName, value); }
    public string SelectedUuid { get => _selectedUuid; private set => SetProperty(ref _selectedUuid, value); }
    public string SelectedFlagsText { get => _selectedFlagsText; private set => SetProperty(ref _selectedFlagsText, value); }
    public string SelectedLastSeenText { get => _selectedLastSeenText; private set => SetProperty(ref _selectedLastSeenText, value); }
    public string SelectedInventoryText { get => _selectedInventoryText; private set => SetProperty(ref _selectedInventoryText, value); }
    public string SelectedGameModeName { get => _selectedGameModeName; private set => SetProperty(ref _selectedGameModeName, value); }
    public string SelectedXpLevelText { get => _selectedXpLevelText; private set => SetProperty(ref _selectedXpLevelText, value); }
    public string SelectedHealthText { get => _selectedHealthText; private set => SetProperty(ref _selectedHealthText, value); }
    public string SelectedFoodText { get => _selectedFoodText; private set => SetProperty(ref _selectedFoodText, value); }
    public string SelectedGameMode { get => _selectedGameMode; set => SetProperty(ref _selectedGameMode, value); }
    public string SelectedStatusText => SelectedIsOnline ? "В сети" : SelectedIsBanned ? "Заблокирован" : "Не в сети";
    public string BanButtonText => SelectedIsBanned ? "Разбанить" : "Забанить";
    public string OpButtonText => SelectedIsOp ? "Снять OP" : "Выдать OP";
    public string WhitelistButtonText => SelectedIsWhitelisted ? "Убрать из whitelist" : "Добавить в whitelist";

    public bool IsInventoryOpen { get => _isInventoryOpen; private set => SetProperty(ref _isInventoryOpen, value); }
    public string InventoryTitle { get => _inventoryTitle; private set => SetProperty(ref _inventoryTitle, value); }
    public string InventoryXpText { get => _inventoryXpText; set => SetProperty(ref _inventoryXpText, value); }
    public string InventoryHealthText { get => _inventoryHealthText; set => SetProperty(ref _inventoryHealthText, value); }
    public string InventoryFoodText { get => _inventoryFoodText; set => SetProperty(ref _inventoryFoodText, value); }
    public string InventoryStatusText { get => _inventoryStatusText; private set => SetProperty(ref _inventoryStatusText, value); }
    public bool HasExtraSlots => ExtraSlots.Count > 0;

    public InventorySlotViewModel? SelectedSlot
    {
        get => _selectedSlot;
        private set
        {
            if (_selectedSlot != null) _selectedSlot.IsSelected = false;
            if (!SetProperty(ref _selectedSlot, value)) return;
            if (_selectedSlot != null) _selectedSlot.IsSelected = true;
            OnPropertyChanged(nameof(HasSelectedSlot));
            OnPropertyChanged(nameof(EditorTitle));
            RefreshInventoryCommands();
        }
    }

    public bool HasSelectedSlot => SelectedSlot != null;
    public string EditorTitle => SelectedSlot == null ? "Выберите слот в инвентаре" : $"Слот {SelectedSlot.Slot} · {SelectedSlot.SlotLabel}";
    public string EditItemId { get => _editItemId; set => SetProperty(ref _editItemId, value); }
    public string EditItemCount { get => _editItemCount; set => SetProperty(ref _editItemCount, value); }

    public RelayCommand RefreshCommand { get; }
    public AsyncRelayCommand KickCommand { get; }
    public AsyncRelayCommand BanToggleCommand { get; }
    public AsyncRelayCommand OpToggleCommand { get; }
    public AsyncRelayCommand WhitelistToggleCommand { get; }
    public AsyncRelayCommand ApplyGameModeCommand { get; }
    public AsyncRelayCommand OpenInventoryCommand { get; }
    public RelayCommand CloseInventoryCommand { get; }
    public AsyncRelayCommand SaveInventoryCommand { get; }
    public RelayCommand<InventorySlotViewModel> SelectSlotCommand { get; }
    public RelayCommand ApplySlotCommand { get; }
    public RelayCommand ClearSlotCommand { get; }
    public RelayCommand AddToFreeSlotCommand { get; }
    public RelayCommand<PlayerRecord> UnbanPlayerCommand { get; }
    public AsyncRelayCommand DeletePlayerCommand { get; }

    public PlayersViewModel(MainViewModel main, ServerManager server, PlayerService players, BanService bans, ItemIconService itemIcons, ItemCatalogService catalog, IDialogService dialogs, SettingsService settingsService, PlayerVisualService visuals)
    {
        _main = main;
        _server = server;
        _players = players;
        _bans = bans;
        _itemIcons = itemIcons;
        _catalog = catalog;
        _dialogs = dialogs;
        _settingsService = settingsService;
        _visuals = visuals;
        _pickerDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _pickerDebounce.Tick += async (_, _) =>
        {
            _pickerDebounce.Stop();
            await RunItemSearchAsync();
        };

        BuildEmptyGrid();

        RefreshCommand = new RelayCommand(Refresh);
        KickCommand = new AsyncRelayCommand(KickAsync, () => SelectedIsOnline && CanRunCommands);
        BanToggleCommand = new AsyncRelayCommand(BanToggleAsync, () => SelectedPlayer != null);
        UnbanPlayerCommand = new RelayCommand<PlayerRecord>(p => { if (p != null) _ = UnbanAsync(p); });
        DeletePlayerCommand = new AsyncRelayCommand(DeleteSelectedPlayerAsync, () => SelectedPlayer != null);
        OpToggleCommand = new AsyncRelayCommand(OpToggleAsync, () => SelectedPlayer != null && CanRunCommands);
        WhitelistToggleCommand = new AsyncRelayCommand(WhitelistToggleAsync, () => SelectedPlayer != null && CanRunCommands);
        ApplyGameModeCommand = new AsyncRelayCommand(ApplyGameModeAsync, () => SelectedPlayer != null && CanRunCommands);
        OpenInventoryCommand = new AsyncRelayCommand(OpenInventoryAsync, () => SelectedPlayer != null && SelectedHasData && !SelectedIsOnline && _server.Status is not (ServerStatus.Starting or ServerStatus.Stopping));
        CloseInventoryCommand = new RelayCommand(CloseInventory);
        SaveInventoryCommand = new AsyncRelayCommand(SaveInventoryAsync);
        SelectSlotCommand = new RelayCommand<InventorySlotViewModel>(slot => { if (slot != null) SelectSlot(slot); });
        OpenPlayerStatsDetailCommand = new RelayCommand(OpenPlayerStatsDetail);
        ClosePlayerStatsDetailCommand = new RelayCommand(() => IsPlayerStatsDetailOpen = false);
        SelectStatsDetailTabCommand = new RelayCommand<string>(SelectStatsDetailTab);
        ApplySlotCommand = new RelayCommand(ApplySlot, () => SelectedSlot != null);
        ClearSlotCommand = new RelayCommand(ClearSlot, () => SelectedSlot is { HasItem: true });
        AddToFreeSlotCommand = new RelayCommand(AddToFreeSlot);

        _server.StatusChanged += OnServerChanged;
        _server.PlayerJoined += OnPlayerChanged;
        _server.PlayerLeft += OnPlayerChanged;
        _bans.BansChanged += OnBansChanged;
        Refresh();
    }

    private void OnBansChanged()
    {
        Application.Current?.Dispatcher.BeginInvoke(Refresh);
    }

    private bool CanRunCommands => _server.Status is ServerStatus.Running or ServerStatus.Starting;

    private void OnServerChanged(ServerStatusChangedEventArgs args)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            RefreshCommands();
            if (args.NewStatus is ServerStatus.Running or ServerStatus.Stopped or ServerStatus.Crashed) Refresh();
        });
    }

    private void OnPlayerChanged(string _)
    {
        Application.Current?.Dispatcher.BeginInvoke(Refresh);
    }

    public void Refresh()
    {
        string? selectedUuid = SelectedPlayer?.Uuid;
        IReadOnlyList<PlayerRecord> all = _players.GetPlayers();
        OnlineCount = all.Count(p => p.IsOnline);
        TotalCount = all.Count;
        BannedCount = all.Count(p => p.IsBanned);

        IEnumerable<PlayerRecord> filtered = all;
        if (OnlyBanned) filtered = filtered.Where(p => p.IsBanned);
        else if (OnlineOnly) filtered = filtered.Where(p => p.IsOnline);
        if (!string.IsNullOrWhiteSpace(SearchText))
            filtered = filtered.Where(p => p.Name.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase) || p.Uuid.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase));

        Players.Clear();
        foreach (PlayerRecord p in filtered)
        {
            if (_avatars.TryGetValue(p.Name, out ImageSource? cached)) p.Avatar = cached;
            else if (!_avatarLoading.Contains(p.Name))
            {
                _avatarLoading.Add(p.Name);
                _ = LoadAvatarAsync(p.Name);
            }
            Players.Add(p);
        }
        OnPropertyChanged(nameof(HasPlayers));
        OnPropertyChanged(nameof(BannedListHeader));

        PlayerRecord? match = selectedUuid == null ? null : Players.FirstOrDefault(p => string.Equals(p.Uuid, selectedUuid, StringComparison.OrdinalIgnoreCase));
        if (match == null && selectedUuid != null) SelectedPlayer = null;
        else if (match != null)
        {
            // Присваиваем заново, чтобы обновить карточку (онлайн-статус, инвентарь и т.д.).
            _selectedPlayer = null;
            SelectedPlayer = match;
        }
        RefreshCommands();
    }

    private void ApplySelectedPlayer(PlayerRecord? p)
    {
        if (p == null)
        {
            SelectedIsOnline = false;
            SelectedIsBanned = false;
            SelectedBanInfo = "";
            SelectedIsOp = false;
            SelectedIsWhitelisted = false;
            SelectedHasData = false;
            SelectedName = "";
            SelectedUuid = "";
            SelectedFlagsText = "";
            SelectedLastSeenText = "";
            SelectedInventoryText = "";
            SelectedGameModeName = "";
            SelectedXpLevelText = "";
            SelectedHealthText = "";
            SelectedFoodText = "";
            LoadSelectedPlayerStats(null);
            _suppressAdminSendBlock = true;
            SelectedAdminSendBlocked = false;
            _suppressAdminSendBlock = false;
            return;
        }

        SelectedIsOnline = p.IsOnline;
        SelectedIsBanned = p.IsBanned;
        SelectedAvatar = p.Avatar;
        SelectedBanInfo = p.IsBanned ? p.BanInfoText : "";
        _suppressAdminSendBlock = true;
        SelectedAdminSendBlocked = p.AdminSendBlocked;
        _suppressAdminSendBlock = false;
        SelectedIsOp = p.IsOp;
        SelectedIsWhitelisted = p.IsWhitelisted;
        SelectedHasData = p.HasData;
        SelectedName = p.Name;
        SelectedUuid = p.Uuid;
        SelectedFlagsText = p.FlagsText;
        SelectedLastSeenText = p.LastSeenText;
        SelectedInventoryText = p.InventoryText;
        SelectedGameModeName = p.GameModeName;
        SelectedXpLevelText = p.HasData ? p.XpLevel.ToString() : "—";
        SelectedHealthText = p.HasData ? p.Health.ToString("0.#", CultureInfo.InvariantCulture) : "—";
        SelectedFoodText = p.HasData ? p.FoodLevel.ToString() : "—";
        SelectedGameMode = p.GameType switch { 1 => "creative", 2 => "adventure", 3 => "spectator", _ => "survival" };
        LoadSelectedPlayerStats(p);
        RefreshCommands();
    }

    private async Task LoadAvatarAsync(string name)
    {
        ImageSource? img = await _visuals.GetAvatarAsync(name);
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _avatarLoading.Remove(name);
            if (img != null)
            {
                _avatars[name] = img;
                Refresh();
            }
        });
    }

    private async Task LoadCharacterAsync(string name)
    {
        ImageSource? img = await _visuals.GetBodyAsync(name);
        Application.Current?.Dispatcher.BeginInvoke(() => CharacterImage = img);
    }

    /// <summary>Перетаскивание предмета: в пустой слот — перенос, в занятый — обмен местами.</summary>
    public void SwapSlots(InventorySlotViewModel source, InventorySlotViewModel target)
    {
        if (ReferenceEquals(source, target)) return;
        bool sHas = source.HasItem;
        string sId = source.ItemId, sDesc = source.Description, sName = source.DisplayName;
        int sCnt = source.Count;
        ImageSource? sIcon = source.Icon;
        if (target.HasItem)
        {
            string tId = target.ItemId, tDesc = target.Description, tName = target.DisplayName;
            int tCnt = target.Count;
            ImageSource? tIcon = target.Icon;
            source.SetItem(tId, tCnt, tIcon, tDesc, tName);
            target.SetItem(sId, sCnt, sIcon, sDesc, sName);
        }
        else
        {
            if (!sHas) return;
            target.SetItem(sId, sCnt, sIcon, sDesc, sName);
            source.Clear();
        }
        SelectSlot(target);
        RefreshInventoryCommands();
        InventoryStatusText = $"Слоты {source.Slot} и {target.Slot} обновлены (перетаскивание). Не забудьте сохранить инвентарь.";
    }

    private void RefreshCommands()
    {
        KickCommand.RaiseCanExecuteChanged();
        BanToggleCommand.RaiseCanExecuteChanged();
        OpToggleCommand.RaiseCanExecuteChanged();
        WhitelistToggleCommand.RaiseCanExecuteChanged();
        ApplyGameModeCommand.RaiseCanExecuteChanged();
        OpenInventoryCommand.RaiseCanExecuteChanged();
        DeletePlayerCommand.RaiseCanExecuteChanged();
    }

    private void RefreshInventoryCommands()
    {
        ApplySlotCommand.RaiseCanExecuteChanged();
        ClearSlotCommand.RaiseCanExecuteChanged();
    }

    private async Task<bool> EnsureServerRunningAsync()
    {
        if (CanRunCommands) return true;
        await _dialogs.AlertAsync("Сервер не запущен", "Команды управления игроком доступны только на запущенном сервере. Запустите сервер и повторите попытку.");
        return false;
    }

    private async Task RunCommandAsync(string command, string successMessage)
    {
        try
        {
            await _server.SendCommandAsync(command);
            _main.Notify(successMessage, SnackbarKind.Success);
            await Task.Delay(700);
            Refresh();
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось выполнить команду", ex.Message);
        }
    }

    private async Task KickAsync()
    {
        if (SelectedPlayer == null || !await EnsureServerRunningAsync()) return;
        bool ok = await _dialogs.ConfirmAsync("Кикнуть игрока?", $"Кикнуть игрока {SelectedPlayer.Name} с сервера?\nЕго инвентарь и прогресс сохранятся.", "Кикнуть", "Отмена");
        if (!ok) return;
        await RunCommandAsync($"kick {SelectedPlayer.Name} Кикнут администратором", $"Игрок {SelectedPlayer.Name} кикнут.");
    }

    private async Task BanToggleAsync()
    {
        if (SelectedPlayer == null) return;
        string name = SelectedPlayer.Name;
        if (SelectedIsBanned)
        {
            bool ok = await _dialogs.ConfirmAsync("Разбанить игрока?", $"Снять блокировку с игрока {name}?", "Разбанить", "Отмена");
            if (!ok) return;
            BanResult result = await _bans.PardonAsync(name);
            _main.Notify(result.Message, result.Success ? SnackbarKind.Success : SnackbarKind.Error);
            Refresh();
        }
        else
        {
            BanDialogResult? request = _dialogs.ShowBanDialog(name);
            if (request == null) return;
            BanResult result = await _bans.BanAsync(name, request.Reason, request.Duration);
            _main.Notify(result.Message, result.Success ? SnackbarKind.Success : SnackbarKind.Error);
            Refresh();
        }
    }

    private async Task DeleteSelectedPlayerAsync()
    {
        if (SelectedPlayer == null) return;
        string name = SelectedPlayer.Name;
        string uuid = SelectedPlayer.Uuid;
        if (_server.Status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping)
        {
            await _dialogs.AlertAsync("Остановите сервер", "Полностью удалить игрока можно только при остановленном сервере — иначе сервер может перезаписать файлы при сохранении. Остановите сервер и повторите.");
            return;
        }
        bool ok = _dialogs.ConfirmDeletePlayer(name);
        if (!ok) return;
        try
        {
            IReadOnlyList<string> deleted = _players.DeletePlayer(uuid, name);
            _bans.RemoveTimedFor(name);
            _main.Notify($"Игрок {name} полностью удалён с сервера (удалено файлов и записей: {deleted.Count}).", SnackbarKind.Success);
            _selectedPlayer = null;
            SelectedPlayer = null;
            Refresh();
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось удалить игрока", ex.Message);
        }
    }

    private async Task UnbanAsync(PlayerRecord player)
    {
        bool ok = await _dialogs.ConfirmAsync("Разбанить игрока?", $"Снять блокировку с игрока {player.Name}?", "Разбанить", "Отмена");
        if (!ok) return;
        BanResult result = await _bans.PardonAsync(player.Name);
        _main.Notify(result.Message, result.Success ? SnackbarKind.Success : SnackbarKind.Error);
        Refresh();
    }

    private async Task OpToggleAsync()
    {
        if (SelectedPlayer == null || !await EnsureServerRunningAsync()) return;
        string name = SelectedPlayer.Name;
        if (SelectedIsOp) await RunCommandAsync($"deop {name}", $"Игрок {name} больше не оператор.");
        else await RunCommandAsync($"op {name}", $"Игрок {name} назначен оператором.");
    }

    private async Task WhitelistToggleAsync()
    {
        if (SelectedPlayer == null || !await EnsureServerRunningAsync()) return;
        string name = SelectedPlayer.Name;
        if (SelectedIsWhitelisted) await RunCommandAsync($"whitelist remove {name}", $"Игрок {name} убран из whitelist.");
        else await RunCommandAsync($"whitelist add {name}", $"Игрок {name} добавлен в whitelist.");
    }

    private async Task ApplyGameModeAsync()
    {
        if (SelectedPlayer == null || !await EnsureServerRunningAsync()) return;
        await RunCommandAsync($"gamemode {SelectedGameMode} {SelectedPlayer.Name}", $"Режим игры {SelectedPlayer.Name} изменён на {SelectedGameMode}.");
    }

    // ─────────────────────────── Инвентарь ───────────────────────────

    private void BuildEmptyGrid()
    {
        ArmorSlots.Clear();
        OffhandSlots.Clear();
        MainSlots.Clear();
        HotbarSlots.Clear();
        ExtraSlots.Clear();

        // Порядок сверху вниз как в окне инвентаря Minecraft.
        foreach ((int slot, string label) in new[] { (103, "Шлем"), (102, "Нагрудник"), (101, "Штаны"), (100, "Ботинки") })
            ArmorSlots.Add(new InventorySlotViewModel { Slot = slot, ShortLabel = label });
        OffhandSlots.Add(new InventorySlotViewModel { Slot = -106, ShortLabel = "Левая рука" });
        for (int slot = 9; slot <= 35; slot++)
            MainSlots.Add(new InventorySlotViewModel { Slot = slot, ShortLabel = $"Инвентарь {slot - 8}" });
        for (int slot = 0; slot <= 8; slot++)
            HotbarSlots.Add(new InventorySlotViewModel { Slot = slot, ShortLabel = $"Хотбар {slot + 1}" });
        OnPropertyChanged(nameof(HasExtraSlots));
    }

    private IEnumerable<InventorySlotViewModel> AllSlots => ArmorSlots.Concat(OffhandSlots).Concat(MainSlots).Concat(HotbarSlots).Concat(ExtraSlots);

    private InventorySlotViewModel? FindSlot(int slot) => AllSlots.FirstOrDefault(s => s.Slot == slot);

    private static bool IsStandardSlot(int slot) => slot is >= 0 and <= 35 or 100 or 101 or 102 or 103 or -106;

    private void SelectSlot(InventorySlotViewModel slot)
    {
        SelectedSlot = slot;
        if (slot.HasItem)
        {
            EditItemId = slot.ItemId;
            EditItemCount = slot.Count.ToString();
            InventoryStatusText = $"Выбран слот {slot.Slot} ({slot.SlotLabel}): {slot.DisplayName} ×{slot.Count}. Измените ID или количество и нажмите «Применить».";
        }
        else
        {
            EditItemCount = "1";
            InventoryStatusText = $"Слот {slot.Slot}: пусто";
        }
    }

    private bool TryValidateEditor(out string id, out int count)
    {
        id = (EditItemId ?? "").Trim().ToLowerInvariant();
        count = 0;
        if (!ItemIdRegex().IsMatch(id))
        {
            InventoryStatusText = "Некорректный ID предмета. Пример: minecraft:diamond, gtceu:wrought_iron_wrench или tfc:metal/shield/blue_steel.";
            return false;
        }
        if (!int.TryParse((EditItemCount ?? "").Trim(), out count) || count is < 1 or > 64)
        {
            InventoryStatusText = "Количество должно быть целым числом от 1 до 64.";
            return false;
        }
        return true;
    }

    private void ApplySlot()
    {
        if (SelectedSlot == null) return;
        if (!TryValidateEditor(out string id, out int count)) return;
        ImageSource? icon = string.IsNullOrWhiteSpace(_inventoryServerDirectory)
            ? _itemIcons.GetIcon(id)
            : _itemIcons.GetIconFor(id, _inventoryServerDirectory, false, _inventoryMinecraftVersion);
        SelectedSlot.SetItem(id, count, icon, _catalog.GetDescription(id), _catalog.GetName(id));
        RefreshInventoryCommands();
        InventoryStatusText = $"В слоте {SelectedSlot.Slot}: {SelectedSlot.DisplayName} ×{count}";
    }

    private void ClearSlot()
    {
        if (SelectedSlot == null) return;
        SelectedSlot.Clear();
        RefreshInventoryCommands();
        InventoryStatusText = $"Слот {SelectedSlot.Slot} ({SelectedSlot.SlotLabel}) очищен.";
    }

    private void AddToFreeSlot()
    {
        if (!TryValidateEditor(out string id, out int count)) return;
        InventorySlotViewModel? free = HotbarSlots.Concat(MainSlots).FirstOrDefault(s => !s.HasItem);
        if (free == null)
        {
            InventoryStatusText = "Свободных слотов в хотбаре и инвентаре нет — выберите слот и замените предмет вручную.";
            return;
        }
        ImageSource? icon = string.IsNullOrWhiteSpace(_inventoryServerDirectory)
            ? _itemIcons.GetIcon(id)
            : _itemIcons.GetIconFor(id, _inventoryServerDirectory, false, _inventoryMinecraftVersion);
        free.SetItem(id, count, icon, _catalog.GetDescription(id), _catalog.GetName(id));
        SelectSlot(free);
        InventoryStatusText = $"Предмет {free.DisplayName} ×{count} добавлен в слот {free.Slot} ({free.SlotLabel}).";
    }

    private string _inventoryServerDirectory = "";
    private string _inventoryMinecraftVersion = "";

    private async Task OpenInventoryAsync()
    {
        if (SelectedPlayer == null) return;
        if (SelectedIsOnline)
        {
            await _dialogs.AlertAsync("Игрок в сети", "Инвентарь онлайн-игрока нельзя менять из файла: сервер перезапишет изменения при сохранении. Кикните игрока или остановите сервер, затем откройте инвентарь снова.");
            return;
        }
        if (_server.Status is ServerStatus.Starting or ServerStatus.Stopping)
        {
            await _dialogs.AlertAsync("Подождите", "Дождитесь завершения запуска или остановки сервера.");
            return;
        }
        if (!SelectedHasData)
        {
            await _dialogs.AlertAsync("Нет данных игрока", "Для этого игрока не найден файл playerdata — редактировать инвентарь нечего.");
            return;
        }

        try
        {
            _main.Notify("Загружаю иконки и каталог предметов из ресурсов этой сборки…", SnackbarKind.Info);
            _inventoryServerDirectory = _settingsService.Settings.Server.ServerDirectory ?? "";
            string levelName = _settingsService.Settings.Server.LevelName;
            string mcVersion = _settingsService.Settings.Server.MinecraftVersion;
            _inventoryMinecraftVersion = mcVersion;
            await Task.WhenAll(
                _itemIcons.EnsureIndexForAsync(_inventoryServerDirectory, includeClientAssets: false, CancellationToken.None, mcVersion),
                _catalog.EnsureBuiltForAsync(_inventoryServerDirectory, levelName, mcVersion, includeClientAssets: false));
            PlayerInventoryData data = _players.LoadInventory(SelectedPlayer.Uuid);
            // Заранее загружаем иконки в фоне (BitmapImage замораживается и безопасен для UI-потока).
            List<string> ids = data.Items.Select(i => i.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            await Task.Run(() => { foreach (string id in ids) _itemIcons.GetIconFor(id, _inventoryServerDirectory, false, _inventoryMinecraftVersion); });

            BuildEmptyGrid();
            SelectedSlot = null;
            foreach (InventoryItem item in data.Items)
            {
                InventorySlotViewModel? slot = FindSlot(item.Slot);
                if (slot == null)
                {
                    slot = new InventorySlotViewModel { Slot = item.Slot, ShortLabel = $"Слот {item.Slot}" };
                    ExtraSlots.Add(slot);
                }
                string description = ExtractItemDescription(item);
                if (description.Length == 0) description = _catalog.GetDescription(item.Id);
                slot.SetItem(item.Id, item.Count, _itemIcons.GetIcon(item.Id), description, _catalog.GetName(item.Id));
            }
            OnPropertyChanged(nameof(HasExtraSlots));

            InventoryTitle = $"Инвентарь: {data.Name}";
            InventoryXpText = data.XpLevel.ToString();
            InventoryHealthText = data.Health.ToString("0.#", CultureInfo.InvariantCulture);
            InventoryFoodText = data.FoodLevel.ToString();
            EditItemId = "";
            EditItemCount = "1";
            _pickerDebounce.Stop();
            _itemSearchText = "";
            OnPropertyChanged(nameof(ItemSearchText));
            await RunItemSearchAsync();
            InventoryStatusText = $"Предметов: {data.Items.Count}. Нажмите на слот, чтобы изменить или удалить предмет (ПКМ — быстрые действия), либо найдите предмет в поиске и добавьте его в пустой слот. Иконки и названия берутся из ресурсов сборки.";
            CharacterImage = null;
            IsInventoryOpen = true;
            _ = LoadCharacterAsync(data.Name);
        }
        catch (Exception ex)
        {
            await _dialogs.AlertAsync("Не удалось открыть инвентарь", ex.Message);
        }
    }

    private async Task RunItemSearchAsync()
    {
        _pickerCts?.Cancel();
        _pickerCts?.Dispose();
        var cts = new CancellationTokenSource();
        _pickerCts = cts;
        int version = ++_pickerVersion;
        string query = ItemSearchText ?? "";
        ItemPickerHint = "Загрузка…";

        IReadOnlyList<ItemPickerEntry> loaded;
        try
        {
            string pinnedDir = _inventoryServerDirectory;
            if (string.IsNullOrWhiteSpace(pinnedDir) || pinnedDir != _settingsService.Settings.Server.ServerDirectory)
            {
                if (IsInventoryOpen) { IsInventoryOpen = false; ItemPickerResults.Clear(); }
                return;
            }
            string lvl = _settingsService.Settings.Server.LevelName;
            string ver = _settingsService.Settings.Server.MinecraftVersion;
            IReadOnlyList<ItemCatalogEntry> found = await _catalog.SearchForAsync(query, pinnedDir, lvl, ver, 60, cts.Token);
            loaded = await Task.Run(() =>
            {
                var list = new List<ItemPickerEntry>(found.Count);
                foreach (ItemCatalogEntry entry in found)
                {
                    if (cts.IsCancellationRequested) break;
                    list.Add(new ItemPickerEntry { Id = entry.Id, Name = entry.Name, Icon = _itemIcons.GetIconFor(entry.Id, pinnedDir, false, _inventoryMinecraftVersion) });
                }
                return list;
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (version != _pickerVersion || cts.IsCancellationRequested) return;

        _suppressPickerSelection = true;
        ItemPickerResults.Clear();
        SelectedPickerItem = null;
        const int batchSize = 15;
        for (int i = 0; i < loaded.Count; i += batchSize)
        {
            if (version != _pickerVersion || cts.IsCancellationRequested)
            {
                _suppressPickerSelection = false;
                return;
            }
            for (int j = i; j < Math.Min(i + batchSize, loaded.Count); j++) ItemPickerResults.Add(loaded[j]);
            await Task.Delay(12);
        }
        _suppressPickerSelection = false;
        ItemPickerHint = string.IsNullOrWhiteSpace(query)
            ? $"Показано {loaded.Count} из {_catalog.TotalCount}"
            : $"Найдено: {loaded.Count}{(loaded.Count >= 60 ? "+" : "")}";
    }

    public void SelectSlotForEdit(InventorySlotViewModel slot) => SelectSlot(slot);

    public void ClearSlotItem(InventorySlotViewModel slot)
    {
        if (!slot.HasItem) return;
        slot.Clear();
        RefreshInventoryCommands();
        InventoryStatusText = $"Предмет удалён из слота {slot.Slot} ({slot.SlotLabel}). Не забудьте сохранить инвентарь.";
    }

    public void CopyItemId(InventorySlotViewModel slot)
    {
        if (!slot.HasItem) return;
        try
        {
            Clipboard.SetText(slot.ItemId);
            InventoryStatusText = $"ID предмета скопирован: {slot.ItemId}";
        }
        catch { /* ignore */ }
    }

    public static string ExtractItemDescription(InventoryItem item)
    {
        try
        {
            if (item.Tag is NbtCompound tag && tag.Get("display") is NbtCompound display)
            {
                NbtList? lore = display.GetList("Lore");
                if (lore != null)
                {
                    var lines = new List<string>();
                    foreach (NbtTag line in lore.Items)
                    {
                        if (line is not NbtString s || string.IsNullOrWhiteSpace(s.Value)) continue;
                        string text = ExtractJsonText(s.Value);
                        if (text.Length > 0) lines.Add(text);
                    }
                    if (lines.Count > 0)
                    {
                        string joined = string.Join("\n", lines);
                        return joined.Length > 500 ? joined[..500] + "…" : joined;
                    }
                }
            }
        }
        catch { /* ignore */ }
        return "";
    }

    private static string ExtractJsonText(string raw)
    {
        string value = raw.Trim();
        if (value.Length == 0) return "";
        if (!value.StartsWith('{') && !value.StartsWith('[')) return value.Trim('"');
        var parts = new List<string>();
        foreach (Match m in TextComponentRegex().Matches(value))
        {
            string text = m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\").Replace("\\n", "\n");
            parts.Add(text);
        }
        return parts.Count > 0 ? string.Join("", parts) : "";
    }

    [GeneratedRegex(@"""text""\s*:\s*""((?:[^""\\]|\\.)*)""")]
    private static partial Regex TextComponentRegex();

    private void CloseInventory()
    {
        IsInventoryOpen = false;
        SelectedSlot = null;
        _pickerDebounce.Stop();
        _pickerCts?.Cancel();
    }

    private readonly SemaphoreSlim _autoSaveLock = new(1, 1);
    public int AutoSaveCount { get; private set; }
    public bool IsAutoSaving { get => _isAutoSaving; private set => SetProperty(ref _isAutoSaving, value); }
    private bool _isAutoSaving;

    private bool TryBuildInventoryPayload(out List<InventoryItem> items, out int xp, out float health, out int food)
    {
        items = new List<InventoryItem>();
        xp = 0; health = 20f; food = 20;
        foreach (InventorySlotViewModel slot in AllSlots)
        {
            if (!slot.HasItem) continue;
            string id = slot.ItemId.Trim().ToLowerInvariant();
            if (!ItemIdRegex().IsMatch(id))
            {
                InventoryStatusText = $"Некорректный ID предмета в слоте {slot.Slot}: «{slot.ItemId}».";
                return false;
            }
            if (slot.Count is < 1 or > 64)
            {
                InventoryStatusText = $"Количество в слоте {slot.Slot} должно быть от 1 до 64.";
                return false;
            }
            items.Add(new InventoryItem { Slot = slot.Slot, Id = id, Count = slot.Count });
        }
        if (!int.TryParse((InventoryXpText ?? "").Trim(), out xp) || xp is < 0 or > 100000)
        {
            InventoryStatusText = "Уровень опыта должен быть целым числом от 0 до 100000.";
            return false;
        }
        if (!float.TryParse((InventoryHealthText ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out health) || health is < 1 or > 1024)
        {
            InventoryStatusText = "Здоровье должно быть числом от 1 до 1024 (обычно 20).";
            return false;
        }
        if (!int.TryParse((InventoryFoodText ?? "").Trim(), out food) || food is < 0 or > 20)
        {
            InventoryStatusText = "Голод должен быть целым числом от 0 до 20.";
            return false;
        }
        return true;
    }

    private async Task SaveInventoryAsync()
    {
        if (SelectedPlayer == null) return;
        if (!TryBuildInventoryPayload(out List<InventoryItem> items, out int xp, out float health, out int food)) return;

        try
        {
            _players.SaveInventory(SelectedPlayer.Uuid, items, xp, health, food);
            IsInventoryOpen = false;
            SelectedSlot = null;
            _main.Notify($"Инвентарь игрока {SelectedPlayer.Name} сохранён.", SnackbarKind.Success);
            Refresh();
        }
        catch (Exception ex)
        {
            InventoryStatusText = "Ошибка сохранения: " + ex.Message;
            await _dialogs.AlertAsync("Не удалось сохранить инвентарь", ex.Message);
        }
    }

    /// <summary>
    /// Перетаскивание или двойной клик из списка предметов: ставит предмет в слот (или первый свободный) и СРАЗУ
    /// сохраняет инвентарь в playerdata на диске, не закрывая окно. Запись сериализована семафором, а полный снимок
    /// слотов собирается уже внутри очереди — быстрые перетаскивания подряд не затирают друг друга.
    /// </summary>
    public async Task PlacePickerItemIntoSlotAsync(ItemPickerEntry entry, InventorySlotViewModel? targetSlot)
    {
        if (entry == null) return;
        PlayerRecord? player = SelectedPlayer;
        if (player == null) { InventoryStatusText = "Игрок не выбран — автосохранение недоступно."; return; }
        if (!ItemIdRegex().IsMatch(entry.Id)) { InventoryStatusText = "Некорректный ID предмета: " + entry.Id; return; }

        InventorySlotViewModel? target = targetSlot ?? HotbarSlots.Concat(MainSlots).FirstOrDefault(s => !s.HasItem);
        if (target == null)
        {
            InventoryStatusText = "Свободных слотов в хотбаре и инвентаре нет — выберите конкретный слот.";
            return;
        }

        int count = int.TryParse((EditItemCount ?? "").Trim(), out int parsed) && parsed is >= 1 and <= 64 ? parsed : 1;
        ImageSource? icon = string.IsNullOrWhiteSpace(_inventoryServerDirectory)
            ? _itemIcons.GetIcon(entry.Id)
            : _itemIcons.GetIconFor(entry.Id, _inventoryServerDirectory, false, _inventoryMinecraftVersion);
        string desc = _catalog.GetDescription(entry.Id);
        string localizedName = _catalog.GetName(entry.Id);
        target.SetItem(entry.Id, count, icon, desc, string.IsNullOrWhiteSpace(localizedName) ? entry.Name : localizedName);
        SelectSlot(target);
        InventoryStatusText = $"«{entry.Name}» помещено в слот {target.Slot} — сохраняю в игре…";

        await _autoSaveLock.WaitAsync();
        IsAutoSaving = true;
        try
        {
            // Снимок собираем на текущем потоке уже под блокировкой: в него входят все предыдущие быстрые дропы.
            if (!TryBuildInventoryPayload(out List<InventoryItem> items, out int xp, out float health, out int food)) return;
            string uuid = player.Uuid;
            await Task.Run(() => _players.SaveInventory(uuid, items, xp, health, food)).ConfigureAwait(true);
            AutoSaveCount++;
            InventoryStatusText = $"Сохранено в игре: «{target.DisplayName}» ×{target.Count} в слоте {target.Slot} ({GetSlotLabel(target.Slot)}).";
        }
        catch (Exception ex)
        {
            InventoryStatusText = "Ошибка автосохранения в игре: " + ex.Message;
            try { _main?.Notify("Не удалось сразу сохранить инвентарь в игре: " + ex.Message, SnackbarKind.Error); } catch { }
        }
        finally
        {
            IsAutoSaving = false;
            _autoSaveLock.Release();
        }
    }

    public static string GetSlotLabel(int slot) => slot switch
    {
        >= 0 and <= 8 => $"Хотбар {slot + 1}",
        >= 9 and <= 35 => $"Инвентарь {slot - 8}",
        100 => "Ботинки",
        101 => "Штаны",
        102 => "Нагрудник",
        103 => "Шлем",
        -106 => "Левая рука",
        _ => $"Слот {slot}"
    };

    [GeneratedRegex(@"^[a-z0-9_.-]+:[a-z0-9_./-]+$")]
    private static partial Regex ItemIdRegex();

    public void OnNavigatedTo()
    {
        if (IsInventoryOpen && !string.IsNullOrWhiteSpace(_inventoryServerDirectory) &&
            !string.Equals(_inventoryServerDirectory, _settingsService.Settings.Server.ServerDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _pickerCts?.Cancel();
            ItemPickerResults.Clear();
            IsInventoryOpen = false;
            InventoryStatusText = "Сервер переключён — старый инвентарь и чужие предметы закрыты. Откройте инвентарь игрока нужного сервера.";
        }
        Refresh();
        if (SelectedPlayer != null) LoadSelectedPlayerStats(SelectedPlayer);
    }

    public void Dispose()
    {
        _pickerDebounce.Stop();
        _pickerCts?.Cancel();
        _pickerCts?.Dispose();
        _server.StatusChanged -= OnServerChanged;
        _server.PlayerJoined -= OnPlayerChanged;
        _server.PlayerLeft -= OnPlayerChanged;
        _bans.BansChanged -= OnBansChanged;
    }
}
