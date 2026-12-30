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
                            ["text"] = msg.Text,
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

                string jsonPath = Path.Combine(outputDirectory, "bot_ui_capture.json");
                await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(new { screens }, JsonOptions), new UTF8Encoding(false));
                Console.WriteLine("Captured bot UI: " + jsonPath);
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
