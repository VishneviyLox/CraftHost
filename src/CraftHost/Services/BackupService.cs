using System.Diagnostics;
using System.IO.Compression;
using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>Создание, восстановление и ротация резервных копий сервера (ZIP).</summary>
public sealed class BackupService
{
    private static readonly string[] ExcludedTopDirectories = ["logs", "crash-reports", "cache"];

    public event Action<BackupInfo>? BackupCreated;

    public static string GetBackupDirectory(string serverDirectory) => Path.Combine(serverDirectory, "backups");

    public IReadOnlyList<BackupInfo> ListBackups(string backupDirectory)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
            return Array.Empty<BackupInfo>();

        try
        {
            return new DirectoryInfo(backupDirectory)
                .EnumerateFiles("*.zip", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(ToInfo)
                .ToList();
        }
        catch
        {
            return Array.Empty<BackupInfo>();
        }
    }

    public async Task<BackupInfo> CreateBackupAsync(
        string serverDirectory,
        string backupDirectory,
        string prefix = "backup",
        int retentionCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverDirectory) || !Directory.Exists(serverDirectory))
            throw new InvalidOperationException("Папка сервера не найдена — создавать резервную копию не из чего.");

        string serverRoot = Path.GetFullPath(serverDirectory);
        string backupRoot = Path.GetFullPath(backupDirectory);
        Directory.CreateDirectory(backupRoot);

        string safePrefix = SanitizePrefix(prefix);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string fileName = $"{safePrefix}_{stamp}.zip";
        string finalPath = Path.Combine(backupRoot, fileName);
        int suffix = 1;
        while (File.Exists(finalPath))
        {
            fileName = $"{safePrefix}_{stamp}_{suffix++}.zip";
            finalPath = Path.Combine(backupRoot, fileName);
        }

        string tempPath = finalPath + ".tmp";
        try
        {
            await Task.Run(() => CreateZip(serverRoot, backupRoot, tempPath, cancellationToken), cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }

        var info = ToInfo(new FileInfo(finalPath));
        ApplyRetention(backupRoot, retentionCount);
        BackupCreated?.Invoke(info);
        return info;
    }

    public async Task RestoreAsync(string backupFile, string serverDirectory, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(backupFile))
            throw new FileNotFoundException("Файл резервной копии не найден.", backupFile);
        if (string.IsNullOrWhiteSpace(serverDirectory))
            throw new InvalidOperationException("Не указана папка сервера.");

        string serverRoot = Path.GetFullPath(serverDirectory);
        Directory.CreateDirectory(serverRoot);
        string rootWithSeparator = serverRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        await Task.Run(() =>
        {
            using ZipArchive archive = ZipFile.OpenRead(backupFile);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                string destination = Path.GetFullPath(Path.Combine(serverRoot, relative));

                // Защита от Zip Slip: запись не должна выйти за пределы папки сервера.
                if (!destination.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(destination, serverRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                string? parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                using Stream source = entry.Open();
                using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                source.CopyTo(target);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public void DeleteBackup(string backupFile)
    {
        if (File.Exists(backupFile)) File.Delete(backupFile);
    }

    private static void CreateZip(string serverRoot, string backupRoot, string tempPath, CancellationToken cancellationToken)
    {
        string backupRootWithSeparator = backupRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(fileStream, ZipArchiveMode.Create);
        foreach (string file in Directory.EnumerateFiles(serverRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.GetFullPath(file);

            if (fullPath.StartsWith(backupRootWithSeparator, StringComparison.OrdinalIgnoreCase)) continue;

            string relative = Path.GetRelativePath(serverRoot, fullPath);
            string firstSegment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (ExcludedTopDirectories.Contains(firstSegment, StringComparer.OrdinalIgnoreCase)) continue;
            if (relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                using var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                ZipArchiveEntry entry = archive.CreateEntry(relative.Replace('\\', '/'), CompressionLevel.Optimal);
                entry.LastWriteTime = File.GetLastWriteTime(fullPath);
                using Stream target = entry.Open();
                source.CopyTo(target);
            }
            catch (IOException ex)
            {
                Debug.WriteLine($"Backup skipped {relative}: {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                Debug.WriteLine($"Backup skipped {relative}: {ex.Message}");
            }
        }
    }

    private static void ApplyRetention(string backupRoot, int retentionCount)
    {
        if (retentionCount <= 0) return;
        try
        {
            foreach (FileInfo old in new DirectoryInfo(backupRoot)
                         .EnumerateFiles("*.zip", SearchOption.TopDirectoryOnly)
                         .OrderByDescending(f => f.LastWriteTimeUtc)
                         .Skip(retentionCount))
            {
                old.Delete();
            }
        }
        catch
        {
            // Ротация не должна ломать создание бэкапа.
        }
    }

    private static BackupInfo ToInfo(FileInfo file) => new()
    {
        FileName = file.Name,
        FullPath = file.FullName,
        CreatedAt = file.LastWriteTime,
        SizeBytes = file.Length
    };

    private static string SanitizePrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return "backup";
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new(prefix.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray());
        string result = cleaned.Trim('_', '.');
        return string.IsNullOrEmpty(result) ? "backup" : result;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
