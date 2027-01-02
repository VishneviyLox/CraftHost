using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>
/// Читает игроков из playerdata, usercache, данных FTB Teams и списков сервера,
/// а также редактирует инвентарь/характеристики персонажа (только когда игрок не в сети).
/// </summary>
public sealed partial class PlayerService
{
    private readonly SettingsService _settingsService;
    private readonly ServerManager _server;

    public PlayerService(SettingsService settingsService, ServerManager server)
    {
        _settingsService = settingsService;
        _server = server;
    }

    public IReadOnlyList<PlayerRecord> GetPlayers(bool onlineOnly = false)
    {
        string serverDir = _settingsService.Settings.Server.ServerDirectory;
        if (string.IsNullOrWhiteSpace(serverDir)) return Array.Empty<PlayerRecord>();

        string worldDir = Path.Combine(serverDir, "world");
        string playerDataDir = Path.Combine(worldDir, "playerdata");
        Dictionary<string, string> names = LoadKnownNames(serverDir, worldDir);
        HashSet<string> onlineNames = new(StringComparer.OrdinalIgnoreCase);
        if (_server.Status is ServerStatus.Running or ServerStatus.Starting)
        {
            foreach (string name in _server.GetPlayerNames()) onlineNames.Add(name);
        }

        var entries = new Dictionary<string, PlayerRecordBuilder>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(playerDataDir))
        {
            foreach (string file in Directory.EnumerateFiles(playerDataDir, "*.dat"))
            {
                string uuid = Path.GetFileNameWithoutExtension(file);
                if (uuid.Length != 36 || !Guid.TryParse(uuid, out _)) continue;
                PlayerRecordBuilder builder = GetOrAdd(entries, uuid, names);
                builder.HasData = true;
                builder.PlayerDataPath = file;
                builder.LastSeen = File.GetLastWriteTime(file);
                try
                {
                    NbtCompound root = NbtFile.Load(file);
                    builder.XpLevel = root.GetInt("XpLevel");
                    builder.Health = root.GetFloat("Health", 20f);
                    builder.FoodLevel = root.GetInt("foodLevel", 20);
                    builder.GameType = root.GetInt("playerGameType");
                    builder.InventoryCount = root.GetList("Inventory")?.Items.Count ?? 0;
                }
                catch
                {
                    // Повреждённый playerdata не должен ломать список.
                }
            }
        }

        // Игроки, которые есть в командах FTB, но их playerdata мог быть удалён.
        string teamsDir = Path.Combine(worldDir, "ftbteams", "player");
        if (Directory.Exists(teamsDir))
        {
            foreach (string file in Directory.EnumerateFiles(teamsDir, "*.snbt"))
            {
                string uuid = Path.GetFileNameWithoutExtension(file);
                if (uuid.Length != 36 || !Guid.TryParse(uuid, out _)) continue;
                PlayerRecordBuilder builder = GetOrAdd(entries, uuid, names);
                builder.LastSeen ??= File.GetLastWriteTime(file);
            }
        }

        IReadOnlyList<BanRecord> bans = BanService.ReadBans(serverDir);
        var banByName = new Dictionary<string, BanRecord>(StringComparer.OrdinalIgnoreCase);
        var banByUuid = new Dictionary<string, BanRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (BanRecord ban in bans)
        {
            if (!string.IsNullOrWhiteSpace(ban.Name)) banByName[ban.Name] = ban;
            string uuid = Guid.TryParse(ban.Uuid, out Guid bg) ? bg.ToString("D") : BanService.OfflineUuid(ban.Name);
            if (string.IsNullOrWhiteSpace(ban.Name)) continue;
            banByUuid[uuid] = ban;
            if (!entries.ContainsKey(uuid))
            {
                PlayerRecordBuilder bannedBuilder = GetOrAdd(entries, uuid, names);
                bannedBuilder.Name = ban.Name;
            }
        }
        HashSet<string> bannedUuids = new(banByUuid.Keys, StringComparer.OrdinalIgnoreCase);
        HashSet<string> bannedNames = new(banByName.Keys, StringComparer.OrdinalIgnoreCase);
        HashSet<string> opUuids = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> opNames = new(StringComparer.OrdinalIgnoreCase);
        ReadNameUuidList(Path.Combine(serverDir, "ops.json"), opUuids, opNames);
        HashSet<string> wlUuids = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> wlNames = new(StringComparer.OrdinalIgnoreCase);
        ReadNameUuidList(Path.Combine(serverDir, "whitelist.json"), wlUuids, wlNames);
        HashSet<string> adminSendBlocked = new(AdminCommandScript.GetBlocked(serverDir), StringComparer.OrdinalIgnoreCase);

