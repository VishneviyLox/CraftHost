using System.Text.Json;
using System.Text.RegularExpressions;

namespace CraftHost.Services;

/// <summary>
/// Преобразует команды CraftHost в команды Minecraft-сервера.
/// Сообщения "[Server]" отправляются через tellraw с цветным префиксом,
/// чтобы в игре они отличались от обычного чата.
/// </summary>
public static partial class ServerCommandHelper
{
    public const string ServerPrefix = "[Server] ";
    public const string AdminMessageMarker = "[CraftHost:AdminMessage]";

    [GeneratedRegex(@"^\s*say(?:\s+(.*))?$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SayRegex();

    /// <summary>Допустимые цвета Minecraft для tellraw.</summary>
    public static readonly string[] MinecraftColors =
    [
        "gold", "yellow", "aqua", "green", "red", "light_purple", "white", "gray",
        "dark_aqua", "dark_green", "dark_blue", "dark_purple", "dark_red", "dark_gray", "blue", "black"
    ];

    private static string NormalizeColor(string? color, string fallback)
    {
        string value = (color ?? "").Trim().ToLowerInvariant();
        return MinecraftColors.Contains(value) ? value : fallback;
    }

    /// <summary>Переписывает команду перед отправкой в консоль сервера.</summary>
    public static string RewriteForServer(string command, string prefixColor = "gold", string textColor = "yellow")
    {
        if (string.IsNullOrWhiteSpace(command)) return command;
        Match match = SayRegex().Match(command);
        if (!match.Success) return command;
        string message = match.Groups[1].Success ? match.Groups[1].Value : "";
        return BuildServerTellraw(message, prefixColor, textColor);
    }

    /// <summary>tellraw для всех игроков: цветной префикс «[Server]» и цветной текст сообщения.</summary>
    public static string BuildServerTellraw(string message, string prefixColor = "gold", string textColor = "yellow")
    {
        string clean = CleanMessage(message);
        object[] parts =
        [
            new { text = ServerPrefix, color = NormalizeColor(prefixColor, "gold"), bold = true },
            new { text = clean, color = NormalizeColor(textColor, "yellow"), bold = false }
        ];
        return "tellraw @a " + JsonSerializer.Serialize(parts, JsonOptions);
    }

    /// <summary>Личное сообщение игроку: "[CraftHost]" — зелёным, текст — белым.</summary>
    public static string BuildPrivateTellraw(string player, string message)
    {
        string clean = CleanMessage(message);
        object[] parts =
        [
            new { text = "[CraftHost] ", color = "green", bold = true },
            new { text = clean, color = "white", bold = false }
        ];
        return $"tellraw {player} " + JsonSerializer.Serialize(parts, JsonOptions);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string CleanMessage(string? message)
    {
        string clean = (message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length > 250) clean = clean[..250];
        return clean;
    }
}
