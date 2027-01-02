using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CraftHost.Services;

/// <summary>Готовит server-icon.png строго 64×64 — Minecraft сам показывает этот файл в списке серверов.</summary>
public static class ServerIconService
{
    public const int IconSize = 64;

    public static string GetIconPath(string serverDirectory) => Path.Combine(serverDirectory, "server-icon.png");

    public static string SaveAsMinecraftIcon(string sourceImagePath, string serverDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourceImagePath) || !File.Exists(sourceImagePath))
            throw new FileNotFoundException("Файл картинки для аватара не найден.", sourceImagePath);
        if (string.IsNullOrWhiteSpace(serverDirectory))
            throw new InvalidOperationException("Не указана папка сервера.");

        var sourceUri = new Uri(Path.GetFullPath(sourceImagePath), UriKind.Absolute);
        BitmapDecoder decoder = BitmapDecoder.Create(sourceUri, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
        BitmapFrame frame = decoder.Frames[0];
        int side = Math.Min(frame.PixelWidth, frame.PixelHeight);
        if (side < 16) throw new InvalidOperationException("Картинка слишком маленькая — выберите изображение хотя бы 64×64 пикселей.");

        int offsetX = (frame.PixelWidth - side) / 2;
        int offsetY = (frame.PixelHeight - side) / 2;
        var cropped = new CroppedBitmap(frame, new Int32Rect(offsetX, offsetY, side, side));
        cropped.Freeze();

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(cropped, new Rect(0, 0, IconSize, IconSize));
        }

        var target = new RenderTargetBitmap(IconSize, IconSize, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        Directory.CreateDirectory(serverDirectory);
        string finalPath = GetIconPath(serverDirectory);
        string tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) encoder.Save(fs);
        File.Move(tempPath, finalPath, overwrite: true);
        return finalPath;
    }

    public static void RemoveIcon(string serverDirectory)
    {
        string path = GetIconPath(serverDirectory);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>Загружает PNG без блокировки файла сервером и без кэша старой картинки.</summary>
    public static ImageSource? LoadForUi(string serverDirectory)
    {
        string path = GetIconPath(serverDirectory);
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
            BitmapFrame frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch { return null; }
    }
}