        var result = new List<PlayerRecord>();
        foreach (PlayerRecordBuilder b in entries.Values)
        {
            bool isBanned = bannedUuids.Contains(b.Uuid) || bannedNames.Contains(b.Name);
            BanRecord? ban = isBanned ? (banByUuid.GetValueOrDefault(b.Uuid) ?? banByName.GetValueOrDefault(b.Name)) : null;
            bool isOp = opUuids.Contains(b.Uuid) || opNames.Contains(b.Name);
            bool isWhitelisted = wlUuids.Contains(b.Uuid) || wlNames.Contains(b.Name);
            bool isOnline = onlineNames.Contains(b.Name) || (b.IsOnlineNameFromTeam && onlineNames.Count > 0 && onlineNames.Contains(b.Name));
            if (onlineOnly && !isOnline) continue;
            result.Add(new PlayerRecord
            {
                Uuid = b.Uuid,
                Name = b.Name,
                IsOnline = isOnline,
                IsBanned = isBanned,
                BanReason = ban?.Reason ?? "",
                BanExpiresText = ban?.ExpiresText ?? "",
                IsOp = isOp,
                IsWhitelisted = isWhitelisted,
                AdminSendBlocked = adminSendBlocked.Contains(b.Name),
                HasData = b.HasData,
                LastSeen = b.LastSeen,
                InventoryCount = b.InventoryCount,
                XpLevel = b.XpLevel,
                Health = b.Health,
                FoodLevel = b.FoodLevel,
                GameType = b.GameType,
                PlayerDataPath = b.PlayerDataPath
            });
        }

