using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>
/// Реестр процессов серверов. Основной (открытый в панели) профиль использует штатный ServerManager,
/// остальные получают собственный изолированный процесс с закреплённым ServerSettings — это позволяет
/// запускать серверы параллельно и не смешивать их порты, папки и автоперезапуск.
/// </summary>
public sealed class ServerRuntimeRegistry : IDisposable
{
    private readonly SettingsService _settings;
    private readonly AppPaths _paths;
    private readonly AppLog _log;
    private readonly BackupService _backup;
    private readonly LaunchPlanBuilder _launchBuilder;
    private readonly Dictionary<string, ServerManager> _secondary = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public ServerManager PrimaryManager { get; }
    public event Action<string, ServerManager>? RuntimeCreated;

    public ServerRuntimeRegistry(SettingsService settings, AppPaths paths, AppLog log, BackupService backup,
        LaunchPlanBuilder launchBuilder, ServerManager primaryManager)
    {
        _settings = settings;
        _paths = paths;
        _log = log;
        _backup = backup;
        _launchBuilder = launchBuilder;
        PrimaryManager = primaryManager;
    }

    public ServerManager GetManager(string profileId)
    {
        ServerProfile? profile = _settings.Settings.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile == null) return PrimaryManager;
        if (profile.Id == _settings.Settings.ActiveProfileId) return PrimaryManager;

        lock (_sync)
        {
            if (_secondary.TryGetValue(profile.Id, out ServerManager? existing)) return existing;
            var manager = new ServerManager(_settings, _paths, _log, _backup, _launchBuilder,
                () => profile.Settings, profile.Id);
            _secondary[profile.Id] = manager;
            RuntimeCreated?.Invoke(profile.Id, manager);
            return manager;
        }
    }

    public ServerStatus GetStatus(string profileId)
    {
        lock (_sync)
        {
            if (profileId == _settings.Settings.ActiveProfileId) return PrimaryManager.Status;
            return _secondary.TryGetValue(profileId, out ServerManager? manager) ? manager.Status : ServerStatus.Stopped;
        }
    }

    public IReadOnlyDictionary<string, ServerStatus> GetStatuses()
    {
        lock (_sync)
        {
            var result = new Dictionary<string, ServerStatus>(StringComparer.Ordinal);
            foreach (ServerProfile p in _settings.Settings.Profiles)
                result[p.Id] = p.Id == _settings.Settings.ActiveProfileId
                    ? PrimaryManager.Status
                    : (_secondary.TryGetValue(p.Id, out ServerManager? m) ? m.Status : ServerStatus.Stopped);
            return result;
        }
    }

    public async Task StopAllAsync()
    {
        List<ServerManager> managers;
        lock (_sync) managers = _secondary.Values.ToList();
        foreach (ServerManager manager in managers)
        {
            try
            {
                if (manager.Status is ServerStatus.Running or ServerStatus.Starting)
                    await manager.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Write("Ошибка остановки дополнительного сервера: " + ex.Message);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (ServerManager manager in _secondary.Values)
            {
                try { manager.Dispose(); } catch { }
            }
            _secondary.Clear();
        }
    }
}
