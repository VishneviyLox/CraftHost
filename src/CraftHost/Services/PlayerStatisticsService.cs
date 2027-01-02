using System.Globalization;
using System.IO;
using System.Text.Json;

namespace CraftHost.Services;

public sealed record PlayerTopEntry(string Id, long Count);

/// <summary>Сырые показатели из stats/&lt;uuid&gt;.json — поддерживает как minecraft:custom, так и плоские stat.* ключи.</summary>
public sealed class PlayerStatisticsData
{
    public bool HasFile { get; init; }
    public long PlayTimeTicks { get; init; }
    public long MobKills { get; init; }
    public long PlayerKills { get; init; }
    public long Deaths { get; init; }
    public long WalkCm { get; init; }
    public long SprintCm { get; init; }
    public long MinedTotal { get; init; }
    public long UsedTotal { get; init; }
    public long CraftedTotal { get; init; }
    public long PickedUpTotal { get; init; }
    public IReadOnlyList<PlayerTopEntry> TopKills { get; init; } = Array.Empty<PlayerTopEntry>();
    public IReadOnlyList<PlayerTopEntry> TopMined { get; init; } = Array.Empty<PlayerTopEntry>();
    public IReadOnlyDictionary<string, long> CustomValues { get; init; } = new Dictionary<string, long>();
    public IReadOnlyList<PlayerTopEntry> AllKills { get; init; } = Array.Empty<PlayerTopEntry>();
    public IReadOnlyList<PlayerTopEntry> AllMined { get; init; } = Array.Empty<PlayerTopEntry>();
    public IReadOnlyList<PlayerTopEntry> AllUsed { get; init; } = Array.Empty<PlayerTopEntry>();
    public IReadOnlyList<PlayerTopEntry> AllCrafted { get; init; } = Array.Empty<PlayerTopEntry>();
    public IReadOnlyList<PlayerTopEntry> AllPickedUp { get; init; } = Array.Empty<PlayerTopEntry>();
    public IReadOnlyList<PlayerTopEntry> AllDropped { get; init; } = Array.Empty<PlayerTopEntry>();
}

