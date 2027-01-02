using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed record MapDotViewModel(string Name, double LeftPx, double TopPx)
{
    public bool IsUuidName => Name.Length == 36 && Name.Count(c => c == '-') == 4;
    public string Label => IsUuidName ? "" : Name;
    public bool HasLabel => !IsUuidName;
}

public sealed record MapTileViewModel(double LeftPx, double TopPx, ImageSource Image);

/// <summary>
/// Встроенная карта мира из сохранений в духе Xaero's Minimap: плавная потоковая подгрузка участков по регионам,
/// привязка всех изменений коллекций строго к Dispatcher UI-потока, живая координатная сетка.
/// </summary>
public sealed class VanillaMapViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly SettingsService _settings;
    private readonly ServerManager _server;
    private readonly VanillaMapService _maps;
    private readonly IDialogService _dialogs;
    private readonly Dispatcher _dispatcher;

    private MapDimensionInfo? _selectedDimension;
    private int _canvasWidth = 1024;
    private int _canvasHeight = 1024;
    private double _zoom = 0.65;
    private bool _isBusy;
    private string _statusText = "Открываю карту мира…";
    private string _summaryText = "";
    private string _cursorCoordsText = "Наведите курсор на карту для просмотра координат";
    private bool _suppressRender;

    public ObservableCollection<MapDimensionInfo> Dimensions { get; } = new();
    public ObservableCollection<MapTileViewModel> Tiles { get; } = new();
    public ObservableCollection<MapDotViewModel> PlayerDots { get; } = new();

    public event Action<double, double>? RequestCenterOn;

    private double OriginBlockX { get; set; }
    private double OriginBlockZ { get; set; }

    public string CursorCoordsText { get => _cursorCoordsText; private set => SetProperty(ref _cursorCoordsText, value); }

    public void UpdateCursorCoords(double canvasX, double canvasY)
    {
        int bx = (int)Math.Floor(OriginBlockX + canvasX);
        int bz = (int)Math.Floor(OriginBlockZ + canvasY);
        CursorCoordsText = $"Координаты: X {bx} · Z {bz}";
    }

    public MapDimensionInfo? SelectedDimension
    {
        get => _selectedDimension;
        set { if (SetProperty(ref _selectedDimension, value) && !_suppressRender) _ = RenderAsync(); }
    }
    public int CanvasWidth { get => _canvasWidth; private set => SetProperty(ref _canvasWidth, value); }
    public int CanvasHeight { get => _canvasHeight; private set => SetProperty(ref _canvasHeight, value); }
    public double Zoom { get => _zoom; private set { if (SetProperty(ref _zoom, Math.Clamp(value, 0.1, 4))) { OnPropertyChanged(nameof(ZoomText)); RequestCenterOn?.Invoke(LastFocusX, LastFocusY); } } }
    public string ZoomText => $"{Math.Round(Zoom * 100)}%";
    private double LastFocusX { get; set; } = 512;
    private double LastFocusY { get; set; } = 512;

    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) { RefreshCommand.RaiseCanExecuteChanged(); SaveAndRefreshCommand.RaiseCanExecuteChanged(); } } }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string SummaryText { get => _summaryText; private set => SetProperty(ref _summaryText, value); }
    public bool CanUseBlueMap => _settings.Settings.Server.CoreType is ServerCoreType.Forge or ServerCoreType.NeoForge or ServerCoreType.Fabric or ServerCoreType.Quilt or ServerCoreType.Paper or ServerCoreType.Purpur;
    public bool IsServerRunning => _server.Status == ServerStatus.Running;
    public string SaveButtonText => IsServerRunning ? "Сохранить мир и обновить карту" : "Обновить карту";

    public RelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SaveAndRefreshCommand { get; }
    public RelayCommand ZoomInCommand { get; }
    public RelayCommand ZoomOutCommand { get; }
    public RelayCommand OpenBlueMapCommand { get; }

    public VanillaMapViewModel(MainViewModel main, SettingsService settings, ServerManager server, VanillaMapService maps, IDialogService dialogs)
    {
        _main = main;
        _settings = settings;
        _server = server;
        _maps = maps;
        _dialogs = dialogs;
        _dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        RefreshCommand = new RelayCommand(() => _ = RenderAsync(), () => !IsBusy);
        SaveAndRefreshCommand = new AsyncRelayCommand(RefreshWithSaveAsync, () => !IsBusy);
        ZoomInCommand = new RelayCommand(() => Zoom = Math.Min(4, Zoom * 1.25));
        ZoomOutCommand = new RelayCommand(() => Zoom = Math.Max(0.1, Zoom / 1.25));
        OpenBlueMapCommand = new RelayCommand(() => _main?.OpenBlueMapPage());
        _server.StatusChanged += _ => _dispatcher.BeginInvoke(() => { OnPropertyChanged(nameof(IsServerRunning)); OnPropertyChanged(nameof(SaveButtonText)); });
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.Invoke(action);
    }

    public void OnNavigatedTo() => _ = SafeLoadAsync();

    private async Task SafeLoadAsync()
    {
        try { await LoadDimensionsAndRenderAsync(); }
        catch (Exception ex) { RunOnUi(() => StatusText = "Не удалось открыть карту: " + ex.Message); }
    }

    private async Task LoadDimensionsAndRenderAsync()
    {
        ServerSettings s = _settings.Settings.Server;
        IReadOnlyList<MapDimensionInfo> dims = await Task.Run(() => _maps.GetDimensions(s.ServerDirectory, s.LevelName));
        RunOnUi(() =>
        {
            string? keepId = SelectedDimension?.Id;
            _suppressRender = true;
            Dimensions.Clear();
            foreach (MapDimensionInfo d in dims) Dimensions.Add(d);
            _selectedDimension = dims.FirstOrDefault(d => d.Id == keepId) ?? dims.FirstOrDefault();
            _suppressRender = false;
            OnPropertyChanged(nameof(SelectedDimension));
            OnPropertyChanged(nameof(CanUseBlueMap));
        });
        await RenderAsync();
    }

    private async Task RefreshWithSaveAsync()
    {
        if (_server.Status == ServerStatus.Running)
        {
            try
            {
                RunOnUi(() => StatusText = "Сохраняю мир на сервере…");
                await _server.SendCommandAsync("save-all");
                await Task.Delay(900);
            }
            catch (Exception ex) { RunOnUi(() => StatusText = "Не удалось сохранить мир: " + ex.Message); }
        }
        await RenderAsync();
    }

    private int _renderVersion;
    private CancellationTokenSource? _renderCts;

    private async Task RenderAsync()
    {
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        var cts = new CancellationTokenSource();
        _renderCts = cts;

        ServerSettings s = _settings.Settings.Server;
        MapDimensionInfo? dim;
        try { dim = SelectedDimension ?? _maps.GetDimensions(s.ServerDirectory, s.LevelName).FirstOrDefault(); }
        catch (Exception ex) { RunOnUi(() => StatusText = "Не удалось найти сохранённый мир: " + ex.Message); return; }

        int version = ++_renderVersion;
        RunOnUi(() =>
        {
            IsBusy = true;
            Tiles.Clear();
            PlayerDots.Clear();
            StatusText = "Ищу сохранённые участки мира…";
        });

        string serverDir = s.ServerDirectory, level = s.LevelName;
        string dimId = dim?.Id ?? "minecraft:overworld";
        string dimTitle = dim?.Title ?? "Основной мир";

        try
        {
            IReadOnlyList<MapRegionTileInfo> regions = await Task.Run(() => _maps.GetRegionTiles(serverDir, level, dimId), cts.Token);
            if (version != _renderVersion) return;

            if (regions.Count == 0)
            {
                RunOnUi(() =>
                {
                    CanvasWidth = 1024; CanvasHeight = 1024;
                    SummaryText = dimTitle;
                    StatusText = "Нет сохранённых участков — побывайте в мире и нажмите «Обновить карту».";
                    IsBusy = false;
                });
                return;
            }

            int minRx = regions.Min(r => r.Rx), maxRx = regions.Max(r => r.Rx);
            int minRz = regions.Min(r => r.Rz), maxRz = regions.Max(r => r.Rz);
            double focusX = 0, focusY = 0;
            IReadOnlyList<MapPlayerMarker> players = Array.Empty<MapPlayerMarker>();

            RunOnUi(() =>
            {
                CanvasWidth = (maxRx - minRx + 1) * 512;
                CanvasHeight = (maxRz - minRz + 1) * 512;
                OriginBlockX = minRx * 512;
                OriginBlockZ = minRz * 512;

                MapRegionTileInfo first = regions[0];
                LastFocusX = (first.Rx - minRx + 0.5) * 512;
                LastFocusY = (first.Rz - minRz + 0.5) * 512;
                focusX = LastFocusX; focusY = LastFocusY;

                if (dimId == "minecraft:overworld")
                {
                    players = _maps.GetPlayerMarkers(serverDir, level);
                    foreach (MapPlayerMarker p in players)
                        PlayerDots.Add(new MapDotViewModel(p.Name, p.BlockX - OriginBlockX, p.BlockZ - OriginBlockZ));
                }

                SummaryText = $"{dimTitle} · участков мира: {regions.Count}";
                StatusText = "Загружаю сохранённые участки…";
            });

            // Центрируем обзор на главном потоке, пока соседние участки прорисовываются.
            RunOnUi(() => RequestCenterOn?.Invoke(focusX, focusY));

            int shown = 0;
            void ReportTile(MapTileViewModel tile)
            {
                Action apply = () =>
                {
                    if (version != _renderVersion) return;
                    Tiles.Add(tile);
                    shown++;
                    SummaryText = $"{dimTitle} · показано участков: {shown} из {regions.Count}";
                    StatusText = shown < regions.Count ? $"Подгрузка: {shown} из {regions.Count}" : "Готово";
                };
                if (_dispatcher.CheckAccess()) apply();
                else _dispatcher.BeginInvoke(DispatcherPriority.Background, apply);
            }

            await Task.Run(async () =>
            {
                // 1) Мгновенно отдаём участки из кэша (без перерисовки).
                foreach (MapRegionTileInfo info in regions.Where(r => r.IsCached))
                {
                    cts.Token.ThrowIfCancellationRequested();
                    ImageSource? img = LoadTileImage(info.CachePngPath);
                    if (img != null) ReportTile(new MapTileViewModel((info.Rx - minRx) * 512, (info.Rz - minRz) * 512, img));
                }

                // 2) Недостающие участки дорисовываем в фоне по 4 параллельно, начиная с ближних к центру мира.
                var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cts.Token };
                await Parallel.ForEachAsync(regions.Where(r => !r.IsCached), parallelOptions, async (info, token) =>
                {
                    MapRegionTileResult rendered = await _maps.RenderRegionTileAsync(info, token).ConfigureAwait(false);
                    ImageSource? img = LoadTileImage(rendered.ImagePath);
                    if (img != null)
                        ReportTile(new MapTileViewModel((info.Rx - minRx) * 512, (info.Rz - minRz) * 512, img));
                });
            }, cts.Token);

            RunOnUi(() =>
            {
                if (version != _renderVersion) return;
                SummaryText = $"{dimTitle} · показано участков: {Tiles.Count} из {regions.Count}";
                StatusText = Tiles.Count > 0 ? "Готово" : "Не удалось прочитать сохранённые участки.";
            });
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            RunOnUi(() => StatusText = "Не удалось загрузить карту: " + ex.Message);
        }
        finally { if (version == _renderVersion) RunOnUi(() => IsBusy = false); }
    }

    private static ImageSource? LoadTileImage(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            // Не ставим IgnoreImageCache при загрузке из StreamSource: при Freeze() WPF вызывает RemoveFromCache(null Uri).
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                bmp.StreamSource = fs;
                bmp.EndInit();
            }
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
