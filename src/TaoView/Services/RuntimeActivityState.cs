using TaoView.Models;

namespace TaoView.Services;

internal enum RuntimeOperatingMode
{
    ActiveInteractive = 0,
    StaticDesktop = 1,
    Fullscreen = 2,
    SessionLocked = 3,
    Suspended = 4
}

[Flags]
internal enum RuntimeMetricDemand
{
    None = 0,
    Cpu = 1 << 0,
    Gpu = 1 << 1,
    Memory = 1 << 2,
    Disks = 1 << 3,
    Audio = 1 << 4,
    Network = 1 << 5,
    Ime = 1 << 6,
    Bluetooth = 1 << 7,
    Notifications = 1 << 8,
    TrayBadge = 1 << 9,
    All = Cpu | Gpu | Memory | Disks | Audio | Network | Ime | Bluetooth | Notifications | TrayBadge
}

[Flags]
internal enum RuntimeSurfaceDemand
{
    None = 0,
    TopBar = 1 << 0,
    Dock = 1 << 1,
    Widgets = 1 << 2,
    DesktopCanvas = 1 << 3,
    Wallpaper = 1 << 4,
    InteractiveCursor = 1 << 5,
    MagicWidgetSources = 1 << 6,
    BackgroundWork = 1 << 7
}

/// <summary>
/// Immutable point-in-time snapshot of runtime visibility, occlusion, fullscreen,
/// session lock, power state, and consumer demand flags.
/// </summary>
internal sealed record RuntimeActivitySnapshot(
    long Generation,
    RuntimeOperatingMode OperatingMode,
    bool IsSessionLocked,
    bool IsSystemSuspended,
    bool IsFullscreenForeground,
    bool IsShellOccluded,
    bool PauseOnFullscreen,
    bool IsOnBatteryPower,
    bool IsPowerSaverActive,
    bool IsWallpaperPaused,
    RuntimeSurfaceDemand SurfaceDemand,
    RuntimeMetricDemand RequestedMetrics,
    RuntimeMetricDemand EffectiveMetrics,
    long LastResumeTickMs,
    long LastInteractionTickMs)
{
    public bool ShouldSampleCursor =>
        !IsSystemSuspended && !IsSessionLocked && !IsShellOccluded && !IsWallpaperPaused
        && !(IsFullscreenForeground && PauseOnFullscreen)
        && (SurfaceDemand & RuntimeSurfaceDemand.Wallpaper) != 0
        && (SurfaceDemand & RuntimeSurfaceDemand.InteractiveCursor) != 0;

    public bool ShouldRunVisualTelemetry => EffectiveMetrics != RuntimeMetricDemand.None;

    public bool ShouldRunMagicSources =>
        !IsSystemSuspended && !IsSessionLocked && !(IsFullscreenForeground && PauseOnFullscreen)
        && (SurfaceDemand & RuntimeSurfaceDemand.MagicWidgetSources) != 0;

    public bool HasExplicitBackgroundWork => (SurfaceDemand & RuntimeSurfaceDemand.BackgroundWork) != 0;
    public bool ShouldRunPersistenceAndIpc => true;
}

/// <summary>
/// Thread-safe coordinator for visibility, occlusion, fullscreen, lock, power, and per-consumer
/// metric/surface demand state. Publishes immutable snapshots lock-free on read and notifies
/// subscribers outside internal locks only on genuine state transitions.
/// </summary>
internal sealed class RuntimeActivityState
{
    private readonly object _lock = new();
    private readonly Dictionary<string, RuntimeMetricDemand> _metricConsumers = new(StringComparer.Ordinal);
    private readonly Func<long>? _tickProvider;

    private bool _isSessionLocked;
    private bool _isSystemSuspended;
    private bool _isFullscreenForeground;
    private bool _isShellOccluded;
    private bool _pauseOnFullscreen = true;
    private bool _isOnBatteryPower;
    private bool _isPowerSaverActive;
    private bool _isWallpaperPaused;
    private bool _isTopBarEnabled = true;
    private bool _isDockEnabled = true;
    private bool _isWidgetsEnabled = true;
    private bool _isDesktopCanvasVisible = true;
    private bool _isWallpaperEnabled;
    private bool _isInteractiveCursorEnabled;
    private bool _hasActiveMagicSources;
    private bool _hasExplicitBackgroundWork;
    private long _lastResumeTickMs;
    private long _lastInteractionTickMs;
    private long _generation;
    private RuntimeActivitySnapshot _snapshot;

