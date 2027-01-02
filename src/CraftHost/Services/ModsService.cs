using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CraftHost.Services;

public sealed class ModItem
{
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "";
    public long SizeBytes { get; set; }
    public string SizeText { get; set; } = "";
    public bool IsEnabled { get; set; }
    public string ModId { get; set; } = "";
    public DateTime LastWriteTime { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string StatusText => IsEnabled ? "● Включён" : "○ Выключен";
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Media.Brush StatusBrush
    {
        get
        {
            var brush = new System.Windows.Media.SolidColorBrush(IsEnabled
                ? System.Windows.Media.Color.FromRgb(52, 211, 153)
                : System.Windows.Media.Color.FromRgb(148, 163, 184));
            brush.Freeze();
            return brush;
        }
    }
    [System.Text.Json.Serialization.JsonIgnore] public string ToggleText => IsEnabled ? "Выключить" : "Включить";
}

public sealed class ModsService
{
    public string GetModsDirectory(string serverDirectory)
        => Path.Combine(serverDirectory ?? "", "mods");

    public IReadOnlyList<ModItem> GetMods(string serverDirectory)
    {
        string modsDirectory = GetModsDirectory(serverDirectory);
        if (!Directory.Exists(modsDirectory)) return Array.Empty<ModItem>();

        var result = new List<ModItem>();
        foreach (string path in Directory.EnumerateFiles(modsDirectory, "*", SearchOption.TopDirectoryOnly)
                     .Where(IsModFileName)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var info = new FileInfo(path);
                string fileName = info.Name;
                bool enabled = !fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                string baseName = RemoveModExtension(fileName);
                string? modId = null;
                string? name = null;
                string? version = null;

                try
                {
                    using var zip = ZipFile.OpenRead(path);
                    ZipArchiveEntry? fabricEntry = zip.GetEntry("fabric.mod.json");
                    if (fabricEntry != null)
                    {
                        try
                        {
                            using Stream stream = fabricEntry.Open();
                            using JsonDocument doc = JsonDocument.Parse(stream);
                            JsonElement root = doc.RootElement;
                            modId = GetJsonString(root, "id");
                            name = GetJsonString(root, "name");
                            version = GetJsonString(root, "version");
                        }
                        catch
                        {
                            // Broken fabric.mod.json does not make the mod unusable.
                        }
                    }

                    if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(version))
                    {
                        ZipArchiveEntry? tomlEntry = zip.GetEntry("META-INF/mods.toml")
                                                     ?? zip.GetEntry("META-INF/neoforge.mods.toml");
                        if (tomlEntry != null)
                        {
                            try
                            {
                                using var reader = new StreamReader(tomlEntry.Open());
                                string toml = reader.ReadToEnd();
                                modId ??= ReadTomlValue(toml, "modId");
                                version ??= ReadTomlValue(toml, "version");
                                name ??= ReadTomlValue(toml, "displayName");
                            }
                            catch
                            {
                                // Fall back to the file name.
                            }
                        }
                    }
                }
                catch
                {
                    // A corrupt or non-zip jar is still listed and can be managed.
                }

                if (string.IsNullOrWhiteSpace(version) || version.StartsWith("${", StringComparison.Ordinal))
                    version = "";

                result.Add(new ModItem
                {
                    FilePath = path,
                    FileName = fileName,
                    DisplayName = string.IsNullOrWhiteSpace(name) ? baseName : Truncate(name, 200),
                    Version = Truncate(version ?? "", 100),
                    SizeBytes = info.Length,
                    SizeText = FormatSize(info.Length),
                    IsEnabled = enabled,
                    ModId = Truncate(modId ?? "", 200),
                    LastWriteTime = info.LastWriteTime
                });
            }
            catch
            {
                // A file disappearing or becoming unreadable must not fail the whole listing.
            }
        }

        return result;
    }

    public void SetEnabled(string modFilePath, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(modFilePath) || !File.Exists(modFilePath))
            throw new FileNotFoundException("Файл мода не найден.", modFilePath);
        if (!IsModFileName(modFilePath))
            throw new ArgumentException("Ожидался файл мода .jar или .jar.disabled.", nameof(modFilePath));

        string fullPath = Path.GetFullPath(modFilePath);
        bool currentlyEnabled = !fullPath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
        if (currentlyEnabled == enabled) return;

        string targetPath = enabled
            ? fullPath.Substring(0, fullPath.Length - ".disabled".Length)
            : fullPath + ".disabled";
        if (File.Exists(targetPath))
            throw new IOException($"Целевой файл уже существует: {targetPath}");

        File.Move(fullPath, targetPath);
    }

    public void DeleteMod(string modFilePath)
    {
        if (string.IsNullOrWhiteSpace(modFilePath))
            throw new ArgumentException("Путь к моду пуст.", nameof(modFilePath));

        string fullPath = Path.GetFullPath(modFilePath);
        string? parent = Path.GetDirectoryName(fullPath);
        if (parent == null || !string.Equals(Path.GetFileName(parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "mods", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Мод должен находиться непосредственно в каталоге mods.", nameof(modFilePath));
        if (!IsModFileName(fullPath))
            throw new ArgumentException("Разрешено удалять только файлы .jar или .jar.disabled.", nameof(modFilePath));

        File.Delete(fullPath);
    }

    public IReadOnlyList<string> AddModFiles(string serverDirectory, IEnumerable<string> sourceFiles)
    {
        if (string.IsNullOrWhiteSpace(serverDirectory))
            throw new ArgumentException("Каталог сервера не указан.", nameof(serverDirectory));
        if (sourceFiles == null) throw new ArgumentNullException(nameof(sourceFiles));

        string modsDirectory = GetModsDirectory(serverDirectory);
        Directory.CreateDirectory(modsDirectory);
        var destinations = new List<string>();

        foreach (string source in sourceFiles)
        {
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                throw new FileNotFoundException("Файл мода не найден.", source);
            if (!source.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Можно добавлять только .jar файлы: {Path.GetFileName(source)}", nameof(sourceFiles));

            string sourceFull = Path.GetFullPath(source);
            string destination = Path.Combine(modsDirectory, Path.GetFileName(sourceFull));
            if (string.Equals(sourceFull, Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            {
                destinations.Add(destination);
                continue;
            }

            if (File.Exists(destination))
            {
                string baseName = Path.GetFileNameWithoutExtension(destination);
                int index = 1;
                string candidate;
                do
                {
                    candidate = Path.Combine(modsDirectory, $"{baseName} ({index++}).jar");
                } while (File.Exists(candidate));
                destination = candidate;
            }

            File.Copy(sourceFull, destination, false);
            destinations.Add(destination);
        }

        return destinations;
    }

    private static bool IsModFileName(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);
    }

    private static string RemoveModExtension(string name)
    {
        if (name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
            return name.Substring(0, name.Length - ".jar.disabled".Length);
        if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            return name.Substring(0, name.Length - 4);
        return name;
    }

    private static string? GetJsonString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out JsonElement value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadTomlValue(string toml, string key)
    {
        Match match = Regex.Match(toml, $@"(?m)^\s*{Regex.Escape(key)}\s*=\s*[""']([^""'\r\n]+)[""']");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.##} ГБ";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):0.##} МБ";
        if (bytes >= 1024) return $"{bytes / 1024d:0.##} КБ";
        return $"{bytes} Б";
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value.Substring(0, maxLength);
}
