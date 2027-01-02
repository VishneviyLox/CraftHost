using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using CraftHost.Infrastructure;
using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>Управляет жизненным циклом процесса сервера: запуск, консоль, игроки, остановка, автоперезапуск, бэкапы.</summary>
public sealed partial class ServerManager : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly AppPaths _paths;
    private readonly AppLog _appLog;
    private readonly BackupService _backupService;
    private readonly LaunchPlanBuilder _launchBuilder;
    private readonly Func<ServerSettings>? _settingsProvider;
    private readonly string _profileId;
    private ServerSettings CurrentServer => _settingsProvider?.Invoke() ?? _settingsService.Settings.Server;

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _sync = new();
    private readonly object _logSync = new();

    private Process? _process;
    private StreamWriter? _stdin;
    private StreamWriter? _fileLog;
    private string _logFilePath = "";
    private TaskCompletionSource<bool>? _readyTcs;
    private TaskCompletionSource<bool>? _processExitObservedTcs;
    private TaskCompletionSource<bool>? _exitHandledTcs;
    private CancellationTokenSource _lifetimeCts = new();
    private ServerStatus _status = ServerStatus.Stopped;
    private bool _stopRequested;
    private bool _disposed;
    private DateTime _startedAt;
    private int? _lastExitCode;
    private int _consecutiveCrashes;
    private readonly Queue<string> _recentLines = new();
    private readonly HashSet<string> _players = new(StringComparer.OrdinalIgnoreCase);

    public event Action<LogEntry>? LogReceived;
    public event Action<ServerStatusChangedEventArgs>? StatusChanged;
    public event Action<string>? PlayerJoined;
    public event Action<string>? PlayerLeft;
    public event Action<ServerExitEventArgs>? ProcessExited;

    public ServerManager(
        SettingsService settingsService,
        AppPaths paths,
        AppLog appLog,
        BackupService backupService,
        LaunchPlanBuilder launchBuilder,
        Func<ServerSettings>? settingsProvider = null,
        string? profileId = null)
    {
        _settingsService = settingsService;
        _paths = paths;
        _appLog = appLog;
        _backupService = backupService;
        _launchBuilder = launchBuilder;
        _settingsProvider = settingsProvider;
        _profileId = string.IsNullOrWhiteSpace(profileId) ? "" : profileId + "-";
    }

    public ServerStatus Status
    {
        get { lock (_sync) return _status; }
    }

    public int? ProcessId
    {
        get
        {
            lock (_sync)
            {
                try { return _process is { HasExited: false } p ? p.Id : null; }
                catch { return null; }
            }
        }
    }

    public DateTime StartedAt
    {
        get { lock (_sync) return _startedAt; }
    }

    public int? LastExitCode
    {
        get { lock (_sync) return _lastExitCode; }
    }

    public string LogFilePath
    {
        get { lock (_sync) return _logFilePath; }
    }

    public string? ValidateConfiguration() => _launchBuilder.Validate(CurrentServer);

    public IReadOnlyList<string> GetPlayerNames()
    {
        lock (_sync) return _players.ToList();
    }

    public int GetPlayerCount()
    {
        lock (_sync) return _players.Count;
    }

    public IReadOnlyList<string> GetRecentLogLines(int count)
    {
        lock (_sync) return _recentLines.TakeLast(Math.Max(0, count)).ToList();
    }

    public async Task StartAsync(bool eulaAccepted = false, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StartCoreAsync(eulaAccepted, skipPreBackup: false, isAutoRestart: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task RestartAsync(bool eulaAccepted = false, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Status is ServerStatus.Running or ServerStatus.Starting)
            {
                await StopCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            await StartCoreAsync(eulaAccepted, skipPreBackup: false, isAutoRestart: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task SendCommandAsync(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        StreamWriter? stdin;
        lock (_sync)
        {
            if (_process == null || _stdin == null)
                throw new InvalidOperationException("Сервер не запущен — команду отправить некуда.");
            stdin = _stdin;
        }

        // Для Minecraft-серверов /say заменяется на цветной tellraw; скриптам и прочим ядрам команда уходит как есть.
        string rewritten = CurrentServer.CoreType == ServerCoreType.Script
            ? command.Trim()
            : ServerCommandHelper.RewriteForServer(
                command.Trim(),
                _settingsService.Settings.Preferences.ServerMessagePrefixColor,
                _settingsService.Settings.Preferences.ServerMessageTextColor);
        try
        {
            await stdin.WriteLineAsync(rewritten).ConfigureAwait(false);
            await stdin.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new InvalidOperationException("Не удалось отправить команду в консоль сервера: " + ex.Message, ex);
        }

        AddLog("> " + rewritten, LogLevel.Command);
    }

    /// <summary>Создаёт резервную копию. Если сервер работает — временно приостанавливает запись мира.</summary>
    public async Task<BackupInfo> CreateBackupAsync(string prefix = "backup")
    {
        ServerSettings settings = CurrentServer;
        if (string.IsNullOrWhiteSpace(settings.ServerDirectory) || !Directory.Exists(settings.ServerDirectory))
            throw new InvalidOperationException("Папка сервера не найдена — создавать резервную копию не из чего.");
        if (Status is ServerStatus.Starting or ServerStatus.Stopping)
            throw new InvalidOperationException("Дождитесь завершения запуска или остановки сервера.");

        bool running = Status == ServerStatus.Running;
        bool minecraft = settings.CoreType != ServerCoreType.Script;
        bool paused = false;

        if (running && minecraft)
        {
            try
            {
                await SendCommandAsync("save-off").ConfigureAwait(false);
                await SendCommandAsync("save-all flush").ConfigureAwait(false);
                paused = true;
                await Task.Delay(1500).ConfigureAwait(false);
            }
            catch
            {
                // Сервер может не поддерживать команды сохранения — всё равно пробуем сделать бэкап.
            }
        }

        try
        {
            string backupDir = BackupService.GetBackupDirectory(settings.ServerDirectory);
            return await _backupService.CreateBackupAsync(settings.ServerDirectory, backupDir, prefix, settings.BackupRetentionCount).ConfigureAwait(false);
        }
        finally
        {
            if (paused)
            {
                try { await SendCommandAsync("save-on").ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task StartCoreAsync(bool eulaAccepted, bool skipPreBackup, bool isAutoRestart, CancellationToken ct)
    {
        ServerStatus current = Status;
        if (current is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping)
            throw new InvalidOperationException("Сервер уже запущен или находится в процессе запуска/остановки.");

        ServerSettings settings = CurrentServer;
        LaunchPlan plan = _launchBuilder.Build(settings, eulaAccepted);

        if (settings.Port is >= 1 and <= 65535 && IsPortInUse(settings.Port))
            throw new InvalidOperationException($"Порт {settings.Port} уже занят другим процессом. Освободите порт или измените его в настройках.");

        if (!isAutoRestart) _consecutiveCrashes = 0;

        // Для серверов с KubeJS автоматически ставим скрипт команды /admin send <сообщение>.
        if (AdminCommandScript.EnsureInstalled(settings.ServerDirectory))
        {
            AddLog("Установлен скрипт CraftHost для команды /admin send (" + AdminCommandScript.RelativePath + ").", LogLevel.System);
        }

        if (!skipPreBackup && settings.BackupBeforeStart && Directory.Exists(settings.ServerDirectory))
        {
            try
            {
                await CreateBackupAsync("before-start").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AddLog("Не удалось создать резервную копию перед запуском: " + ex.Message, LogLevel.Warn);
            }
        }

        string logPath = Path.Combine(_paths.LogsDirectory, $"server-{_profileId}{DateTime.Now:yyyyMMdd-HHmmss}.log");
        Directory.CreateDirectory(_paths.LogsDirectory);
        try
        {
            lock (_logSync)
            {
                _fileLog = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
            }
        }
        catch
        {
            // Если файл журнала открыть не удалось, консоль всё равно должна работать.
        }

        var psi = new ProcessStartInfo(plan.FileName)
        {
            WorkingDirectory = settings.ServerDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8
        };
        foreach (string argument in plan.Arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Процесс не был запущен.");
        }
        catch (Exception ex)
        {
            process.Dispose();
            CloseFileLog();
            AddLog("Не удалось запустить процесс: " + ex.Message, LogLevel.Error);
            throw new InvalidOperationException("Не удалось запустить процесс: " + ex.Message, ex);
        }

        ServerStatus oldStatus;
        lock (_sync)
        {
            _process = process;
            _stdin = process.StandardInput;
            _stopRequested = false;
            _startedAt = DateTime.UtcNow;
            _lastExitCode = null;
            _readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _processExitObservedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _exitHandledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _logFilePath = logPath;
            _players.Clear();
            _recentLines.Clear();
            oldStatus = _status;
            _status = ServerStatus.Starting;
        }

        RaiseStatusChanged(oldStatus, ServerStatus.Starting);
        _appLog.Write($"Запуск сервера: {plan.FileName} {string.Join(" ", plan.Arguments)}");
        AddLog($"Запуск: {Path.GetFileName(plan.FileName)} {string.Join(" ", plan.Arguments)}", LogLevel.System);

        Task stdoutTask = ReadStreamAsync(process.StandardOutput.BaseStream, process, LogLevel.Info);
        Task stderrTask = ReadStreamAsync(process.StandardError.BaseStream, process, LogLevel.Warn);
        // Тяжёлые модпаки Forge/NeoForge (например, TerraFirmaGreg) могут загружаться несколько минут.
        TimeSpan readyTimeout = settings.CoreType is ServerCoreType.Forge or ServerCoreType.NeoForge
            ? TimeSpan.FromMinutes(10)
            : TimeSpan.FromMinutes(3);
        _ = Task.Run(() => MonitorProcessAsync(process, stdoutTask, stderrTask));
        _ = Task.Run(() => WaitForReadyAsync(process, plan.IsMinecraft, readyTimeout));
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        Process? process;
        TaskCompletionSource<bool>? exitTcs;
        TaskCompletionSource<bool>? exitObservedTcs;
        int timeoutSeconds;
        ServerStatus oldStatus;
        lock (_sync)
        {
            process = _process;
            exitTcs = _exitHandledTcs;
            exitObservedTcs = _processExitObservedTcs;
            timeoutSeconds = Math.Clamp(CurrentServer.StopTimeoutSeconds, 5, 300);
            if (process == null || exitTcs == null || exitObservedTcs == null) return;
            _stopRequested = true;
            oldStatus = _status;
            _status = ServerStatus.Stopping;
        }

        RaiseStatusChanged(oldStatus, ServerStatus.Stopping);
        AddLog("Остановка сервера…", LogLevel.System);
        try { await SendCommandAsync("stop").ConfigureAwait(false); } catch { }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            // Ждём единственный монитор процесса, не создавая конкурирующих WaitForExitAsync.
            await exitObservedTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            AddLog($"Сервер не остановился за {timeoutSeconds} с — принудительное завершение процесса.", LogLevel.Warn);
            try { process.Kill(entireProcessTree: true); } catch { }
        }

        try { await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); } catch { }

        // Страховка: если монитор по какой-то причине не успел зафиксировать выход уже завершившегося процесса.
        if (Status == ServerStatus.Stopping)
        {
            try
            {
                if (process.HasExited) FinalizeExit(process, process.ExitCode);
            }
            catch
            {
                // ignore
            }
        }

        if (CurrentServer.BackupOnStop && !_disposed)
        {
            try
            {
                await CreateBackupAsync("stop").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AddLog("Не удалось создать резервную копию после остановки: " + ex.Message, LogLevel.Warn);
            }
        }
    }

    private async Task WaitForReadyAsync(Process process, bool isMinecraft, TimeSpan readyTimeout)
    {
        TaskCompletionSource<bool>? readyTcs;
        TaskCompletionSource<bool>? exitObservedTcs;
        CancellationToken token;
        lock (_sync)
        {
            readyTcs = _readyTcs;
            exitObservedTcs = _processExitObservedTcs;
            token = _lifetimeCts.Token;
        }
        if (readyTcs == null || exitObservedTcs == null) return;

        try
        {
            Task exitTask = exitObservedTcs.Task;
            if (isMinecraft)
            {
                Task timeoutTask = Task.Delay(readyTimeout, token);
                Task finished = await Task.WhenAny(readyTcs.Task, exitTask, timeoutTask).ConfigureAwait(false);
                if (finished == exitTask) return;
                if (finished == timeoutTask && token.IsCancellationRequested) return;
            }
            else
            {
                Task timeoutTask = Task.Delay(TimeSpan.FromSeconds(3), token);
                Task finished = await Task.WhenAny(readyTcs.Task, exitTask, timeoutTask).ConfigureAwait(false);
                if (finished == exitTask || (finished == timeoutTask && token.IsCancellationRequested)) return;
            }

            if (!IsProcessAlive(process)) return;

            ServerStatus oldStatus;
            lock (_sync)
            {
                if (!ReferenceEquals(_process, process) || _stopRequested || _status != ServerStatus.Starting) return;
                oldStatus = _status;
                _status = ServerStatus.Running;
            }

            RaiseStatusChanged(oldStatus, ServerStatus.Running);
            AddLog("Сервер готов к работе.", LogLevel.System);
            _appLog.Write("Сервер готов к работе.");
        }
        catch (OperationCanceledException)
        {
            // Процесс завершился или приложение закрывается.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WaitForReady: {ex.Message}");
        }
    }

    private async Task MonitorProcessAsync(Process process, Task stdoutTask, Task stderrTask)
    {
        TaskCompletionSource<bool>? exitObservedTcs;
        lock (_sync) exitObservedTcs = _processExitObservedTcs;

        int exitCode;
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"MonitorProcess: {ex.Message}");
            exitCode = -1;
        }

        try { exitObservedTcs?.TrySetResult(true); } catch { }
        await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(2500)).ConfigureAwait(false);
        FinalizeExit(process, exitCode);
    }

    private void FinalizeExit(Process process, int exitCode)
    {
        bool wasRequested;
        ServerStatus newStatus;
        TimeSpan uptime;
        string lastLog;
        ServerStatus oldStatus;
        TaskCompletionSource<bool>? exitTcs;

        lock (_sync)
        {
            if (!ReferenceEquals(_process, process)) return;

            wasRequested = _stopRequested;
            oldStatus = _status;
            newStatus = wasRequested ? ServerStatus.Stopped : ServerStatus.Crashed;
            uptime = _startedAt == default ? TimeSpan.Zero : DateTime.UtcNow - _startedAt;
            lastLog = string.Join(Environment.NewLine, _recentLines.TakeLast(25));
            _lastExitCode = exitCode;
            _process = null;
            _stdin = null;
            _status = newStatus;
            _players.Clear();
            exitTcs = _exitHandledTcs;
            _exitHandledTcs = null;
            try { _readyTcs?.TrySetResult(false); } catch { }
        }

        CloseFileLog();

        if (oldStatus != newStatus)
        {
            RaiseStatusChanged(oldStatus, newStatus, wasRequested ? "Остановлен пользователем" : $"Аварийное завершение (код {exitCode})");
        }

        if (wasRequested)
        {
            AddLog($"Сервер остановлен (код выхода {exitCode}).", LogLevel.System);
            _appLog.Write($"Сервер остановлен, код {exitCode}.");
            _consecutiveCrashes = 0;
        }
        else
        {
            AddLog($"Сервер завершился неожиданно (код выхода {exitCode}).", LogLevel.Error);
            _appLog.Write($"Сервер завершился неожиданно, код {exitCode}.");
        }

        try { exitTcs?.TrySetResult(true); } catch { }
        try { process.Dispose(); } catch { }

        ProcessExited?.Invoke(new ServerExitEventArgs
        {
            ExitCode = exitCode,
            WasRequested = wasRequested,
            NewStatus = newStatus,
            LastLog = lastLog,
            Uptime = uptime
        });

        if (!wasRequested && !_disposed && CurrentServer.AutoRestart)
        {
            _consecutiveCrashes++;
            if (_consecutiveCrashes <= 3)
            {
                AddLog($"Автоперезапуск через 5 секунд (попытка {_consecutiveCrashes} из 3)…", LogLevel.System);
                _ = Task.Run(() => AutoRestartAsync(_consecutiveCrashes));
            }
            else
            {
                AddLog("Автоперезапуск остановлен: сервер аварийно завершился 3 раза подряд. Проверьте логи.", LogLevel.Error);
                _consecutiveCrashes = 0;
            }
        }
    }

    private async Task AutoRestartAsync(int attempt)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), _lifetimeCts.Token).ConfigureAwait(false);
            await _lifecycle.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
            try
            {
                if (_disposed || Status != ServerStatus.Crashed) return;
                await StartCoreAsync(eulaAccepted: true, skipPreBackup: true, isAutoRestart: true, _lifetimeCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _lifecycle.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Приложение закрывается.
        }
        catch (Exception ex)
        {
            AddLog($"Автоперезапуск не удался: {ex.Message}", LogLevel.Error);
        }
    }

    private async Task ReadStreamAsync(Stream stream, Process process, LogLevel defaultLevel)
    {
        byte[] buffer = new byte[8192];
        using var pending = new MemoryStream();
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read <= 0) break;

                int start = 0;
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n') continue;
                    pending.Write(buffer, start, i - start);
                    string line = ProcessTextDecoder.Decode(pending.GetBuffer(), 0, (int)pending.Length);
                    pending.SetLength(0);
                    start = i + 1;
                    if (line.Length > 0) ProcessLine(process, line, defaultLevel);
                }

                if (start < read) pending.Write(buffer, start, read - start);
                if (pending.Length > 1_000_000)
                {
                    string line = ProcessTextDecoder.Decode(pending.GetBuffer(), 0, (int)pending.Length);
                    pending.SetLength(0);
                    if (line.Length > 0) ProcessLine(process, line, defaultLevel);
                }
            }

            if (pending.Length > 0)
            {
                string line = ProcessTextDecoder.Decode(pending.GetBuffer(), 0, (int)pending.Length);
                if (line.Length > 0) ProcessLine(process, line, defaultLevel);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Процесс завершился, поток закрылся.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ReadStream: {ex.Message}");
        }
    }

    private void ProcessLine(Process process, string rawLine, LogLevel defaultLevel)
    {
        string line = AnsiRegex().Replace(rawLine, "").TrimEnd();
        if (line.Length == 0) return;

        lock (_sync)
        {
            _recentLines.Enqueue(line);
            while (_recentLines.Count > 60) _recentLines.Dequeue();
        }

        if (DoneRegex().IsMatch(line))
        {
            lock (_sync)
            {
                if (ReferenceEquals(_process, process) && !_stopRequested) _readyTcs?.TrySetResult(true);
            }
        }

        Match join = JoinRegex().Match(line);
        if (join.Success)
        {
            string player = join.Groups[1].Value;
            bool added;
            int count;
            lock (_sync)
            {
                added = _players.Add(player);
                count = _players.Count;
            }
            if (added) SafeInvoke(() => PlayerJoined?.Invoke(player), nameof(PlayerJoined));
        }

        Match leave = LeaveRegex().Match(line);
        if (leave.Success)
        {
            string player = leave.Groups[1].Value;
            bool removed;
            lock (_sync) removed = _players.Remove(player);
            if (removed) SafeInvoke(() => PlayerLeft?.Invoke(player), nameof(PlayerLeft));
        }

        LogLevel level = ClassifyLevel(line, defaultLevel);
        (string? helpCommand, string? helpDescription) = SplitHelpCommand(line);
        AddLog(line, level, helpCommand, helpDescription);
    }

    /// <summary>Распознаёт строки вывода команды help: «...]: /command описание» или «/command описание».</summary>
    private static (string? Command, string? Description) SplitHelpCommand(string line)
    {
        int start = -1;
        int prefix = line.LastIndexOf("]: /", StringComparison.Ordinal);
        if (prefix >= 0)
        {
            start = prefix + 3;
        }
        else
        {
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith('/')) start = line.Length - trimmed.Length;
        }
        if (start < 0 || start >= line.Length || line[start] != '/') return (null, null);

        int end = start;
        while (end < line.Length && !char.IsWhiteSpace(line[end])) end++;
        string command = line[start..end];
        if (command.Length < 2) return (null, null);
        string description = line[end..].Trim();
        return (command, description);
    }

    private static LogLevel ClassifyLevel(string line, LogLevel defaultLevel)
    {
        // Сообщения, отправленные сервером в игровой чат (например, через /say), подсвечиваются отдельным цветом.
        if (line.Contains("[Server]", StringComparison.OrdinalIgnoreCase))
        {
            return LogLevel.ServerMessage;
        }
        if (line.Contains("/ERROR]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("FATAL", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Caused by:", StringComparison.OrdinalIgnoreCase))
        {
            return LogLevel.Error;
        }
        if (line.Contains("/WARN]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("WARNING:", StringComparison.OrdinalIgnoreCase))
        {
            return LogLevel.Warn;
        }
        return defaultLevel;
    }

    private void AddLog(string message, LogLevel level, string? helpCommand = null, string? helpDescription = null)
    {
        var entry = new LogEntry
        {
            Timestamp = DateTime.Now,
            Message = message,
            Level = level,
            HelpCommand = helpCommand,
            HelpDescription = helpDescription
        };
        lock (_logSync)
        {
            try { _fileLog?.WriteLine($"[{entry.Timestamp:HH:mm:ss}] [{level}] {message}"); }
            catch { }
        }
        SafeInvoke(() => LogReceived?.Invoke(entry), nameof(LogReceived));
    }

    private void RaiseStatusChanged(ServerStatus oldStatus, ServerStatus newStatus, string? detail = null)
    {
        if (oldStatus == newStatus) return;
        SafeInvoke(() => StatusChanged?.Invoke(new ServerStatusChangedEventArgs
        {
            OldStatus = oldStatus,
            NewStatus = newStatus,
            Detail = detail
        }), nameof(StatusChanged));
    }

    private void CloseFileLog()
    {
        lock (_logSync)
        {
            try { _fileLog?.Flush(); _fileLog?.Dispose(); } catch { }
            _fileLog = null;
        }
    }

    private static bool IsProcessAlive(Process process)
    {
        try { return !process.HasExited; }
        catch { return false; }
    }

    private static bool IsPortInUse(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);
        }
        catch
        {
            return false;
        }
    }

    private static void SafeInvoke(Action action, string source)
    {
        try { action(); }
        catch (Exception ex) { Debug.WriteLine($"{source}: {ex.Message}"); }
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"Done \([^)]+\)! For help, type ""help""", RegexOptions.IgnoreCase)]
    private static partial Regex DoneRegex();

    [GeneratedRegex(@"(?:^|:\s)([A-Za-z0-9_]{1,16}) joined the game\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex JoinRegex();

    [GeneratedRegex(@"(?:^|:\s)([A-Za-z0-9_]{1,16}) left the game\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LeaveRegex();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetimeCts.Cancel();
        Process? process;
        lock (_sync)
        {
            process = _process;
            _process = null;
            _stdin = null;
        }
        if (process != null)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // ignore
            }
            try { process.Dispose(); } catch { }
        }
        CloseFileLog();
        _lifetimeCts.Dispose();
    }
}
