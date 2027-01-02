using System.IO.Compression;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CraftHost.Services;

/// <summary>
/// Достаёт иконки предметов из ресурсов сборки: jar-модов сервера, KubeJS и (опционально) клиентских ресурсов.
/// Индексы неизменяемы и кэшируются по отпечатку папки сервера, поэтому переключение профилей не подменяет чужие иконки.
/// </summary>
public sealed class ItemIconService
{
    private const int MaxCachedIndexes = 4;
    private const int MaxIconCachePerIndex = 1500;

    private readonly SettingsService _settingsService;
    private readonly object _sync = new();
    private readonly Dictionary<string, IconIndex> _indexes = new(StringComparer.Ordinal);
    private readonly List<string> _indexOrder = new();
    private readonly Dictionary<string, SemaphoreSlim> _keyLocks = new(StringComparer.Ordinal);
    private IconIndex? _current;

    private sealed class IconIndex
    {
        public required string Key { get; init; }
        public required string ServerDir { get; init; }
        public bool IncludeClientAssets { get; init; }
        public string MinecraftVersion { get; init; } = "";
        public Dictionary<string, IconEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ByFileName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ImageSource?> IconCache { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct IconEntry(string SourceFile, string EntryName);

    private static readonly string[] ToolSuffixes =
    [
        "wrench", "sword", "pickaxe", "axe", "shovel", "hoe", "hammer", "mining_hammer", "file", "saw",
        "screwdriver", "wire_cutter", "crowbar", "knife", "butchery_knife", "plunger", "mortar", "soft_hammer",
        "scythe", "mallet", "rolling_pin", "spade", "drill", "chainsaw", "buzzsaw", "turbine_blade", "turbine_rotor"
    ];

    public ItemIconService(SettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    public Task EnsureIndexAsync(bool includeClientAssets = true)
    {
        string serverDir = _settingsService.Settings.Server.ServerDirectory;
        return EnsureIndexCoreAsync(serverDir, includeClientAssets, _settingsService.Settings.Server.MinecraftVersion, CancellationToken.None);
    }

    public Task EnsureIndexForAsync(string serverDirectory, bool includeClientAssets = false, CancellationToken ct = default, string? minecraftVersion = null)
    {
        string? version = string.IsNullOrWhiteSpace(minecraftVersion) ? ResolveVersionForDirectory(serverDirectory) : minecraftVersion;
        return EnsureIndexCoreAsync(serverDirectory, includeClientAssets, version, ct);
    }

    private string? ResolveVersionForDirectory(string serverDirectory)
    {
        string dir = NormalizeDir(serverDirectory);
        string? v = _settingsService.Settings.Profiles.FirstOrDefault(p => NormalizeDir(p.Settings.ServerDirectory) == dir)?.Settings.MinecraftVersion;
        if (!string.IsNullOrWhiteSpace(v)) return v;
        return NormalizeDir(_settingsService.Settings.Server.ServerDirectory) == dir ? _settingsService.Settings.Server.MinecraftVersion : null;
    }

    private async Task EnsureIndexCoreAsync(string serverDirectory, bool includeClientAssets, string? minecraftVersion, CancellationToken ct)
    {
        string key = ComputeIndexKey(serverDirectory, includeClientAssets);
        lock (_sync)
        {
            if (TryGetIndexLocked(key, out IconIndex? cached))
            {
                _current = cached;
                return;
            }
        }

        SemaphoreSlim gate;
        lock (_sync)
        {
            if (!_keyLocks.TryGetValue(key, out gate!))
            {
                gate = new SemaphoreSlim(1, 1);
                _keyLocks[key] = gate;
            }
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (TryGetIndexLocked(key, out IconIndex? cached))
                {
                    _current = cached;
                    return;
                }
            }

            IconIndex built = await Task.Run(() => BuildIndex(key, serverDirectory, includeClientAssets, minecraftVersion), ct).ConfigureAwait(false);
            lock (_sync)
            {
                if (!_indexes.ContainsKey(key))
                    _indexOrder.Add(key);
                _indexes[key] = built;
                while (_indexOrder.Count > MaxCachedIndexes)
                {
                    string oldest = _indexOrder[0];
                    _indexOrder.RemoveAt(0);
                    _indexes.Remove(oldest);
                }
                _current = built;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryGetIndexLocked(string key, out IconIndex? index)
    {
        if (_indexes.TryGetValue(key, out index))
        {
            _indexOrder.Remove(key);
            _indexOrder.Add(key);
            return true;
        }
        index = null;
        return false;
    }

    private static string ComputeIndexKey(string serverDirectory, bool includeClientAssets)
    {
        return $"{NormalizeDir(serverDirectory)}|{includeClientAssets}|{ItemCatalogService.ComputeStamp(serverDirectory)}";
    }

    private static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        try
        {
            return Path.GetFullPath(dir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return dir.Trim();
        }
    }

    public void Invalidate(string? serverDirectory = null)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(serverDirectory))
            {
                _indexes.Clear();
                _indexOrder.Clear();
                _current = null;
                return;
            }
            string dir = NormalizeDir(serverDirectory);
            var keys = _indexes.Values.Where(i => string.Equals(i.ServerDir, dir, StringComparison.OrdinalIgnoreCase)).Select(i => i.Key).ToList();
            foreach (string k in keys)
            {
                _indexes.Remove(k);
                _indexOrder.Remove(k);
            }
            if (_current != null && string.Equals(_current.ServerDir, dir, StringComparison.OrdinalIgnoreCase))
                _current = null;
        }
    }

    /// <summary>Возвращает иконку предмета для активного сервера или null, если индекс ещё не построен/принадлежит другому серверу.</summary>
    public ImageSource? GetIcon(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        string activeDir = NormalizeDir(_settingsService.Settings.Server.ServerDirectory);
        IconIndex? snap;
        lock (_sync)
        {
            snap = _current;
        }
        // Никогда не отдаём иконку из индекса другой папки сервера (даже пока идёт переключение профиля).
        if (snap == null || !string.Equals(snap.ServerDir, activeDir, StringComparison.OrdinalIgnoreCase)) return null;
        return ResolveCached(snap, itemId.Trim().ToLowerInvariant());
    }

    /// <summary>Возвращает иконку из уже построенного индекса указанной папки с совпадающим отпечатком, иначе null.</summary>
    public ImageSource? GetIconFor(string itemId, string serverDirectory, bool includeClientAssets = false, string? minecraftVersion = null)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        string key = ComputeIndexKey(serverDirectory, includeClientAssets);
        IconIndex snap;
        lock (_sync)
        {
            IconIndex? found = _indexes.TryGetValue(key, out var exact) && (string.IsNullOrEmpty(minecraftVersion) || exact.MinecraftVersion == minecraftVersion) ? exact : null;
            if (found == null)
            {
                string dir = NormalizeDir(serverDirectory);
                foreach (string k in Enumerable.Reverse(_indexOrder))
                    if (_indexes.TryGetValue(k, out var candidate) && candidate.IncludeClientAssets == includeClientAssets && (string.IsNullOrEmpty(minecraftVersion) || candidate.MinecraftVersion == minecraftVersion) && string.Equals(candidate.ServerDir, dir, StringComparison.OrdinalIgnoreCase))
                    { found = candidate; break; }
            }
            if (found == null) return null;
            snap = found;
        }
        return ResolveCached(snap, itemId.Trim().ToLowerInvariant());
    }

