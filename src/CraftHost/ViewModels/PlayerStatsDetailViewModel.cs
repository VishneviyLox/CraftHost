using System.Windows.Media;
using CraftHost.Infrastructure;
using CraftHost.Services;
using MahApps.Metro.IconPacks;

namespace CraftHost.ViewModels;

public sealed class PlayerStatDetailRow : ObservableObject
{
    public required string Name { get; init; }
    public required string SubText { get; init; }
    public required string CountText { get; init; }
    public required string ExactText { get; init; }
    public string ItemId { get; init; } = "";
    public bool IsItemRow { get; init; }
    public long RawValue { get; init; }
    public PackIconMaterialKind FallbackIcon { get; init; } = PackIconMaterialKind.CubeOutline;

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set { if (SetProperty(ref _icon, value)) OnPropertyChanged(nameof(HasIcon)); } }
    public bool HasIcon => _icon != null;
}

public static class PlayerStatDetailPresenter
{
    private static readonly Dictionary<string, string> CustomNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["minecraft:play_time"] = "Время в игре", ["minecraft:time_played"] = "Время в игре",
        ["minecraft:time_since_death"] = "Время после последней смерти", ["minecraft:time_since_rest"] = "Время с последнего сна",
        ["minecraft:deaths"] = "Смертей", ["minecraft:mob_kills"] = "Убито мобов", ["minecraft:player_kills"] = "Убито игроков",
        ["minecraft:walk_one_cm"] = "Пройдено пешком", ["minecraft:sprint_one_cm"] = "Пройдено бегом",
        ["minecraft:swim_one_cm"] = "Проплыто", ["minecraft:walk_on_water_one_cm"] = "Пройдено по воде",
        ["minecraft:walk_under_water_one_cm"] = "Пройдено под водой", ["minecraft:climb_one_cm"] = "Поднято по лестницам и лианам",
        ["minecraft:fall_one_cm"] = "Высота падений суммарно", ["minecraft:fly_one_cm"] = "Пройдено в полёте",
        ["minecraft:aviate_one_cm"] = "Пролетено на элитрах", ["minecraft:boat_one_cm"] = "Пройдено на лодке",
        ["minecraft:minecart_one_cm"] = "Проехано на вагонетке", ["minecraft:horse_one_cm"] = "Проехано верхом",
        ["minecraft:pig_one_cm"] = "Проехано на свинье", ["minecraft:strider_one_cm"] = "Проехано на страйдере",
        ["minecraft:jump"] = "Прыжков", ["minecraft:sneak_time"] = "Время в краду",
        ["minecraft:damage_dealt"] = "Нанесено урона", ["minecraft:damage_taken"] = "Получено урона",
        ["minecraft:damage_dealt_resisted"] = "Урона поглощено защитой цели", ["minecraft:damage_taken_resisted"] = "Урона поглощено бронёй",
        ["minecraft:damage_blocked_by_shield"] = "Урона заблокировано щитом", ["minecraft:damage_absorbed"] = "Урона поглощено эффектом",
        ["minecraft:fish_caught"] = "Поймано рыбы и предметов удочкой", ["minecraft:animals_bred"] = "Разведено животных",
        ["minecraft:open_chest"] = "Открыто сундуков", ["minecraft:chest_opened"] = "Открыто сундуков",
        ["minecraft:traded"] = "Сделок с жителями", ["minecraft:villager_trade"] = "Торговли с жителями",
        ["minecraft:enchant_item"] = "Зачаровано предметов", ["minecraft:play_record"] = "Прослушано пластинок",
        ["minecraft:bell_ring"] = "Ударов в колокол", ["minecraft:eat_cake_slice"] = "Съедено кусков торта",
        ["minecraft:drop"] = "Выброшено предметов (клавишей Q)", ["minecraft:item_dropped"] = "Выброшено предметов",
        ["minecraft:sleep_in_bed"] = "Пережито ночей в кровати", ["minecraft:raid_trigger"] = "Начато рейдов разбойников",
        ["minecraft:raid_win"] = "Одержано побед над рейдами", ["minecraft:talked_to_villager"] = "Разговоров с жителями",
        ["stat.playOneMinute"] = "Время в игре", ["stat.deaths"] = "Смертей", ["stat.mobKills"] = "Убито мобов",
        ["stat.playerKills"] = "Убито игроков", ["stat.walkOneCm"] = "Пройдено пешком", ["stat.sprintOneCm"] = "Пройдено бегом",
        ["stat.jump"] = "Прыжков", ["stat.damageDealt"] = "Нанесено урона", ["stat.damageTaken"] = "Получено урона"
    };

    public static string NamespaceLabel(string id)
    {
        int colon = id.IndexOf(':');
        string ns = colon > 0 ? id[..colon] : "minecraft";
        return ns switch
        {
            "minecraft" => "Minecraft (ваниль)",
            "tfc" => "TerraFirmaCraft",
            "gtceu" => "GregTech CEu",
            "create" => "Create",
            _ => PlayerStatisticsService.PrettifyId(ns)
        };
    }

    public static List<PlayerStatDetailRow> BuildTabRows(PlayerStatisticsData d, string tab, ItemCatalogService catalog)
    {
        switch (tab)
        {
            case "kills":
            {
                var rows = d.AllKills.Where(x => x.Id != "minecraft:player").Select(e =>
                {
                    string name = catalog.GetEntityName(e.Id);
                    if (string.IsNullOrWhiteSpace(name)) name = PlayerStatisticsService.PrettifyId(e.Id);
                    return new PlayerStatDetailRow
                    {
                        Name = name,
                        SubText = "Источник: " + NamespaceLabel(e.Id),
                        RawValue = e.Count,
                        CountText = PlayerStatisticsService.FormatCompact(e.Count),
                        ExactText = PlayerStatisticsService.FormatExact(e.Count),
                        ItemId = e.Id,
                        FallbackIcon = PackIconMaterialKind.SkullOutline
                    };
                }).ToList();
                if (d.PlayerKills > 0)
                    rows.Add(new PlayerStatDetailRow
                    {
                        Name = "Игроки (PvP)",
                        SubText = "Показатель player_kills",
                        RawValue = d.PlayerKills,
                        CountText = PlayerStatisticsService.FormatCompact(d.PlayerKills),
                        ExactText = PlayerStatisticsService.FormatExact(d.PlayerKills),
                        FallbackIcon = PackIconMaterialKind.SwordCross
                    });
                return rows;
            }
            case "mined":
                return BuildItemRows(d.AllMined, catalog, "Всего сломано этого блока");
            case "used":
                return BuildItemRows(d.AllUsed, catalog, "Ставилось / использовалось");
            case "items":
            {
                var list = new List<PlayerStatDetailRow>();
                list.AddRange(BuildItemRows(d.AllCrafted, catalog, "Скрафчено"));
                list.AddRange(BuildItemRows(d.AllPickedUp, catalog, "Подобрано"));
                list.AddRange(BuildItemRows(d.AllDropped, catalog, "Выброшено"));
                return list;
            }
            case "custom":
            {
                return d.CustomValues
                    .OrderByDescending(kv => IsTimeKey(kv.Key) ? 0 : IsDistanceKey(kv.Key) ? 1 : kv.Key.StartsWith("minecraft:damage", StringComparison.OrdinalIgnoreCase) ? 2 : 3)
                    .ThenByDescending(kv => kv.Value)
                    .Select(kv =>
                    {
                        string label = CustomNames.TryGetValue(kv.Key, out string? n) ? n : PlayerStatisticsService.PrettifyId(kv.Key);
                        string value = FormatCustom(kv.Key, kv.Value, out string detail);
                        return new PlayerStatDetailRow
                        {
                            Name = label,
                            SubText = detail,
                            RawValue = kv.Value,
                            CountText = value,
                            ExactText = PlayerStatisticsService.FormatExact(kv.Value),
                            FallbackIcon = FallbackForCustom(kv.Key)
                        };
                    }).ToList();
            }
            default: return new List<PlayerStatDetailRow>();
        }
    }

    private static List<PlayerStatDetailRow> BuildItemRows(IEnumerable<PlayerTopEntry> entries, ItemCatalogService catalog, string actionLabel)
    {
        return entries.Select(e =>
        {
            string name = catalog.GetName(e.Id);
            if (string.IsNullOrWhiteSpace(name)) name = PlayerStatisticsService.PrettifyId(e.Id);
            return new PlayerStatDetailRow
            {
                Name = name,
                SubText = actionLabel,
                RawValue = e.Count,
                CountText = PlayerStatisticsService.FormatCompact(e.Count),
                ExactText = PlayerStatisticsService.FormatExact(e.Count),
                ItemId = e.Id,
                IsItemRow = true,
                FallbackIcon = PackIconMaterialKind.CubeOutline
            };
        }).ToList();
    }

    private static bool IsTimeKey(string k) =>
        k.EndsWith(":play_time", StringComparison.OrdinalIgnoreCase) || k.Contains("time_since", StringComparison.OrdinalIgnoreCase) ||
        k.Contains("sneak_time", StringComparison.OrdinalIgnoreCase) || k.Equals("stat.playOneMinute", StringComparison.OrdinalIgnoreCase);

    private static bool IsDistanceKey(string k) => k.EndsWith("_one_cm", StringComparison.OrdinalIgnoreCase) || k.EndsWith("OneCm", StringComparison.OrdinalIgnoreCase);

    public static string FormatCustom(string key, long value, out string detail)
    {
        if (IsTimeKey(key))
        {
            detail = $"Точно {PlayerStatisticsService.FormatExact(value)} тиков (20 тиков = 1 с)";
            return PlayerStatisticsService.FormatPlayDuration(value);
        }
        if (IsDistanceKey(key))
        {
            detail = $"Точно {PlayerStatisticsService.FormatExact(value / 100)} м";
            return PlayerStatisticsService.FormatDistanceFromCm(value);
        }
        if (key.Contains("damage", StringComparison.OrdinalIgnoreCase))
        {
            detail = $"Точно {PlayerStatisticsService.FormatExact(value)} внутренних ед. урона (10 ед. = 1 HP)";
            return (value / 10.0).ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " HP";
        }
        detail = "Точно " + PlayerStatisticsService.FormatExact(value);
        return PlayerStatisticsService.FormatCompact(value);
    }

    private static PackIconMaterialKind FallbackForCustom(string key) =>
        IsTimeKey(key) ? PackIconMaterialKind.ClockOutline :
        IsDistanceKey(key) ? PackIconMaterialKind.Walk :
        key.Contains("damage", StringComparison.OrdinalIgnoreCase) ? PackIconMaterialKind.HeartOutline :
        key.Contains("kills", StringComparison.OrdinalIgnoreCase) ? PackIconMaterialKind.SwordCross :
        PackIconMaterialKind.Counter;
}
