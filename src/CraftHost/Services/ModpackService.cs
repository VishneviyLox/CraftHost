using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed class ModpackReleaseInfo
{
    public string Tag { get; set; } = "";
    public string Name { get; set; } = "";
    public string HtmlUrl { get; set; } = "";
    public string AssetName { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public DateTimeOffset? PublishedAt { get; set; }
}

public sealed class ModpackService : IDisposable
{
    // Telegram Bot API allows bots to send documents up to 50 MB; 48 MiB leaves headroom.
    public const long TelegramBotDocumentLimitBytes = 48L * 1024 * 1024;

    private const string UserAgent = "CraftHost-Modpack-Updater";
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public ModpackService(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient();
        _ownsHttpClient = httpClient == null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    public static bool TryParseGitHubUrl(string url, out string owner, out string repository, out string? tagOrAssetUrl)
    {
        owner = "";
        repository = "";
        tagOrAssetUrl = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        string[] segments = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();
        if (segments.Length < 2) return false;

        string candidateOwner = segments[0];
        string candidateRepo = segments[1];
        if (candidateRepo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            candidateRepo = candidateRepo.Substring(0, candidateRepo.Length - 4);

        if (!IsSafeOwner(candidateOwner) || !IsSafeRepository(candidateRepo)) return false;
        owner = candidateOwner;
        repository = candidateRepo;

        if (segments.Length == 2)
            return true;

        if (segments.Length == 4
            && segments[2].Equals("releases", StringComparison.OrdinalIgnoreCase)
            && segments[3].Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            string latestUrl = $"https://github.com/{owner}/{repository}/releases/latest";
            tagOrAssetUrl = null;
            _ = latestUrl;
            return true;
        }

        if (segments.Length == 5
            && segments[2].Equals("releases", StringComparison.OrdinalIgnoreCase)
            && segments[3].Equals("tag", StringComparison.OrdinalIgnoreCase)
            && IsSafeTag(segments[4]))
        {
            tagOrAssetUrl = Limit(segments[4], 200);
            return true;
        }

        if (segments.Length >= 6
            && segments[2].Equals("releases", StringComparison.OrdinalIgnoreCase)
            && segments[3].Equals("download", StringComparison.OrdinalIgnoreCase)
            && IsSafeTag(segments[4]))
        {
            tagOrAssetUrl = uri.GetLeftPart(UriPartial.Path);
            return true;
        }

        return false;
    }

    public async Task<ModpackReleaseInfo> CheckGitHubAsync(ModpackSourceSettings source, CancellationToken ct = default)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        if (!TryParseGitHubUrl(source.GitHubUrl, out string owner, out string repository, out string? tagOrAssetUrl))
            throw new InvalidOperationException("Некорректная ссылка GitHub. Ожидается https://github.com/owner/repo или ссылка на релиз.");

        string baseUrl = $"https://github.com/{owner}/{repository}";
        if (!string.IsNullOrWhiteSpace(tagOrAssetUrl)
            && (tagOrAssetUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || tagOrAssetUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            string directUrl = tagOrAssetUrl;
            string directTag = ExtractTagFromAssetUrl(directUrl) ?? "direct";
            string directAssetName = Path.GetFileName(new Uri(directUrl).AbsolutePath);
            var directInfo = new ModpackReleaseInfo
            {
                Tag = Limit(directTag, 200),
                Name = Limit(string.IsNullOrWhiteSpace(directAssetName) ? directTag : directAssetName, 300),
                HtmlUrl = $"{baseUrl}/releases/tag/{Uri.EscapeDataString(directTag)}",
                AssetName = Limit(directAssetName, 300),
                DownloadUrl = directUrl,
                PublishedAt = null
            };
            ApplyReleaseMetadata(source, directInfo.Tag);
            return directInfo;
        }

        string apiUrl = !string.IsNullOrWhiteSpace(tagOrAssetUrl) && !tagOrAssetUrl.Equals("latest", StringComparison.OrdinalIgnoreCase)
            ? $"https://api.github.com/repos/{owner}/{repository}/releases/tags/{Uri.EscapeDataString(tagOrAssetUrl)}"
            : $"https://api.github.com/repos/{owner}/{repository}/releases/latest";

        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode is 403 or 429 &&
                response.Headers.TryGetValues("X-RateLimit-Remaining", out IEnumerable<string>? remainingValues) &&
                remainingValues.Contains("0"))
            {
                throw new HttpRequestException("Превышен лимит запросов GitHub (60/час без авторизации). Повторите позже или укажите прямую ссылку на файл релиза (.zip / .mrpack).");
            }
            throw new HttpRequestException($"GitHub не вернул сведения о релизе ({(int)response.StatusCode} {response.ReasonPhrase}). Проверьте ссылку, репозиторий (он должен быть публичным) и наличие опубликованного релиза (не draft).");
        }

        await using Stream responseStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using JsonDocument document = await JsonDocument.ParseAsync(responseStream, cancellationToken: ct).ConfigureAwait(false);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("GitHub вернул неожиданный формат ответа для релиза.");

        string tag = Limit(GetString(root, "tag_name"), 200);
        if (string.IsNullOrWhiteSpace(tag)) tag = Limit(tagOrAssetUrl ?? "latest", 200);
        string name = Limit(GetString(root, "name"), 300);
        if (string.IsNullOrWhiteSpace(name)) name = tag;
        string htmlUrl = Limit(GetString(root, "html_url"), 1000);
        if (string.IsNullOrWhiteSpace(htmlUrl)) htmlUrl = $"{baseUrl}/releases/tag/{Uri.EscapeDataString(tag)}";
        string zipballUrl = Limit(GetString(root, "zipball_url"), 1000);
        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out JsonElement publishedElement)
            && publishedElement.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(publishedElement.GetString(), out DateTimeOffset parsedPublished))
        {
            publishedAt = parsedPublished;
        }

        string assetName = "";
        string downloadUrl = "";
        if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
        {
            var zipAssets = new List<(string Name, string Url)>();
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string candidateName = Limit(GetString(asset, "name"), 300);
                string candidateUrl = Limit(GetString(asset, "browser_download_url"), 1000);
                if ((candidateName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                     candidateName.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrWhiteSpace(candidateUrl))
                    zipAssets.Add((candidateName, candidateUrl));
            }

            IEnumerable<(string Name, string Url)> candidates = zipAssets;
            if (!string.IsNullOrWhiteSpace(source.AssetPattern))
                candidates = candidates.Where(a => MatchesAssetPattern(a.Name, source.AssetPattern));

            List<(string Name, string Url)> filtered = candidates.ToList();
            (string Name, string Url) selected = filtered.FirstOrDefault(a =>
                a.Name.IndexOf("server", StringComparison.OrdinalIgnoreCase) >= 0
                && a.Name.IndexOf("client", StringComparison.OrdinalIgnoreCase) < 0);
            if (string.IsNullOrWhiteSpace(selected.Url) && filtered.Count > 0)
                selected = filtered[0];

            if (!string.IsNullOrWhiteSpace(selected.Url))
            {
                assetName = selected.Name;
                downloadUrl = selected.Url;
            }
        }

        if (string.IsNullOrWhiteSpace(downloadUrl)) downloadUrl = zipballUrl;
        if (string.IsNullOrWhiteSpace(downloadUrl))
            throw new InvalidOperationException($"В релизе {tag} не найден подходящий server-пак (.zip или .mrpack). Если в релизе несколько файлов — задайте фильтр имени (AssetPattern).");

        var info = new ModpackReleaseInfo
        {
            Tag = tag,
            Name = name,
            HtmlUrl = htmlUrl,
            AssetName = assetName,
            DownloadUrl = downloadUrl,
            PublishedAt = publishedAt
        };
        ApplyReleaseMetadata(source, tag);
        return info;
    }

    public async Task<string> DownloadAndInstallAsync(ServerSettings settings, ModpackSourceSettings source, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ValidateServerDirectory(settings);
        if (source == null) throw new ArgumentNullException(nameof(source));

        ModpackReleaseInfo release = await CheckGitHubAsync(source, ct).ConfigureAwait(false);
        string tempRoot = Path.Combine(Path.GetTempPath(), "crafthost-modpack-" + Guid.NewGuid().ToString("N"));
        string archivePath = Path.Combine(tempRoot, "modpack.zip");
        string partPath = archivePath + ".part";
        Directory.CreateDirectory(tempRoot);

        try
        {
            progress?.Report($"Скачивание {release.AssetName ?? release.Tag}...");
            using (var request = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"Не удалось скачать модпак ({(int)response.StatusCode} {response.ReasonPhrase}).");

                long? total = response.Content.Headers.ContentLength;
                await using Stream input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] buffer = new byte[1024 * 128];
                    long readTotal = 0;
                    int lastPercent = -1;
                    while (true)
                    {
                        int read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        readTotal += read;
                        if (total is > 0)
                        {
                            int percent = (int)Math.Min(100, readTotal * 100 / total.Value);
                            if (percent != lastPercent)
                            {
                                lastPercent = percent;
                                progress?.Report($"Скачивание модпака: {percent}%");
                            }
                        }
                    }
                }
            }

            File.Move(partPath, archivePath, true);
            string sha256 = ComputeFileSha256(archivePath);
            string cacheDirectory = Path.Combine(settings.ServerDirectory, ".crafthost", "modpack-cache");
            Directory.CreateDirectory(cacheDirectory);
            string safeTag = SanitizeFileName(string.IsNullOrWhiteSpace(release.Tag) ? "latest" : release.Tag);
            string cachedArchive = Path.Combine(cacheDirectory, safeTag + ".zip");

            progress?.Report("Установка файлов модпака...");
            await InstallArchiveAsync(archivePath, settings, progress, ct).ConfigureAwait(false);
            File.Copy(archivePath, cachedArchive, true);

            source.InstalledTag = release.Tag;
            source.LatestTag = release.Tag;
            source.UpdateAvailable = false;
            source.Sha256 = sha256;
            source.LastArchivePath = cachedArchive;
            progress?.Report("Модпак установлен.");
            return release.Tag;
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    public async Task<string> ImportLocalArchiveAsync(string zipPath, ServerSettings settings, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ValidateServerDirectory(settings);
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            throw new FileNotFoundException("Локальный архив модпака не найден.", zipPath);
        if (!zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !zipPath.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Архив модпака должен иметь расширение .zip или .mrpack.", nameof(zipPath));

        string fullPath = Path.GetFullPath(zipPath);
        string tag = Limit(Path.GetFileNameWithoutExtension(fullPath), 200);
        progress?.Report("Проверка и установка локального архива...");
        await InstallArchiveAsync(fullPath, settings, progress, ct).ConfigureAwait(false);
        progress?.Report("Модпак установлен.");
        return tag;
    }

    public string ExportClientPack(ServerSettings settings, string? destinationZip = null)
    {
        ValidateServerDirectory(settings);
        string serverName = string.IsNullOrWhiteSpace(settings.ServerDisplayName) ? "server" : settings.ServerDisplayName;
        string safeName = SanitizeFileName(serverName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "server";

        string outputPath = string.IsNullOrWhiteSpace(destinationZip)
            ? Path.Combine(GetClientPackDirectory(settings.ServerDirectory), safeName + "-client.zip")
            : Path.GetFullPath(destinationZip);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? settings.ServerDirectory);

        string tempPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var hashes = new List<Dictionary<string, string>>();
        var includedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] clientFolders = { "mods", "config", "defaultconfigs", "kubejs", "scripts", "resourcepacks" };

        try
        {
            using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
            {
                foreach (string folder in clientFolders)
                {
                    string sourceFolder = Path.Combine(settings.ServerDirectory, folder);
                    if (!Directory.Exists(sourceFolder)) continue;
                    foreach (string file in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories))
                    {
                        if (file.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) continue;
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                        string relative = Path.GetRelativePath(settings.ServerDirectory, file).Replace('\\', '/');
                        if (!IsSafeRelativePath(relative) || !includedPaths.Add(relative)) continue;
                        archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
                        hashes.Add(new Dictionary<string, string>
                        {
                            ["path"] = relative,
                            ["sha256"] = ComputeFileSha256(file)
                        });
                    }
                }

                var manifest = new
                {
                    serverName,
                    version = settings.MinecraftVersion,
                    coreType = settings.CoreType.ToString(),
                    exportedAtUtc = DateTimeOffset.UtcNow
                };
                if (hashes.Count == 0)
                    throw new InvalidOperationException("В папке сервера нет файлов модов или конфигов — упаковывать нечего. Проверьте папку сервера и завершите установку сборки.");

                string manifestJson = JsonSerializer.Serialize(new
                {
                    serverName = manifest.serverName,
                    version = manifest.version,
                    tag = sourceTagFallback(settings),
                    coreType = manifest.coreType,
                    exportedAtUtc = manifest.exportedAtUtc,
                    files = hashes
                }, new JsonSerializerOptions { WriteIndented = true });

                ZipArchiveEntry manifestEntry = archive.CreateEntry("crafthost-pack.json", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
                    writer.Write(manifestJson);

                const string readme =
                    "Установка клиентского пака CraftHost\r\n\r\n" +
                    "1. Полностью закройте Minecraft и лаунчер.\r\n" +
                    "2. Сделайте резервную копию папок mods, config и других изменяемых папок профиля.\r\n" +
                    "3. Распакуйте содержимое архива (кроме служебных файлов crafthost-pack.json и README-УСТАНОВКА.txt) в папку .minecraft или в папку вашей сборки с тем же загрузчиком и версией Minecraft.\r\n" +
                    "4. Запустите профиль подходящей версии Minecraft и Forge/Fabric/NeoForge.\r\n";
                ZipArchiveEntry readmeEntry = archive.CreateEntry("README-УСТАНОВКА.txt", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(readmeEntry.Open(), new UTF8Encoding(true)))
                    writer.Write(readme);
            }

            File.Move(tempPath, outputPath, true);
            return outputPath;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public string GetClientPackDirectory(string serverDir)
        => Path.Combine(serverDir, ".crafthost", "client-pack");

    private static string sourceTagFallback(ServerSettings settings) => settings.MinecraftVersion;

    private async Task InstallArchiveAsync(string archivePath, ServerSettings settings, IProgress<string>? progress, CancellationToken ct)
    {
        string serverDirectory = settings.ServerDirectory;
        string levelName = settings.LevelName;
        string stagingRoot = Path.Combine(Path.GetTempPath(), "crafthost-modpack-stage-" + Guid.NewGuid().ToString("N"));
        string extractionRoot = Path.Combine(stagingRoot, "extract");
        string modDownloadsRoot = Path.Combine(stagingRoot, "mrpack-files");
        Directory.CreateDirectory(extractionRoot);
        try
        {
            ExtractZipSafely(archivePath, extractionRoot, ct);
            string payload = UnwrapSingleFolder(extractionRoot);
            string nestedServer = Path.Combine(payload, "server");
            if (Directory.Exists(nestedServer) &&
                (Directory.Exists(Path.Combine(nestedServer, "mods")) || Directory.EnumerateFiles(nestedServer, "*.jar").Any()))
                payload = nestedServer;

            string mrpackIndex = Path.Combine(payload, "modrinth.index.json");
            bool isMrpack = File.Exists(mrpackIndex);
            if (isMrpack)
            {
                using FileStream idxStream = File.OpenRead(mrpackIndex);
                using JsonDocument idxDoc = JsonDocument.Parse(idxStream);
                if (idxDoc.RootElement.TryGetProperty("dependencies", out JsonElement deps) && deps.ValueKind == JsonValueKind.Object)
                {
                    string? mc = deps.TryGetProperty("minecraft", out JsonElement mcEl) ? mcEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(mc)) settings.MinecraftVersion = mc;
                    if (deps.TryGetProperty("neoforge", out _)) settings.CoreType = ServerCoreType.NeoForge;
                    else if (deps.TryGetProperty("forge", out _)) settings.CoreType = ServerCoreType.Forge;
                    else if (deps.TryGetProperty("fabric-loader", out _)) settings.CoreType = ServerCoreType.Fabric;
                    else if (deps.TryGetProperty("quilt-loader", out _)) settings.CoreType = ServerCoreType.Quilt;
                }
            }
            bool isCurseForgeManifest = !isMrpack && File.Exists(Path.Combine(payload, "manifest.json")) &&
                                        Directory.Exists(Path.Combine(payload, "overrides")) &&
                                        !Directory.Exists(Path.Combine(payload, "mods"));
            if (isCurseForgeManifest)
            {
                throw new InvalidOperationException(
                    "Это клиентский экспорт CurseForge (manifest.json без папки mods с .jar). Для GitHub размещайте готовый server-pack или .mrpack (Modrinth), либо добавьте папку mods с JAR-файлами в overrides.");
            }

            if (isMrpack)
                await DownloadMrpackFilesAsync(mrpackIndex, modDownloadsRoot, progress, ct).ConfigureAwait(false);

            Directory.CreateDirectory(serverDirectory);
            bool hasOverrides = Directory.Exists(Path.Combine(payload, "overrides"));

            if (isMrpack)
            {
                progress?.Report("Копирование скачанных серверных модов Modrinth...");
                CopyPayload(modDownloadsRoot, serverDirectory, levelName, includeOverridesRoot: true, ct);
            }
            else
            {
                progress?.Report("Копирование файлов сервера...");
                CopyPayload(payload, serverDirectory, levelName, includeOverridesRoot: !hasOverrides, ct);
            }
            if (hasOverrides)
            {
                progress?.Report("Применение overrides...");
                string overrides = Path.Combine(payload, "overrides");
                CopyPayload(overrides, serverDirectory, levelName, includeOverridesRoot: true, ct);
            }
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    private async Task DownloadMrpackFilesAsync(string indexPath, string destinationRoot, IProgress<string>? progress, CancellationToken ct)
    {
        using FileStream indexStream = File.OpenRead(indexPath);
        using JsonDocument doc = await JsonDocument.ParseAsync(indexStream, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("files", out JsonElement files) || files.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Повреждённый .mrpack: в modrinth.index.json отсутствует массив files.");

        var entries = files.EnumerateArray().ToList();
        var serverEntries = entries.Where(file =>
        {
            if (!file.TryGetProperty("env", out JsonElement env) || env.ValueKind != JsonValueKind.Object) return true;
            return !env.TryGetProperty("server", out JsonElement serverEnv) ||
                   !string.Equals(serverEnv.GetString(), "unsupported", StringComparison.OrdinalIgnoreCase);
        }).ToList();

        Directory.CreateDirectory(destinationRoot);
        using var throttler = new SemaphoreSlim(4, 4);
        int completed = 0;
        await Task.WhenAll(serverEntries.Select(async entry =>
        {
            await throttler.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string relative = GetString(entry, "path").Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Contains(".."))
                    throw new InvalidOperationException("Небезопасный путь файла в modrinth.index.json.");
                string target = Path.GetFullPath(Path.Combine(destinationRoot, relative));
                string rootPrefix = Path.GetFullPath(destinationRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Путь файла mrpack выходит за пределы staging-папки.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                string? url = null;
                if (entry.TryGetProperty("downloads", out JsonElement downloads) && downloads.ValueKind == JsonValueKind.Array)
                    url = downloads.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
                if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidOperationException($"В mrpack нет безопасной HTTPS-ссылки для {relative}.");

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                using HttpResponseMessage response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                VerifyMrpackHash(entry, bytes, relative);
                await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);

                int done = Interlocked.Increment(ref completed);
                if (done % 5 == 0 || done == serverEntries.Count)
                    progress?.Report($"Загрузка модов Modrinth: {done}/{serverEntries.Count}");
            }
            finally { throttler.Release(); }
        })).ConfigureAwait(false);
    }

    private static void VerifyMrpackHash(JsonElement entry, byte[] bytes, string relative)
    {
        if (!entry.TryGetProperty("hashes", out JsonElement hashes) || hashes.ValueKind != JsonValueKind.Object) return;
        string? sha512 = hashes.TryGetProperty("sha512", out JsonElement s512) ? s512.GetString() : null;
        string? sha1 = hashes.TryGetProperty("sha1", out JsonElement s1) ? s1.GetString() : null;
        if (!string.IsNullOrWhiteSpace(sha512))
        {
            string actual = Convert.ToHexString(System.Security.Cryptography.SHA512.HashData(bytes)).ToLowerInvariant();
            if (!actual.Equals(sha512, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Контрольная сумма SHA-512 не совпала для {relative}. Загрузка отменена.");
        }
        else if (!string.IsNullOrWhiteSpace(sha1))
        {
            string actual = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)).ToLowerInvariant();
            if (!actual.Equals(sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Контрольная сумма SHA-1 не совпала для {relative}. Загрузка отменена.");
        }
    }

    private static void ExtractZipSafely(string archivePath, string destinationRoot, CancellationToken ct)
    {
        string rootFull = Path.GetFullPath(destinationRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string relative = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(relative)) continue;
            string targetPath = Path.GetFullPath(Path.Combine(destinationRoot, relative));
            if (!targetPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Небезопасный путь в архиве: {entry.FullName}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, true);
        }
    }

    private static string UnwrapSingleFolder(string extractionRoot)
    {
        string[] files = Directory.GetFiles(extractionRoot, "*", SearchOption.TopDirectoryOnly);
        string[] directories = Directory.GetDirectories(extractionRoot);
        return files.Length == 0 && directories.Length == 1 ? directories[0] : extractionRoot;
    }

    private static void CopyPayload(string sourceRoot, string destinationRoot, string levelName, bool includeOverridesRoot, CancellationToken ct)
    {
        string rootPrefix = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (string directory in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceRoot, directory);
            string top = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (!includeOverridesRoot && top.Equals("overrides", StringComparison.OrdinalIgnoreCase)) continue;
            if (ShouldPreserveDestination(destinationRoot, relative, true, levelName)) continue;
            Directory.CreateDirectory(Path.Combine(destinationRoot, relative));
        }

        foreach (string file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string fullFile = Path.GetFullPath(file);
            if (!fullFile.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            string relative = Path.GetRelativePath(sourceRoot, fullFile);
            string[] parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!includeOverridesRoot && parts[0].Equals("overrides", StringComparison.OrdinalIgnoreCase)) continue;
            if (ShouldPreserveDestination(destinationRoot, relative, false, levelName)) continue;

            string target = Path.Combine(destinationRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(fullFile, target, true);
        }
    }

    private static bool ShouldPreserveDestination(string serverDirectory, string relativePath, bool isDirectory, string levelName)
    {
        string normalized = relativePath.Replace('\\', '/').Trim('/');
        string[] parts = normalized.Split('/');
        if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) return false;
        string top = parts[0];
        string target = Path.Combine(serverDirectory, normalized);

        if (top.Equals(".crafthost", StringComparison.OrdinalIgnoreCase)
            || top.Equals("logs", StringComparison.OrdinalIgnoreCase)
            || top.Equals("backups", StringComparison.OrdinalIgnoreCase))
            return true;

        if ((top.Equals("world_nether", StringComparison.OrdinalIgnoreCase)
             || top.Equals("world_the_end", StringComparison.OrdinalIgnoreCase)
             || (!string.IsNullOrWhiteSpace(levelName) && top.Equals(levelName, StringComparison.OrdinalIgnoreCase)))
            && Directory.Exists(Path.Combine(serverDirectory, top)))
            return true;

        if (parts.Length > 1 || isDirectory) return false;

        string fullTarget = Path.Combine(serverDirectory, top);
        if (!File.Exists(fullTarget)) return false;
        return top.Equals("server.properties", StringComparison.OrdinalIgnoreCase)
            || top.Equals("eula.txt", StringComparison.OrdinalIgnoreCase)
            || top.Equals("whitelist.json", StringComparison.OrdinalIgnoreCase)
            || top.Equals("ops.json", StringComparison.OrdinalIgnoreCase)
            || top.Equals("usercache.json", StringComparison.OrdinalIgnoreCase)
            || MatchesWildcard(top, "banned-*.json");
    }

    private static bool IsSafeRelativePath(string relative)
        => !string.IsNullOrWhiteSpace(relative)
           && !Path.IsPathRooted(relative)
           && !relative.Replace('\\', '/').Split('/').Contains("..");

    private static void ApplyReleaseMetadata(ModpackSourceSettings source, string tag)
    {
        source.LatestTag = tag;
        source.LastCheckedAt = DateTimeOffset.UtcNow;
        source.UpdateAvailable = !string.IsNullOrWhiteSpace(source.InstalledTag)
            && !source.InstalledTag.Equals(tag, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractTagFromAssetUrl(string url)
    {
        string[] segments = new Uri(url).AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("tag", StringComparison.OrdinalIgnoreCase) || segments[i].Equals("download", StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(segments[i + 1]);
        }
        return null;
    }

    private static bool MatchesAssetPattern(string name, string pattern)
    {
        pattern = pattern.Trim();
        if (pattern.IndexOf('*') >= 0 || pattern.IndexOf('?') >= 0)
            return MatchesWildcard(name, pattern);
        return name.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool MatchesWildcard(string value, string pattern)
    {
        string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string ComputeFileSha256(string path)
    {
        using SHA256 sha = SHA256.Create();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static void ValidateServerDirectory(ServerSettings settings)
    {
        if (settings == null) throw new ArgumentNullException(nameof(settings));
        if (string.IsNullOrWhiteSpace(settings.ServerDirectory))
            throw new InvalidOperationException("Каталог сервера не указан. Сначала выберите папку сервера.");
    }

    private static bool IsSafeOwner(string value)
        => value.Length <= 39 && Regex.IsMatch(value, "^[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?$");

    private static bool IsSafeRepository(string value)
        => value.Length is > 0 and <= 100
           && value != "." && value != ".."
           && Regex.IsMatch(value, "^[A-Za-z0-9._-]+$");

    private static bool IsSafeTag(string value)
        => value.Length is > 0 and <= 200 && value != "." && value != ".." && !value.Contains('/');

    private static string SanitizeFileName(string value)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars())
            value = value.Replace(invalid, '_');
        value = value.Replace('/', '_').Replace('\\', '_').Trim(' ', '.');
        return Limit(value, 120);
    }

    private static string Limit(string value, int maxLength)
        => string.IsNullOrEmpty(value) || value.Length <= maxLength ? value ?? "" : value.Substring(0, maxLength);

    private static string GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out JsonElement value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            // Best-effort temporary cleanup.
        }
    }
}
