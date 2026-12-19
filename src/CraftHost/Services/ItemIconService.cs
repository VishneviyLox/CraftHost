using System.IO.Compression;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CraftHost.Services;

/// <summary>
/// Достаёт иконки предметов из ресурсов сборки: jar-модов сервера/клиента, клиентских jar и ванильных ассетов.
/// Сначала resolves модель предмета (models/item/...json → textures), затем прямые пути item/block,
/// затем эвристика для динамических предметов (например, GTCEu: инструменты и материалы).
/// </summary>
public sealed class ItemIconService
{
    private readonly SettingsService _settingsService;
    private readonly object _sync = new();
    private readonly Dictionary<string, IconEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _byFileName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missing = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private string _indexKey = "";
    private bool _indexed;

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

    public async Task EnsureIndexAsync(bool includeClientAssets = true)
    {
        string serverDir = _settingsService.Settings.Server.ServerDirectory;
        string key = serverDir + "|" + includeClientAssets;
        if (_indexed && _indexKey == key) return;

        await _indexLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_indexed && _indexKey == key) return;
            await Task.Run(() => BuildIndex(serverDir, includeClientAssets)).ConfigureAwait(false);
            _indexKey = key;
            _indexed = true;
            lock (_sync)
            {
                _iconCache.Clear();
                _missing.Clear();
            }
        }
        finally
        {
            _indexLock.Release();
        }
    }

    /// <summary>Возвращает иконку предмета или null, если в сборке не нашлось ни текстуры, ни подходящей модели.</summary>
    public ImageSource? GetIcon(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        string id = itemId.Trim().ToLowerInvariant();
        lock (_sync)
        {
            if (_iconCache.TryGetValue(id, out ImageSource? cached)) return cached;
            if (_missing.Contains(id)) return null;
            ImageSource? icon = ResolveIcon(id);
            _iconCache[id] = icon;
            if (icon == null) _missing.Add(id);
            return icon;
        }
    }

    private void BuildIndex(string serverDirectory, bool includeClientAssets)
    {
        _entries.Clear();
        _byFileName.Clear();

        // 0. KubeJS-ресурсы (kubejs/assets): переопределения и кастомные текстуры пака имеют наивысший приоритет.
        if (!string.IsNullOrWhiteSpace(serverDirectory))
            ScanAssetsDirectory(Path.Combine(serverDirectory, "kubejs", "assets"));
        if (includeClientAssets)
        {
            foreach (string mcDir in CandidateMinecraftDirs())
                ScanAssetsDirectory(Path.Combine(mcDir, "kubejs", "assets"));
        }

        // 1. Моды сервера (приоритет), затем моды клиента и клиентские jar/ассеты.
        foreach (string modsDir in GetModDirectories(serverDirectory, includeClientAssets))
            ScanJars(modsDir, "*.jar");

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
                                    ScanJar(jar);
                                }
                                catch { /* повреждённый/занятый jar пропускаем */ }
                            }
                        }
                    }
                }
                catch { /* ignore */ }

                ScanVanillaAssets(mcDir);
            }
        }

        // Индекс по имени файла — для эвристики динамических предметов (gtceu:..._ingot → ingot.png).
        foreach (string key in _entries.Keys)
        {
            if (!key.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
            if (!key.Contains("/textures/item/", StringComparison.OrdinalIgnoreCase) && !key.Contains("/textures/block/", StringComparison.OrdinalIgnoreCase)) continue;
            string file = key[(key.LastIndexOf('/') + 1)..];
            if (!_byFileName.ContainsKey(file)) _byFileName[file] = key;
            // Предпочитаем dull-текстуры GTCEu как самые нейтральные.
            if (key.Contains("/material_sets/dull/", StringComparison.OrdinalIgnoreCase)) _byFileName[file] = key;
        }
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
    private void ScanAssetsDirectory(string assetsDir)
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
                if (!_entries.ContainsKey(key)) _entries[key] = new IconEntry(file, "");
            }
        }
        catch { /* ignore */ }
    }

    private void ScanJars(string directory, string pattern)
    {
        try
        {
            foreach (string jar in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (new FileInfo(jar).Length > 300L * 1024 * 1024) continue;
                    ScanJar(jar);
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private void ScanJar(string jarPath)
    {
        using ZipArchive zip = ZipFile.OpenRead(jarPath);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) continue;
            bool isPng = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            bool isModel = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && name.Contains("/models/", StringComparison.OrdinalIgnoreCase);
            if (!isPng && !isModel) continue;
            if (!_entries.ContainsKey(name)) _entries[name] = new IconEntry(jarPath, name);
        }
    }

    private void ScanVanillaAssets(string minecraftDir)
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
                        if (_entries.ContainsKey(assetKey)) continue;
                        string objectFile = Path.Combine(objectsDir, hash[..2], hash);
                        if (File.Exists(objectFile)) _entries[assetKey] = new IconEntry(objectFile, "");
                    }
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private ImageSource? ResolveIcon(string itemId)
    {
        if (!_indexed) return null;
        SplitId(itemId, "minecraft", out string ns, out string path);

        // 1. Модель предмета и её родители (корректно для блоков-предметов и модовых моделей).
        var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectModelTextures(ns, "item/" + path, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), textures);
        foreach (string textureRef in PickTextureCandidates(textures))
        {
            ImageSource? fromModel = TryLoadTextureRef(textureRef, ns);
            if (fromModel != null) return fromModel;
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
            ImageSource? direct = TryLoadTexture(key);
            if (direct != null) return direct;
        }

        // 3. Эвристика для динамически генерируемых предметов (GTCEu и похожие).
        foreach (string key in DynamicTextureCandidates(ns, path))
        {
            ImageSource? dynamicIcon = TryLoadTexture(key);
            if (dynamicIcon != null) return dynamicIcon;
        }

        return null;
    }

    private void CollectModelTextures(string ns, string modelPath, int depth, HashSet<string> visited, Dictionary<string, string> textures)
    {
        if (depth > 8) return;
        string key = $"assets/{ns}/models/{modelPath}.json";
        if (!visited.Add(key) || !_entries.ContainsKey(key)) return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(ReadEntry(key));
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("parent", out JsonElement parentEl) && parentEl.GetString() is { Length: > 0 } parent &&
                !parent.StartsWith("builtin/", StringComparison.OrdinalIgnoreCase))
            {
                SplitId(parent, ns, out string parentNs, out string parentPath);
                CollectModelTextures(parentNs, parentPath, depth + 1, visited, textures);
            }

            // Модели с кастомными загрузчиками (GTCEu machine, Create и т.п.) часто ссылаются на реальную модель через variants.
            if (root.TryGetProperty("variants", out JsonElement variantsEl) && variantsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty variant in variantsEl.EnumerateObject())
                {
                    FollowModelReference(variant.Value, ns, depth, visited, textures);
                    break;
                }
            }
            if (root.TryGetProperty("multipart", out JsonElement multipartEl) && multipartEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement part in multipartEl.EnumerateArray())
                {
                    if (part.TryGetProperty("apply", out JsonElement applyEl)) FollowModelReference(applyEl, ns, depth, visited, textures);
                }
            }

            // Forge separate_transforms (метательные копья TFC и т.п.): у предмета есть отдельная GUI-модель.
            if (root.TryGetProperty("perspectives", out JsonElement perspectivesEl) && perspectivesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (string view in new[] { "gui", "fixed", "ground" })
                {
                    if (perspectivesEl.TryGetProperty(view, out JsonElement viewEl)) FollowModelReference(viewEl, ns, depth, visited, textures);
                }
            }
            if (root.TryGetProperty("base", out JsonElement baseEl)) FollowModelReference(baseEl, ns, depth, visited, textures);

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

    private void FollowModelReference(JsonElement element, string defaultNamespace, int depth, HashSet<string> visited, Dictionary<string, string> textures)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                FollowModelReference(item, defaultNamespace, depth, visited, textures);
                return;
            }
            return;
        }
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("model", out JsonElement modelEl) && modelEl.GetString() is { Length: > 0 } model)
        {
            SplitId(model, defaultNamespace, out string modelNs, out string modelPath);
            CollectModelTextures(modelNs, modelPath, depth + 1, visited, textures);
        }
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("parent", out JsonElement parentEl) && parentEl.GetString() is { Length: > 0 } parentModel &&
            !parentModel.StartsWith("builtin/", StringComparison.OrdinalIgnoreCase))
        {
            SplitId(parentModel, defaultNamespace, out string modelNs, out string modelPath);
            CollectModelTextures(modelNs, modelPath, depth + 1, visited, textures);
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

    private ImageSource? TryLoadTextureRef(string textureRef, string defaultNamespace)
    {
        if (string.IsNullOrWhiteSpace(textureRef) || textureRef.StartsWith('#')) return null;
        SplitId(textureRef, defaultNamespace, out string ns, out string path);
        return TryLoadTexture($"assets/{ns}/textures/{path}.png");
    }

    private IEnumerable<string> DynamicTextureCandidates(string ns, string path)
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
        // Перебираем суффиксы из токенов id: сначала длинные формы, затем короткие (gem, ingot, dust, plate, gear…).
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
            if (_byFileName.TryGetValue(form + ".png", out string? byForm))
                yield return byForm;
        }
        yield return $"assets/{ns}/textures/item/material_sets/dull/{lastSegment}.png";
        yield return $"assets/{ns}/textures/item/material_sets/shiny/{lastSegment}.png";
        yield return $"assets/{ns}/textures/item/{lastSegment}.png";

        // Последний шанс: ищем по суффиксу среди всех png этого namespace.
        string suffix = "/" + lastSegment + ".png";
        string? match = _entries.Keys.FirstOrDefault(k => k.StartsWith($"assets/{ns}/textures/", StringComparison.OrdinalIgnoreCase) && k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (match != null) yield return match;
    }

    private ImageSource? TryLoadTexture(string key)
    {
        if (!_entries.TryGetValue(key, out IconEntry entry)) return null;
        try
        {
            byte[] bytes = ReadEntry(key);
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

    private byte[] ReadEntry(string key)
    {
        if (!_entries.TryGetValue(key, out IconEntry entry)) return Array.Empty<byte>();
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
