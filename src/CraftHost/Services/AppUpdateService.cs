using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CraftHost.Services;

public sealed record AppUpdateCheckResult(
    string CurrentVersion,
    string LatestTag,
    string LatestVersion,
    bool IsUpdateAvailable,
    string ReleaseUrl,
    string? InstallerAssetUrl,
    string InstallerFileName,
    string? Sha256SumsUrl);

/// <summary>Проверка и скачивание официальных релизов CraftHost с GitHub (без самоперезаписи запущенного EXE).</summary>
public sealed class AppUpdateService : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    public AppUpdateService(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        _ownsHttp = http == null;
        if (!_http.DefaultRequestHeaders.UserAgent.Any()) _http.DefaultRequestHeaders.UserAgent.ParseAdd("CraftHost-Updater");
    }

    public static string GetCurrentVersion()
    {
        Version? v = Assembly.GetExecutingAssembly().GetName().Version;
        return v == null ? "2.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public async Task<AppUpdateCheckResult> CheckLatestAsync(string repository, CancellationToken ct = default)
    {
        repository = (repository ?? "").Trim();
        if (!Regex.IsMatch(repository, "^[A-Za-z0-9](?:[A-Za-z0-9-]*/[A-Za-z0-9._-]+)$"))
            throw new InvalidOperationException("Укажите репозиторий в формате owner/repo (например VishneviyLox/CraftHost).");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub вернул {(int)response.StatusCode} ({response.ReasonPhrase}). Проверьте репозиторий и наличие опубликованного релиза (не draft).");

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        JsonElement root = doc.RootElement;
        string tag = root.TryGetProperty("tag_name", out JsonElement t) ? t.GetString() ?? "" : "";
        string clean = tag.TrimStart('v', 'V');
        if (!Version.TryParse(clean.Length > 0 && clean.Count(c => c == '.') == 1 ? clean + ".0" : clean, out Version? latest))
            throw new InvalidOperationException($"Не удалось распознать версию релиза «{tag}» по SemVer.");
        string currentText = GetCurrentVersion();
        Version current = Version.TryParse(currentText, out Version? cur) ? cur : new Version(2, 0, 0);
        string releaseUrl = root.TryGetProperty("html_url", out JsonElement h) ? h.GetString() ?? "" : "";

        string? installerUrl = null, sumsUrl = null, zipUrl = null, installerName = "";
        if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement a in assets.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                string url = a.TryGetProperty("browser_download_url", out JsonElement u) ? u.GetString() ?? "" : "";
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                { installerUrl = url; installerName = name; }
                else if (name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase)) zipUrl = url;
                else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sumsUrl = url;
            }
        }
        string? chosenUrl = installerUrl ?? zipUrl;
        string chosenName = installerUrl != null ? installerName : (!string.IsNullOrWhiteSpace(zipUrl) ? $"CraftHost-{clean}-win-x64.zip" : "");
        bool isNewer = latest.CompareTo(current) > 0;
        return new AppUpdateCheckResult(currentText, tag, clean, isNewer, releaseUrl, chosenUrl, chosenName, sumsUrl);
    }

    public async Task<string> DownloadVerifiedAssetAsync(AppUpdateCheckResult check, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(check.InstallerAssetUrl))
            throw new InvalidOperationException("В релизе нет прикреплённого установщика или портативного ZIP — откройте страницу релиза на GitHub.");

        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CraftHost", "updates", SanitizeTag(check.LatestTag));
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, check.InstallerFileName);
        string part = target + ".part";
        using (var response = await _http.GetAsync(check.InstallerAssetUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            await using Stream input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] buf = new byte[65536];
            long readSum = 0;
            int last = -1;
            while (true)
            {
                int n = await input.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n == 0) break;
                await output.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                readSum += n;
                if (total is > 0)
                {
                    int pct = (int)(readSum * 100 / total.Value);
                    if (pct != last) { last = pct; progress?.Report(pct); }
                }
            }
            if (readSum < 100_000) throw new InvalidOperationException("Скачанный файл подозрительно маленький — установка отменена.");
        }
        File.Move(part, target, true);

        if (!string.IsNullOrWhiteSpace(check.Sha256SumsUrl))
        {
            string sumsText = await _http.GetStringAsync(check.Sha256SumsUrl, ct).ConfigureAwait(false);
            string? expectedLine = sumsText.Replace("\r", "").Split('\n').FirstOrDefault(l => l.TrimEnd().EndsWith(check.InstallerFileName, StringComparison.OrdinalIgnoreCase));
            string? expectedHash = expectedLine?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(expectedHash))
            {
                string actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false))).ToLowerInvariant();
                if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(target);
                    throw new InvalidOperationException("SHA-256 скачанного файла не совпал с SHA256SUMS.txt релиза — файл удалён.");
                }
            }
        }
        return target;
    }

    private static string SanitizeTag(string tag)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) tag = tag.Replace(c, '_');
        return string.IsNullOrWhiteSpace(tag) ? "latest" : tag;
    }

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
