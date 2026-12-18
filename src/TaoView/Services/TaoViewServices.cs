using TaoView.Native;
using TaoView.Services.Api;
using TaoView.Services.Wallpaper;

namespace TaoView.Services;

/// <summary>
/// Concrete production composition root for TaoView v2 services.
/// Uses a shared monotonic RuntimeScheduler and RuntimeActivityState to coalesce
/// background timers and defer optional service creation off the startup critical path.
/// </summary>
public sealed class TaoViewServices : ITaoViewServices, IDisposable
{
    private readonly RuntimeScheduler _runtimeScheduler;
    private readonly RuntimeActivityState _activityState;

    private readonly AppBarHelper _appBar;
    private readonly TaskbarHelper _taskbar;
    private readonly DesktopIconsToggle _desktopIcons;
    private readonly DesktopLayerHelper _desktopLayer;
    private readonly WorkerWHelper _workerW;
    private readonly SystemAnimationHelper _systemAnim;
    private readonly WindowCaptureHelper _capture;
    private readonly WinEventMonitor _winEvents;
    private readonly IconExtractor _iconExtractor;
    private readonly TrayBridge _trayBridge;
    private readonly WindowEnumerator _windowEnumerator;
    private readonly SystemMetricsCollector _metricsCollector;

    private readonly ConfigService _configService;
    private readonly GenieService _genieService;
    private readonly WindowTrackerService _windowTrackerService;
    private readonly DesktopItemsService _desktopItemsService;
    private readonly SystemTrayService _systemTrayService;
    private readonly SystemMonitorService _systemMonitorService;
    private readonly TopBarStatusService _topBarStatusService;
    private readonly InputMethodService _inputMethodService;
    private readonly Lazy<WeatherService> _weatherService;
    private readonly HerdrService _herdrService;
    private readonly CodingTokenUsageService _codingTokenUsageService;
    private readonly NativeAiQuotaService _nativeAiQuotaService;
    private readonly AgentStageService _agentStageService;
    private readonly HotkeyService _hotkeyService;
    private readonly GitHubNotesSyncService _gitHubNotesSyncService;
    private readonly NotesService _notesService;
    private readonly AgentCliService _agentCliService;
    private readonly MagicWidgetService _magicWidgetService;
    private readonly LocalApiService _localApiService;
    private readonly SilentConsoleService _silentConsoleService;
    private readonly UpdateService _updateService;
    private readonly ExtensionManagerService _extensionManagerService;
    private readonly IconPackService _iconPackService;
    private readonly ExtensionBridgeService _extensionBridgeService;
    private readonly ShellCoordinator _shellCoordinator;
    private TrayIconService? _trayIconService;
    private bool _started;
    private readonly Lazy<ParallaxWallpaperService> _parallaxWallpaperService;
    private readonly Lazy<RealEsrganService> _realEsrganService;
    private readonly Lazy<WallpaperCraftService> _wallpaperCraftService;

    public IConfigService Config => _configService;
    public IWindowTrackerService Windows => _windowTrackerService;
    public IDesktopItemsService DesktopItems => _desktopItemsService;
    public ITrayService Tray => _systemTrayService;
    public ISystemMonitorService SystemMonitor => _systemMonitorService;
    public ITopBarStatusService TopBarStatus => _topBarStatusService;
    public IInputMethodService InputMethods => _inputMethodService;
    public IGenieService Genie => _genieService;
    public IWeatherService Weather => _weatherService.Value;
    public IHerdrService Herdr => _herdrService;
    public ICodingTokenUsageService CodingTokens => _codingTokenUsageService;
    public INativeAiQuotaService AiQuota => _nativeAiQuotaService;
    public IAgentStageService AgentStage => _agentStageService;
    public IHotkeyService Hotkeys => _hotkeyService;
    public INotesService Notes => _notesService;
    public IAgentCliService AgentClis => _agentCliService;
    public IMagicWidgetService MagicWidgets => _magicWidgetService;
    public ILocalApiService LocalApi => _localApiService;
    public ISilentConsoleService SilentConsoles => _silentConsoleService;
    public IUpdateService Updates => _updateService;
    public IExtensionManagerService Extensions => _extensionManagerService;
    public IIconPackService IconPacks => _iconPackService;
    public IExtensionBridgeService ExtensionBridge => _extensionBridgeService;
    public IShellCoordinator Shell => _shellCoordinator;
    public IParallaxWallpaperService ParallaxWallpapers => _parallaxWallpaperService.Value;
    public IRealEsrganService RealEsrgan => _realEsrganService.Value;
    public IWallpaperCraftService WallpaperCraft => _wallpaperCraftService.Value;

