using CraftHost.Services;
using MahApps.Metro.IconPacks;

namespace CraftHost.ViewModels;

public sealed record PlayerStatTileViewModel(
    PackIconMaterialKind Icon,
    string Label,
    string Value,
    string Detail,
    string IconColor,
    string ToolTip);

public sealed record PlayerStatChipViewModel(string Name, string CountText, string ToolTip);

public sealed class PlayerStatisticsViewModel
{
    public bool HasData { get; init; }
    public IReadOnlyList<PlayerStatTileViewModel> Tiles { get; init; } = Array.Empty<PlayerStatTileViewModel>();
    public IReadOnlyList<PlayerStatChipViewModel> TopKills { get; init; } = Array.Empty<PlayerStatChipViewModel>();
    public IReadOnlyList<PlayerStatChipViewModel> TopMined { get; init; } = Array.Empty<PlayerStatChipViewModel>();
    public bool HasTopKills => TopKills.Count > 0;
    public bool HasTopMined => TopMined.Count > 0;
    public string ExtraLineText { get; init; } = "";

    public static PlayerStatisticsViewModel Build(PlayerStatisticsData d, ItemCatalogService catalog)
    {
        string kdLine = d.MobKills > 0 || d.PlayerKills > 0
            ? $"Мобов на смерть: {(d.Deaths > 0 ? (d.MobKills / (double)d.Deaths).ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) : "∞")}"
            : "За всё время в мире";

        var tiles = new List<PlayerStatTileViewModel>
        {
            new(PackIconMaterialKind.ClockOutline, "Дней в игре", PlayerStatisticsService.FormatPlayDays(d.PlayTimeTicks),
                PlayerStatisticsService.FormatPlayDuration(d.PlayTimeTicks), "#38BDF8",
                "Сколько суток игрового времени проведено на сервере (20 тиков = 1 секунда). Ниже — точное время: дни, часы и минуты."),
            new(PackIconMaterialKind.SwordCross, "Убито мобов", PlayerStatisticsService.FormatCompact(d.MobKills),
                $"Точно {PlayerStatisticsService.FormatExact(d.MobKills)}", "#4ADE80",
                $"Убито мобов всего: {PlayerStatisticsService.FormatExact(d.MobKills)}."),
            new(PackIconMaterialKind.Sword, "Убито игроков", PlayerStatisticsService.FormatCompact(d.PlayerKills),
                $"Точно {PlayerStatisticsService.FormatExact(d.PlayerKills)}", "#FBBF24",
                $"Убийств других игроков (PvP): {PlayerStatisticsService.FormatExact(d.PlayerKills)}."),
            new(PackIconMaterialKind.SkullOutline, "Смертей", PlayerStatisticsService.FormatCompact(d.Deaths),
                d.Deaths == 0 ? "Ни разу не погиб" : kdLine, "#F87171",
                $"Умер раз: {PlayerStatisticsService.FormatExact(d.Deaths)}. {kdLine}."),
            new(PackIconMaterialKind.Walk, "Пройдено", PlayerStatisticsService.FormatDistanceFromCm(d.WalkCm),
                $"Бегом: {PlayerStatisticsService.FormatDistanceFromCm(d.SprintCm)}", "#7CF2B0",
                $"Пешком точно: {PlayerStatisticsService.FormatExact(d.WalkCm / 100)} м. Бегом: {PlayerStatisticsService.FormatExact(d.SprintCm / 100)} м."),
            new(PackIconMaterialKind.Pickaxe, "Сломано блоков", PlayerStatisticsService.FormatCompact(d.MinedTotal),
                $"{PlayerStatisticsService.FormatExact(d.MinedTotal)} всего", "#38BDF8",
                $"Сломано блоков по счётчику игры: {PlayerStatisticsService.FormatExact(d.MinedTotal)}."),
            new(PackIconMaterialKind.CubeOutline, "Поставлено / исп.", PlayerStatisticsService.FormatCompact(d.UsedTotal),
                $"{PlayerStatisticsService.FormatExact(d.UsedTotal)} действий", "#C084FC",
                "Игра считает установку блоков вместе с использованием предметов (счётчик used) — поэтому указаны оба варианта."),
            new(PackIconMaterialKind.HammerWrench, "Скрафчено", PlayerStatisticsService.FormatCompact(d.CraftedTotal),
                $"{PlayerStatisticsService.FormatExact(d.CraftedTotal)} предметов", "#F59E0B",
                $"Создано через верстак/крафт: {PlayerStatisticsService.FormatExact(d.CraftedTotal)}.")
        };

        var topKills = d.TopKills.Take(8).Select(e =>
        {
            string name = catalog.GetEntityName(e.Id);
            if (string.IsNullOrWhiteSpace(name)) name = PlayerStatisticsService.PrettifyId(e.Id);
            return new PlayerStatChipViewModel(name, "×" + PlayerStatisticsService.FormatCompact(e.Count), $"{name}: убито {PlayerStatisticsService.FormatExact(e.Count)}");
        }).ToList();

        var topMined = d.TopMined.Take(6).Select(e =>
        {
            string name = catalog.GetName(e.Id);
            if (string.IsNullOrWhiteSpace(name)) name = PlayerStatisticsService.PrettifyId(e.Id);
            return new PlayerStatChipViewModel(name, "×" + PlayerStatisticsService.FormatCompact(e.Count), $"{name}: сломано {PlayerStatisticsService.FormatExact(e.Count)}");
        }).ToList();

        return new PlayerStatisticsViewModel
        {
            HasData = d.HasFile,
            Tiles = tiles,
            TopKills = topKills,
            TopMined = topMined,
            ExtraLineText = $"Подобрано предметов: {PlayerStatisticsService.FormatCompact(d.PickedUpTotal)} (точно {PlayerStatisticsService.FormatExact(d.PickedUpTotal)}). Данные из сохранённой статистики мира."
        };
    }
}
