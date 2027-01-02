using System.Windows;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed class MapViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly ServerManager _server;
    private readonly BlueMapService _blueMap;
    private readonly SettingsService _settings;
    private readonly IDialogService _dialogs;

    private bool _isInstalled;
    private string _statusTitle = "BlueMap не установлен";
    private string _statusDetails = "";
    private string _localUrl = "http://127.0.0.1:8100/";
    private string _remoteUrl = "";
    private bool _hasRemoteUrl;
    private string _configSummary = "";
    private string _presetSummary = "";
    private string _mapMessage = "";
    private bool _isBusy;
    private bool _isMapOpen;
    private string _mapUrl = "";
    private bool _isServerRunning;
    private bool _isSettingsOpen;
    private string _resumeUrl = "";
    private string _topStatusText = "";
    private bool _viewerActive;
    private bool _renderPaused;

    public string TopStatusText { get => _topStatusText; private set => SetProperty(ref _topStatusText, value); }

    public bool PauseRenderWhenClosed
    {
        get => _settings.Settings.Preferences.PauseBlueMapWhenClosed;
        set
        {
            if (_settings.Settings.Preferences.PauseBlueMapWhenClosed == value) return;
            _settings.Settings.Preferences.PauseBlueMapWhenClosed = value;
            _settings.Save(_settings.Settings);
            OnPropertyChanged();
            if (value)
            {
                if (!_viewerActive && IsInstalled && _server.Status == ServerStatus.Running) _ = PauseServerRenderAsync();
            }
            else if (_renderPaused)
            {
                _ = ResumeServerRenderAsync();
            }
        }
    }

    /// <summary>Последний адрес карты вместе с позицией/зумом — чтобы восстановить вид после сворачивания окна.</summary>
    public string ResumeUrl { get => _resumeUrl; set => _resumeUrl = value ?? ""; }
    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        private set
        {
            if (SetProperty(ref _isSettingsOpen, value))
            {
                OnPropertyChanged(nameof(SettingsButtonText));
                OnPropertyChanged(nameof(SettingsPanelVisibility));
            }
        }
    }
    public string SettingsButtonText => IsSettingsOpen ? "Скрыть настройки" : "Настройки";
    public Visibility SettingsPanelVisibility => IsSettingsOpen ? Visibility.Visible : Visibility.Collapsed;

    public bool IsInstalled { get => _isInstalled; private set { if (SetProperty(ref _isInstalled, value)) { OnPropertyChanged(nameof(NotInstalled)); RefreshCommands(); } } }
    public bool NotInstalled => !IsInstalled;
    public string StatusTitle { get => _statusTitle; private set => SetProperty(ref _statusTitle, value); }
    public string StatusDetails { get => _statusDetails; private set => SetProperty(ref _statusDetails, value); }
    public string LocalUrl { get => _localUrl; private set => SetProperty(ref _localUrl, value); }
    public string RemoteUrl { get => _remoteUrl; private set => SetProperty(ref _remoteUrl, value); }
    public bool HasRemoteUrl { get => _hasRemoteUrl; private set => SetProperty(ref _hasRemoteUrl, value); }
    public string ConfigSummary { get => _configSummary; private set => SetProperty(ref _configSummary, value); }
    public string PresetSummary { get => _presetSummary; private set => SetProperty(ref _presetSummary, value); }
    public string MapMessage { get => _mapMessage; private set { if (SetProperty(ref _mapMessage, value)) OnPropertyChanged(nameof(HasMapMessage)); } }
    public bool HasMapMessage => !string.IsNullOrWhiteSpace(MapMessage);
    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) RefreshCommands(); } }
    public bool IsServerRunning { get => _isServerRunning; private set { if (SetProperty(ref _isServerRunning, value)) RefreshCommands(); } }

    public bool IsMapOpen
    {
        get => _isMapOpen;
        private set
        {
            if (SetProperty(ref _isMapOpen, value)) OnPropertyChanged(nameof(IsMapClosed));
        }
    }

    public bool IsMapClosed => !IsMapOpen;
    public string MapUrl { get => _mapUrl; private set => SetProperty(ref _mapUrl, value); }

    public RelayCommand RefreshCommand { get; }
    public AsyncRelayCommand InstallCommand { get; }
    public AsyncRelayCommand OpenEmbeddedCommand { get; }
    public RelayCommand OpenBrowserCommand { get; }
    public RelayCommand OpenRemoteBrowserCommand { get; }
    public RelayCommand CopyUrlCommand { get; }
    public RelayCommand ApplyEconomyCommand { get; }
    public RelayCommand ApplyBalancedCommand { get; }
    public RelayCommand ApplyMaxCommand { get; }
    public RelayCommand OpenConfigFolderCommand { get; }
    public RelayCommand CloseMapCommand { get; }
    public RelayCommand ToggleSettingsCommand { get; }
    public RelayCommand OpenOfflineMapCommand { get; }

    public MapViewModel(MainViewModel main, ServerManager server, BlueMapService blueMap, SettingsService settings, IDialogService dialogs)
    {
        _main = main;
        _server = server;
        _blueMap = blueMap;
        _settings = settings;
        _dialogs = dialogs;

        RefreshCommand = new RelayCommand(Refresh);
        InstallCommand = new AsyncRelayCommand(InstallAsync, () => !IsBusy);
        OpenEmbeddedCommand = new AsyncRelayCommand(OpenEmbeddedAsync, () => IsInstalled && !IsBusy);
        OpenBrowserCommand = new RelayCommand(OpenBrowser, () => IsInstalled);
        OpenRemoteBrowserCommand = new RelayCommand(OpenRemoteBrowser, () => IsInstalled && HasRemoteUrl);
        CopyUrlCommand = new RelayCommand(CopyUrl);
        ApplyEconomyCommand = new RelayCommand(() => ApplyPreset(BlueMapPreset.Economy), () => IsInstalled && !IsBusy);
        ApplyBalancedCommand = new RelayCommand(() => ApplyPreset(BlueMapPreset.Balanced), () => IsInstalled && !IsBusy);
        ApplyMaxCommand = new RelayCommand(() => ApplyPreset(BlueMapPreset.Maximum), () => IsInstalled && !IsBusy);
        OpenConfigFolderCommand = new RelayCommand(OpenConfigFolder);
        CloseMapCommand = new RelayCommand(CloseMap);
        ToggleSettingsCommand = new RelayCommand(() => IsSettingsOpen = !IsSettingsOpen);
        OpenOfflineMapCommand = new RelayCommand(_main.OpenOfflineMap);

        _server.StatusChanged += OnServerStatusChanged;
        _server.LogReceived += OnServerLogReceived;
        Refresh();
    }

    /// <summary>Вызывается из MapView: встроенная карта сейчас реально отображается (окно активно) или поставлена на паузу.</summary>
    public void NotifyViewerState(bool active)
    {
        if (_viewerActive == active) return;
        _viewerActive = active;
        if (!PauseRenderWhenClosed || !IsInstalled) return;
        if (_server.Status != ServerStatus.Running) return;
        if (active) _ = ResumeServerRenderAsync();
        else _ = PauseServerRenderAsync();
    }

    private async Task PauseServerRenderAsync()
    {
        if (_renderPaused || !PauseRenderWhenClosed || _viewerActive || !IsInstalled) return;
        if (_server.Status != ServerStatus.Running) return;
        try
        {
            _renderPaused = true;
            await _server.SendCommandAsync("bluemap stop");
        }
        catch
        {
            _renderPaused = false;
        }
    }

    private async Task ResumeServerRenderAsync()
    {
        if (!_renderPaused || !IsInstalled || _server.Status != ServerStatus.Running) return;
        try
        {
            _renderPaused = false;
            await _server.SendCommandAsync("bluemap start");
        }
        catch
        {
            // ignore
        }
    }

    private void OnServerLogReceived(LogEntry entry)
    {
        string message = entry.Message ?? "";
        if (!message.Contains("BlueMap", StringComparison.OrdinalIgnoreCase)) return;
        // BlueMap загрузился уже после старта сервера — если карта не открыта, сразу ставим рендер на паузу.
        if (message.Contains("Loaded!", StringComparison.OrdinalIgnoreCase) || message.Contains("WebServer started", StringComparison.OrdinalIgnoreCase))
        {
            _renderPaused = false;
            if (PauseRenderWhenClosed && !_viewerActive) _ = PauseServerRenderAsync();
        }
    }

    private void OnServerStatusChanged(ServerStatusChangedEventArgs args)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Refresh();
            if (args.NewStatus != ServerStatus.Running) _renderPaused = false;
            if (args.NewStatus is not (ServerStatus.Running or ServerStatus.Starting) && IsMapOpen)
            {
                IsMapOpen = false;
                ResumeUrl = "";
                MapMessage = "Сервер остановлен — веб-карта BlueMap недоступна, пока сервер не запущен.";
            }
        });
    }

    public void Refresh()
    {
        BlueMapStatus status = _blueMap.Detect();
        IsInstalled = status.Installed;
        IsServerRunning = _server.Status is ServerStatus.Running or ServerStatus.Starting;
        LocalUrl = status.LocalUrl;
        if (!string.IsNullOrEmpty(ResumeUrl) && !ResumeUrl.StartsWith(LocalUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) ResumeUrl = "";
        RemoteUrl = status.RemoteUrl ?? "";
        HasRemoteUrl = !string.IsNullOrWhiteSpace(status.RemoteUrl);

        if (!status.Installed)
        {
            StatusTitle = "BlueMap не установлен";
            TopStatusText = "Мод не установлен — установите его одной кнопкой, игрокам ничего ставить не нужно";
            StatusDetails = "Нажмите «Установить BlueMap» — CraftHost скачает с Modrinth версию мода, совместимую с вашим ядром, версией Minecraft и Java. Игрокам ничего устанавливать не нужно: карта открывается в этой вкладке или в браузере.";
            ConfigSummary = "";
            PresetSummary = "";
            return;
        }

        StatusTitle = $"BlueMap {status.Version ?? ""} установлен".Trim();
        TopStatusText = $"{StatusTitle} · {status.LocalUrl} · {(IsServerRunning ? "сервер работает" : "сервер остановлен")}";
        var details = new List<string>();
        details.Add($"Веб-карта: {status.LocalUrl} (порт {status.Port})");
        if (status.ConfigExists)
        {
            details.Add(status.AcceptDownload
                ? "Ресурсы Minecraft разрешены (accept-download: true)"
                : "⚠️ Нужно разрешить BlueMap скачать ресурсы Minecraft — примените любой профиль ресурсов ниже");
            details.Add($"Карт: {status.MapCount} · потоков рендера: {(status.RenderThreads is int t ? t.ToString() : "по умолчанию")}");
        }
        else
        {
            details.Add("Конфигурация появится после первого запуска сервера с BlueMap — тогда же станут доступны профили экономии ресурсов.");
        }
        if (_server.Status != ServerStatus.Running)
            details.Add("Сейчас сервер не запущен: карта откроется после запуска сервера.");
        StatusDetails = string.Join("\n", details);
        ConfigSummary = status.ConfigExists ? $"Конфигурация: {status.ConfigDirectory}" : "";
        PresetSummary = status.ConfigExists
            ? "Профиль меняет config/bluemap/core.conf и maps/*.conf: число потоков рендера, края чанков и HD-слои. Изменения применяются после перезапуска сервера."
            : "Профили ресурсов станут доступны после первого запуска сервера с BlueMap.";

        // Если приложение запущено при уже работающем сервере и карта не открыта — сразу освобождаем CPU от рендера.
        if (PauseRenderWhenClosed && !_viewerActive && !_renderPaused && _server.Status == ServerStatus.Running)
            _ = PauseServerRenderAsync();
    }

    private async Task InstallAsync()
    {
        bool ok = await _dialogs.ConfirmAsync(
            "Установить BlueMap?",
            "CraftHost скачает с Modrinth подходящую версию BlueMap в папку mods вашего сервера.\n\n" +
            "BlueMap — серверный мод: игрокам ничего ставить не нужно, карта открывается в браузере или прямо в этой вкладке. " +
            "Учтите, что рендер карты использует дополнительную память и процессор сервера — после установки выберите экономный профиль ресурсов.",
            "Установить",
            "Отмена");
        if (!ok) return;

        IsBusy = true;
        MapMessage = "Скачиваю BlueMap с Modrinth…";
        try
        {
            BlueMapOperationResult result = await _blueMap.InstallAsync();
            MapMessage = result.Message;
            _main.Notify(result.Message, result.Success ? SnackbarKind.Success : SnackbarKind.Error);
        }
        catch (Exception ex)
        {
            MapMessage = "Ошибка установки BlueMap: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private async Task OpenEmbeddedAsync()
    {
        if (!IsInstalled) return;
        MapMessage = "Проверяю доступность веб-карты BlueMap…";
        bool reachable = await ProbeAsync(LocalUrl);
        if (!reachable)
        {
            MapMessage = "BlueMap не отвечает по адресу " + LocalUrl + ". Запустите сервер и дождитесь в логе строк «BlueMap: WebServer started» (первый запуск после accept-download может занять 1–3 минуты), затем нажмите «Открыть карту здесь» ещё раз.";
            return;
        }
        MapMessage = "";
        MapUrl = LocalUrl;
        IsMapOpen = true;
    }

    private static async Task<bool> ProbeAsync(string url)
    {
        try
        {
            using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            using HttpResponseMessage response = await client.GetAsync(url);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void OpenBrowser()
    {
        if (!IsInstalled) return;
        BlueMapService.OpenInBrowser(LocalUrl);
        if (_server.Status != ServerStatus.Running)
            MapMessage = "Сервер не запущен — страница карты откроется, но BlueMap ответит только после запуска сервера.";
    }

    private void OpenRemoteBrowser()
    {
        if (!HasRemoteUrl) return;
        BlueMapService.OpenInBrowser(RemoteUrl);
        MapMessage = "Адрес для друзей: " + RemoteUrl + " (нужно разрешить порт карты в брандмауэре Windows).";
    }

    private void CopyUrl()
    {
        try
        {
            Clipboard.SetText(RemoteUrl is { Length: > 0 } && HasRemoteUrl ? RemoteUrl : LocalUrl);
            _main.Notify("Адрес карты скопирован в буфер обмена.", SnackbarKind.Success);
        }
        catch
        {
            // ignore
        }
    }

    private void ApplyPreset(BlueMapPreset preset)
    {
        BlueMapOperationResult result = _blueMap.ApplyPreset(preset);
        MapMessage = result.Message;
        _main.Notify(result.Message, result.Success ? SnackbarKind.Success : SnackbarKind.Warning);
        Refresh();
    }

    private void OpenConfigFolder()
    {
        string dir = _blueMap.Detect().ConfigDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !System.IO.Directory.Exists(dir))
        {
            MapMessage = "Папка config/bluemap ещё не создана — запустите сервер с BlueMap один раз.";
            return;
        }
        BlueMapService.OpenFolder(dir);
    }

    private void CloseMap()
    {
        IsMapOpen = false;
        ResumeUrl = "";
    }

    private void RefreshCommands()
    {
        InstallCommand.RaiseCanExecuteChanged();
        OpenEmbeddedCommand.RaiseCanExecuteChanged();
        OpenBrowserCommand.RaiseCanExecuteChanged();
        OpenRemoteBrowserCommand.RaiseCanExecuteChanged();
        ApplyEconomyCommand.RaiseCanExecuteChanged();
        ApplyBalancedCommand.RaiseCanExecuteChanged();
        ApplyMaxCommand.RaiseCanExecuteChanged();
    }

    public void OnNavigatedTo() => Refresh();

    public void Dispose()
    {
        _server.StatusChanged -= OnServerStatusChanged;
        _server.LogReceived -= OnServerLogReceived;
    }
}
