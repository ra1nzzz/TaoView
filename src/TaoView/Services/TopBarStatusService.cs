using System.Diagnostics;
using System.Net.NetworkInformation;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Event-driven, low-overhead TopBar hardware &amp; shell status service (#220):
/// - Network: reacts immediately to NetworkAddressChanged / NetworkAvailabilityChanged + 12s gentle refresh;
///   pure .NET NetworkInterface + wlanapi.dll P/Invoke (zero cmd/netsh/powershell).
/// - Bluetooth: pure bthprops.cpl + SetupAPI/Registry detection (distinguishes active, radio-off, and no-adapter).
/// - Brightness: on-demand DDC/CI (dxva2.dll) probe when Quick Panel opens; coalesced background slider writes.
/// - Notifications &amp; Quick Settings: native Win11 UIA / Win+N / Win+A flyout launch with zero taskbar flash.
/// </summary>
public sealed class TopBarStatusService : ITopBarStatusService, IDisposable
{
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
    private readonly System.Threading.Timer _pollTimer;
    private readonly object _brightnessLock = new();

    private TopBarStatusSnapshot _latest = new();
    private int _refreshing;
    private int _pendingBrightness = -1;
    private bool _brightnessWorkerActive;
    private bool _disposed;

    public TopBarStatusSnapshot Latest => _latest;
    public event Action<TopBarStatusSnapshot>? StatusUpdated;

    public TopBarStatusService(ITaskbarHelper taskbar)
    {
        _taskbar = taskbar;

        NetworkChange.NetworkAddressChanged += OnSystemNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnSystemNetworkAvailabilityChanged;

        // Initial warm-up after 400ms, then gentle 12s poll (~0.00% idle CPU)
        _pollTimer = new System.Threading.Timer(_ => _ = RefreshAsync(includeBrightness: false), null, 400, 12_000);
    }

    public Task<TopBarStatusSnapshot> RefreshAsync(bool includeBrightness = false, CancellationToken ct = default)
    {
        if (_disposed) return Task.FromResult(_latest);
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
            return Task.FromResult(_latest);

        return Task.Run(() =>
        {
            try
            {
                var net = TopBarHardwareHelper.CollectNetwork();
                var bt = TopBarHardwareHelper.CollectBluetooth();
                var notif = TopBarHardwareHelper.ReadNotificationBadge();
                var bright = includeBrightness
                    ? TopBarHardwareHelper.ProbePrimaryBrightness()
                    : _latest.Brightness;

                var snap = new TopBarStatusSnapshot
                {
                    Network = net,
                    Bluetooth = bt,
                    Brightness = bright,
                    Notifications = notif,
                    UpdatedAt = DateTime.Now
                };

                _latest = snap;
                DispatchUi(() => StatusUpdated?.Invoke(snap));
                return snap;
            }
            catch
            {
                return _latest;
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        }, ct);
    }

    public Task<TopBarBluetoothSnapshot> RefreshBluetoothAsync(CancellationToken ct = default)
    {
        if (_disposed) return Task.FromResult(_latest.Bluetooth);
        return Task.Run(() =>
        {
            var bt = TopBarHardwareHelper.CollectBluetooth();
            var snap = new TopBarStatusSnapshot
            {
                Network = _latest.Network,
                Bluetooth = bt,
                Brightness = _latest.Brightness,
                Notifications = _latest.Notifications,
                UpdatedAt = DateTime.Now
            };
            _latest = snap;
            DispatchUi(() => StatusUpdated?.Invoke(snap));
            return bt;
        }, ct);
    }

    public Task<bool> ToggleBluetoothRadioAsync(CancellationToken ct = default)
    {
        // Pure Win32 bthprops.cpl does not expose WinRT Radio power state mutation;
        // open Windows Bluetooth settings cleanly instead of presenting a broken toggle.
        OpenSettingsUri("ms-settings:bluetooth");
        return Task.FromResult(false);
    }

    public Task<TopBarBrightnessSnapshot> ProbeBrightnessAsync(CancellationToken ct = default)
    {
        if (_disposed) return Task.FromResult(_latest.Brightness);
        return Task.Run(() =>
        {
            var bright = TopBarHardwareHelper.ProbePrimaryBrightness();
            var snap = new TopBarStatusSnapshot
            {
                Network = _latest.Network,
                Bluetooth = _latest.Bluetooth,
                Brightness = bright,
                Notifications = _latest.Notifications,
                UpdatedAt = DateTime.Now
            };
            _latest = snap;
            DispatchUi(() => StatusUpdated?.Invoke(snap));
            return bright;
        }, ct);
    }

    public void SetBrightness(int percent)
    {
        if (_disposed) return;
        int clamped = Math.Clamp(percent, 0, 100);

        // Optimistically update cached percentage for instant slider feedback
        if (_latest.Brightness.IsSupported)
        {
            _latest = new TopBarStatusSnapshot
            {
                Network = _latest.Network,
                Bluetooth = _latest.Bluetooth,
                Brightness = new TopBarBrightnessSnapshot
                {
                    IsSupported = true,
                    Percent = clamped,
                    DisplayName = _latest.Brightness.DisplayName
                },
                Notifications = _latest.Notifications,
                UpdatedAt = DateTime.Now
            };
        }

        // Coalesce rapid DDC/CI slider drags onto a single latest-wins background loop
        bool shouldStart = false;
        lock (_brightnessLock)
        {
            _pendingBrightness = clamped;
            if (!_brightnessWorkerActive)
            {
                _brightnessWorkerActive = true;
                shouldStart = true;
            }
        }

        if (shouldStart)
        {
            _ = Task.Run(DrainBrightnessQueue);
        }
    }

    private void DrainBrightnessQueue()
    {
        while (!_disposed)
        {
            int next;
            lock (_brightnessLock)
            {
                if (_pendingBrightness < 0)
                {
                    _brightnessWorkerActive = false;
                    return;
                }
                next = _pendingBrightness;
                _pendingBrightness = -1;
            }

            TopBarHardwareHelper.TrySetPrimaryBrightness(next);
            Thread.Sleep(25);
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

    private void OnSystemNetworkChanged(object? sender, EventArgs e)
    {
        if (!_disposed) _ = RefreshAsync(includeBrightness: false);
    }

    private void OnSystemNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!_disposed) _ = RefreshAsync(includeBrightness: false);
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
        _pollTimer.Dispose();
    }
}