        return result
            .OrderByDescending(p => p.IsOnline)
            .ThenByDescending(p => p.LastSeen ?? DateTime.MinValue)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Полностью удаляет игрока с сервера: playerdata, достижения, статистику, квесты/команды и записи в списках сервера.</summary>
    public IReadOnlyList<string> DeletePlayer(string uuid, string name)
    {
        string serverDir = _settingsService.Settings.Server.ServerDirectory;
        if (string.IsNullOrWhiteSpace(serverDir)) throw new InvalidOperationException("Папка сервера не задана.");
        if (string.IsNullOrWhiteSpace(uuid) || !Guid.TryParse(uuid, out Guid g)) throw new InvalidOperationException("Некорректный UUID игрока.");
        uuid = g.ToString("D");
        string world = Path.Combine(serverDir, "world");
        var deleted = new List<string>();

        void DeleteFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                deleted.Add(path);
            }
            catch { /* занятый файл пропускаем */ }
        }

        void DeleteByPrefix(string dir, string prefix)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, prefix + "*", SearchOption.TopDirectoryOnly).ToList())
                    DeleteFile(file);
            }
            catch { /* ignore */ }
        }

        DeleteByPrefix(Path.Combine(world, "playerdata"), uuid);
        DeleteFile(Path.Combine(world, "advancements", uuid + ".json"));
        DeleteFile(Path.Combine(world, "stats", uuid + ".json"));
        DeleteFile(Path.Combine(world, "ftbquests", uuid + ".snbt"));
        DeleteFile(Path.Combine(world, "ftbteams", "player", uuid + ".snbt"));
        DeleteFile(Path.Combine(world, "ftbchunks", uuid + ".snbt"));
        DeleteFile(Path.Combine(world, "ftbessentials", "playerdata", uuid + ".snbt"));

        RemoveFromJsonList(Path.Combine(serverDir, "ops.json"), uuid, name, deleted);
        RemoveFromJsonList(Path.Combine(serverDir, "whitelist.json"), uuid, name, deleted);
        RemoveFromJsonList(Path.Combine(serverDir, "banned-players.json"), uuid, name, deleted);
        RemoveFromJsonList(Path.Combine(serverDir, "usercache.json"), uuid, name, deleted);
        AdminCommandScript.SetBlocked(serverDir, name, false);
        return deleted;
    }

    private static void RemoveFromJsonList(string path, string uuid, string name, List<string> deleted)
    {
        try
        {
            if (!File.Exists(path)) return;
            string text = File.ReadAllText(path);
            using JsonDocument doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            var kept = new List<string>();
            bool changed = false;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                bool match = false;
                if (item.ValueKind == JsonValueKind.Object)
                {
                    string u = item.TryGetProperty("uuid", out JsonElement ue) && ue.ValueKind == JsonValueKind.String ? ue.GetString() ?? "" : "";
                    string n = item.TryGetProperty("name", out JsonElement ne) && ne.ValueKind == JsonValueKind.String ? ne.GetString() ?? "" : "";
                    match = (Guid.TryParse(u, out Guid ug) && ug.ToString("D").Equals(uuid, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrWhiteSpace(name) && n.Equals(name, StringComparison.OrdinalIgnoreCase));
                }
                if (match) { changed = true; continue; }
                kept.Add(item.GetRawText());
            }
            if (!changed) return;
            string json = "[" + Environment.NewLine + string.Join("," + Environment.NewLine, kept) + Environment.NewLine + "]" + Environment.NewLine;
            File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
            deleted.Add(path);
        }
        catch { /* ignore */ }
    }

    public PlayerInventoryData LoadInventory(string uuid)
    {
        string serverDir = _settingsService.Settings.Server.ServerDirectory;
        string path = GetPlayerDataPath(serverDir, uuid);
        if (!File.Exists(path)) throw new InvalidOperationException("Файл playerdata игрока не найден.");
        NbtCompound root = NbtFile.Load(path);
        string name = LoadKnownNames(serverDir, Path.Combine(serverDir, "world")).TryGetValue(uuid, out string? known) ? known : uuid;

        var items = new List<InventoryItem>();
        NbtList? inventory = root.GetList("Inventory");
        if (inventory != null)
        {
            foreach (NbtTag tag in inventory.Items)
            {
                if (tag is not NbtCompound item) continue;
                string id = item.GetString("id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                int count = item.GetByte("Count", 1);
                if (count <= 0) count = 1;
                items.Add(new InventoryItem
                {
                    Slot = item.GetByte("Slot", 0),
                    Id = id,
                    Count = count,
                    Tag = item.Get("tag")?.Clone()
                });
            }
        }

        return new PlayerInventoryData
        {
            Uuid = uuid,
            Name = name,
            XpLevel = root.GetInt("XpLevel"),
            Health = root.GetFloat("Health", 20f),
            FoodLevel = root.GetInt("foodLevel", 20),
            GameType = root.GetInt("playerGameType"),
            Items = items.OrderBy(i => i.Slot).ToList()
        };
    }

    /// <summary>Сохраняет инвентарь и характеристики. Игрок должен быть не в сети; перед записью делается резервная копия.</summary>
    public void SaveInventory(string uuid, IEnumerable<InventoryItem> items, int xpLevel, float health, int foodLevel)
    {
        string serverDir = _settingsService.Settings.Server.ServerDirectory;
        string path = GetPlayerDataPath(serverDir, uuid);
        if (!File.Exists(path)) throw new InvalidOperationException("Файл playerdata игрока не найден.");
        if (_server.Status is ServerStatus.Starting or ServerStatus.Stopping)
            throw new InvalidOperationException("Дождитесь завершения запуска или остановки сервера.");
        if (IsOnline(uuid, serverDir))
            throw new InvalidOperationException("Игрок сейчас в сети. Кикните его или остановите сервер, прежде чем менять инвентарь.");

        xpLevel = Math.Clamp(xpLevel, 0, 100000);
        health = Math.Clamp(health, 1f, 1024f);
        foodLevel = Math.Clamp(foodLevel, 0, 20);

        NbtCompound root = NbtFile.Load(path);

        // Сохраняем NBT-теги (зачарования, компоненты модов) для предметов, которые остались в тех же слотах.
        var oldTags = new Dictionary<(int Slot, string Id), NbtTag>();
        NbtList? oldInventory = root.GetList("Inventory");
        if (oldInventory != null)
        {
            foreach (NbtTag tag in oldInventory.Items)
            {
                if (tag is not NbtCompound item) continue;
                NbtTag? itemTag = item.Get("tag");
                if (itemTag != null) oldTags[(item.GetByte("Slot", 0), item.GetString("id"))] = itemTag.Clone();
            }
        }

        var list = new NbtList(NbtTagType.Compound);
        var usedSlots = new HashSet<int>();
        foreach (InventoryItem item in items.OrderBy(i => i.Slot))
        {
            if (item.Count is < 1 or > 64) throw new InvalidOperationException($"Количество предмета «{item.Id}» должно быть от 1 до 64.");
            if (string.IsNullOrWhiteSpace(item.Id) || !ItemIdRegex().IsMatch(item.Id.Trim()))
                throw new InvalidOperationException($"Некорректный ID предмета: «{item.Id}». Пример: minecraft:diamond.");
            if (!usedSlots.Add(item.Slot)) throw new InvalidOperationException($"Слот {item.Slot} занят двумя предметами.");
            if (item.Slot is < -106 or > 103) throw new InvalidOperationException($"Недопустимый слот {item.Slot}.");

            var compound = new NbtCompound();
            compound.Set("Slot", new NbtByte(unchecked((sbyte)item.Slot)));
            compound.Set("id", new NbtString(item.Id.Trim()));
            compound.Set("Count", new NbtByte(unchecked((sbyte)item.Count)));
            if (oldTags.TryGetValue((item.Slot, item.Id.Trim()), out NbtTag? preserved))
                compound.Set("tag", preserved.Clone());
            else if (item.Tag != null)
                compound.Set("tag", item.Tag.Clone());
            list.Items.Add(compound);
        }

        root.Set("Inventory", list);
        root.Set("XpLevel", new NbtInt(xpLevel));
        root.Set("Health", new NbtFloat(health));
        root.Set("foodLevel", new NbtInt(foodLevel));

        // Резервная копия исходного файла.
        string backupDir = Path.Combine(serverDir, "playerdata-backups", uuid);
        Directory.CreateDirectory(backupDir);
        // Миллисекунды + последовательный суффикс: быстрые перетаскивания с автосохранением идут подряд в ту же секунду.
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        string backup = Path.Combine(backupDir, stamp + ".dat");
        for (int seq = 2; File.Exists(backup) && seq < 10000; seq++)
            backup = Path.Combine(backupDir, $"{stamp}-{seq}.dat");
        File.Copy(path, backup, overwrite: false);

        NbtFile.Save(path, root);
    }

    public bool IsOnline(string uuid, string? serverDirectory = null)
    {
        if (_server.Status is not (ServerStatus.Running or ServerStatus.Starting)) return false;
        serverDirectory ??= _settingsService.Settings.Server.ServerDirectory;
        string name = LoadKnownNames(serverDirectory, Path.Combine(serverDirectory, "world"))
            .TryGetValue(uuid, out string? n) ? n : uuid;
        return _server.GetPlayerNames().Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static string GetPlayerDataPath(string serverDir, string uuid)
    {
        if (!Guid.TryParse(uuid, out _)) throw new InvalidOperationException("Некорректный UUID игрока.");
        return Path.Combine(serverDir, "world", "playerdata", uuid + ".dat");
    }

    private static PlayerRecordBuilder GetOrAdd(Dictionary<string, PlayerRecordBuilder> entries, string uuid, Dictionary<string, string> names)
    {
        if (entries.TryGetValue(uuid, out PlayerRecordBuilder? existing)) return existing;
        var builder = new PlayerRecordBuilder
        {
            Uuid = uuid,
            Name = names.TryGetValue(uuid, out string? name) ? name : "Игрок " + uuid[..8]
        };
        entries[uuid] = builder;
        return builder;
    }

    private static Dictionary<string, string> LoadKnownNames(string serverDir, string worldDir)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? uuid, string? name)
        {
            if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(name)) return;
            if (Guid.TryParse(uuid, out Guid g)) names[g.ToString("D")] = name.Trim();
        }

        // usercache.json сервера
        try
        {
            string path = Path.Combine(serverDir, "usercache.json");
            if (File.Exists(path))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        Add(item.TryGetProperty("uuid", out JsonElement u) ? u.GetString() : null,
                            item.TryGetProperty("name", out JsonElement n) ? n.GetString() : null);
                    }
                }
            }
        }
        catch { /* ignore */ }

        // Имена из данных FTB Teams (работает и для офлайн-игроков).
        try
        {
            string dir = Path.Combine(worldDir, "ftbteams", "player");
            if (Directory.Exists(dir))
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.snbt"))
                {
                    string uuid = Path.GetFileNameWithoutExtension(file);
                    string content = File.ReadAllText(file);
                    Match m = PlayerNameRegex().Match(content);
                    if (m.Success) Add(uuid, UnescapeSnbt(m.Groups[1].Value));
                }
            }
        }
        catch { /* ignore */ }

        // usernamecache.json клиента (.minecraft на дисках) — помогает подставить ники старых игроков.
        foreach (string root in CandidateMinecraftDirs())
        {
            try
            {
                string path = Path.Combine(root, "usernamecache.json");
                if (!File.Exists(path)) continue;
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String || prop.Value.GetString() is not { Length: > 0 } name) continue;
                    string uuid = Guid.TryParse(prop.Name, out Guid g) ? g.ToString("D") : prop.Name;
                    if (!names.ContainsKey(uuid)) names[uuid] = name.Trim();
                }
            }
            catch { /* ignore */ }
        }

        return names;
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

    private static void ReadNameUuidList(string path, HashSet<string> uuids, HashSet<string> names)
    {
        try
        {
            if (!File.Exists(path)) return;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("uuid", out JsonElement u) && u.GetString() is { Length: > 0 } uuid) uuids.Add(uuid);
                if (item.TryGetProperty("name", out JsonElement n) && n.GetString() is { Length: > 0 } name) names.Add(name);
            }
        }
        catch { /* ignore */ }
    }

    private static string UnescapeSnbt(string value) => value.Replace("\\\"", "\"").Replace("\\\\", "\\");

    [GeneratedRegex(@"^[a-z0-9_.-]+:[a-z0-9_./-]+$")]
    private static partial Regex ItemIdRegex();

    [GeneratedRegex(@"player_name:\s*""((?:[^""\\]|\\.)*)""")]
    private static partial Regex PlayerNameRegex();

    private sealed class PlayerRecordBuilder
    {
        public string Uuid { get; init; } = "";
        public string Name { get; set; } = "";
        public bool HasData { get; set; }
        public bool IsOnlineNameFromTeam { get; set; }
        public DateTime? LastSeen { get; set; }
        public int InventoryCount { get; set; }
        public int XpLevel { get; set; }
        public float Health { get; set; } = 20f;
        public int FoodLevel { get; set; } = 20;
        public int GameType { get; set; }
        public string PlayerDataPath { get; set; } = "";
    }
}
