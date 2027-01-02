using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;
using CraftHost.ViewModels;
using CraftHost.Views;
using CraftHost.Views.Dialogs;
using MahApps.Metro.IconPacks;

namespace CraftHost.Tests;

/// <summary>Рендерит реальные XAML-представления без старта приложения: CRAFTHOST_CAPTURE_APP_UI=&lt;папка&gt;.</summary>
internal static class AppUiCapture
{
    public static Task RunAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/CraftHost;component/Resources/Styles.xaml", UriKind.Absolute)
                });
                app.Resources["BoolToVis"] = new BoolToVisibilityConverter();
                app.Resources["InverseBool"] = new InverseBoolConverter();
                app.Resources["NullToVis"] = new NullToVisibilityConverter();
                app.Resources["CountToVis"] = new CountToVisibilityConverter();
                app.Resources["StatusToBrush"] = new StatusToBrushConverter();
                app.Resources["StatusToText"] = new StatusToTextConverter();
                app.Resources["LogLevelToBrush"] = new LogLevelToBrushConverter();
                RenderAll(outputDirectory, app);
                done.SetResult(true);
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
            finally
            {
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    private static void RenderAll(string dir, Application app)
    {
        Brush bg = (Brush)app.Resources["BgBrush"];
        ServerCardViewModel MakeCard(string name, string iconKind, ServerCoreType core, string ver, int port, int ram, string net, string dir, ServerStatus st, int members)
        {
            var p = new ServerProfile { Name = name, IconKind = iconKind, NetworkModes = new List<string> { net }, Settings = new ServerSettings { ServerDisplayName = name, CoreType = core, MinecraftVersion = ver, Port = port, MaxMemoryMb = ram * 1024, ServerDirectory = dir, MaxPlayers = 20 }, AllowedTelegramUserIds = Enumerable.Range(1, members).Select(i => (long)i).ToList(), MembersExplicitlyConfigured = true };
            p.Modpack.GitHubUrl = name.StartsWith("Магия") ? "https://github.com/example/magic" : "";
            p.Modpack.InstalledTag = "v2.4.0";
            return new ServerCardViewModel(p) { Status = st };
        }
        var cards = new ObservableCollection<ServerCardViewModel>
        {
            MakeCard("Магия и технологии", "CubeOutline", ServerCoreType.Forge, "1.20.1", 25565, 8, "Radmin", @"C:\Servers\MagicTech", ServerStatus.Running, 12),
            MakeCard("Выживание с друзьями", "PineTree", ServerCoreType.Paper, "1.21.1", 25566, 4, "Hamachi", @"C:\Servers\VanillaFriends", ServerStatus.Stopped, 3),
            MakeCard("Скайблок с модами", "RocketLaunch", ServerCoreType.Fabric, "1.20.1", 25567, 6, "Radmin", @"C:\Servers\SkyPack", ServerStatus.Stopped, 5)
        };
        var serverPreview = new PreviewServersData { Cards = cards, HomeTiles = new ObservableCollection<object>(cards.Cast<object>().Concat(new object[] { new AddServerCardItem() })) };
        // Первая карточка с демонстрационным PNG-аватаром, как в реальном server-icon.png.
        string iconDemoDir = Path.Combine(tempRootForDemoIcon(), "demo-icon");
        Directory.CreateDirectory(iconDemoDir);
        var iconDraw = new System.Windows.Media.DrawingVisual();
        using (var dc = iconDraw.RenderOpen())
        {
            dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 80, 70)), null, new System.Windows.Rect(0, 0, 64, 64));
            dc.DrawRectangle(System.Windows.Media.Brushes.MediumSpringGreen, null, new System.Windows.Rect(14, 14, 36, 36));
        }
        var demoBmp = new System.Windows.Media.Imaging.RenderTargetBitmap(64, 64, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        demoBmp.Render(iconDraw);
        var demoPng = new System.Windows.Media.Imaging.PngBitmapEncoder();
        demoPng.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(demoBmp));
        using (FileStream fs = File.Create(ServerIconService.GetIconPath(iconDemoDir))) demoPng.Save(fs);
        cards[0].Profile.Settings.ServerDirectory = iconDemoDir;
        cards[0].Profile.NetworkModes = new List<string> { "Radmin", "Hamachi" };

        RenderWrapped(new ServersView { DataContext = serverPreview }, 1180, 780, bg, Path.Combine(dir, "servers_2.0.png"));

        string tempDir = Path.Combine(Path.GetTempPath(), "crafthost-wizard-preview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var wizard = new ServerWizardViewModel(new AppPaths(tempDir, tempDir), new[] { 25565 })
            {
                ServerName = "Магия и технологии",
                GitHubUrl = "https://github.com/example/magic-tech-pack",
                AssetPattern = "server",
                MaxMemoryGb = 8,
                NetworkName = "magic-craft"
            };
            // Проверяем выпадающий список версии программным выбором элемента до снимка шага 0.
            RenderWindowContent(new ServerWizardDialog(wizard), wizard, 880, 740, bg, Path.Combine(dir, "wizard_2.0.png"), beforeRender: root =>
            {
                ComboBox combo = FindVisualChildren<ComboBox>(root).First(c => c.ItemsSource != null && c.Items.Count == wizard.VersionPresets.Count && !c.IsEditable);
                combo.SelectedItem = "1.21.4";
                if (wizard.MinecraftVersion != "1.21.4") throw new InvalidOperationException("Выбор версии в ComboBox не обновил MinecraftVersion");
                combo.SelectedItem = "1.20.1";
                if (wizard.MinecraftVersion != "1.20.1") throw new InvalidOperationException("Повторный выбор версии в ComboBox не сработал");
                wizard.UseRadmin = true; wizard.UseHamachi = true; wizard.UsePortForward = true;
            });

        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }

        var modsPreview = new PreviewModsData
        {
            ModsDirectory = @"C:\Servers\MagicTech\mods",
            GitHubUrl = "https://github.com/example/magic-tech-pack",
            AssetPattern = "server",
            ModpackVersionText = "Установлена: v2.4.0",
            SummaryText = "Всего: 4  ·  включено: 3  ·  выключено: 1",
            StatusText = "Изменения вступают в силу после перезапуска сервера.",
            Mods = new ObservableCollection<ModItem>
            {
                new() { FileName = "jei-1.20.1-forge.jar", DisplayName = "Just Enough Items", Version = "15.20", SizeText = "1,4 МБ", IsEnabled = true },
                new() { FileName = "biomesoplenty-1.20.1.jar", DisplayName = "Biomes O' Plenty", Version = "18.0.0", SizeText = "18,2 МБ", IsEnabled = true },
                new() { FileName = "mekanism-10.4.jar", DisplayName = "Mekanism", Version = "10.4.16", SizeText = "7,8 МБ", IsEnabled = true },
                new() { FileName = "old-map-tool.jar.disabled", DisplayName = "Old Map Tool", Version = "0.9", SizeText = "620 КБ", IsEnabled = false }
            }
        };
        RenderWrapped(new ModsView { DataContext = modsPreview }, 1180, 940, bg, Path.Combine(dir, "mods_2.0.png"));

        var membersPreview = new PreviewMembersData();
        RenderWrapped(new ServerTelegramView { DataContext = membersPreview }, 1180, 780, bg, Path.Combine(dir, "server_members_2.0.png"));

        var globalPreview = new PreviewGlobalData();
        RenderWrapped(new GlobalAppSettingsView { DataContext = globalPreview }, 1180, 760, bg, Path.Combine(dir, "global_settings_2.0.png"));

        var mapTiles = new ObservableCollection<MapTileViewModel>();
        for (int tx = 0; tx < 2; tx++)
            for (int tz = 0; tz < 2; tz++)
                mapTiles.Add(new MapTileViewModel(tx * 512, tz * 512, DrawSyntheticTile(tx, tz)));
        var mapDim = new MapDimensionInfo("minecraft:overworld", "Основной мир", @"C:\Servers\MagicTech\world\region", 4);
        var mapPreview = new PreviewMapData
        {
            Dimensions = new List<MapDimensionInfo> { mapDim },
            SelectedDimension = mapDim,
            Tiles = mapTiles,
            PlayerDots = new ObservableCollection<MapDotViewModel> { new("Steve", 410, 360), new("Alex", 620, 590) },
            CanvasWidth = 1024,
            CanvasHeight = 1024,
            SummaryText = "Основной мир · показано участков: 4 из 4",
            StatusText = "Готово"
        };
        RenderWrapped(new VanillaMapView { DataContext = mapPreview }, 1180, 780, bg, Path.Combine(dir, "map_2.0.png"));

        RenderConsoleCheck(bg, Path.Combine(dir, "console_2.0.png"));
        RenderInventoryOverlay(bg, dir);
        RenderPlayerStatsCard(dir);
 
        RenderPlayerStatsDetailOverlay(dir);
        RenderSettingsCompactCheck(dir);
    }


    public sealed class StatsDetailPreview
    {
        public bool IsPlayerStatsDetailOpen => true;
        public bool IsInventoryOpen => false;
        public string PlayerStatsDetailTitle => "Подробная статистика · Steve";
        public string PlayerStatsDetailSearch { get; set; } = "";
        public string PlayerStatsDetailSummary => "Сумма: 6 713 · строк: 8";
        public string StatsDetailFootnote => "Игра не хранит места и координаты убийств — группировка по существам и источнику (мод).";
        public ObservableCollection<PlayerStatDetailRow> PlayerStatsDetailRows { get; set; } = new();
        public RelayCommand<string> SelectStatsDetailTabCommand { get; } = new(_ => { });
        public RelayCommand ClosePlayerStatsDetailCommand { get; } = new(() => { });
        public RelayCommand OpenPlayerStatsDetailCommand { get; } = new(() => { });
    }

    private static void RenderPlayerStatsDetailOverlay(string dir)
    {
        string[] names = { "Зомби", "Скелет", "Крипер", "Паук", "Пещерный паук", "Радужная форель", "Ведьма", "Зомби-житель" };
        int[] counts = { 3210, 1420, 860, 690, 312, 96, 74, 51 };
        var rows = new ObservableCollection<PlayerStatDetailRow>();
        for (int i = 0; i < names.Length; i++)
            rows.Add(new PlayerStatDetailRow
            {
                Name = names[i],
                SubText = i == 5 ? "Источник: TerraFirmaCraft" : "Источник: Minecraft (ваниль)",
                CountText = PlayerStatisticsService.FormatCompact(counts[i]),
                ExactText = PlayerStatisticsService.FormatExact(counts[i]),
                RawValue = counts[i],
                ItemId = "minecraft:entity_" + i,
                FallbackIcon = MahApps.Metro.IconPacks.PackIconMaterialKind.SkullOutline
            });
        var preview = new StatsDetailPreview { PlayerStatsDetailRows = rows };
        var view = new PlayersView { DataContext = preview };
        var host = new Border { Width = 1280, Height = 900, Background = (Brush)Application.Current.Resources["BgBrush"], Child = view };
        var win = new Window { Width = 1280, Height = 900, WindowStyle = WindowStyle.None, ShowInTaskbar = false, Left = -3200, Top = 0, Content = host };
        win.Show();
        Pump(350);
        SaveVisual(host, Path.Combine(dir, "player_stats_detail_2.0.png"));
        win.Close();
    }

    public sealed class PreviewSettingsCompact
    {
        public string ServerDirectory { get; set; } = @"C:\Servers\VanillaDemo";
        public string JavaPath { get; set; } = @"C:\Java\jdk-21\bin\java.exe";
        public string JarPath { get; set; } = "server.jar";
        public string MinMemoryText { get; set; } = "1024";
        public string MaxMemoryText { get; set; } = "4096";
        public string JvmArguments { get; set; } = "-XX:+UseG1GC -XX:MaxGCPauseMillis=200";
        public string ProgramArguments { get; set; } = "nogui";
        public string ProgramArgumentsHint => "Аргументы после JAR";
        public string CorePathHint => "Ядро сервера в папке установки";
        public bool UseRadmin { get; set; } = true;
        public bool UseHamachi { get; set; }
        public bool UsePortForward { get; set; } = true;
        public string NetworkName { get; set; } = "vanilla-friends";
        public string NetworkPassword { get; set; } = "";
        public string PortText { get; set; } = "25565";
        public string LevelName { get; set; } = "world";
        public string ServerDisplayName { get; set; } = "Ванильный сервер";
    }

    private static void RenderSettingsCompactCheck(string dir)
    {
        var view = new SettingsView { DataContext = new PreviewSettingsCompact() };
        var host = new Border { Width = 1500, Height = 1060, Background = (Brush)Application.Current.Resources["BgBrush"], Child = view };
        var win = new Window { Width = 1500, Height = 1060, WindowStyle = WindowStyle.None, ShowInTaskbar = false, Left = -3200, Top = 0, Content = host };
        win.Show();
        Pump(250);
        if (view.FindName("NetworkCard") is Border net && net.Parent is Panel panel)
        {
            int idx = panel.Children.IndexOf(net);
            if (idx > 0 && panel.Children[idx - 1] is FrameworkElement prev)
            {
                double prevBottom = prev.TranslatePoint(new Point(0, 0), panel).Y + prev.ActualHeight;
                double netTop = net.TranslatePoint(new Point(0, 0), panel).Y;
                double gap = netTop - prevBottom;
                Console.WriteLine($"Settings left column gap before NetworkCard: {gap:0.0} px");
                if (gap < 0 || gap > 40) throw new InvalidOperationException($"Некорректный зазор перед карточкой сети: {gap}");
            }
            if (panel is FrameworkElement leftPanel)
                Console.WriteLine($"Settings left panel bottom Y={leftPanel.TranslatePoint(new Point(0, 0), view).Y + leftPanel.ActualHeight:0.0}, height={leftPanel.ActualHeight:0.0}");
        }
        SaveVisual(host, Path.Combine(dir, "settings_compact_2.0.png"));
        ScrollViewer? sv = FindVisualChildren<ScrollViewer>(host).FirstOrDefault();
        sv?.ScrollToEnd();
        Pump(200);
        SaveVisual(host, Path.Combine(dir, "settings_compact_bottom.png"));
        win.Close();
    }

    private static void RenderPlayerStatsCard(string dir)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "crafthost-stats-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var paths = new AppPaths(Path.Combine(tmp, "app"), Path.Combine(tmp, "docs"));
            paths.EnsureCreated();
            var settings = new SettingsService(paths);
            settings.Load();
            var catalog = new ItemCatalogService(settings);
            var data = new PlayerStatisticsData
            {
                HasFile = true,
                PlayTimeTicks = (long)(14.42 * 86400 * 20),
                MobKills = 128450,
                PlayerKills = 37,
                Deaths = 86,
                WalkCm = 2_845_000_000L,
                SprintCm = 1_620_000_000L,
                MinedTotal = 1_482_000,
                UsedTotal = 934_200,
                CraftedTotal = 512_400,
                PickedUpTotal = 2_810_000,
                TopKills = new List<PlayerTopEntry>
                {
                    new("minecraft:zombie", 4210), new("minecraft:skeleton", 1870), new("minecraft:creeper", 640),
                    new("minecraft:spider", 512), new("tfc:rainbow_trout", 96)
                },
                TopMined = new List<PlayerTopEntry>
                {
                    new("minecraft:stone", 184000), new("minecraft:deepslate", 92000), new("minecraft:oak_log", 34500), new("minecraft:iron_ore", 12800)
                }
            };
            var statsVm = PlayerStatisticsViewModel.Build(data, catalog);
            var previewContext = new
            {
                HasPlayerStats = true,
                ShowPlayerStatsEmpty = false,
                PlayerStats = statsVm
            };
            var cardView = new PlayersView { DataContext = previewContext };
            if (cardView.FindName("PlayerStatsCard") is not Border card) throw new InvalidOperationException("PlayerStatsCard не найден");
            ((System.Windows.Controls.Panel)card.Parent).Children.Remove(card);
            var host = new Border { DataContext = previewContext, Background = backgroundBrushFromApp(), Child = card, Width = 1040, Padding = new Thickness(12) };
            card.DataContext = previewContext;
            host.Measure(new Size(1040, 1400)); host.Arrange(new Rect(0, 0, 1040, 1400)); host.UpdateLayout();
            card.Measure(new Size(1016, double.PositiveInfinity));
            double desiredH = Math.Max(260, card.DesiredSize.Height) + 24;
            host.Measure(new Size(1040, desiredH)); host.Arrange(new Rect(0, 0, 1040, desiredH)); host.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Render);
            host.UpdateLayout();
            SaveVisual(host, Path.Combine(dir, "player_stats_2.0.png"));
        }
        finally { try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { } }

        static Brush backgroundBrushFromApp() => (Brush)Application.Current.Resources["BgBrush"];
    }

    private static ImageSource MakePreviewIcon(byte r, byte g, byte b)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb((byte)Math.Max(0, r - 35), (byte)Math.Max(0, g - 35), (byte)Math.Max(0, b - 35))), null, new Rect(3, 3, 26, 26));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(r, g, b)), null, new Rect(7, 7, 18, 18));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb((byte)Math.Min(255, r + 40), (byte)Math.Min(255, g + 40), (byte)Math.Min(255, b + 40))), null, new Rect(7, 7, 18, 6));
        }
        var bmp = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    private static void RenderInventoryOverlay(Brush background, string dir)
    {
        var icons = new (string Id, string Name, byte R, byte G, byte B, int Count)[]
        {
            ("minecraft:diamond", "Алмаз", 98, 224, 214, 64),
            ("minecraft:diamond_sword", "Алмазный меч", 80, 196, 190, 1),
            ("minecraft:gold_ingot", "Золотой слиток", 245, 205, 66, 24),
            ("minecraft:iron_ingot", "Железный слиток", 216, 219, 224, 42),
            ("minecraft:oak_log", "Дубовое бревно", 126, 96, 52, 18),
            ("minecraft:grass_block", "Блок травы", 95, 159, 53, 32),
            ("minecraft:bread", "Хлеб", 201, 155, 76, 12),
            ("minecraft:ender_pearl", "Жемчуг Эндера", 36, 98, 92, 6)
        };
        var main = new ObservableCollection<InventorySlotViewModel>();
        for (int i = 0; i < 27; i++)
        {
            var slot = new InventorySlotViewModel { Slot = 9 + i };
            if (i is 1 or 5 or 11 or 16)
            {
                var s = icons[i % icons.Length];
                slot.SetItem(s.Id, s.Count, MakePreviewIcon(s.R, s.G, s.B), "", s.Name);
            }
            main.Add(slot);
        }
        var hotbar = new ObservableCollection<InventorySlotViewModel>();
        for (int i = 0; i < 9; i++)
        {
            var slot = new InventorySlotViewModel { Slot = i };
            if (i is 0 or 1 or 3)
            {
                var s = icons[i];
                slot.SetItem(s.Id, s.Count, MakePreviewIcon(s.R, s.G, s.B), "", s.Name);
            }
            hotbar.Add(slot);
        }
        var armor = new ObservableCollection<InventorySlotViewModel>();
        for (int i = 0; i < 4; i++)
        {
            var slot = new InventorySlotViewModel { Slot = 100 + i };
            if (i == 0) slot.SetItem("minecraft:iron_helmet", 1, MakePreviewIcon(210, 214, 220), "", "Железный шлем");
            armor.Add(slot);
        }
        var offhand = new ObservableCollection<InventorySlotViewModel> { new() { Slot = -106 } };
        var picker = new ObservableCollection<ItemPickerEntry>();
        foreach (var s in icons) picker.Add(new ItemPickerEntry { Id = s.Id, Name = s.Name, Icon = MakePreviewIcon(s.R, s.G, s.B) });
        picker.Add(new ItemPickerEntry { Id = "minecraft:diamond_ore", Name = "Алмазная руда", Icon = MakePreviewIcon(120, 130, 140) });
        picker.Add(new ItemPickerEntry { Id = "minecraft:diamond_block", Name = "Блок алмазов", Icon = MakePreviewIcon(90, 230, 220) });
        picker.Add(new ItemPickerEntry { Id = "minecraft:diamond_axe", Name = "Алмазный топор", Icon = MakePreviewIcon(80, 196, 190) });

        var preview = new PreviewInventoryData
        {
            MainSlots = main,
            HotbarSlots = hotbar,
            ArmorSlots = armor,
            OffhandSlots = offhand,
            ItemPickerResults = picker,
            SelectedSlot = main[2],
            EditItemId = "minecraft:diamond",
            EditItemCount = "64"
        };
        preview.MainSlots[2].SetItem("minecraft:diamond", 64, MakePreviewIcon(98, 224, 214), "", "Алмаз");

        var view = new PlayersView { DataContext = preview };
        var host = new Border { Width = 1260, Height = 900, Background = background, Child = view };
        var win = new Window { Width = 1260, Height = 900, WindowStyle = WindowStyle.None, ShowInTaskbar = false, Left = -3200, Top = 0, Content = host };
        win.Show();
        Pump(300);
        SaveVisual(host, Path.Combine(dir, "inventory_ui_2.0.png"));

        view.ShowActionPopupForPreview(main[2]);
        Pump(450);
        host.UpdateLayout();
        SaveVisual(host, Path.Combine(dir, "inventory_popup_2.0.png"));
        win.Close();
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    public sealed class PreviewInventoryData
    {
        public bool IsInventoryOpen => true;
        public bool IsPlayerStatsDetailOpen => false;
        public string InventoryTitle => "Инвентарь · Steve";
        public string InventoryXpText { get; set; } = "24";
        public string InventoryHealthText { get; set; } = "20";
        public string InventoryFoodText { get; set; } = "18";
        public ObservableCollection<InventorySlotViewModel> ArmorSlots { get; set; } = new();
        public ObservableCollection<InventorySlotViewModel> OffhandSlots { get; set; } = new();
        public ObservableCollection<InventorySlotViewModel> MainSlots { get; set; } = new();
        public ObservableCollection<InventorySlotViewModel> HotbarSlots { get; set; } = new();
        public ObservableCollection<InventorySlotViewModel> ExtraSlots { get; set; } = new();
        public bool HasExtraSlots => false;
        public ImageSource? CharacterImage => null;
        public bool HasCharacterImage => false;
        public string SelectedName => "Steve";
        public string EditorTitle => "Слот 11 · Основной инвентарь";
        public string ItemSearchText { get; set; } = "алмаз";
        public ObservableCollection<ItemPickerEntry> ItemPickerResults { get; set; } = new();
        public object? SelectedPickerItem { get; set; }
        public string ItemPickerHint => "Найдено: 12";
        public string EditItemId { get; set; } = "minecraft:diamond";
        public string EditItemCount { get; set; } = "64";
        public InventorySlotViewModel? SelectedSlot { get; set; }
        public RelayCommand ApplySlotCommand { get; } = new(() => { });
        public RelayCommand ClearSlotCommand { get; } = new(() => { });
        public RelayCommand AddToFreeSlotCommand { get; } = new(() => { });
        public RelayCommand CloseInventoryCommand { get; } = new(() => { });
        public RelayCommand SaveInventoryCommand { get; } = new(() => { });
        public string InventoryStatusText => "В слоте 11: Алмаз ×64";
    }

    private static ImageSource DrawSyntheticTile(int tx, int tz)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(95, 159, 53)), null, new Rect(0, 0, 512, 512));
            var forest = new SolidColorBrush(Color.FromRgb(58, 118, 40));
            var sand = new SolidColorBrush(Color.FromRgb(219, 211, 160));
            var water = new SolidColorBrush(Color.FromRgb(46, 92, 210));
            dc.DrawRectangle(forest, null, new Rect(40 + tx * 30, 60 + tz * 20, 150, 130));
            dc.DrawRectangle(forest, null, new Rect(260 - tx * 20, 280 + tz * 30, 170, 120));
            dc.DrawRectangle(water, null, new Rect(180 + tx * 80, 0, 90, 512));
            dc.DrawRectangle(sand, null, new Rect(170 + tx * 80, 0, 12, 512));
            dc.DrawRectangle(sand, null, new Rect(268 + tx * 80, 0, 12, 512));
        }
        var bmp = new RenderTargetBitmap(512, 512, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    public sealed class PreviewMapData
    {
        public string SummaryText { get; set; } = "";
        public string StatusText { get; set; } = "";
        public string SaveButtonText => "Обновить карту";
        public string ZoomText => "65%";
        public List<MapDimensionInfo> Dimensions { get; set; } = new();
        public MapDimensionInfo? SelectedDimension { get; set; }
        public ObservableCollection<MapTileViewModel> Tiles { get; set; } = new();
        public ObservableCollection<MapDotViewModel> PlayerDots { get; set; } = new();
        public int CanvasWidth { get; set; } = 1024;
        public int CanvasHeight { get; set; } = 1024;
        public bool CanUseBlueMap => true;
        public object? ZoomOutCommand => null;
        public object? ZoomInCommand => null;
        public object? SaveAndRefreshCommand => null;
        public object? OpenBlueMapCommand => null;
    }

    private static void RenderConsoleCheck(Brush background, string path)
    {
        var entries = new ObservableCollection<LogEntry>();
        string[] sample = { "[Server thread/INFO]: Preparing spawn area 45%", "[Server thread/WARN]: Can't keep up! Running 3125ms behind", "[Server thread/ERROR]: Failed to load mod config example.cfg", "> say Привет всем", "Steve joined the game", "Alex left the game", "CraftHost: сервер готов к работе" };
        LogLevel[] levels = { LogLevel.Info, LogLevel.Warn, LogLevel.Error, LogLevel.Command, LogLevel.Info, LogLevel.Info, LogLevel.System };
        for (int i = 0; i < 60; i++) entries.Add(new LogEntry { Timestamp = DateTime.Now.AddSeconds(i), Message = sample[i % sample.Length] + " #" + (i + 1), Level = levels[i % levels.Length] });
        entries.Add(new LogEntry { Timestamp = DateTime.Now, Message = "<Alex> Проверка последней строки — должна быть видна после ↓ Вниз", Level = LogLevel.ServerMessage });
        var stub = new PreviewConsoleData { Entries = entries, AutoScroll = true, ShowInfo = true, ShowWarnError = true, ShowCommands = true, ShowSystem = true, ShowServerMessages = true };
        var view = new ConsoleView { DataContext = stub };
        var host = new Border { Width = 1180, Height = 760, Background = background, Child = view };
        host.Measure(new Size(1180, 760)); host.Arrange(new Rect(0, 0, 1180, 760)); host.UpdateLayout();
        host.UpdateLayout();
        ScrollViewer sv = FindVisualChildren<ScrollViewer>(host).OrderByDescending(s => s.ViewportHeight).First();
        sv.ScrollToTop(); host.UpdateLayout();
        Button bottomBtn = FindVisualChildren<Button>(host).First(b => (b.Tag as string) == "scroll-bottom");
        bottomBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        host.UpdateLayout(); Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Render); host.UpdateLayout();
        double tail = sv.ExtentHeight - sv.VerticalOffset - sv.ViewportHeight;
        if (sv.ExtentHeight > sv.ViewportHeight + 40 && tail > 120)
            throw new InvalidOperationException($"Кнопка ↓ Вниз не прокрутила в конец: осталось {tail:0} px");
        SaveVisual(host, path);
    }

    private static void RenderWindowContent(Window window, object dataContext, int width, int height, Brush background, string path, bool scrollBottom = false, Action<FrameworkElement>? beforeRender = null)
    {
        if (window.Content is not FrameworkElement root) throw new InvalidOperationException("Диалог без содержимого");
        window.Content = null;
        root.DataContext = dataContext;
        RenderWrapped(root, width, height, background, path, scrollBottom, beforeRender);
        window.Close();
    }

    private static void RenderWrapped(FrameworkElement view, int width, int height, Brush background, string path, bool scrollBottom = false, Action<FrameworkElement>? beforeRender = null)
    {
        var host = new Border { Width = width, Height = height, Background = background, Child = view };
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();
        beforeRender?.Invoke(view);
        if (scrollBottom)
        {
            foreach (ScrollViewer sv in FindVisualChildren<ScrollViewer>(host)) sv.ScrollToBottom();
            host.UpdateLayout();
        }
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Render);
        SaveVisual(host, path);
    }

    private static void SaveVisual(FrameworkElement host, string path)
    {
        int width = (int)Math.Ceiling(host.ActualWidth > 0 ? host.ActualWidth : host.Width);
        int height = (int)Math.Ceiling(host.ActualHeight > 0 ? host.ActualHeight : host.Height);
        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(host);
        bmp.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using FileStream fs = File.Create(path);
        encoder.Save(fs);
        Console.WriteLine("Captured app UI: " + path);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (T nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

    public sealed class PreviewServersData
    {
        public ObservableCollection<ServerCardViewModel> Cards { get; set; } = new();
        public ObservableCollection<object> HomeTiles { get; set; } = new();
        // CompositeCollection связывает тип ServerCardViewModel, поэтому превью использует реальный VM-класс карточек ниже.
        public bool IsServersTab => true;
        public bool IsTelegramTab => false;
        public bool IsAppSettingsTab => false;
        public bool HasCards => Cards.Count > 0;
        public bool HasNoCards => Cards.Count == 0;
        public object? GlobalTelegram => null;
        public object? GlobalAppSettings => null;
    }
    private static string tempRootForDemoIcon() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CraftHostPreview");

    public sealed class PreviewMembersData
    {
        public string ServerAddress => "Магия и технологии · порт 25565";
        public string StatusText => "Игроки получают уведомления только тех серверов, в списки которых их добавили.";
        public bool ShowLegacyHint => false;
        public bool HasNoMembers => false;
        public AvailableMemberOption? SelectedAvailable { get; set; } = new(202, "Борис (@boris)");
        public ObservableCollection<ServerMemberItem> Members { get; } = new() { new(201, "Алиса", "@alice", "Участник списка"), new(203, "Виктор", "@viktor", "Участник списка") };
        public ObservableCollection<AvailableMemberOption> AvailableToAdd { get; } = new() { new(202, "Борис (@boris)") };
        public ObservableCollection<ServerMemberItem> GlobalAdmins { get; } = new() { new(100, "Алексей", "@admin", "Администратор бота") };
    }

    public sealed class PreviewGlobalData
    {
        public bool MinimizeToTray { get; set; } = true;
        public bool RunAtStartup { get; set; }
        public string UpdateStatusText { get; set; } = "Доступна новая версия 2.0.0 (или проверьте обновления с GitHub).";
        public string CurrentVersion => "2.0.0";
        public string UpdateRepository { get; set; } = "VishneviyLox/CraftHost";
        public string ProgressText => "";
        public bool HasProgress => false;
        public int ProgressValue => 0;
        public string AppDirectory => @"C:\Program Files\CraftHost\";
        public string AppDataDirectory => @"C:\Users\Admin\AppData\Roaming\CraftHost";
    }

    public sealed class PreviewConsoleData
    {
        public ObservableCollection<LogEntry> Entries { get; set; } = new();
        public bool AutoScroll { get; set; }
        public bool ShowInfo { get; set; }
        public bool ShowWarnError { get; set; }
        public bool ShowCommands { get; set; }
        public bool ShowSystem { get; set; }
        public bool ShowServerMessages { get; set; }
        public string EmptyText => "";
        public string CommandText { get; set; } = "";
        public bool IsInputEnabled => true;
    }

    public sealed class PreviewModsData
    {
        public string ModsDirectory { get; set; } = "";
        public string GitHubUrl { get; set; } = "";
        public string AssetPattern { get; set; } = "";
        public string ModpackVersionText { get; set; } = "";
        public string SummaryText { get; set; } = "";
        public string StatusText { get; set; } = "";
        public string ProgressText => "";
        public bool HasProgress => false;
        public bool HasNoMods => false;
        public bool IsIdle => true;
        public ObservableCollection<ModItem> Mods { get; set; } = new();
    }
}
