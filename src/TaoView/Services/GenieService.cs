using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media.Imaging;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Zero-injection Genie minimize/restore animation coordinator.
/// - Disables OS iMinAnimate while enabled (always restored on disable/exit/crash).
/// - Maintains a lightweight 2-slot foreground snapshot cache (&lt;15MB).
/// - Listens to WinEventHook minimize/restore events and plays WPF Viewport3D Genie overlays.
/// </summary>
public sealed class GenieService : IGenieService, IDisposable
{
    private readonly IConfigService _config;
    private readonly ISystemAnimationHelper _systemAnim;
    private readonly IWindowCaptureHelper _capture;
    private readonly IWinEventMonitor _winEvents;
    private readonly IWindowEnumerator _windowEnumerator;
    private readonly Func<DisplayInfo> _primaryDisplayProvider;

    private readonly ConcurrentDictionary<nint, Rect> _lastKnownWindowBounds = new();
    private readonly ConcurrentDictionary<nint, DateTime> _explicitDedup = new();
    private readonly System.Threading.Timer _fgSnapshotTimer;

    private Func<nint, Rect?>? _iconBoundsProvider;
    private nint _pendingFgCaptureHwnd;
    private bool _active;
    private bool _started;

    public bool IsActive => _active;
    public event Action<GenieAnimationRequest>? PlayRequested;

    public GenieService(
        IConfigService config,
        ISystemAnimationHelper systemAnim,
        IWindowCaptureHelper capture,
        IWinEventMonitor winEvents,
        IWindowEnumerator windowEnumerator,
        Func<DisplayInfo> primaryDisplayProvider,
        bool autoStart = true)
    {
        _config = config;
        _systemAnim = systemAnim;
        _capture = capture;
        _winEvents = winEvents;
        _windowEnumerator = windowEnumerator;
        _primaryDisplayProvider = primaryDisplayProvider;

        _fgSnapshotTimer = new System.Threading.Timer(_ => CapturePendingForeground(), null, Timeout.Infinite, Timeout.Infinite);

        _winEvents.ForegroundChanged += OnForegroundChanged;
        _winEvents.WindowMinimizeStarting += OnWindowMinimizeStarting;
        _winEvents.WindowMinimizeEnded += OnWindowMinimizeEnded;

        if (autoStart)
        {
            Start();
        }
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        _config.ConfigChanged += ApplyConfig;
        ApplyConfig(_config.Current);
    }

    public void RegisterIconBoundsProvider(Func<nint, Rect?> provider)
    {
        _iconBoundsProvider = provider;
    }

    public void ApplyConfig(TaoViewConfig cfg)
    {
        bool wantActive = cfg.Genie.EnableGenieAnimation;
        if (wantActive == _active) return;

        if (wantActive)
        {
            _systemAnim.BackupAndDisableMinimizeAnimation(_config.BackupFilePath);
            _winEvents.Start();
            _active = true;

            // Pre-warm cache with current foreground window
            var (_, _, fg) = _windowEnumerator.GetForegroundWindowInfo();
            if (fg != 0) ScheduleForegroundCapture(fg, 150);
        }
        else
        {
            DisableAndRestore();
        }
    }

    public bool TriggerMinimizeAnimation(nint hwnd, Rect? explicitTargetIconDip = null, Action? onStarted = null)
    {
        if (!_active || hwnd == 0 || !TaoMotion.IsMotionEnabled) return false;

        _explicitDedup[hwnd] = DateTime.UtcNow;
        var primary = _primaryDisplayProvider();
        var winBounds = _windowEnumerator.GetWindowBoundsDip(hwnd, primary);
        if (winBounds is null || winBounds.Value.Width < 32 || winBounds.Value.Height < 32) return false;

        _lastKnownWindowBounds[hwnd] = winBounds.Value;

        // Zero-hitch fast path: reuse a fresh foreground snapshot (< 1.8s) to avoid blocking the UI thread
        // with a 30-70ms synchronous PrintWindow call right when the user clicks!
        var snap = _capture.TryGetCachedSnapshot(hwnd, TimeSpan.FromMilliseconds(1800))
                   ?? _capture.CaptureWindow(hwnd)
                   ?? _capture.GetOrCaptureSnapshot(hwnd);
        if (snap is null) return false;

        return DispatchAnimation(hwnd, isMinimize: true, winBounds.Value, explicitTargetIconDip, snap, onStarted: onStarted);
    }

    public bool TriggerRestoreAnimation(nint hwnd, Rect? explicitTargetIconDip = null, Action? onCompleted = null)
    {
        if (!_active || hwnd == 0 || !TaoMotion.IsMotionEnabled) return false;

        _explicitDedup[hwnd] = DateTime.UtcNow;
        var primary = _primaryDisplayProvider();
        var winBounds = _lastKnownWindowBounds.TryGetValue(hwnd, out var cached)
            ? cached
            : _windowEnumerator.GetNormalWindowBoundsDip(hwnd, primary);

        if (winBounds is null || winBounds.Value.Width < 32 || winBounds.Value.Height < 32) return false;

        var snap = _capture.GetOrCaptureSnapshot(hwnd);
        if (snap is null) return false;

        return DispatchAnimation(hwnd, isMinimize: false, winBounds.Value, explicitTargetIconDip, snap, onCompleted: onCompleted);
    }

