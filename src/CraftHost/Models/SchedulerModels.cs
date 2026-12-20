namespace CraftHost.Models;

/// <summary>Задача планировщика: сообщение и время отправки в Minecraft и/или Telegram.</summary>
public sealed class ScheduledTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Message { get; set; } = "";
    public DateTimeOffset SendAt { get; set; }
    public bool SendToMinecraft { get; set; } = true;
    public bool SendToTelegram { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed record ScheduledTaskResult(ScheduledTask Task, bool MinecraftSent, bool TelegramSent, int TelegramDelivered, string? Error = null);
