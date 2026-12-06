using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;

namespace TaoView.Native;

public interface IAppBarHelper : IDisposable
{
    bool IsRegistered { get; }
    bool Register(nint hwnd, int heightPx, DisplayInfo display);
    bool UpdatePosition(int heightPx, DisplayInfo display);
    void Unregister();
}

public interface ITaskbarHelper
{
    bool IsHiddenByTaoView { get; }
    void BackupOriginalState(string backupFilePath);
    bool SetAutoHide(bool hide, string backupFilePath);
    void EnsureHiddenIfEnabled();
    void SetSilentSamplingGuard(bool active);
    void RestoreOriginalState(string backupFilePath);
}

public interface IDesktopIconsToggle
{
    bool IsHiddenByTaoView { get; }
    bool SetNativeDesktopIconsVisible(bool visible, string backupFilePath);
    void RestoreOriginalState(string backupFilePath);
}

public interface IIconExtractor
{
    ImageSource? ExtractIcon(string filePath, int preferredSize = 96);
    ImageSource? ExtractIconFromResource(string iconResource, int preferredSize = 128);
    ImageSource? ExtractAppUserModelIcon(string appUserModelId, int preferredSize = 128);
    string? GetAppUserModelDisplayName(string appUserModelId);
    ImageSource? ExtractShellFolderIcon(PinnedItemKind kind);
    ImageSource? ExtractFromWindow(
        nint hwnd,
        string? fallbackExePath = null,
        string? appUserModelId = null,
        string? relaunchIconResource = null,
        bool isStandaloneApp = false);
    ImageSource? ExtractWindowsSettingsIcon();
    double MeasureIconFillRatio(ImageSource? icon);
    (string? TargetPath, string? IconLocation)? ResolveShortcut(string lnkPath);
    (string? TargetPath, string? Arguments, string? IconLocation, string? AppUserModelId)? ResolveShortcutDetailed(string lnkPath);
    void InvalidateShellFolderIcon(PinnedItemKind kind);
    void SetIconPackResolver(Func<IconPackLookupRequest, IconPackResolvedIcon?>? resolver);
    void ClearCache();
}

public interface ITrayBridge
{
    void ToggleStartMenu();
    bool IsStartMenuWindow(nint hwnd);
    void PositionStartMenuAboveDock(nint startHwnd, DisplayInfo primaryDisplay, int dockBottomMarginDip);
    bool IsNativeOverflowVisible();
    IReadOnlyList<SystemTrayItem> EnumerateTrayItems(bool includeOverflow, DisplayInfo primaryDisplay);
    bool LeftClickTrayItem(string itemId, DisplayInfo primaryDisplay);
    bool TryActivateTrayIconForApp(Func<SystemTrayItem, bool> matcher, DisplayInfo primaryDisplay);
    bool RightClickTrayItem(string itemId, System.Windows.Point screenDip, DisplayInfo primaryDisplay);
    bool ToggleNativeOverflowFlyout(Rect anchorButtonScreenDip, DisplayInfo primaryDisplay);
    ulong ComputeTrayVisualHash();
}

public interface IWindowEnumerator
{
    IReadOnlyList<WindowItem> EnumerateVisibleWindows(IReadOnlyList<PinnedAppItem> pinnedApps);
    bool FocusWindow(nint hwnd);
    bool MinimizeWindow(nint hwnd);
    bool RestoreWindow(nint hwnd);
    bool CloseWindow(nint hwnd);
    bool IsWindowAliveAndVisible(nint hwnd);
    nint FindHiddenRestorableWindowForPids(IReadOnlyCollection<int> pids, IReadOnlyList<string> titleHints);
    bool RevealHiddenWindow(nint hwnd);
    bool IsForegroundFullscreen(DisplayInfo primary);
    bool IsAnyWindowMaximized(DisplayInfo primary);
    bool IsAnyWindowOverlappingRect(Rect dipRect, DisplayInfo primary, nint ignoreHwnd);
    Rect? GetWindowBoundsDip(nint hwnd, DisplayInfo primary);
    Rect? GetNormalWindowBoundsDip(nint hwnd, DisplayInfo primary);
    bool EnsureWindowBelowTopBar(nint hwnd, DisplayInfo primary, int topBarHeightPx);
    int EnsureAllVisibleWindowsBelowTopBar(DisplayInfo primary, int topBarHeightPx);
    (string Title, string ProcessName, nint Hwnd) GetForegroundWindowInfo();
}

public interface IDesktopLayerHelper : IDisposable
{
    void AttachToDesktopLayer(Window window);
    void SendToDesktopBottom(nint hwnd);
    void Detach();
}

public interface IWorkerWHelper : IDisposable
{
    bool IsAttached { get; }
    string AttachedMode { get; }
    bool AttachWallpaperWindow(nint wallpaperHwnd, DisplayInfo display);
    void UpdateBounds(DisplayInfo display);
    void Detach();
}

public interface ISystemAnimationHelper
{
    bool IsOverridden { get; }
    void BackupAndDisableMinimizeAnimation(string backupFilePath);
    void RestoreMinimizeAnimation(string backupFilePath);
}

public interface IWindowCaptureHelper : IDisposable
{
    BitmapSource? CaptureWindow(nint hwnd);
    BitmapSource? GetOrCaptureSnapshot(nint hwnd);
    BitmapSource? TryGetCachedSnapshot(nint hwnd, TimeSpan maxAge);
    void CaptureAndCacheForeground(nint hwnd);
    void ClearCache();
}

public interface IWinEventMonitor : IDisposable
{
    event Action<nint>? ForegroundChanged;
    event Action<nint>? WindowShown;
    event Action<nint>? WindowMoveSizeEnded;
    event Action<nint>? WindowMinimizeStarting;
    event Action<nint>? WindowMinimizeEnded;
    void Start();
    void Stop();
}

public interface ISystemMetricsCollector
{
    SystemMetrics Collect(string activeTitle, string activeProcess, nint activeHwnd);
    void SetVolume(int percent);
    void ToggleMute();
    void ToggleIme();
    int TrimProcessWorkingSets();
    void InvalidateDiskCache();
}
