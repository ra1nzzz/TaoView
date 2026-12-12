using TaoView.Native;
using TaoView.Services.Api;
using TaoView.Services.Wallpaper;

namespace TaoView.Services;

/// <summary>
/// Concrete production composition root for TaoView v2 services.
/// </summary>
public sealed class TaoViewServices : ITaoViewServices, IDisposable
{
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
    private readonly WeatherService _weatherService;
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
    private readonly TrayIconService _trayIconService;
    private readonly ParallaxWallpaperService _parallaxWallpaperService;
    private readonly RealEsrganService _realEsrganService;
    private readonly WallpaperCraftService _wallpaperCraftService;

    public IConfigService Config => _configService;
    public IWindowTrackerService Windows => _windowTrackerService;
    public IDesktopItemsService DesktopItems => _desktopItemsService;
    public ITrayService Tray => _systemTrayService;
    public ISystemMonitorService SystemMonitor => _systemMonitorService;
    public ITopBarStatusService TopBarStatus => _topBarStatusService;
    public IInputMethodService InputMethods => _inputMethodService;
    public IGenieService Genie => _genieService;
    public IWeatherService Weather => _weatherService;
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
    public IParallaxWallpaperService ParallaxWallpapers => _parallaxWallpaperService;
    public IRealEsrganService RealEsrgan => _realEsrganService;
    public IWallpaperCraftService WallpaperCraft => _wallpaperCraftService;

    public TaoViewServices()
    {
        _configService = new ConfigService();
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
            primaryProvider);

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
            _winEvents);
        shellRef = _shellCoordinator;

        _systemTrayService = new SystemTrayService(_trayBridge, primaryProvider);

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
            () => _shellCoordinator.GetStatus().IsFullscreenDetected,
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
            () => _shellCoordinator.GetStatus().IsFullscreenDetected);
        _topBarStatusService = new TopBarStatusService(_taskbar);
        _inputMethodService = new InputMethodService(_winEvents);
        _weatherService = new WeatherService();
        _herdrService = new HerdrService(_configService);
        _codingTokenUsageService = new CodingTokenUsageService(_configService);
        _nativeAiQuotaService = new NativeAiQuotaService(_configService);
        _agentStageService = new AgentStageService(_configService, _herdrService, _codingTokenUsageService);
        _hotkeyService = new HotkeyService(_configService, _shellCoordinator, _systemMonitorService);
        _notesService = new NotesService(_configService, _gitHubNotesSyncService);
        _agentCliService = new AgentCliService(_configService);
        _magicWidgetService = new MagicWidgetService(_configService, _shellCoordinator, _desktopItemsService, _agentCliService);
        _parallaxWallpaperService = new ParallaxWallpaperService(_configService);
        _realEsrganService = new RealEsrganService(_configService, _gitHubNotesSyncService);
        _wallpaperCraftService = new WallpaperCraftService(_configService, _agentCliService, _parallaxWallpaperService, _realEsrganService);
        _localApiService = new LocalApiService(_configService, _magicWidgetService);
        _silentConsoleService = new SilentConsoleService(_configService);
        _updateService = new UpdateService(_configService);

        _winEvents.ForegroundChanged += _ => _windowTrackerService.RefreshNow();
        _winEvents.WindowMinimizeStarting += _ => _windowTrackerService.RefreshNow();
        _winEvents.WindowMinimizeEnded += _ => _windowTrackerService.RefreshNow();

        // Keep WinEventMonitor running for app lifetime (taskbar SW_HIDE guard + floating Start Menu + Genie)
        _winEvents.Start();

        _shellCoordinator.Initialize(this);
        _trayIconService = new TrayIconService(_configService, _shellCoordinator, _updateService);
        _wallpaperCraftService.JobStateChanged += OnWallpaperCraftJobState;

        // One-shot post-startup working-set trim after WPF shaders & DirectWrite tables settle
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000).ConfigureAwait(false);
            MemoryCleaner.TrimCurrentProcessWorkingSetSafe();
        });
    }

    public void RestoreAllNativeStateSafe()
    {
        _hotkeyService.UnregisterAllSafe();
        _silentConsoleService.RestoreAllSilencedWindows();
        _shellCoordinator.RestoreAllNativeStateSafe();
    }


    private void OnWallpaperCraftJobState(object? sender, TaoView.Services.Wallpaper.WallpaperCraftJobState state)
    {
        switch (state.Status)
        {
            case TaoView.Services.Wallpaper.WallpaperCraftJobStatus.Running:
                int pct = (int)Math.Round(state.Fraction * 100);
                _trayIconService.SetToolTip($"TaoView — 壁纸生成中 {pct}%");
                break;
            case TaoView.Services.Wallpaper.WallpaperCraftJobStatus.Completed:
                _trayIconService.SetToolTip(null);
                _trayIconService.ShowBalloon("TaoView 视差壁纸", "新壁纸已生成并应用，移动鼠标感受景深变化");
                break;
            case TaoView.Services.Wallpaper.WallpaperCraftJobStatus.Failed:
                _trayIconService.SetToolTip(null);
                _trayIconService.ShowBalloon("TaoView 视差壁纸", $"壁纸生成未完成：{state.Message}");
                break;
            case TaoView.Services.Wallpaper.WallpaperCraftJobStatus.Cancelled:
                _trayIconService.SetToolTip(null);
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
        _trayIconService.Dispose();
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
    }
}
