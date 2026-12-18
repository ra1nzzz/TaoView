using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Enumerates visible taskbar windows with indexed pin matching, pooled character buffers,
/// per-pass PID image caching, and cross-frame HWND identity caching to avoid redundant COM/icon probes.
/// </summary>
public sealed class WindowEnumerator : IWindowEnumerator
{
    private static readonly HashSet<string> IgnoredClasses = new(WindowEnumerationInterop.IgnoredClassesArray, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "TaoView", "TextInputHost", "SearchHost", "StartMenuExperienceHost",
        "ShellExperienceHost", "LockApp", "SystemSettingsBroker", "WidgetService", "Widgets"
    };

    private static readonly HashSet<string> RemoteDesktopClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "TscShellContainerClass", "BBarWindowClass", "IHWindowClass", "OPContainerClass"
    };

    private static readonly HashSet<string> RemoteDesktopProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "mstsc", "msrdc", "msrdcw", "ToDesk", "SunloginClient", "RustDesk", "Parsec", "Moonlight"
    };

    private sealed class CachedWindowMeta
    {
        public required uint Pid { get; init; }
        public required string ExePath { get; init; }
        public required string ProcessName { get; init; }
        public required WindowAppIdentity Identity { get; init; }
        public string? AppDisplayName { get; init; }
        public ImageSource? Icon { get; set; }
        public double IconFillRatio { get; set; }
        public long LastSeenGeneration { get; set; }
    }

    private readonly IIconExtractor _iconExtractor;
    private readonly int _selfPid = Environment.ProcessId;
    private readonly object _metaCacheLock = new();
    private readonly Dictionary<nint, CachedWindowMeta> _windowMetaCache = new();
    private long _enumerationGeneration;

    private IReadOnlyList<PinnedAppItem>? _cachedPinsRef;
    private int _cachedPinsCount;
    private WindowPinIndex _cachedPinIndex = WindowPinIndex.Empty;

    public WindowEnumerator(IIconExtractor iconExtractor) => _iconExtractor = iconExtractor;

    internal void InvalidateMetadataCache()
    {
        lock (_metaCacheLock) _windowMetaCache.Clear();
    }

    public IReadOnlyList<WindowItem> EnumerateVisibleWindows(IReadOnlyList<PinnedAppItem> pinnedApps)
    {
        var pinIndex = GetOrBuildPinIndex(pinnedApps);
        var results = new List<WindowItem>(24);
        var pidCache = new Dictionary<uint, (string ExePath, string ProcName)>(24);
        nint foreground = WindowEnumerationInterop.GetForegroundWindow();
        long gen = Interlocked.Increment(ref _enumerationGeneration);

        char[] classBuf = ArrayPool<char>.Shared.Rent(128);
        char[] titleBuf = ArrayPool<char>.Shared.Rent(512);
        char[] pathBuf = ArrayPool<char>.Shared.Rent(520);

        try
        {
            WindowEnumerationInterop.EnumWindows((hwnd, _) =>
            {
                if (!WindowEnumerationInterop.IsTaskbarCandidate(hwnd, classBuf)) return true;

                WindowEnumerationInterop.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == _selfPid) return true;

                int titleLen = WindowEnumerationInterop.ReadWindowTitleInto(hwnd, titleBuf);
                if (titleLen <= 0 || WindowEnumerationInterop.IsBlankSpan(titleBuf.AsSpan(0, titleLen)))
                    return true;

                string title = titleLen >= titleBuf.Length - 1
                    ? WindowEnumerationInterop.GetWindowTitle(hwnd)
                    : new string(titleBuf, 0, titleLen);
                if (string.IsNullOrWhiteSpace(title)) return true;

                CachedWindowMeta? meta = ResolveWindowMeta(hwnd, pid, gen, pidCache, pathBuf);
                if (meta is null) return true;

                string? matchedPinnedId = pinIndex.FindFirstMatchingPinId(
                    meta.ProcessName, meta.ExePath,
                    meta.Identity.AppUserModelId, meta.Identity.RelaunchCommand,
                    meta.Identity.IsStandaloneApp);

                results.Add(new WindowItem
                {
                    Hwnd = hwnd,
                    ProcessId = (int)pid,
                    Title = title,
                    ProcessName = meta.ProcessName,
                    ExecutablePath = meta.ExePath,
                    AppUserModelId = meta.Identity.AppUserModelId,
                    AppDisplayName = meta.AppDisplayName,
                    RelaunchCommand = meta.Identity.RelaunchCommand,
                    RelaunchIconResource = meta.Identity.RelaunchIconResource,
                    IsStandaloneApp = meta.Identity.IsStandaloneApp,
                    AppGroupKey = meta.Identity.AppGroupKey,
                    Icon = meta.Icon,
                    IconFillRatio = meta.IconFillRatio,
                    IsMinimized = WindowEnumerationInterop.IsIconic(hwnd),
                    IsMaximized = WindowEnumerationInterop.IsZoomed(hwnd),
                    IsActive = hwnd == foreground,
                    IsPinned = matchedPinnedId is not null,
                    PinnedId = matchedPinnedId
                });
                return true;
            }, 0);

            PruneStaleMetadata(gen);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(classBuf);
            ArrayPool<char>.Shared.Return(titleBuf);
            ArrayPool<char>.Shared.Return(pathBuf);
        }

        return results;
    }

    private CachedWindowMeta? ResolveWindowMeta(
        nint hwnd,
        uint pid,
        long gen,
        Dictionary<uint, (string ExePath, string ProcName)> pidCache,
        char[] pathBuf)
    {
        CachedWindowMeta? cachedMeta = null;
        lock (_metaCacheLock)
        {
            if (_windowMetaCache.TryGetValue(hwnd, out var existing) && existing.Pid == pid)
            {
                existing.LastSeenGeneration = gen;
                cachedMeta = existing;
            }
        }

        if (cachedMeta is not null)
        {
            if (IgnoredProcesses.Contains(cachedMeta.ProcessName)) return null;
            if (cachedMeta.Icon is null)
            {
                var icon = _iconExtractor.ExtractFromWindow(
                    hwnd, cachedMeta.ExePath, cachedMeta.Identity.AppUserModelId,
                    cachedMeta.Identity.RelaunchIconResource, cachedMeta.Identity.IsStandaloneApp);
                cachedMeta.Icon = icon;
                cachedMeta.IconFillRatio = _iconExtractor.MeasureIconFillRatio(icon);
            }
            return cachedMeta;
        }

        if (!pidCache.TryGetValue(pid, out var procInfo))
        {
            string exe = WindowEnumerationInterop.GetProcessExePath(pid, pathBuf);
            string proc = !string.IsNullOrEmpty(exe)
                ? Path.GetFileNameWithoutExtension(exe)
                : WindowEnumerationInterop.TryGetProcessName((int)pid);
            procInfo = (exe, proc);
            pidCache[pid] = procInfo;
        }

        if (IgnoredProcesses.Contains(procInfo.ProcName)) return null;

        var identity = WindowIdentityHelper.ReadWindowIdentity(hwnd, procInfo.ProcName, procInfo.ExePath);
        string? appDisplayName = identity.RelaunchDisplayName;
        if (string.IsNullOrWhiteSpace(appDisplayName) &&
            identity.IsStandaloneApp &&
            !string.IsNullOrEmpty(identity.AppUserModelId))
        {
            appDisplayName = _iconExtractor.GetAppUserModelDisplayName(identity.AppUserModelId);
        }

        var winIcon = _iconExtractor.ExtractFromWindow(
            hwnd, procInfo.ExePath, identity.AppUserModelId,
            identity.RelaunchIconResource, identity.IsStandaloneApp);
        var meta = new CachedWindowMeta
        {
            Pid = pid,
            ExePath = procInfo.ExePath,
            ProcessName = procInfo.ProcName,
            Identity = identity,
            AppDisplayName = appDisplayName,
            Icon = winIcon,
            IconFillRatio = _iconExtractor.MeasureIconFillRatio(winIcon),
            LastSeenGeneration = gen
        };

        lock (_metaCacheLock) _windowMetaCache[hwnd] = meta;
        return meta;
    }

    private WindowPinIndex GetOrBuildPinIndex(IReadOnlyList<PinnedAppItem>? pinnedApps)
    {
        if (pinnedApps is null || pinnedApps.Count == 0) return WindowPinIndex.Empty;
        lock (_metaCacheLock)
        {
            if (ReferenceEquals(_cachedPinsRef, pinnedApps) && _cachedPinsCount == pinnedApps.Count)
                return _cachedPinIndex;
        }
        var built = WindowPinIndex.Build(pinnedApps);
        lock (_metaCacheLock)
        {
            _cachedPinsRef = pinnedApps;
            _cachedPinsCount = pinnedApps.Count;
            _cachedPinIndex = built;
        }
        return built;
    }

    private void PruneStaleMetadata(long currentGen)
    {
        lock (_metaCacheLock)
        {
            if (_windowMetaCache.Count == 0) return;
            List<nint>? stale = null;
            foreach (var kv in _windowMetaCache)
                if (kv.Value.LastSeenGeneration != currentGen) (stale ??= new List<nint>(8)).Add(kv.Key);
            if (stale is not null)
                for (int i = 0; i < stale.Count; i++) _windowMetaCache.Remove(stale[i]);
        }
    }

    public bool FocusWindow(nint hwnd)
    {
        if (hwnd == 0 || !WindowEnumerationInterop.IsWindow(hwnd)) return false;
        if (WindowEnumerationInterop.IsIconic(hwnd))
            WindowEnumerationInterop.ShowWindowAsync(hwnd, Win32Constants.SW_RESTORE);
        return WindowEnumerationInterop.SetForegroundWindow(hwnd);
    }

    public bool MinimizeWindow(nint hwnd) =>
        hwnd != 0 && WindowEnumerationInterop.IsWindow(hwnd) &&
        WindowEnumerationInterop.ShowWindowAsync(hwnd, Win32Constants.SW_MINIMIZE);

    public bool RestoreWindow(nint hwnd)
    {
        if (hwnd == 0 || !WindowEnumerationInterop.IsWindow(hwnd)) return false;
        WindowEnumerationInterop.ShowWindowAsync(hwnd, Win32Constants.SW_RESTORE);
        return WindowEnumerationInterop.SetForegroundWindow(hwnd);
    }

    public bool CloseWindow(nint hwnd) =>
        hwnd != 0 && WindowEnumerationInterop.IsWindow(hwnd) &&
        WindowEnumerationInterop.PostMessageW(hwnd, Win32Constants.WM_CLOSE, 0, 0);

    public bool IsWindowAliveAndVisible(nint hwnd) =>
        hwnd != 0 && WindowEnumerationInterop.IsWindow(hwnd) &&
        WindowEnumerationInterop.IsWindowVisible(hwnd);

    public nint FindHiddenRestorableWindowForPids(IReadOnlyCollection<int> pids, IReadOnlyList<string> titleHints) =>
        WindowEnumerationInterop.FindHiddenRestorableWindowForPids(pids, titleHints);

    public bool RevealHiddenWindow(nint hwnd)
    {
        if (hwnd == 0 || !WindowEnumerationInterop.IsWindow(hwnd)) return false;
        WindowEnumerationInterop.ShowWindow(hwnd, Win32Constants.SW_SHOW);
        if (WindowEnumerationInterop.IsIconic(hwnd))
            WindowEnumerationInterop.ShowWindow(hwnd, Win32Constants.SW_RESTORE);
        WindowEnumerationInterop.BringWindowToTop(hwnd);
        return WindowEnumerationInterop.SetForegroundWindow(hwnd);
    }

    public bool IsForegroundFullscreen(DisplayInfo primary)
    {
        nint fg = WindowEnumerationInterop.GetForegroundWindow();
        if (fg == 0 || !WindowEnumerationInterop.IsWindowVisible(fg)) return false;

        WindowEnumerationInterop.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _selfPid) return false;

        string cls = WindowEnumerationInterop.GetWindowClass(fg);
        if (IgnoredClasses.Contains(cls)) return false;
        if (!WindowEnumerationInterop.GetWindowRect(fg, out RECT rc)) return false;

        string exePath = WindowEnumerationInterop.GetProcessExePath(pid);
        string procName = !string.IsNullOrEmpty(exePath)
            ? Path.GetFileNameWithoutExtension(exePath)
            : WindowEnumerationInterop.TryGetProcessName((int)pid);
        long style = WindowEnumerationInterop.GetWindowLongPtrW(fg, Win32Constants.GWL_STYLE).ToInt64();
        return ShouldYieldTopBarForForeground(rc, primary.BoundsPx, cls, procName, style, WindowEnumerationInterop.IsZoomed(fg));
    }

    internal static bool ShouldYieldTopBarForForeground(
        RECT windowRectPx, Rect primaryBoundsPx, string? className,
        string? processName, long windowStyle, bool isZoomed)
    {
        const int tolerance = 2;
        if (windowRectPx.Left <= primaryBoundsPx.Left + tolerance &&
            windowRectPx.Top <= primaryBoundsPx.Top + tolerance &&
            windowRectPx.Right >= primaryBoundsPx.Right - tolerance &&
            windowRectPx.Bottom >= primaryBoundsPx.Bottom - tolerance)
            return true;

        bool isRemoteClass = !string.IsNullOrWhiteSpace(className) && RemoteDesktopClasses.Contains(className.Trim());
        bool isRemoteProc = !string.IsNullOrWhiteSpace(processName) && RemoteDesktopProcesses.Contains(processName.Trim());
        if (isRemoteClass || isRemoteProc)
        {
            if (string.Equals(className, "BBarWindowClass", StringComparison.OrdinalIgnoreCase))
                return true;

            bool touchesTop = windowRectPx.Top <= primaryBoundsPx.Top + 4;
            bool spansMostWidth = windowRectPx.Width >= primaryBoundsPx.Width * 0.94;
            bool spansMostHeight = windowRectPx.Height >= primaryBoundsPx.Height * 0.92;
            bool borderlessOrZoomed = isZoomed || (windowStyle & Win32Constants.WS_CAPTION) != Win32Constants.WS_CAPTION;
            if (touchesTop && spansMostWidth && spansMostHeight && borderlessOrZoomed)
                return true;
        }
        return false;
    }

    public bool IsAnyWindowMaximized(DisplayInfo primary)
    {
        bool found = false;
        char[] classBuf = ArrayPool<char>.Shared.Rent(128);
        try
        {
            WindowEnumerationInterop.EnumWindows((hwnd, _) =>
            {
                if (!WindowEnumerationInterop.IsTaskbarCandidate(hwnd, classBuf) ||
                    WindowEnumerationInterop.IsIconic(hwnd) ||
                    WindowEnumerationInterop.GetWindowTextLengthW(hwnd) <= 0) return true;
                WindowEnumerationInterop.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == _selfPid) return true;

                if (WindowEnumerationInterop.IsZoomed(hwnd) &&
                    WindowEnumerationInterop.GetWindowRect(hwnd, out RECT rc) &&
                    primary.BoundsPx.Contains((rc.Left + rc.Right) / 2.0, (rc.Top + rc.Bottom) / 2.0))
                {
                    found = true;
                    return false;
                }
                return true;
            }, 0);
        }
        finally { ArrayPool<char>.Shared.Return(classBuf); }
        return found;
    }

    public bool IsAnyWindowOverlappingRect(Rect dipRect, DisplayInfo primary, nint ignoreHwnd)
    {
        var pxRect = new Rect(
            dipRect.X * primary.DpiScaleX, dipRect.Y * primary.DpiScaleY,
            dipRect.Width * primary.DpiScaleX, dipRect.Height * primary.DpiScaleY);

        bool overlaps = false;
        char[] classBuf = ArrayPool<char>.Shared.Rent(128);
        try
        {
            WindowEnumerationInterop.EnumWindows((hwnd, _) =>
            {
                if (hwnd == ignoreHwnd ||
                    !WindowEnumerationInterop.IsTaskbarCandidate(hwnd, classBuf) ||
                    WindowEnumerationInterop.IsIconic(hwnd) ||
                    WindowEnumerationInterop.GetWindowTextLengthW(hwnd) <= 0) return true;
                WindowEnumerationInterop.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == _selfPid) return true;

                if (WindowEnumerationInterop.TryGetVisualBoundsPx(hwnd, out RECT rc) &&
                    new Rect(rc.Left, rc.Top, Math.Max(0, rc.Width), Math.Max(0, rc.Height)).IntersectsWith(pxRect))
                {
                    overlaps = true;
                    return false;
                }
                return true;
            }, 0);
        }
        finally { ArrayPool<char>.Shared.Return(classBuf); }
        return overlaps;
    }

    public Rect? GetWindowBoundsDip(nint hwnd, DisplayInfo primary)
    {
        if (hwnd == 0 || !WindowEnumerationInterop.IsWindow(hwnd) || WindowEnumerationInterop.IsIconic(hwnd)) return null;
        if (!WindowEnumerationInterop.TryGetVisualBoundsPx(hwnd, out RECT rc)) return null;
        if (rc.Width <= 0 || rc.Height <= 0 || rc.Left <= -16000 || rc.Top <= -16000) return null;
        return new Rect(
            rc.Left / primary.DpiScaleX, rc.Top / primary.DpiScaleY,
            rc.Width / primary.DpiScaleX, rc.Height / primary.DpiScaleY);
    }

    public Rect? GetNormalWindowBoundsDip(nint hwnd, DisplayInfo primary)
    {
        if (hwnd == 0 || !WindowEnumerationInterop.IsWindow(hwnd)) return null;
        if (!WindowEnumerationInterop.IsIconic(hwnd))
        {
            var live = GetWindowBoundsDip(hwnd, primary);
            if (live.HasValue) return live;
        }

        var wp = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!WindowEnumerationInterop.GetWindowPlacement(hwnd, ref wp)) return null;
        if ((wp.flags & WindowEnumerationInterop.WPF_RESTORETOMAXIMIZED) != 0)
            return primary.WorkAreaDip;

        int w = wp.rcNormalPosition.Width;
        int h = wp.rcNormalPosition.Height;
        if (w <= 32 || h <= 32) return null;

        double leftPx = primary.WorkAreaPx.Left + wp.rcNormalPosition.Left;
        double topPx = primary.WorkAreaPx.Top + wp.rcNormalPosition.Top;
        return new Rect(
            leftPx / primary.DpiScaleX, topPx / primary.DpiScaleY,
            w / primary.DpiScaleX, h / primary.DpiScaleY);
    }

    public bool EnsureWindowBelowTopBar(nint hwnd, DisplayInfo primary, int topBarHeightPx)
    {
        if (hwnd == 0 || topBarHeightPx <= 0 ||
            !WindowEnumerationInterop.IsWindow(hwnd) ||
            !WindowEnumerationInterop.IsWindowVisible(hwnd) ||
            WindowEnumerationInterop.IsIconic(hwnd))
            return false;

        if ((WindowEnumerationInterop.GetAsyncKeyState(WindowEnumerationInterop.VK_LBUTTON) & 0x8000) != 0)
            return false;

        WindowEnumerationInterop.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == _selfPid) return false;

        string cls = WindowEnumerationInterop.GetWindowClass(hwnd);
        if (IgnoredClasses.Contains(cls) || string.Equals(cls, "BBarWindowClass", StringComparison.OrdinalIgnoreCase))
            return false;

        if (WindowEnumerationInterop.DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        long exStyle = WindowEnumerationInterop.GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
        if ((exStyle & Win32Constants.WS_EX_TOOLWINDOW) != 0) return false;

        long style = WindowEnumerationInterop.GetWindowLongPtrW(hwnd, Win32Constants.GWL_STYLE).ToInt64();
        if ((style & Win32Constants.WS_CHILD) != 0) return false;

        bool hasCaption = (style & Win32Constants.WS_CAPTION) == Win32Constants.WS_CAPTION;
        bool hasFrame = (style & Win32Constants.WS_THICKFRAME) != 0 && (style & Win32Constants.WS_SYSMENU) != 0;
        if (!hasCaption && !hasFrame) return false;

        if (!WindowEnumerationInterop.GetWindowRect(hwnd, out RECT winRect) || winRect.Width < 120 || winRect.Height < 60)
            return false;

        string exePath = WindowEnumerationInterop.GetProcessExePath(pid);
        string procName = !string.IsNullOrEmpty(exePath)
            ? Path.GetFileNameWithoutExtension(exePath)
            : WindowEnumerationInterop.TryGetProcessName((int)pid);

        bool isZoomed = WindowEnumerationInterop.IsZoomed(hwnd);
        if (isZoomed || ShouldYieldTopBarForForeground(winRect, primary.BoundsPx, cls, procName, style, isZoomed))
            return false;

        if (!WindowEnumerationInterop.TryGetVisualBoundsPx(hwnd, out RECT visualRect))
            visualRect = winRect;

        var clamped = ComputeClampedTopBarRect(winRect, visualRect, primary.BoundsPx, primary.WorkAreaPx, topBarHeightPx);
        if (!clamped.NeedsMove) return false;

        uint swpFlags = Win32Constants.SWP_NOZORDER | Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_NOOWNERZORDER;
        if (!clamped.NeedsResize) swpFlags |= Win32Constants.SWP_NOSIZE;
        return WindowEnumerationInterop.SetWindowPos(hwnd, 0, clamped.NewLeft, clamped.NewTop, clamped.NewWidth, clamped.NewHeight, swpFlags);
    }

    public int EnsureAllVisibleWindowsBelowTopBar(DisplayInfo primary, int topBarHeightPx)
    {
        if (topBarHeightPx <= 0) return 0;
        int adjusted = 0;
        WindowEnumerationInterop.EnumWindows((hwnd, _) =>
        {
            if (EnsureWindowBelowTopBar(hwnd, primary, topBarHeightPx)) adjusted++;
            return true;
        }, 0);
        return adjusted;
    }

    internal readonly record struct ClampedWindowMove(
        bool NeedsMove, bool NeedsResize, int NewLeft, int NewTop, int NewWidth, int NewHeight);

    internal static ClampedWindowMove ComputeClampedTopBarRect(
        RECT windowRectPx, RECT visualRectPx, Rect primaryBoundsPx, Rect primaryWorkAreaPx, int topBarHeightPx)
    {
        if (topBarHeightPx <= 0 || windowRectPx.Width <= 0 || windowRectPx.Height <= 0) return default;

        double centerX = (visualRectPx.Left + visualRectPx.Right) * 0.5;
        if (centerX < primaryBoundsPx.Left || centerX > primaryBoundsPx.Right) return default;

        int safeTopPx = (int)Math.Round(primaryBoundsPx.Top) + topBarHeightPx;
        int primaryBottomPx = (int)Math.Round(primaryBoundsPx.Bottom);
        if (visualRectPx.Bottom <= primaryBoundsPx.Top || visualRectPx.Top >= safeTopPx) return default;
        if (visualRectPx.Top < primaryBoundsPx.Top - 64) return default;

        int topInset = visualRectPx.Top - windowRectPx.Top;
        int newWinTop = safeTopPx - topInset;
        int newWinHeight = windowRectPx.Height;
        bool needsResize = false;

        int maxBottomPx = primaryWorkAreaPx.Bottom > safeTopPx + 100
            ? (int)Math.Round(primaryWorkAreaPx.Bottom)
            : primaryBottomPx;

        int bottomInset = windowRectPx.Bottom - visualRectPx.Bottom;
        if (safeTopPx + visualRectPx.Height > maxBottomPx)
        {
            int maxVisualHeight = Math.Max(160, maxBottomPx - safeTopPx);
            newWinHeight = maxVisualHeight + topInset + bottomInset;
            needsResize = newWinHeight != windowRectPx.Height;
        }

        return new ClampedWindowMove(
            newWinTop != windowRectPx.Top || needsResize,
            needsResize,
            windowRectPx.Left, newWinTop, windowRectPx.Width, newWinHeight);
    }

    public (string Title, string ProcessName, nint Hwnd) GetForegroundWindowInfo()
    {
        nint fg = WindowEnumerationInterop.GetForegroundWindow();
        if (fg == 0) return (string.Empty, string.Empty, 0);

        string cls = WindowEnumerationInterop.GetWindowClass(fg);
        if (IgnoredClasses.Contains(cls)) return ("桌面", "Explorer", fg);

        WindowEnumerationInterop.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _selfPid) return ("TaoView", "TaoView", fg);

        string title = WindowEnumerationInterop.GetWindowTitle(fg);
        string exe = WindowEnumerationInterop.GetProcessExePath(pid);
        string proc = !string.IsNullOrEmpty(exe)
            ? Path.GetFileNameWithoutExtension(exe)
            : WindowEnumerationInterop.TryGetProcessName((int)pid);
        return (title, proc, fg);
    }
}
