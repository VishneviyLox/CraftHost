using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CraftHost.Models;

namespace CraftHost.Services;

public enum BlueMapPreset
{
    Economy,
    Balanced,
    Maximum
}

public sealed record BlueMapStatus(
    bool Installed,
    string? JarPath,
    string? Version,
    int Port,
    string LocalUrl,
    string? RemoteUrl,
    string ConfigDirectory,
    bool ConfigExists,
    bool AcceptDownload,
    int? RenderThreads,
    int MapCount);

public sealed record BlueMapOperationResult(bool Success, string Message);

/// <summary>
/// Интеграция с BlueMap: поиск установленного мода, установка совместимой версии с Modrinth
/// (учитывая версию Java сервера), чтение порта веб-карты и профили экономии ресурсов.
/// </summary>
public sealed partial class BlueMapService
{
    private const string ModrinthProject = "bluemap";
    private const int DefaultPort = 8100;
    private readonly SettingsService _settings;
    private readonly NetworkAddressResolver _addresses;
    private readonly JavaLocator _javaLocator;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };

    public BlueMapService(SettingsService settings, NetworkAddressResolver addresses, JavaLocator javaLocator)
    {
        _settings = settings;
        _addresses = addresses;
        _javaLocator = javaLocator;
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "CraftHost/1.3 (https://github.com/VishneviyLox/CraftHost)");
    }

    public string ServerDirectory => _settings.Settings.Server.ServerDirectory ?? "";

    public BlueMapStatus Detect()
    {
        string dir = ServerDirectory;
        string? jar = null;
        string? version = null;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            string mods = Path.Combine(dir, "mods");
            if (Directory.Exists(mods))
            {
                jar = Directory.EnumerateFiles(mods, "*bluemap*.jar", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (jar != null)
                {
                    Match m = VersionRegex().Match(Path.GetFileName(jar));
                    version = m.Success ? m.Groups[1].Value : null;
                }
            }
        }

        string configDir = string.IsNullOrWhiteSpace(dir) ? "" : Path.Combine(dir, "config", "bluemap");
        bool configExists = !string.IsNullOrEmpty(configDir) && Directory.Exists(configDir);
        int port = DefaultPort;
        bool acceptDownload = false;
        int? threads = null;
        int mapCount = 0;

        if (configExists)
        {
            string webserver = Path.Combine(configDir, "webserver.conf");
            if (File.Exists(webserver))
            {
                string? rawPort = ReadKey(webserver, "port");
                if (int.TryParse(rawPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p is >= 1 and <= 65535) port = p;
            }
            string core = Path.Combine(configDir, "core.conf");
            if (File.Exists(core))
            {
                acceptDownload = string.Equals(ReadKey(core, "accept-download"), "true", StringComparison.OrdinalIgnoreCase);
                if (int.TryParse(ReadKey(core, "render-thread-count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int t)) threads = t;
            }
            string maps = Path.Combine(configDir, "maps");
            if (Directory.Exists(maps)) mapCount = Directory.EnumerateFiles(maps, "*.conf", SearchOption.TopDirectoryOnly).Count();
        }

        string localUrl = $"http://127.0.0.1:{port}/";
        string? remoteIp = _addresses.GetRadminAddress() ?? _addresses.GetHamachiAddress();
        string? remoteUrl = string.IsNullOrWhiteSpace(remoteIp) ? null : $"http://{remoteIp}:{port}/";
        return new BlueMapStatus(jar != null, jar, version, port, localUrl, remoteUrl, configDir, configExists, acceptDownload, threads, mapCount);
    }

    /// <summary>Скачивает с Modrinth последнюю версию BlueMap, совместимую с ядром, версией Minecraft и Java сервера.</summary>
    public async Task<BlueMapOperationResult> InstallAsync(CancellationToken ct = default)
    {
        ServerSettings s = _settings.Settings.Server;
        if (string.IsNullOrWhiteSpace(s.ServerDirectory)) return new BlueMapOperationResult(false, "Сначала укажите папку сервера в настройках.");
        string loader = s.CoreType switch
        {
            ServerCoreType.Forge => "forge",
            ServerCoreType.NeoForge => "neoforge",
            ServerCoreType.Fabric => "fabric",
            ServerCoreType.Quilt => "fabric",
            ServerCoreType.Paper or ServerCoreType.Purpur => "paper",
            _ => ""
        };
        if (loader.Length == 0)
            return new BlueMapOperationResult(false, "BlueMap не работает как мод на чистом Vanilla-ядре. Выберите Forge, NeoForge, Fabric, Paper или Purpur (либо установите BlueMap вручную).");
        if (string.IsNullOrWhiteSpace(s.MinecraftVersion))
            return new BlueMapOperationResult(false, "В настройках не указана версия Minecraft.");

        int javaMajor = await DetectJavaMajorAsync(s, ct).ConfigureAwait(false);
        string url = $"https://api.modrinth.com/v2/project/{ModrinthProject}/version?loaders=[\"{loader}\"]&game_versions=[\"{s.MinecraftVersion.Trim()}\"]";
        string json;
        try
        {
            json = await _http.GetStringAsync(url, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new BlueMapOperationResult(false, "Не удалось получить список версий BlueMap с Modrinth: " + ex.Message);
        }

        string? downloadUrl = null;
        string? fileName = null;
        string? versionName = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return new BlueMapOperationResult(false, $"Для {s.CoreType.ToDisplayName()} {s.MinecraftVersion} не найдено версий BlueMap на Modrinth.");

            // BlueMap 4+/5+ требует Java 21; для Java 17 и ниже берём последнюю версию 3.x.
            var candidates = new List<(string Version, string Url, string File)>();
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                string v = item.TryGetProperty("version_number", out JsonElement vEl) ? vEl.GetString() ?? "" : "";
                if (!item.TryGetProperty("files", out JsonElement files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0) continue;
                JsonElement file = files[0];
                string? u = file.TryGetProperty("url", out JsonElement uEl) ? uEl.GetString() : null;
                string? f = file.TryGetProperty("filename", out JsonElement fEl) ? fEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(u) && !string.IsNullOrWhiteSpace(f)) candidates.Add((v, u, f));
            }
            foreach (var c in candidates)
            {
                int major = ParseMajor(c.Version);
                if (javaMajor < 21 && major >= 4) continue;
                if (major < 0) continue;
                (versionName, downloadUrl, fileName) = c;
                break;
            }
        }
        catch (JsonException)
        {
            return new BlueMapOperationResult(false, "Modrinth вернул некорректный ответ.");
        }

        if (downloadUrl == null || fileName == null)
            return new BlueMapOperationResult(false, $"Не найдено версии BlueMap, совместимой с Java {javaMajor} и Minecraft {s.MinecraftVersion}.");

        try
        {
            byte[] bytes = await _http.GetByteArrayAsync(downloadUrl, ct).ConfigureAwait(false);
            if (bytes.Length < 100_000) return new BlueMapOperationResult(false, "Скачанный файл BlueMap повреждён (слишком маленький).");
            string mods = Path.Combine(s.ServerDirectory, "mods");
            Directory.CreateDirectory(mods);
            foreach (string old in Directory.EnumerateFiles(mods, "*bluemap*.jar", SearchOption.TopDirectoryOnly).ToList())
            {
                try { File.Delete(old); } catch { /* старый jar может быть занят — не критично */ }
            }
            string target = Path.Combine(mods, fileName);
            await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);
            return new BlueMapOperationResult(true,
                $"BlueMap {versionName} установлен: {fileName} (Java {javaMajor}). Запустите сервер один раз — BlueMap создаст конфигурацию и веб-карту на порту {DefaultPort}.");
        }
        catch (Exception ex)
        {
            return new BlueMapOperationResult(false, "Не удалось скачать BlueMap: " + ex.Message);
        }
    }

    private async Task<int> DetectJavaMajorAsync(ServerSettings s, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<JavaInfo> javas = await _javaLocator.DiscoverAsync().ConfigureAwait(false);
            JavaInfo? java = null;
            if (!string.IsNullOrWhiteSpace(s.JavaPath))
                java = javas.FirstOrDefault(j => string.Equals(Path.GetFullPath(j.Path), Path.GetFullPath(s.JavaPath), StringComparison.OrdinalIgnoreCase));
            java ??= JavaLocator.PickRecommended(javas, s.MinecraftVersion);
            if (java != null) return java.Major;
        }
        catch
        {
            // ignore
        }
        return JavaLocator.RequiredJavaMajor(s.MinecraftVersion);
    }

    private static int ParseMajor(string version)
    {
        int dot = version.IndexOf('.');
        string head = dot > 0 ? version[..dot] : version;
        return int.TryParse(head, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major) ? major : -1;
    }

    /// <summary>Применяет профиль экономии ресурсов к существующим конфигам BlueMap (core.conf и maps/*.conf).</summary>
    public BlueMapOperationResult ApplyPreset(BlueMapPreset preset)
    {
        BlueMapStatus status = Detect();
        if (!status.ConfigExists)
            return new BlueMapOperationResult(false, "Конфигурация BlueMap ещё не создана. Установите BlueMap, запустите сервер один раз и повторите.");
        string core = Path.Combine(status.ConfigDirectory, "core.conf");
        if (!File.Exists(core))
            return new BlueMapOperationResult(false, "Файл config/bluemap/core.conf не найден. Запустите сервер с BlueMap один раз.");

        int cores = Math.Max(1, Environment.ProcessorCount);
        (int threads, bool edges, bool hires, bool metrics, string label) = preset switch
        {
            BlueMapPreset.Economy => (1, false, false, false, "Экономный"),
            BlueMapPreset.Balanced => (Math.Min(2, cores), false, true, false, "Сбалансированный"),
            _ => (Math.Max(2, cores / 2), true, true, false, "Максимум")
        };

        try
        {
            string coreText = File.ReadAllText(core);
            coreText = ReplaceKey(coreText, "accept-download", "true");
            coreText = ReplaceKey(coreText, "render-thread-count", threads.ToString(CultureInfo.InvariantCulture));
            coreText = ReplaceKey(coreText, "scan-for-mod-resources", "true");
            if (KeyExists(coreText, "metrics")) coreText = ReplaceKey(coreText, "metrics", metrics ? "true" : "false");
            File.WriteAllText(core, coreText, new UTF8Encoding(false));

            string mapsDir = Path.Combine(status.ConfigDirectory, "maps");
            int mapFiles = 0;
            if (Directory.Exists(mapsDir))
            {
                foreach (string mapFile in Directory.EnumerateFiles(mapsDir, "*.conf", SearchOption.TopDirectoryOnly))
                {
                    string text = File.ReadAllText(mapFile);
                    if (KeyExists(text, "render-edges")) text = ReplaceKey(text, "render-edges", edges ? "true" : "false");
                    if (KeyExists(text, "save-hires-layer")) text = ReplaceKey(text, "save-hires-layer", hires ? "true" : "false");
                    if (KeyExists(text, "enable-hires")) text = ReplaceKey(text, "enable-hires", hires ? "true" : "false");
                    File.WriteAllText(mapFile, text, new UTF8Encoding(false));
                    mapFiles++;
                }
            }

            return new BlueMapOperationResult(true,
                $"Профиль «{label}» применён: потоков рендера — {threads}, края чанков — {(edges ? "вкл" : "выкл")}, HD-слои — {(hires ? "вкл" : "выкл")}. Изменения вступят в силу после перезапуска сервера.");
        }
        catch (Exception ex)
        {
            return new BlueMapOperationResult(false, "Не удалось изменить конфигурацию BlueMap: " + ex.Message);
        }
    }

    private static bool KeyExists(string text, string key) => Regex.IsMatch(text, $@"(?m)^\s*{Regex.Escape(key)}\s*:");

    private static string ReplaceKey(string text, string key, string value)
    {
        var regex = new Regex($@"(?m)^(\s*{Regex.Escape(key)}\s*:).*$");
        if (regex.IsMatch(text)) return regex.Replace(text, $"$1 {value}");
        return text.TrimEnd() + Environment.NewLine + $"{key}: {value}" + Environment.NewLine;
    }

    private static string? ReadKey(string file, string key)
    {
        try
        {
            foreach (string raw in File.ReadLines(file))
            {
                string line = raw.Trim();
                if (line.StartsWith('#') || !line.StartsWith(key, StringComparison.Ordinal)) continue;
                int colon = line.IndexOf(':');
                if (colon < 0) continue;
                if (!line[..colon].Trim().Equals(key, StringComparison.Ordinal)) continue;
                string value = line[(colon + 1)..].Trim().Trim('"');
                int comment = value.IndexOf(" #", StringComparison.Ordinal);
                if (comment >= 0) value = value[..comment].Trim();
                return value;
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    public static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    public static void OpenFolder(string path)
    {
        try
        {
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    [GeneratedRegex(@"(\d+\.\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();
}
