using System.Windows;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed class SystemTrayService : ITrayService, IDisposable
{
    private readonly ITrayBridge _bridge;
    private readonly Func<DisplayInfo> _primaryDisplayProvider;
    private readonly System.Threading.Timer _badgeTimer;

    private IReadOnlyList<SystemTrayItem> _cachedItems = Array.Empty<SystemTrayItem>();
    private ulong _lastPromotedHash;
    private bool _hasActivityBadge;
    private bool _isNativeOverflowVisible;
    private int _polling;

    public IReadOnlyList<SystemTrayItem> CachedItems => _cachedItems;
    public bool HasActivityBadge => _hasActivityBadge;
    public bool IsNativeOverflowVisible => _isNativeOverflowVisible;

    public event Action<IReadOnlyList<SystemTrayItem>>? TrayItemsChanged;
    public event Action<bool>? ActivityBadgeChanged;
    public event Action<bool>? NativeOverflowVisibleChanged;

    public SystemTrayService(ITrayBridge bridge, Func<DisplayInfo> primaryDisplayProvider)
    {
        _bridge = bridge;
        _primaryDisplayProvider = primaryDisplayProvider;
        // Very light promoted-tray hash poll every 8 seconds (zero UIA spam, never opens overflow)
        _badgeTimer = new System.Threading.Timer(_ => CheckPromotedBadgeSafe(), null, 5000, 8000);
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

    public Task<bool> LeftClickTrayItemAsync(string itemId)
    {
        return Task.Run(() => _bridge.LeftClickTrayItem(itemId, _primaryDisplayProvider()));
    }

    public Task<bool> RightClickTrayItemAsync(string itemId, System.Windows.Point screenDip)
    {
        return Task.Run(() => _bridge.RightClickTrayItem(itemId, screenDip, _primaryDisplayProvider()));
    }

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
            return ok;
        });
    }

    private void StartOverflowDismissWatcher()
    {
        Task.Run(() =>
        {
            // Lightweight watcher active ONLY while native TopLevelWindowForOverflowXamlIsland is open (0% idle CPU)
            while (true)
            {
                Thread.Sleep(120);
                if (!_bridge.IsNativeOverflowVisible())
                {
                    SetNativeOverflowVisible(false);
                    break;
                }
            }
        });
    }

    private void SetNativeOverflowVisible(bool visible)
    {
        if (_isNativeOverflowVisible == visible) return;
        _isNativeOverflowVisible = visible;
        DispatchUi(() => NativeOverflowVisibleChanged?.Invoke(visible));
    }

    public void ToggleStartMenu()
    {
        Task.Run(() => _bridge.ToggleStartMenu());
    }

    public void ClearActivityBadge()
    {
        if (!_hasActivityBadge) return;
        _hasActivityBadge = false;
        DispatchUi(() => ActivityBadgeChanged?.Invoke(false));
    }

    private void CheckPromotedBadgeSafe()
    {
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

    public void Dispose() => _badgeTimer.Dispose();
}
