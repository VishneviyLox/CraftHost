using System.Text;
using System.Text.Json;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.Tests;

/// <summary>
/// Снимает реальные сообщения и клавиатуры Telegram-бота через FakeTelegramApi
/// и сохраняет их в JSON для последующей отрисовки превью интерфейса.
/// Запуск: CRAFTHOST_CAPTURE_BOT_UI=путь_к_папке dotnet run --project tests\CraftHost.Tests
/// </summary>
internal static class BotUiCapture
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task RunAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        string tempRoot = Path.Combine(Path.GetTempPath(), "CraftHostTests", "ui-" + Guid.NewGuid().ToString("N"));
        string appData = Path.Combine(tempRoot, "appdata");
        string docs = Path.Combine(tempRoot, "docs");
        string serverDir = Path.Combine(tempRoot, "server");
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(docs);
        Directory.CreateDirectory(serverDir);
        try
        {
            var paths = new AppPaths(appData, docs);
            paths.EnsureCreated();
            var settings = new SettingsService(paths);
            settings.Load();
            AppSettings all = settings.Settings;
            all.Server.ServerDirectory = serverDir;
            all.Server.ServerDisplayName = "Мой Minecraft-сервер";
            all.Server.CoreType = ServerCoreType.Paper;
            all.Server.MinecraftVersion = "1.20.1";
            all.Server.Port = 25565;
            all.Server.LevelName = "world";
            all.Server.MaxPlayers = 20;

            TelegramSettings tg = all.Telegram;
            tg.Enabled = true;
            tg.BotToken = "123456:TEST_TOKEN";
            tg.ProxyType = TelegramProxyType.None;
            tg.NotifyStartStop = true;
            tg.NotifyPlayers = true;
            tg.NotifyCrash = true;
            tg.NotifyBackups = true;
            tg.NotifyAutoShutdown = true;
            tg.AdminIds = new List<long>();
            tg.NotificationChatIds = new List<long>();
            settings.Save(all);

            var users = new TelegramUserStore(settings, paths);
            users.AddManual(100, "Алексей", "", "admin", hasContacted: true);
            users.Promote(100);
            users.AddManual(200, "Иван", "", "ivan", hasContacted: true);
            users.AddManual(300, "Алиса", "", "alice", hasContacted: true);
            users.SetBeta(300, true);
            settings.Save(all);

            await using var fake = new FakeTelegramApi("123456:TEST_TOKEN");
            await fake.StartAsync();
            var backup = new BackupService();
            var log = new AppLog(paths.AppLogFile);
            using var manager = new ServerManager(settings, paths, log, backup, new LaunchPlanBuilder());
            using var monitor = new SystemMonitorService(() => manager.ProcessId, () => serverDir);
            using var bot = new TelegramBotService(settings, manager, monitor, backup, new NetworkAddressResolver(), log, fake.ApiBase, bans: null, users: users);
            bot.BotLog += m => Console.WriteLine("[bot] " + m);
            try
            {
                await bot.ApplyAsync(settings.Settings.Telegram);
                await WaitUntilAsync(() => bot.Status == BotStatus.Running, TimeSpan.FromSeconds(10), "бот не подключился");
                bot.SetMaintenanceMessage("Обновляем ядро сервера и модов. Заходите после окончания обслуживания.");

                var screens = new List<Dictionary<string, object?>>();
                async Task Capture(string group, string title, Action enqueue, Func<TelegramCall, bool> waitFor, Func<TelegramCall, bool>? messageFilter = null)
                {
                    int start = fake.Calls.Count;
                    enqueue();
                    try
                    {
                        await WaitUntilAsync(() => fake.Calls.Skip(start).Any(waitFor), TimeSpan.FromSeconds(6), "не дождались ответа для экрана: " + title);
                    }
                    catch (TimeoutException ex)
                    {
                        string tail = string.Join(" | ", fake.Calls.Skip(start).Take(12).Select(c => c.Method + ":" + (c.Text ?? c.RawBody ?? "").Replace("\n", " ")));
                        throw new TimeoutException(ex.Message + " || " + tail);
                    }
                    await Task.Delay(200);
                    List<TelegramCall> calls = fake.Calls.Skip(start).Where(c => c.Method is "sendMessage" or "editMessageText").ToList();
                    TelegramCall? reply = calls.LastOrDefault(c => c.IsPersistentReplyKeyboard);
                    List<TelegramCall> messages = calls.Where(c => !c.IsPersistentReplyKeyboard && !c.RemovesReplyKeyboard && !string.IsNullOrEmpty(c.Text) && (messageFilter?.Invoke(c) ?? true)).ToList();
                    var msgList = new List<Dictionary<string, object?>>();
                    foreach (TelegramCall msg in messages)
                    {
                        msgList.Add(new Dictionary<string, object?>
                        {
                            ["text"] = SanitizePreviewText(msg.Text, tempRoot),
                            ["keyboard"] = ExtractInlineKeyboard(msg)
                        });
                    }
                    screens.Add(new Dictionary<string, object?>
                    {
                        ["group"] = group,
                        ["title"] = title,
                        ["messages"] = msgList,
                        ["replyKeyboard"] = reply != null ? ExtractReplyKeyboard(reply) : null
                    });
                }

                await Capture("A", "Главное меню администратора", () => fake.EnqueueMessage(100, 100, "/start", "Алексей", "", "admin"),
                    c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("CraftHost — панель управления"));
                await Capture("A", "Дополнительные разделы — кнопка «Ещё»", () => fake.EnqueueCallback(100, 100, "more", 1001),
                    c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Дополнительные разделы"));
                await Capture("A", "Карточка игрока", () => fake.EnqueueCallback(100, 100, "pl:v:Steve", 1002),
                    c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Steve") && (c.Text ?? "").Contains("Выберите действие кнопкой"));
                await Capture("A", "Бан игрока — шаг 1: срок", () => fake.EnqueueCallback(100, 100, "pl:a:ban:Steve", 1003),
                    c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Шаг 1 из 2"));
                await Capture("A", "Бан игрока — шаг 2: причина", () => fake.EnqueueCallback(100, 100, "ban:d:7d:Steve", 1004),
                    c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Шаг 2 из 2"));

                await Capture("B", "Пользователи: имена и @username", () => fake.EnqueueMessage(100, 100, "/users", "Алексей", "", "admin"),
                    c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Пользователи бота"));
                await Capture("B", "Карточка пользователя — админ и beta-тест", () => fake.EnqueueCallback(100, 100, "users:u:200", 1005),
                    c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Карточка пользователя") && (c.Text ?? "").Contains("Иван"));
                await Capture("B", "Настройки → Техническое обслуживание", () => fake.EnqueueCallback(100, 100, "mnt", 1006),
                    c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Статус: ❌ выключено"));
                await Capture("B", "Меню обычного пользователя", () => fake.EnqueueMessage(200, 200, "/start", "Иван", "", "ivan"),
                    c => c.Method == "sendMessage" && c.ChatId == 200 && (c.Text ?? "").Contains("CraftHost"));
                await Capture("B", "Beta-тест — обычный пользователь", () => fake.EnqueueCallback(200, 200, "u:beta", 1007),
                    c => c.Method == "editMessageText" && c.ChatId == 200 && (c.Text ?? "").Contains("Beta-тест"));

                await Capture("B", "Уведомление о техническом обслуживании (всем пользователям)", () => fake.EnqueueCallback(100, 100, "mnt:start:1h", 1008),
                    c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Статус: ✅ включено"),
                    c => c.ChatId == 100 && (c.Text ?? "").Contains("Сервер закрыт на техническое обслуживание"));
                await bot.StopMaintenanceAsync();

                var secondServer = new ServerProfile
                {
                    Name = "ТехноМир",
                    IconKind = "CubeOutline",
                    Settings = new ServerSettings { ServerDirectory = Path.Combine(tempRoot, "server-tech"), ServerDisplayName = "ТехноМир", CoreType = ServerCoreType.Forge, MinecraftVersion = "1.20.1", Port = 25590, MaxPlayers = 16 },
                    AllowedTelegramUserIds = new List<long> { 200 },
                    MembersExplicitlyConfigured = true
                };
                if (settings.Settings.Profiles.Count == 0)
                {
                    var firstProfile = new ServerProfile { Name = "Основной сервер", Settings = settings.Settings.Server, AllowedTelegramUserIds = new List<long> { 200 }, MembersExplicitlyConfigured = true };
                    settings.AddProfile(firstProfile, makeActive: true);
                }
                secondServer.AllowedTelegramUserIds = new List<long> { 200 };
                secondServer.MembersExplicitlyConfigured = true;
                settings.AddProfile(secondServer, makeActive: false);
                await Capture("C", "Шаг 1 — выбор из доступных серверов", () => fake.EnqueueCallback(200, 200, "u:srv", 1100),
                    c => c.Method == "editMessageText" && c.ChatId == 200 && (c.Text ?? "").Contains("Ваши серверы"));
                await Capture("C", "Шаг 2 — сервер сохранён за пользователем", () => fake.EnqueueCallback(200, 200, $"u:srv:{secondServer.Id}", 1101),
                    c => c.Method == "editMessageText" && c.ChatId == 200 && (c.Text ?? "").Contains("Открыт сервер"));
                await Capture("C", "Меню — статус и адрес сервера «ТехноМир»", () => fake.EnqueueCallback(200, 200, "u:menu", 1102),
                    c => c.Method == "editMessageText" && c.ChatId == 200 && (c.Text ?? "").Contains("ТехноМир") && c.ReplyMarkupHasCallback("u:pack"));
                await Capture("C", "Раздел «Сборка» — скачать ZIP одним нажатием", () => fake.EnqueueCallback(200, 200, "u:pack", 1103),
                    c => c.Method == "editMessageText" && c.ChatId == 200 && (c.Text ?? "").Contains("Сборка сервера") && c.ReplyMarkupHasCallback("u:pack:send"));

                string jsonPath = Path.Combine(outputDirectory, "bot_ui_capture.json");
                await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(new { screens }, JsonOptions), new UTF8Encoding(false));
                Console.WriteLine("Captured bot UI: " + jsonPath);

                var groupC = screens.Where(s => Equals(s["group"], "C")).TakeLast(4).ToList();
                RenderBotPhonesPng(Path.Combine(outputDirectory, "bot_ui_servers_2.0.png"), groupC);
            }
            finally
            {
                try { await bot.StopAsync(); } catch { }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void RenderBotPhonesPng(string pngPath, List<Dictionary<string, object?>> groupC)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                _ = new System.Windows.Application();
                var root = new System.Windows.Controls.Canvas { Width = 1080, Height = 1680, Background = Brush("#0B141B") };
                AddText(root, "CraftHost 2.0 — выбор сервера и выдача сборки", 40, 34, 24, "#F2F6FA", bold: true);
                AddText(root, "Ответы Telegram-бота на тестовом Bot API. Все IP-адреса и пути в превью — демонстрационные.", 40, 70, 13, "#7F93A6");
                string[] captions =
                {
                    "Шаг 1 — выбор из доступных серверов",
                    "Шаг 2 — сервер сохранён за пользователем",
                    "Меню — статус и адрес сервера «ТехноМир»",
                    "Раздел «Сборка» — скачать ZIP одним нажатием"
                };
                for (int i = 0; i < groupC.Count && i < 4; i++)
                {
                    double x = i % 2 == 0 ? 64 : 566;
                    double y = i / 2 == 0 ? 132 : 890;
                    AddText(root, i < captions.Length ? captions[i] : "", x, y - 28, 15, "#6EE7B7", bold: true);
                    root.Children.Add(BuildPhoneCard(groupC[i], x, y));
                }
                AddText(root, "CraftHost 2.0 · участники и администраторы получают разные права, а уведомления — строго по спискам серверов", 210, 1624, 12, "#7F93A6");
                root.Measure(new System.Windows.Size(1080, 1680));
                root.Arrange(new System.Windows.Rect(0, 0, 1080, 1680));
                root.UpdateLayout();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                root.UpdateLayout();
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(1080, 1680, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(root);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using (var fs = File.Create(pngPath)) enc.Save(fs);
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException("Не удалось отрисовать превью бота", error);
        Console.WriteLine("Rendered bot preview PNG: " + pngPath);
    }

    private static System.Windows.Media.Brush Brush(string hex) =>
        new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

    private static void AddText(System.Windows.Controls.Canvas canvas, string text, double x, double y, double size, string color, bool bold = false)
    {
        var tb = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = size,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            Foreground = Brush(color),
            FontWeight = bold ? System.Windows.FontWeights.SemiBold : System.Windows.FontWeights.Normal
        };
        System.Windows.Controls.Canvas.SetLeft(tb, x);
        System.Windows.Controls.Canvas.SetTop(tb, y);
        canvas.Children.Add(tb);
    }

    private static System.Windows.FrameworkElement BuildPhoneCard(Dictionary<string, object?> screen, double x, double y)
    {
        var frame = new System.Windows.Controls.Border
        {
            Width = 450,
            Height = 706,
            CornerRadius = new System.Windows.CornerRadius(28),
            Background = Brush("#0E1621"),
            BorderBrush = Brush("#243443"),
            BorderThickness = new System.Windows.Thickness(1),
            Padding = new System.Windows.Thickness(0),
            ClipToBounds = true
        };
        System.Windows.Controls.Canvas.SetLeft(frame, x);
        System.Windows.Controls.Canvas.SetTop(frame, y);

        var outer = new System.Windows.Controls.StackPanel();
        var header = new System.Windows.Controls.Border { Background = Brush("#172533"), Padding = new System.Windows.Thickness(18, 12, 18, 12) };
        var hp = new System.Windows.Controls.StackPanel();
        hp.Children.Add(new System.Windows.Controls.TextBlock { Text = "9:41", FontSize = 10.5, Foreground = Brush("#9BB0C4"), Margin = new System.Windows.Thickness(0, 0, 0, 8) });
        var titleRow = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        titleRow.Children.Add(new System.Windows.Controls.Border
        {
            Width = 34, Height = 34, CornerRadius = new System.Windows.CornerRadius(17), Background = Brush("#10B981"), Margin = new System.Windows.Thickness(0, 0, 10, 0),
            Child = new System.Windows.Controls.TextBlock { Text = "C", Foreground = System.Windows.Media.Brushes.White, FontWeight = System.Windows.FontWeights.Bold, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Center }
        });
        var tstack = new System.Windows.Controls.StackPanel();
        tstack.Children.Add(new System.Windows.Controls.TextBlock { Text = "CraftHost", FontWeight = System.Windows.FontWeights.SemiBold, FontSize = 14, Foreground = System.Windows.Media.Brushes.White });
        tstack.Children.Add(new System.Windows.Controls.TextBlock { Text = "бот · демо-аккаунт", FontSize = 10.5, Foreground = Brush("#6EE7B7") });
        titleRow.Children.Add(tstack);
        hp.Children.Add(titleRow);
        header.Child = hp;
        outer.Children.Add(header);

        var body = new System.Windows.Controls.StackPanel { Margin = new System.Windows.Thickness(14, 14, 14, 10) };
        if (screen["messages"] is List<Dictionary<string, object?>> messages)
        {
            foreach (var msg in messages.TakeLast(2))
            {
                var bubble = new System.Windows.Controls.Border { Background = Brush("#1F2C3A"), CornerRadius = new System.Windows.CornerRadius(12), Padding = new System.Windows.Thickness(14, 11, 14, 12), Margin = new System.Windows.Thickness(0, 0, 0, 8) };
                bubble.Child = new System.Windows.Controls.TextBlock
                {
                    Text = System.Text.RegularExpressions.Regex.Replace(msg["text"] as string ?? "", "<[^>]+>", ""),
                    FontSize = 13,
                    LineHeight = 19,
                    TextWrapping = System.Windows.TextWrapping.Wrap,
                    Foreground = Brush("#E8EEF4"),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI")
                };
                body.Children.Add(bubble);
                if (msg["keyboard"] is List<List<Dictionary<string, string>>> rows)
                {
                    foreach (var row in rows.Take(6))
                    {
                        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = Math.Max(1, row.Count), Margin = new System.Windows.Thickness(0, 0, 0, 6) };
                        foreach (var btn in row)
                        {
                            grid.Children.Add(new System.Windows.Controls.Border
                            {
                                Background = Brush("#2A3947"),
                                CornerRadius = new System.Windows.CornerRadius(7),
                                Margin = new System.Windows.Thickness(3, 0, 3, 0),
                                Padding = new System.Windows.Thickness(6, 9, 6, 9),
                                Child = new System.Windows.Controls.TextBlock { Text = btn.TryGetValue("text", out string? bt) ? bt : "", FontSize = 11.5, TextAlignment = System.Windows.TextAlignment.Center, TextWrapping = System.Windows.TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.White }
                            });
                        }
                        body.Children.Add(grid);
                    }
                }
            }
        }
        outer.Children.Add(body);
        frame.Child = outer;
        return frame;
    }

    private static string SanitizePreviewText(string? text, string tempRoot)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        string result = text.Replace(tempRoot, @"C:\Servers\Demo", StringComparison.OrdinalIgnoreCase)
                            .Replace(tempRoot.Replace("\\", "/"), "C:/Servers/Demo", StringComparison.OrdinalIgnoreCase);
        // Подменяем реальные сетевые адреса машины на документальный TEST-NET-2 (RFC 5737), чтобы IP не попадали в превью.
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\b(?!0\.0\.0\.0|127\.0\.0\.1)\d{1,3}(?:\.\d{1,3}){3}\b", "198.51.100.42");
        return result;
    }

    private static List<List<Dictionary<string, string>>>? ExtractInlineKeyboard(TelegramCall call)
    {
        if (call.Body.ValueKind != JsonValueKind.Object || !call.Body.TryGetProperty("reply_markup", out JsonElement markup) || markup.ValueKind != JsonValueKind.Object) return null;
        if (!markup.TryGetProperty("inline_keyboard", out JsonElement rows) || rows.ValueKind != JsonValueKind.Array) return null;
        var result = new List<List<Dictionary<string, string>>>();
        foreach (JsonElement row in rows.EnumerateArray())
        {
            var buttons = new List<Dictionary<string, string>>();
            foreach (JsonElement button in row.EnumerateArray())
            {
                var item = new Dictionary<string, string> { ["text"] = button.TryGetProperty("text", out JsonElement t) ? t.GetString() ?? "" : "" };
                if (button.TryGetProperty("callback_data", out JsonElement d)) item["data"] = d.GetString() ?? "";
                if (button.TryGetProperty("url", out JsonElement u)) item["url"] = u.GetString() ?? "";
                buttons.Add(item);
            }
            if (buttons.Count > 0) result.Add(buttons);
        }
        return result;
    }

    private static List<List<string>>? ExtractReplyKeyboard(TelegramCall call)
    {
        if (call.Body.ValueKind != JsonValueKind.Object || !call.Body.TryGetProperty("reply_markup", out JsonElement markup) || markup.ValueKind != JsonValueKind.Object) return null;
        if (!markup.TryGetProperty("keyboard", out JsonElement rows) || rows.ValueKind != JsonValueKind.Array) return null;
        var result = new List<List<string>>();
        foreach (JsonElement row in rows.EnumerateArray())
        {
            var buttons = new List<string>();
            foreach (JsonElement b in row.EnumerateArray())
                if (b.ValueKind == JsonValueKind.String) buttons.Add(b.GetString() ?? "");
            if (buttons.Count > 0) result.Add(buttons);
        }
        return result;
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
}
