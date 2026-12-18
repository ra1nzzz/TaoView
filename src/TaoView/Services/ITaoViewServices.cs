using System.Windows;
using System.Windows.Media;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Central service facade injected into all WPF Views.
/// Views communicate with core/native functionality exclusively through these contracts.
/// </summary>
public interface ITaoViewServices
{
    IConfigService Config { get; }
    IWindowTrackerService Windows { get; }
    IDesktopItemsService DesktopItems { get; }
    ITrayService Tray { get; }
    ISystemMonitorService SystemMonitor { get; }
    ITopBarStatusService TopBarStatus { get; }
    IInputMethodService InputMethods { get; }
    IGenieService Genie { get; }
    IWeatherService Weather { get; }
    IHerdrService Herdr { get; }
    ICodingTokenUsageService CodingTokens { get; }
    INativeAiQuotaService AiQuota { get; }
    IAgentStageService AgentStage { get; }
    IHotkeyService Hotkeys { get; }
    INotesService Notes { get; }
    IAgentCliService AgentClis { get; }
    IMagicWidgetService MagicWidgets { get; }
    ILocalApiService LocalApi { get; }
    ISilentConsoleService SilentConsoles { get; }
    IUpdateService Updates { get; }
    IExtensionManagerService Extensions { get; }
    IIconPackService IconPacks { get; }
    IExtensionBridgeService ExtensionBridge { get; }
    IShellCoordinator Shell { get; }
    Wallpaper.IParallaxWallpaperService ParallaxWallpapers { get; }
    Wallpaper.IRealEsrganService RealEsrgan { get; }
    Wallpaper.IWallpaperCraftService WallpaperCraft { get; }
}

public interface IUpdateService
{
    UpdateStatusSnapshot Latest { get; }
    event Action<UpdateStatusSnapshot>? StatusChanged;
    Task<UpdateStatusSnapshot> CheckForUpdatesAsync(bool manual = false, CancellationToken ct = default);
    Task<UpdateStatusSnapshot> DownloadLatestInstallerAsync(CancellationToken ct = default);
    bool LaunchDownloadedInstaller();
    void OpenReleasesPage();
    void SkipVersion(string version);
}

public sealed record SilencedConsoleInfo(
    nint Hwnd,
    int Pid,
    string ProcessName,
    string ParentProcessName,
    string Title,
    string CommandLine,
    DateTimeOffset SilencedAtUtc);

public sealed record ScheduledTaskSilenceItem(
    string TaskPath,
    string TaskName,
    string State,
    string Execute,
    string Arguments,
    string? WorkingDirectory,
    bool IsSilencedByTaoView,
    string? OriginalExecute,
    string? OriginalArguments);

public interface ISilentConsoleService
{
    bool IsEnabled { get; }
    IReadOnlyList<SilencedConsoleInfo> SilencedWindows { get; }
    event Action<IReadOnlyList<SilencedConsoleInfo>>? SilencedWindowsChanged;

    void SweepNow();
    bool RestoreSilencedWindow(nint hwnd);
    bool WhitelistAndRestoreWindow(nint hwnd);
    void RestoreAllSilencedWindows();

    Task<IReadOnlyList<ScheduledTaskSilenceItem>> ScanFlashingScheduledTasksAsync(CancellationToken ct = default);
    Task<(bool Ok, string Message)> SilenceScheduledTaskAsync(string taskPath, string taskName, CancellationToken ct = default);
    Task<(bool Ok, string Message)> RestoreScheduledTaskAsync(string taskPath, string taskName, CancellationToken ct = default);
    Task<(int Count, string Message)> SilenceAllFlashingTasksAsync(CancellationToken ct = default);
    Task<(int Count, string Message)> RestoreAllScheduledTasksAsync(CancellationToken ct = default);
}

public sealed record LocalApiStatus(
    bool Enabled,
    bool IsRunning,
    int Port,
    string BaseUrl,
    string EndpointFilePath,
    string TokenFilePath,
    string? LastError = null);

public interface ILocalApiService
{
    LocalApiStatus Status { get; }
    event Action<LocalApiStatus>? StatusChanged;
    string GetTokenForCopy();
    string RotateToken();
    void ApplyConfigNow();
}