    private void OnForegroundChanged(nint hwnd)
    {
        if (!_active || hwnd == 0 || !TaoMotion.IsMotionEnabled) return;
        ScheduleForegroundCapture(hwnd, 260);
    }

    private void OnWindowMinimizeStarting(nint hwnd)
    {
        if (!_active || hwnd == 0 || !TaoMotion.IsMotionEnabled) return;

        // Skip if Dock already triggered an explicit minimize animation for this hwnd in the last 700ms
        if (_explicitDedup.TryGetValue(hwnd, out var ts) && (DateTime.UtcNow - ts).TotalMilliseconds < 700)
            return;

        var primary = _primaryDisplayProvider();
        var winBounds = _windowEnumerator.GetWindowBoundsDip(hwnd, primary);
        if (winBounds is null && _lastKnownWindowBounds.TryGetValue(hwnd, out var saved))
            winBounds = saved;
        if (winBounds is null)
            winBounds = _windowEnumerator.GetNormalWindowBoundsDip(hwnd, primary);

        if (winBounds is null || winBounds.Value.Width < 32 || winBounds.Value.Height < 32) return;
        _lastKnownWindowBounds[hwnd] = winBounds.Value;

        var snap = _capture.TryGetCachedSnapshot(hwnd, TimeSpan.FromSeconds(10)) ?? _capture.GetOrCaptureSnapshot(hwnd);
        if (snap is null) return;

        DispatchAnimation(hwnd, isMinimize: true, winBounds.Value, null, snap);
    }

    private void OnWindowMinimizeEnded(nint hwnd)
    {
        if (!_active || hwnd == 0 || !TaoMotion.IsMotionEnabled) return;

        if (_explicitDedup.TryGetValue(hwnd, out var ts) && (DateTime.UtcNow - ts).TotalMilliseconds < 700)
            return;

        var primary = _primaryDisplayProvider();
        var winBounds = _windowEnumerator.GetWindowBoundsDip(hwnd, primary);
        if (winBounds is null && _lastKnownWindowBounds.TryGetValue(hwnd, out var saved))
            winBounds = saved;
        if (winBounds is null)
            winBounds = _windowEnumerator.GetNormalWindowBoundsDip(hwnd, primary);

        if (winBounds is null || winBounds.Value.Width < 32 || winBounds.Value.Height < 32) return;

        var snap = _capture.GetOrCaptureSnapshot(hwnd);
        if (snap is null) return;

        DispatchAnimation(hwnd, isMinimize: false, winBounds.Value, null, snap);
    }

    private bool DispatchAnimation(
        nint hwnd,
        bool isMinimize,
        Rect winBoundsDip,
        Rect? explicitIconDip,
        BitmapSource snapshot,
        Action? onStarted = null,
        Action? onCompleted = null)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || PlayRequested is null) return false;

        void InvokePlay()
        {
            var primary = _primaryDisplayProvider();
            Rect targetIcon = explicitIconDip
                ?? _iconBoundsProvider?.Invoke(hwnd)
                ?? new Rect(
                    primary.BoundsDip.Left + primary.BoundsDip.Width / 2.0 - 24,
                    primary.BoundsDip.Bottom - 62,
                    48,
                    48);

            var cfg = _config.Current.Genie;
            PlayRequested?.Invoke(new GenieAnimationRequest
            {
                Hwnd = hwnd,
                IsMinimize = isMinimize,
                WindowBoundsDip = winBoundsDip,
                TargetIconBoundsDip = targetIcon,
                Snapshot = snapshot,
                DurationMs = isMinimize ? cfg.MinimizeDurationMs : cfg.RestoreDurationMs,
                MeshColumns = cfg.MeshColumns,
                MeshRows = cfg.MeshRows,
                OnStarted = onStarted,
                OnCompleted = onCompleted
            });
        }

        // Execute immediately on the UI thread when already on Dispatcher -> zero extra frame delay!
        if (dispatcher.CheckAccess())
            InvokePlay();
        else
            dispatcher.BeginInvoke(InvokePlay, System.Windows.Threading.DispatcherPriority.Send);

        return true;
    }

    private void ScheduleForegroundCapture(nint hwnd, int delayMs)
    {
        _pendingFgCaptureHwnd = hwnd;
        _fgSnapshotTimer.Change(delayMs, Timeout.Infinite);
    }

    private void CapturePendingForeground()
    {
        if (!_active || !TaoMotion.IsMotionEnabled) return;
        nint hwnd = _pendingFgCaptureHwnd;
        if (hwnd == 0) return;

        try
        {
            var primary = _primaryDisplayProvider();
            var rect = _windowEnumerator.GetWindowBoundsDip(hwnd, primary);
            if (rect is not null && rect.Value.Width > 64 && rect.Value.Height > 64)
            {
                _lastKnownWindowBounds[hwnd] = rect.Value;
                _capture.CaptureAndCacheForeground(hwnd);
            }
        }
        catch
        {
            // Ignore capture failures for protected/UWP transient windows
        }
    }

    public void DisableAndRestore()
    {
        _active = false;
        // Note: do NOT call _winEvents.Stop() here because ShellCoordinator shares WinEventMonitor
        // for native taskbar suppression and floating Start Menu positioning.
        _capture.ClearCache();
        _systemAnim.RestoreMinimizeAnimation(_config.BackupFilePath);
    }

    public void Dispose()
    {
        _config.ConfigChanged -= ApplyConfig;
        _fgSnapshotTimer.Dispose();
        DisableAndRestore();
    }
}
