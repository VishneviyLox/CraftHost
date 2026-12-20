using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed record ItemCatalogEntry(string Id, string Name, string SearchText, string Description = "");

/// <summary>
/// Каталог предметов сборки: ID из моделей предметов и lang-файлов, русские названия из ru_ru.json
/// (с откатом на en_us.json и красивое имя из ID). Используется для поиска предметов в редакторе инвентаря.
/// </summary>
public sealed class ItemCatalogService
{
    private readonly SettingsService _settings;
    private readonly object _sync = new();
    private List<ItemCatalogEntry>? _entries;
    private string _key = "";

    public ItemCatalogService(SettingsService settings)
    {
        _settings = settings;
    }

    public void EnsureBuilt()
    {
        string serverDir = _settings.Settings.Server.ServerDirectory ?? "";
        lock (_sync)
        {
            if (_entries != null && _key == serverDir) return;
        }
        List<ItemCatalogEntry> built = Build(serverDir);
        lock (_sync)
        {
            _entries = built;
            _key = serverDir;
        }
    }

    public string GetName(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return "";
        EnsureBuilt();
        string id = itemId.Trim().ToLowerInvariant();
        List<ItemCatalogEntry> all;
        lock (_sync)
        {
            all = _entries ?? new List<ItemCatalogEntry>();
        }
        return all.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))?.Name ?? "";
    }

    public string GetDescription(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return "";
        EnsureBuilt();
        string id = itemId.Trim().ToLowerInvariant();
        List<ItemCatalogEntry> all;
        lock (_sync)
        {
            all = _entries ?? new List<ItemCatalogEntry>();
        }
        return all.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))?.Description ?? "";
    }

    public int TotalCount
    {
        get
        {
            EnsureBuilt();
            lock (_sync)
            {
                return _entries?.Count ?? 0;
            }
        }
    }

    public IReadOnlyList<ItemCatalogEntry> Search(string? query, int limit = 60)
    {
        EnsureBuilt();
        List<ItemCatalogEntry> all;
        lock (_sync)
        {
            all = _entries ?? new List<ItemCatalogEntry>();
        }

        string q = (query ?? "").Trim().ToLowerInvariant();
        IEnumerable<ItemCatalogEntry> filtered = all;
        if (q.Length > 0)
        {
            foreach (string token in q.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string t = token;
                filtered = filtered.Where(e => e.SearchText.Contains(t, StringComparison.Ordinal));
            }
        }
        return filtered.Take(Math.Clamp(limit, 1, 200)).ToList();
    }

    // ---------------------------------------------------------------------
    // Построение каталога
    // ---------------------------------------------------------------------

    private sealed class CatalogBuilder
    {
        public readonly Dictionary<string, string> Ru = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> En = new(StringComparer.Ordinal);
        public readonly HashSet<string> Ids = new(StringComparer.Ordinal);
        public readonly HashSet<string> Namespaces = new(StringComparer.Ordinal);
    }

    private static List<ItemCatalogEntry> Build(string serverDir)
    {
        var b = new CatalogBuilder();
        List<string> minecraftDirs = CandidateMinecraftDirs();

        // Приоритет: распакованные kubejs/assets (переопределения пака), затем моды сервера, затем клиент и ваниль.
        if (!string.IsNullOrWhiteSpace(serverDir))
            ScanLooseAssets(Path.Combine(serverDir, "kubejs", "assets"), b);
        foreach (string mc in minecraftDirs)
            ScanLooseAssets(Path.Combine(mc, "kubejs", "assets"), b);

        if (!string.IsNullOrWhiteSpace(serverDir))
            ScanJarsDirectory(Path.Combine(serverDir, "mods"), b);
        foreach (string mc in minecraftDirs)
        {
            ScanJarsDirectory(Path.Combine(mc, "mods"), b);
            ScanVersionJars(mc, b);
        }

        foreach (string mc in minecraftDirs)
            ScanVanillaLang(mc, b);

        // Динамические предметы (GTCEu и т.п.) без моделей: берём ID из lang-ключей item.<ns>.<path> / block.<ns>.<path>.
        // Предметы, которые реально есть в инвентарях игроков (включая динамические GTCEu без моделей и lang-ключей).
        ScanPlayerInventoryIds(serverDir, b);

        foreach (string key in b.Ru.Keys.Concat(b.En.Keys).Distinct().ToList())
            AddIdFromLangKey(key, b);

        PruneNestedModelIds(b);
        b.Ids.Remove("minecraft:air");
        var entries = new List<ItemCatalogEntry>(b.Ids.Count);
        foreach (string id in b.Ids)
        {
            int colon = id.IndexOf(':');
            if (colon <= 0 || colon == id.Length - 1) continue;
            string ns = id[..colon];
            string path = id[(colon + 1)..];
            string name = ResolveName(ns, path, b.Ru, b.En);
            string description = ResolveDescription(ns, path, b.Ru, b.En);
            entries.Add(new ItemCatalogEntry(id, name, (name + " " + id).ToLowerInvariant(), description));
        }
        entries.Sort((x, y) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(x.Id, y.Id);
        });
        return entries;
    }

    private static void AddIdFromLangKey(string key, CatalogBuilder b)
    {
        // Только item.*: block.* содержит много служебных строк (подсказки, позиции, тултипы), а не предметы.
        if (!key.StartsWith("item.", StringComparison.Ordinal)) return;
        string rest = key[5..];

        int dot = rest.IndexOf('.');
        if (dot <= 0 || dot >= rest.Length - 1) return;
        string ns = rest[..dot];
        string path = rest[(dot + 1)..];
        if (!b.Namespaces.Contains(ns)) return;

        // Ключи с точками — это вложенные пути/описания (item.mod.en.description_0), а не ID предмета.
        // Предметы со «слэшевыми» ID (tfc:metal/shield/blue_steel) уже найдены по моделям.
        if (path.Contains('.')) return;
        // Шаблонные строки вида «Ведро (%s)» — не названия конкретных предметов.
        if (b.Ru.TryGetValue(key, out string? rv) && rv.Contains("%s")) return;
        if (!b.Ru.ContainsKey(key) && b.En.TryGetValue(key, out string? ev) && ev.Contains("%s")) return;
        b.Ids.Add(ns + ":" + path);
    }

    /// <summary>Убирает вложенные модельные состояния (gtceu:electric_jetpack/0), если есть основной предмет gtceu:electric_jetpack.</summary>
    private static void ScanPlayerInventoryIds(string serverDir, CatalogBuilder b)
    {
        if (string.IsNullOrWhiteSpace(serverDir)) return;
        try
        {
            string dir = Path.Combine(serverDir, "world", "playerdata");
            if (!Directory.Exists(dir)) return;
            foreach (string file in Directory.EnumerateFiles(dir, "*.dat", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    NbtCompound root = NbtFile.Load(file);
                    NbtList? inventory = root.GetList("Inventory");
                    if (inventory == null) continue;
                    foreach (NbtTag tag in inventory.Items)
                    {
                        if (tag is not NbtCompound item) continue;
                        string id = item.GetString("id");
                        if (id.Length > 0 && id.Contains(':')) b.Ids.Add(id.ToLowerInvariant());
                    }
                }
                catch { /* повреждённый playerdata пропускаем */ }
            }
        }
        catch { /* ignore */ }
    }

    private static void PruneNestedModelIds(CatalogBuilder b)
    {
        foreach (string id in b.Ids.ToList())
        {
            int colon = id.IndexOf(':');
            if (colon <= 0) continue;
            string ns = id[..colon];
            string path = id[(colon + 1)..];
            int slash = path.LastIndexOf('/');
            bool nestedUnderItem = false;
            while (slash > 0)
            {
                path = path[..slash];
                if (b.Ids.Contains(ns + ":" + path)) { nestedUnderItem = true; break; }
                slash = path.LastIndexOf('/');
            }
            if (nestedUnderItem) b.Ids.Remove(id);
        }
    }

    private static string ResolveName(string ns, string path, Dictionary<string, string> ru, Dictionary<string, string> en)
    {
        string dotted = path.Replace('/', '.');
        string[] keys =
        [
            $"item.{ns}.{path}",
            $"item.{ns}.{dotted}",
            $"block.{ns}.{path}",
            $"block.{ns}.{dotted}"
        ];
        foreach (string key in keys)
        {
            if (ru.TryGetValue(key, out string? value) && IsGoodName(value)) return CleanName(value);
        }
        foreach (string key in keys)
        {
            if (en.TryGetValue(key, out string? value) && IsGoodName(value)) return CleanName(value);
        }

        // Динамические предметы GTCEu без lang-ключей: инструменты (<материал>_wrench, _sword…) и формы материалов (coke_gem).
        if (ns.Equals("gtceu", StringComparison.OrdinalIgnoreCase))
        {
            string? synthesized = TryResolveGtceuName(path, ru, en);
            if (synthesized != null) return synthesized;
        }

        // Красивое имя из ID: tfc:metal/shield/blue_steel → Blue steel.
        string last = path[(path.LastIndexOf('/') + 1)..];
        string pretty = last.Replace('_', ' ').Trim();
        return pretty.Length == 0 ? path : char.ToUpperInvariant(pretty[0]) + pretty[1..];
    }

    private static string ResolveDescription(string ns, string path, Dictionary<string, string> ru, Dictionary<string, string> en)
    {
        string dotted = path.Replace('/', '.');
        string[] keys =
        [
            $"item.{ns}.{path}.tooltip", $"item.{ns}.{dotted}.tooltip",
            $"item.{ns}.{path}.description", $"item.{ns}.{dotted}.description",
            $"item.{ns}.{path}.desc", $"item.{ns}.{dotted}.desc",
            $"block.{ns}.{path}.tooltip", $"block.{ns}.{dotted}.tooltip"
        ];
        foreach (string key in keys)
        {
            string? value = null;
            if (ru.TryGetValue(key, out string? rv) && !string.IsNullOrWhiteSpace(rv)) value = rv;
            else if (en.TryGetValue(key, out string? ev) && !string.IsNullOrWhiteSpace(ev)) value = ev;
            if (value == null) continue;
            string clean = CleanName(value);
            if (clean.Length == 0) continue;
            return clean.Length > 400 ? clean[..400] + "…" : clean;
        }

        // GTCEu-инструменты: описание из item.gtceu.tool.<tool>.tooltip (например, «Удерживайте ЛКМ, чтобы демонтировать механизм»).
        if (ns.Equals("gtceu", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = path.Split('_', StringSplitOptions.RemoveEmptyEntries);
            for (int i = parts.Length - 1; i >= 1; i--)
            {
                string tool = string.Join('_', parts[i..]);
                string tooltipKey = $"item.gtceu.tool.{tool}.tooltip";
                string? tv = null;
                if (ru.TryGetValue(tooltipKey, out string? rtv) && !string.IsNullOrWhiteSpace(rtv)) tv = rtv;
                else if (en.TryGetValue(tooltipKey, out string? etv) && !string.IsNullOrWhiteSpace(etv)) tv = etv;
                if (tv != null)
                {
                    string cleanTooltip = CleanName(tv);
                    if (cleanTooltip.Length > 0) return cleanTooltip.Length > 400 ? cleanTooltip[..400] + "…" : cleanTooltip;
                }
            }
        }

        // TFC-инструменты из металла: tfc:metal/pickaxe/bronze → категория, материал, мод.
        if (ns.Equals("tfc", StringComparison.OrdinalIgnoreCase) && path.StartsWith("metal/", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = path.Split('/');
            if (parts.Length >= 3)
            {
                string tool = parts[1];
                string material = parts[2];
                string? materialName = ru.TryGetValue($"metal.tfc.{material}", out string? mr) && !string.IsNullOrWhiteSpace(mr) ? mr
                    : en.TryGetValue($"metal.tfc.{material}", out string? me) && !string.IsNullOrWhiteSpace(me) ? me : null;
                string? category = ru.TryGetValue("tfc.creative_tab.metals", out string? cr) && !string.IsNullOrWhiteSpace(cr) ? cr
                    : en.TryGetValue("tfc.creative_tab.metals", out string? ce) && !string.IsNullOrWhiteSpace(ce) ? ce : null;
                string toolName = tool switch
                {
                    "pickaxe" => "Кирка",
                    "axe" => "Топор",
                    "shovel" => "Лопата",
                    "hoe" => "Мотыга",
                    "hammer" => "Молот",
                    "chisel" => "Зубило",
                    "sword" => "Меч",
                    "knife" => "Нож",
                    "mace" => "Булава",
                    "saw" => "Пила",
                    "propick" => "Рудный компас",
                    "scythe" => "Коса",
                    "shears" => "Ножницы",
                    _ => tool
                };
                var lines = new List<string>();
                if (!string.IsNullOrWhiteSpace(category)) lines.Add(category!);
                if (!string.IsNullOrWhiteSpace(materialName)) lines.Add($"Материал: {materialName} · Инструмент: {toolName}");
                else lines.Add($"Инструмент: {toolName}");
                lines.Add("TerraFirmaCraft");
                return string.Join("\n", lines);
            }
        }

        return "";
    }

    private static bool IsGoodName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Contains("%s", StringComparison.Ordinal) && !value.TrimStart().StartsWith('-');

    private static string? TryResolveGtceuName(string path, Dictionary<string, string> ru, Dictionary<string, string> en)
    {
        string[] parts = path.Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 1; i--)
        {
            string suffix = string.Join('_', parts[i..]);
            string material = string.Join('_', parts[..i]);
            string? materialName = null;
            string matKey = $"material.gtceu.{material}";
            if (ru.TryGetValue(matKey, out string? m) && !string.IsNullOrWhiteSpace(m)) materialName = m;
            else if (en.TryGetValue(matKey, out m) && !string.IsNullOrWhiteSpace(m)) materialName = m;
            if (materialName == null) continue;

            // Инструмент: item.gtceu.tool.wrench = "Ключ (%s)".
            string toolKey = $"item.gtceu.tool.{suffix}";
            string? toolFormat = null;
            if (ru.TryGetValue(toolKey, out string? tf) && tf.Contains("%s")) toolFormat = tf;
            else if (en.TryGetValue(toolKey, out tf) && tf.Contains("%s")) toolFormat = tf;
            if (toolFormat != null)
            {
                string formatted = CleanName(toolFormat.Replace("%s", materialName));
                if (formatted.Length > 0) return formatted;
            }

            // Форма материала: coke_gem → «Коксовый уголь (самоцвет)».
            if (MaterialFormNames.TryGetValue(suffix, out string? formRu))
                return CleanName($"{materialName} ({formRu})");
        }
        return null;
    }

    private static readonly Dictionary<string, string> MaterialFormNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gem"] = "самоцвет",
        ["ingot"] = "слиток",
        ["dust"] = "пыль",
        ["plate"] = "пластина",
        ["rod"] = "стержень",
        ["gear"] = "шестерня",
        ["nugget"] = "самородок",
        ["small_dust"] = "малая кучка пыли",
        ["tiny_dust"] = "крошка",
        ["long_rod"] = "длинный стержень",
        ["bolt"] = "болт",
        ["screw"] = "винт",
        ["ring"] = "кольцо",
        ["foil"] = "фольга",
        ["spring"] = "пружина",
        ["fine_wire"] = "тонкий провод",
        ["wire"] = "провод",
        ["double_ingot"] = "двойной слиток",
        ["triple_ingot"] = "тройной слиток",
        ["quadruple_ingot"] = "четверной слиток",
        ["hot_ingot"] = "горячий слиток",
        ["crushed_ore"] = "дроблёная руда",
        ["purified_ore"] = "очищенная руда",
        ["impure_dust"] = "загрязнённая пыль",
        ["pure_dust"] = "чистая пыль",
        ["small_gear"] = "малая шестерня",
        ["large_gear"] = "большая шестерня",
        ["round"] = "круг",
        ["crystalline"] = "кристалл",
        ["raw_ore"] = "сырая руда"
    };

    private static string CleanName(string value)
    {
        string clean = value.Replace('\n', ' ').Replace('\r', ' ').Trim();
        // Убираем цветовые коды Minecraft (§a, §l и т.п.).
        if (clean.Contains('§'))
        {
            var sb = new StringBuilder(clean.Length);
            for (int i = 0; i < clean.Length; i++)
            {
                if (clean[i] == '§') { i++; continue; }
                sb.Append(clean[i]);
            }
            clean = sb.ToString().Trim();
        }
        return clean;
    }

    private static List<string> CandidateMinecraftDirs()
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
        return dirs.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).ToList();
    }

    private static void ScanLooseAssets(string assetsDir, CatalogBuilder b)
    {
        if (string.IsNullOrWhiteSpace(assetsDir) || !Directory.Exists(assetsDir)) return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
                int slash = relative.IndexOf('/');
                if (slash <= 0) continue;
                string ns = relative[..slash];
                string rest = relative[(slash + 1)..];
                b.Namespaces.Add(ns);

                if (rest.Equals("lang/ru_ru.json", StringComparison.OrdinalIgnoreCase))
                    ParseLangFile(file, b.Ru);
                else if (rest.Equals("lang/en_us.json", StringComparison.OrdinalIgnoreCase))
                    ParseLangFile(file, b.En);
                else if (rest.StartsWith("models/item/", StringComparison.OrdinalIgnoreCase) && rest.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    AddModelId(ns, rest, b);
            }
        }
        catch { /* ignore */ }
    }

    private static void ScanJarsDirectory(string modsDir, CatalogBuilder b)
    {
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir)) return;
        try
        {
            foreach (string jar in Directory.EnumerateFiles(modsDir, "*.jar", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (new FileInfo(jar).Length > 300L * 1024 * 1024) continue;
                    ScanJar(jar, b);
                }
                catch { /* повреждённый или занятый jar пропускаем */ }
            }
        }
        catch { /* ignore */ }
    }

    private static void ScanJar(string jarPath, CatalogBuilder b)
    {
        using ZipArchive zip = ZipFile.OpenRead(jarPath);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = name.Split('/');
            if (parts.Length < 4) continue;
            string ns = parts[1];
            b.Namespaces.Add(ns);

            if (parts.Length == 4 && parts[2].Equals("lang", StringComparison.OrdinalIgnoreCase))
            {
                if (parts[3].Equals("ru_ru.json", StringComparison.OrdinalIgnoreCase))
                    ParseLangStream(entry, b.Ru);
                else if (parts[3].Equals("en_us.json", StringComparison.OrdinalIgnoreCase))
                    ParseLangStream(entry, b.En);
                continue;
            }
            if (parts.Length >= 5 && parts[2].Equals("models", StringComparison.OrdinalIgnoreCase) && parts[3].Equals("item", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                string path = string.Join('/', parts[4..]);
                path = path[..^5];
                // Модели с точками в сегментах (gtceu:metaitems/battery.re.hv/1) — внутренние варианты, а не предметы.
                if (path.Length > 0 && !path.Contains('.')) b.Ids.Add(ns + ":" + path);
            }
        }
    }

    private static void AddModelId(string ns, string rest, CatalogBuilder b)
    {
        // rest = models/item/<path>.json
        string path = rest["models/item/".Length..];
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return;
        path = path[..^5];
        if (path.Length > 0 && !path.Contains('.')) b.Ids.Add(ns + ":" + path);
    }

    private static void ScanVersionJars(string minecraftDir, CatalogBuilder b)
    {
        try
        {
            string versionsDir = Path.Combine(minecraftDir, "versions");
            if (!Directory.Exists(versionsDir)) return;
            foreach (string versionDir in Directory.EnumerateDirectories(versionsDir))
            {
                foreach (string jar in Directory.EnumerateFiles(versionDir, "*.jar", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (new FileInfo(jar).Length > 300L * 1024 * 1024) continue;
                        ScanJar(jar, b);
                    }
                    catch { /* ignore */ }
                }
            }
        }
        catch { /* ignore */ }
    }

    private static void ScanVanillaLang(string minecraftDir, CatalogBuilder b)
    {
        try
        {
            string indexesDir = Path.Combine(minecraftDir, "assets", "indexes");
            string objectsDir = Path.Combine(minecraftDir, "assets", "objects");
            if (!Directory.Exists(indexesDir) || !Directory.Exists(objectsDir)) return;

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
                        if (key.StartsWith("minecraft/models/item/", StringComparison.OrdinalIgnoreCase) && key.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        {
                            string modelPath = key["minecraft/models/item/".Length..^5];
                            if (modelPath.Length > 0 && !modelPath.Contains('.')) b.Ids.Add("minecraft:" + modelPath);
                        }
                        bool ru = key.Equals("minecraft/lang/ru_ru.json", StringComparison.OrdinalIgnoreCase);
                        bool en = key.Equals("minecraft/lang/en_us.json", StringComparison.OrdinalIgnoreCase);
                        if (!ru && !en) continue;
                        if (!prop.Value.TryGetProperty("hash", out JsonElement hashEl) || hashEl.GetString() is not { Length: >= 2 } hash) continue;
                        string objectFile = Path.Combine(objectsDir, hash[..2], hash);
                        if (File.Exists(objectFile)) ParseLangFile(objectFile, ru ? b.Ru : b.En);
                    }
                }
                catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private static void ParseLangFile(string path, Dictionary<string, string> target)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            ParseLangBytes(bytes, target);
        }
        catch { /* ignore */ }
    }

    private static void ParseLangStream(ZipArchiveEntry entry, Dictionary<string, string> target)
    {
        try
        {
            using Stream stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            ParseLangBytes(memory.ToArray(), target);
        }
        catch { /* ignore */ }
    }

    private static void ParseLangBytes(byte[] bytes, Dictionary<string, string> target)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                string? value = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (!target.ContainsKey(prop.Name)) target[prop.Name] = value;
            }
        }
        catch { /* ignore */ }
    }
}