public interface IConfigService
{
    TaoViewConfig Current { get; }
    string DataDirectory { get; }
    string BackupFilePath { get; }
    event Action<TaoViewConfig>? ConfigChanged;
    void Update(Action<TaoViewConfig> mutate);
    void ResetToDefaults();
    string LoadQuickNotes();
    void SaveQuickNotes(string content);
}

public interface IWindowTrackerService
{
    IReadOnlyList<WindowItem> RunningWindows { get; }
    event Action<IReadOnlyList<WindowItem>>? WindowsChanged;
    void RefreshNow();
    void RefreshNow(bool force);
    void ActivateOrToggleWindow(nint hwnd, Rect? dockIconScreenRectDip = null);
    void ActivateOrToggleWindowGroup(IReadOnlyList<nint> hwnds, Rect? dockIconScreenRectDip = null);
    void ActivateOrLaunchPinnedApp(PinnedAppItem pinned, Rect? dockIconScreenRectDip = null);
    bool HasRunningBackgroundProcess(PinnedAppItem pinned);
    bool IsWindowAliveAndVisible(nint hwnd);
    void MinimizeWindow(nint hwnd, Rect? dockIconScreenRectDip = null);
    void RestoreWindow(nint hwnd, Rect? dockIconScreenRectDip = null);
    void CloseWindow(nint hwnd);
    void QuitRunningWindows(IReadOnlyList<nint> hwnds, bool isStandaloneApp = false);
    void LaunchApp(string executablePath, string? arguments = null);
    void OpenSystemShortcut(PinnedItemKind kind);
    PinnedAppItem? PickApplicationExecutable();
    ImageSource? GetIconForPath(string path, int preferredSize = 128);
    ImageSource? GetWindowsSettingsIcon();
    void InvalidateShellIcon(PinnedItemKind kind);
    double MeasureIconFillRatio(ImageSource? icon);
    bool NeedsOpticalBackplate(ImageSource? icon);
}

public interface IDesktopItemsService
{
    IReadOnlyList<DesktopFileItem> Items { get; }
    event Action<IReadOnlyList<DesktopFileItem>>? ItemsChanged;
    void RefreshNow();
    bool OpenItem(string fullPath);
    bool RevealInExplorer(string fullPath);
    bool RenameItem(string fullPath, string newFileName);
    bool TryRenameItem(string fullPath, string newFileName, out string? errorMessage)
    {
        errorMessage = null;
        return RenameItem(fullPath, newFileName);
    }
    bool MoveToRecycleBin(string fullPath);
    void AssignItemToZone(string fullPath, string zoneId);
    void SaveZoneLayout(string zoneId, double x, double y, double width, double height, bool? collapsed = null);
    DesktopZoneConfig AddZone(string title, double x, double y);
    void RemoveZone(string zoneId);

    // v2 1:1 open micro-grid & on-demand FileCard persistence
    void SaveIconGridPosition(string fullPath, int pageId, int col, int row);
    DesktopFileCardConfig CreateFileCard(string title, int pageId, int col, int row, IEnumerable<string>? initialFiles = null);
    void RemoveFileCard(string cardId);
    void AddFileToCard(string fullPath, string cardId);
    void RemoveFileFromCard(string fullPath, string cardId);
    void MoveFileToOverflowCard(string fullPath);
    void RemoveFileFromOverflowCard(string fullPath);
    void RenameFileCard(string cardId, string newTitle);
    void SaveFileCardPosition(string cardId, int pageId, int col, int row);

    // Honor MagicView desktop context menu actions
    string? CreateNewFolder(string baseName = "新建文件夹");
    string? CreateNewFile(string baseName = "新建文本文档", string extension = ".txt");
    bool ShowProperties(string fullPath);
    bool CanUninstallItem(DesktopFileItem item);
    bool UninstallItem(DesktopFileItem item);
    bool OpenTerminalHere();
    void ApplySortMode(DesktopSortMode sortMode);
    void AutoAlignDesktopIcons();
}

