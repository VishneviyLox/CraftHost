using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>
/// Загрузка серверных ядер: Vanilla (Mojang), Paper (Fill API v3), Purpur (API v2), Fabric (Meta API).
/// Forge/NeoForge/Quilt устанавливаются официальными установщиками и поддерживаются через готовые файлы сервера.
/// </summary>
public sealed class CoreDownloadService
{
    private readonly HttpClient _http;
    private readonly Dictionary<DownloadCore, (DateTime FetchedAt, List<string> Versions)> _versionCache = new();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);

    public CoreDownloadService()
    {
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("CraftHost/1.0 (+https://localhost)");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<string>> GetVersionsAsync(DownloadCore core, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _versionCache.TryGetValue(core, out var cached) && DateTime.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15))
                return cached.Versions;

            List<string> versions = core switch
            {
                DownloadCore.Vanilla => await GetVanillaVersionsAsync(cancellationToken).ConfigureAwait(false),
                DownloadCore.Paper => await GetPaperVersionsAsync(cancellationToken).ConfigureAwait(false),
                DownloadCore.Purpur => await GetPurpurVersionsAsync(cancellationToken).ConfigureAwait(false),
                DownloadCore.Fabric => await GetFabricVersionsAsync(cancellationToken).ConfigureAwait(false),
                _ => new List<string>()
            };

            _versionCache[core] = (DateTime.UtcNow, versions);
            return versions;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<CoreDownloadResult> DownloadAsync(
        DownloadCore core,
        string version,
        string serverDirectory,
        IProgress<CoreDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(version)) throw new InvalidOperationException("Не выбрана версия игры.");
        if (string.IsNullOrWhiteSpace(serverDirectory)) throw new InvalidOperationException("Не указана папка сервера.");

        Directory.CreateDirectory(serverDirectory);
        progress?.Report(new CoreDownloadProgress(0, "Получение информации о ядре…"));

        switch (core)
        {
            case DownloadCore.Vanilla:
            {
                var (url, sha1, size, displayVersion) = await ResolveVanillaAsync(version, cancellationToken).ConfigureAwait(false);
                string fileName = "server.jar";
                long downloaded = await DownloadFileAsync(url, Path.Combine(serverDirectory, fileName), sha1, HashAlgorithmName.SHA1, size, progress, "Vanilla", cancellationToken).ConfigureAwait(false);
                return new CoreDownloadResult(ServerCoreType.Vanilla, displayVersion, fileName, $"Vanilla {displayVersion}", downloaded);
            }
            case DownloadCore.Paper:
            {
                var (url, fileName, sha256, size, buildId) = await ResolvePaperAsync(version, cancellationToken).ConfigureAwait(false);
                long downloaded = await DownloadFileAsync(url, Path.Combine(serverDirectory, fileName), sha256, HashAlgorithmName.SHA256, size, progress, $"Paper #{buildId}", cancellationToken).ConfigureAwait(false);
                return new CoreDownloadResult(ServerCoreType.Paper, version, fileName, $"Paper {version} (build {buildId})", downloaded);
            }
            case DownloadCore.Purpur:
            {
                await EnsurePurpurVersionAsync(version, cancellationToken).ConfigureAwait(false);
                string fileName = $"purpur-{SanitizeVersion(version)}.jar";
                string url = $"https://api.purpurmc.org/v2/purpur/{Uri.EscapeDataString(version)}/latest/download";
                long downloaded = await DownloadFileAsync(url, Path.Combine(serverDirectory, fileName), null, HashAlgorithmName.SHA256, null, progress, $"Purpur {version}", cancellationToken).ConfigureAwait(false);
                return new CoreDownloadResult(ServerCoreType.Purpur, version, fileName, $"Purpur {version}", downloaded);
            }
            case DownloadCore.Fabric:
            {
                string loader = await ResolveFabricLoaderAsync(version, cancellationToken).ConfigureAwait(false);
                string fileName = "fabric-server-launch.jar";
                string url = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(version)}/{Uri.EscapeDataString(loader)}/1.0.1/server/jar";
                long downloaded = await DownloadFileAsync(url, Path.Combine(serverDirectory, fileName), null, HashAlgorithmName.SHA256, null, progress, $"Fabric {version}", cancellationToken).ConfigureAwait(false);
                return new CoreDownloadResult(ServerCoreType.Fabric, version, fileName, $"Fabric {version} (loader {loader})", downloaded);
            }
            default:
                throw new InvalidOperationException("Это ядро нельзя скачать автоматически.");
        }
    }

    private async Task<List<string>> GetVanillaVersionsAsync(CancellationToken ct)
    {
        using JsonDocument doc = await GetJsonAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", ct).ConfigureAwait(false);
        var result = new List<string>();
        if (doc.RootElement.TryGetProperty("versions", out JsonElement versions))
        {
            foreach (JsonElement item in versions.EnumerateArray())
            {
                if (item.TryGetProperty("type", out JsonElement type) && type.GetString() == "release" &&
                    item.TryGetProperty("id", out JsonElement id) && id.GetString() is { } version)
                {
                    result.Add(version);
                }
            }
        }
        return result;
    }

    private async Task<(string Url, string? Sha1, long? Size, string Version)> ResolveVanillaAsync(string version, CancellationToken ct)
    {
        using JsonDocument manifest = await GetJsonAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", ct).ConfigureAwait(false);
        string? versionUrl = null;
        if (manifest.RootElement.TryGetProperty("versions", out JsonElement versions))
        {
            foreach (JsonElement item in versions.EnumerateArray())
            {
                if (item.TryGetProperty("id", out JsonElement id) && id.GetString() == version)
                {
                    versionUrl = item.TryGetProperty("url", out JsonElement u) ? u.GetString() : null;
                    break;
                }
            }
        }
        if (versionUrl == null) throw new InvalidOperationException($"Версия Vanilla {version} не найдена в каталоге Mojang.");

        using JsonDocument doc = await GetJsonAsync(versionUrl, ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("downloads", out JsonElement downloads) ||
            !downloads.TryGetProperty("server", out JsonElement server) ||
            !server.TryGetProperty("url", out JsonElement urlEl) || urlEl.GetString() is not { Length: > 0 } url)
        {
            throw new InvalidOperationException($"Для версии {version} нет отдельного серверного JAR (возможно, это очень старая версия).");
        }
        string? sha1 = server.TryGetProperty("sha1", out JsonElement sha) ? sha.GetString() : null;
        long? size = server.TryGetProperty("size", out JsonElement sz) && sz.TryGetInt64(out long s) ? s : null;
        return (url, sha1, size, version);
    }

    private async Task<List<string>> GetPaperVersionsAsync(CancellationToken ct)
    {
        using JsonDocument doc = await GetJsonAsync("https://fill.papermc.io/v3/projects/paper", ct).ConfigureAwait(false);
        var result = new List<string>();
        if (doc.RootElement.TryGetProperty("versions", out JsonElement versions) && versions.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty family in versions.EnumerateObject())
            {
                if (family.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (JsonElement item in family.Value.EnumerateArray())
                {
                    string? version = item.GetString();
                    if (version != null && !IsPreRelease(version)) result.Add(version);
                }
            }
        }
        return result;
    }

    private async Task<(string Url, string FileName, string? Sha256, long? Size, int BuildId)> ResolvePaperAsync(string version, CancellationToken ct)
    {
        string endpoint = $"https://fill.papermc.io/v3/projects/paper/versions/{Uri.EscapeDataString(version)}/builds/latest";
        using JsonDocument doc = await GetJsonAsync(endpoint, ct).ConfigureAwait(false);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("downloads", out JsonElement downloads) ||
            !downloads.TryGetProperty("server:default", out JsonElement server) ||
            !server.TryGetProperty("url", out JsonElement urlEl) || urlEl.GetString() is not { Length: > 0 } url)
        {
            throw new InvalidOperationException($"Paper не предлагает сборку для версии {version}.");
        }

        string fileName = server.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() ?? $"paper-{version}.jar" : $"paper-{version}.jar";
        fileName = Path.GetFileName(fileName);
        string? sha256 = null;
        if (server.TryGetProperty("checksums", out JsonElement checksums) && checksums.TryGetProperty("sha256", out JsonElement sha))
            sha256 = sha.GetString();
        long? size = server.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.TryGetInt64(out long s) ? s : null;
        int buildId = root.TryGetProperty("id", out JsonElement idEl) && idEl.TryGetInt32(out int b) ? b : 0;
        return (url, fileName, sha256, size, buildId);
    }

    private async Task<List<string>> GetPurpurVersionsAsync(CancellationToken ct)
    {
        using JsonDocument doc = await GetJsonAsync("https://api.purpurmc.org/v2/purpur", ct).ConfigureAwait(false);
        var result = new List<string>();
        if (doc.RootElement.TryGetProperty("versions", out JsonElement versions) && versions.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in versions.EnumerateArray())
            {
                string? version = item.GetString();
                if (version != null) result.Add(version);
            }
        }
        result.Reverse();
        return result;
    }

    private async Task EnsurePurpurVersionAsync(string version, CancellationToken ct)
    {
        string url = $"https://api.purpurmc.org/v2/purpur/{Uri.EscapeDataString(version)}/latest";
        using JsonDocument doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("build", out _))
        {
            throw new InvalidOperationException($"Purpur не нашёл сборку для версии {version}.");
        }
    }

    private async Task<List<string>> GetFabricVersionsAsync(CancellationToken ct)
    {
        using JsonDocument doc = await GetJsonAsync("https://meta.fabricmc.net/v2/versions/game", ct).ConfigureAwait(false);
        var result = new List<string>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("stable", out JsonElement stable) && stable.GetBoolean() &&
                    item.TryGetProperty("version", out JsonElement version) && version.GetString() is { } v)
                {
                    result.Add(v);
                }
            }
        }
        return result;
    }

    private async Task<string> ResolveFabricLoaderAsync(string version, CancellationToken ct)
    {
        using JsonDocument doc = await GetJsonAsync($"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(version)}", ct).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            throw new InvalidOperationException($"Fabric не поддерживает версию {version}.");

        string? first = null;
        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("loader", out JsonElement loader) && loader.TryGetProperty("version", out JsonElement v))
            {
                string? loaderVersion = v.GetString();
                if (loaderVersion == null) continue;
                first ??= loaderVersion;
                if (loader.TryGetProperty("stable", out JsonElement stable) && stable.GetBoolean())
                    return loaderVersion;
            }
        }
        return first ?? throw new InvalidOperationException($"Не найден загрузчик Fabric для версии {version}.");
    }

    private async Task<long> DownloadFileAsync(
        string url,
        string destinationPath,
        string? expectedHash,
        HashAlgorithmName hashAlgorithm,
        long? knownSize,
        IProgress<CoreDownloadProgress>? progress,
        string displayName,
        CancellationToken ct)
    {
        string tempPath = destinationPath + ".part";
        try
        {
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestCts.CancelAfter(TimeSpan.FromMinutes(5));
            using HttpResponseMessage response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, requestCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Сервер загрузки вернул ошибку {(int)response.StatusCode} для {displayName}.");

            long? total = response.Content.Headers.ContentLength ?? knownSize;
            await using Stream source = await response.Content.ReadAsStreamAsync(requestCts.Token).ConfigureAwait(false);
            await using var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            using IncrementalHash hash = IncrementalHash.CreateHash(hashAlgorithm);
            byte[] buffer = new byte[81920];
            long received = 0;
            long lastReported = -1;

            while (true)
            {
                int read = await source.ReadAsync(buffer, requestCts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                await target.WriteAsync(buffer.AsMemory(0, read), requestCts.Token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                received += read;

                if (received - lastReported >= 256 * 1024 || received == total)
                {
                    lastReported = received;
                    double percent = total is > 0 ? Math.Clamp(received * 100.0 / total.Value, 0, 99.5) : -1;
                    string message = total is > 0
                        ? $"{displayName}: {FormatBytes(received)} из {FormatBytes(total.Value)}"
                        : $"{displayName}: загружено {FormatBytes(received)}";
                    progress?.Report(new CoreDownloadProgress(percent, message, received, total));
                }
            }

            await target.FlushAsync(requestCts.Token).ConfigureAwait(false);
            target.Close();

            if (!string.IsNullOrWhiteSpace(expectedHash))
            {
                string actual = Convert.ToHexString(hash.GetHashAndReset());
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Проверка целостности {displayName} не пройдена (контрольная сумма не совпадает).");
                }
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            progress?.Report(new CoreDownloadProgress(100, $"{displayName}: загрузка завершена ({FormatBytes(received)})", received, received));
            return received;
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException("Загрузка отменена или превысила лимит времени.", ct);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using HttpResponseMessage response = await _http.GetAsync(url, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Сервис загрузки вернул ошибку {(int)response.StatusCode}. Попробуйте позже или выберите другое ядро.");
            }
            string json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return JsonDocument.Parse(json);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Сервис загрузки не ответил вовремя. Проверьте подключение к интернету.");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Не удалось связаться с сервисом загрузки. Проверьте подключение к интернету.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Сервис загрузки вернул некорректный ответ.");
        }
    }

    private static bool IsPreRelease(string version)
    {
        string v = version.ToLowerInvariant();
        return v.Contains("rc") || v.Contains("pre") || v.Contains("snapshot") || v.Contains("beta") || v.Contains("alpha");
    }

    private static string SanitizeVersion(string version)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return new string(version.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["Б", "КБ", "МБ", "ГБ"];
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }
}
