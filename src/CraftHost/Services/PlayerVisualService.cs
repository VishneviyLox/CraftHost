using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CraftHost.Services;

/// <summary>
/// Загружает аватары игроков и 3D-изображение персонажа (по нику) с mc-heads.net и кэширует на диск.
/// Если интернета/изображения нет — возвращает null (интерфейс показывает заглушку).
/// </summary>
public sealed class PlayerVisualService
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly string _cacheDir;

    public PlayerVisualService(AppPaths paths)
    {
        _cacheDir = Path.Combine(paths.AppDataDirectory, "avatars", "players");
        try { Directory.CreateDirectory(_cacheDir); } catch { /* ignore */ }
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "CraftHost/1.7");
    }

    public Task<ImageSource?> GetAvatarAsync(string name) => GetImageAsync(name, "avatar", "https://mc-heads.net/avatar/{0}/64");

    public Task<ImageSource?> GetBodyAsync(string name) => GetImageAsync(name, "body", "https://mc-heads.net/body/{0}/140");

    private async Task<ImageSource?> GetImageAsync(string name, string kind, string urlFormat)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => !(char.IsLetterOrDigit(c) || c == '_' || c == '-'))) return null;
        string safe = name.Trim();
        string cacheFile = Path.Combine(_cacheDir, $"{kind}_{safe}.png");
        try
        {
            if (!File.Exists(cacheFile) || new FileInfo(cacheFile).Length < 100)
            {
                string url = string.Format(urlFormat, Uri.EscapeDataString(safe));
                byte[] bytes = await _http.GetByteArrayAsync(url).ConfigureAwait(false);
                if (bytes.Length > 100) await File.WriteAllBytesAsync(cacheFile, bytes).ConfigureAwait(false);
            }
            if (!File.Exists(cacheFile)) return null;
            byte[] data = await File.ReadAllBytesAsync(cacheFile).ConfigureAwait(false);
            return CreateFrozen(data);
        }
        catch
        {
            // Если сети нет, но есть старая кэшированная картинка — используем её.
            try
            {
                if (File.Exists(cacheFile))
                {
                    byte[] data = await File.ReadAllBytesAsync(cacheFile).ConfigureAwait(false);
                    return CreateFrozen(data);
                }
            }
            catch { /* ignore */ }
            return null;
        }
    }

    private static ImageSource? CreateFrozen(byte[] bytes)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.StreamSource = new MemoryStream(bytes);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