/// <summary>
/// Zero-injection Windows 11 Build 26200 Start Menu &amp; System Tray Drawer service.
/// Uses UI Automation RawViewWalker on Shell_TrayWnd DesktopWindowContentBridge + TopLevelWindowForOverflowXamlIsland.
/// </summary>
public interface ITrayService
{
    IReadOnlyList<SystemTrayItem> CachedItems { get; }
    bool HasActivityBadge { get; }
    bool IsNativeOverflowVisible { get; }
    event Action<IReadOnlyList<SystemTrayItem>>? TrayItemsChanged;
    event Action<bool>? ActivityBadgeChanged;
    event Action<bool>? NativeOverflowVisibleChanged;

    Task<IReadOnlyList<SystemTrayItem>> RefreshTrayItemsAsync(bool includeOverflow = true);
    Task<bool> LeftClickTrayItemAsync(string itemId);
    Task<bool> RightClickTrayItemAsync(string itemId, System.Windows.Point screenDip);
    Task<bool> ToggleNativeOverflowFlyoutAsync(Rect anchorButtonScreenDip);
    void ToggleStartMenu();
    void ClearActivityBadge();
}

public interface ISystemMonitorService
{
    SystemMetrics Latest { get; }
    event Action<SystemMetrics>? MetricsUpdated;
    void SetVolume(int percent);
    void ToggleMute();
    void ToggleIme();
    void OpenSystemControl(string panel);
    int OptimizeMemory();
    Task<CleanupResult> OptimizeMemoryAsync();
    Task<CleanupResult> CleanDiskAsync();
    void OpenStorageSense();
}

public interface ITopBarStatusService
{
    TopBarStatusSnapshot Latest { get; }
    event Action<TopBarStatusSnapshot>? StatusUpdated;

    Task<TopBarStatusSnapshot> RefreshAsync(bool includeBrightness = false, CancellationToken ct = default);
    Task<TopBarBluetoothSnapshot> RefreshBluetoothAsync(CancellationToken ct = default);
    Task<bool> ToggleBluetoothRadioAsync(CancellationToken ct = default);
    Task<TopBarBrightnessSnapshot> ProbeBrightnessAsync(CancellationToken ct = default);
    void SetBrightness(int percent);

    void OpenNotificationCenter();
    void OpenQuickSettings();
    void OpenAvailableNetworks();
    void OpenScreenClip();
    void LockScreen();
    void OpenSettingsUri(string msSettingsUri);
}

public interface IInputMethodService
{
    InputMethodSnapshot Latest { get; }
    event Action<InputMethodSnapshot>? Changed;
    InputMethodSnapshot RefreshNow();
    bool ActivateProfile(string profileId);
    bool SetChineseNativeMode(bool chineseMode);
    bool CycleNextProfile();
    void OpenLanguageSettings();
}

public interface IGenieService
{
    bool IsActive { get; }
    event Action<GenieAnimationRequest>? PlayRequested;
    void RegisterIconBoundsProvider(Func<nint, Rect?> provider);
    bool TriggerMinimizeAnimation(nint hwnd, Rect? explicitTargetIconDip = null, Action? onStarted = null);
    bool TriggerRestoreAnimation(nint hwnd, Rect? explicitTargetIconDip = null, Action? onCompleted = null);
}

public interface IWeatherService
{
    Task<WeatherInfo> GetWeatherAsync(string city = "auto", bool forceRefresh = false);
}

public interface IHerdrService
{
    string OfficialUrl { get; }
    bool IsHerdrInstalled();
    bool IsHerdrRunning();
    void OpenHerdrWebsite();
    void LaunchOrFocusHerdr();
    HerdrQuotaSnapshot LatestQuota { get; }
    HerdrAgentsSnapshot LatestAgents { get; }
    event Action<HerdrQuotaSnapshot>? QuotaUpdated;
    event Action<HerdrAgentsSnapshot>? AgentsUpdated;
    void RefreshNow();
}

public interface ICodingTokenUsageService
{
    CodingTokenUsageSnapshot Latest { get; }
    event Action<CodingTokenUsageSnapshot>? UsageUpdated;
    void RefreshNow();
}

public interface IAgentStageService
{
    AgentStageSnapshot Latest { get; }
    event Action<AgentStageSnapshot>? StageUpdated;
    event Action<AgentFlowPulse>? FlowPulseEmitted;
    void RefreshNow();
}

