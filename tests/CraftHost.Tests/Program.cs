using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;
using CraftHost.ViewModels;

namespace CraftHost.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        string? captureDir = Environment.GetEnvironmentVariable("CRAFTHOST_CAPTURE_BOT_UI");
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            await BotUiCapture.RunAsync(captureDir);
            return 0;
        }
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("ServerPropertiesDocument: разбор, экранирование, комментарии", TestServerPropertiesDocument),
            ("CommandLineTokenizer: кавычки и аргументы", TestCommandLineTokenizer),
            ("ProcessTextDecoder: UTF-8, CP866 и CP1251 без «кракозябр»", TestProcessTextDecoder),
            ("LaunchPlanBuilder: Vanilla, EULA, Forge, Script", TestLaunchPlanBuilder),
            ("SettingsService: сохранение и шифрование токена DPAPI", TestSettingsService),
            ("ServerPropertiesService: level-name и сохранение параметров мира", TestServerPropertiesService),
            ("BackupService: создание, исключения, восстановление, Zip Slip", TestBackupService),
            ("MinecraftPingService: современный протокол на локальном сервере", TestMinecraftPing),
            ("NbtFile и PlayerService: игроки, инвентарь, сохранение с бэкапом", TestPlayerService),
            ("ItemIconService: иконки из моделей, блоков и динамических предметов", TestItemIconService),
            ("ServerCommandHelper: /say → цветной tellraw, /admin send скрипт", TestServerCommandHelper),
            ("BlueMapService: определение мода, порт и профили экономии ресурсов", TestBlueMapService),
            ("ItemCatalogService: поиск предметов с русскими названиями из lang", TestItemCatalogService),
            ("BanService: бан на срок/навсегда, список и разбан", TestBanService),
            ("SchedulerService: отложенная отправка в игру/Telegram и удаление", TestSchedulerService),
            ("TelegramUserStore: заявки, роли, чёрный список, ручное добавление", TestTelegramUserStore),
            ("CustomCommandService: генерация KubeJS-скрипта и действия", TestCustomCommandService),
            ("ServerManager: запуск скрипта, консоль, остановка", TestServerManagerScript),
            ("ServerManager: аварийное завершение и автоперезапуск", TestServerManagerCrash),
            ("JavaLocator: поиск Java из .minecraft и рекомендация версии", TestJavaLocator),
            ("TelegramBotService: права, EULA, команды, уведомления, бэкап, остановка", TestTelegramBotEndToEnd),
            ("TelegramBotService: техобслуживание, beta-тест, ники пользователей, новые получатели", TestTelegramMaintenanceAndBeta),
        };

        foreach (var (name, run) in tests)
        {
            await RunTestAsync(name, run);
        }

        if (Environment.GetEnvironmentVariable("CRAFTHOST_NETWORK_TESTS") == "1")
        {
            await RunTestAsync("Сеть: списки версий Vanilla/Paper/Purpur/Fabric", TestCoreVersionLists);
        }

        if (Environment.GetEnvironmentVariable("CRAFTHOST_NETWORK_DOWNLOAD_TESTS") == "1")
        {
            await RunTestAsync("Сеть: загрузка Vanilla, Purpur и Fabric 1.20.1", TestCoreDownloads);
        }

        if (Environment.GetEnvironmentVariable("CRAFTHOST_REAL_SERVER_TEST") == "1")
        {
            await RunTestAsync("Интеграция: реальный Paper 1.20.1 — запуск, ping, консоль, остановка", TestRealPaperServer);
        }

        Console.WriteLine();
        Console.WriteLine($"Итого: успешно {_passed}, провалено {_failed}.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task> run)
    {
        try
        {
            await run();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}");
            Console.WriteLine("       " + ex.GetType().Name + ": " + ex.Message.Replace("\n", "\n       "));
        }
    }

    // ------------------------------------------------------------------
    private static Task TestServerPropertiesDocument()
    {
        const string content = "# comment\nserver-port=25565\nmotd=\\u041f\\u0440\\u0438\\u0432\\u0435\\u0442\nview-distance=10\n";
        var doc = new ServerPropertiesDocument(content);
        Assert(doc.Get("server-port") == "25565", "port");
        Assert(doc.Get("motd") == "Привет", "unescape unicode");
        doc.Set("motd", "Мир и труд");
        doc.Set("server-port", 25566);
        doc.Set("pvp", false);
        string text = doc.ToText();
        Assert(text.StartsWith("# comment"), "comment preserved");
        Assert(text.Contains("motd=\\u041c\\u0438\\u0440 \\u0438 \\u0442\\u0440\\u0443\\u0434"), "Cyrillic escaped");
        Assert(text.Contains("view-distance=10"), "other keys preserved");
        var roundtrip = new ServerPropertiesDocument(text);
        Assert(roundtrip.Get("motd") == "Мир и труд", "roundtrip motd");
        Assert(roundtrip.GetInt("server-port", 0) == 25566, "roundtrip port");
        Assert(roundtrip.GetBool("pvp", true) == false, "roundtrip bool");
        return Task.CompletedTask;
    }

    private static Task TestCommandLineTokenizer()
    {
        IReadOnlyList<string> tokens = CommandLineTokenizer.Split("-Xms1G -XX:+UseG1GC \"-Dfoo=bar baz\" -Dname=O\\\"Reilly");
        Assert(tokens.Count == 4, "count " + tokens.Count);
        Assert(tokens[0] == "-Xms1G", "token0");
        Assert(tokens[2] == "-Dfoo=bar baz", "quoted token");
        Assert(tokens[3] == "-Dname=O\"Reilly", "escaped quote: " + tokens[3]);
        Assert(CommandLineTokenizer.Split("   ").Count == 0, "empty");
        return Task.CompletedTask;
    }

    private static Task TestProcessTextDecoder()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes("Привет, мир!\r");
        Assert(ProcessTextDecoder.Decode(utf8, 0, utf8.Length) == "Привет, мир!", "UTF-8");

        byte[] bom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Ёжик")];
        Assert(ProcessTextDecoder.Decode(bom, 0, bom.Length) == "Ёжик", "UTF-8 BOM");

        // «Привет, мир!» в CP866 (консоль Windows) и CP1251 (старая Java).
        byte[] cp866 = [0x8F, 0xE0, 0xA8, 0xA2, 0xA5, 0xE2, 0x2C, 0x20, 0xAC, 0xA8, 0xE0, 0x21];
        Assert(ProcessTextDecoder.Decode(cp866, 0, cp866.Length) == "Привет, мир!", "CP866: " + ProcessTextDecoder.Decode(cp866, 0, cp866.Length));

        byte[] cp1251 = [0xCF, 0xF0, 0xE8, 0xE2, 0xE5, 0xF2, 0x2C, 0x20, 0xEC, 0xE8, 0xF0, 0x21];
        Assert(ProcessTextDecoder.Decode(cp1251, 0, cp1251.Length) == "Привет, мир!", "CP1251: " + ProcessTextDecoder.Decode(cp1251, 0, cp1251.Length));

        byte[] ascii = Encoding.ASCII.GetBytes("Done (1.234s)! For help, type \"help\"");
        Assert(ProcessTextDecoder.Decode(ascii, 0, ascii.Length).StartsWith("Done ("), "ASCII");
        return Task.CompletedTask;
    }

    private static Task TestLaunchPlanBuilder()
    {
        using var temp = new TempDir();
        var builder = new LaunchPlanBuilder();
        string dir = Path.Combine(temp.Path, "server");
        Directory.CreateDirectory(dir);
        string java = Path.Combine(temp.Path, "java.exe");
        File.WriteAllText(java, "");
        File.WriteAllText(Path.Combine(dir, "server.jar"), "");

        var settings = new ServerSettings
        {
            ServerDirectory = dir,
            CoreType = ServerCoreType.Vanilla,
            JarPath = "server.jar",
            JavaPath = java,
            MinMemoryMb = 512,
            MaxMemoryMb = 2048,
            JvmArguments = "-XX:+UseG1GC -XX:MaxGCPauseMillis=200",
            ProgramArguments = "nogui"
        };

        Assert(builder.Validate(settings) == null, "validate jar");
        bool eulaThrown = false;
        try { builder.Build(settings, eulaAccepted: false); }
        catch (EulaRequiredException) { eulaThrown = true; }
        Assert(eulaThrown, "EULA required exception");
        Assert(!File.Exists(Path.Combine(dir, "eula.txt")), "eula not written without consent");

        LaunchPlan plan = builder.Build(settings, eulaAccepted: true);
        Assert(plan.IsMinecraft, "is minecraft");
        Assert(plan.FileName == java, "java exe");
        Assert(plan.Arguments.SequenceEqual(new[] { "-Xms512M", "-Xmx2048M", "-Dfile.encoding=UTF-8", "-Dsun.stdout.encoding=UTF-8", "-Dsun.stderr.encoding=UTF-8", "-XX:+UseG1GC", "-XX:MaxGCPauseMillis=200", "-jar", Path.Combine(dir, "server.jar"), "nogui" }), "vanilla args: " + string.Join(" | ", plan.Arguments));
        Assert(File.ReadAllText(Path.Combine(dir, "eula.txt")).Contains("eula=true"), "eula written");

        // Forge: запуск через win_args.txt и user_jvm_args.txt.
        string forgeArgsDir = Path.Combine(dir, "libraries", "net", "minecraftforge", "forge", "1.20.1-47.2.0");
        Directory.CreateDirectory(forgeArgsDir);
        File.WriteAllText(Path.Combine(forgeArgsDir, "win_args.txt"), "-p library");
        var forge = new ServerSettings
        {
            ServerDirectory = dir,
            CoreType = ServerCoreType.Forge,
            JarPath = "server.jar",
            JavaPath = java,
            MinMemoryMb = 1024,
            MaxMemoryMb = 3072,
            JvmArguments = "-XX:+UseG1GC",
            ProgramArguments = "nogui"
        };
        Assert(builder.Validate(forge) == null, "validate forge args");
        LaunchPlan forgePlan = builder.Build(forge, eulaAccepted: true);
        Assert(forgePlan.UsesForgeArguments, "forge uses args");
        Assert(forgePlan.Arguments[0] == "@user_jvm_args.txt", "forge arg0");
        Assert(forgePlan.Arguments[1].StartsWith("@libraries") && forgePlan.Arguments[1].EndsWith("win_args.txt"), "forge arg1: " + forgePlan.Arguments[1]);
        Assert(forgePlan.Arguments[^1] == "nogui", "forge nogui");
        Assert(!forgePlan.Arguments.Any(a => a.StartsWith("-Xmx")), "no duplicate Xmx in forge args");
        string jvmArgs = File.ReadAllText(Path.Combine(dir, "user_jvm_args.txt"));
        Assert(jvmArgs.Contains("-Xms1024M") && jvmArgs.Contains("-Xmx3072M") && jvmArgs.Contains("-XX:+UseG1GC") && jvmArgs.Contains("-Dfile.encoding=UTF-8") && jvmArgs.Contains("-Dsun.stdout.encoding=UTF-8"), "user_jvm_args content");

        // Script: Java не требуется.
        string script = Path.Combine(dir, "start.ps1");
        File.WriteAllText(script, "Write-Output 'ok'");
        var scriptSettings = new ServerSettings
        {
            ServerDirectory = dir,
            CoreType = ServerCoreType.Script,
            JarPath = "start.ps1",
            JavaPath = "",
            ProgramArguments = "--port 25565"
        };
        Assert(builder.Validate(scriptSettings) == null, "validate script without java");
        LaunchPlan scriptPlan = builder.Build(scriptSettings, eulaAccepted: false);
        Assert(scriptPlan.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase), "powershell exe");
        Assert(scriptPlan.Arguments.Contains("-File") && scriptPlan.Arguments.Contains(script), "script args");
        Assert(scriptPlan.Arguments[^2] == "--port" && scriptPlan.Arguments[^1] == "25565", "script extra args");

        // Отсутствующий JAR.
        settings.JarPath = "missing.jar";
        Assert(builder.Validate(settings) != null, "missing jar validation");
        return Task.CompletedTask;
    }

    private static Task TestSettingsService()
    {
        using var temp = new TempDir();
        var paths = new AppPaths(Path.Combine(temp.Path, "appdata"), Path.Combine(temp.Path, "docs"));
        paths.EnsureCreated();
        var service = new SettingsService(paths);
        AppSettings defaults = service.Load();
        Assert(defaults.Server.ServerDirectory == paths.DefaultServerDirectory, "default server directory");

        defaults.Server.ServerDirectory = Path.Combine(temp.Path, "srv");
        defaults.Server.Port = 25570;
        defaults.Server.MaxMemoryMb = 6144;
        defaults.Telegram.Enabled = true;
        defaults.Telegram.BotToken = "123456789:AA_test_token_value_1234567890";
        defaults.Telegram.AdminIds.Add(42);
        defaults.Telegram.NotificationChatIds.Add(777);
        defaults.Telegram.ProxyType = TelegramProxyType.Socks5;
        defaults.Telegram.ProxyHost = "127.0.0.1";
        defaults.Telegram.ProxyPort = 11080;
        defaults.Telegram.ProxyUsername = "proxyuser";
        defaults.Telegram.ProxyPassword = "proxy-secret-pass";
        service.Save(defaults);

        string json = File.ReadAllText(paths.SettingsFile);
        Assert(!json.Contains("AA_test_token_value", StringComparison.Ordinal), "raw token must not be in JSON");
        Assert(!json.Contains("proxy-secret-pass", StringComparison.Ordinal), "raw proxy password must not be in JSON");
        Assert(json.Contains("dpapi:"), "token protected prefix");
        Assert(json.Contains("\"Port\": 25570") || json.Contains("\"Port\":25570"), "server settings saved");

        var service2 = new SettingsService(paths);
        AppSettings loaded = service2.Load();
        Assert(loaded.Server.Port == 25570 && loaded.Server.MaxMemoryMb == 6144, "server settings loaded");
        Assert(loaded.Telegram.BotToken == defaults.Telegram.BotToken, "token roundtrip");
        Assert(loaded.Telegram.AdminIds.SequenceEqual(new long[] { 42 }), "admin ids loaded");
        Assert(loaded.Telegram.NotificationChatIds.SequenceEqual(new long[] { 777 }), "notification ids loaded");
        Assert(loaded.Telegram.ProxyType == TelegramProxyType.Socks5 && loaded.Telegram.ProxyHost == "127.0.0.1" && loaded.Telegram.ProxyPort == 11080, "proxy settings loaded");
        Assert(loaded.Telegram.ProxyUsername == "proxyuser" && loaded.Telegram.ProxyPassword == "proxy-secret-pass", "proxy credentials roundtrip");

        // Повреждённый файл не должен ронять загрузку.
        File.WriteAllText(paths.SettingsFile, "{ broken json");
        var service3 = new SettingsService(paths);
        AppSettings fallback = service3.Load();
        Assert(fallback.Server.Port == 25565, "fallback defaults on corrupt file");
        Assert(Directory.GetFiles(paths.AppDataDirectory, "settings.json.corrupt-*").Length == 1, "corrupt file backed up");
        return Task.CompletedTask;
    }

    private static Task TestServerPropertiesService()
    {
        using var temp = new TempDir();
        string dir = Path.Combine(temp.Path, "server");
        Directory.CreateDirectory(dir);
        // Существующий server.properties с нестандартным ключом, который приложение не должно терять.
        File.WriteAllText(Path.Combine(dir, "server.properties"),
            "# pack config\nlevel-name=old_world\nlevel-type=tfc\\:overworld\nallow-nether=false\nserver-port=25565\n", new UTF8Encoding(false));

        var service = new ServerPropertiesService();
        var settings = new ServerSettings { ServerDirectory = dir, Port = 25570, LevelName = "world", Motd = "Привет, мир!" };
        Assert(service.SyncSettingsFromFile(settings), "sync returns true");
        Assert(settings.LevelName == "old_world", "level-name read from server.properties: " + settings.LevelName);
        Assert(settings.Port == 25565, "port read");

        settings.LevelName = "Тестовый мир";
        settings.MaxPlayers = 64;
        settings.ViewDistance = 8;
        settings.SimulationDistance = 8;
        service.WriteFromSettings(settings);
        string text = File.ReadAllText(Path.Combine(dir, "server.properties"));
        Assert(text.Contains("level-name=\\u0422\\u0435\\u0441\\u0442\\u043e\\u0432\\u044b\\u0439 \\u043c\\u0438\\u0440"), "level-name written with unicode escapes");
        Assert(text.Contains("allow-nether=false"), "unknown key allow-nether preserved");
        Assert(text.Contains("level-type=tfc\\:overworld"), "unknown key level-type preserved");
        Assert(text.Contains("max-players=64") && text.Contains("view-distance=8") && text.Contains("simulation-distance=8"), "pack fields written");

        var synced = new ServerSettings { ServerDirectory = dir };
        Assert(service.SyncSettingsFromFile(synced), "sync 2");
        Assert(synced.LevelName == "Тестовый мир", "level-name roundtrip: " + synced.LevelName);
        Assert(synced.MaxPlayers == 64 && synced.ViewDistance == 8, "pack fields roundtrip");
        return Task.CompletedTask;
    }

    private static async Task TestBackupService()
    {
        using var temp = new TempDir();
        string serverDir = Path.Combine(temp.Path, "server");
        string worldDir = Path.Combine(serverDir, "world");
        string backupDir = BackupService.GetBackupDirectory(serverDir);
        Directory.CreateDirectory(worldDir);
        Directory.CreateDirectory(Path.Combine(serverDir, "logs"));
        Directory.CreateDirectory(backupDir);
        File.WriteAllText(Path.Combine(worldDir, "level.dat"), "ORIGINAL-WORLD");
        File.WriteAllText(Path.Combine(serverDir, "server.properties"), "server-port=25565\n");
        File.WriteAllText(Path.Combine(serverDir, "logs", "latest.log"), "log line");
        File.WriteAllText(Path.Combine(backupDir, "old.zip"), "not a real zip");

        var service = new BackupService();
        BackupInfo created = await service.CreateBackupAsync(serverDir, backupDir, "test", retentionCount: 0);
        Assert(File.Exists(created.FullPath), "backup file exists");
        Assert(created.SizeBytes > 0, "backup size");
        using (ZipArchive zip = ZipFile.OpenRead(created.FullPath))
        {
            var names = zip.Entries.Select(e => e.FullName).ToList();
            Assert(names.Contains("world/level.dat"), "world included");
            Assert(names.Contains("server.properties"), "properties included");
            Assert(!names.Any(n => n.StartsWith("logs/")), "logs excluded");
            Assert(!names.Any(n => n.StartsWith("backups/")), "backups excluded");
        }

        // Восстановление перезаписывает файлы.
        File.WriteAllText(Path.Combine(worldDir, "level.dat"), "CHANGED");
        await service.RestoreAsync(created.FullPath, serverDir);
        Assert(File.ReadAllText(Path.Combine(worldDir, "level.dat")) == "ORIGINAL-WORLD", "restore overwrote level.dat");

        // Zip Slip: вредоносная запись не должна выйти за пределы папки сервера.
        string evilZip = Path.Combine(temp.Path, "evil.zip");
        using (ZipArchive evil = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = evil.CreateEntry("../evil.txt");
            await using StreamWriter writer = new(entry.Open());
            await writer.WriteAsync("evil");
        }
        await service.RestoreAsync(evilZip, serverDir);
        Assert(!File.Exists(Path.Combine(temp.Path, "evil.txt")), "zip slip blocked");

        // Ротация.
        string retentionDir = Path.Combine(temp.Path, "retention");
        Directory.CreateDirectory(retentionDir);
        await service.CreateBackupAsync(serverDir, retentionDir, "b", retentionCount: 2);
        await Task.Delay(1100);
        await service.CreateBackupAsync(serverDir, retentionDir, "b", retentionCount: 2);
        await Task.Delay(1100);
        await service.CreateBackupAsync(serverDir, retentionDir, "b", retentionCount: 2);
        Assert(service.ListBackups(retentionDir).Count == 2, "retention keeps 2");
        Assert(service.ListBackups(backupDir).Count == 2, "list includes old.zip + created (2 files)");
    }

    private static async Task TestMinecraftPing()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task serverTask = Task.Run(async () =>
        {
            try
            {
                using TcpClient client = await listener.AcceptTcpClientAsync();
                await using NetworkStream stream = client.GetStream();
                byte[] request = new byte[512];
                _ = await stream.ReadAsync(request);
                await Task.Delay(40);

                const string json = "{\"version\":{\"name\":\"1.20.1\",\"protocol\":763},\"players\":{\"max\":20,\"online\":3,\"sample\":[{\"name\":\"Steve\",\"id\":\"1\"}]},\"description\":{\"text\":\"Hello \",\"extra\":[{\"text\":\"world\"}]}}";
                using var payload = new MemoryStream();
                WriteVarInt(payload, 0);
                WriteString(payload, json);
                using var packet = new MemoryStream();
                WriteVarInt(packet, (int)payload.Length);
                payload.Position = 0;
                payload.CopyTo(packet);
                await stream.WriteAsync(packet.ToArray());
                await stream.FlushAsync();
                await Task.Delay(100);
            }
            catch
            {
                // Клиент мог закрыть соединение.
            }
        });

        try
        {
            var ping = new MinecraftPingService();
            ServerPingResult? result = await ping.PingAsync("127.0.0.1", port);
            Assert(result != null, "ping result");
            Assert(result!.OnlinePlayers == 3 && result.MaxPlayers == 20, "players");
            Assert(result.VersionName == "1.20.1", "version");
            Assert(result.Motd == "Hello world", "motd: " + result.Motd);
            Assert(result.SamplePlayers.SequenceEqual(new[] { "Steve" }), "sample");
        }
        finally
        {
            listener.Stop();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }

        // Закрытый порт: null без исключения.
        var unused = new TcpListener(IPAddress.Loopback, 0);
        unused.Start();
        int closedPort = ((IPEndPoint)unused.LocalEndpoint).Port;
        unused.Stop();
        ServerPingResult? none = await new MinecraftPingService().PingAsync("127.0.0.1", closedPort);
        Assert(none == null, "closed port returns null");
    }

    private static Task TestPlayerService()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out _);
        env.Settings.Settings.Server.ServerDirectory = serverDir;
        string uuid = "11111111-2222-3333-4444-555555555555";
        string playerDataDir = Path.Combine(serverDir, "world", "playerdata");
        string teamsDir = Path.Combine(serverDir, "world", "ftbteams", "player");
        Directory.CreateDirectory(playerDataDir);
        Directory.CreateDirectory(teamsDir);

        // Создаём playerdata с инвентарём и NBT-тегом предмета.
        var root = new NbtCompound();
        root.Set("XpLevel", new NbtInt(7));
        root.Set("Health", new NbtFloat(18.5f));
        root.Set("foodLevel", new NbtInt(16));
        root.Set("playerGameType", new NbtInt(0));
        var diamond = new NbtCompound();
        diamond.Set("Slot", new NbtByte(0));
        diamond.Set("id", new NbtString("minecraft:diamond"));
        diamond.Set("Count", new NbtByte(5));
        var tag = new NbtCompound();
        tag.Set("display", new NbtCompound());
        ((NbtCompound)tag.Get("display")!).Set("Name", new NbtString("{\"text\":\"Алмаз\"}"));
        diamond.Set("tag", tag);
        root.Set("Inventory", new NbtList(NbtTagType.Compound, new NbtTag[] { diamond }));
        string datPath = Path.Combine(playerDataDir, uuid + ".dat");
        NbtFile.Save(datPath, root);
        File.WriteAllText(Path.Combine(teamsDir, uuid + ".snbt"), "{ player_name: \"Тестер\" }");

        var service = new PlayerService(env.Settings, new ServerManager(env.Settings, env.Paths, env.Log, new BackupService(), new LaunchPlanBuilder()));
        IReadOnlyList<PlayerRecord> players = service.GetPlayers();
        Assert(players.Count == 1, "players count");
        PlayerRecord player = players[0];
        Assert(player.Name == "Тестер" && player.InventoryCount == 1 && player.XpLevel == 7 && !player.IsOnline, "player record: " + player.Name + " / " + player.InventoryCount);

        PlayerInventoryData inv = service.LoadInventory(uuid);
        Assert(inv.Items.Count == 1 && inv.Items[0].Id == "minecraft:diamond" && inv.Items[0].Count == 5 && inv.Items[0].Tag != null, "inventory load");

        // Меняем количество алмазов, добавляем предмет и сохраняем.
        var updated = new List<InventoryItem>
        {
            new() { Slot = 0, Id = "minecraft:diamond", Count = 12 },
            new() { Slot = 5, Id = "minecraft:bread", Count = 3 }
        };
        service.SaveInventory(uuid, updated, xpLevel: 15, health: 20f, foodLevel: 20);
        PlayerInventoryData inv2 = service.LoadInventory(uuid);
        Assert(inv2.Items.Count == 2, "inventory save count");
        InventoryItem dia = inv2.Items.First(i => i.Id == "minecraft:diamond");
        Assert(dia.Count == 12 && dia.Tag != null, "existing item tag preserved and count changed");
        Assert(inv2.Items.Any(i => i.Id == "minecraft:bread" && i.Count == 3), "new item added");
        Assert(inv2.XpLevel == 15 && Math.Abs(inv2.Health - 20f) < 0.01f, "stats updated");
        Assert(Directory.GetFiles(Path.Combine(serverDir, "playerdata-backups", uuid), "*.dat").Length == 1, "playerdata backup created");

        bool rejected = false;
        try { service.SaveInventory(uuid, new List<InventoryItem> { new() { Slot = 0, Id = "bad id", Count = 1 } }, 0, 20, 20); }
        catch (InvalidOperationException) { rejected = true; }
        Assert(rejected, "invalid item id must be rejected");

        // Полное удаление игрока с сервера.
        string advDir = Path.Combine(serverDir, "world", "advancements");
        string statsDir = Path.Combine(serverDir, "world", "stats");
        Directory.CreateDirectory(advDir);
        Directory.CreateDirectory(statsDir);
        File.WriteAllText(Path.Combine(advDir, uuid + ".json"), "{}");
        File.WriteAllText(Path.Combine(statsDir, uuid + ".json"), "{}");
        string opsJson = "[{\"uuid\":\"" + uuid + "\",\"name\":\"Тестер\",\"level\":4}]";
        File.WriteAllText(Path.Combine(serverDir, "ops.json"), opsJson);
        File.WriteAllText(Path.Combine(serverDir, "whitelist.json"), opsJson);
        File.WriteAllText(Path.Combine(serverDir, "usercache.json"), "[{\"name\":\"Тестер\",\"uuid\":\"" + uuid + "\"}]");
        File.WriteAllText(Path.Combine(serverDir, "banned-players.json"), "[{\"uuid\":\"" + uuid + "\",\"name\":\"Тестер\",\"reason\":\"x\",\"expires\":\"forever\"}]");
        IReadOnlyList<string> deleted = service.DeletePlayer(uuid, "Тестер");
        Assert(deleted.Count >= 6, "deleted files/entries count: " + deleted.Count);
        Assert(!File.Exists(datPath) && !File.Exists(Path.Combine(advDir, uuid + ".json")) && !File.Exists(Path.Combine(statsDir, uuid + ".json")), "player files removed");
        Assert(!File.Exists(Path.Combine(teamsDir, uuid + ".snbt")), "ftbteams player file removed");
        Assert(!File.ReadAllText(Path.Combine(serverDir, "ops.json")).Contains("Тестер"), "ops entry removed");
        Assert(!File.ReadAllText(Path.Combine(serverDir, "whitelist.json")).Contains(uuid), "whitelist entry removed");
        Assert(!File.ReadAllText(Path.Combine(serverDir, "usercache.json")).Contains("Тестер"), "usercache entry removed");
        Assert(!File.ReadAllText(Path.Combine(serverDir, "banned-players.json")).Contains("Тестер"), "ban entry removed");
        Assert(service.GetPlayers().All(p => p.Uuid != uuid), "deleted player no longer listed");
        return Task.CompletedTask;
    }

    private static Task TestItemIconService()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out _);
        env.Settings.Settings.Server.ServerDirectory = serverDir;
        string modsDir = Path.Combine(serverDir, "mods");
        Directory.CreateDirectory(modsDir);
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAFgwJ/lK3Q6wAAAABJRU5ErkJggg==");

        string jarPath = Path.Combine(modsDir, "testmod.jar");
        using (ZipArchive zip = ZipFile.Open(jarPath, ZipArchiveMode.Create))
        {
            void Add(string name, byte[] bytes)
            {
                ZipArchiveEntry e = zip.CreateEntry(name);
                using Stream s = e.Open();
                s.Write(bytes, 0, bytes.Length);
            }
            void AddText(string name, string text) => Add(name, Encoding.UTF8.GetBytes(text));

            Add("assets/testmod/textures/item/ruby.png", png);
            AddText("assets/testmod/models/item/ruby.json", "{\"parent\":\"minecraft:item/generated\",\"textures\":{\"layer0\":\"testmod:item/ruby\"}}");
            Add("assets/testmod/textures/block/ore.png", png);
            AddText("assets/testmod/models/item/ore_block.json", "{\"parent\":\"testmod:block/ore_block\"}");
            AddText("assets/testmod/models/block/ore_block.json", "{\"textures\":{\"all\":\"testmod:block/ore\"}}");
            Add("assets/testmod/textures/item/tools/wrench.png", png);
            AddText("assets/testmod/models/item/drum.json", "{\"parent\":\"testmod:block/machine/drum\"}");
            AddText("assets/testmod/models/block/machine/drum.json", "{\"loader\":\"testmod:machine\",\"variants\":{\"\":{\"model\":\"testmod:block/machine/template/drum\"}}}");
            AddText("assets/testmod/models/block/machine/template/drum.json", "{\"parent\":\"minecraft:block/cube\",\"textures\":{\"bot_side\":\"testmod:block/drum_side\"}}");
            Add("assets/testmod/textures/block/drum_side.png", png);
            AddText("assets/testmod/models/item/javelin.json", "{\"loader\":\"forge:separate_transforms\",\"textures\":{\"particle\":\"testmod:item/javelin\"},\"perspectives\":{\"gui\":{\"parent\":\"testmod:item/javelin_gui\"}}}");
            AddText("assets/testmod/models/item/javelin_gui.json", "{\"parent\":\"item/generated\",\"textures\":{\"layer0\":\"testmod:item/javelin\"}}");
            Add("assets/testmod/textures/item/javelin.png", png);
            Add("assets/testmod/textures/item/material_sets/dull/gem.png", png);
        }

        // KubeJS-ресурсы (распакованные, вне jar) — например кастомные предметы паков.
        string kubejsItemDir = Path.Combine(serverDir, "kubejs", "assets", "testmod", "textures", "item");
        Directory.CreateDirectory(kubejsItemDir);
        File.WriteAllBytes(Path.Combine(kubejsItemDir, "water_pill.png"), png);

        var icons = new ItemIconService(env.Settings);
        icons.EnsureIndexAsync(includeClientAssets: false).GetAwaiter().GetResult();
        Assert(icons.GetIcon("testmod:ruby") != null, "icon from item model");
        Assert(icons.GetIcon("testmod:ore_block") != null, "icon from parent block model");
        Assert(icons.GetIcon("testmod:wrought_iron_wrench") != null, "icon from dynamic GTCEu-like tool suffix");
        Assert(icons.GetIcon("testmod:drum") != null, "icon via variants/custom loader model");
        Assert(icons.GetIcon("testmod:javelin") != null, "icon via forge separate_transforms perspectives.gui");
        Assert(icons.GetIcon("testmod:coke_gem") != null, "icon from material form suffix (coke_gem → gem)");
        Assert(icons.GetIcon("testmod:water_pill") != null, "icon from kubejs/assets loose files");
        Assert(icons.GetIcon("testmod:missing_item") == null, "unknown item returns null");
        return Task.CompletedTask;
    }

    private static Task TestServerCommandHelper()
    {
        string rewritten = ServerCommandHelper.RewriteForServer("say Привет, мир!");
        Assert(rewritten.StartsWith("tellraw @a "), "say must be rewritten to tellraw: " + rewritten);
        Assert(rewritten.Contains("\"[Server] \"") && rewritten.Contains("\"gold\"") && rewritten.Contains("\"yellow\""), "server prefix and colors: " + rewritten);
        Assert(rewritten.Contains("Привет, мир!"), "cyrillic message kept");
        string customColors = ServerCommandHelper.RewriteForServer("say Тест", "aqua", "green");
        Assert(customColors.Contains("\"aqua\"") && customColors.Contains("\"green\""), "custom colors applied: " + customColors);
        string badColors = ServerCommandHelper.RewriteForServer("say Тест", "notacolor", "alsobad");
        Assert(badColors.Contains("\"gold\"") && badColors.Contains("\"yellow\""), "invalid colors fall back to gold/yellow");
        Assert(ServerCommandHelper.RewriteForServer("list").Equals("list", StringComparison.Ordinal), "other commands untouched");
        string privateMsg = ServerCommandHelper.BuildPrivateTellraw("Steve", "Привет");
        Assert(privateMsg.StartsWith("tellraw Steve ") && privateMsg.Contains("\"green\"") && privateMsg.Contains("Привет"), "private tellraw: " + privateMsg);

        using var temp = new TempDir();
        string serverDir = Path.Combine(temp.Path, "kubejs-server");
        Directory.CreateDirectory(Path.Combine(serverDir, "kubejs", "server_scripts"));
        Assert(AdminCommandScript.EnsureInstalled(serverDir), "script must be installed for KubeJS server");
        string scriptPath = Path.Combine(serverDir, "kubejs", "server_scripts", "crafthost_admin.js");
        Assert(File.Exists(scriptPath), "admin script file exists");
        string script = File.ReadAllText(scriptPath);
        Assert(script.Contains("admin") && script.Contains("send") && script.Contains(ServerCommandHelper.AdminMessageMarker), "script registers /admin send and logs marker");
        Assert(script.Contains("JsonIO.readString") && !script.Contains("Java.loadClass") && !script.Contains("java.nio.file"), "script reads blocked list via allowed JsonIO (KubeJS class filter)");
        Assert(!AdminCommandScript.EnsureInstalled(serverDir), "second install is a no-op");
        string plainDir = Path.Combine(temp.Path, "no-kubejs");
        Directory.CreateDirectory(plainDir);
        Assert(!AdminCommandScript.EnsureInstalled(plainDir), "no script for servers without KubeJS");

        // Запрет /admin send через файл crafthost/admin-send-blocked.txt
        string kjsServer = Path.Combine(temp.Path, "kubejs-server");
        AdminCommandScript.SetBlocked(kjsServer, "Spammer", true);
        Assert(AdminCommandScript.IsBlocked(kjsServer, "spammer") && AdminCommandScript.GetBlocked(kjsServer).Contains("Spammer"), "admin send blocked list stores player");
        Assert(script.Contains("admin-send-blocked.txt"), "KubeJS script checks blocked list");
        AdminCommandScript.SetBlocked(kjsServer, "Spammer", false);
        Assert(!AdminCommandScript.IsBlocked(kjsServer, "Spammer"), "admin send unblock works");
        return Task.CompletedTask;
    }

    private static Task TestBlueMapService()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out _);
        env.Settings.Settings.Server.ServerDirectory = serverDir;
        var service = new BlueMapService(env.Settings, new NetworkAddressResolver(), new JavaLocator());

        BlueMapStatus none = service.Detect();
        Assert(!none.Installed && none.Port == 8100 && none.LocalUrl == "http://127.0.0.1:8100/", "BlueMap not installed by default");
        Assert(!service.ApplyPreset(BlueMapPreset.Economy).Success, "preset without config must fail gracefully");

        string mods = Path.Combine(serverDir, "mods");
        string configDir = Path.Combine(serverDir, "config", "bluemap");
        string mapsDir = Path.Combine(configDir, "maps");
        Directory.CreateDirectory(mods);
        Directory.CreateDirectory(mapsDir);
        File.WriteAllBytes(Path.Combine(mods, "BlueMap-3.21-forge-1.20.jar"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(configDir, "webserver.conf"), "# web\nenabled: true\nport: 8111\n");
        File.WriteAllText(Path.Combine(configDir, "core.conf"),
            "# core\naccept-download: false\ndata: \"bluemap\"\nrender-thread-count: -2\nscan-for-mod-resources: true\nmetrics: true\n");
        File.WriteAllText(Path.Combine(mapsDir, "overworld.conf"), "world: \"world\"\nrender-edges: true\nsave-hires-layer: true\n");

        BlueMapStatus detected = service.Detect();
        Assert(detected.Installed && detected.Version == "3.21" && detected.Port == 8111 && detected.LocalUrl == "http://127.0.0.1:8111/", "BlueMap detect: " + detected);
        Assert(detected.ConfigExists && !detected.AcceptDownload && detected.RenderThreads == -2 && detected.MapCount == 1, "BlueMap config parse: " + detected);

        BlueMapOperationResult eco = service.ApplyPreset(BlueMapPreset.Economy);
        Assert(eco.Success, "economy preset applied: " + eco.Message);
        string core = File.ReadAllText(Path.Combine(configDir, "core.conf"));
        string map = File.ReadAllText(Path.Combine(mapsDir, "overworld.conf"));
        Assert(core.Contains("accept-download: true") && core.Contains("render-thread-count: 1") && core.Contains("metrics: false"), "economy core.conf: " + core);
        Assert(map.Contains("render-edges: false") && map.Contains("save-hires-layer: false"), "economy map.conf: " + map);
        Assert(core.Contains("# core") && map.Contains("world: \"world\""), "comments and other keys preserved");

        Assert(service.ApplyPreset(BlueMapPreset.Balanced).Success, "balanced preset");
        core = File.ReadAllText(Path.Combine(configDir, "core.conf"));
        map = File.ReadAllText(Path.Combine(mapsDir, "overworld.conf"));
        Assert(core.Contains("render-thread-count: 2") && map.Contains("render-edges: false") && map.Contains("save-hires-layer: true"), "balanced values: " + core + " | " + map);

        Assert(service.ApplyPreset(BlueMapPreset.Maximum).Success, "maximum preset");
        core = File.ReadAllText(Path.Combine(configDir, "core.conf"));
        map = File.ReadAllText(Path.Combine(mapsDir, "overworld.conf"));
        Assert(core.Contains("render-thread-count: " + Math.Max(2, Environment.ProcessorCount / 2)) && map.Contains("render-edges: true") && map.Contains("save-hires-layer: true"), "maximum values: " + core + " | " + map);
        Assert(service.Detect().AcceptDownload, "accept-download enabled after preset");
        return Task.CompletedTask;
    }

    private static Task TestItemCatalogService()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out _);
        env.Settings.Settings.Server.ServerDirectory = serverDir;
        string modsDir = Path.Combine(serverDir, "mods");
        Directory.CreateDirectory(modsDir);
        string jarPath = Path.Combine(modsDir, "catalogmod.jar");
        using (ZipArchive zip = ZipFile.Open(jarPath, ZipArchiveMode.Create))
        {
            void AddText(string name, string text)
            {
                ZipArchiveEntry e = zip.CreateEntry(name);
                using Stream s = e.Open();
                byte[] b = Encoding.UTF8.GetBytes(text);
                s.Write(b, 0, b.Length);
            }
            AddText("assets/testmod/models/item/ruby.json", "{}");
            AddText("assets/testmod/models/item/metal/shield.json", "{}");
            AddText("assets/testmod/models/item/unknown_thing.json", "{}");
            AddText("assets/testmod/models/item/ore_block.json", "{}");
            AddText("assets/testmod/models/item/electric_jetpack.json", "{}");
            AddText("assets/testmod/models/item/electric_jetpack/0.json", "{}");
            AddText("assets/testmod/lang/ru_ru.json", "{\"item.testmod.ruby\":\"Рубин\",\"item.testmod.ruby.tooltip\":\"Блестящий камень для крафта\",\"item.testmod.metal.shield\":\"Щит\",\"item.testmod.coke_gem\":\"Кокс\",\"block.testmod.ore_block\":\"Рудный блок\",\"item.testmod.bucket\":\"Ведро (%s)\",\"item.testmod.en.description_0\":\"Ломает кости при ударе\"}");
            AddText("assets/testmod/lang/en_us.json", "{\"item.testmod.only_en\":\"Only English\"}");
            AddText("assets/tfc/models/item/metal/pickaxe/bronze.json", "{}");
            AddText("assets/tfc/lang/ru_ru.json", "{\"item.tfc.metal.pickaxe.bronze\":\"Бронзовая кирка\",\"metal.tfc.bronze\":\"Бронза\",\"tfc.creative_tab.metals\":\"TFC Металлические предметы и блоки\"}");
            AddText("assets/gtceu/models/item/wrought_iron_wrench.json", "{}");
            AddText("assets/gtceu/lang/ru_ru.json", "{\"material.gtceu.wrought_iron\":\"Кованое железо\",\"item.gtceu.tool.wrench\":\"Ключ (%s)\"}");
        }
        // KubeJS-переопределение перевода имеет приоритет над jar.
        string kubeLang = Path.Combine(serverDir, "kubejs", "assets", "testmod", "lang");
        Directory.CreateDirectory(kubeLang);
        File.WriteAllText(Path.Combine(kubeLang, "ru_ru.json"), "{\"item.testmod.ruby\":\"Рубин пака\"}", new UTF8Encoding(false));

        var catalog = new ItemCatalogService(env.Settings);
        IReadOnlyList<ItemCatalogEntry> all = catalog.Search("", 200);
        Assert(all.Count >= 6, "catalog count: " + all.Count);
        ItemCatalogEntry ruby = catalog.Search("рубин").FirstOrDefault(e => e.Id == "testmod:ruby") ?? throw new Exception("testmod:ruby not found by russian name");
        Assert(ruby.Name == "Рубин пака", "kubejs lang override priority: " + ruby.Name);
        Assert(catalog.Search("testmod:ruby").Any(e => e.Id == "testmod:ruby"), "search by id");
        Assert(catalog.Search("щит").Any(e => e.Id == "testmod:metal/shield" && e.Name == "Щит"), "slash item with dotted lang key");
        Assert(catalog.Search("кокс").Any(e => e.Id == "testmod:coke_gem" && e.Name == "Кокс"), "dynamic item from lang key without model");
        Assert(catalog.Search("рудный").Any(e => e.Id == "testmod:ore_block" && e.Name == "Рудный блок"), "block item name from block lang key");
        Assert(!catalog.Search("ломает", 20).Any(), "description lang keys must not become items");
        Assert(!catalog.Search("ведро", 20).Any(e => e.Id == "testmod:bucket"), "template lang values with %s must be skipped");
        Assert(catalog.Search("electric_jetpack", 200).Any(e => e.Id == "testmod:electric_jetpack") && !catalog.Search("electric_jetpack", 200).Any(e => e.Id == "testmod:electric_jetpack/0"), "nested model states must not become items");
        Assert(catalog.Search("only english").Any(e => e.Id == "testmod:only_en" && e.Name == "Only English"), "en_us fallback");
        Assert(catalog.Search("unknown_thing").Any(e => e.Id == "testmod:unknown_thing" && e.Name == "Unknown thing"), "pretty fallback name");
        Assert(catalog.Search("кованое").Any(e => e.Id == "gtceu:wrought_iron_wrench" && e.Name == "Ключ (Кованое железо)"), "GTCEu dynamic tool name synthesized from material + tool lang keys");
        Assert(catalog.GetDescription("testmod:ruby") == "Блестящий камень для крафта", "item tooltip description from lang: " + catalog.GetDescription("testmod:ruby"));
        Assert(catalog.GetName("tfc:metal/pickaxe/bronze") == "Бронзовая кирка", "TFC slash-id item name from dotted lang key: " + catalog.GetName("tfc:metal/pickaxe/bronze"));
        string tfcDesc = catalog.GetDescription("tfc:metal/pickaxe/bronze");
        Assert(tfcDesc.Contains("Бронза") && tfcDesc.Contains("Кирка") && tfcDesc.Contains("TerraFirmaCraft"), "TFC tool description: " + tfcDesc);
        return Task.CompletedTask;
    }

    private static async Task TestBanService()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out _);
        env.Settings.Settings.Server.ServerDirectory = serverDir;
        using var manager = new ServerManager(env.Settings, env.Paths, env.Log, new BackupService(), new LaunchPlanBuilder());
        using var bans = new BanService(env.Settings, manager);

        Assert(BanService.TryParseDuration("7d", out TimeSpan? d7) && d7 == TimeSpan.FromDays(7), "parse 7d");
        Assert(BanService.TryParseDuration("2h", out TimeSpan? d2h) && d2h == TimeSpan.FromHours(2), "parse 2h");
        Assert(BanService.TryParseDuration("30m", out TimeSpan? d30) && d30 == TimeSpan.FromMinutes(30), "parse 30m");
        Assert(BanService.TryParseDuration("1w", out TimeSpan? d1w) && d1w == TimeSpan.FromDays(7), "parse 1w");
        Assert(BanService.TryParseDuration("навсегда", out TimeSpan? forever) && forever == null, "parse forever");
        Assert(!BanService.TryParseDuration("abc", out _), "invalid duration rejected");

        BanResult timed = await bans.BanAsync("Steve", "гриферство", TimeSpan.FromDays(7));
        Assert(timed.Success, "timed ban: " + timed.Message);
        string bannedFile = Path.Combine(serverDir, "banned-players.json");
        string json = File.ReadAllText(bannedFile);
        Assert(json.Contains("Steve") && json.Contains("гриферство") && !json.Contains("\"forever\""), "banned-players.json timed entry: " + json);
        Assert(File.Exists(Path.Combine(serverDir, "crafthost", "timed-bans.json")), "timed-bans.json created");

        BanResult perm = await bans.BanAsync("Alex", "читы", null);
        Assert(perm.Success, "permanent ban: " + perm.Message);
        IReadOnlyList<BanRecord> list = bans.GetBans();
        Assert(list.Count == 2, "bans count: " + list.Count);
        BanRecord steve = list.First(b => b.Name == "Steve");
        Assert(!steve.IsPermanent && steve.Reason == "гриферство" && steve.ExpiresAt > DateTimeOffset.Now.AddDays(6), "timed ban record: " + steve);
        Assert(list.First(b => b.Name == "Alex").IsPermanent, "permanent ban record");

        // PlayerService показывает забаненного игрока, даже если у него нет playerdata.
        var playerService = new PlayerService(env.Settings, manager);
        PlayerRecord? stevePlayer = playerService.GetPlayers().FirstOrDefault(p => p.Name == "Steve");
        Assert(stevePlayer != null && stevePlayer.IsBanned && stevePlayer.BanReason == "гриферство" && stevePlayer.BanExpiresText.StartsWith("до "), "PlayerService banned record: " + stevePlayer?.BanInfoText);

        BanResult pardon = await bans.PardonAsync("Steve");
        Assert(pardon.Success && bans.GetBans().All(b => b.Name != "Steve"), "pardon removes Steve");
        Assert(!File.ReadAllText(bannedFile).Contains("Steve"), "banned-players.json without Steve");

        // Временный бан с крошечным сроком снимается автоматически.
        Assert((await bans.BanAsync("Bob", "тест срока", TimeSpan.FromMilliseconds(80))).Success, "short ban");
        await Task.Delay(150);
        await bans.ProcessExpiredAsync();
        Assert(bans.GetBans().All(b => b.Name != "Bob"), "expired ban auto-pardoned");
        Assert(!File.ReadAllText(bannedFile).Contains("Bob"), "expired ban removed from file");
    }

    private static async Task TestSchedulerService()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out _);
        env.Settings.Settings.Server.ServerDirectory = serverDir;
        using var manager = new ServerManager(env.Settings, env.Paths, env.Log, new BackupService(), new LaunchPlanBuilder());
        var telegramSent = new List<string>();
        using var scheduler = new SchedulerService(env.Settings, manager, env.Paths)
        {
            TelegramBroadcast = text => { telegramSent.Add(text); return Task.FromResult(2); }
        };

        ScheduledTask future = scheduler.Add("Будущее напоминание", DateTimeOffset.Now.AddHours(1), true, true);
        ScheduledTask due = scheduler.Add("Наступившее напоминание", DateTimeOffset.Now.AddMinutes(-1), true, true);
        Assert(scheduler.GetTasks().Count == 2, "two tasks stored");
        Assert(File.Exists(scheduler.StoragePath), "scheduler storage file exists");

        IReadOnlyList<ScheduledTaskResult> results = await scheduler.CheckNowAsync();
        Assert(results.Count == 1 && results[0].Task.Id == due.Id, "only due task sent");
        Assert(telegramSent.Count == 1 && telegramSent[0] == "Наступившее напоминание", "telegram broadcast called");
        Assert(results[0].TelegramSent && results[0].TelegramDelivered == 2 && !results[0].MinecraftSent, "delivery flags: " + results[0]);
        Assert(scheduler.GetTasks().Count == 1 && scheduler.GetTasks()[0].Id == future.Id, "sent task removed, future remains");

        // Перезагрузка сервиса подхватывает сохранённые задачи.
        using (var reloaded = new SchedulerService(env.Settings, manager, env.Paths))
        {
            Assert(reloaded.GetTasks().Count == 1 && reloaded.GetTasks()[0].Message == "Будущее напоминание", "tasks persisted to disk");
            Assert(reloaded.Remove(future.Id) && reloaded.GetTasks().Count == 0, "remove task");
        }
        try { scheduler.Add("", DateTimeOffset.Now.AddMinutes(5), true, true); throw new Exception("empty message must fail"); }
        catch (InvalidOperationException) { }
        try { scheduler.Add("x", DateTimeOffset.Now.AddMinutes(5), false, false); throw new Exception("no targets must fail"); }
        catch (InvalidOperationException) { }
    }

    private static Task TestTelegramUserStore()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out _, out _);
        var store = new TelegramUserStore(env.Settings, env.Paths);
        (TelegramUser u, bool isNew) = store.EnsureProfile(555, "Иван", "Петров", "ivan_test");
        Assert(isNew && u.Status == TelegramUserStatus.Pending && u.DisplayName == "Иван Петров" && u.UsernameText == "@ivan_test", "new user pending: " + u.StatusText);
        Assert(!store.IsAdmin(555), "pending user is not admin");
        store.Approve(555);
        Assert(store.GetStatus(555) == TelegramUserStatus.Approved && env.Settings.Settings.Telegram.NotificationChatIds.Contains(555), "approve adds recipient");
        store.Promote(555);
        Assert(store.IsAdmin(555) && env.Settings.Settings.Telegram.AdminIds.Contains(555), "promote adds admin");
        store.Demote(555);
        Assert(!store.IsAdmin(555) && store.GetStatus(555) == TelegramUserStatus.Approved && env.Settings.Settings.Telegram.NotificationChatIds.Contains(555), "demote returns recipient");
        store.Block(555);
        Assert(store.IsBlocked(555) && !env.Settings.Settings.Telegram.AdminIds.Contains(555) && !env.Settings.Settings.Telegram.NotificationChatIds.Contains(555), "block removes from lists");
        store.Unblock(555);
        Assert(store.GetStatus(555) == TelegramUserStatus.Pending && !env.Settings.Settings.Telegram.NotificationChatIds.Contains(555) && !env.Settings.Settings.Telegram.AdminIds.Contains(555), "unblock -> pending, not auto-approved");
        store.Approve(555);
        store.Remove(555);
        Assert(store.GetStatus(555) == null && !store.IsBlocked(555) && !env.Settings.Settings.Telegram.NotificationChatIds.Contains(555), "remove deletes user without blocking");
        (TelegramUser pendingUser, _) = store.EnsureProfile(556, "Пётр", "", "petr_test");
        Assert(pendingUser.Status == TelegramUserStatus.Pending, "new pending user 2");
        store.Reject(556);
        Assert(store.GetStatus(556) == null && !store.IsBlocked(556), "reject removes pending request without blocking");
        (TelegramUser again, bool againNew) = store.EnsureProfile(556, "Пётр", "", "petr_test");
        Assert(againNew && again.Status == TelegramUserStatus.Pending, "rejected user can request again");
        TelegramUser manual = store.AddManual(777, "Без", "Бота", "");
        Assert(manual.Status == TelegramUserStatus.Approved && !manual.HasContacted && env.Settings.Settings.Telegram.NotificationChatIds.Contains(777), "manual add without contact");
        var hidden = new TelegramUser { Id = 888, FirstName = "\u200b\u200c\u200d\u2060", Username = "hidden_name" };
        Assert(hidden.DisplayName == "@hidden_name", "invisible first name falls back to @username: " + hidden.DisplayName);
        TelegramUser manualContacted = store.AddManual(778, "Иван", "", "ivan", hasContacted: true);
        Assert(manualContacted.HasContacted, "manual add with hasContacted keeps contact flag");
        return Task.CompletedTask;
    }

    private static Task TestCustomCommandService()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out _);
        env.Settings.Settings.Server.ServerDirectory = serverDir;
        Directory.CreateDirectory(Path.Combine(serverDir, "kubejs", "server_scripts"));
        using var manager = new ServerManager(env.Settings, env.Paths, env.Log, new BackupService(), new LaunchPlanBuilder());
        using var svc = new CustomCommandService(env.Settings, manager, env.Paths);
        CustomCommandDef stop = svc.Save(new CustomCommandDef { Name = "server", Args = new List<string> { "stop" }, Description = "Выключить сервер", Action = "APP:STOP", Enabled = true });
        string scriptPath = Path.Combine(serverDir, "kubejs", "server_scripts", "crafthost_custom_commands.js");
        Assert(File.Exists(scriptPath), "custom commands script generated");
        string script = File.ReadAllText(scriptPath);
        Assert(script.Contains("Commands.literal('server')") && script.Contains("Commands.literal('stop')") && script.Contains("hasPermission(2)") && script.Contains(CustomCommandService.Marker), "stop preset registered for ops: " + script);
        CustomCommandDef say = svc.Save(new CustomCommandDef { Name = "hello", Args = new List<string>(), Description = "Приветствие", Action = "say Привет", Enabled = true });
        CustomCommandDef scriptCmd = svc.Save(new CustomCommandDef { Name = "customjs", Action = "SCRIPT:// my script\nconsole.info('hi')", Enabled = true });
        script = File.ReadAllText(scriptPath);
        Assert(script.Contains("Commands.literal('hello')") && !script.Contains("Commands.literal('customjs')"), "console command registered, script command not duplicated");
        Assert(File.Exists(Path.Combine(serverDir, "kubejs", "server_scripts", $"crafthost_custom_{scriptCmd.Id:N}.js")), "uploaded script saved as separate KubeJS file");
        svc.SetEnabled(say.Id, false);
        script = File.ReadAllText(scriptPath);
        Assert(!script.Contains("Commands.literal('hello')"), "disabled command excluded from script");
        Assert(svc.Delete(stop.Id) && svc.GetCommands().Count == 2, "delete command");
        try { svc.Save(new CustomCommandDef { Name = "bad name", Action = "say x" }); throw new Exception("name with space must fail"); }
        catch (InvalidOperationException) { }
        Assert(CustomCommandService.NormalizeAction("shutdown") == "APP:STOP", "alias shutdown -> APP:STOP");
        Assert(CustomCommandService.NormalizeAction("shutdown_delay") == "APP:SHUTDOWN:60", "alias shutdown_delay -> APP:SHUTDOWN:60");
        Assert(CustomCommandService.NormalizeAction("restart 30") == "APP:RESTART:30", "alias restart 30 -> APP:RESTART:30");
        Assert(CustomCommandService.NormalizeAction("shutdown 15") == "APP:SHUTDOWN:15", "alias shutdown 15 -> APP:SHUTDOWN:15");
        Assert(CustomCommandService.NormalizeAction("APP:rESTART") == "APP:RESTART:60", "APP:rESTART -> APP:RESTART:60");
        Assert(CustomCommandService.NormalizeAction("APP:restart:25") == "APP:RESTART:25", "APP:restart:25 -> APP:RESTART:25");
        Assert(CustomCommandService.NormalizeAction("APP:shutdown:10") == "APP:SHUTDOWN:10", "APP:shutdown:10 -> APP:SHUTDOWN:10");
        Assert(CustomCommandService.NormalizeAction("APP:stop") == "APP:STOP", "APP:stop -> APP:STOP");
        Assert(CustomCommandService.NormalizeAction("restartServer 45") == "APP:RESTART:45", "restartServer 45 -> APP:RESTART:45");
        Assert(CustomCommandService.NormalizeAction("shutdownServer 20") == "APP:SHUTDOWN:20", "shutdownServer 20 -> APP:SHUTDOWN:20");
        Assert(CustomCommandService.NormalizeAction("stopServer") == "APP:STOP", "stopServer -> APP:STOP");
        Assert(CommandsViewModel.FriendlyActionInput("APP:RESTART:30") == "restartServer 30", "friendly input restartServer 30");
        Assert(CommandsViewModel.FriendlyActionInput("APP:STOP") == "stopServer", "friendly input stopServer");
        CustomCommandDef delayed = svc.Save(new CustomCommandDef { Name = "offlater", Args = new List<string> { "15" }, Description = "Выключить с задержкой", Action = "shutdown_delay", Enabled = true });
        Assert(delayed.Action == "APP:SHUTDOWN:60", "normalized action saved: " + delayed.Action);
        CustomActionPreset preset = svc.AddCustomAction("CMD:give Игрок minecraft:diamond 1", "");
        Assert(preset.Description == "своё действие" && svc.GetCustomActions().Count == 1, "custom action added to dictionary");
        svc.AddCustomAction("cmd:give Игрок minecraft:diamond 1", "выдать алмаз");
        Assert(svc.GetCustomActions().Count == 1 && svc.GetCustomActions()[0].Description == "выдать алмаз", "custom action deduped and description updated");
        Assert(svc.RemoveCustomAction("CMD:give Игрок minecraft:diamond 1") && svc.GetCustomActions().Count == 0, "custom action removed from dictionary");
        try { svc.AddCustomAction("   ", null); throw new Exception("empty custom action must fail"); }
        catch (InvalidOperationException) { }
        return Task.CompletedTask;
    }

    private static async Task TestServerManagerScript()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out int port);
        string script = Path.Combine(serverDir, "fake-server.cmd");
        File.WriteAllText(script,
            "@echo off\r\n" +
            "echo Done (0.123s)! For help, type \"help\"\r\n" +
            ":loop\r\n" +
            "set \"line=\"\r\n" +
            "set /p \"line=\"\r\n" +
            "if not defined line goto :eof\r\n" +
            "echo CMD:%line%\r\n" +
            "if /i \"%line%\"==\"stop\" goto :eof\r\n" +
            "goto loop\r\n", new UTF8Encoding(false));
        ConfigureScript(env.Settings, serverDir, "fake-server.cmd", port);

        var statuses = new ConcurrentQueue<ServerStatus>();
        var logs = new ConcurrentQueue<LogEntry>();
        var exits = new ConcurrentQueue<ServerExitEventArgs>();
        using var manager = new ServerManager(env.Settings, env.Paths, env.Log, new BackupService(), new LaunchPlanBuilder());
        manager.StatusChanged += a => statuses.Enqueue(a.NewStatus);
        manager.LogReceived += e => logs.Enqueue(e);
        manager.ProcessExited += e => exits.Enqueue(e);

        for (int cycle = 0; cycle < 5; cycle++)
        {
            await manager.StartAsync();
            await WaitUntilAsync(() => manager.Status == ServerStatus.Running, TimeSpan.FromSeconds(10), $"цикл {cycle}: сервер не перешёл в Running");
            Assert(statuses.Contains(ServerStatus.Starting) && statuses.Contains(ServerStatus.Running), "status sequence: " + string.Join(",", statuses));
            Assert(logs.Any(l => l.Message.Contains("Done (0.123s)!")), "Done line captured");

            string marker = $"say hello{cycle}";
            await manager.SendCommandAsync(marker);
            await WaitUntilAsync(() => logs.Any(l => l.Message.Contains("CMD:" + marker)), TimeSpan.FromSeconds(8), $"цикл {cycle}: команда не дошла до stdin скрипта");
            Assert(logs.Any(l => l.Level == LogLevel.Command && l.Message == "> " + marker), "command echoed to log");

            int exitsBefore = exits.Count;
            var stopwatch = Stopwatch.StartNew();
            await manager.StopAsync();
            stopwatch.Stop();
            if (manager.Status != ServerStatus.Stopped || stopwatch.ElapsedMilliseconds > 4000)
            {
                string procInfo = "pid=null";
                if (manager.ProcessId is int pid)
                {
                    try
                    {
                        using Process p = Process.GetProcessById(pid);
                        procInfo = $"pid={pid} exited={p.HasExited} name={p.ProcessName}";
                    }
                    catch (Exception ex) { procInfo = $"pid={pid} error={ex.Message}"; }
                }
                Console.WriteLine($"       [debug-stop] cycle={cycle} elapsed={stopwatch.ElapsedMilliseconds}ms status={manager.Status}; {procInfo}; statuses={string.Join(",", statuses)}; exitsBefore={exitsBefore}; exitsNow={exits.Count}; logs={string.Join(" || ", logs.TakeLast(12).Select(l => l.Message))}");
            }
            Assert(manager.Status == ServerStatus.Stopped, $"цикл {cycle}: status stopped, получено {manager.Status}");
            await WaitUntilAsync(() => exits.Count > exitsBefore, TimeSpan.FromSeconds(5), "нет события ProcessExited");
            ServerExitEventArgs exit = exits.Last();
            Assert(exit.WasRequested && exit.ExitCode == 0, $"цикл {cycle}: graceful exit");
            Assert(manager.GetRecentLogLines(80).Any(l => l.Contains("CMD:stop")), $"цикл {cycle}: stop command reached script");
        }
        Assert(File.Exists(manager.LogFilePath), "log file created");
    }

    private static async Task TestServerManagerCrash()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out int port);
        File.WriteAllText(Path.Combine(serverDir, "crash.cmd"),
            "@echo off\r\n" +
            "echo Fatal error: simulated crash 1>&2\r\n" +
            "exit /b 3\r\n", new UTF8Encoding(false));
        ConfigureScript(env.Settings, serverDir, "crash.cmd", port);
        env.Settings.Settings.Server.AutoRestart = false;

        var exits = new ConcurrentQueue<ServerExitEventArgs>();
        using var manager = new ServerManager(env.Settings, env.Paths, env.Log, new BackupService(), new LaunchPlanBuilder());
        manager.ProcessExited += e => exits.Enqueue(e);

        await manager.StartAsync();
        await WaitUntilAsync(() => manager.Status == ServerStatus.Crashed, TimeSpan.FromSeconds(10), "сервер не перешёл в Crashed");
        await WaitUntilAsync(() => !exits.IsEmpty, TimeSpan.FromSeconds(5), "нет события ProcessExited");
        exits.TryPeek(out ServerExitEventArgs? exit);
        Assert(exit != null && !exit.WasRequested && exit.ExitCode == 3, "crash exit code 3");
        Assert(manager.LastExitCode == 3, "LastExitCode");
        Assert(manager.GetRecentLogLines(50).Any(l => l.Contains("Fatal error")), "stderr captured");
        Assert(manager.Status == ServerStatus.Crashed, "stays crashed without auto-restart");
    }

    private static async Task TestJavaLocator()
    {
        var locator = new JavaLocator();
        IReadOnlyList<JavaInfo> javas = await locator.DiscoverAsync();
        if (javas.Count == 0)
        {
            Console.WriteLine("       (Java не найдена — проверка пропущена)");
            return;
        }
        Assert(javas.All(j => File.Exists(j.Path)), "paths exist");
        Assert(javas.Any(j => j.Major is 17 or 21), "Java 17/21 expected on this machine, found: " + string.Join(", ", javas.Select(j => j.Version)));
        JavaInfo? recommended = JavaLocator.PickRecommended(javas, "1.20.1");
        Assert(recommended != null && recommended.Major == 17, "Java 17 recommended for 1.20.1, got " + recommended?.Version);
        Assert(JavaLocator.RequiredJavaMajor("1.20.6") == 21, "1.20.6 -> 21");
        Assert(JavaLocator.RequiredJavaMajor("1.16.5") == 8, "1.16.5 -> 8");
        Assert(JavaLocator.RequiredJavaMajor("26.4.1") == 21, "26.4.1 -> 21");
        JavaInfo? newest = JavaLocator.PickRecommended(javas, "26.4.1");
        Assert(newest != null && newest.Major == 21, "Java 21 recommended for 26.4.1");
    }

    private static async Task TestTelegramBotEndToEnd()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out int port);

        JavaInfo? java = (await new JavaLocator().DiscoverAsync()).FirstOrDefault(j => j.Major >= 17);
        if (java == null)
        {
            Console.WriteLine("       (Java 17+ не найдена — тест Telegram-бота пропущен)");
            return;
        }
        await CreateFakeMinecraftJarAsync(java.Path, serverDir);

        ServerSettings s = env.Settings.Settings.Server;
        s.ServerDirectory = serverDir;
        s.CoreType = ServerCoreType.Vanilla;
        s.MinecraftVersion = "1.20.1";
        s.JarPath = "fake-server.jar";
        s.JavaPath = java.Path;
        s.MinMemoryMb = 128;
        s.MaxMemoryMb = 256;
        s.JvmArguments = "";
        s.ProgramArguments = "nogui";
        s.Port = port;
        s.StopTimeoutSeconds = 10;
        s.BackupBeforeStart = false;
        s.BackupOnStop = false;
        s.BackupRetentionCount = 5;
        s.AutoRestart = false;
        s.EulaAccepted = false;
        s.ServerDisplayName = "Тестовый сервер";
        TelegramSettings tg = env.Settings.Settings.Telegram;
        tg.Enabled = true;
        tg.BotToken = "123456:TEST_TOKEN";
        tg.AdminIds = new List<long> { 100 };
        tg.NotificationChatIds = new List<long> { 200 };
        tg.NotifyStartStop = true;
        tg.NotifyPlayers = true;
        tg.NotifyCrash = true;
        tg.NotifyBackups = true;
        tg.NotifyResourceAlerts = false;
        await using var fake = new FakeTelegramApi("123456:TEST_TOKEN");
        await fake.StartAsync();
        await using var socks = new FakeSocks5Proxy();
        tg.ProxyType = TelegramProxyType.Socks5;
        tg.ProxyHost = "127.0.0.1";
        tg.ProxyPort = socks.Port;
        tg.ProxyUsername = "";
        tg.ProxyPassword = "";
        env.Settings.Save(env.Settings.Settings);

        var backup = new BackupService();
        var serverLogs = new ConcurrentQueue<LogEntry>();
        using var manager = new ServerManager(env.Settings, env.Paths, env.Log, backup, new LaunchPlanBuilder());
        manager.LogReceived += e => serverLogs.Enqueue(e);
        using var monitor = new SystemMonitorService(() => manager.ProcessId, () => serverDir);
        using var testBans = new BanService(env.Settings, manager);
        using var testScheduler = new SchedulerService(env.Settings, manager, env.Paths);
        var bot = new TelegramBotService(env.Settings, manager, monitor, backup, new NetworkAddressResolver(), env.Log, fake.ApiBase, testBans);
        testScheduler.TelegramBroadcast = text => bot.BroadcastToAllAsync(text);
        bot.AttachScheduler(testScheduler);
        bot.BotLog += m => { if (m.StartsWith("Ошибка", StringComparison.Ordinal)) Console.WriteLine("       [bot] " + m); };
        try
        {
            // Прямой путь (без прокси) тоже должен работать — проверяем на локальном эмуляторе Bot API.
            BotIdentity directProbe = await bot.TestConnectionAsync("123456:TEST_TOKEN", new TelegramSettings { ProxyType = TelegramProxyType.None });
            Assert(directProbe.Username == "craft_test_bot", "direct connection without proxy");

            // Проверка токена тоже идёт через SOCKS5-прокси.
            BotIdentity probe = await bot.TestConnectionAsync("123456:TEST_TOKEN", tg);
            Assert(probe.Username == "craft_test_bot", "test connection through SOCKS5");
            Assert(socks.Connections > 0, "SOCKS5 proxy was not used by TestConnection");

            await bot.ApplyAsync(tg);
            await WaitUntilAsync(() => bot.Status == BotStatus.Running, TimeSpan.FromSeconds(10), "бот не подключился через SOCKS5: " + bot.StatusDetail);
            Assert(bot.BotUsername == "craft_test_bot", "bot username");
            Assert(socks.Connections > 1, "SOCKS5 proxy was not used by bot polling");

            // /id доступен всем.
            fake.EnqueueMessage(555, 555, "/id");
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 555 && (c.Text ?? "").Contains("555"), TimeSpan.FromSeconds(8), "нет ответа на /id");

            // Обычный пользователь видит только публичное меню и кнопки внизу — без команд администратора.
            fake.EnqueueMessage(555, 555, "/start");
            TelegramCall userMenu = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 555 && (c.Text ?? "").Contains("CraftHost") && !(c.Text ?? "").Contains("панель управления"), TimeSpan.FromSeconds(8), "нет пользовательского меню /start");
            Assert(!userMenu.Text!.Contains("/startserver") && !userMenu.Text!.Contains("/stopserver") && !userMenu.Text!.Contains("/restart"), "обычный пользователь не должен видеть админ-команды в меню");
            Assert(userMenu.ReplyMarkupHasCallback("u:status") && userMenu.ReplyMarkupHasCallback("u:players") && !userMenu.ReplyMarkupHasCallback("start") && !userMenu.ReplyMarkupHasCallback("settings"), "пользовательское меню с админ-кнопками: " + userMenu.ReplyMarkup);
            Assert(!fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 555 && c.IsPersistentReplyKeyboard), "пользовательское меню не должно дублироваться постоянной клавиатурой внизу — все экраны открываются в одном сообщении");
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 555 && c.RemovesReplyKeyboard) && fake.Calls.Any(c => c.Method == "deleteMessage" && c.ChatId == 555), "при /start старая клавиатура под полем ввода должна скрываться (remove_keyboard), а служебное сообщение — удаляться");
            Assert(userMenu.ReplyMarkupHasCallback("u:beta") && userMenu.ReplyMarkupHasCallback("u:help"), "в пользовательском меню нет кнопок beta-теста и помощи");

            fake.EnqueueMessage(555, 555, "/help");
            TelegramCall userHelp = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 555 && (c.Text ?? "").Contains("Помощь"), TimeSpan.FromSeconds(8), "нет пользовательской справки");
            Assert(!userHelp.Text!.Contains("/startserver") && !userHelp.Text!.Contains("/kick") && !userHelp.Text!.Contains("/notify") && !userHelp.Text!.Contains("/cmd"), "обычный пользователь не должен видеть админ-команды в /help: " + userHelp.Text);
            Assert(userHelp.Text!.Contains("/status") && userHelp.Text!.Contains("/players"), "публичные команды должны быть в справке");

            fake.EnqueueMessage(555, 555, "/info");
            TelegramCall userInfo = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 555 && (c.Text ?? "").Contains("О сервере"), TimeSpan.FromSeconds(8), "нет публичного /info");
            Assert(!userInfo.Text!.Contains("Папка:") && !userInfo.Text!.Contains("Online-mode") && !userInfo.Text!.Contains("ОЗУ"), "обычный пользователь не должен видеть пути и технические детали: " + userInfo.Text);

            fake.EnqueueMessage(555, 555, "📊 Статус");
            TelegramCall userStatus = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 555 && (c.Text ?? "").Contains("Статус сервера"), TimeSpan.FromSeconds(8), "кнопка «Статус» не работает у обычного пользователя");
            Assert(!userStatus.Text!.Contains("Локальная сеть"), "обычный пользователь не должен видеть локальную сеть в статусе");

            fake.EnqueueCallback(555, 555, "start", 601);
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 555 && (c.Text ?? "").Contains("только администраторам"), TimeSpan.FromSeconds(8), "обычный пользователь не должен получать доступ к админ-кнопке start");
            Assert(manager.Status == ServerStatus.Stopped, "обычный пользователь не должен запускать сервер кнопкой");

            // Не-администратор не может управлять сервером.
            fake.EnqueueMessage(555, 555, "/startserver");
            TelegramCall denied = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 555 && (c.Text ?? "").Contains("только администраторам"), TimeSpan.FromSeconds(8), "нет отказа в доступе");
            Assert(denied.ChatId == 555, "denied chat");
            Assert(manager.Status == ServerStatus.Stopped, "не-админ не должен запускать сервер");

            // /status администратора.
            fake.EnqueueMessage(100, 100, "/status");
            TelegramCall status = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Статус сервера"), TimeSpan.FromSeconds(8), "нет ответа на /status");
            Assert(status.Text!.Contains("остановлен", StringComparison.OrdinalIgnoreCase), "status text: " + status.Text);

            // Кнопочное меню и новые команды-дублёры.
            fake.EnqueueMessage(100, 100, "/start");
            TelegramCall mainMenu = await WaitForCallAsync(fake, c => IsAdminMessage(c, "CraftHost — панель управления"), TimeSpan.FromSeconds(8), "нет кнопочного меню /start");
            Assert(mainMenu.ReplyMarkupHasCallback("say") && mainMenu.ReplyMarkupHasCallback("notify") && mainMenu.ReplyMarkupHasCallback("more"), "в главном меню нет кнопок «В игру», «Уведомление» и «Ещё»");
            Assert(mainMenu.ReplyMarkupHasCallback("settings") && mainMenu.ReplyMarkupHasCallback("help"), "главное меню без кнопок настроек и помощи");
            Assert(!mainMenu.ReplyMarkupHasCallback("console") && !mainMenu.ReplyMarkupHasCallback("backups"), "второстепенные разделы должны быть спрятаны в «Ещё», а не в главном меню");
            Assert(mainMenu.CallbackData().Count <= 12, "главное меню перегружено кнопками: " + mainMenu.CallbackData().Count);
            Assert(!fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 100 && c.IsPersistentReplyKeyboard), "админ-меню не должно дублироваться постоянной клавиатурой внизу — все экраны открываются в одном сообщении");
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 100 && c.RemovesReplyKeyboard) && fake.Calls.Any(c => c.Method == "deleteMessage" && c.ChatId == 100), "при /start старая клавиатура под полем ввода должна скрываться (remove_keyboard), а служебное сообщение — удаляться");

            // Дополнительные разделы спрятаны в «📂 Ещё», без дублей главного меню.
            fake.EnqueueCallback(100, 100, "more", 649);
            TelegramCall moreMenu = await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Дополнительные разделы") && c.ReplyMarkupHasCallback("backups") && c.ReplyMarkupHasCallback("addresses") && c.ReplyMarkupHasCallback("users"), TimeSpan.FromSeconds(8), "в меню «Ещё» нет дополнительных разделов");
            Assert(moreMenu.ReplyMarkupHasCallback("logs") && moreMenu.ReplyMarkupHasCallback("console") && moreMenu.ReplyMarkupHasCallback("bans") && moreMenu.ReplyMarkupHasCallback("wl") && moreMenu.ReplyMarkupHasCallback("sch") && moreMenu.ReplyMarkupHasCallback("map"), "в меню «Ещё» не хватает разделов");
            Assert(!moreMenu.ReplyMarkupHasCallback("pl") && !moreMenu.ReplyMarkupHasCallback("say") && !moreMenu.ReplyMarkupHasCallback("notify") && !moreMenu.ReplyMarkupHasCallback("status") && !moreMenu.ReplyMarkupHasCallback("start"), "в «Ещё» не должно быть дублей кнопок главного меню: " + moreMenu.ReplyMarkup);

            fake.EnqueueMessage(100, 100, "/help");
            TelegramCall adminHelp = await WaitForCallAsync(fake, c => IsAdminMessage(c, "Помощь") && (c.Text ?? "").Contains("/kick"), TimeSpan.FromSeconds(8), "нет справки /help");
            Assert(adminHelp.Text!.Contains("/kick") && adminHelp.Text!.Contains("/ban") && adminHelp.Text!.Contains("/gamemode") && adminHelp.Text!.Contains("/notify") && adminHelp.Text!.Contains("/whitelist") && adminHelp.Text!.Contains("/msg"), "в справке администратора нет новых команд: " + adminHelp.Text);

            fake.EnqueueMessage(100, 100, "/addresses");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Адреса для подключения") && (c.Text ?? "").Contains("Публичный IP") && (c.Text ?? "").Contains("Локальная сеть"), TimeSpan.FromSeconds(8), "нет ответа на /addresses");

            fake.EnqueueMessage(100, 100, "/info");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "О сервере") && (c.Text ?? "").Contains("Online-mode") && (c.Text ?? "").Contains("Тестовый сервер"), TimeSpan.FromSeconds(8), "нет ответа на /info");

            fake.EnqueueMessage(100, 100, "/help");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Помощь") && (c.Text ?? "").Contains("/backups") && (c.Text ?? "").Contains("Кнопки"), TimeSpan.FromSeconds(8), "нет справки /help");

            // Экран настроек уведомлений: переключаем кнопкой и проверяем сохранение.
            fake.EnqueueCallback(100, 100, "settings", 650);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Уведомления Telegram") && c.ReplyMarkupHasCallback("cfg:players"), TimeSpan.FromSeconds(8), "нет экрана настроек уведомлений");

            fake.EnqueueCallback(100, 100, "cfg:players", 651);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && c.ReplyMarkupHasButtonText("Вход/выход игроков: ❌ выкл"), TimeSpan.FromSeconds(8), "кнопка не выключила уведомления об игроках");
            Assert(!env.Settings.Settings.Telegram.NotifyPlayers, "NotifyPlayers не сохранён в настройках");

            int playersOnCount = CountCalls(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && c.ReplyMarkupHasButtonText("Вход/выход игроков: ✅ вкл"));
            fake.EnqueueCallback(100, 100, "cfg:players", 652);
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && c.ReplyMarkupHasButtonText("Вход/выход игроков: ✅ вкл")) > playersOnCount, TimeSpan.FromSeconds(8), "кнопка не включила уведомления об игроках");
            Assert(env.Settings.Settings.Telegram.NotifyPlayers, "NotifyPlayers не восстановлен");

            // Запуск через кнопку: сначала запрос принятия EULA.
            fake.EnqueueCallback(100, 100, "start", 701);
            TelegramCall eulaPrompt = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Нужно принять Minecraft EULA"), TimeSpan.FromSeconds(8), "нет предложения принять EULA");
            Assert((eulaPrompt.ReplyMarkup ?? "").Contains("eula_accept"), "EULA keyboard missing");
            Assert(!File.Exists(Path.Combine(serverDir, "eula.txt")), "eula.txt не должен создаваться без согласия");
            Assert(manager.Status == ServerStatus.Stopped, "сервер не должен запускаться без EULA");

            // Подтверждение EULA кнопкой запускает сервер.
            fake.EnqueueCallback(100, 100, "eula_accept", 702);
            await WaitUntilAsync(() => manager.Status == ServerStatus.Running, TimeSpan.FromSeconds(12), "сервер не запустился после принятия EULA");
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "Сервер запущен")) >= 1, TimeSpan.FromSeconds(20), "нет уведомления о запуске");
            Assert(env.Settings.Settings.Server.EulaAccepted, "EulaAccepted не сохранён");
            Assert(File.Exists(Path.Combine(serverDir, "eula.txt")), "eula.txt не создан");
            TelegramCall started = fake.Calls.Last(c => IsAdminMessage(c, "Сервер запущен"));
            Assert((started.Text!.Contains("Radmin VPN") || started.Text.Contains("Адрес для друзей")) && started.Text.Contains("Порт") && started.Text.Contains("Тестовый сервер"), "start notification content");
            Assert(started.Text.Contains("Локальная сеть") && started.Text.Contains("На этом ПК"), "администратор должен видеть локальную сеть и 127.0.0.1");

            // Друг/канал из списка уведомлений получает статус, но не может управлять сервером.
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("Сервер запущен")) >= 1, TimeSpan.FromSeconds(10), "получатель уведомлений не получил сообщение о запуске");
            TelegramCall friendStart = fake.Calls.Last(c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("Сервер запущен"));
            Assert(!friendStart.Text!.Contains("Локальная сеть") && !friendStart.Text.Contains("На этом ПК") && !friendStart.Text.Contains("127.0.0.1"), "обычный получатель не должен видеть локальную сеть и localhost: " + friendStart.Text);
            fake.EnqueueMessage(200, 200, "/stopserver");
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("только администраторам"), TimeSpan.FromSeconds(8), "получатель уведомлений не должен управлять сервером");
            Assert(manager.Status == ServerStatus.Running, "получатель уведомлений не должен останавливать сервер");

            // /cmd list доходит до консоли.
            fake.EnqueueMessage(100, 100, "/cmd list");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Команда отправлена") && (c.Text ?? "").Contains("list"), TimeSpan.FromSeconds(8), "нет ответа на /cmd list");

            // /cmd stop запрещён (чтобы не было ложного «аварийного завершения»).
            fake.EnqueueMessage(100, 100, "/cmd stop");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Для остановки используйте кнопку"), TimeSpan.FromSeconds(8), "нет запрета /cmd stop");
            Assert(manager.Status == ServerStatus.Running, "сервер должен продолжать работать после /cmd stop");
            Assert(!manager.GetRecentLogLines(300).Any(l => l.Contains("CMD:stop", StringComparison.OrdinalIgnoreCase)), "stop не должен отправляться через /cmd");

            // Кнопочная консоль: экран и быстрая команда.
            fake.EnqueueCallback(100, 100, "console", 653);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Консоль сервера") && c.ReplyMarkupHasCallback("cmd:list") && c.ReplyMarkupHasCallback("cmd:save"), TimeSpan.FromSeconds(8), "нет экрана консоли с кнопками");

            fake.EnqueueCallback(100, 100, "cmd:save", 654);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("save-all") && (c.Text ?? "").Contains("Команда отправлена"), TimeSpan.FromSeconds(8), "кнопка консоли не отправила save-all");
            await WaitUntilAsync(() => manager.GetRecentLogLines(500).Any(l => l.Contains("CMD:save-all", StringComparison.OrdinalIgnoreCase)), TimeSpan.FromSeconds(8), "команда save-all не дошла до консоли");

            // Кириллица через /say: JVM запускается с UTF-8, сообщение сервера подсвечивается уровнем ServerMessage.
            fake.EnqueueMessage(100, 100, "/say Привет, мир!");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Сообщение отправлено"), TimeSpan.FromSeconds(8), "нет ответа на /say");
            await WaitUntilAsync(() => serverLogs.Any(e => e.Message.Contains("[Server] Привет, мир!")), TimeSpan.FromSeconds(10), "кириллица /say не дошла до сервера без искажений");
            Assert(serverLogs.Any(e => e.Message.Contains("[Server] Привет, мир!") && e.Level == LogLevel.ServerMessage), "сообщение сервера должно иметь уровень ServerMessage (для другого цвета)");
            Assert(serverLogs.Any(e => e.Level == LogLevel.Command && e.Message.Contains("> tellraw @a ") && e.Message.Contains("\"gold\"") && e.Message.Contains("\"yellow\"")), "команда /say должна уходить цветным tellraw ([Server] золотым, текст жёлтым)");
            Assert(!serverLogs.Any(e => e.Level == LogLevel.Command && e.Message.StartsWith("> say ", StringComparison.OrdinalIgnoreCase)), "обычный /say в консоль больше не отправляется (иначе серый [Server])");

            // Строки вывода help распознаются для подсветки команд.
            fake.EnqueueMessage(100, 100, "/cmd fakehelp");
            await WaitUntilAsync(() => serverLogs.Any(e => e.IsHelpCommand && e.HelpCommand == "/list" && (e.HelpDescription ?? "").Contains("Показать игроков")), TimeSpan.FromSeconds(10), "строка help не распознана как команда с описанием");
            Assert(serverLogs.Any(e => e.IsHelpCommand && e.HelpCommand == "/say"), "вторая help-строка не распознана");

            // Вход и выход игрока -> уведомления.
            fake.EnqueueMessage(100, 100, "/cmd fakejoin");
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "Steve") && (c.Text ?? "").Contains("подключился")) >= 1, TimeSpan.FromSeconds(10), "нет уведомления о входе игрока");
            Assert(manager.GetPlayerCount() == 1, "игрок должен быть в списке онлайн");
            Assert(!fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 200 && ((c.Text ?? "").Contains("Steve") || (c.Text ?? "").Contains("подключился"))), "обычный получатель не должен видеть, кто зашёл на сервер");

            // Команды управления игроками из Telegram.
            fake.EnqueueMessage(100, 100, "/kick Steve тест");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "kick Steve тест"), TimeSpan.FromSeconds(8), "нет ответа на /kick");
            await WaitUntilAsync(() => manager.GetRecentLogLines(800).Any(l => l.Contains("CMD:kick Steve тест", StringComparison.OrdinalIgnoreCase)), TimeSpan.FromSeconds(8), "команда kick не дошла до консоли");

            fake.EnqueueMessage(100, 100, "/gamemode creative Steve");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "gamemode creative Steve"), TimeSpan.FromSeconds(8), "нет ответа на /gamemode");
            fake.EnqueueMessage(100, 100, "/give Steve minecraft:diamond 5");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "give Steve minecraft:diamond 5"), TimeSpan.FromSeconds(8), "нет ответа на /give");
            fake.EnqueueMessage(100, 100, "/whitelist add Steve");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "whitelist add Steve"), TimeSpan.FromSeconds(8), "нет ответа на /whitelist add");
            fake.EnqueueMessage(100, 100, "/weather rain");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "weather rain"), TimeSpan.FromSeconds(8), "нет ответа на /weather");
            fake.EnqueueMessage(100, 100, "/time day");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "time set day"), TimeSpan.FromSeconds(8), "нет ответа на /time");
            fake.EnqueueMessage(100, 100, "/tp Steve 10 64 20");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "tp Steve 10 64 20"), TimeSpan.FromSeconds(8), "нет ответа на /tp");
            fake.EnqueueMessage(100, 100, "/ban Steve гриферство");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Игрок Steve забанен") && (c.Text ?? "").Contains("навсегда") && (c.Text ?? "").Contains("гриферство"), TimeSpan.FromSeconds(8), "нет ответа на /ban");
            fake.EnqueueMessage(100, 100, "/pardon Steve");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "pardon Steve"), TimeSpan.FromSeconds(8), "нет ответа на /pardon");

            // Временный бан с причиной + список забаненных с кнопкой разбана.
            fake.EnqueueMessage(100, 100, "/ban Alex 1d тест бана");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "забанен") && (c.Text ?? "").Contains("1 дн.") && (c.Text ?? "").Contains("тест бана"), TimeSpan.FromSeconds(8), "нет ответа на временный /ban");
            string bannedPath = Path.Combine(serverDir, "banned-players.json");
            Assert(File.Exists(bannedPath) && File.ReadAllText(bannedPath).Contains("Alex") && !File.ReadAllText(bannedPath).Contains("\"forever\""), "временный бан не записан в banned-players.json");
            fake.EnqueueMessage(100, 100, "/bans");
            TelegramCall bansScreen = await WaitForCallAsync(fake, c => IsAdminMessage(c, "Забаненные игроки") && (c.Text ?? "").Contains("Alex") && c.ReplyMarkupHasCallback("unban:Alex"), TimeSpan.FromSeconds(8), "нет списка забаненных с кнопкой разбана");
            Assert(bansScreen.Text!.Contains("тест бана"), "причина бана в списке");
            fake.EnqueueCallback(100, 100, "unban:Alex", 680);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Alex") && (c.Text ?? "").Contains("разбанен"), TimeSpan.FromSeconds(8), "кнопка разбана не сработала");
            Assert(!File.ReadAllText(bannedPath).Contains("Alex"), "Alex не удалён из banned-players.json после разбана");

            // Планировщик задач: создание через кнопки (текст → время → сохранить), список и удаление.
            fake.EnqueueMessage(100, 100, "/schedule");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Планировщик задач") && c.ReplyMarkupHasCallback("sch:new"), TimeSpan.FromSeconds(8), "нет экрана планировщика");
            fake.EnqueueCallback(100, 100, "sch:new", 681);
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Новая задача") && (c.Text ?? "").Contains("Отправьте текст"), TimeSpan.FromSeconds(8), "планировщик не просит текст");
            fake.EnqueueMessage(100, 100, "Тестовое напоминание");
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Тестовое напоминание") && c.ReplyMarkupHasCallback("sch:at:5m") && c.ReplyMarkupHasCallback("sch:tg:mc") && c.ReplyMarkupHasCallback("sch:tg:tg") && c.ReplyMarkupHasCallback("sch:save"), TimeSpan.FromSeconds(8), "планировщик не показал черновик с флажками");
            fake.EnqueueCallback(100, 100, "sch:at:5m", 682);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Тестовое напоминание") && c.ReplyMarkupHasCallback("sch:save") && !(c.Text ?? "").Contains("не выбрано"), TimeSpan.FromSeconds(8), "планировщик не выбрал время");
            fake.EnqueueCallback(100, 100, "sch:save", 683);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Задача создана") && (c.Text ?? "").Contains("Тестовое напоминание"), TimeSpan.FromSeconds(8), "планировщик не сохранил задачу");
            Assert(testScheduler.GetTasks().Count == 1 && testScheduler.GetTasks()[0].SendToMinecraft && testScheduler.GetTasks()[0].SendToTelegram, "задача не сохранена в SchedulerService");
            Guid scheduledId = testScheduler.GetTasks()[0].Id;
            fake.EnqueueCallback(100, 100, "sch", 684);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Планировщик задач") && c.ReplyMarkupHasCallback($"sch:d:{scheduledId}"), TimeSpan.FromSeconds(8), "нет списка задач с кнопкой удаления");
            fake.EnqueueCallback(100, 100, $"sch:d:{scheduledId}", 685);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Задача удалена"), TimeSpan.FromSeconds(8), "кнопка удаления задачи не сработала");
            Assert(testScheduler.GetTasks().Count == 0, "задача не удалена из планировщика");

            // Кнопочные действия без ручного ввода команд: сообщение в игру и whitelist add.
            fake.EnqueueCallback(100, 100, "say", 686);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Сообщение в игру") && c.ReplyMarkupHasCallback("input:cancel"), TimeSpan.FromSeconds(8), "кнопка «Написать в игру» не показывает подсказку");
            fake.EnqueueMessage(100, 100, "Привет из кнопки");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Сообщение отправлено в чат сервера"), TimeSpan.FromSeconds(8), "сообщение в игру из кнопки не отправлено");
            await WaitUntilAsync(() => serverLogs.Any(e => e.Message.Contains("tellraw @a") && e.Message.Contains("Привет из кнопки")) || manager.GetRecentLogLines(3000).Any(l => l.Contains("Привет из кнопки")), TimeSpan.FromSeconds(8), "сообщение в игру не дошло до сервера");

            fake.EnqueueCallback(100, 100, "wl", 687);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Whitelist") && c.ReplyMarkupHasCallback("wl:add") && c.ReplyMarkupHasCallback("wl:rem"), TimeSpan.FromSeconds(8), "нет экрана whitelist с кнопками");
            fake.EnqueueCallback(100, 100, "wl:add", 688);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Отправьте ник игрока"), TimeSpan.FromSeconds(8), "кнопка добавления в whitelist не просит ник");
            fake.EnqueueMessage(100, 100, "Alex");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "whitelist add Alex"), TimeSpan.FromSeconds(8), "whitelist add не выполнен");
            await WaitUntilAsync(() => manager.GetRecentLogLines(3000).Any(l => l.Contains("CMD:whitelist add Alex", StringComparison.OrdinalIgnoreCase)), TimeSpan.FromSeconds(8), "whitelist add не дошёл до консоли");

            // Личное сообщение игроку через цветной tellraw.
            fake.EnqueueMessage(100, 100, "/msg Steve Привет из Telegram");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Сообщение отправлено игроку"), TimeSpan.FromSeconds(8), "нет ответа на /msg");
            Assert(manager.GetRecentLogLines(1200).Any(l => l.Contains("CMD:tellraw Steve", StringComparison.OrdinalIgnoreCase) && l.Contains("Привет из Telegram")), "личное сообщение игроку не ушло через tellraw");

            // Кнопочное управление игроками: список -> карточка -> действие.
            fake.EnqueueCallback(100, 100, "pl", 660);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && c.ReplyMarkupHasCallback("pl:v:Steve"), TimeSpan.FromSeconds(25), "нет списка игроков с кнопкой управления");
            fake.EnqueueCallback(100, 100, "pl:v:Steve", 661);
            TelegramCall playerCard = await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && c.ReplyMarkupHasCallback("pl:a:kick:Steve") && c.ReplyMarkupHasCallback("pl:a:op:Steve") && c.ReplyMarkupHasCallback("pl:a:ban:Steve") && c.ReplyMarkupHasCallback("pl:gm:Steve"), TimeSpan.FromSeconds(25), "нет компактной карточки игрока с действиями");
            Assert(!playerCard.ReplyMarkupHasCallback("pl:a:gm1:Steve") && !playerCard.ReplyMarkupHasCallback("pl:a:ban1d:Steve"), "карточка игрока должна быть компактной: режим игры и бан открываются отдельными экранами");
            fake.EnqueueCallback(100, 100, "pl:gm:Steve", 662);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && c.ReplyMarkupHasCallback("pl:a:gm1:Steve") && c.ReplyMarkupHasCallback("pl:a:gm3:Steve"), TimeSpan.FromSeconds(8), "нет экрана выбора режима игры");
            fake.EnqueueCallback(100, 100, "pl:a:op:Steve", 663);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("op Steve") && (c.Text ?? "").Contains("Готово"), TimeSpan.FromSeconds(8), "кнопка OP не выполнила команду");

            // Бан кнопками: карточка → срок → причина (или «Без причины») → бан.
            fake.EnqueueCallback(100, 100, "pl:a:ban:Bob", 664);
            TelegramCall banStep1 = await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Шаг 1 из 2") && c.ReplyMarkupHasCallback("ban:d:1h:Bob") && c.ReplyMarkupHasCallback("ban:d:7d:Bob") && c.ReplyMarkupHasCallback("ban:d:perm:Bob") && c.ReplyMarkupHasCallback("ban:d:custom:Bob"), TimeSpan.FromSeconds(8), "кнопка «Забанить» не открыла выбор срока");
            Assert(banStep1.ReplyMarkupHasCallback("ban:d:30d:Bob"), "нет кнопки бана на 30 дней");
            fake.EnqueueCallback(100, 100, "ban:d:7d:Bob", 665);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Шаг 2 из 2") && (c.Text ?? "").Contains("7 дн.") && c.ReplyMarkupHasCallback("ban:r:default"), TimeSpan.FromSeconds(8), "после выбора срока бот не попросил причину");
            fake.EnqueueMessage(100, 100, "читы и гриферство");
            TelegramCall bobBanned = await WaitForCallAsync(fake, c => IsAdminMessage(c, "Игрок Bob забанен") && (c.Text ?? "").Contains("7 дн.") && (c.Text ?? "").Contains("читы и гриферство"), TimeSpan.FromSeconds(8), "бан по кнопкам не выполнен");
            Assert(File.Exists(bannedPath) && File.ReadAllText(bannedPath).Contains("Bob") && File.ReadAllText(bannedPath).Contains("читы и гриферство"), "бан Bob не записан в banned-players.json");

            // Свой срок + «Без причины».
            fake.EnqueueCallback(100, 100, "pl:a:ban:Carol", 666);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && c.ReplyMarkupHasCallback("ban:d:custom:Carol"), TimeSpan.FromSeconds(8), "нет кнопки своего срока бана");
            fake.EnqueueCallback(100, 100, "ban:d:custom:Carol", 667);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Свой срок бана") && c.ReplyMarkupHasCallback("input:cancel"), TimeSpan.FromSeconds(8), "кнопка своего срока не попросила время");
            fake.EnqueueMessage(100, 100, "2h");
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Шаг 2 из 2") && (c.Text ?? "").Contains("2 ч") && c.ReplyMarkupHasCallback("ban:r:default"), TimeSpan.FromSeconds(8), "после своего срока бот не попросил причину");
            fake.EnqueueCallback(100, 100, "ban:r:default", 668);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Игрок Carol забанен") && (c.Text ?? "").Contains("2 ч") && (c.Text ?? "").Contains("Заблокирован администратором"), TimeSpan.FromSeconds(8), "бан без причины не выполнен");
            Assert(File.ReadAllText(bannedPath).Contains("Carol"), "бан Carol не записан");

            // Короткая команда /ban <ник> без аргументов открывает кнопочный выбор срока.
            fake.EnqueueMessage(100, 100, "/ban Dave");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Забанить игрока Dave") && c.ReplyMarkupHasCallback("ban:d:1d:Dave"), TimeSpan.FromSeconds(8), "/ban без аргументов не открыл кнопочный выбор срока");
            fake.EnqueueCallback(100, 100, "ban:d:1d:Dave", 669);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Шаг 2 из 2") && c.ReplyMarkupHasCallback("ban:r:default"), TimeSpan.FromSeconds(8), "после /ban Dave выбор срока не привёл к причине");
            fake.EnqueueCallback(100, 100, "ban:r:default", 670);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Игрок Dave забанен"), TimeSpan.FromSeconds(8), "/ban Dave не забанил игрока");

            // Команда /admin send из Minecraft (маркер от KubeJS) приходит только администраторам.
            fake.EnqueueMessage(100, 100, "/cmd fakeadmin");
            TelegramCall steveAdminMsg = await WaitForCallAsync(fake, c => IsAdminMessage(c, "Сообщение от игрока") && (c.Text ?? "").Contains("Steve") && (c.Text ?? "").Contains("Привет админам"), TimeSpan.FromSeconds(10), "сообщение /admin send не дошло до администраторов");
            Assert(!fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("Привет админам")), "обычный получатель не должен видеть /admin send");
            Assert(steveAdminMsg.ReplyMarkupHasButtonText("Ответить игроку Steve") && steveAdminMsg.ReplyMarkupHasCallbackPrefix("ar:"), "под сообщением игрока нет кнопки «Ответить игроку»: " + steveAdminMsg.ReplyMarkup);
            string steveReplyCb = steveAdminMsg.CallbackData().First(d => d.StartsWith("ar:", StringComparison.Ordinal));

            // Второе сообщение от другого игрока — своя кнопка, привязанная к Alex.
            fake.EnqueueMessage(100, 100, "/cmd fakeadmin2");
            TelegramCall alexAdminMsg = await WaitForCallAsync(fake, c => IsAdminMessage(c, "Сообщение от игрока") && (c.Text ?? "").Contains("Alex") && (c.Text ?? "").Contains("Второе сообщение"), TimeSpan.FromSeconds(10), "второе сообщение /admin send не дошло");
            Assert(alexAdminMsg.ReplyMarkupHasButtonText("Ответить игроку Alex"), "под вторым сообщением нет кнопки ответа Alex");
            string alexReplyCb = alexAdminMsg.CallbackData().First(d => d.StartsWith("ar:", StringComparison.Ordinal));
            Assert(steveReplyCb != alexReplyCb, "у сообщений разных игроков должны быть разные кнопки ответа");

            // Кнопка под сообщением Steve: пишем ответ обычным текстом — уходит Steve.
            fake.EnqueueCallback(100, 100, steveReplyCb, 670);
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Ответ игроку") && (c.Text ?? "").Contains("Steve") && c.ReplyMarkupHasCallback("ar:cancel"), TimeSpan.FromSeconds(8), "кнопка «Ответить игроку Steve» не показывает подсказку");
            fake.EnqueueMessage(100, 100, "Ответ для Стива");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Ответ отправлен игроку") && (c.Text ?? "").Contains("Steve"), TimeSpan.FromSeconds(8), "ответ для Steve не подтверждён");
            await WaitUntilAsync(() => manager.GetRecentLogLines(3000).Any(l => l.Contains("CMD:tellraw Steve", StringComparison.OrdinalIgnoreCase) && l.Contains("Ответ для Стива")), TimeSpan.FromSeconds(8), "ответ для Steve не ушёл в игру");
            Assert(!manager.GetRecentLogLines(3000).Any(l => l.Contains("CMD:tellraw Alex", StringComparison.OrdinalIgnoreCase) && l.Contains("Ответ для Стива")), "ответ для Steve не должен уходить Alex");

            // Кнопка под сообщением Alex: ответ уходит именно Alex.
            fake.EnqueueCallback(100, 100, alexReplyCb, 671);
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Ответ игроку") && (c.Text ?? "").Contains("Alex"), TimeSpan.FromSeconds(8), "кнопка «Ответить игроку Alex» не показывает подсказку");
            fake.EnqueueMessage(100, 100, "Ответ для Алекса");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Ответ отправлен игроку") && (c.Text ?? "").Contains("Alex"), TimeSpan.FromSeconds(8), "ответ для Alex не подтверждён");
            await WaitUntilAsync(() => manager.GetRecentLogLines(3000).Any(l => l.Contains("CMD:tellraw Alex", StringComparison.OrdinalIgnoreCase) && l.Contains("Ответ для Алекса")), TimeSpan.FromSeconds(8), "ответ для Alex не ушёл в игру");
            Assert(!manager.GetRecentLogLines(3000).Any(l => l.Contains("CMD:tellraw Steve", StringComparison.OrdinalIgnoreCase) && l.Contains("Ответ для Алекса")), "ответ для Alex не должен уходить Steve");

            // Переключение: нажали «Ответить» у Steve, затем у Alex — текст уходит последнему выбранному (Alex).
            fake.EnqueueCallback(100, 100, steveReplyCb, 672);
            await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Ответ игроку") && (c.Text ?? "").Contains("Steve") && c.ReplyMarkupHasCallback("ar:cancel") && fake.Calls.Count(x => x.Method == "sendMessage" && x.ChatId == 100 && (x.Text ?? "").Contains("Ответ игроку Steve")) >= 2, TimeSpan.FromSeconds(8), "повторная кнопка Steve не сработала");
            fake.EnqueueCallback(100, 100, alexReplyCb, 673);
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Ответ игроку Alex") && c.ReplyMarkupHasCallback("ar:cancel")) >= 2, TimeSpan.FromSeconds(8), "повторная кнопка Alex не сработала");
            fake.EnqueueMessage(100, 100, "Переключились на Алекса");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Ответ отправлен игроку") && (c.Text ?? "").Contains("Alex") && (c.Text ?? "").Contains("Переключились"), TimeSpan.FromSeconds(8), "после переключения ответ не ушёл Alex");
            Assert(!manager.GetRecentLogLines(3000).Any(l => l.Contains("CMD:tellraw Steve", StringComparison.OrdinalIgnoreCase) && l.Contains("Переключились")), "после переключения на Alex ответ не должен уходить Steve");

            // Отмена ответа: кнопка «Отменить ответ» сбрасывает ожидание, обычный текст снова открывает меню.
            fake.EnqueueCallback(100, 100, steveReplyCb, 674);
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Ответ игроку Steve") && c.ReplyMarkupHasCallback("ar:cancel")) >= 3, TimeSpan.FromSeconds(8), "кнопка Steve (перед отменой) не сработала");
            fake.EnqueueCallback(100, 100, "ar:cancel", 675);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Ответ игроку отменён"), TimeSpan.FromSeconds(8), "кнопка отмены ответа не сработала");
            int menuCountBefore = CountCalls(fake, c => IsAdminMessage(c, "CraftHost — панель управления"));
            fake.EnqueueMessage(100, 100, "Это не ответ игроку");
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "CraftHost — панель управления")) > menuCountBefore, TimeSpan.FromSeconds(8), "после отмены обычный текст должен открывать меню");
            Assert(!manager.GetRecentLogLines(3000).Any(l => l.Contains("Это не ответ игроку")), "после отмены текст не должен уходить игроку");

            // Кнопка «Написать игроку» из карточки игрока.
            fake.EnqueueCallback(100, 100, "pl:m:Steve", 676);
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Ответ игроку Steve") && c.ReplyMarkupHasCallback("ar:cancel")) >= 4, TimeSpan.FromSeconds(8), "кнопка «Написать игроку» не показывает подсказку");
            fake.EnqueueMessage(100, 100, "Из карточки игрока");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Ответ отправлен игроку") && (c.Text ?? "").Contains("Steve") && (c.Text ?? "").Contains("Из карточки игрока"), TimeSpan.FromSeconds(8), "сообщение из карточки игрока не отправлено");
            Assert(manager.GetRecentLogLines(3000).Any(l => l.Contains("CMD:tellraw Steve", StringComparison.OrdinalIgnoreCase) && l.Contains("Из карточки игрока")), "сообщение из карточки игрока не ушло Steve");

            // /notify — уведомление всем в Telegram (и админам, и получателям): кнопка → текст → рассылка.
            fake.EnqueueCallback(100, 100, "notify", 663);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Отправьте текст уведомления") && c.ReplyMarkupHasCallback("input:cancel"), TimeSpan.FromSeconds(8), "кнопка «Уведомление» не просит текст следующим сообщением");
            fake.EnqueueMessage(100, 100, "Сегодня ивент в 20:00");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Доставлено получателям") && (c.Text ?? "").Contains("из 2"), TimeSpan.FromSeconds(8), "нет подтверждения рассылки уведомления из кнопки");
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Уведомление") && (c.Text ?? "").Contains("Сегодня ивент в 20:00")), "админ не получил уведомление из кнопки");
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("Уведомление") && (c.Text ?? "").Contains("Сегодня ивент в 20:00")), "получатель уведомлений не получил уведомление из кнопки");

            // Команда /notify тоже работает.
            fake.EnqueueMessage(100, 100, "/notify Команда тоже работает");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Доставлено получателям") && (c.Text ?? "").Contains("из 2") && fake.Calls.Any(x => x.ChatId == 200 && (x.Text ?? "").Contains("Команда тоже работает")), TimeSpan.FromSeconds(8), "нет подтверждения рассылки /notify");

            fake.EnqueueMessage(100, 100, "/cmd fakeleave");
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "Steve") && (c.Text ?? "").Contains("покинул")) >= 1, TimeSpan.FromSeconds(10), "нет уведомления о выходе игрока");
            Assert(manager.GetPlayerCount() == 0, "игрок должен покинуть список онлайн");
            Assert(!fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 200 && ((c.Text ?? "").Contains("Steve") || (c.Text ?? "").Contains("покинул"))), "обычный получатель не должен видеть, кто вышел с сервера");

            // Бэкап через бота + уведомление.
            fake.EnqueueMessage(100, 100, "/backup");
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "Резервная копия создана")) >= 1, TimeSpan.FromSeconds(20), "нет подтверждения бэкапа");
            Assert(Directory.GetFiles(BackupService.GetBackupDirectory(serverDir), "*.zip").Length >= 1, "zip-бэкап не создан");

            // Кнопочный экран резервных копий: список, подтверждение удаления и удаление.
            fake.EnqueueMessage(100, 100, "/backups");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Резервные копии") && c.ReplyMarkupHasCallback("bk:new"), TimeSpan.FromSeconds(8), "нет ответа на /backups");

            fake.EnqueueCallback(100, 100, "backups", 655);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Резервные копии") && c.ReplyMarkupHasCallback("bk:d:0") && c.ReplyMarkupHasCallback("bk:r:0"), TimeSpan.FromSeconds(8), "нет экрана бэкапов с кнопками");

            fake.EnqueueCallback(100, 100, "bk:d:0", 656);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Удалить резервную копию?") && c.ReplyMarkupHasCallback("bk:dy:0"), TimeSpan.FromSeconds(8), "нет подтверждения удаления копии");

            fake.EnqueueCallback(100, 100, "bk:dy:0", 657);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Резервные копии") && (c.Text ?? "").Contains("удалена"), TimeSpan.FromSeconds(8), "копия не удалена через кнопку");
            Assert(Directory.GetFiles(BackupService.GetBackupDirectory(serverDir), "*.zip").Length == 0, "после удаления через кнопку архив остался");

            // Остановка через inline-кнопку с подтверждением.
            fake.EnqueueCallback(100, 100, "stop", 703);
            TelegramCall confirmStop = await WaitForCallAsync(fake, c => c.Method == "editMessageText" && (c.Text ?? "").Contains("Остановить сервер?"), TimeSpan.FromSeconds(8), "нет подтверждения остановки");
            Assert((confirmStop.ReplyMarkup ?? "").Contains("stop_yes"), "stop confirmation keyboard");

            int stoppedBefore = CountCalls(fake, c => IsAdminMessage(c, "Сервер остановлен"));
            fake.EnqueueCallback(100, 100, "stop_yes", 704);
            await WaitUntilAsync(() => manager.Status == ServerStatus.Stopped, TimeSpan.FromSeconds(15), "сервер не остановился по кнопке");
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "Сервер остановлен")) > stoppedBefore, TimeSpan.FromSeconds(10), "нет уведомления об остановке");

            // /restart на остановленном сервере запускает его.
            int startedBefore = CountCalls(fake, c => IsAdminMessage(c, "Сервер запущен"));
            fake.EnqueueMessage(100, 100, "/restart");
            await WaitUntilAsync(() => manager.Status == ServerStatus.Running, TimeSpan.FromSeconds(12), "сервер не запустился по /restart");
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "Сервер запущен")) > startedBefore, TimeSpan.FromSeconds(20), "нет уведомления после /restart");

            // Перезапуск работающего сервера через кнопку с подтверждением.
            fake.EnqueueCallback(100, 100, "restart", 705);
            TelegramCall confirmRestart = await WaitForCallAsync(fake, c => c.Method == "editMessageText" && (c.Text ?? "").Contains("Перезапустить сервер?"), TimeSpan.FromSeconds(8), "нет подтверждения перезапуска");
            Assert((confirmRestart.ReplyMarkup ?? "").Contains("restart_yes"), "restart confirmation keyboard");

            int startedBeforeRestart = CountCalls(fake, c => IsAdminMessage(c, "Сервер запущен"));
            fake.EnqueueCallback(100, 100, "restart_yes", 706);
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "Сервер запущен")) > startedBeforeRestart, TimeSpan.FromSeconds(25), "нет уведомления о запуске после перезапуска");
            Assert(manager.Status == ServerStatus.Running, "сервер должен работать после перезапуска");

            // /stopserver.
            int stoppedBeforeFinal = CountCalls(fake, c => IsAdminMessage(c, "Сервер остановлен"));
            fake.EnqueueMessage(100, 100, "/stopserver");
            await WaitUntilAsync(() => CountCalls(fake, c => IsAdminMessage(c, "Сервер остановлен")) > stoppedBeforeFinal, TimeSpan.FromSeconds(15), "нет уведомления после /stopserver");
            Assert(manager.Status == ServerStatus.Stopped, "сервер должен быть остановлен");
        }
        finally
        {
            try { await bot.StopAsync(); } catch { }
            bot.Dispose();
            if (manager.Status is ServerStatus.Running or ServerStatus.Starting) { try { await manager.StopAsync(); } catch { } }
        }
    }

    private static async Task TestTelegramMaintenanceAndBeta()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out _);
        TelegramSettings tg = env.Settings.Settings.Telegram;
        tg.Enabled = true;
        tg.BotToken = "123456:TEST_TOKEN";
        tg.AdminIds = new List<long> { 100 };
        tg.NotificationChatIds = new List<long> { 200 };
        tg.NotifyStartStop = true;
        tg.NotifyPlayers = true;
        tg.NotifyCrash = true;
        tg.NotifyBackups = true;
        tg.NotifyResourceAlerts = false;
        tg.ProxyType = TelegramProxyType.None;
        tg.MaintenanceEnabled = false;
        tg.MaintenanceUntil = null;
        env.Settings.Save(env.Settings.Settings);

        await using var fake = new FakeTelegramApi("123456:TEST_TOKEN");
        await fake.StartAsync();
        var backup = new BackupService();
        using var manager = new ServerManager(env.Settings, env.Paths, env.Log, backup, new LaunchPlanBuilder());
        using var monitor = new SystemMonitorService(() => manager.ProcessId, () => serverDir);
        var users = new TelegramUserStore(env.Settings, env.Paths);
        users.AddManual(300, "Алиса", "", "alice", hasContacted: true);
        users.AddManual(400, "Борис", "", "boris", hasContacted: true);
        users.AddManual(500, "Виктор", "", "viktor", hasContacted: true);
        using var bot = new TelegramBotService(env.Settings, manager, monitor, backup, new NetworkAddressResolver(), env.Log, fake.ApiBase, bans: null, users: users);
        try
        {
            await bot.ApplyAsync(env.Settings.Settings.Telegram);
            await WaitUntilAsync(() => bot.Status == BotStatus.Running, TimeSpan.FromSeconds(10), "бот не подключился: " + bot.StatusDetail);

            // Список пользователей и карточка: ник и @username видны полностью, без обрезки до ID.
            fake.EnqueueMessage(100, 100, "/users");
            TelegramCall usersScreen = await WaitForCallAsync(fake, c => IsAdminMessage(c, "Пользователи бота") && c.ReplyMarkupHasCallback("users:u:300"), TimeSpan.FromSeconds(8), "нет списка пользователей с кнопкой-карточкой");
            Assert(usersScreen.Text!.Contains("Алиса (@alice)") && usersScreen.Text.Contains("Борис (@boris)"), "в списке пользователей не видно имён и username: " + usersScreen.Text);
            Assert(usersScreen.ReplyMarkupHasButtonText("Алиса (@alice)") && usersScreen.ReplyMarkupHasButtonText("Виктор (@viktor)"), "на кнопках пользователей не видно никнеймов: " + usersScreen.ReplyMarkup);

            fake.EnqueueCallback(100, 100, "users:u:300", 900);
            TelegramCall userCard = await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Карточка пользователя") && (c.Text ?? "").Contains("Алиса") && c.ReplyMarkupHasCallback("users:beta_on:300"), TimeSpan.FromSeconds(8), "карточка пользователя не открылась");
            Assert(userCard.Text!.Contains("@alice") && userCard.Text.Contains("ID:") && userCard.ReplyMarkupHasCallback("users:adm:300"), "в карточке нет username, ID или кнопки назначения админом: " + userCard.Text);

            // Назначение администратором через карточку: ник остаётся виден, новый админ сразу получает уведомления.
            fake.EnqueueCallback(100, 100, "users:adm:500", 901);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("назначен администратором") && (c.Text ?? "").Contains("Виктор") && c.ReplyMarkupHasCallback("users:dem:500"), TimeSpan.FromSeconds(8), "назначение админом не подтверждено в карточке");
            Assert(users.IsAdmin(500) && env.Settings.Settings.Telegram.AdminIds.Contains(500), "Виктор не стал администратором");
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 500 && (c.Text ?? "").Contains("права администратора")), "новый администратор не получил уведомление о назначении");

            // Добавление в beta-тест и удаление из него через карточку пользователя.
            fake.EnqueueCallback(100, 100, "users:beta_on:300", 902);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("добавлен в beta-тест") && c.ReplyMarkupHasCallback("users:beta_off:300"), TimeSpan.FromSeconds(8), "кнопка «Добавить в beta-тест» не сработала");
            Assert(users.IsBetaTester(300), "Алиса не добавлена в beta-тест");
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 300 && (c.Text ?? "").Contains("добавлены в beta-тест")), "пользователь не уведомлён о добавлении в beta-тест");
            fake.EnqueueCallback(100, 100, "users:beta_off:300", 903);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("убран из beta-теста") && c.ReplyMarkupHasCallback("users:beta_on:300"), TimeSpan.FromSeconds(8), "кнопка «Убрать из beta-теста» не сработала");
            Assert(!users.IsBetaTester(300), "Алиса не убрана из beta-теста");
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 300 && (c.Text ?? "").Contains("больше не участвуете в beta-тесте")), "пользователь не уведомлён об удалении из beta-теста");
            int aliceBetaOnCount = CountCalls(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("добавлен в beta-тест"));
            fake.EnqueueCallback(100, 100, "users:beta_on:300", 904);
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("добавлен в beta-тест")) > aliceBetaOnCount && users.IsBetaTester(300), TimeSpan.FromSeconds(8), "повторное добавление в beta-тест не сработало");
            Assert(users.IsBetaTester(300), "Алиса должна быть в beta-тесте");

            // Обычный пользователь сам добавляется в beta-тест и убирается из него кнопкой в своём меню.
            fake.EnqueueMessage(400, 400, "/start", "Борис", "", "boris");
            TelegramCall userMenu = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 400 && (c.Text ?? "").Contains("CraftHost") && c.ReplyMarkupHasCallback("u:beta"), TimeSpan.FromSeconds(8), "в пользовательском меню нет кнопки beta-теста");
            Assert(userMenu.ReplyMarkupHasCallback("u:status") && !userMenu.ReplyMarkupHasCallback("settings") && !userMenu.ReplyMarkupHasCallback("start"), "пользовательское меню не должно содержать админ-кнопок");
            fake.EnqueueCallback(400, 400, "u:beta", 905);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 400 && (c.Text ?? "").Contains("Beta-тест") && c.ReplyMarkupHasCallback("u:beta:on"), TimeSpan.FromSeconds(8), "экран beta-теста для пользователя не открылся");
            fake.EnqueueCallback(400, 400, "u:beta:on", 906);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 400 && (c.Text ?? "").Contains("добавлены в beta-тест") && c.ReplyMarkupHasCallback("u:beta:off"), TimeSpan.FromSeconds(8), "пользователь не смог сам добавиться в beta-тест");
            Assert(users.IsBetaTester(400), "Борис не добавлен в beta-тест через своё меню");
            fake.EnqueueCallback(400, 400, "u:beta:off", 907);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 400 && (c.Text ?? "").Contains("больше не участвуете") && c.ReplyMarkupHasCallback("u:beta:on"), TimeSpan.FromSeconds(8), "пользователь не смог сам убрать себя из beta-теста");
            Assert(!users.IsBetaTester(400), "Борис не убран из beta-теста через своё меню");
            int borisBetaOnCount = CountCalls(fake, c => c.Method == "editMessageText" && c.ChatId == 400 && (c.Text ?? "").Contains("добавлены в beta-тест"));
            fake.EnqueueCallback(400, 400, "u:beta:on", 908);
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "editMessageText" && c.ChatId == 400 && (c.Text ?? "").Contains("добавлены в beta-тест")) > borisBetaOnCount && users.IsBetaTester(400), TimeSpan.FromSeconds(8), "повторное добавление Бориса в beta-тест не сработало");

            // Новый пользователь, добавленный уже после запуска бота, сразу получает уведомления (списки читаются актуальные).
            users.AddManual(600, "Гость", "", "guest");

            // Экран настроек бота: кнопка «Техническое обслуживание» и выбор срока.
            fake.EnqueueCallback(100, 100, "settings", 910);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Уведомления Telegram") && c.ReplyMarkupHasCallback("mnt") && c.ReplyMarkupHasButtonText("Техническое обслуживание: ❌ выкл"), TimeSpan.FromSeconds(8), "в настройках бота нет кнопки технического обслуживания");
            fake.EnqueueCallback(100, 100, "mnt", 911);
            TelegramCall mntScreen = await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Статус: ❌ выключено") && c.ReplyMarkupHasCallback("mnt:start:1h") && c.ReplyMarkupHasCallback("mnt:start:1m") && c.ReplyMarkupHasCallback("mnt:custom"), TimeSpan.FromSeconds(8), "экран обслуживания не показывает варианты времени");
            Assert(mntScreen.ReplyMarkupHasCallback("mnt:start:5m") && mntScreen.ReplyMarkupHasCallback("mnt:start:30m") && mntScreen.ReplyMarkupHasCallback("mnt:start:1d"), "нет пресетов времени обслуживания");
            Assert(mntScreen.ReplyMarkupHasCallback("mnt:note") && mntScreen.Text!.Contains("все пользователи") && mntScreen.Text.Contains("beta-тестеры"), "экран обслуживания не показывает подробности для пользователей и beta-тестеров");

            // Сообщение к техническому обслуживанию задаётся кнопкой и попадает в уведомление и статус.
            fake.EnqueueCallback(100, 100, "mnt:note", 912);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Сообщение к техническому обслуживанию") && c.ReplyMarkupHasCallback("mnt"), TimeSpan.FromSeconds(8), "кнопка сообщения обслуживания не открыла ввод");
            fake.EnqueueMessage(100, 100, "Обновляем ядро сервера, заходите после окончания.");
            TelegramCall mntNoteSaved = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Статус: ❌ выключено") && (c.Text ?? "").Contains("Обновляем ядро сервера, заходите после окончания.") && (c.Text ?? "").Contains("Сообщение к техническому обслуживанию сохранено"), TimeSpan.FromSeconds(8), "сообщение обслуживания не сохранилось");
            Assert(bot.MaintenanceMessage.Contains("Обновляем ядро сервера") && env.Settings.Settings.Telegram.MaintenanceMessage.Contains("Обновляем ядро сервера"), "сообщение обслуживания не сохранено в настройках");

            fake.EnqueueCallback(100, 100, "mnt:start:1h", 913);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Статус: ✅ включено") && (c.Text ?? "").Contains("получили: <b>6</b> из 6") && (c.Text ?? "").Contains("Обновляем ядро сервера"), TimeSpan.FromSeconds(10), "обслуживание не включилось кнопкой (уведомление должны получить все 6 пользователей)");
            Assert(bot.IsMaintenanceActive && env.Settings.Settings.Telegram.MaintenanceEnabled, "состояние обслуживания не сохранено");
            Assert(env.Settings.Settings.Telegram.MaintenanceUntil is DateTimeOffset until && until > DateTimeOffset.Now.AddMinutes(50) && until < DateTimeOffset.Now.AddMinutes(70), "неверное время окончания обслуживания");

            // Уведомление с временем и сообщением о начале обслуживания получили ВСЕ пользователи: админы, beta и обычные.
            long[] allUsers = [100, 200, 300, 400, 500, 600];
            await WaitUntilAsync(() => allUsers.All(id => fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == id && (c.Text ?? "").Contains("Сервер закрыт на техническое обслуживание") && (c.Text ?? "").Contains("Планируемое время") && (c.Text ?? "").Contains("Окончание примерно в") && (c.Text ?? "").Contains("Обновляем ядро сервера"))), TimeSpan.FromSeconds(10), "не все пользователи получили уведомление о начале обслуживания с временем и сообщением");

            // Время и сообщение обслуживания видны обычному пользователю и в /status.
            fake.EnqueueMessage(200, 200, "/status", "Иван", "", "ivan");
            TelegramCall userStatusMaint = await WaitForCallAsync(fake, c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("Техническое обслуживание") && (c.Text ?? "").Contains("Обновляем ядро сервера") && (c.Text ?? "").Contains("до "), TimeSpan.FromSeconds(8), "обычный пользователь не видит время и сообщение обслуживания в /status");
            Assert(!userStatusMaint.Text!.Contains("Локальная сеть"), "обычный пользователь не должен видеть локальную сеть");

            // Во время обслуживания служебные рассылки получают администраторы (включая нового) и beta-тестеры, обычные пользователи — нет.
            int delivered = await bot.BroadcastToAllAsync("Служебное напоминание во время обслуживания");
            Assert(delivered == 4, "во время обслуживания рассылка должна уходить 2 администраторам и 2 beta-тестерам (4), а ушла " + delivered);
            Assert(new long[] { 100, 500, 300, 400 }.All(id => fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == id && (c.Text ?? "").Contains("Служебное напоминание"))), "администраторы и beta-тестеры не получили напоминание во время обслуживания");
            Assert(!fake.Calls.Any(c => c.Method == "sendMessage" && (c.ChatId == 200 || c.ChatId == 600) && (c.Text ?? "").Contains("Служебное напоминание")), "во время обслуживания напоминание не должно приходить обычным пользователям");

            // Досрочное завершение обслуживания кнопкой: уведомление о завершении снова получают все пользователи.
            fake.EnqueueCallback(100, 100, "mnt:stop", 914);
            await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Статус: ❌ выключено") && (c.Text ?? "").Contains("Техническое обслуживание завершено"), TimeSpan.FromSeconds(10), "обслуживание не завершилось кнопкой");
            Assert(!bot.IsMaintenanceActive && !env.Settings.Settings.Telegram.MaintenanceEnabled, "обслуживание не выключено в настройках");
            await WaitUntilAsync(() => allUsers.All(id => fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == id && (c.Text ?? "").Contains("Техническое обслуживание завершено") && (c.Text ?? "").Contains("Фактическое завершение") && (c.Text ?? "").Contains("Длительность"))), TimeSpan.FromSeconds(10), "не все пользователи получили уведомление о завершении обслуживания с временем и длительностью");

            // После обслуживания обычные рассылки снова доходят до всех, включая нового пользователя.
            int deliveredAfter = await bot.BroadcastToAllAsync("Обычное напоминание после обслуживания");
            Assert(deliveredAfter == 6, "после обслуживания рассылка должна дойти до 6 получателей, а дошла до " + deliveredAfter);
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 600 && (c.Text ?? "").Contains("Обычное напоминание после обслуживания")), "новый пользователь не получил обычное уведомление");
            Assert(fake.Calls.Any(c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("Обычное напоминание после обслуживания")), "получатель уведомлений не получил обычное напоминание");

            // Автоматическое завершение по истечении времени (таймер проверяет состояние каждую секунду).
            TelegramSettings live = env.Settings.Settings.Telegram;
            live.MaintenanceEnabled = true;
            live.MaintenanceStartedAt = DateTimeOffset.Now.AddMinutes(-1);
            live.MaintenanceUntil = DateTimeOffset.Now.AddSeconds(1);
            env.Settings.Save(env.Settings.Settings);
            Assert(bot.IsMaintenanceActive, "обслуживание должно быть активно до истечения времени");
            int endedAdminBefore = CountCalls(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Техническое обслуживание завершено"));
            int endedUserBefore = CountCalls(fake, c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("Техническое обслуживание завершено"));
            await WaitUntilAsync(() => !bot.IsMaintenanceActive && !env.Settings.Settings.Telegram.MaintenanceEnabled && env.Settings.Settings.Telegram.MaintenanceUntil == null, TimeSpan.FromSeconds(10), "обслуживание не завершилось автоматически по времени");
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Техническое обслуживание завершено")) > endedAdminBefore, TimeSpan.FromSeconds(10), "после авто-завершения не отправлено уведомление администратору");
            await WaitUntilAsync(() => CountCalls(fake, c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("Техническое обслуживание завершено")) > endedUserBefore, TimeSpan.FromSeconds(10), "после авто-завершения обычный пользователь не получил уведомление");

            // Команда /maintenance 1h и /maintenance off.
            fake.EnqueueMessage(100, 100, "/maintenance 1h");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Статус: ✅ включено") && (c.Text ?? "").Contains("Техническое обслуживание включено до"), TimeSpan.FromSeconds(10), "/maintenance 1h не включил обслуживание");
            Assert(bot.IsMaintenanceActive, "после /maintenance 1h обслуживание не активно");
            fake.EnqueueMessage(100, 100, "/maintenance off");
            await WaitForCallAsync(fake, c => IsAdminMessage(c, "Статус: ❌ выключено") && (c.Text ?? "").Contains("Техническое обслуживание завершено"), TimeSpan.FromSeconds(10), "/maintenance off не выключил обслуживание");
            Assert(!bot.IsMaintenanceActive, "после /maintenance off обслуживание всё ещё активно");
        }
        finally
        {
            try { await bot.StopAsync(); } catch { }
        }
    }

    private static async Task CreateFakeMinecraftJarAsync(string javaPath, string serverDirectory)
    {
        string buildDir = Path.Combine(Path.GetDirectoryName(serverDirectory)!, "fake-mc-build");
        string classesDir = Path.Combine(buildDir, "classes");
        Directory.CreateDirectory(classesDir);
        string sourcePath = Path.Combine(buildDir, "FakeMc.java");
        await File.WriteAllTextAsync(sourcePath, """
            import java.io.*;

            public class FakeMc {
                public static void main(String[] args) throws Exception {
                    System.out.println("Starting fake minecraft server");
                    System.out.println("Done (0.123s)! For help, type \"help\"");
                    System.out.flush();
                    BufferedReader reader = new BufferedReader(new InputStreamReader(System.in));
                    String line;
                    while ((line = reader.readLine()) != null) {
                        line = line.trim();
                        if (line.equalsIgnoreCase("stop")) {
                            System.out.println("Stopping the server");
                            System.out.flush();
                            break;
                        } else if (line.equalsIgnoreCase("list")) {
                            System.out.println("There are 0 of a max of 20 players online:");
                        } else if (line.equalsIgnoreCase("fakejoin")) {
                            System.out.println("Steve joined the game");
                        } else if (line.equalsIgnoreCase("fakeleave")) {
                            System.out.println("Steve left the game");
                        } else if (line.equalsIgnoreCase("fakehelp")) {
                            System.out.println("[Server thread/INFO]: /list Показать игроков онлайн");
                            System.out.println("[Server thread/INFO]: /say <текст> Отправить сообщение в чат");
                        } else if (line.equalsIgnoreCase("fakeadmin")) {
                            System.out.println("[CraftHost:AdminMessage] Steve|Привет админам");
                        } else if (line.equalsIgnoreCase("fakeadmin2")) {
                            System.out.println("[CraftHost:AdminMessage] Alex|Второе сообщение");
                        } else if (line.startsWith("tellraw @a ")) {
                            String json = line.substring("tellraw @a ".length());
                            StringBuilder sb = new StringBuilder();
                            java.util.regex.Matcher m = java.util.regex.Pattern.compile("\"text\":\"((?:[^\"\\\\]|\\\\.)*)\"").matcher(json);
                            while (m.find()) sb.append(m.group(1).replace("\\\"", "\"").replace("\\\\", "\\"));
                            System.out.println(sb.toString());
                        } else if (line.startsWith("say ")) {
                            System.out.println("[Server] " + line.substring(4));
                        } else {
                            System.out.println("CMD:" + line);
                        }
                        System.out.flush();
                    }
                    System.out.println("Server stopped");
                }
            }
            """, new UTF8Encoding(false));

        await RunJavaToolAsync(javaPath, "-m", "jdk.compiler/com.sun.tools.javac.Main", "-d", classesDir, sourcePath);
        string jarPath = Path.Combine(serverDirectory, "fake-server.jar");
        await RunJavaToolAsync(javaPath, "-m", "jdk.jartool/sun.tools.jar.Main", "--create", "--file", jarPath, "--main-class", "FakeMc", "-C", classesDir, "FakeMc.class");
        Assert(File.Exists(jarPath), "fake-server.jar не создан");
    }

    private static async Task RunJavaToolAsync(string javaPath, params string[] arguments)
    {
        var psi = new ProcessStartInfo(javaPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in arguments) psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить Java-инструмент");
        Task<string> outTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string output = await outTask + await errTask;
        if (process.ExitCode != 0) throw new InvalidOperationException($"Java-инструмент завершился с кодом {process.ExitCode}: {output}");
    }

    private static bool IsAdminMessage(TelegramCall call, string contains)
    {
        return call.Method == "sendMessage" && call.ChatId == 100 && (call.Text ?? "").Contains(contains, StringComparison.OrdinalIgnoreCase);
    }

    private static int CountCalls(FakeTelegramApi api, Func<TelegramCall, bool> predicate) => api.Calls.Count(predicate);

    private static async Task<TelegramCall> WaitForCallAsync(FakeTelegramApi api, Func<TelegramCall, bool> predicate, TimeSpan timeout, string error)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            TelegramCall? found = api.Calls.LastOrDefault(predicate);
            if (found != null) return found;
            await Task.Delay(50);
        }
        string tail = string.Join(" | ", api.Calls.TakeLast(8).Select(c => $"{c.Method}:{(c.Text ?? c.RawBody).Replace("\n", " ")}"));
        throw new TimeoutException(error + " || последние вызовы: " + tail);
    }

    private static async Task TestCoreVersionLists()
    {
        var service = new CoreDownloadService();
        foreach (DownloadCore core in Enum.GetValues<DownloadCore>())
        {
            IReadOnlyList<string> versions = await service.GetVersionsAsync(core);
            Assert(versions.Count > 0, $"{core}: empty list");
            Assert(versions.Contains("1.20.1"), $"{core}: 1.20.1 missing");
            Console.WriteLine($"       {core}: {versions.Count} версий, последняя {versions[0]}");
        }
    }

    private static async Task TestCoreDownloads()
    {
        using var temp = new TempDir();
        var service = new CoreDownloadService();
        foreach (DownloadCore core in new[] { DownloadCore.Vanilla, DownloadCore.Purpur, DownloadCore.Fabric })
        {
            string dir = Path.Combine(temp.Path, core.ToString());
            CoreDownloadResult result = await service.DownloadAsync(core, "1.20.1", dir);
            string path = Path.Combine(dir, result.FileName);
            Assert(File.Exists(path), $"{core}: файл не создан");
            Assert(new FileInfo(path).Length > 10_000, $"{core}: подозрительно маленький файл");
            byte[] header = new byte[2];
            await using (FileStream fs = File.OpenRead(path)) await fs.ReadExactlyAsync(header);
            Assert(header[0] == (byte)'P' && header[1] == (byte)'K', $"{core}: файл не является JAR/ZIP");
            Console.WriteLine($"       {core}: {result.FileName} ({result.SizeBytes / 1024} КБ)");
        }
    }

    private static async Task TestRealPaperServer()
    {
        using var temp = new TempDir();
        var env = CreateManagerEnvironment(temp, out string serverDir, out int port);
        JavaInfo? java17 = (await new JavaLocator().DiscoverAsync()).FirstOrDefault(j => j.Major == 17);
        Assert(java17 != null, "Java 17 не найдена для Paper 1.20.1");
        Console.WriteLine($"       Java: {java17!.Path}");

        var settings = env.Settings.Settings.Server;
        settings.ServerDirectory = serverDir;
        settings.CoreType = ServerCoreType.Paper;
        settings.MinecraftVersion = "1.20.1";
        settings.JavaPath = java17.Path;
        settings.MinMemoryMb = 1024;
        settings.MaxMemoryMb = 2048;
        settings.JvmArguments = "-XX:+UseG1GC";
        settings.ProgramArguments = "nogui";
        settings.Port = port;
        settings.StopTimeoutSeconds = 60;
        settings.BackupBeforeStart = false;
        settings.BackupOnStop = false;
        settings.AutoRestart = false;
        settings.EulaAccepted = true;
        new ServerPropertiesService().WriteFromSettings(settings);

        var download = new CoreDownloadService();
        Console.WriteLine("       Скачиваю Paper 1.20.1 (последняя сборка)…");
        CoreDownloadResult result = await download.DownloadAsync(DownloadCore.Paper, "1.20.1", serverDir,
            new Progress<CoreDownloadProgress>(p => { if (p.Percent >= 100) Console.WriteLine("       " + p.Message); }));
        settings.JarPath = result.FileName;
        env.Settings.Save(env.Settings.Settings);
        Console.WriteLine($"       Ядро: {result.DisplayName} ({result.SizeBytes / 1024 / 1024} МБ)");

        var logs = new ConcurrentQueue<LogEntry>();
        var exits = new ConcurrentQueue<ServerExitEventArgs>();
        using var manager = new ServerManager(env.Settings, env.Paths, env.Log, new BackupService(), new LaunchPlanBuilder());
        manager.LogReceived += e => logs.Enqueue(e);
        manager.ProcessExited += e => exits.Enqueue(e);

        try
        {
            await manager.StartAsync(eulaAccepted: true);
            await WaitUntilAsync(() => manager.Status is ServerStatus.Running or ServerStatus.Crashed, TimeSpan.FromSeconds(240), "Paper не запустился за 240 с");
            if (manager.Status == ServerStatus.Crashed)
            {
                string tail = string.Join("\n", logs.TakeLast(30).Select(l => l.Message));
                throw new Exception("Paper завершился при запуске:\n" + tail);
            }
            Console.WriteLine("       Сервер готов, проверяю ping…");
            ServerPingResult? ping = null;
            await WaitUntilAsync(async () =>
            {
                ping = await new MinecraftPingService().PingAsync("127.0.0.1", port);
                return ping != null;
            }, TimeSpan.FromSeconds(30), "Ping не получил ответ");
            Assert(ping != null && ping.MaxPlayers >= 1, "ping max players");
            Console.WriteLine($"       Ping: {ping!.VersionName}, игроки {ping.OnlinePlayers}/{ping.MaxPlayers}, MOTD «{ping.Motd}»");

            await manager.SendCommandAsync("list");
            await WaitUntilAsync(() => logs.Any(l => l.Message.Contains("players online", StringComparison.OrdinalIgnoreCase) || l.Message.Contains("There are", StringComparison.OrdinalIgnoreCase)), TimeSpan.FromSeconds(15), "нет ответа на команду list");
            await manager.SendCommandAsync("say CraftHost test");
            await WaitUntilAsync(() => logs.Any(l => l.Message.Contains("CraftHost test")), TimeSpan.FromSeconds(10), "say не появился в логе");

            await manager.StopAsync();
            Assert(manager.Status == ServerStatus.Stopped, "Paper не остановился: " + manager.Status);
            await WaitUntilAsync(() => !exits.IsEmpty, TimeSpan.FromSeconds(5), "нет ProcessExited");
            exits.TryPeek(out ServerExitEventArgs? exit);
            Assert(exit != null && exit.WasRequested && exit.ExitCode == 0, $"некорректный выход Paper: {exit?.ExitCode}");
            Assert(File.Exists(Path.Combine(serverDir, "eula.txt")), "eula.txt создан");
            Console.WriteLine($"       Paper корректно остановлен. Строк лога: {logs.Count}");
        }
        finally
        {
            if (manager.Status is ServerStatus.Running or ServerStatus.Starting)
            {
                try { await manager.StopAsync(); } catch { }
            }
        }
    }

    // ------------------------------------------------------------------
    private sealed class ManagerEnvironment
    {
        public required AppPaths Paths { get; init; }
        public required SettingsService Settings { get; init; }
        public required AppLog Log { get; init; }
    }

    private static ManagerEnvironment CreateManagerEnvironment(TempDir temp, out string serverDir, out int port)
    {
        string appData = Path.Combine(temp.Path, "appdata");
        string docs = Path.Combine(temp.Path, "docs");
        serverDir = Path.Combine(temp.Path, "server");
        Directory.CreateDirectory(serverDir);
        var paths = new AppPaths(appData, docs);
        paths.EnsureCreated();
        var settings = new SettingsService(paths);
        settings.Load();
        port = GetFreePort();
        return new ManagerEnvironment { Paths = paths, Settings = settings, Log = new AppLog(paths.AppLogFile) };
    }

    private static void ConfigureScript(SettingsService service, string serverDir, string scriptName, int port)
    {
        ServerSettings s = service.Settings.Server;
        s.ServerDirectory = serverDir;
        s.CoreType = ServerCoreType.Script;
        s.JarPath = scriptName;
        s.ProgramArguments = "";
        s.Port = port;
        s.StopTimeoutSeconds = 10;
        s.BackupBeforeStart = false;
        s.BackupOnStop = false;
        s.AutoRestart = false;
        s.BackupRetentionCount = 5;
        service.Save(service.Settings);
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string error)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        if (!condition()) throw new TimeoutException(error);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string error)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            if (await condition()) return;
            await Task.Delay(250);
        }
        throw new TimeoutException(error);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Assertion failed: " + message);
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        uint v = unchecked((uint)value);
        do
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) b |= 0x80;
            stream.WriteByte(b);
        } while (v != 0);
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, bytes.Length);
        stream.Write(bytes);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; }

        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CraftHostTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
                    return;
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }
        }
    }
}

