using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed partial class WindowTrackerService : IWindowTrackerService, IDisposable
{
    private readonly IConfigService _config;
    private readonly IWindowEnumerator _enumerator;
    private readonly IIconExtractor _iconExtractor;
    private readonly IGenieService _genie;
    private readonly Action<SettingsTab> _openSettingsAction;
    private readonly ITrayBridge? _trayBridge;
    private readonly Func<DisplayInfo>? _primaryDisplayProvider;
    private readonly Func<string, string?, bool>? _capabilityLauncher;
    private readonly Func<string, string, IReadOnlyDictionary<string, string>?, bool>? _capabilityActionInvoker;
    private readonly WindowRefreshCoordinator _coordinator;
    private readonly ConcurrentDictionary<string, byte> _inFlightPinActivations = new(StringComparer.OrdinalIgnoreCase);

    private volatile WindowSnapshotIndex _snapshot = WindowSnapshotIndex.Empty;
    private long _snapshotGeneration;
    private volatile bool _disposed;

    public IReadOnlyList<WindowItem> RunningWindows => _snapshot.Windows;
    public event Action<IReadOnlyList<WindowItem>>? WindowsChanged;

    public WindowTrackerService(
        IConfigService config,
        IWindowEnumerator enumerator,
        IIconExtractor iconExtractor,
        IGenieService genie,
        Action<SettingsTab> openSettingsAction,
        ITrayBridge? trayBridge = null,
        Func<DisplayInfo>? primaryDisplayProvider = null,
        Func<string, string?, bool>? capabilityLauncher = null,
        Func<string, string, IReadOnlyDictionary<string, string>?, bool>? capabilityActionInvoker = null)
    {
        _config = config;
        _enumerator = enumerator;
        _iconExtractor = iconExtractor;
        _genie = genie;
        _openSettingsAction = openSettingsAction;
        _trayBridge = trayBridge;
        _primaryDisplayProvider = primaryDisplayProvider;
        _capabilityLauncher = capabilityLauncher;
        _capabilityActionInvoker = capabilityActionInvoker;

        // Low-frequency 60s fallback reconciliation; WinEvents and actions drive immediate coalesced updates
        _coordinator = new WindowRefreshCoordinator(ExecuteRefreshPass, initialDelayMs: 200, reconcilePeriodMs: 60_000);
    }

    internal void NotifyWindowEvent(nint hwnd, WindowChangeReason reason)
    {
        if (_disposed) return;
        _coordinator.RequestCoalesced(hwnd, reason);
    }

    public void RefreshNow(bool force)
    {
        if (_disposed) return;
        if (force && _enumerator is WindowEnumerator concreteEnum)
        {
            concreteEnum.InvalidateMetadataCache();
        }
        _coordinator.ExecuteNow(force, force ? WindowChangeReason.ForceFull : WindowChangeReason.None);
    }

    public void RefreshNow()
    {
        if (_disposed) return;
        _coordinator.ExecuteNow(force: false);
    }

    private void ExecuteRefreshPass(bool force, WindowChangeReason reason)
    {
        if (_disposed) return;

        var list = _enumerator.EnumerateVisibleWindows(_config.Current.Dock.PinnedApps);
        var current = _snapshot;

        if (!force && current.HasSameFingerprint(list))
        {
            return;
        }

        long gen = Interlocked.Increment(ref _snapshotGeneration);
        var next = WindowSnapshotIndex.Build(list, gen);
        _snapshot = next;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => WindowsChanged?.Invoke(next.Windows));
        }
        else
        {
            WindowsChanged?.Invoke(next.Windows);
        }
    }

    private static string BuildFingerprint(IReadOnlyList<WindowItem> list) =>
        WindowSnapshotIndex.BuildFingerprintCached(list);

    public bool IsWindowAliveAndVisible(nint hwnd) => _enumerator.IsWindowAliveAndVisible(hwnd);

    public PinnedAppItem? PickApplicationExecutable()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要固定到 TaoView Dock 的应用程序",
            Filter = "应用程序与快捷方式 (*.exe;*.lnk)|*.exe;*.lnk|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };

        if (dlg.ShowDialog() != true) return null;

        string path = dlg.FileName;
        string name = Path.GetFileNameWithoutExtension(path);
        string exePath = path;
        string? arguments = null;
        string? iconPath = null;
        string? aumid = null;

        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var shortcut = _iconExtractor.ResolveShortcutDetailed(path);
            if (shortcut is not null)
            {
                if (!string.IsNullOrWhiteSpace(shortcut.Value.AppUserModelId))
                    aumid = shortcut.Value.AppUserModelId;
                if (!string.IsNullOrWhiteSpace(shortcut.Value.TargetPath))
                    exePath = shortcut.Value.TargetPath;
                if (!string.IsNullOrWhiteSpace(shortcut.Value.Arguments))
                    arguments = shortcut.Value.Arguments;
                if (!string.IsNullOrWhiteSpace(shortcut.Value.IconLocation))
                    iconPath = shortcut.Value.IconLocation;
            }
        }

        return new PinnedAppItem
        {
            Id = "pin-" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            ExecutablePath = exePath,
            Arguments = arguments,
            IconPath = iconPath,
            AppUserModelId = aumid,
            Kind = PinnedItemKind.App
        };
    }

    public ImageSource? GetIconForPath(string path, int preferredSize = 128)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Equals("ms-settings:", StringComparison.OrdinalIgnoreCase))
            return _iconExtractor.ExtractWindowsSettingsIcon();
        if (path.Equals("shell:MyComputerFolder", StringComparison.OrdinalIgnoreCase))
            return _iconExtractor.ExtractShellFolderIcon(PinnedItemKind.ThisPC);
        if (path.Equals("shell:RecycleBinFolder", StringComparison.OrdinalIgnoreCase))
            return _iconExtractor.ExtractShellFolderIcon(PinnedItemKind.RecycleBin);

        int capped = Math.Clamp(preferredSize, 32, 128);
        const string appsFolderPrefix = "shell:AppsFolder\\";
        if (path.StartsWith(appsFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string aumid = path[appsFolderPrefix.Length..].Trim();
            if (!string.IsNullOrEmpty(aumid))
                return _iconExtractor.ExtractAppUserModelIcon(aumid, capped);
        }

        if (path.Contains(',') ||
            path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            var resIcon = _iconExtractor.ExtractIconFromResource(path, capped);
            if (resIcon is not null) return resIcon;
        }

        return _iconExtractor.ExtractIcon(path, capped);
    }

    public ImageSource? GetWindowsSettingsIcon() => _iconExtractor.ExtractWindowsSettingsIcon();

    public void InvalidateShellIcon(PinnedItemKind kind) => _iconExtractor.InvalidateShellFolderIcon(kind);

    public double MeasureIconFillRatio(ImageSource? icon) => _iconExtractor.MeasureIconFillRatio(icon);

    public bool NeedsOpticalBackplate(ImageSource? icon) => _iconExtractor.MeasureIconFillRatio(icon) < 0.72;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _coordinator.Dispose();
    }
}