    public TaoViewServices()
    {
        _runtimeScheduler = new RuntimeScheduler();
        _activityState = new RuntimeActivityState();

        _configService = new ConfigService();
        _activityState.UpdateFromConfig(_configService.Current);
        _configService.ConfigChanged += cfg => _activityState.UpdateFromConfig(cfg);

        _appBar = new AppBarHelper();
        _taskbar = new TaskbarHelper();
        _desktopIcons = new DesktopIconsToggle();
        _desktopLayer = new DesktopLayerHelper();
        _workerW = new WorkerWHelper();
        _systemAnim = new SystemAnimationHelper();
        _capture = new WindowCaptureHelper();
        _winEvents = new WinEventMonitor();
        _iconExtractor = new IconExtractor();
        _windowEnumerator = new WindowEnumerator(_iconExtractor);
        _metricsCollector = new SystemMetricsCollector();

        ShellCoordinator? shellRef = null;
        Func<Models.DisplayInfo> primaryProvider = () => shellRef?.PrimaryDisplay ?? DisplayHelper.GetPrimaryDisplay();

        _trayBridge = new TrayBridge(
            _iconExtractor,
            _taskbar,
            primaryProvider,
            () => _configService.Current.Dock.BottomMargin);

        _genieService = new GenieService(
            _configService,
            _systemAnim,
            _capture,
            _winEvents,
            _windowEnumerator,
            primaryProvider,
            autoStart: false);

        _shellCoordinator = new ShellCoordinator(
            _configService,
            _appBar,
            _taskbar,
            _desktopIcons,
            _desktopLayer,
            _workerW,
            _windowEnumerator,
            _genieService,
            _trayBridge,
            _winEvents,
            _runtimeScheduler,
            _activityState);
        shellRef = _shellCoordinator;

        _systemTrayService = new SystemTrayService(
            _trayBridge,
            primaryProvider,
            _configService,
            _runtimeScheduler,
            _activityState);

        _gitHubNotesSyncService = new GitHubNotesSyncService();
        _extensionManagerService = new ExtensionManagerService(_configService, _gitHubNotesSyncService);
        Func<string, string?, bool> capabilityLauncher = (cap, args) => _extensionManagerService.TryLaunchCapabilityTool(cap, args);
        Func<string, string, IReadOnlyDictionary<string, string>?, bool> capabilityActionInvoker =
            (cap, action, vars) => _extensionManagerService.TryInvokeCapabilityAction(cap, action, vars);

        WindowTrackerService? trackerRef = null;
        DesktopItemsService? desktopRef = null;
        _iconPackService = new IconPackService(
            _configService,
            _extensionManagerService,
            _iconExtractor,
            () =>
            {
                trackerRef?.RefreshNow(force: true);
                desktopRef?.RefreshNow();
            });
        _iconExtractor.SetIconPackResolver(_iconPackService.ResolveIcon);

        _windowTrackerService = new WindowTrackerService(
            _configService,
            _windowEnumerator,
            _iconExtractor,
            _genieService,
            tab => _shellCoordinator.OpenSettings(tab),
            _trayBridge,
            primaryProvider,
            capabilityLauncher,
            capabilityActionInvoker);
        trackerRef = _windowTrackerService;

        _desktopItemsService = new DesktopItemsService(_configService, _iconExtractor, capabilityActionInvoker);
        desktopRef = _desktopItemsService;

        _extensionBridgeService = new ExtensionBridgeService(
            _configService,
            () => _activityState.IsFullscreenForeground,
            extId =>
            {
                var found = _extensionManagerService.Installed.FirstOrDefault(e =>
                    e.IsEnabled && e.Manifest.Id.Equals(extId, StringComparison.OrdinalIgnoreCase));
                return found?.Manifest.Permissions;
            },
            () => _desktopItemsService.RefreshNow());
        _extensionManagerService.SetBridgeHost(_extensionBridgeService);
        _extensionManagerService.SetWindowProxy(_windowTrackerService.TryActivateOrToggleByExecutable);
        _configService.ConfigChanged += _ => _extensionBridgeService.BroadcastContextChanged();
        _iconPackService.ActivePackChanged += () => _extensionBridgeService.BroadcastContextChanged();
        _shellCoordinator.StatusChanged += _ => _extensionBridgeService.BroadcastContextChanged();

        _systemMonitorService = new SystemMonitorService(
            _configService,
            _metricsCollector,
            _windowEnumerator,
            capabilityLauncher,
            () => _activityState.IsFullscreenForeground,
            _runtimeScheduler,
            _activityState);
        _topBarStatusService = new TopBarStatusService(_taskbar, _configService, _runtimeScheduler, _activityState);
        _inputMethodService = new InputMethodService(_winEvents, _runtimeScheduler);
        _weatherService = new Lazy<WeatherService>(() => new WeatherService(), LazyThreadSafetyMode.ExecutionAndPublication);
        _herdrService = new HerdrService(_configService, _runtimeScheduler, _activityState);
        _codingTokenUsageService = new CodingTokenUsageService(_configService, _runtimeScheduler, _activityState);
        _nativeAiQuotaService = new NativeAiQuotaService(_configService, _runtimeScheduler, _activityState);
        _agentStageService = new AgentStageService(_configService, _herdrService, _codingTokenUsageService, _runtimeScheduler, _activityState);
        _hotkeyService = new HotkeyService(_configService, _shellCoordinator, _systemMonitorService);
        _notesService = new NotesService(_configService, _gitHubNotesSyncService);
        _agentCliService = new AgentCliService(_configService);
        _magicWidgetService = new MagicWidgetService(_configService, _shellCoordinator, _desktopItemsService, _agentCliService);

        _parallaxWallpaperService = new Lazy<ParallaxWallpaperService>(
            () => new ParallaxWallpaperService(_configService), LazyThreadSafetyMode.ExecutionAndPublication);
        _realEsrganService = new Lazy<RealEsrganService>(
            () => new RealEsrganService(_configService, _gitHubNotesSyncService), LazyThreadSafetyMode.ExecutionAndPublication);
        _wallpaperCraftService = new Lazy<WallpaperCraftService>(() =>
        {
            var svc = new WallpaperCraftService(_configService, _agentCliService, _parallaxWallpaperService.Value, _realEsrganService.Value);
            svc.JobStateChanged += OnWallpaperCraftJobState;
            return svc;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        _localApiService = new LocalApiService(_configService, _magicWidgetService);
        _silentConsoleService = new SilentConsoleService(_configService);
        _updateService = new UpdateService(_configService);

        _winEvents.ForegroundChanged += _ => _windowTrackerService.RefreshNow();
        _winEvents.WindowMinimizeStarting += _ => _windowTrackerService.RefreshNow();
        _winEvents.WindowMinimizeEnded += _ => _windowTrackerService.RefreshNow();
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        try
        {
            // Stage 0: Establish tray escape hatch before touching native desktop state
            _trayIconService = new TrayIconService(_configService, _shellCoordinator, _updateService);

            // Stage 1: First interactive shell
            _shellCoordinator.Initialize(this);
            _winEvents.Start();
            _genieService.Start();
        }
        catch
        {
            RestoreAllNativeStateSafe();
            Dispose();
            throw;
        }
    }

    public void RestoreAllNativeStateSafe()
    {
        _hotkeyService.UnregisterAllSafe();
        _silentConsoleService.RestoreAllSilencedWindows();
        _shellCoordinator.RestoreAllNativeStateSafe();
    }

    private void OnWallpaperCraftJobState(object? sender, WallpaperCraftJobState state)
    {
        switch (state.Status)
        {
            case WallpaperCraftJobStatus.Running:
                int pct = (int)Math.Round(state.Fraction * 100);
                _trayIconService?.SetToolTip($"TaoView — 壁纸生成中 {pct}%");
                break;
            case WallpaperCraftJobStatus.Completed:
                _trayIconService?.SetToolTip(null);
                _trayIconService?.ShowBalloon(
                    "TaoView 视差壁纸",
                    state.Applied
                        ? "新壁纸已生成并应用，移动鼠标感受景深变化"
                        : "新壁纸已生成并入库，但自动应用未成功，请在壁纸中心手动应用");
                break;
            case WallpaperCraftJobStatus.Failed:
                _trayIconService?.SetToolTip(null);
                _trayIconService?.ShowBalloon("TaoView 视差壁纸", $"壁纸生成未完成：{state.Message}");
                break;
            case WallpaperCraftJobStatus.Cancelled:
                _trayIconService?.SetToolTip(null);
                break;
        }
    }

    public void Dispose()
    {
        _hotkeyService.Dispose();
        _silentConsoleService.Dispose();
        _updateService.Dispose();
        _extensionBridgeService.Dispose();
        _iconPackService.Dispose();
        _extensionManagerService.Dispose();
        _localApiService.Dispose();
        _magicWidgetService.Dispose();
        _agentCliService.Dispose();
        _notesService.Dispose();
        _trayIconService?.Dispose();
        _trayIconService = null;
        if (_wallpaperCraftService.IsValueCreated)
        {
            _wallpaperCraftService.Value.JobStateChanged -= OnWallpaperCraftJobState;
        }
        _agentStageService.Dispose();
        _herdrService.Dispose();
        _codingTokenUsageService.Dispose();
        _nativeAiQuotaService.Dispose();
        _systemTrayService.Dispose();
        _windowTrackerService.Dispose();
        _desktopItemsService.Dispose();
        _topBarStatusService.Dispose();
        _inputMethodService.Dispose();
        _systemMonitorService.Dispose();
        _shellCoordinator.Dispose();
        _genieService.Dispose();
        _winEvents.Dispose();
        _capture.Dispose();
        _workerW.Dispose();
        _desktopLayer.Dispose();
        _appBar.Dispose();
        _runtimeScheduler.Dispose();
    }
}
