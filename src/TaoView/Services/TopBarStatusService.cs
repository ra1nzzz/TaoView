using System.Diagnostics;
using System.Net.NetworkInformation;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Event-driven, low-overhead TopBar hardware &amp; shell status service (#220):
/// - Network: reacts immediately to NetworkAddressChanged / NetworkAvailabilityChanged independently.
/// - Bluetooth &amp; Notifications: demand-gated via RuntimeScheduler + RuntimeActivityState (0 wakeups when hidden/locked/fullscreen).
/// - Brightness: on-demand DDC/CI probe + latest-wins scheduled writes via RuntimeScheduler (zero sleep loops).
/// </summary>
public sealed class TopBarStatusService : ITopBarStatusService, IDisposable
{
    private const string KeyPoll = "topbar.status.poll";
    private const string KeyNetDebounce = "topbar.status.net";
    private const string KeyBrightnessApply = "topbar.status.brightness";

    private static readonly HashSet<string> AllowedShellUris = new(StringComparer.OrdinalIgnoreCase)
    {
        "ms-settings:",
        "ms-settings:network",
        "ms-settings:network-wifi",
        "ms-settings:network-ethernet",
        "ms-settings:network-proxy",
        "ms-settings:bluetooth",
        "ms-settings:connecteddevices",
        "ms-settings:notifications",
        "ms-settings:quiethours",
        "ms-settings:display",
        "ms-settings:sound",
        "ms-settings-connectabledevices:devicediscovery",
        "ms-availablenetworks:",
        "ms-screenclip:"
    };

    private readonly ITaskbarHelper _taskbar;
    private readonly IConfigService? _config;
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly RuntimeActivityState? _activityState;
    private readonly object _snapshotLock = new();

    private TopBarStatusSnapshot _latest = new();
    private int _refreshing;
    private int _pendingBrightness = -1;
    private bool _disposed;

    public TopBarStatusSnapshot Latest => Volatile.Read(ref _latest);
    public event Action<TopBarStatusSnapshot>? StatusUpdated;

    public TopBarStatusService(ITaskbarHelper taskbar)
        : this(taskbar, null, null, null)
    {
    }

    internal TopBarStatusService(
        ITaskbarHelper taskbar,
        IConfigService? config,
        RuntimeScheduler? scheduler,
        RuntimeActivityState? activityState)
    {
        _taskbar = taskbar;
        _config = config;
        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        _activityState = activityState;

        NetworkChange.NetworkAddressChanged += OnSystemNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnSystemNetworkAvailabilityChanged;
        if (_config is not null) _config.ConfigChanged += OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged += OnActivityStateChanged;

        SyncPollingSchedule(initialDelayMs: 450);
    }

    public Task<TopBarStatusSnapshot> RefreshAsync(bool includeBrightness = false, CancellationToken ct = default)
    {
        if (_disposed || ct.IsCancellationRequested) return Task.FromResult(Latest);
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
            return Task.FromResult(Latest);

        return Task.Run(() =>
        {
            try
            {
                if (_disposed || ct.IsCancellationRequested) return Latest;
                var net = TopBarHardwareHelper.CollectNetwork();
                var bt = TopBarHardwareHelper.CollectBluetooth();
                var notif = TopBarHardwareHelper.ReadNotificationBadge();
                var bright = includeBrightness
                    ? TopBarHardwareHelper.ProbePrimaryBrightness()
                    : Latest.Brightness;

                return PublishSnapshot(net, bt, bright, notif);
            }
            catch
            {
                return Latest;
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        });
    }

    public Task<TopBarBluetoothSnapshot> RefreshBluetoothAsync(CancellationToken ct = default)
    {
        if (_disposed || ct.IsCancellationRequested) return Task.FromResult(Latest.Bluetooth);
        return Task.Run(() =>
        {
            var bt = TopBarHardwareHelper.CollectBluetooth();
            var cur = Latest;
            PublishSnapshot(cur.Network, bt, cur.Brightness, cur.Notifications);
            return bt;
        }, ct);
    }

    public Task<bool> ToggleBluetoothRadioAsync(CancellationToken ct = default)
    {
        OpenSettingsUri("ms-settings:bluetooth");
        return Task.FromResult(false);
    }

    public Task<TopBarBrightnessSnapshot> ProbeBrightnessAsync(CancellationToken ct = default)
    {
        if (_disposed || ct.IsCancellationRequested) return Task.FromResult(Latest.Brightness);
        return Task.Run(() =>
        {
            var bright = TopBarHardwareHelper.ProbePrimaryBrightness();
            var cur = Latest;
            PublishSnapshot(cur.Network, cur.Bluetooth, bright, cur.Notifications);
            return bright;
        }, ct);
    }

    public void SetBrightness(int percent)
    {
        if (_disposed) return;
        int clamped = Math.Clamp(percent, 0, 100);

        var cur = Latest;
        if (cur.Brightness.IsSupported)
        {
            var optimistic = new TopBarBrightnessSnapshot
            {
                IsSupported = true,
                Percent = clamped,
                DisplayName = cur.Brightness.DisplayName
            };
            PublishSnapshot(cur.Network, cur.Bluetooth, optimistic, cur.Notifications, notifyUi: false);
        }

        Interlocked.Exchange(ref _pendingBrightness, clamped);
        _scheduler.ScheduleDebounce(
            KeyBrightnessApply,
            TimeSpan.FromMilliseconds(25),
            ApplyPendingBrightness,
            RuntimeWorkClass.Interactive,
            maxWait: TimeSpan.FromMilliseconds(60));
    }

    private void ApplyPendingBrightness(CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested) return;
        int target = Interlocked.Exchange(ref _pendingBrightness, -1);
        if (target < 0) return;

        TopBarHardwareHelper.TrySetPrimaryBrightness(target);

        if (!_disposed && Volatile.Read(ref _pendingBrightness) >= 0)
        {
            _scheduler.ScheduleOnce(KeyBrightnessApply, TimeSpan.FromMilliseconds(25), ApplyPendingBrightness, RuntimeWorkClass.Interactive);
        }
    }

    public void OpenNotificationCenter() => TopBarHardwareHelper.InvokeNativeSystemFlyout(_taskbar, isQuickSettings: false);
    public void OpenQuickSettings() => TopBarHardwareHelper.InvokeNativeSystemFlyout(_taskbar, isQuickSettings: true);
    public void OpenAvailableNetworks() => OpenSettingsUri("ms-availablenetworks:");
    public void OpenScreenClip() => OpenSettingsUri("ms-screenclip:");
    public void LockScreen() => TopBarHardwareHelper.LockCurrentWorkstation();

    public void OpenSettingsUri(string msSettingsUri)
    {
        if (!IsAllowedShellUri(msSettingsUri)) return;
        try
        {
            Process.Start(new ProcessStartInfo(msSettingsUri.Trim()) { UseShellExecute = true });
        }
        catch { }
    }

    internal static bool IsAllowedShellUri(string? uri) =>
        !string.IsNullOrWhiteSpace(uri) && AllowedShellUris.Contains(uri.Trim());

    private void OnConfigChanged(TaoViewConfig _) => SyncPollingSchedule();
    private void OnActivityStateChanged(RuntimeActivitySnapshot _) => SyncPollingSchedule();

    private void SyncPollingSchedule(int initialDelayMs = -1)
    {
        if (_disposed) return;

        var cfg = _config?.Current;
        bool topBarEnabled = cfg is null || (cfg.TopBar.Enabled &&
            (cfg.TopBar.ShowNetwork || cfg.TopBar.ShowBluetooth || cfg.TopBar.ShowNotifications || cfg.TopBar.ShowQuickPanel));
        var act = _activityState?.Current;
        bool suspended = act is not null && (act.IsSystemSuspended || act.IsSessionLocked || (act.IsFullscreenForeground && act.PauseOnFullscreen));

        if (!topBarEnabled || suspended)
        {
            _scheduler.Cancel(KeyPoll);
            return;
        }

        int periodMs = 15_000;
        int dueMs = initialDelayMs >= 0 ? initialDelayMs : periodMs;
        _scheduler.SchedulePeriodic(
            KeyPoll,
            TimeSpan.FromMilliseconds(dueMs),
            TimeSpan.FromMilliseconds(periodMs),
            ct => RefreshAsync(includeBrightness: false, ct),
            RuntimeWorkClass.BackgroundTelemetry);
    }

    private void OnSystemNetworkChanged(object? sender, EventArgs e) => ScheduleNetworkRefreshOnly();

    private void OnSystemNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => ScheduleNetworkRefreshOnly();

    private void ScheduleNetworkRefreshOnly()
    {
        if (_disposed) return;
        _scheduler.ScheduleDebounce(
            KeyNetDebounce,
            TimeSpan.FromMilliseconds(150),
            ct =>
            {
                if (_disposed || ct.IsCancellationRequested) return;
                try
                {
                    var net = TopBarHardwareHelper.CollectNetwork();
                    var cur = Latest;
                    PublishSnapshot(net, cur.Bluetooth, cur.Brightness, cur.Notifications);
                }
                catch { }
            },
            RuntimeWorkClass.Interactive,
            maxWait: TimeSpan.FromMilliseconds(500));
    }

    private TopBarStatusSnapshot PublishSnapshot(
        TopBarNetworkSnapshot net,
        TopBarBluetoothSnapshot bt,
        TopBarBrightnessSnapshot bright,
        TopBarNotificationSnapshot notif,
        bool notifyUi = true)
    {
        TopBarStatusSnapshot snap;
        lock (_snapshotLock)
        {
            snap = new TopBarStatusSnapshot
            {
                Network = net,
                Bluetooth = bt,
                Brightness = bright,
                Notifications = notif,
                UpdatedAt = DateTime.Now
            };
            Volatile.Write(ref _latest, snap);
        }
        if (notifyUi) DispatchUi(() => StatusUpdated?.Invoke(snap));
        return snap;
    }

    private static void DispatchUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnSystemNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnSystemNetworkAvailabilityChanged;
        if (_config is not null) _config.ConfigChanged -= OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged -= OnActivityStateChanged;
        _scheduler.Cancel(KeyPoll);
        _scheduler.Cancel(KeyNetDebounce);
        _scheduler.Cancel(KeyBrightnessApply);
        if (_ownsScheduler) _scheduler.Dispose();
    }
}