/// <summary>Читает офлайн-статистику игрока из папки мира сервера (stats/&lt;uuid&gt;.json) и форматирует большие числа.</summary>
public sealed class PlayerStatisticsService
{
    public PlayerStatisticsData Load(string serverDirectory, string levelName, string uuid)
    {
        if (string.IsNullOrWhiteSpace(serverDirectory) || string.IsNullOrWhiteSpace(uuid)) return new PlayerStatisticsData();
        string safeLevel = string.IsNullOrWhiteSpace(levelName) ? "world" : levelName;
        string path = Path.Combine(serverDirectory, safeLevel, "stats", uuid + ".json");
        if (!File.Exists(path)) return new PlayerStatisticsData();

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using JsonDocument doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            JsonElement stats = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("stats", out JsonElement nested) ? nested : root;
            if (stats.ValueKind != JsonValueKind.Object) return new PlayerStatisticsData();

            JsonElement custom = stats.TryGetProperty("minecraft:custom", out JsonElement c) && c.ValueKind == JsonValueKind.Object ? c : default;

            long Custom(params string[] keys)
            {
                foreach (string k in keys)
                {
                    if (custom.ValueKind == JsonValueKind.Object && TryLong(custom, k) is long v1) return v1;
                    if (TryLong(stats, k) is long v2) return v2;
                }
                return 0;
            }

            var customVals = new Dictionary<string, long>(StringComparer.Ordinal);
            if (custom.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty p in custom.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out long cv)) customVals[p.Name] = cv;
            foreach (JsonProperty p in stats.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out long sv)) customVals.TryAdd(p.Name, sv);

            var kills = FullEntries(stats, "minecraft:killed", "stat.entityKills");
            var mined = FullEntries(stats, "minecraft:mined", "stat.mineBlock");
            return new PlayerStatisticsData
            {
                HasFile = true,
                PlayTimeTicks = Custom("minecraft:play_time", "minecraft:time_played", "stat.playOneMinute", "playOneMinute", "minecraft:total_world_time"),
                MobKills = Custom("minecraft:mob_kills", "stat.mobKills"),
                PlayerKills = Custom("minecraft:player_kills", "stat.playerKills"),
                Deaths = Custom("minecraft:deaths", "stat.deaths"),
                WalkCm = Custom("minecraft:walk_one_cm", "stat.walkOneCm"),
                SprintCm = Custom("minecraft:sprint_one_cm", "stat.sprintOneCm"),
                MinedTotal = SumMap(stats, "minecraft:mined", "stat.mineBlock"),
                UsedTotal = SumMap(stats, "minecraft:used", "stat.useItem"),
                CraftedTotal = SumMap(stats, "minecraft:crafted", "stat.craftItem"),
                PickedUpTotal = SumMap(stats, "minecraft:picked_up"),
                CustomValues = customVals,
                AllKills = kills,
                AllMined = mined,
                AllUsed = FullEntries(stats, "minecraft:used", "stat.useItem"),
                AllCrafted = FullEntries(stats, "minecraft:crafted", "stat.craftItem"),
                AllPickedUp = FullEntries(stats, "minecraft:picked_up"),
                AllDropped = FullEntries(stats, "minecraft:dropped"),
                TopKills = kills.Take(10).ToList(),
                TopMined = mined.Take(10).ToList()
            };
        }
        catch { return new PlayerStatisticsData(); }
    }

    private static long? TryLong(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v) ? v : null;

    private static long SumMap(JsonElement stats, params string[] names)
    {
        foreach (string name in names)
            if (stats.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Object)
            {
                long sum = 0;
                foreach (JsonProperty p in el.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out long v) && v > 0) sum += v;
                return sum;
            }
        return 0;
    }

    private static List<PlayerTopEntry> FullEntries(JsonElement stats, params string[] names)
    {
        foreach (string name in names)
            if (stats.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Object)
            {
                return el.EnumerateObject()
                    .Where(p => p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out long v) && v > 0)
                    .Select(p => new PlayerTopEntry(p.Name, p.Value.GetInt64()))
                    .OrderByDescending(x => x.Count)
                    .ToList();
            }
        return new List<PlayerTopEntry>();
    }

    // ------------------------------------------------------------------
    // Форматирование: компактные числа + точные подписи, дни, метры → км.
    // ------------------------------------------------------------------

    private static readonly CultureInfo RuCulture = CultureInfo.GetCultureInfo("ru-RU");

    public static string FormatCompact(long value)
    {
        if (value < 0) value = 0;
        return value switch
        {
            >= 1_000_000_000 => (value / 1_000_000_000d).ToString("0.##", RuCulture) + " млрд",
            >= 1_000_000 => (value / 1_000_000d).ToString("0.##", RuCulture) + " млн",
            >= 10_000 => (value / 1_000d).ToString("0.#", RuCulture) + " тыс.",
            _ => value.ToString("N0", RuCulture)
        };
    }

    public static string FormatExact(long value) => Math.Max(0, value).ToString("N0", RuCulture);

    public static string FormatDistanceFromCm(long cm)
    {
        double meters = Math.Max(0, cm) / 100.0;
        if (meters >= 10_000) return (meters / 1_000d).ToString("#,##0.##", RuCulture) + " км";
        if (meters >= 1000) return meters.ToString("N0", RuCulture) + " м";
        return (Math.Round(meters)).ToString("0", RuCulture) + " м";
    }

    public static string FormatPlayDays(long ticks)
    {
        double days = Math.Max(0, ticks) / 20.0 / 86400.0;
        return days.ToString("#,##0.##", RuCulture) + " дн.";
    }

    public static string FormatPlayDuration(long ticks)
    {
        long totalSeconds = Math.Max(0, ticks) / 20;
        long days = totalSeconds / 86400;
        long hours = (totalSeconds % 86400) / 3600;
        long minutes = (totalSeconds % 3600) / 60;
        var parts = new List<string>();
        if (days > 0) parts.Add($"{days} дн.");
        if (hours > 0 || days > 0) parts.Add($"{hours} ч.");
        parts.Add($"{minutes} мин.");
        return string.Join(" ", parts);
    }

    public static string PrettifyId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "—";
        int colon = id.IndexOf(':');
        string local = colon >= 0 ? id[(colon + 1)..] : id;
        int slash = local.LastIndexOf('/');
        if (slash >= 0 && slash < local.Length - 1) local = local[(slash + 1)..];
        string[] words = local.Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
            if (words[i].Length > 0) words[i] = char.ToUpperInvariant(words[i][0]) + words[i][1..];
        return words.Length > 0 ? string.Join(" ", words) : local;
    }
}