    public event Action<RuntimeActivitySnapshot>? StateChanged;

    public RuntimeActivityState(Func<long>? tickProvider = null)
    {
        _tickProvider = tickProvider;
        _lastInteractionTickMs = NowTickMs();
        _snapshot = BuildSnapshotLocked();
    }

    public RuntimeActivitySnapshot Current => Volatile.Read(ref _snapshot);
    public bool IsFullscreenForeground => Current.IsFullscreenForeground;
    public bool IsSessionLocked => Current.IsSessionLocked;
    public bool IsSystemSuspended => Current.IsSystemSuspended;
    public bool IsShellOccluded => Current.IsShellOccluded;
    public RuntimeOperatingMode OperatingMode => Current.OperatingMode;
    public RuntimeMetricDemand EffectiveMetrics => Current.EffectiveMetrics;

    public bool SetSessionLocked(bool locked) => Mutate(s =>
    {
        if (s._isSessionLocked == locked) return false;
        s._isSessionLocked = locked;
        if (!locked) s._lastInteractionTickMs = s.NowTickMs();
        return true;
    });

    public bool SetSystemSuspended(bool suspended) => Mutate(s =>
    {
        if (s._isSystemSuspended == suspended) return false;
        s._isSystemSuspended = suspended;
        if (!suspended)
        {
            long now = s.NowTickMs();
            s._lastResumeTickMs = now;
            s._lastInteractionTickMs = now;
        }
        return true;
    });

    public bool SetFullscreenForeground(bool fullscreen) => Mutate(s =>
    {
        if (s._isFullscreenForeground == fullscreen) return false;
        s._isFullscreenForeground = fullscreen;
        return true;
    });

    public bool SetShellOccluded(bool occluded) => Mutate(s =>
    {
        if (s._isShellOccluded == occluded) return false;
        s._isShellOccluded = occluded;
        return true;
    });

    public bool SetPowerState(bool onBatteryPower, bool powerSaverActive) => Mutate(s =>
    {
        if (s._isOnBatteryPower == onBatteryPower && s._isPowerSaverActive == powerSaverActive) return false;
        s._isOnBatteryPower = onBatteryPower;
        s._isPowerSaverActive = powerSaverActive;
        return true;
    });

    public bool SetWallpaperPaused(bool paused) => Mutate(s =>
    {
        if (s._isWallpaperPaused == paused) return false;
        s._isWallpaperPaused = paused;
        return true;
    });

    public bool SetDesktopCanvasVisible(bool visible) => Mutate(s =>
    {
        if (s._isDesktopCanvasVisible == visible) return false;
        s._isDesktopCanvasVisible = visible;
        return true;
    });

    public bool SetActiveMagicSources(bool hasActiveSources) => Mutate(s =>
    {
        if (s._hasActiveMagicSources == hasActiveSources) return false;
        s._hasActiveMagicSources = hasActiveSources;
        return true;
    });

    public bool SetExplicitBackgroundWork(bool active) => Mutate(s =>
    {
        if (s._hasExplicitBackgroundWork == active) return false;
        s._hasExplicitBackgroundWork = active;
        return true;
    });

    public void NotifyUserInteraction() => Mutate(s =>
    {
        s._lastInteractionTickMs = s.NowTickMs();
        return true;
    }, suppressEventIfModeUnchanged: true);

    public bool SetConsumerMetricDemand(string consumerId, RuntimeMetricDemand demand)
    {
        ArgumentException.ThrowIfNullOrEmpty(consumerId);
        return Mutate(s =>
        {
            if (demand == RuntimeMetricDemand.None) return s._metricConsumers.Remove(consumerId);
            if (s._metricConsumers.TryGetValue(consumerId, out var existing) && existing == demand) return false;
            s._metricConsumers[consumerId] = demand;
            return true;
        });
    }

