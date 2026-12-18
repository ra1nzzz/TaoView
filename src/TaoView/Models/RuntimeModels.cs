using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Models;

public sealed class WindowItem
{
    public nint Hwnd { get; init; }
    public int ProcessId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public string ExecutablePath { get; init; } = string.Empty;
    public string? AppUserModelId { get; init; }
    public string? AppDisplayName { get; init; }
    public string? RelaunchCommand { get; init; }
    public string? RelaunchIconResource { get; init; }
    public bool IsStandaloneApp { get; init; }
    public string AppGroupKey { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public double IconFillRatio { get; init; } = 1.0;
    public bool NeedsOpticalBackplate => IconFillRatio < 0.72;
    public bool IsMinimized { get; init; }
    public bool IsMaximized { get; init; }
    public bool IsActive { get; init; }
    public bool IsPinned { get; init; }
    public string? PinnedId { get; init; }
}

public sealed class DesktopFileItem
{
    public string FullPath { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Extension { get; init; } = string.Empty;
    public string? ShortcutTargetPath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsCommonDesktop { get; init; }
    public DesktopItemCategory Category { get; init; }
    public string ZoneId { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public double IconFillRatio { get; init; } = 1.0;
    public bool NeedsOpticalBackplate => IconFillRatio < 0.72;
    public DateTime LastModified { get; init; }

    // v2 micro-grid placement metadata
    public int PageId { get; init; }
    public int GridCol { get; init; } = -1;
    public int GridRow { get; init; } = -1;
    public bool IsInOverflowCard { get; init; }
}

public sealed class SystemTrayItem
{
    public string Id { get; init; } = string.Empty;
    public string Tooltip { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public string ExecutablePath { get; init; } = string.Empty;
    public int ProcessId { get; init; }
    public bool IsPromoted { get; init; }
    public ImageSource? Icon { get; init; }
    public Rect SourceRectPx { get; init; }
}

public sealed class DiskMetric
{
    public string Drive { get; init; } = string.Empty;
    public double UsedGb { get; init; }
    public double TotalGb { get; init; }
    public double Percent { get; init; }
}

public sealed class ImeStatus
{
    public string LangCode { get; init; } = "en-US";
    public string ShortLabel { get; init; } = "EN";
    public string FullName { get; init; } = "English";
    public string ProfileName { get; init; } = string.Empty;
    public bool IsChinese { get; init; }
    public bool IsChineseLanguage { get; init; }
}

public sealed record InputMethodProfile(
    string Id,
    uint ProfileType,
    ushort LangId,
    Guid Clsid,
    Guid GuidProfile,
    nint Hkl,
    string DisplayName,
    string ShortBadge,
    string LanguageTag,
    bool IsChineseLanguage,
    bool IsActive);

public sealed record InputMethodSnapshot(
    IReadOnlyList<InputMethodProfile> Profiles,
    InputMethodProfile? ActiveProfile,
    string ActiveShortLabel,
    string ActiveDisplayName,
    bool IsChineseLanguage,
    bool IsChineseNativeMode,
    nint TargetForegroundHwnd);

public sealed class NetworkStatus
{
    public bool IsConnected { get; init; }
    public string ConnectionType { get; init; } = "None";
    public string Name { get; init; } = string.Empty;
}

public sealed class SystemMetrics
{
    public double CpuPercent { get; init; }
    public double CpuClockGhz { get; init; }
    public double GpuPercent { get; init; }
    public string GpuName { get; init; } = "GPU";
    public int ProcessCount { get; init; }
    public int ThreadCount { get; init; }
    public double MemoryUsedGb { get; init; }
    public double MemoryTotalGb { get; init; }
    public double MemoryPercent { get; init; }
    public IReadOnlyList<DiskMetric> Disks { get; init; } = Array.Empty<DiskMetric>();
    public int VolumePercent { get; init; }
    public bool IsMuted { get; init; }
    public ImeStatus Ime { get; init; } = new();
    public NetworkStatus Network { get; init; } = new();
    public string ActiveWindowTitle { get; init; } = string.Empty;
    public string ActiveProcessName { get; init; } = string.Empty;
    public DateTime Timestamp { get; init; } = DateTime.Now;
}

public sealed class WeatherInfo
{
    public string City { get; init; } = "本地";
    public double TemperatureC { get; init; } = 22;
    public double HighTempC { get; init; } = 25;
    public double LowTempC { get; init; } = 16;
    public string WeatherCode { get; init; } = "113";
    /// <summary>
    /// Normalized semantic weather state for MorphIcon &amp; layered illustrations:
    /// "Sun", "CloudSun", "Cloud", "Rain", "Thunder", "Snow", "Fog"
    /// </summary>
    public string WeatherKind { get; init; } = "Sun";
    public string ConditionText { get; init; } = "晴";
    public string ConditionIcon { get; init; } = "☀";
    public int HumidityPercent { get; init; } = 45;
    public double WindKph { get; init; } = 8;
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
    public bool IsFallback { get; init; }
}

public sealed class DisplayInfo
{
    public string DeviceName { get; init; } = string.Empty;
    public bool IsPrimary { get; init; }
    public Rect BoundsPx { get; init; }
    public Rect WorkAreaPx { get; init; }
    public double DpiScaleX { get; init; } = 1.0;
    public double DpiScaleY { get; init; } = 1.0;

    public Rect BoundsDip => new(
        BoundsPx.X / DpiScaleX,
        BoundsPx.Y / DpiScaleY,
        BoundsPx.Width / DpiScaleX,
        BoundsPx.Height / DpiScaleY);

    public Rect WorkAreaDip => new(
        WorkAreaPx.X / DpiScaleX,
        WorkAreaPx.Y / DpiScaleY,
        WorkAreaPx.Width / DpiScaleX,
        WorkAreaPx.Height / DpiScaleY);
}

public sealed class AppRuntimeStatus
{
    public string ProductName { get; init; } = "TaoView";
    public string Version { get; init; } = "2.0.0";
    public bool IsAppBarRegistered { get; init; }
    public bool IsNativeTaskbarHidden { get; init; }
    public bool IsNativeDesktopIconsHidden { get; init; }
    public bool IsWorkerWAttached { get; init; }
    public string WorkerWMode { get; init; } = "Idle";
    public bool IsGenieActive { get; init; }
    public bool IsFullscreenDetected { get; init; }
    public bool IsMaximizedDetected { get; init; }
    public bool IsWallpaperRunning { get; init; }
    public double WorkingSetMb { get; init; }
    public IReadOnlyList<DisplayInfo> Displays { get; init; } = Array.Empty<DisplayInfo>();
}

public sealed class GenieAnimationRequest
{
    public nint Hwnd { get; init; }
    public bool IsMinimize { get; init; }
    public Rect WindowBoundsDip { get; init; }
    public Rect TargetIconBoundsDip { get; init; }
    public BitmapSource Snapshot { get; init; } = null!;
    public int DurationMs { get; init; } = 320;
    public int MeshColumns { get; init; } = 10;
    public int MeshRows { get; init; } = 18;
    public Action? OnStarted { get; init; }
    public Action? OnCompleted { get; init; }
}

public sealed class WallpaperRuntimeState
{
    public bool IsPaused { get; init; }
    public string? PauseReason { get; init; }
    public string PresetId { get; init; } = WallpaperPresets.OrbitWave;
    public string? CustomMediaPath { get; init; }
    public double Brightness { get; init; } = 1.0;
    public double Speed { get; init; } = 1.0;
    public double RenderScale { get; init; } = 1.0;
    public int FpsLimit { get; set; } = 60;
    public bool InteractiveMouse { get; init; } = false;
    public double Visibility { get; init; } = 1.0;
    public string LifecycleCommand { get; init; } = "normal";
    public int LifecycleEpoch { get; init; }
    public string Palette { get; init; } = "aurora";
    public TaoThemeTokens ThemeTokens { get; init; } = TaoThemeTokens.ResolveByPalette("aurora");
    /// <summary>Active crafted parallax wallpaper id when PresetId == parallax.</summary>
    public string? ParallaxWallpaperId { get; init; }
}

public sealed class CleanupResult
{
    public bool Success { get; init; }
    public string Kind { get; init; } = string.Empty; // "Memory" | "Disk"
    public long FreedBytes { get; init; }
    public double FreedMb => Math.Round(FreedBytes / (1024.0 * 1024.0), 1);
    public int DeletedFilesCount { get; init; }
    public int TrimmedProcessesCount { get; init; }
    public double BeforeUsedGb { get; init; }
    public double AfterUsedGb { get; init; }
    public bool UsedElevatedApi { get; init; }
    public IReadOnlyList<string> CleanedCategories { get; init; } = Array.Empty<string>();
    public string SummaryText { get; init; } = string.Empty;
}

public sealed class HerdrQuotaWindow
{
    public string Label { get; init; } = string.Empty;
    public double UsedPercent { get; init; }
    public double RemainingPercent => Math.Clamp(100.0 - UsedPercent, 0.0, 100.0);
    public DateTimeOffset? ResetsAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public string ResetCountdownText { get; init; } = string.Empty;
}

public sealed class HerdrProviderQuota
{
    public string ProviderId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public IReadOnlyList<HerdrQuotaWindow> Windows { get; init; } = Array.Empty<HerdrQuotaWindow>();
    public string? Error { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public bool HasValidWindows => Windows.Count > 0;
}

public sealed class HerdrQuotaSnapshot
{
    public bool IsInstalled { get; init; }
    public bool HasData { get; init; }
    public IReadOnlyList<HerdrProviderQuota> Providers { get; init; } = Array.Empty<HerdrProviderQuota>();
    public DateTime Timestamp { get; init; } = DateTime.Now;
}

public sealed class HerdrAgentEntry
{
    public string Id { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public string App { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string SpaceName { get; init; } = string.Empty;
    public string Machine { get; init; } = "local";
    public string State { get; init; } = "idle"; // "working" | "blocked" | "done" | "idle"
    public string StatusMessage { get; init; } = string.Empty;
    public long StatusMs { get; init; }
    public int Turn { get; init; }
}

public sealed class HerdrAgentsSnapshot
{
    public bool IsInstalled { get; init; }
    public bool IsRunning { get; init; }
    public int WorkingCount { get; init; }
    public int BlockedCount { get; init; }
    public int IdleCount { get; init; }
    public int TotalLiveCount { get; init; }
    public double LiveTokensPerSec { get; init; }
    public bool IsRateLive { get; init; }
    public string ActiveRateAgent { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, double> LiveRatesByAgent { get; init; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    public int CollabLinkCount { get; init; }
    public IReadOnlyList<HerdrAgentEntry> Agents { get; init; } = Array.Empty<HerdrAgentEntry>();
    public DateTime Timestamp { get; init; } = DateTime.Now;
}

public sealed class AgentTokenBreakdown
{
    public string AgentName { get; init; } = string.Empty;
    public long TodayTokens { get; init; }
    public long MonthTokens { get; init; }
    public long TotalTokens { get; init; }
    public double TotalSharePercent { get; init; }
}

public sealed class CodingTokenUsageSnapshot
{
    public long TodayTokens { get; init; }
    public long MonthTokens { get; init; }
    public long TotalTokens { get; init; }
    public int ScannedFilesCount { get; init; }
    public bool IsScanning { get; init; }
    public bool IncludesRemoteMachines { get; init; }
    public int RemoteMachineCount { get; init; }
    public IReadOnlyList<AgentTokenBreakdown> ByAgent { get; init; } = Array.Empty<AgentTokenBreakdown>();
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

public static class HotkeyActionIds
{
    public const string DesktopPrevPage = "DesktopPrevPage";
    public const string DesktopNextPage = "DesktopNextPage";
    public const string OpenSettings = "OpenSettings";
    public const string ToggleDesktopSearch = "ToggleDesktopSearch";
    public const string ToggleNativeDesktopIcons = "ToggleNativeDesktopIcons";
    public const string OptimizeMemory = "OptimizeMemory";
    public const string OpenTaskManager = "OpenTaskManager";
}

public enum HotkeyRegistrationStatus
{
    Disabled,
    Registered,
    Conflict,
    Invalid
}

public sealed class HotkeyBindingInfo
{
    public string ActionId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string Shortcut { get; init; } = string.Empty;
    public string DisplayShortcut { get; init; } = string.Empty;
    public string DefaultShortcut { get; init; } = string.Empty;
    public HotkeyRegistrationStatus Status { get; init; } = HotkeyRegistrationStatus.Disabled;
    public string StatusMessage { get; init; } = string.Empty;
    public bool IsEnabled => !string.IsNullOrWhiteSpace(Shortcut);
}

public sealed class HotkeyUpdateResult
{
    public bool Succeeded { get; init; }
    public HotkeyRegistrationStatus Status { get; init; }
    public string Message { get; init; } = string.Empty;
    public HotkeyBindingInfo? Binding { get; init; }
}

public static class GitHubRouteIds
{
    public const string Auto = "auto";
    public const string Default = "default";
    public const string LocalProxy = "local-proxy";
    public const string DohResolve = "doh-resolve";
    public const string OfficialEdgeRace = "official-edge-race";
    public const string CustomProxy = "custom-proxy";
}

public sealed class QuickNoteVersion
{
    public string VersionId { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public int VersionNumber { get; set; } = 1;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string Source { get; set; } = "manual"; // manual | ai-apply | auto-before-ai | rollback
    public string Summary { get; set; } = string.Empty;
}

public sealed class QuickNoteEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "新建便签";
    public string Content { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public bool IsDeleted { get; set; } = false;
    public string? RemoteSha { get; set; }
    public int CurrentVersionNumber { get; set; } = 1;
    public long Revision { get; set; } = 1;
    public List<QuickNoteVersion> Versions { get; set; } = new();
}

public enum NoteSaveOutcome
{
    Saved,
    NoChange,
    ConflictCreatedCopy,
    NoteNotFound,
    StorageError
}

public sealed record NoteUpdateResult(
    NoteSaveOutcome Outcome,
    QuickNoteEntry? Note,
    QuickNoteEntry? ConflictCopy = null,
    string? ErrorMessage = null);

public sealed record NoteContentChangedEventArgs(
    QuickNoteEntry Note,
    string? SourceEditorId);

public sealed record NotesStorageStatus(
    bool IsInRecoveryMode,
    string? RecoveryWarning,
    string? LastSaveError);

public sealed class GitHubRouteProbeResult
{
    public string RouteId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool Available { get; init; }
    public int LatencyMs { get; init; } = -1;
    public string Detail { get; init; } = string.Empty;
    public bool IsSelected { get; init; }
}

public sealed class NotesSyncResult
{
    public bool Succeeded { get; init; }
    public string RouteId { get; init; } = string.Empty;
    public string RouteDisplayName { get; init; } = string.Empty;
    public int LatencyMs { get; init; }
    public int MergedNotesCount { get; init; }
    public string Message { get; init; } = string.Empty;
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}

public sealed class NotesSyncState
{
    public bool IsSyncing { get; init; }
    public bool IsEnabled { get; init; }
    public bool HasTokenConfigured { get; init; }
    public string ActiveRouteId { get; init; } = string.Empty;
    public string ActiveRouteName { get; init; } = string.Empty;
    public int LastLatencyMs { get; init; }
    public DateTime? LastSyncUtc { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public bool LastSucceeded { get; init; } = true;
    public IReadOnlyList<GitHubRouteProbeResult> LastProbes { get; init; } = Array.Empty<GitHubRouteProbeResult>();
}

public enum TopBarNetworkKind
{
    Disconnected,
    Wifi,
    Ethernet
}

public sealed class TopBarNetworkAdapterInfo
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public TopBarNetworkKind Kind { get; init; }
    public string? Ssid { get; init; }
    public int SignalPercent { get; init; } = -1;
    public string? Ipv4Address { get; init; }
    public long SpeedMbps { get; init; }
    public bool HasInternetGateway { get; init; }
}

public sealed class TopBarNetworkSnapshot
{
    public bool IsConnected { get; init; }
    public TopBarNetworkKind PrimaryKind { get; init; } = TopBarNetworkKind.Disconnected;
    public string PrimaryName { get; init; } = "未连接";
    public string? AdapterDescription { get; init; }
    public string? Ipv4Address { get; init; }
    public int WifiSignalPercent { get; init; } = -1;
    public long SpeedMbps { get; init; }
    public bool HasVpnTunnel { get; init; }
    public string? VpnName { get; init; }
    public IReadOnlyList<TopBarNetworkAdapterInfo> ActiveAdapters { get; init; } = Array.Empty<TopBarNetworkAdapterInfo>();
    public string SummaryText { get; init; } = "未连接";
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

public enum BluetoothDeviceKind
{
    Unknown,
    Audio,
    Keyboard,
    Mouse,
    Phone,
    Computer,
    Gamepad
}

public sealed class BluetoothDeviceEntry
{
    public string Address { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsConnected { get; init; }
    public bool IsAuthenticated { get; init; }
    public BluetoothDeviceKind Kind { get; init; } = BluetoothDeviceKind.Unknown;
}

public sealed class TopBarBluetoothSnapshot
{
    public bool HasAdapter { get; init; }
    public bool IsEnabled { get; init; }
    public bool CanToggleRadio { get; init; }
    public string RadioName { get; init; } = string.Empty;
    public int ConnectedCount { get; init; }
    public IReadOnlyList<BluetoothDeviceEntry> Devices { get; init; } = Array.Empty<BluetoothDeviceEntry>();
    public string SummaryText { get; init; } = "未检测到蓝牙设备";
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

public sealed class TopBarBrightnessSnapshot
{
    public bool IsSupported { get; init; }
    public int Percent { get; init; } = 100;
    public string DisplayName { get; init; } = string.Empty;
}

public sealed class TopBarNotificationSnapshot
{
    public int UnreadCount { get; init; }
    public bool IsDoNotDisturb { get; init; }
    public string SummaryText { get; init; } = "通知中心";
}

public sealed class TopBarStatusSnapshot
{
    public TopBarNetworkSnapshot Network { get; init; } = new();
    public TopBarBluetoothSnapshot Bluetooth { get; init; } = new();
    public TopBarBrightnessSnapshot Brightness { get; init; } = new();
    public TopBarNotificationSnapshot Notifications { get; init; } = new();
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

public enum UpdateCheckState
{
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Downloading,
    ReadyToInstall,
    Error
}

public sealed record UpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string TagName,
    string ReleaseName,
    string ReleaseNotes,
    string HtmlUrl,
    string? InstallerAssetName,
    string? InstallerDownloadUrl,
    long InstallerSizeBytes,
    string? ChecksumsUrl,
    DateTimeOffset? PublishedAtUtc)
{
    public bool HasInstaller => !string.IsNullOrWhiteSpace(InstallerDownloadUrl);
}

public sealed record UpdateStatusSnapshot(
    UpdateCheckState State,
    string CurrentVersion,
    UpdateInfo? LatestRelease = null,
    string StatusMessage = "",
    double DownloadProgress = 0.0,
    string? DownloadedInstallerPath = null,
    DateTimeOffset? CheckedAtUtc = null);

public enum NativeAiAuthSource
{
    None,
    Env,
    CliFile,
    Dpapi
}

public sealed record NativeAiProviderDescriptor(
    string Id,
    string Name,
    string ShortName,
    string DashboardUrl,
    string SignInHint,
    string EnvVarHint,
    bool SupportsLocalCli,
    bool SupportsBalanceOnly);

public sealed record NativeAiAuthProbe(
    string ProviderId,
    NativeAiAuthSource Source,
    bool CliInstalled,
    bool HasCredential,
    string EnvVarHint,
    string SignInHint,
    string? MaskedAccount = null,
    string? PlanHint = null);

public sealed record NativeAiQuotaWindow(
    string Label,
    double UsedPercent,
    DateTimeOffset? ResetsAtUtc = null,
    string FallbackResetText = "—")
{
    public double RemainingPercent => Math.Clamp(100.0 - UsedPercent, 0.0, 100.0);
}

public sealed record NativeAiProviderQuota
{
    public string ProviderId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ShortName { get; init; } = string.Empty;
    public string DashboardUrl { get; init; } = string.Empty;
    public string SignInHint { get; init; } = string.Empty;
    public NativeAiAuthSource AuthSource { get; init; }
    public bool HasCredential { get; init; }
    public bool CliInstalled { get; init; }
    public string? PlanLabel { get; init; }
    public string? MaskedAccount { get; init; }
    public string? BalanceText { get; init; }
    public double? CreditRatio { get; init; }
    public IReadOnlyList<NativeAiQuotaWindow> Windows { get; init; } = Array.Empty<NativeAiQuotaWindow>();
    public IReadOnlyList<(string Label, string Value)> BalanceDetails { get; init; } = Array.Empty<(string, string)>();
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset? UpdatedAtUtc { get; init; }
    public DateTimeOffset? DataAtUtc { get; init; }
    public int? RetryAfterSeconds { get; init; }
    public bool IsStale { get; init; }
    public bool HasReadings => Windows.Count > 0 || !string.IsNullOrWhiteSpace(BalanceText) || CreditRatio.HasValue;
}

public sealed record NativeAiQuotaSnapshot(
    bool IsEnabled,
    bool IsRefreshing,
    string DisplayMode,
    IReadOnlyList<NativeAiProviderQuota> Providers,
    NativeAiProviderQuota? PrimaryProvider,
    DateTime Timestamp);