    private static ImageSource? ResolveCached(IconIndex snap, string id)
    {
        lock (snap.IconCache)
        {
            if (snap.IconCache.TryGetValue(id, out ImageSource? cached)) return cached;
            if (snap.Missing.Contains(id)) return null;
            ImageSource? icon = ResolveIcon(snap, id);
            if (snap.IconCache.Count >= MaxIconCachePerIndex) snap.IconCache.Clear();
            snap.IconCache[id] = icon;
            if (icon == null) snap.Missing.Add(id);
            return icon;
        }
    }

    private static IconIndex BuildIndex(string key, string serverDirectory, bool includeClientAssets, string? minecraftVersion)
    {
        var index = new IconIndex { Key = key, ServerDir = NormalizeDir(serverDirectory), IncludeClientAssets = includeClientAssets, MinecraftVersion = minecraftVersion ?? "" };

        // 0. KubeJS-ресурсы (kubejs/assets): переопределения и кастомные текстуры пака имеют наивысший приоритет.
        if (!string.IsNullOrWhiteSpace(serverDirectory))
            ScanAssetsDirectory(index, Path.Combine(serverDirectory, "kubejs", "assets"));
        if (includeClientAssets)
        {
            foreach (string mcDir in CandidateMinecraftDirs())
                ScanAssetsDirectory(index, Path.Combine(mcDir, "kubejs", "assets"));
        }

        // 1. Моды сервера (приоритет; только включённые *.jar), затем моды клиента и клиентские jar/ассеты.
        foreach (string modsDir in GetModDirectories(serverDirectory, includeClientAssets))
            ScanJars(index, modsDir, "*.jar");

        if (!string.IsNullOrWhiteSpace(serverDirectory))
        {
            ScanJars(index, serverDirectory, "*.jar");
            // Ресурспаки и глобальные паки самого сервера (не чужого клиента).
            foreach (string packDir in new[] { "resourcepacks", "global_packs", "overrides/resourcepacks" })
            {
                string full = Path.Combine(serverDirectory, packDir);
                if (!Directory.Exists(full)) continue;
                try
                {
                    foreach (string archive in Directory.EnumerateFiles(full, "*.zip", SearchOption.AllDirectories))
                        try { if (new FileInfo(archive).Length <= 300L * 1024 * 1024) ScanJar(index, archive); } catch { }
                    foreach (string jar in Directory.EnumerateFiles(full, "*.jar", SearchOption.AllDirectories))
                        try { if (new FileInfo(jar).Length <= 300L * 1024 * 1024) ScanJar(index, jar); } catch { }
                }
                catch { }
            }
        }

        // Текстуры и модели игры строго той версии Minecraft, на которой сервер: ищем клиентский JAR
        // в лаунчерных папках (в т.ч. "Forge 1.20.1") и точный assetIndex из JSON версии.
        ScanExactVersionGameResources(index, minecraftVersion);

        if (includeClientAssets)
        {
            foreach (string mcDir in CandidateMinecraftDirs())
            {
                try
                {
                    string versionsDir = Path.Combine(mcDir, "versions");
                    if (Directory.Exists(versionsDir))
                    {
                        foreach (string versionDir in Directory.EnumerateDirectories(versionsDir))
                        {
                            foreach (string jar in Directory.EnumerateFiles(versionDir, "*.jar", SearchOption.TopDirectoryOnly))
                            {
                                try
                                {
                                    if (new FileInfo(jar).Length > 300L * 1024 * 1024) continue;
                                    ScanJar(index, jar);
                                }
                                catch { /* повреждённый/занятый jar пропускаем */ }
                            }
                        }
                    }
                }
                catch { /* ignore */ }

                ScanVanillaAssets(index, mcDir);
            }
        }

        // Индекс по имени файла — для эвристики динамических предметов (gtceu:..._ingot → ingot.png).
        foreach (string entryKey in index.Entries.Keys)
        {
            if (!entryKey.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
            if (!entryKey.Contains("/textures/item/", StringComparison.OrdinalIgnoreCase) && !entryKey.Contains("/textures/block/", StringComparison.OrdinalIgnoreCase)) continue;
            string file = entryKey[(entryKey.LastIndexOf('/') + 1)..];
            if (!index.ByFileName.ContainsKey(file)) index.ByFileName[file] = entryKey;
            // Предпочитаем dull-текстуры GTCEu как самые нейтральные.
            if (entryKey.Contains("/material_sets/dull/", StringComparison.OrdinalIgnoreCase)) index.ByFileName[file] = entryKey;
        }
        return index;
    }

    private static IEnumerable<string> GetModDirectories(string serverDirectory, bool includeClientAssets)
    {
        if (!string.IsNullOrWhiteSpace(serverDirectory))
        {
            string serverMods = Path.Combine(serverDirectory, "mods");
            if (Directory.Exists(serverMods)) yield return serverMods;
        }
        if (!includeClientAssets) yield break;
        foreach (string mcDir in CandidateMinecraftDirs())
        {
            string mods = Path.Combine(mcDir, "mods");
            if (Directory.Exists(mods)) yield return mods;
        }
    }

    private static readonly object LaunchersSync = new();
    private static List<string>? _launcherRootsCache;
    private static DateTime _launcherRootsCachedAtUtc;
    private static string? _launcherRootsEnvSnapshot;

    internal static IEnumerable<string> LauncherRootDirectories()
    {
        lock (LaunchersSync)
        {
            string? currentExtra = Environment.GetEnvironmentVariable("CRAFTHOST_MINECRAFT_ROOTS");
            if (_launcherRootsCache != null && DateTime.UtcNow - _launcherRootsCachedAtUtc < TimeSpan.FromMinutes(10) &&
                string.Equals(_launcherRootsEnvSnapshot, currentExtra, StringComparison.Ordinal))
                return _launcherRootsCache.ToList();
            var roots = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minecraft"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft")
            };
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    string root = drive.RootDirectory.FullName;
                    string standard = Path.Combine(root, ".minecraft");
                    roots.Add(standard);
                    roots.Add(Path.Combine(standard, "game"));
                    roots.Add(Path.Combine(root, "game"));
                    string[] children;
                    try { children = Directory.GetDirectories(root); } catch { continue; }
                    foreach (string child in children)
                    {
                        string name = Path.GetFileName(child);
                        if (name.StartsWith("$", StringComparison.Ordinal) || name.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Program Files", StringComparison.OrdinalIgnoreCase) || name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase)) continue;
                        string nested = Path.Combine(child, ".minecraft");
                        if (Directory.Exists(nested)) roots.Add(nested);
                        if (Directory.Exists(Path.Combine(child, "versions")) || Directory.Exists(Path.Combine(child, "assets", "indexes")))
                            roots.Add(child);
                        string gameSub = Path.Combine(child, "game");
                        if (Directory.Exists(Path.Combine(gameSub, "versions")) || Directory.Exists(Path.Combine(gameSub, "assets", "indexes")))
                            roots.Add(gameSub);
                    }
                }
            }
            catch { }
            string? extraRoots = Environment.GetEnvironmentVariable("CRAFTHOST_MINECRAFT_ROOTS");
            if (!string.IsNullOrWhiteSpace(extraRoots))
                foreach (string extra in extraRoots.Split(';', StringSplitOptions.RemoveEmptyEntries)) roots.Add(extra.Trim());
            _launcherRootsCache = roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _launcherRootsCachedAtUtc = DateTime.UtcNow;
            _launcherRootsEnvSnapshot = currentExtra;
            return _launcherRootsCache.ToList();
        }
    }

    internal static bool VersionFolderMatches(string folderName, string version)
    {
        int at = folderName.IndexOf(version, StringComparison.OrdinalIgnoreCase);
        while (at >= 0)
        {
            char before = at == 0 ? ' ' : folderName[at - 1];
            int end = at + version.Length;
            char after = end >= folderName.Length ? ' ' : folderName[end];
            bool okBefore = !char.IsDigit(before) && before != '.';
            bool okAfter = !char.IsDigit(after) && after != '.';
            if (okBefore && okAfter) return true;
            at = folderName.IndexOf(version, at + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static void ScanExactVersionGameResources(IconIndex index, string? minecraftVersion)
    {
        if (string.IsNullOrWhiteSpace(minecraftVersion)) return;
        foreach (string root in LauncherRootDirectories())
        {
            string versionsRoot = Path.Combine(root, "versions");
            if (!Directory.Exists(versionsRoot)) continue;
            string[] dirs;
            try { dirs = Directory.GetDirectories(versionsRoot); } catch { continue; }
            foreach (string dir in dirs.Where(d => VersionFolderMatches(Path.GetFileName(d), minecraftVersion)))
            {
                try
                {
                    foreach (string jar in Directory.EnumerateFiles(dir, "*.jar", SearchOption.TopDirectoryOnly))
                    {
                        try { if (new FileInfo(jar).Length <= 400L * 1024 * 1024) ScanJar(index, jar); } catch { }
                    }
                    // Индекс ресурсов берём по assetIndex.id из JSON этой версии (учитывая inheritsFrom).
                    string? assetIndexId = ReadAssetIndexId(root, dir, depth: 0);
                    if (!string.IsNullOrWhiteSpace(assetIndexId)) ScanVanillaAssetsById(index, root, assetIndexId);
                }
                catch { }
            }
        }
    }

    internal static string? ReadAssetIndexId(string root, string versionDir, int depth)
    {
        if (depth > 4) return null;
        foreach (string json in Directory.EnumerateFiles(versionDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(json));
                JsonElement r = doc.RootElement;
                if (r.TryGetProperty("assetIndex", out JsonElement ai) && ai.TryGetProperty("id", out JsonElement idEl) && !string.IsNullOrWhiteSpace(idEl.GetString()))
                    return idEl.GetString();
                if (r.TryGetProperty("assetIndex", out JsonElement plain) && plain.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(plain.GetString()))
                    return plain.GetString();
                if (r.TryGetProperty("inheritsFrom", out JsonElement inh) && !string.IsNullOrWhiteSpace(inh.GetString()))
                {
                    string parentDir = Path.Combine(root, "versions", inh.GetString()!);
                    if (Directory.Exists(parentDir))
                    {
                        string? inherited = ReadAssetIndexId(root, parentDir, depth + 1);
                        if (!string.IsNullOrWhiteSpace(inherited)) return inherited;
                    }
                }
            }
            catch { }
        }
        return null;
    }

    private static void ScanVanillaAssetsById(IconIndex index, string minecraftDir, string indexId)
    {
        try
        {
            string indexFile = Path.Combine(minecraftDir, "assets", "indexes", indexId + ".json");
            string objectsDir = Path.Combine(minecraftDir, "assets", "objects");
            if (!File.Exists(indexFile) || !Directory.Exists(objectsDir)) return;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(indexFile));
            if (!doc.RootElement.TryGetProperty("objects", out JsonElement objects) || objects.ValueKind != JsonValueKind.Object) return;
            foreach (JsonProperty prop in objects.EnumerateObject())
            {
                string key = prop.Name;
                if (!key.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !key.Contains("/models/", StringComparison.OrdinalIgnoreCase)) continue;
                if (!prop.Value.TryGetProperty("hash", out JsonElement hashEl) || hashEl.GetString() is not { Length: >= 2 } hash) continue;
                string assetKey = "assets/" + key;
                if (index.Entries.ContainsKey(assetKey)) continue;
                string objectFile = Path.Combine(objectsDir, hash[..2], hash);
                if (File.Exists(objectFile)) index.Entries[assetKey] = new IconEntry(objectFile, "");
            }
        }
        catch { }
    }

    private static IEnumerable<string> CandidateMinecraftDirs()
    {
        var dirs = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minecraft"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft")
        };
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    dirs.Add(Path.Combine(drive.RootDirectory.FullName, ".minecraft"));
            }
        }
        catch { /* ignore */ }
        return dirs;
    }

    /// <summary>Индексирует распакованные ресурсы (kubejs/assets или resourcepack): png-текстуры и json-модели.</summary>
    private static void ScanAssetsDirectory(IconIndex index, string assetsDir)
    {
        if (string.IsNullOrWhiteSpace(assetsDir) || !Directory.Exists(assetsDir)) return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
            {
                bool isPng = file.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
                bool isModel = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && file.Contains($"{Path.DirectorySeparatorChar}models{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
                if (!isPng && !isModel) continue;
                string relative = Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
                string key = "assets/" + relative;
                if (!index.Entries.ContainsKey(key)) index.Entries[key] = new IconEntry(file, "");
            }
        }
        catch { /* ignore */ }
    }

    private static void ScanJars(IconIndex index, string directory, string pattern)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (string jar in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (new FileInfo(jar).Length > 300L * 1024 * 1024) continue;
                    ScanJar(index, jar);
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private static void ScanJar(IconIndex index, string jarPath)
    {
        using ZipArchive zip = ZipFile.OpenRead(jarPath);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) continue;
            bool isPng = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            bool isModel = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                           (name.Contains("/models/", StringComparison.OrdinalIgnoreCase) || name.Contains("/items/", StringComparison.OrdinalIgnoreCase));
            if (!isPng && !isModel) continue;
            if (!index.Entries.ContainsKey(name)) index.Entries[name] = new IconEntry(jarPath, name);
        }
    }

    private static void ScanVanillaAssets(IconIndex index, string minecraftDir)
    {
        try
        {
            string indexesDir = Path.Combine(minecraftDir, "assets", "indexes");
            if (!Directory.Exists(indexesDir)) return;
            string objectsDir = Path.Combine(minecraftDir, "assets", "objects");
            if (!Directory.Exists(objectsDir)) return;

            string preferred = Path.Combine(indexesDir, "1.20.1.json");
            IEnumerable<string> indexes = File.Exists(preferred)
                ? new[] { preferred }
                : Directory.EnumerateFiles(indexesDir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(2);

            foreach (string indexFile in indexes)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(indexFile));
                    if (!doc.RootElement.TryGetProperty("objects", out JsonElement objects) || objects.ValueKind != JsonValueKind.Object) continue;
                    foreach (JsonProperty prop in objects.EnumerateObject())
                    {
                        string key = prop.Name;
                        if (!key.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !key.Contains("/models/", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!prop.Value.TryGetProperty("hash", out JsonElement hashEl) || hashEl.GetString() is not { Length: >= 2 } hash) continue;
                        string assetKey = "assets/" + key;
                        if (index.Entries.ContainsKey(assetKey)) continue;
                        string objectFile = Path.Combine(objectsDir, hash[..2], hash);
                        if (File.Exists(objectFile)) index.Entries[assetKey] = new IconEntry(objectFile, "");
                    }
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private static ImageSource? ResolveIcon(IconIndex index, string itemId)
    {
        SplitId(itemId, "minecraft", out string ns, out string path);

        // 1. Модель предмета и её родители (корректно для блоков-предметов и модовых моделей).
        var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectModelTextures(index, ns, "item/" + path, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), textures);
        foreach (string textureRef in PickTextureCandidates(textures))
        {
            ImageSource? fromModel = TryLoadTextureRef(index, textureRef, ns);
            if (fromModel != null) return fromModel;
        }

        // 1b. Minecraft 1.21.4+: новые описания assets/<ns>/items/<id>.json и блочные модели без item-модели (например grass_block).
        if (index.Entries.ContainsKey($"assets/{ns}/items/{path}.json") || index.Entries.ContainsKey($"assets/{ns}/models/block/{path}.json"))
        {
            var blockTextures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            CollectClientItemDefinition(index, ns, path, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), blockTextures);
            CollectModelTextures(index, ns, "block/" + path, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), blockTextures);
            foreach (string textureRef in PickTextureCandidates(blockTextures))
            {
                ImageSource? fromBlock = TryLoadTextureRef(index, textureRef, ns);
                if (fromBlock != null) return fromBlock;
            }
        }

        // 2. Прямые пути текстур.
        foreach (string key in new[]
                 {
                     $"assets/{ns}/textures/item/{path}.png",
                     $"assets/{ns}/textures/block/{path}.png",
                     $"assets/{ns}/textures/items/{path}.png",
                     $"assets/{ns}/textures/blocks/{path}.png"
                 })
        {
            ImageSource? direct = TryLoadTexture(index, key);
            if (direct != null) return direct;
        }

        // 3. Эвристика для динамически генерируемых предметов (GTCEu и похожие).
        foreach (string key in DynamicTextureCandidates(index, ns, path))
        {
            ImageSource? dynamicIcon = TryLoadTexture(index, key);
            if (dynamicIcon != null) return dynamicIcon;
        }

        return null;
    }

    private static void CollectClientItemDefinition(IconIndex index, string ns, string itemPath, int depth, HashSet<string> visited, Dictionary<string, string> textures)
    {
        if (depth > 8) return;
        string key = $"assets/{ns}/items/{itemPath}.json";
        if (!visited.Add(key) || !index.Entries.ContainsKey(key)) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(ReadEntry(index, key));
            CollectModelRefsFromJson(index, doc.RootElement, ns, depth, visited, textures);
        }
        catch { }
    }

    private static void CollectModelRefsFromJson(IconIndex index, JsonElement element, string ns, int depth, HashSet<string> visited, Dictionary<string, string> textures)
    {
        if (depth > 12) return;
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("model", out JsonElement m) && m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } modelRef)
            {
                SplitId(modelRef, ns, out string modelNs, out string modelPath);
                // Значение может быть как "minecraft:block/grass_block", так и "minecraft:item/diamond".
                CollectModelTextures(index, modelNs, modelPath, depth + 1, visited, textures);
            }
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    CollectModelRefsFromJson(index, prop.Value, ns, depth + 1, visited, textures);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in element.EnumerateArray()) CollectModelRefsFromJson(index, child, ns, depth + 1, visited, textures);
        }
    }

    private static void CollectModelTextures(IconIndex index, string ns, string modelPath, int depth, HashSet<string> visited, Dictionary<string, string> textures)
    {
        if (depth > 8) return;
        string key = $"assets/{ns}/models/{modelPath}.json";
        if (!visited.Add(key) || !index.Entries.ContainsKey(key)) return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(ReadEntry(index, key));
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("parent", out JsonElement parentEl) && parentEl.GetString() is { Length: > 0 } parent &&
                !parent.StartsWith("builtin/", StringComparison.OrdinalIgnoreCase))
            {
                SplitId(parent, ns, out string parentNs, out string parentPath);
                CollectModelTextures(index, parentNs, parentPath, depth + 1, visited, textures);
            }

            // Модели с кастомными загрузчиками (GTCEu machine, Create и т.п.) часто ссылаются на реальную модель через variants.
            if (root.TryGetProperty("variants", out JsonElement variantsEl) && variantsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty variant in variantsEl.EnumerateObject())
                {
                    FollowModelReference(index, variant.Value, ns, depth, visited, textures);
                    break;
                }
            }
            if (root.TryGetProperty("multipart", out JsonElement multipartEl) && multipartEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement part in multipartEl.EnumerateArray())
                {
                    if (part.TryGetProperty("apply", out JsonElement applyEl)) FollowModelReference(index, applyEl, ns, depth, visited, textures);
                }
            }

            // Forge separate_transforms (метательные копья TFC и т.п.): у предмета есть отдельная GUI-модель.
            if (root.TryGetProperty("perspectives", out JsonElement perspectivesEl) && perspectivesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (string view in new[] { "gui", "fixed", "ground" })
                {
                    if (perspectivesEl.TryGetProperty(view, out JsonElement viewEl)) FollowModelReference(index, viewEl, ns, depth, visited, textures);
                }
            }
            if (root.TryGetProperty("base", out JsonElement baseEl)) FollowModelReference(index, baseEl, ns, depth, visited, textures);

            if (root.TryGetProperty("textures", out JsonElement texEl) && texEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in texEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } value)
                        textures[prop.Name] = value;
                }
            }
        }
        catch { /* ignore */ }
    }

    private static void FollowModelReference(IconIndex index, JsonElement element, string defaultNamespace, int depth, HashSet<string> visited, Dictionary<string, string> textures)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                FollowModelReference(index, item, defaultNamespace, depth, visited, textures);
                return;
            }
            return;
        }
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("model", out JsonElement modelEl) && modelEl.GetString() is { Length: > 0 } model)
        {
            SplitId(model, defaultNamespace, out string modelNs, out string modelPath);
            CollectModelTextures(index, modelNs, modelPath, depth + 1, visited, textures);
        }
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("parent", out JsonElement parentEl) && parentEl.GetString() is { Length: > 0 } parentModel &&
            !parentModel.StartsWith("builtin/", StringComparison.OrdinalIgnoreCase))
        {
            SplitId(parentModel, defaultNamespace, out string modelNs, out string modelPath);
            CollectModelTextures(index, modelNs, modelPath, depth + 1, visited, textures);
        }
    }

    private static IEnumerable<string> PickTextureCandidates(Dictionary<string, string> textures)
    {
        // Разворачиваем ссылки вида "#bot_side" на конкретные текстуры.
        var resolved = new Dictionary<string, string>(textures, StringComparer.OrdinalIgnoreCase);
        for (int pass = 0; pass < 4; pass++)
        {
            bool changed = false;
            foreach (string key in resolved.Keys.ToList())
            {
                string value = resolved[key];
                if (value.StartsWith('#') && resolved.TryGetValue(value[1..], out string? target) && target != value)
                {
                    resolved[key] = target;
                    changed = true;
                }
            }
            if (!changed) break;
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool IsUsable(string value) => !string.IsNullOrWhiteSpace(value) && !value.StartsWith('#');

        // Точные имена слоёв.
        foreach (string name in new[] { "layer0", "layer1", "layer2", "all", "side", "front", "top", "bottom" })
        {
            if (resolved.TryGetValue(name, out string? value) && IsUsable(value) && used.Add(value)) yield return value;
        }
        // Ключи, содержащие side/front (например, bot_side у GTCEu-бочек и машин).
        foreach (string fragment in new[] { "side", "front" })
        {
            foreach (KeyValuePair<string, string> pair in resolved)
            {
                if (pair.Key.Contains(fragment, StringComparison.OrdinalIgnoreCase) && IsUsable(pair.Value) && used.Add(pair.Value))
                    yield return pair.Value;
            }
        }
        // Остальные текстуры, кроме служебных.
        foreach (KeyValuePair<string, string> pair in resolved)
        {
            if (pair.Key.Equals("particle", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsUsable(pair.Value) && used.Add(pair.Value)) yield return pair.Value;
        }
    }

    private static ImageSource? TryLoadTextureRef(IconIndex index, string textureRef, string defaultNamespace)
    {
        if (string.IsNullOrWhiteSpace(textureRef) || textureRef.StartsWith('#')) return null;
        SplitId(textureRef, defaultNamespace, out string ns, out string path);
        return TryLoadTexture(index, $"assets/{ns}/textures/{path}.png");
    }

    private static IEnumerable<string> DynamicTextureCandidates(IconIndex index, string ns, string path)
    {
        string lastSegment = path[(path.LastIndexOf('/') + 1)..];
        // Инструменты GTCEu: <материал>_<инструмент> → textures/item/tools/<инструмент>.png
        foreach (string tool in ToolSuffixes)
        {
            if (!lastSegment.EndsWith("_" + tool, StringComparison.OrdinalIgnoreCase)) continue;
            yield return $"assets/{ns}/textures/item/tools/{tool}.png";
            yield return $"assets/{ns}/textures/item/{tool}.png";
        }

        // Динамические предметы GTCEu и похожих модов: <материал>_<форма> (coke_gem, steel_ingot, blue_steel_small_dust…).
        string[] tokens = lastSegment.Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            string form = string.Join('_', tokens[i..]);
            if (form.Length == 0) continue;
            // Текстуры наборов материалов (dull — самый нейтральный, shiny — блестящий).
            yield return $"assets/{ns}/textures/item/material_sets/dull/{form}.png";
            yield return $"assets/{ns}/textures/item/material_sets/shiny/{form}.png";
            yield return $"assets/{ns}/textures/item/{form}.png";
            yield return $"assets/{ns}/textures/block/{form}.png";
            if (index.ByFileName.TryGetValue(form + ".png", out string? byForm))
                yield return byForm;
        }
        yield return $"assets/{ns}/textures/item/material_sets/dull/{lastSegment}.png";
        yield return $"assets/{ns}/textures/item/material_sets/shiny/{lastSegment}.png";
        yield return $"assets/{ns}/textures/item/{lastSegment}.png";

        // Последний шанс: ищем по суффиксу среди всех png этого namespace.
        string suffix = "/" + lastSegment + ".png";
        string? match = index.Entries.Keys.FirstOrDefault(k => k.StartsWith($"assets/{ns}/textures/", StringComparison.OrdinalIgnoreCase) && k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (match != null) yield return match;
    }

    private static ImageSource? TryLoadTexture(IconIndex index, string key)
    {
        if (!index.Entries.TryGetValue(key, out IconEntry entry)) return null;
        try
        {
            byte[] bytes = ReadEntry(index, key);
            if (bytes.Length == 0) return null;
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

    private static byte[] ReadEntry(IconIndex index, string key)
    {
        if (!index.Entries.TryGetValue(key, out IconEntry entry)) return Array.Empty<byte>();
        if (string.IsNullOrEmpty(entry.EntryName))
        {
            return File.ReadAllBytes(entry.SourceFile);
        }
        using ZipArchive zip = ZipFile.OpenRead(entry.SourceFile);
        ZipArchiveEntry? zipEntry = zip.GetEntry(entry.EntryName);
        if (zipEntry == null) return Array.Empty<byte>();
        using Stream stream = zipEntry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void SplitId(string id, string defaultNamespace, out string ns, out string path)
    {
        int colon = id.IndexOf(':');
        if (colon < 0)
        {
            ns = defaultNamespace;
            path = id;
        }
        else
        {
            ns = id[..colon];
            path = id[(colon + 1)..];
        }
        ns = string.IsNullOrWhiteSpace(ns) ? defaultNamespace : ns.Trim().ToLowerInvariant();
        path = path.Trim().Trim('/').ToLowerInvariant();
    }
}
