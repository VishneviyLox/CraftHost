using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed class ProvisioningOptions
{
    public bool DownloadCore { get; set; } = true;
    public string LocalPackArchive { get; set; } = "";
    public string WorldArchive { get; set; } = "";
    public string ExistingWorldDirectory { get; set; } = "";
    public string AvatarSourcePath { get; set; } = "";
}

/// <summary>Подготовка нового профиля: ядро, Forge, локальный/GitHub-пак и импорт существующего мира.</summary>
public sealed class ServerProvisioningService : IDisposable
{
    private readonly CoreDownloadService _cores;
    private readonly ModpackService _modpacks;
    private readonly ServerPropertiesService _properties;
    private readonly JavaLocator _javaLocator;
    private readonly HttpClient _http;

    public ServerProvisioningService(CoreDownloadService cores, ModpackService modpacks, ServerPropertiesService properties, JavaLocator javaLocator)
    {
        _cores = cores;
        _modpacks = modpacks;
        _properties = properties;
        _javaLocator = javaLocator;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("CraftHost/2.0");
    }

    public async Task PrepareAsync(ServerProfile profile, ProvisioningOptions options, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ServerSettings s = profile.Settings;
        Directory.CreateDirectory(s.ServerDirectory);

        if (string.IsNullOrWhiteSpace(s.JavaPath) || !File.Exists(s.JavaPath))
        {
            progress?.Report("Поиск подходящей Java…");
            IReadOnlyList<JavaInfo> javas = await _javaLocator.DiscoverAsync().ConfigureAwait(false);
            JavaInfo? java = JavaLocator.PickRecommended(javas, s.MinecraftVersion);
            if (java != null) s.JavaPath = java.Path;
        }

        if (!string.IsNullOrWhiteSpace(profile.Modpack.GitHubUrl))
        {
            progress?.Report("Загрузка сборки с GitHub…");
            await _modpacks.DownloadAndInstallAsync(s, profile.Modpack, progress, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(options.LocalPackArchive))
        {
            progress?.Report("Распаковка вашей сборки…");
            await _modpacks.ImportLocalArchiveAsync(options.LocalPackArchive, s, progress, ct).ConfigureAwait(false);
        }
        else if (options.DownloadCore)
        {
            DownloadCore? download = s.CoreType switch
            {
                ServerCoreType.Vanilla => DownloadCore.Vanilla,
                ServerCoreType.Paper => DownloadCore.Paper,
                ServerCoreType.Purpur => DownloadCore.Purpur,
                ServerCoreType.Fabric => DownloadCore.Fabric,
                _ => null
            };
            if (download != null)
            {
                progress?.Report($"Скачивание {s.CoreType} {s.MinecraftVersion}…");
                var coreProgress = new Progress<CoreDownloadProgress>(p => progress?.Report($"{p.Message} ({p.Percent:0}%)"));
                CoreDownloadResult result = await _cores.DownloadAsync(download.Value, s.MinecraftVersion, s.ServerDirectory, coreProgress, ct).ConfigureAwait(false);
                s.CoreType = result.CoreType;
                s.MinecraftVersion = result.Version;
                s.JarPath = result.FileName;
            }
            else if (s.CoreType == ServerCoreType.Forge)
            {
                await InstallForgeAsync(s, progress, ct).ConfigureAwait(false);
            }
        }

        await EnsureCompatibleLaunchTargetAsync(s, progress, ct).ConfigureAwait(false);
        await ApplyWorldAsync(s, options, progress, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(options.AvatarSourcePath) && File.Exists(options.AvatarSourcePath))
            ServerIconService.SaveAsMinecraftIcon(options.AvatarSourcePath, s.ServerDirectory);
        if (s.EulaAccepted)
            File.WriteAllText(Path.Combine(s.ServerDirectory, "eula.txt"), "# CraftHost: принято владельцем сервера" + Environment.NewLine + "eula=true" + Environment.NewLine);
        _properties.WriteFromSettings(s);
        progress?.Report("Сервер подготовлен.");
    }

    /// <summary>Подгоняет настройки запуска под фактически распакованную сборку (любой пак, не только конкретный авторский).</summary>
    public async Task EnsureCompatibleLaunchTargetAsync(ServerSettings s, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(s.ServerDirectory) || !Directory.Exists(s.ServerDirectory)) return;
        string dir = s.ServerDirectory;
        bool hasForge = LaunchPlanBuilder.FindForgeArgsFile(dir, ServerCoreType.Forge) != null;
        bool hasNeoForge = LaunchPlanBuilder.FindForgeArgsFile(dir, ServerCoreType.NeoForge) != null;

        if (s.CoreType == ServerCoreType.Fabric)
        {
            string fabricJar = Path.Combine(dir, "fabric-server-launch.jar");
            if (!File.Exists(fabricJar))
            {
                progress?.Report("Сборка на Fabric — скачиваю серверный загрузчик…");
                CoreDownloadResult fabric = await _cores.DownloadAsync(DownloadCore.Fabric, s.MinecraftVersion, dir,
                    new Progress<CoreDownloadProgress>(p => progress?.Report(p.Message)), ct).ConfigureAwait(false);
                s.CoreType = fabric.CoreType;
                s.JarPath = fabric.FileName;
                s.MinecraftVersion = fabric.Version;
            }
            else
            {
                s.JarPath = "fabric-server-launch.jar";
            }
            return;
        }

        if (s.CoreType == ServerCoreType.Forge && !hasForge && !hasNeoForge)
        {
            await InstallForgeAsync(s, progress, ct).ConfigureAwait(false);
            return;
        }
        if (s.CoreType == ServerCoreType.NeoForge && !hasNeoForge && !hasForge)
        {
            string? anyJar = FindPackServerJar(dir);
            if (anyJar == null) throw new InvalidOperationException("В сборке указан NeoForge, но файлы загрузчика не найдены. Установите NeoForge официальным установщиком в папку сервера или положите server-pack с libraries.");
        }

        bool hasArgsForSelected = s.CoreType == ServerCoreType.Forge ? hasForge : s.CoreType == ServerCoreType.NeoForge ? hasNeoForge : false;
        string configuredJar = string.IsNullOrWhiteSpace(s.JarPath) ? "" : Path.GetFullPath(Path.Combine(dir, s.JarPath));
        if (!hasArgsForSelected && s.CoreType != ServerCoreType.Script && (configuredJar.Length == 0 || !File.Exists(configuredJar)))
        {
            string? candidate = FindPackServerJar(dir);
            if (candidate != null)
            {
                s.JarPath = Path.GetRelativePath(dir, candidate);
                string name = Path.GetFileName(candidate);
                s.CoreType = name.Contains("fabric", StringComparison.OrdinalIgnoreCase) ? ServerCoreType.Fabric
                    : name.Contains("purpur", StringComparison.OrdinalIgnoreCase) ? ServerCoreType.Purpur
                    : name.Contains("paper", StringComparison.OrdinalIgnoreCase) ? ServerCoreType.Paper
                    : ServerCoreType.CustomJar;
            }
            else if (File.Exists(Path.Combine(dir, "run.bat")))
            {
                s.CoreType = ServerCoreType.Script;
                s.JarPath = "run.bat";
                s.ProgramArguments = "";
            }
        }
    }

