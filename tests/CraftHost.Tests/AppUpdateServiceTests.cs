using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CraftHost.Services;

namespace CraftHost.Tests;

public static class AppUpdateServiceTests
{
    public static async Task RunAsync()
    {
        byte[] payload = new byte[150_000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);
        payload[0] = (byte)'M'; payload[1] = (byte)'Z';
        string hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        string assetName = "CraftHost-Setup-9.8.7.exe";
        string assetUrl = "https://gh.example/CraftHost-Setup-9.8.7.exe";
        string sumsUrl = "https://gh.example/SHA256SUMS.txt";
        string sums = $"{hash}  {assetName}\n";
        bool corruptSums = false;

        var handler = new StubHandler(req =>
        {
            string u = req.RequestUri!.ToString();
            if (u.Contains("api.github.com/repos/VishneviyLox/CraftHost/releases/latest"))
            {
                string json = JsonSerializer.Serialize(new
                {
                    tag_name = "v9.8.7", html_url = "https://github.com/VishneviyLox/CraftHost/releases/tag/v9.8.7",
                    assets = new[]
                    {
                        new { name = assetName, browser_download_url = assetUrl },
                        new { name = "SHA256SUMS.txt", browser_download_url = sumsUrl }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (u == assetUrl) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            if (u == sumsUrl) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(corruptSums ? new string('0', 64) + "  " + assetName : sums, Encoding.UTF8) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var service = new AppUpdateService(http);
        string updateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CraftHost", "updates", "v9.8.7");
        try
        {
            AppUpdateCheckResult result = await service.CheckLatestAsync("VishneviyLox/CraftHost");
            Assert(result.IsUpdateAvailable && result.LatestVersion == "9.8.7" && result.InstallerAssetUrl == assetUrl, "проверка релиза выбрала неверную версию или файл");
            string file = await service.DownloadVerifiedAssetAsync(result);
            Assert(File.Exists(file) && new FileInfo(file).Length == payload.Length, "скачанный файл установщика повреждён");

            corruptSums = true;
            bool rejected = false;
            try { await service.DownloadVerifiedAssetAsync(result); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected && !File.Exists(file), "неверный SHA256SUMS не остановил установку или файл не удалён");
        }
        finally
        {
            try { if (Directory.Exists(updateDir)) Directory.Delete(updateDir, true); } catch { }
        }
    }

    private static void Assert(bool cond, string msg) { if (!cond) throw new InvalidOperationException("Assertion failed: " + msg); }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(_fn(request));
    }
}