    public bool ReleaseConsumerMetricDemand(string consumerId) =>
        !string.IsNullOrEmpty(consumerId) && SetConsumerMetricDemand(consumerId, RuntimeMetricDemand.None);

    public bool UpdateFromConfig(TaoViewConfig? config)
    {
        if (config is null) return false;
        return Mutate(s =>
        {
            bool topBar = config.TopBar?.Enabled ?? true;
            bool dock = config.Dock?.Enabled ?? true;
            bool widgets = config.Widgets?.Enabled ?? true;
            bool wallpaper = config.Wallpaper?.Enabled ?? false;
            bool cursor = wallpaper && (config.Wallpaper?.InteractiveMouse ?? false);
            bool pauseFs = config.General?.PauseOnFullscreen ?? true;

            if (s._isTopBarEnabled == topBar && s._isDockEnabled == dock && s._isWidgetsEnabled == widgets
                && s._isWallpaperEnabled == wallpaper && s._isInteractiveCursorEnabled == cursor
                && s._pauseOnFullscreen == pauseFs)
                return false;

            s._isTopBarEnabled = topBar;
            s._isDockEnabled = dock;
            s._isWidgetsEnabled = widgets;
            s._isWallpaperEnabled = wallpaper;
            s._isInteractiveCursorEnabled = cursor;
            s._pauseOnFullscreen = pauseFs;
            return true;
        });
    }

    private bool Mutate(Func<RuntimeActivityState, bool> updater, bool suppressEventIfModeUnchanged = false)
    {
        RuntimeActivitySnapshot? published = null;
        lock (_lock)
        {
            var prev = _snapshot;
            if (!updater(this)) return false;
            _generation++;
            var next = BuildSnapshotLocked();
            Volatile.Write(ref _snapshot, next);
            if (!suppressEventIfModeUnchanged || next.OperatingMode != prev.OperatingMode)
                published = next;
        }
        if (published is not null) StateChanged?.Invoke(published);
        return true;
    }

    private RuntimeActivitySnapshot BuildSnapshotLocked()
    {
        var mode = _isSystemSuspended ? RuntimeOperatingMode.Suspended
            : _isSessionLocked ? RuntimeOperatingMode.SessionLocked
            : _isFullscreenForeground ? RuntimeOperatingMode.Fullscreen
            : (_isShellOccluded || !_isDesktopCanvasVisible) ? RuntimeOperatingMode.StaticDesktop
            : RuntimeOperatingMode.ActiveInteractive;

        var surface = RuntimeSurfaceDemand.None;
        if (_isTopBarEnabled) surface |= RuntimeSurfaceDemand.TopBar;
        if (_isDockEnabled) surface |= RuntimeSurfaceDemand.Dock;
        if (_isWidgetsEnabled) surface |= RuntimeSurfaceDemand.Widgets;
        if (_isDesktopCanvasVisible) surface |= RuntimeSurfaceDemand.DesktopCanvas;
        if (_isWallpaperEnabled) surface |= RuntimeSurfaceDemand.Wallpaper;
        if (_isInteractiveCursorEnabled) surface |= RuntimeSurfaceDemand.InteractiveCursor;
        if (_hasActiveMagicSources) surface |= RuntimeSurfaceDemand.MagicWidgetSources;
        if (_hasExplicitBackgroundWork) surface |= RuntimeSurfaceDemand.BackgroundWork;

        var requested = RuntimeMetricDemand.None;
        foreach (var kv in _metricConsumers) requested |= kv.Value;

        var effective = (_isSystemSuspended || _isSessionLocked || (_isFullscreenForeground && _pauseOnFullscreen))
            ? RuntimeMetricDemand.None
            : requested;

        return new RuntimeActivitySnapshot(
            _generation, mode, _isSessionLocked, _isSystemSuspended, _isFullscreenForeground,
            _isShellOccluded, _pauseOnFullscreen, _isOnBatteryPower, _isPowerSaverActive,
            _isWallpaperPaused, surface, requested, effective, _lastResumeTickMs, _lastInteractionTickMs);
    }

    private long NowTickMs() => _tickProvider is null ? Environment.TickCount64 : _tickProvider();
}
