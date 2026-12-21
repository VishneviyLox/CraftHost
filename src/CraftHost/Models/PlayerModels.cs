using System.Windows.Media;
using CraftHost.Services;

namespace CraftHost.Models;

public sealed class PlayerRecord
{
    public string Uuid { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsOnline { get; init; }
    public bool IsBanned { get; init; }
    public string BanReason { get; init; } = "";
    public string BanExpiresText { get; init; } = "";
    public bool IsOp { get; init; }
    public bool IsWhitelisted { get; init; }
    public bool AdminSendBlocked { get; init; }
    public bool HasData { get; init; }
    public DateTime? LastSeen { get; init; }
    public int InventoryCount { get; init; }
    public int XpLevel { get; init; }
    public float Health { get; init; } = 20f;
    public int FoodLevel { get; init; } = 20;
    public int GameType { get; init; }
    public string PlayerDataPath { get; init; } = "";
    public ImageSource? Avatar { get; set; }
    public bool HasAvatar => Avatar != null;

    public string UuidShort => Uuid.Length >= 8 ? Uuid[..8] + "…" : Uuid;
    public string Initial => string.IsNullOrEmpty(Name) ? "?" : char.ToUpperInvariant(Name[0]).ToString();
    public string GameModeName => GameType switch
    {
        1 => "Творческий",
        2 => "Приключение",
        3 => "Наблюдатель",
        _ => "Выживание"
    };
    public string LastSeenText => LastSeen is DateTime dt ? dt.ToString("dd.MM.yyyy HH:mm") : "нет данных";
    public string BanInfoText => IsBanned ? $"Причина: {(string.IsNullOrWhiteSpace(BanReason) ? "не указана" : BanReason)} · {(string.IsNullOrWhiteSpace(BanExpiresText) ? "навсегда" : BanExpiresText)}" : "";
    public string StatusText => IsOnline ? "В сети" : IsBanned ? "Забанен" : "Не в сети";
    public string InventoryText => HasData ? $"{InventoryCount} предм." : "нет данных";
    public string FlagsText
    {
        get
        {
            var flags = new List<string>();
            if (IsOp) flags.Add("OP");
            if (IsWhitelisted) flags.Add("Whitelist");
            if (IsBanned) flags.Add("Бан");
            if (AdminSendBlocked) flags.Add("Без /admin send");
            return flags.Count > 0 ? string.Join(" · ", flags) : "Обычный игрок";
        }
    }
}

public sealed class InventoryItem
{
    public int Slot { get; set; }
    public string Id { get; set; } = "";
    public int Count { get; set; } = 1;
    public NbtTag? Tag { get; set; }
}

public sealed class PlayerInventoryData
{
    public string Uuid { get; init; } = "";
    public string Name { get; init; } = "";
    public int XpLevel { get; init; }
    public float Health { get; init; } = 20f;
    public int FoodLevel { get; init; } = 20;
    public int GameType { get; init; }
    public List<InventoryItem> Items { get; init; } = new();
}
