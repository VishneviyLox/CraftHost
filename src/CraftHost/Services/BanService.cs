using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>Запись о бане игрока (из banned-players.json с учётом временных банов CraftHost).</summary>
public sealed record BanRecord(string Uuid, string Name, string Reason, string Source, DateTimeOffset? ExpiresAt)
{
    public bool IsPermanent => ExpiresAt == null;
    public string ExpiresText => ExpiresAt is DateTimeOffset d ? "до " + d.LocalDateTime.ToString("dd.MM.yyyy HH:mm") : "навсегда";
    public string RemainingText
    {
        get
        {
            if (ExpiresAt is not DateTimeOffset d) return "";
            TimeSpan left = d - DateTimeOffset.Now;
            if (left <= TimeSpan.Zero) return "истёк";
            if (left.TotalDays >= 1) return $"осталось {(int)left.TotalDays} д {left.Hours} ч";
            if (left.TotalHours >= 1) return $"осталось {(int)left.TotalHours} ч {left.Minutes} мин";
            return $"осталось {Math.Max(1, (int)left.TotalMinutes)} мин";
        }
    }
}

public sealed record BanResult(bool Success, string Message);

/// <summary>
/// Баны игроков: постоянные и временные. Временный бан = ванильная команда ban + запись срока
/// в banned-players.json (поле expires) и в crafthost/timed-bans.json; по истечении срока
/// CraftHost автоматически отправляет pardon. Работает и при остановленном сервере (правит файл напрямую).
/// </summary>
public sealed partial class BanService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly ServerManager _server;
    private readonly object _sync = new();
    private readonly Timer _timer;
    private bool _disposed;

    public event Action? BansChanged;

    public BanService(SettingsService settings, ServerManager server)
    {
        _settings = settings;
        _server = server;
        _timer = new Timer(_ => _ = ProcessExpiredAsync(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15));
    }

    public string ServerDirectory => _settings.Settings.Server.ServerDirectory ?? "";
    private string BannedPlayersPath => Path.Combine(ServerDirectory, "banned-players.json");
    private string TimedBansPath => Path.Combine(ServerDirectory, "crafthost", "timed-bans.json");

    // ---------------------------------------------------------------------
    // Чтение списка банов
    // ---------------------------------------------------------------------

    public static IReadOnlyList<BanRecord> ReadBans(string serverDirectory)
    {
        var result = new List<BanRecord>();
        if (string.IsNullOrWhiteSpace(serverDirectory)) return result;
        string bannedPath = Path.Combine(serverDirectory, "banned-players.json");
        var file = ReadBanFile(bannedPath);
        var timed = ReadTimed(Path.Combine(serverDirectory, "crafthost", "timed-bans.json"));

        foreach (BanFileEntry e in file)
        {
            DateTimeOffset? expires = ParseExpires(e.expires);
            TimedBan? t = timed.FirstOrDefault(x => string.Equals(x.Name, e.name, StringComparison.OrdinalIgnoreCase));
            if (t != null)
            {
                expires = t.ExpiresAt;
                if (!string.IsNullOrWhiteSpace(t.Reason)) e.reason = t.Reason;
            }
            result.Add(new BanRecord(e.uuid ?? "", e.name ?? "", string.IsNullOrWhiteSpace(e.reason) ? "Без причины" : e.reason!, string.IsNullOrWhiteSpace(e.source) ? "Server" : e.source!, expires));
        }
        // Временные баны, которых почему-то нет в banned-players.json (например, файл перезаписан сервером).
        foreach (TimedBan t in timed)
        {
            if (result.Any(r => string.Equals(r.Name, t.Name, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(new BanRecord(t.Uuid ?? "", t.Name, string.IsNullOrWhiteSpace(t.Reason) ? "Без причины" : t.Reason, "CraftHost", t.ExpiresAt));
        }
        return result.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<BanRecord> GetBans() => ReadBans(ServerDirectory);

    // ---------------------------------------------------------------------
    // Бан / разбан
    // ---------------------------------------------------------------------

    public async Task<BanResult> BanAsync(string name, string? reason, TimeSpan? duration, string source = "CraftHost")
    {
        name = (name ?? "").Trim();
        if (!IsValidName(name)) return new BanResult(false, "Некорректное имя игрока.");
        string cleanReason = CleanReason(reason);
        DateTimeOffset? expiresAt = duration is TimeSpan d && d > TimeSpan.Zero ? DateTimeOffset.Now + d : null;

        bool serverRunning = _server.Status is ServerStatus.Running or ServerStatus.Starting;
        string uuid = FindUuid(name);
        if (serverRunning)
        {
            try
            {
                await _server.SendCommandAsync($"ban {name} {cleanReason}").ConfigureAwait(false);
                await Task.Delay(500).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new BanResult(false, "Не удалось забанить игрока: " + ex.Message);
            }
        }

        // Приводим banned-players.json к нужному виду: срок (forever или дата), причина, UUID.
        lock (_sync)
        {
            List<BanFileEntry> file = ReadBanFile(BannedPlayersPath);
            BanFileEntry? entry = file.FirstOrDefault(e => string.Equals(e.name, name, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                entry = new BanFileEntry
                {
                    uuid = uuid,
                    name = name,
                    created = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                    source = source,
                    expires = "forever",
                    reason = cleanReason
                };
                file.Add(entry);
            }
            entry.reason = cleanReason;
            entry.source = source;
            entry.expires = expiresAt is DateTimeOffset exp ? FormatExpires(exp) : "forever";
            if (string.IsNullOrWhiteSpace(entry.uuid)) entry.uuid = uuid;
            WriteBanFile(BannedPlayersPath, file);

            List<TimedBan> timed = ReadTimed(TimedBansPath);
            timed.RemoveAll(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (expiresAt is DateTimeOffset e)
            {
                timed.Add(new TimedBan { Name = name, Uuid = entry.uuid, Reason = cleanReason, ExpiresAt = e });
            }
            WriteTimed(TimedBansPath, timed);
        }

        string durationText = expiresAt is DateTimeOffset x ? "до " + x.LocalDateTime.ToString("dd.MM.yyyy HH:mm") : "навсегда";
        RaiseChanged();
        return new BanResult(true, $"Игрок {name} забанен ({durationText}). Причина: {cleanReason}");
    }

    public async Task<BanResult> PardonAsync(string name)
    {
        name = (name ?? "").Trim();
        if (!IsValidName(name)) return new BanResult(false, "Некорректное имя игрока.");
        bool serverRunning = _server.Status is ServerStatus.Running or ServerStatus.Starting;
        string? error = null;
        if (serverRunning)
        {
            try { await _server.SendCommandAsync($"pardon {name}").ConfigureAwait(false); await Task.Delay(400).ConfigureAwait(false); }
            catch (Exception ex) { error = ex.Message; }
        }

        bool removed = false;
        lock (_sync)
        {
            List<BanFileEntry> file = ReadBanFile(BannedPlayersPath);
            removed = file.RemoveAll(e => string.Equals(e.name, name, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) WriteBanFile(BannedPlayersPath, file);

            List<TimedBan> timed = ReadTimed(TimedBansPath);
            removed |= timed.RemoveAll(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;
            WriteTimed(TimedBansPath, timed);
        }

        if (error != null && !removed) return new BanResult(false, "Не удалось разбанить игрока: " + error);
        RaiseChanged();
        return new BanResult(true, removed || serverRunning ? $"Игрок {name} разбанен." : $"Игрок {name} не найден в списке забаненных.");
    }

    /// <summary>Убирает временный бан игрока из crafthost/timed-bans.json (при полном удалении игрока).</summary>
    public void RemoveTimedFor(string name)
    {
        lock (_sync)
        {
            List<TimedBan> timed = ReadTimed(TimedBansPath);
            if (timed.RemoveAll(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) > 0)
                WriteTimed(TimedBansPath, timed);
        }
    }

    /// <summary>Снимает истёкшие временные баны (pardon на сервере или правка файла при остановленном сервере).</summary>
    public async Task ProcessExpiredAsync()
    {
        if (_disposed) return;
        string dir = ServerDirectory;
        if (string.IsNullOrWhiteSpace(dir)) return;
        List<TimedBan> timed;
        lock (_sync) { timed = ReadTimed(TimedBansPath); }
        DateTimeOffset now = DateTimeOffset.Now;
        List<TimedBan> expired = timed.Where(t => t.ExpiresAt <= now).ToList();
        if (expired.Count == 0) return;

        bool serverRunning = _server.Status is ServerStatus.Running or ServerStatus.Starting;
        foreach (TimedBan t in expired)
        {
            if (serverRunning)
            {
                try { await _server.SendCommandAsync($"pardon {t.Name}").ConfigureAwait(false); } catch { /* повторим в следующий раз */ continue; }
            }
            lock (_sync)
            {
                List<BanFileEntry> file = ReadBanFile(BannedPlayersPath);
                if (file.RemoveAll(e => string.Equals(e.name, t.Name, StringComparison.OrdinalIgnoreCase)) > 0)
                    WriteBanFile(BannedPlayersPath, file);
                List<TimedBan> list = ReadTimed(TimedBansPath);
                list.RemoveAll(x => string.Equals(x.Name, t.Name, StringComparison.OrdinalIgnoreCase));
                WriteTimed(TimedBansPath, list);
            }
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try { BansChanged?.Invoke(); } catch { }
    }

    // ---------------------------------------------------------------------
    // Файлы banned-players.json и timed-bans.json
    // ---------------------------------------------------------------------

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class BanFileEntry
    {
        public string uuid { get; set; } = "";
        public string name { get; set; } = "";
        public string created { get; set; } = "";
        public string source { get; set; } = "";
        public string expires { get; set; } = "forever";
        public string reason { get; set; } = "";
    }

    private sealed class TimedBan
    {
        public string Name { get; set; } = "";
        public string Uuid { get; set; } = "";
        public string Reason { get; set; } = "";
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private static List<BanFileEntry> ReadBanFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return new List<BanFileEntry>();
            string text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new List<BanFileEntry>();
            return JsonSerializer.Deserialize<List<BanFileEntry>>(text, JsonOptions) ?? new List<BanFileEntry>();
        }
        catch
        {
            return new List<BanFileEntry>();
        }
    }

    private static void WriteBanFile(string path, List<BanFileEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(entries, JsonOptions), new UTF8Encoding(false));
        }
        catch { /* ignore */ }
    }

    private static List<TimedBan> ReadTimed(string path)
    {
        try
        {
            if (!File.Exists(path)) return new List<TimedBan>();
            return JsonSerializer.Deserialize<List<TimedBan>>(File.ReadAllText(path), JsonOptions) ?? new List<TimedBan>();
        }
        catch
        {
            return new List<TimedBan>();
        }
    }

    private static void WriteTimed(string path, List<TimedBan> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (entries.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            File.WriteAllText(path, JsonSerializer.Serialize(entries, JsonOptions), new UTF8Encoding(false));
        }
        catch { /* ignore */ }
    }

    private static string FormatExpires(DateTimeOffset value)
    {
        TimeSpan offset = value.Offset;
        string sign = offset < TimeSpan.Zero ? "-" : "+";
        return value.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + sign + Math.Abs(offset.Hours).ToString("00") + Math.Abs(offset.Minutes).ToString("00");
    }

    private static DateTimeOffset? ParseExpires(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string value = raw.Trim();
        if (value.Equals("forever", StringComparison.OrdinalIgnoreCase)) return null;
        value = OffsetColonRegex().Replace(value, " $1$2");
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTimeOffset dto)) return dto;
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime dt)) return new DateTimeOffset(dt);
        return null;
    }

    private string FindUuid(string name)
    {
        string dir = ServerDirectory;
        try
        {
            string usercache = Path.Combine(dir, "usercache.json");
            if (File.Exists(usercache))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(usercache));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        if (item.TryGetProperty("name", out JsonElement n) && string.Equals(n.GetString(), name, StringComparison.OrdinalIgnoreCase) &&
                            item.TryGetProperty("uuid", out JsonElement u) && u.GetString() is { Length: > 0 } uuid)
                            return uuid;
                    }
                }
            }
        }
        catch { /* ignore */ }
        return OfflineUuid(name);
    }

    public static string OfflineUuid(string name)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash).ToString("D");
    }

    private static bool IsValidName(string? name) => !string.IsNullOrWhiteSpace(name) && PlayerNameRegex().IsMatch(name);

    private static string CleanReason(string? reason)
    {
        string clean = (reason ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0) clean = "Заблокирован администратором";
        if (clean.Length > 150) clean = clean[..150];
        return clean;
    }

    /// <summary>Разбирает срок бана: 30m/30м, 2h/2ч, 7d/7д, 1w/1н, forever/навсегда/perm. Возвращает null для «навсегда».</summary>
    public static bool TryParseDuration(string token, out TimeSpan? duration)
    {
        duration = null;
        string t = (token ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0) return false;
        if (t is "forever" or "perm" or "permanent" or "навсегда" or "бессрочно" or "0" or "-")
        {
            duration = null;
            return true;
        }
        Match m = DurationRegex().Match(t);
        if (!m.Success) return false;
        if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value <= 0) return false;
        string unit = m.Groups[2].Value;
        TimeSpan ts = unit switch
        {
            "s" or "с" or "сек" => TimeSpan.FromSeconds(value),
            "m" or "м" or "мин" => TimeSpan.FromMinutes(value),
            "h" or "ч" or "час" => TimeSpan.FromHours(value),
            "d" or "д" or "дн" => TimeSpan.FromDays(value),
            "w" or "н" or "нед" => TimeSpan.FromDays(value * 7),
            _ => TimeSpan.Zero
        };
        if (ts <= TimeSpan.Zero) return false;
        duration = ts;
        return true;
    }

    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is not TimeSpan d) return "навсегда";
        if (d.TotalDays >= 1) return $"{(int)d.TotalDays} д {d.Hours} ч";
        if (d.TotalHours >= 1) return $"{(int)d.TotalHours} ч {d.Minutes} мин";
        return $"{Math.Max(1, (int)d.TotalMinutes)} мин";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
    }

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,16}$")]
    private static partial Regex PlayerNameRegex();

    [GeneratedRegex(@"([+-]\d\d):(\d\d)$")]
    private static partial Regex OffsetColonRegex();

    [GeneratedRegex(@"^(\d+(?:[.,]\d+)?)\s*([a-zа-я]+)$")]
    private static partial Regex DurationRegex();
}
