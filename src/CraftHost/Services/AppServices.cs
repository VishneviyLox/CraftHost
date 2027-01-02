namespace CraftHost.Services;

/// <summary>Контейнер сервисов приложения, собираемый при старте.</summary>
public sealed class AppServices
{
    public required AppPaths Paths { get; init; }
    public required AppLog AppLog { get; init; }
    public required SettingsService SettingsService { get; init; }
    public required ServerPropertiesService PropertiesService { get; init; }
    public required JavaLocator JavaLocator { get; init; }
    public required CoreDownloadService CoreDownloadService { get; init; }
    public required NetworkAddressResolver Addresses { get; init; }
    public required MinecraftPingService PingService { get; init; }
    public required BackupService BackupService { get; init; }
    public required LaunchPlanBuilder LaunchPlanBuilder { get; init; }
    public required ServerManager ServerManager { get; init; }
    public required PlayerService Players { get; init; }
    public required BanService Bans { get; init; }
    public required ItemIconService ItemIcons { get; init; }
    public required ItemCatalogService ItemCatalog { get; init; }
    public required BlueMapService BlueMap { get; init; }
    public required SchedulerService Scheduler { get; init; }
    public required TelegramUserStore TelegramUsers { get; init; }
    public required CustomCommandService CustomCommands { get; init; }
    public required AutoShutdownService AutoShutdown { get; init; }
    public required PlayerVisualService PlayerVisuals { get; init; }
    public required SystemMonitorService Monitor { get; init; }
    public required TelegramBotService TelegramBot { get; init; }
    public required AutoStartService AutoStart { get; init; }
    public required FirewallService Firewall { get; init; }
    public required IDialogService Dialogs { get; init; }
    public required ServerRuntimeRegistry Runtimes { get; init; }
    public required ModsService Mods { get; init; }
    public required ModpackService Modpacks { get; init; }
    public required ServerProvisioningService Provisioning { get; init; }
    public required AppUpdateService AppUpdate { get; init; }
    private VanillaMapService? _vanillaMaps;
    public VanillaMapService VanillaMaps => _vanillaMaps ??= new VanillaMapService();
}