public interface IHotkeyService
{
    IReadOnlyList<HotkeyBindingInfo> GetAllBindings();
    HotkeyUpdateResult UpdateBinding(string actionId, string? shortcut);
    IReadOnlyList<HotkeyBindingInfo> ResetDefaults();
    void SetRecordingPaused(bool paused);
    string FormatDisplayShortcut(string? shortcut);
    event Action<IReadOnlyList<HotkeyBindingInfo>>? BindingsChanged;
    event Action<string>? ActionTriggered;
}

public interface INotesService
{
    QuickNoteEntry ActiveNote { get; }
    IReadOnlyList<QuickNoteEntry> HistoryNotes { get; }
    NotesSyncState SyncState { get; }
    NotesStorageStatus StorageStatus { get; }
    bool HasTokenConfigured { get; }

    event Action<QuickNoteEntry>? ActiveNoteChanged;
    event Action<NoteContentChangedEventArgs>? NoteContentChanged;
    event Action<IReadOnlyList<QuickNoteEntry>>? HistoryChanged;
    event Action<NotesSyncState>? SyncStateChanged;
    event Action<NotesStorageStatus>? StorageStatusChanged;

    QuickNoteEntry GetActiveNote();
    IReadOnlyList<QuickNoteEntry> GetHistoryNotes();
    QuickNoteEntry CreateNewNote();
    QuickNoteEntry? SelectNote(string noteId);
    void UpdateActiveNoteContent(string content);
    NoteUpdateResult SaveNoteContent(string noteId, string content, long expectedRevision, string? sourceEditorId = null, bool flushImmediately = false);
    bool FlushPendingSaveNow();
    bool TryRestoreFromBackup();
    bool ResetCorruptedStoreForFreshStart();
    bool DeleteNote(string noteId);

    IReadOnlyList<QuickNoteVersion> GetNoteVersions(string noteId);
    QuickNoteEntry? ApplyVersionedUpdate(string noteId, string newContent, string source, string summary);
    QuickNoteEntry? RollbackNoteToVersion(string noteId, string versionId);
    QuickNoteEntry? SaveManualCheckpoint(string noteId, string? summary = null);

    void SaveToken(string? plaintextToken);
    void ClearToken();
    string GetMaskedTokenPreview();

    Task<IReadOnlyList<GitHubRouteProbeResult>> ProbeRoutesAsync(CancellationToken ct = default);
    Task<NotesSyncResult> TestConnectionAndProbeAsync(CancellationToken ct = default);
    Task<NotesSyncResult> SyncNowAsync(CancellationToken ct = default);

    void OpenCreateRepoPage();
    void OpenCreateTokenPage();
}

public interface IShellCoordinator
{
    DisplayInfo PrimaryDisplay { get; }
    bool IsDockAutoHidden { get; }
    event Action<AppRuntimeStatus>? StatusChanged;
    event Action<WallpaperRuntimeState>? WallpaperStateChanged;
    event Action<DisplayInfo>? PrimaryDisplayChanged;
    event Action<bool>? DockAutoHideChanged;
    event Action<double, double, bool>? WallpaperCursorMoved;
    event Action<int>? DesktopPageNavigationRequested;
    event Action? DesktopSearchRequested;
    event Action<MagicStudioLaunchRequest>? MagicStudioRequested;

    AppRuntimeStatus GetStatus();
    void OpenSettings(SettingsTab tab = SettingsTab.General);
    void OpenMagicStudio(Guid? editWidgetId = null, string? initialPrompt = null, MagicSurface? initialSurface = null);
    void ToggleModule(string moduleName); // "topbar", "dock", "widgets", "zones", "nativeicons", "genie", "wallpaper", "taskbar"
    void ReattachDesktopLayers();
    void SafeExitAndRestore();
    bool SetAutoStart(bool enabled);
    string? PickWallpaperMediaFile();
    string? PickAlbumImageOrFolder(bool pickFolder);
    string? PickDockAssetFile();
    void NotifyDockInteraction(bool isPointerOver);
    void NavigateDesktopPage(int delta);
    void RequestDesktopSearch();
    void SaveCardLayout(string cardId, double x, double y, double? width = null, double? height = null);
    void SaveCardGridPosition(string cardId, int pageId, int col, int row, int? spanCols = null, int? spanRows = null);
    void ResetDesktopLayoutToDefault();
}
