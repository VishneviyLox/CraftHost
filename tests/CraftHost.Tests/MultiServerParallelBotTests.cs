using System.Diagnostics;
using System.Text.Json;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.Tests;

/// <summary>Два одновременно запущенных сервера: админский target/say не перепутывается, уведомления строго по спискам участников.</summary>
public static class MultiServerParallelBotTests
{
    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "crafthost-parallel-bot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        JavaInfo java = (await new JavaLocator().DiscoverAsync()).FirstOrDefault(j => j.Major == 17)
            ?? throw new InvalidOperationException("Для интеграционного теста нужна Java 17.");

        try
        {
            var paths = new AppPaths(Path.Combine(root, "appdata"), Path.Combine(root, "docs"));
            paths.EnsureCreated();
            var settings = new SettingsService(paths);
            settings.Load();

            string dirA = Path.Combine(root, "srv-alpha");
            string dirB = Path.Combine(root, "srv-beta");
            await CreateFakeMcJarAsync(java.Path, dirA);
            Directory.CreateDirectory(dirB);
            File.Copy(Path.Combine(dirA, "server.jar"), Path.Combine(dirB, "server.jar"));

            var a = new ServerProfile
            {
                Name = "Альфа Мир",
                Settings = new ServerSettings { ServerDirectory = dirA, ServerDisplayName = "Альфа Мир", CoreType = ServerCoreType.Vanilla, MinecraftVersion = "1.20.1", JarPath = "server.jar", JavaPath = java.Path, Port = FreePort(), MaxMemoryMb = 1024, EulaAccepted = true, AutoRestart = false, StopTimeoutSeconds = 15 },
                AllowedTelegramUserIds = new List<long> { 201, 202 },
                MembersExplicitlyConfigured = true
            };
            var b = new ServerProfile
            {
                Name = "Бета Мир",
                Settings = new ServerSettings { ServerDirectory = dirB, ServerDisplayName = "Бета Мир", CoreType = ServerCoreType.Vanilla, MinecraftVersion = "1.20.1", JarPath = "server.jar", JavaPath = java.Path, Port = FreePort(), MaxMemoryMb = 1024, EulaAccepted = true, AutoRestart = false, StopTimeoutSeconds = 15 },
                AllowedTelegramUserIds = new List<long> { 200, 202 },
                MembersExplicitlyConfigured = true
            };
            settings.AddProfile(a, makeActive: true);
            settings.AddProfile(b, makeActive: false);
            TelegramSettings tg = settings.Settings.Telegram;
            tg.Enabled = true; tg.BotToken = "123456:TEST_TOKEN"; tg.AdminIds = new List<long> { 100 };
            tg.NotifyStartStop = true; tg.NotifyCrash = true; tg.NotifyPlayers = false; tg.MaintenanceEnabled = false; tg.ProxyType = TelegramProxyType.None;
            settings.Save(settings.Settings);

            await using var fake = new FakeTelegramApi("123456:TEST_TOKEN");
            await fake.StartAsync();
            var log = new AppLog(paths.AppLogFile);
            var backup = new BackupService();
            using var primary = new ServerManager(settings, paths, log, backup, new LaunchPlanBuilder());
            using var runtimes = new ServerRuntimeRegistry(settings, paths, log, backup, new LaunchPlanBuilder(), primary);
            using var monitor = new SystemMonitorService(() => primary.ProcessId, () => settings.Settings.Server.ServerDirectory);
            var users = new TelegramUserStore(settings, paths);
            users.AddManual(200, "ТолькоБета", "", "only_b", hasContacted: true);
            users.AddManual(201, "ТолькоАльфа", "", "only_a", hasContacted: true);
            users.AddManual(202, "НаОба", "", "both", hasContacted: true);
            using var bot = new TelegramBotService(settings, primary, monitor, backup, new NetworkAddressResolver(), log, fake.ApiBase, users: users, runtimes: runtimes);
            ServerManager secondary = runtimes.GetManager(b.Id);
            try
            {
                await bot.ApplyAsync(settings.Settings.Telegram);
                await WaitUntilAsync(() => bot.Status == BotStatus.Running, TimeSpan.FromSeconds(10), "бот не поднялся");
                await Task.WhenAll(primary.StartAsync(eulaAccepted: true), secondary.StartAsync(eulaAccepted: true));
                await WaitUntilAsync(() => primary.Status == ServerStatus.Running && secondary.Status == ServerStatus.Running, TimeSpan.FromSeconds(20), "оба сервера не дошли до Running");

                // 1. Админ выбирает сервер B -> должен попасть в АДМИНСКОЕ меню с кнопкой «В игру».
                fake.EnqueueCallback(100, 100, $"u:srv:{b.Id}", 2001);
                TelegramCall adminMenu = await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("✅ Выбран сервер"), TimeSpan.FromSeconds(8), "админ не вернулся в админское меню");
                Assert(adminMenu.ReplyMarkupHasCallback("say") && !adminMenu.ReplyMarkupHasCallback("u:menu"), "админское меню потеряло кнопку say или уводит в u:menu");

                // 2. Сообщение админа уходит именно на сервер B, хотя в приложении открыт/активен сервер A.
                fake.EnqueueCallback(100, 100, "say", 2002);
                await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && (c.Text ?? "").Contains("Бета Мир") && (c.Text ?? "").Contains("Сообщение в игру"), TimeSpan.FromSeconds(8), "prompt say не показал целевой сервер B");
                int callsBeforeSayText = fake.Calls.Count;
                fake.EnqueueMessage(100, 100, "СекретноеСообщениеБета");
                await WaitUntilAsync(() => fake.Calls.Skip(callsBeforeSayText).Any(c => c.Method == "sendMessage" && c.ChatId == 100 && (c.Text ?? "").Contains("Сообщение отправлено")), TimeSpan.FromSeconds(8), "новое сообщение не подтверждено");
                await WaitUntilAsync(() => secondary.GetRecentLogLines(400).Any(l => l.Contains("СекретноеСообщениеБета")), TimeSpan.FromSeconds(8),
                    "сообщение не пришло в консоль сервера B. Последние строки B: " + string.Join(" | ", secondary.GetRecentLogLines(15)) +
                    " // строки A: " + string.Join(" | ", primary.GetRecentLogLines(15)));
                Assert(!primary.GetRecentLogLines(400).Any(l => l.Contains("СекретноеСообщениеБета")), "сообщение для B утекло в сервер A");

