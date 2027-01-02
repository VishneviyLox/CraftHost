using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CraftHost.Models;

namespace CraftHost.Services;

public enum TelegramUserStatus
{
    Pending,
    Approved,
    Admin,
    Blocked
}

public sealed class TelegramUser
{
    public long Id { get; set; }
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Username { get; set; } = "";
    public TelegramUserStatus Status { get; set; } = TelegramUserStatus.Pending;
    public bool HasContacted { get; set; } = true;
    public bool IsBetaTester { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public string AvatarFile { get; set; } = "";
    /// <summary>Выбранный в боте сервер. Игрок получает адрес и уведомления именно этого сервера.</summary>
    public string SelectedServerId { get; set; } = "";

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            string full = CleanName((FirstName + " " + LastName).Trim());
            return full.Length > 0 ? full : (string.IsNullOrWhiteSpace(Username) ? "Пользователь " + Id : "@" + Username);
        }
    }

    private static string CleanName(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    [JsonIgnore]
    public string UsernameText => string.IsNullOrWhiteSpace(Username) ? "без username" : "@" + Username;

    /// <summary>Имя и @username для кнопок и карточек: ник всегда виден, даже если совпадает с отображаемым именем.</summary>
    [JsonIgnore]
    public string DisplayNameWithUsername
    {
        get
        {
            string name = DisplayName;
            if (string.IsNullOrWhiteSpace(Username)) return name;
            string handle = "@" + Username;
            return name.Equals(handle, StringComparison.OrdinalIgnoreCase) || name.EndsWith("(" + handle + ")", StringComparison.OrdinalIgnoreCase)
                ? name
                : $"{name} ({handle})";
        }
    }

    [JsonIgnore]
    public bool CanBeBetaTester => Status is TelegramUserStatus.Approved or TelegramUserStatus.Admin;

    [JsonIgnore]
    public string BetaText => IsBetaTester ? "🧪 Участник beta-теста" : "";

    [JsonIgnore]
    public string StatusText => Status switch
    {
        TelegramUserStatus.Admin => "Администратор",
        TelegramUserStatus.Approved => "Пользователь",
        TelegramUserStatus.Pending => "Ожидает одобрения",
        _ => "Заблокирован"
    };
}

/// <summary>
/// Пользователи Telegram-бота: заявки на вступление, одобренные пользователи, администраторы и чёрный список.
/// Синхронизирует AdminIds и NotificationChatIds в настройках с ролями пользователей.
/// </summary>
public sealed class TelegramUserStore
{
    private readonly SettingsService _settings;
    private readonly string _file;
    private readonly object _sync = new();
    private List<TelegramUser> _users = new();

    public event Action? UsersChanged;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public TelegramUserStore(SettingsService settings, AppPaths paths)
    {
        _settings = settings;
        Directory.CreateDirectory(paths.AppDataDirectory);
        _file = Path.Combine(paths.AppDataDirectory, "telegram-users.json");
        Load();
        SyncFromSettings();
    }