    private static string? FindPackServerJar(string dir)
    {
        return Directory.EnumerateFiles(dir, "*.jar", SearchOption.TopDirectoryOnly)
            .Where(p => !Path.GetFileName(p).Contains("installer", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p =>
            {
                string n = Path.GetFileName(p);
                if (n.Equals("server.jar", StringComparison.OrdinalIgnoreCase)) return 100;
                if (n.Contains("fabric", StringComparison.OrdinalIgnoreCase)) return 90;
                if (n.Contains("purpur", StringComparison.OrdinalIgnoreCase)) return 85;
                if (n.Contains("paper", StringComparison.OrdinalIgnoreCase)) return 80;
                if (n.Contains("forge", StringComparison.OrdinalIgnoreCase)) return 60;
                return 10;
            })
            .ThenByDescending(p => new FileInfo(p).Length)
            .FirstOrDefault();
    }

    private async Task InstallForgeAsync(ServerSettings s, IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.JavaPath) || !File.Exists(s.JavaPath))
            throw new InvalidOperationException("Для установки Forge не найдена Java. Укажите java.exe в настройках и повторите установку ядра.");
        progress?.Report("Получение версий установщика Forge…");
        string promosUrl = "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json";
        using JsonDocument doc = JsonDocument.Parse(await _http.GetStringAsync(promosUrl, ct).ConfigureAwait(false));
        JsonElement promos = doc.RootElement.GetProperty("promos");
        string? forgeBuild = null;
        foreach (string suffix in new[] { "-recommended", "-latest" })
        {
            if (promos.TryGetProperty(s.MinecraftVersion + suffix, out JsonElement el))
            {
                forgeBuild = el.GetString();
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(forgeBuild))
            throw new InvalidOperationException($"Для Minecraft {s.MinecraftVersion} промо-версия Forge не найдена. Установите Forge вручную с files.minecraftforge.net и импортируйте папку сервера.");

        string coordinate = forgeBuild.StartsWith(s.MinecraftVersion + "-", StringComparison.Ordinal) ? forgeBuild : $"{s.MinecraftVersion}-{forgeBuild}";
        string url = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{Uri.EscapeDataString(coordinate)}/forge-{coordinate}-installer.jar";
        string tempInstaller = Path.Combine(Path.GetTempPath(), $"forge-{coordinate}-{Guid.NewGuid():N}-installer.jar");
        try
        {
            progress?.Report($"Скачивание Forge {coordinate}…");
            await File.WriteAllBytesAsync(tempInstaller, await _http.GetByteArrayAsync(url, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            progress?.Report("Установка Forge (официальный установщик)…");
            var psi = new ProcessStartInfo(s.JavaPath, $"-jar \"{tempInstaller}\" --installServer \"{s.ServerDirectory}\"")
            {
                WorkingDirectory = s.ServerDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить установщик Forge.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(12));
            try { await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(true); } catch { }
                throw new TimeoutException("Установщик Forge не завершился за 12 минут. Запустите его вручную или проверьте антивирус.");
            }
            string output = await stdout + "\n" + await stderr;
            if (process.ExitCode != 0 || LaunchPlanBuilder.FindForgeArgsFile(s.ServerDirectory, ServerCoreType.Forge) == null)
                throw new InvalidOperationException("Установщик Forge завершился с ошибкой (код " + process.ExitCode + "): " + Tail(output, 700));
        }
        finally
        {
            try { if (File.Exists(tempInstaller)) File.Delete(tempInstaller); } catch { }
        }
    }

    private static string Tail(string text, int length) => text.Length <= length ? text.Trim() : text[^length..].Trim();

    private static async Task ApplyWorldAsync(ServerSettings s, ProvisioningOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        string levelDir = Path.Combine(s.ServerDirectory, s.LevelName);
        if (Directory.Exists(levelDir) && File.Exists(Path.Combine(levelDir, "level.dat"))) return;

        if (!string.IsNullOrWhiteSpace(options.ExistingWorldDirectory) && Directory.Exists(options.ExistingWorldDirectory))
        {
            progress?.Report("Копирование существующего мира…");
            await Task.Run(() => CopyDirectory(options.ExistingWorldDirectory, levelDir, ct), ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(options.WorldArchive) && File.Exists(options.WorldArchive))
        {
            progress?.Report("Распаковка архива мира…");
            await Task.Run(() => ExtractWorldArchive(options.WorldArchive, levelDir, ct), ct).ConfigureAwait(false);
        }
    }

    private static void CopyDirectory(string source, string destination, CancellationToken ct)
    {
        foreach (string dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
        }
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    private static void ExtractWorldArchive(string archivePath, string destination, CancellationToken ct)
    {
        string staging = Path.Combine(Path.GetTempPath(), "crafthost-world-" + Guid.NewGuid().ToString("N"));
        string rootFull = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        try
        {
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string target = Path.GetFullPath(Path.Combine(staging, entry.FullName.Replace('\\', '/')));
                    if (!target.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Архив мира содержит небезопасный путь: " + entry.FullName);
                    if (entry.FullName.EndsWith('/') || string.IsNullOrEmpty(entry.Name)) Directory.CreateDirectory(target);
                    else { Directory.CreateDirectory(Path.GetDirectoryName(target)!); entry.ExtractToFile(target, true); }
                }
            }
            string payload = staging;
            if (!File.Exists(Path.Combine(payload, "level.dat")))
            {
                string? worldRoot = Directory.EnumerateDirectories(staging, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(d => File.Exists(Path.Combine(d, "level.dat")));
                if (worldRoot != null) payload = worldRoot;
            }
            CopyDirectory(payload, destination, ct);
        }
        finally
        {
            try { Directory.Delete(staging, true); } catch { }
        }
    }

    public void Dispose() => _http.Dispose();
}
