using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed class ScheduledTaskItem
{
    public Guid Id { get; init; }
    public string Message { get; init; } = "";
    public string SendAtText { get; init; } = "";
    public string RemainingText { get; init; } = "";
    public string TargetsText { get; init; } = "";
    public bool IsSoon { get; init; }
}

public sealed class SchedulerViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly SchedulerService _scheduler;
    private readonly IDialogService _dialogs;
    private readonly DispatcherTimer _clock;

    private string _newMessage = "";
    private string _newDateText = DateTime.Today.ToString("dd.MM.yyyy");
    private string _newTimeText = "";
    private bool _sendToMinecraft = true;
    private bool _sendToTelegram = true;
    private string _validationText = "";
    private string _lastResultText = "";
    private string _clockText = "";
    private int _taskCount;

    public ObservableCollection<ScheduledTaskItem> Tasks { get; } = new();
    public bool HasTasks => Tasks.Count > 0;
    public bool HasNoTasks => Tasks.Count == 0;
    public bool HasValidation => !string.IsNullOrWhiteSpace(ValidationText);
    public bool HasLastResult => !string.IsNullOrWhiteSpace(LastResultText);
    public int TaskCount { get => _taskCount; private set { if (SetProperty(ref _taskCount, value)) OnPropertyChanged(nameof(TasksHeader)); } }
    public string TasksHeader => $"ЗАПЛАНИРОВАННЫЕ ЗАДАЧИ ({TaskCount})";
    public string ClockText { get => _clockText; private set => SetProperty(ref _clockText, value); }

    public string NewMessage { get => _newMessage; set { if (SetProperty(ref _newMessage, value)) { ValidationText = ""; } } }
    public string NewDateText { get => _newDateText; set { if (SetProperty(ref _newDateText, value)) ValidationText = ""; } }
    public string NewTimeText { get => _newTimeText; set { if (SetProperty(ref _newTimeText, value)) ValidationText = ""; } }
    public bool SendToMinecraft { get => _sendToMinecraft; set { if (SetProperty(ref _sendToMinecraft, value)) ValidationText = ""; } }
    public bool SendToTelegram { get => _sendToTelegram; set { if (SetProperty(ref _sendToTelegram, value)) ValidationText = ""; } }
    public string ValidationText { get => _validationText; private set { if (SetProperty(ref _validationText, value)) OnPropertyChanged(nameof(HasValidation)); } }
    public string LastResultText { get => _lastResultText; private set { if (SetProperty(ref _lastResultText, value)) OnPropertyChanged(nameof(HasLastResult)); } }

    public RelayCommand AddCommand { get; }
    public RelayCommand<ScheduledTaskItem> DeleteCommand { get; }
    public RelayCommand<string> PresetCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public SchedulerViewModel(MainViewModel main, SchedulerService scheduler, IDialogService dialogs)
    {
        _main = main;
        _scheduler = scheduler;
        _dialogs = dialogs;

        AddCommand = new RelayCommand(Add);
        DeleteCommand = new RelayCommand<ScheduledTaskItem>(item => { if (item != null) _ = DeleteAsync(item); });
        PresetCommand = new RelayCommand<string>(ApplyPreset);
        RefreshCommand = new RelayCommand(Refresh);

        SetDateTime(DateTime.Now.AddMinutes(10));
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _clock.Tick += (_, _) => { UpdateClock(); Refresh(); };
        _clock.Start();

        _scheduler.TasksChanged += OnTasksChanged;
        _scheduler.TaskSent += OnTaskSent;
        UpdateClock();
        Refresh();
    }

    private void OnTasksChanged()
    {
        Application.Current?.Dispatcher.BeginInvoke(Refresh);
    }

    private void OnTaskSent(ScheduledTaskResult result)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            string targets = (result.MinecraftSent ? "Minecraft" : "") + (result.MinecraftSent && result.TelegramSent ? " и " : "") + (result.TelegramSent ? $"Telegram ({result.TelegramDelivered})" : "");
            string preview = result.Task.Message.Replace('\n', ' ');
            if (preview.Length > 80) preview = preview[..80] + "…";
            if (targets.Length > 0)
                LastResultText = $"✅ Отправлено: «{preview}» → {targets}" + (result.Error != null ? $" ({result.Error})" : "");
            else
                LastResultText = $"⚠️ Не отправлено: «{preview}» — {result.Error ?? "нет доступных получателей"}";
            Refresh();
        });
    }

    private void UpdateClock()
    {
        ClockText = "Сейчас: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm");
    }

    private void SetDateTime(DateTime value)
    {
        NewDateText = value.ToString("dd.MM.yyyy");
        NewTimeText = value.ToString("HH:mm");
    }

    private void ApplyPreset(string? key)
    {
        DateTime now = DateTime.Now;
        DateTime target = key switch
        {
            "5m" => now.AddMinutes(5),
            "30m" => now.AddMinutes(30),
            "1h" => now.AddHours(1),
            "3h" => now.AddHours(3),
            "1d" => now.AddDays(1),
            _ => now.AddMinutes(10)
        };
        SetDateTime(target);
        ValidationText = "";
    }

    private void Add()
    {
        string message = (NewMessage ?? "").Trim();
        if (message.Length == 0)
        {
            ValidationText = "Введите текст сообщения.";
            return;
        }
        if (!SendToMinecraft && !SendToTelegram)
        {
            ValidationText = "Выберите хотя бы один способ отправки: в Minecraft или в Telegram.";
            return;
        }
        if (!DateTime.TryParseExact((NewDateText ?? "").Trim(), ["dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
        {
            ValidationText = "Неверная дата. Укажите в формате ДД.ММ.ГГГГ, например 25.12.2026.";
            return;
        }
        if (!TimeSpan.TryParseExact((NewTimeText ?? "").Trim(), [@"hh\:mm", @"h\:mm"], CultureInfo.InvariantCulture, out TimeSpan time))
        {
            ValidationText = "Неверное время. Укажите в формате ЧЧ:ММ, например 20:00.";
            return;
        }
        DateTime when = date.Date + time;
        DateTimeOffset sendAt = new(when, TimeZoneInfo.Local.GetUtcOffset(when));
        if (sendAt <= DateTimeOffset.Now)
        {
            ValidationText = "Это время уже прошло — выберите время в будущем.";
            return;
        }

        try
        {
            ScheduledTask task = _scheduler.Add(message, sendAt, SendToMinecraft, SendToTelegram);
            NewMessage = "";
            ValidationText = "";
            _main.Notify($"Задача запланирована на {task.SendAt.LocalDateTime:dd.MM.yyyy HH:mm}.", SnackbarKind.Success);
            Refresh();
        }
        catch (Exception ex)
        {
            ValidationText = ex.Message;
        }
    }

    private async Task DeleteAsync(ScheduledTaskItem item)
    {
        bool ok = await _dialogs.ConfirmAsync("Удалить задачу?", $"Удалить запланированное сообщение?\n\n«{(item.Message.Length > 120 ? item.Message[..120] + "…" : item.Message)}»", "Удалить", "Отмена");
        if (!ok) return;
        _scheduler.Remove(item.Id);
        Refresh();
    }

    public void Refresh()
    {
        IReadOnlyList<ScheduledTask> tasks = _scheduler.GetTasks();
        Tasks.Clear();
        foreach (ScheduledTask task in tasks)
        {
            TimeSpan left = task.SendAt - DateTimeOffset.Now;
            string remaining = left <= TimeSpan.Zero
                ? "отправляется…"
                : left.TotalDays >= 1 ? $"через {(int)left.TotalDays} д {left.Hours} ч"
                : left.TotalHours >= 1 ? $"через {(int)left.TotalHours} ч {left.Minutes} мин"
                : $"через {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} мин";
            string targets = (task.SendToMinecraft ? "🌍 Minecraft" : "") + (task.SendToMinecraft && task.SendToTelegram ? " · " : "") + (task.SendToTelegram ? "✈️ Telegram" : "");
            Tasks.Add(new ScheduledTaskItem
            {
                Id = task.Id,
                Message = task.Message,
                SendAtText = task.SendAt.LocalDateTime.ToString("dd.MM.yyyy HH:mm"),
                RemainingText = remaining,
                TargetsText = targets,
                IsSoon = left <= TimeSpan.FromMinutes(15)
            });
        }
        TaskCount = Tasks.Count;
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(HasNoTasks));
    }

    public void OnNavigatedTo()
    {
        UpdateClock();
        Refresh();
    }

    public void Dispose()
    {
        _clock.Stop();
        _scheduler.TasksChanged -= OnTasksChanged;
        _scheduler.TaskSent -= OnTaskSent;
    }
}