                // 3. Остановка A ИЗ ПРИЛОЖЕНИЯ (при том, что в боте админ выбрал B) — приходит админу и участникам A, не игроку только B.
                int s200A = CountStop(fake, 200, "Альфа Мир"), s201A = CountStop(fake, 201, "Альфа Мир"), s202A = CountStop(fake, 202, "Альфа Мир"), adminA = CountStop(fake, 100, "Альфа Мир");
                await primary.StopAsync();
                await WaitUntilAsync(() => CountStop(fake, 100, "Альфа Мир") > adminA, TimeSpan.FromSeconds(12), "уведомление об остановке A не пришло админу (он открывал B)");
                await WaitUntilAsync(() => CountStop(fake, 201, "Альфа Мир") > s201A && CountStop(fake, 202, "Альфа Мир") > s202A, TimeSpan.FromSeconds(10), "участники A не получили остановку A");
                Assert(CountStop(fake, 200, "Альфа Мир") == s200A, "игрок только сервера B получил уведомление об остановке A");

                // 4. Запускаем A снова и останавливаем B явной адресной кнопкой B — A продолжает работать.
                await primary.StartAsync(eulaAccepted: true);
                await WaitUntilAsync(() => primary.Status == ServerStatus.Running, TimeSpan.FromSeconds(20), "сервер A не перезапустился");
                fake.EnqueueCallback(100, 100, $"stop:{b.Id}", 2003);
                await WaitForCallAsync(fake, c => c.Method == "editMessageText" && c.ChatId == 100 && c.ReplyMarkupHasCallback($"stop_yes:{b.Id}"), TimeSpan.FromSeconds(8), "подтверждение остановки B не содержит ID B");
                int s200B = CountStop(fake, 200, "Бета Мир"), s201B = CountStop(fake, 201, "Бета Мир"), s202B = CountStop(fake, 202, "Бета Мир");
                fake.EnqueueCallback(100, 100, $"stop_yes:{b.Id}", 2004);
                await WaitUntilAsync(() => secondary.Status == ServerStatus.Stopped, TimeSpan.FromSeconds(20), "сервер B не остановился адресной кнопкой");
                Assert(primary.Status == ServerStatus.Running, "при остановке сервера B пострадал работающий сервер A");
                await WaitUntilAsync(() => CountStop(fake, 200, "Бета Мир") > s200B && CountStop(fake, 202, "Бета Мир") > s202B, TimeSpan.FromSeconds(12), "участники B не получили остановку B");
                Assert(CountStop(fake, 201, "Бета Мир") == s201B, "участник только A получил уведомление об остановке B");
            }
            finally
            {
                try { if (secondary.Status is ServerStatus.Running or ServerStatus.Starting) await secondary.StopAsync(); } catch { }
                try { if (primary.Status is ServerStatus.Running or ServerStatus.Starting) await primary.StopAsync(); } catch { }
                try { await bot.StopAsync(); } catch { }
            }
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static void Assert(bool cond, string message) { if (!cond) throw new InvalidOperationException("Assertion failed: " + message); }

    private static int CountStop(FakeTelegramApi fake, long chat, string serverName) =>
        fake.Calls.Count(c => c.Method == "sendMessage" && c.ChatId == chat && (c.Text ?? "").Contains("Сервер остановлен") && (c.Text ?? "").Contains(serverName));

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start(); int p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    private static async Task<TelegramCall> WaitForCallAsync(FakeTelegramApi api, Func<TelegramCall, bool> predicate, TimeSpan timeout, string error)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            TelegramCall? found = api.Calls.LastOrDefault(predicate);
            if (found != null) return found;
            await Task.Delay(50);
        }
        throw new TimeoutException(error);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string error)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end) { if (condition()) return; await Task.Delay(100); }
        throw new TimeoutException(error);
    }

    private static async Task CreateFakeMcJarAsync(string javaPath, string serverDirectory)
    {
        string buildDir = serverDirectory + "-build";
        string classes = Path.Combine(buildDir, "classes");
        Directory.CreateDirectory(classes);
        string src = Path.Combine(buildDir, "FakeMc.java");
        await File.WriteAllTextAsync(src, """
            import java.io.*;
            public class FakeMc {
                public static void main(String[] args) throws Exception {
                    System.out.println("Starting fake minecraft server");
                    System.out.println("Done (0.2s)! For help, type \"help\"");
                    System.out.flush();
                    BufferedReader r = new BufferedReader(new InputStreamReader(System.in));
                    String line;
                    while ((line = r.readLine()) != null) {
                        System.out.println("CMD:" + line);
                        if (line.equalsIgnoreCase("stop")) break;
                        System.out.flush();
                    }
                    System.out.println("Stopped cleanly");
                    System.out.flush();
                }
            }
            """, new UTF8Encoding(false));
        await RunJava(javaPath, "-m", "jdk.compiler/com.sun.tools.javac.Main", "-d", classes, src);
        Directory.CreateDirectory(serverDirectory);
        await RunJava(javaPath, "-m", "jdk.jartool/sun.tools.jar.Main", "--create", "--file", Path.Combine(serverDirectory, "server.jar"), "--main-class", "FakeMc", "-C", classes, "FakeMc.class");
    }

    private static async Task RunJava(string java, params string[] args)
    {
        var psi = new ProcessStartInfo(java) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        Task<string> so = p.StandardOutput.ReadToEndAsync(); Task<string> se = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException("javac/jar failed: " + await so + await se);
    }
}
