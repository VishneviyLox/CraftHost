using System.Collections.ObjectModel;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed record ServerMemberItem(long Id, string DisplayName, string UsernameText, string DetailText);
public sealed record AvailableMemberOption(long Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Участники Telegram только конкретного сервера. Глобальные настройки бота живут на главной странице.</summary>
public sealed class ServerTelegramViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly AppServices _services;

    public ObservableCollection<ServerMemberItem> Members { get; } = new();
    public ObservableCollection<AvailableMemberOption> AvailableToAdd { get; } = new();
    public ObservableCollection<ServerMemberItem> GlobalAdmins { get; } = new();

    private AvailableMemberOption? _selectedAvailable;
    public AvailableMemberOption? SelectedAvailable { get => _selectedAvailable; set => SetProperty(ref _selectedAvailable, value); }
    private string _statusText = "";
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    public string ServerName => ActiveProfile?.Name ?? "Сервер";
    public string ServerAddress => ActiveProfile != null ? $"{ActiveProfile.Settings.ServerDisplayName} · порт {ActiveProfile.Settings.Port}" : "";
    public bool HasMembers => Members.Count > 0;
    public bool HasNoMembers => Members.Count == 0;
    public bool HasAvailable => AvailableToAdd.Count > 0;
    public bool IsExplicitList => ActiveProfile?.MembersExplicitlyConfigured ?? true;
    public bool ShowLegacyHint => ActiveProfile is { MembersExplicitlyConfigured: false };

    public RelayCommand AddSelectedCommand { get; }
    public RelayCommand<ServerMemberItem> RemoveMemberCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand UseCurrentRecipientsCommand { get; }
    public RelayCommand OpenGlobalBotSettingsCommand { get; }

    private ServerProfile? ActiveProfile => _services.SettingsService.ActiveProfile;

    public ServerTelegramViewModel(MainViewModel main, AppServices services)
    {
        _main = main;
        _services = services;
        AddSelectedCommand = new RelayCommand(AddSelected, () => SelectedAvailable != null);
        RemoveMemberCommand = new RelayCommand<ServerMemberItem>(RemoveMember);
        RefreshCommand = new RelayCommand(Refresh);
        UseCurrentRecipientsCommand = new RelayCommand(UseCurrentRecipients);
        OpenGlobalBotSettingsCommand = new RelayCommand(() => _main.OpenGlobalBotSettings());
        _services.TelegramUsers.UsersChanged += OnUsersChanged;
        Refresh();
    }

    private void OnUsersChanged()
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(Refresh);
    }

    public void Refresh()
    {
        Members.Clear(); AvailableToAdd.Clear(); GlobalAdmins.Clear();
        ServerProfile? profile = ActiveProfile;
        OnPropertyChanged(nameof(ServerName)); OnPropertyChanged(nameof(ServerAddress)); OnPropertyChanged(nameof(IsExplicitList)); OnPropertyChanged(nameof(ShowLegacyHint));

        var adminIds = new HashSet<long>(_services.SettingsService.Settings.Telegram.AdminIds);
        foreach (TelegramUser u in _services.TelegramUsers.GetUsers().Where(u => u.Status == TelegramUserStatus.Admin)) adminIds.Add(u.Id);
        foreach (long adminId in adminIds.Distinct())
        {
            TelegramUser? u = _services.TelegramUsers.GetUser(adminId);
            GlobalAdmins.Add(new ServerMemberItem(adminId, u?.DisplayName ?? ("ID " + adminId), u?.UsernameText ?? "", "Администратор бота — видит и получает уведомления всех серверов"));
        }

        var attached = new HashSet<long>(profile?.AllowedTelegramUserIds ?? new List<long>());
        foreach (long id in attached)
        {
            if (adminIds.Contains(id)) continue; // админы отображаются отдельным списком
            TelegramUser? u = _services.TelegramUsers.GetUser(id);
            Members.Add(new ServerMemberItem(id, u?.DisplayName ?? ("Пользователь " + id), u?.UsernameText ?? "", u?.StatusText ?? "Участник списка"));
        }

        foreach (TelegramUser u in _services.TelegramUsers.GetUsers().Where(u => u.Status == TelegramUserStatus.Approved).OrderBy(u => u.DisplayName))
        {
            if (adminIds.Contains(u.Id) || attached.Contains(u.Id)) continue;
            AvailableToAdd.Add(new AvailableMemberOption(u.Id, u.DisplayNameWithUsername));
        }

        if (SelectedAvailable == null || AvailableToAdd.All(x => x.Id != SelectedAvailable.Id)) SelectedAvailable = AvailableToAdd.FirstOrDefault();
        AddSelectedCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasMembers)); OnPropertyChanged(nameof(HasNoMembers)); OnPropertyChanged(nameof(HasAvailable));
    }

    private void AddSelected()
    {
        ServerProfile? profile = ActiveProfile;
        if (profile == null || SelectedAvailable == null) return;
        if (!profile.AllowedTelegramUserIds.Contains(SelectedAvailable.Id)) profile.AllowedTelegramUserIds.Add(SelectedAvailable.Id);
        profile.MembersExplicitlyConfigured = true;
        _services.SettingsService.Save(_services.SettingsService.Settings);
        StatusText = $"✅ {SelectedAvailable.Label} добавлен в участники сервера «{profile.Name}». Уведомления этого сервера теперь приходят ему.";
        Refresh();
        _main.Servers.RefreshCards();
    }

    private void RemoveMember(ServerMemberItem? item)
    {
        ServerProfile? profile = ActiveProfile;
        if (profile == null || item == null) return;
        profile.AllowedTelegramUserIds.Remove(item.Id);
        profile.MembersExplicitlyConfigured = true;
        _services.SettingsService.Save(_services.SettingsService.Settings);
        StatusText = $"Участник {item.DisplayName} убран из списка сервера «{profile.Name}» — уведомления этого сервера ему больше не приходят.";
        Refresh();
        _main.Servers.RefreshCards();
    }

    private void UseCurrentRecipients()
    {
        ServerProfile? profile = ActiveProfile;
        if (profile == null) return;
        var adminIds = new HashSet<long>(_services.SettingsService.Settings.Telegram.AdminIds);
        var ids = new List<long>(_services.SettingsService.Settings.Telegram.NotificationChatIds);
        ids.AddRange(_services.TelegramUsers.GetUsers().Where(u => u.Status == TelegramUserStatus.Approved).Select(u => u.Id));
        profile.AllowedTelegramUserIds = ids.Where(id => !adminIds.Contains(id)).Distinct().ToList();
        profile.MembersExplicitlyConfigured = true;
        _services.SettingsService.Save(_services.SettingsService.Settings);
        StatusText = $"Текущие получатели сохранены точным списком этого сервера: {profile.AllowedTelegramUserIds.Count} игроков.";
        Refresh();
    }

    public void Dispose() => _services.TelegramUsers.UsersChanged -= OnUsersChanged;
}
