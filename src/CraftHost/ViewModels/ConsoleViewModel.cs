using System.Collections.ObjectModel;
using System.Windows.Threading;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed class ConsoleViewModel : ObservableObject, IDisposable
{
    private const int MaxAllEntries = 3000;
    private const int MaxVisibleEntries = 1500;

    private readonly ServerManager _server;
    private readonly Action<string, SnackbarKind> _notify;
    private readonly Queue<LogEntry> _pending = new();
    private readonly object _queueSync = new();
    private readonly List<LogEntry> _allEntries = new();
    private readonly DispatcherTimer _flushTimer;

    private string _commandText = "";
    private bool _autoScroll = true;
    private bool _isInputEnabled;
    private bool _showInfo = true;
    private bool _showWarnError = true;
    private bool _showCommands = true;
    private bool _showSystem = true;
    private bool _showServerMessages = true;
    private string _emptyText = "Консоль пока пуста";

    public ObservableCollection<LogEntry> Entries { get; } = new();

    public string CommandText
    {
        get => _commandText;
        set
        {
            if (SetProperty(ref _commandText, value)) SendCommand.RaiseCanExecuteChanged();
        }
    }

    public bool AutoScroll
    {
        get => _autoScroll;
        set => SetProperty(ref _autoScroll, value);
    }

    public bool IsInputEnabled
    {
        get => _isInputEnabled;
        private set
        {
            if (SetProperty(ref _isInputEnabled, value)) SendCommand.RaiseCanExecuteChanged();
        }
    }

    public bool ShowInfo { get => _showInfo; set { if (SetProperty(ref _showInfo, value)) RebuildView(); } }
    public bool ShowWarnError { get => _showWarnError; set { if (SetProperty(ref _showWarnError, value)) RebuildView(); } }
    public bool ShowCommands { get => _showCommands; set { if (SetProperty(ref _showCommands, value)) RebuildView(); } }
    public bool ShowSystem { get => _showSystem; set { if (SetProperty(ref _showSystem, value)) RebuildView(); } }
    public bool ShowServerMessages { get => _showServerMessages; set { if (SetProperty(ref _showServerMessages, value)) RebuildView(); } }
    public string EmptyText { get => _emptyText; private set => SetProperty(ref _emptyText, value); }

    public AsyncRelayCommand SendCommand { get; }
    public RelayCommand ClearCommand { get; }
    public AsyncRelayCommand<string> QuickCommand { get; }

    public ConsoleViewModel(ServerManager server, Action<string, SnackbarKind> notify)
    {
        _server = server;
        _notify = notify;
        _server.LogReceived += OnLogReceived;
        _server.StatusChanged += OnStatusChanged;
        IsInputEnabled = _server.Status is ServerStatus.Running or ServerStatus.Starting;

        _flushTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _flushTimer.Tick += (_, _) => FlushPending();
        _flushTimer.Start();

        SendCommand = new AsyncRelayCommand(SendCurrentAsync, () => IsInputEnabled && !string.IsNullOrWhiteSpace(CommandText));
        ClearCommand = new RelayCommand(Clear);
        QuickCommand = new AsyncRelayCommand<string>(SendQuickAsync, _ => IsInputEnabled);
    }

    private void OnLogReceived(LogEntry entry)
    {
        lock (_queueSync)
        {
            _pending.Enqueue(entry);
            if (_pending.Count > 8000)
            {
                while (_pending.Count > 5000) _pending.Dequeue();
            }
        }
    }

    private void OnStatusChanged(ServerStatusChangedEventArgs args)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            IsInputEnabled = args.NewStatus is ServerStatus.Running or ServerStatus.Starting;
            SendCommand.RaiseCanExecuteChanged();
            QuickCommand.RaiseCanExecuteChanged();
        });
    }

    private bool Matches(LogEntry entry) => entry.Level switch
    {
        LogLevel.Info => ShowInfo,
        LogLevel.Warn or LogLevel.Error => ShowWarnError,
        LogLevel.Command => ShowCommands,
        LogLevel.System => ShowSystem,
        LogLevel.ServerMessage => ShowServerMessages,
        _ => true
    };

    private void FlushPending()
    {
        List<LogEntry> batch = new();
        lock (_queueSync)
        {
            while (_pending.Count > 0 && batch.Count < 400) batch.Add(_pending.Dequeue());
        }
        if (batch.Count == 0) return;

        _allEntries.AddRange(batch);
        if (_allEntries.Count > MaxAllEntries) _allEntries.RemoveRange(0, _allEntries.Count - MaxAllEntries);

        foreach (LogEntry entry in batch)
        {
            if (Matches(entry)) Entries.Add(entry);
        }
        while (Entries.Count > MaxVisibleEntries) Entries.RemoveAt(0);
        UpdateEmptyText();
    }

    private void RebuildView()
    {
        Entries.Clear();
        foreach (LogEntry entry in _allEntries.Where(Matches).TakeLast(MaxVisibleEntries)) Entries.Add(entry);
        UpdateEmptyText();
    }

    private void UpdateEmptyText()
    {
        EmptyText = _allEntries.Count == 0
            ? "Консоль пока пуста"
            : Entries.Count == 0 ? "Нет записей по выбранным фильтрам" : "";
    }

    private void Clear()
    {
        lock (_queueSync) _pending.Clear();
        _allEntries.Clear();
        Entries.Clear();
        UpdateEmptyText();
    }

    private async Task SendCurrentAsync()
    {
        string command = CommandText.Trim();
        if (command.Length == 0) return;
        try
        {
            await _server.SendCommandAsync(command);
            CommandText = "";
        }
        catch (Exception ex)
        {
            _notify(ex.Message, SnackbarKind.Error);
        }
    }

    private async Task SendQuickAsync(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        try
        {
            await _server.SendCommandAsync(command);
        }
        catch (Exception ex)
        {
            _notify(ex.Message, SnackbarKind.Error);
        }
    }

    public void OnNavigatedTo()
    {
        // Коллекция обновляется в реальном времени, дополнительных действий не требуется.
    }

    public void Dispose()
    {
        _flushTimer.Stop();
        _server.LogReceived -= OnLogReceived;
        _server.StatusChanged -= OnStatusChanged;
    }
}
