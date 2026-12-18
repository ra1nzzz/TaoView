using System.Windows;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed class SystemTrayService : ITrayService, IDisposable
{
    private const string KeyBadgePoll = "tray.badge.poll";
    private const string KeyOverflowWatch = "tray.overflow.watch";

    private readonly ITrayBridge _bridge;
    private readonly Func<DisplayInfo> _primaryDisplayProvider;
    private readonly IConfigService? _config;
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly RuntimeActivityState? _activityState;

    private IReadOnlyList<SystemTrayItem> _cachedItems = Array.Empty<SystemTrayItem>();
    private ulong _lastPromotedHash;
    private bool _hasActivityBadge;
    private bool _isNativeOverflowVisible;
    private int _polling;
    private bool _disposed;

    public IReadOnlyList<SystemTrayItem> CachedItems => _cachedItems;
    public bool HasActivityBadge => _hasActivityBadge;
    public bool IsNativeOverflowVisible => _isNativeOverflowVisible;

    public event Action<IReadOnlyList<SystemTrayItem>>? TrayItemsChanged;
    public event Action<bool>? ActivityBadgeChanged;
    public event Action<bool>? NativeOverflowVisibleChanged;

    public SystemTrayService(ITrayBridge bridge, Func<DisplayInfo> primaryDisplayProvider)
        : this(bridge, primaryDisplayProvider, null, null, null)
    {
    }

    internal SystemTrayService(
        ITrayBridge bridge,
        Func<DisplayInfo> primaryDisplayProvider,
        IConfigService? config,
        RuntimeScheduler? scheduler,
        RuntimeActivityState? activityState)
    {
        _bridge = bridge;
        _primaryDisplayProvider = primaryDisplayProvider;
        _config = config;
        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        _activityState = activityState;

        if (_config is not null) _config.ConfigChanged += OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged += OnActivityStateChanged;
        SyncBadgeSchedule(initialDelayMs: 5000);
    }

    public Task<IReadOnlyList<SystemTrayItem>> RefreshTrayItemsAsync(bool includeOverflow = true)
    {
        return Task.Run(() =>
        {
            var items = _bridge.EnumerateTrayItems(includeOverflow, _primaryDisplayProvider());
            _cachedItems = items;
            DispatchUi(() => TrayItemsChanged?.Invoke(items));
            return items;
        });
    }

    public Task<bool> LeftClickTrayItemAsync(string itemId) =>
        Task.Run(() => _bridge.LeftClickTrayItem(itemId, _primaryDisplayProvider()));

    public Task<bool> RightClickTrayItemAsync(string itemId, System.Windows.Point screenDip) =>
        Task.Run(() => _bridge.RightClickTrayItem(itemId, screenDip, _primaryDisplayProvider()));

    public Task<bool> ToggleNativeOverflowFlyoutAsync(Rect anchorButtonScreenDip)
    {
        return Task.Run(() =>
        {
            bool ok = _bridge.ToggleNativeOverflowFlyout(anchorButtonScreenDip, _primaryDisplayProvider());
            bool visible = _bridge.IsNativeOverflowVisible();
            SetNativeOverflowVisible(visible);
            if (visible)
            {
                ClearActivityBadge();
                StartOverflowDismissWatcher();
            }
            else
            {
                _scheduler.Cancel(KeyOverflowWatch);
            }
            return ok;
        });
    }

    private void StartOverflowDismissWatcher()
    {
        if (_disposed) return;
        _scheduler.SchedulePeriodic(
            KeyOverflowWatch,
            TimeSpan.FromMilliseconds(120),
            TimeSpan.FromMilliseconds(120),
            ct =>
            {
                if (_disposed || ct.IsCancellationRequested)
                {
                    _scheduler.Cancel(KeyOverflowWatch);
                    return;
                }
                if (!_bridge.IsNativeOverflowVisible())
                {
                    _scheduler.Cancel(KeyOverflowWatch);
                    SetNativeOverflowVisible(false);
                }
            },
            RuntimeWorkClass.Interactive);
    }

    private void SetNativeOverflowVisible(bool visible)
    {
        if (_isNativeOverflowVisible == visible) return;
        _isNativeOverflowVisible = visible;
        DispatchUi(() => NativeOverflowVisibleChanged?.Invoke(visible));
    }

    public void ToggleStartMenu() => Task.Run(() => _bridge.ToggleStartMenu());

    public void ClearActivityBadge()
    {
        if (!_hasActivityBadge) return;
        _hasActivityBadge = false;
        DispatchUi(() => ActivityBadgeChanged?.Invoke(false));
    }

    private void OnConfigChanged(TaoViewConfig _) => SyncBadgeSchedule();
    private void OnActivityStateChanged(RuntimeActivitySnapshot _) => SyncBadgeSchedule();

    private void SyncBadgeSchedule(int initialDelayMs = -1)
    {
        if (_disposed) return;

        bool visibleDemand = _config is null || _config.Current.Dock.Enabled || _config.Current.TopBar.Enabled;
        var act = _activityState?.Current;
        bool suspended = act is not null && (act.IsSystemSuspended || act.IsSessionLocked || (act.IsFullscreenForeground && act.PauseOnFullscreen));

        if (!visibleDemand || suspended)
        {
            _scheduler.Cancel(KeyBadgePoll);
            return;
        }

        int dueMs = initialDelayMs >= 0 ? initialDelayMs : 8000;
        _scheduler.SchedulePeriodic(
            KeyBadgePoll,
            TimeSpan.FromMilliseconds(dueMs),
            TimeSpan.FromMilliseconds(8000),
            _ => CheckPromotedBadgeSafe(),
            RuntimeWorkClass.BackgroundTelemetry);
    }

    private void CheckPromotedBadgeSafe()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            ulong hash = _bridge.ComputeTrayVisualHash();
            if (_lastPromotedHash != 0 && hash != _lastPromotedHash && !_hasActivityBadge)
            {
                _hasActivityBadge = true;
                DispatchUi(() => ActivityBadgeChanged?.Invoke(true));
            }
            _lastPromotedHash = hash;
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private static void DispatchUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_config is not null) _config.ConfigChanged -= OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged -= OnActivityStateChanged;
        _scheduler.Cancel(KeyBadgePoll);
        _scheduler.Cancel(KeyOverflowWatch);
        if (_ownsScheduler) _scheduler.Dispose();
    }
}