    public string AvatarDirectory
    {
        get
        {
            string dir = Path.Combine(Path.GetDirectoryName(_file)!, "avatars");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_file))
                _users = JsonSerializer.Deserialize<List<TelegramUser>>(File.ReadAllText(_file), JsonOptions) ?? new List<TelegramUser>();
        }
        catch
        {
            _users = new List<TelegramUser>();
        }
    }

    private void SyncFromSettings()
    {
        lock (_sync)
        {
            TelegramSettings t = _settings.Settings.Telegram;
            bool changed = false;
            foreach (long id in t.AdminIds)
            {
                TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
                if (u == null)
                {
                    _users.Add(new TelegramUser { Id = id, FirstName = "", Status = TelegramUserStatus.Admin, HasContacted = true });
                    changed = true;
                }
                else if (u.Status != TelegramUserStatus.Admin)
                {
                    u.Status = TelegramUserStatus.Admin;
                    changed = true;
                }
            }
            foreach (long id in t.NotificationChatIds)
            {
                TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
                if (u == null)
                {
                    _users.Add(new TelegramUser { Id = id, FirstName = "", Status = TelegramUserStatus.Approved, HasContacted = true });
                    changed = true;
                }
            }
            if (changed) SaveLocked();
        }
    }

    public IReadOnlyList<TelegramUser> GetUsers()
    {
        lock (_sync)
        {
            return _users.OrderBy(u => u.Status == TelegramUserStatus.Pending ? 0 : u.Status == TelegramUserStatus.Admin ? 1 : u.Status == TelegramUserStatus.Approved ? 2 : 3)
                .ThenBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).Select(Clone).ToList();
        }
    }

    public TelegramUser? GetUser(long id)
    {
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            return u == null ? null : Clone(u);
        }
    }

    public TelegramUserStatus? GetStatus(long id)
    {
        lock (_sync)
        {
            return _users.FirstOrDefault(x => x.Id == id)?.Status;
        }
    }

    public bool IsAdmin(long id)
    {
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            return u?.Status == TelegramUserStatus.Admin || _settings.Settings.Telegram.AdminIds.Contains(id);
        }
    }

    public bool IsBlocked(long id) => GetStatus(id) == TelegramUserStatus.Blocked;

    /// <summary>Регистрирует/обновляет профиль по данным Telegram. Возвращает (пользователь, новый ли он).</summary>
    public (TelegramUser User, bool IsNew) EnsureProfile(long id, string firstName, string lastName, string username)
    {
        bool isNew = false;
        TelegramUser result;
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            if (u == null)
            {
                isNew = true;
                TelegramSettings t = _settings.Settings.Telegram;
                TelegramUserStatus status = t.AdminIds.Contains(id) ? TelegramUserStatus.Admin
                    : t.NotificationChatIds.Contains(id) ? TelegramUserStatus.Approved
                    : TelegramUserStatus.Pending;
                u = new TelegramUser { Id = id, Status = status };
                _users.Add(u);
            }
            u.FirstName = string.IsNullOrWhiteSpace(firstName) ? u.FirstName : firstName.Trim();
            u.LastName = string.IsNullOrWhiteSpace(lastName) ? u.LastName : lastName.Trim();
            u.Username = (username ?? "").Trim().TrimStart('@');
            u.HasContacted = true;
            u.LastSeen = DateTimeOffset.Now;
            if (isNew && u.Status == TelegramUserStatus.Pending) { /* остаётся в ожидании */ }
            SaveLocked();
            result = Clone(u);
        }
        RaiseChanged();
        return (result, isNew);
    }

    public void Approve(long id)
    {
        Update(id, u => u.Status = TelegramUserStatus.Approved, addRecipient: true);
    }

    public void Promote(long id)
    {
        Update(id, u => u.Status = TelegramUserStatus.Admin, addAdmin: true);
    }

    public void Demote(long id)
    {
        Update(id, u => u.Status = TelegramUserStatus.Approved, removeAdmin: true, addRecipient: true);
    }

    public void Block(long id)
    {
        Update(id, u => u.Status = TelegramUserStatus.Blocked, removeAdmin: true, removeRecipient: true);
    }

    public void Unblock(long id)
    {
        // Разблокировка только снимает бан: пользователь снова попадает в ожидающие одобрения
        // и НЕ добавляется автоматически в одобренные/получатели уведомлений.
        Update(id, u => u.Status = TelegramUserStatus.Pending, removeAdmin: true, removeRecipient: true);
    }

    /// <summary>Отклонить заявку: убрать пользователя из списка (не блокируя).</summary>
    public void Reject(long id) => Remove(id);

    /// <summary>Удалить пользователя из списка (не блокируя).</summary>
    public void Remove(long id)
    {
        lock (_sync)
        {
            _users.RemoveAll(x => x.Id == id);
            TelegramSettings t = _settings.Settings.Telegram;
            t.AdminIds.Remove(id);
            t.NotificationChatIds.Remove(id);
            SaveLocked();
        }
        SaveSettings();
        RaiseChanged();
    }

    /// <summary>Ручное добавление по ID (пользователь, возможно, ещё не писал боту — тогда HasContacted=false).</summary>
    public TelegramUser AddManual(long id, string firstName = "", string lastName = "", string username = "", bool hasContacted = false)
    {
        TelegramUser result;
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            if (u == null)
            {
                u = new TelegramUser { Id = id, FirstName = firstName, LastName = lastName, Username = username.TrimStart('@'), Status = TelegramUserStatus.Approved, HasContacted = hasContacted };
                _users.Add(u);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(firstName)) u.FirstName = firstName;
                if (!string.IsNullOrWhiteSpace(lastName)) u.LastName = lastName;
                if (!string.IsNullOrWhiteSpace(username)) u.Username = username.TrimStart('@');
                if (hasContacted) u.HasContacted = true;
                if (u.Status == TelegramUserStatus.Blocked) u.Status = TelegramUserStatus.Approved;
                else if (u.Status == TelegramUserStatus.Pending) u.Status = TelegramUserStatus.Approved;
            }
            TelegramSettings t = _settings.Settings.Telegram;
            if (!t.NotificationChatIds.Contains(id)) t.NotificationChatIds.Add(id);
            SaveLocked();
            result = Clone(u);
        }
        SaveSettings();
        RaiseChanged();
        return result;
    }

    /// <summary>Обновляет имя/username по данным getChat, не меняя статус и флаг «писал боту».</summary>
    public bool UpdateProfile(long id, string firstName, string lastName, string username)
    {
        bool changed = false;
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            if (u == null) return false;
            if (!string.IsNullOrWhiteSpace(firstName) && u.FirstName != firstName) { u.FirstName = firstName; changed = true; }
            if (!string.IsNullOrWhiteSpace(lastName) && u.LastName != lastName) { u.LastName = lastName; changed = true; }
            string uname = (username ?? "").Trim().TrimStart('@');
            if (uname.Length > 0 && u.Username != uname) { u.Username = uname; changed = true; }
            if (changed) SaveLocked();
        }
        if (changed) RaiseChanged();
        return changed;
    }

    public void SetAvatar(long id, string filePath)
    {
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            if (u == null) return;
            u.AvatarFile = filePath;
            SaveLocked();
        }
        RaiseChanged();
    }

    /// <summary>Добавляет пользователя в beta-тест или убирает из него. Beta-тестеры получают уведомления о техническом обслуживании.</summary>
    public bool SetBeta(long id, bool enabled)
    {
        bool changed = false;
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            if (u == null) return false;
            if (enabled && u.Status is not (TelegramUserStatus.Approved or TelegramUserStatus.Admin)) return false;
            if (u.IsBetaTester != enabled)
            {
                u.IsBetaTester = enabled;
                SaveLocked();
                changed = true;
            }
        }
        if (changed) RaiseChanged();
        return changed;
    }

    public bool IsBetaTester(long id)
    {
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            return u is { IsBetaTester: true, Status: TelegramUserStatus.Approved or TelegramUserStatus.Admin };
        }
    }

    public IReadOnlyList<long> GetBetaTesterIds()
    {
        lock (_sync)
        {
            return _users.Where(u => u.IsBetaTester && u.Status is TelegramUserStatus.Approved or TelegramUserStatus.Admin)
                .Select(u => u.Id).Distinct().ToList();
        }
    }

    private void Update(long id, Action<TelegramUser> change, bool addAdmin = false, bool removeAdmin = false, bool addRecipient = false, bool removeRecipient = false)
    {
        lock (_sync)
        {
            TelegramUser? u = _users.FirstOrDefault(x => x.Id == id);
            if (u == null)
            {
                u = new TelegramUser { Id = id, FirstName = "Пользователь" };
                _users.Add(u);
            }
            change(u);
            TelegramSettings t = _settings.Settings.Telegram;
            if (addAdmin && !t.AdminIds.Contains(id)) t.AdminIds.Add(id);
            if (removeAdmin) t.AdminIds.Remove(id);
            if (addRecipient && !t.NotificationChatIds.Contains(id)) t.NotificationChatIds.Add(id);
            if (removeRecipient) t.NotificationChatIds.Remove(id);
            SaveLocked();
        }
        SaveSettings();
        RaiseChanged();
    }

    private void SaveSettings()
    {
        try { _settings.Save(_settings.Settings); } catch { /* ignore */ }
    }

    private void SaveLocked()
    {
        try
        {
            File.WriteAllText(_file, JsonSerializer.Serialize(_users, JsonOptions), new UTF8Encoding(false));
        }
        catch { /* ignore */ }
    }

    private static TelegramUser Clone(TelegramUser u) => new()
    {
        Id = u.Id,
        FirstName = u.FirstName,
        LastName = u.LastName,
        Username = u.Username,
        Status = u.Status,
        HasContacted = u.HasContacted,
        IsBetaTester = u.IsBetaTester,
        LastSeen = u.LastSeen,
        AvatarFile = u.AvatarFile,
        SelectedServerId = u.SelectedServerId
    };

    public bool SelectServer(long userId, string serverId)
    {
        lock (_sync)
        {
            TelegramUser? user = _users.FirstOrDefault(u => u.Id == userId);
            if (user == null) return false;
            user.SelectedServerId = serverId ?? "";
            SaveLocked();
        }
        RaiseChanged();
        return true;
    }

    private void RaiseChanged()
    {
        try { UsersChanged?.Invoke(); } catch { }
    }
}
