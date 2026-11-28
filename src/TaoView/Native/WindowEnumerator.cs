using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Enumerates real visible taskbar windows (filtering cloaked UWP, tool windows, shell chrome, and TaoView itself),
/// extracts exe paths safely with PROCESS_QUERY_LIMITED_INFORMATION, and detects fullscreen/maximized/overlap states.
/// </summary>
public sealed class WindowEnumerator : IWindowEnumerator
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint GA_ROOTOWNER = 3;

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow",
        "TaskListThumbnailWnd", "NotifyIconOverflowWindow", "ForegroundStaging",
        "MultitaskingViewFrame", "Shell_InputSwitchTopLevelWindow"
    };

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

    private readonly IIconExtractor _iconExtractor;
    private readonly int _selfPid = Environment.ProcessId;

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern nint GetLastActivePopup(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const int VK_LBUTTON = 0x01;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint Msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    public WindowEnumerator(IIconExtractor iconExtractor)
    {
        _iconExtractor = iconExtractor;
    }

    public IReadOnlyList<WindowItem> EnumerateVisibleWindows(IReadOnlyList<PinnedAppItem> pinnedApps)
    {
        var results = new List<WindowItem>(24);
        nint foreground = GetForegroundWindow();

        EnumWindows((hwnd, _) =>
        {
            if (!IsTaskbarCandidate(hwnd)) return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == _selfPid) return true;

            string title = GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            string exePath = GetProcessExePath(pid);
            string procName = !string.IsNullOrEmpty(exePath)
                ? Path.GetFileNameWithoutExtension(exePath)
                : TryGetProcessName((int)pid);

            if (IgnoredProcesses.Contains(procName)) return true;

            var identity = WindowIdentityHelper.ReadWindowIdentity(hwnd, procName, exePath);

            // Resolve crisp app display name for standalone PWAs (cached per AUMID -> zero repeated COM overhead!)
            string? appDisplayName = identity.RelaunchDisplayName;
            if (string.IsNullOrWhiteSpace(appDisplayName) &&
                identity.IsStandaloneApp &&
                !string.IsNullOrEmpty(identity.AppUserModelId))
            {
                appDisplayName = _iconExtractor.GetAppUserModelDisplayName(identity.AppUserModelId);
            }

            var probeItem = new WindowItem
            {
                Hwnd = hwnd,
                ProcessId = (int)pid,
                Title = title,
                ProcessName = procName,
                ExecutablePath = exePath,
                AppUserModelId = identity.AppUserModelId,
                AppDisplayName = appDisplayName,
                RelaunchCommand = identity.RelaunchCommand,
                RelaunchIconResource = identity.RelaunchIconResource,
                IsStandaloneApp = identity.IsStandaloneApp,
                AppGroupKey = identity.AppGroupKey
            };

            string? matchedPinnedId = null;
            foreach (var pin in pinnedApps)
            {
                if (WindowIdentityHelper.IsPinnedAppMatch(pin, probeItem))
                {
                    matchedPinnedId = pin.Id;
                    break;
                }
            }

            var winIcon = _iconExtractor.ExtractFromWindow(
                hwnd,
                exePath,
                identity.AppUserModelId,
                identity.RelaunchIconResource,
                identity.IsStandaloneApp);

            results.Add(new WindowItem
            {
                Hwnd = hwnd,
                ProcessId = (int)pid,
                Title = title,
                ProcessName = procName,
                ExecutablePath = exePath,
                AppUserModelId = identity.AppUserModelId,
                AppDisplayName = appDisplayName,
                RelaunchCommand = identity.RelaunchCommand,
                RelaunchIconResource = identity.RelaunchIconResource,
                IsStandaloneApp = identity.IsStandaloneApp,
                AppGroupKey = identity.AppGroupKey,
                Icon = winIcon,
                IconFillRatio = _iconExtractor.MeasureIconFillRatio(winIcon),
                IsMinimized = IsIconic(hwnd),
                IsMaximized = IsZoomed(hwnd),
                IsActive = hwnd == foreground,
                IsPinned = matchedPinnedId is not null,
                PinnedId = matchedPinnedId
            });

            return true;
        }, 0);

        return results;
    }

    public bool FocusWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        if (IsIconic(hwnd))
        {
            ShowWindowAsync(hwnd, Win32Constants.SW_RESTORE);
        }
        return SetForegroundWindow(hwnd);
    }

    public bool MinimizeWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        return ShowWindowAsync(hwnd, Win32Constants.SW_MINIMIZE);
    }

    public bool RestoreWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        ShowWindowAsync(hwnd, Win32Constants.SW_RESTORE);
        return SetForegroundWindow(hwnd);
    }

    public bool CloseWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        return PostMessageW(hwnd, Win32Constants.WM_CLOSE, 0, 0);
    }

    public bool IsWindowAliveAndVisible(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        return IsWindowVisible(hwnd);
    }

    private static readonly HashSet<string> HiddenHelperClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "IME", "MSCTFIME UI", "Default IME", "GDI+ Hook Window Class",
        "OleMainThreadWndClass", "CicMarshalWndClass", "Chrome_MessageWindow",
        "TrayIconMessageWindow", "DummyDWMListenerWindow", "Qt5QWindowToolSaveBits",
        "Qt6QWindowToolSaveBits", "QToolTip", "tooltips_class32", "Static", "Button"
    };

    private static readonly HashSet<string> PreferredMainWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "WeChatMainWndForPC", "mmui::MainWindow", "Qt51514QWindowIcon",
        "TXGuiFoundation", "Chrome_WidgetWin_1"
    };

    public nint FindHiddenRestorableWindowForPids(IReadOnlyCollection<int> pids, IReadOnlyList<string> titleHints)
    {
        if (pids is null || pids.Count == 0) return 0;
        var pidSet = pids is HashSet<int> hs ? hs : new HashSet<int>(pids);

        nint bestHwnd = 0;
        int bestScore = int.MinValue;

        EnumWindows((hwnd, _) =>
        {
            if (IsWindowVisible(hwnd)) return true;

            GetWindowThreadProcessId(hwnd, out uint rawPid);
            int pid = unchecked((int)rawPid);
            if (!pidSet.Contains(pid)) return true;

            string cls = GetWindowClass(hwnd);
            if (string.IsNullOrEmpty(cls) || IgnoredClasses.Contains(cls) || HiddenHelperClasses.Contains(cls))
                return true;

            long style = GetWindowLongPtrW(hwnd, Win32Constants.GWL_STYLE).ToInt64();
            if ((style & 0x40000000L) != 0) return true; // WS_CHILD

            long exStyle = GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
            if ((exStyle & Win32Constants.WS_EX_TOOLWINDOW) != 0) return true;

            bool isAppWindow = (exStyle & Win32Constants.WS_EX_APPWINDOW) != 0;
            nint owner = GetWindow(hwnd, 4); // GW_OWNER
            if (!isAppWindow && owner != 0) return true;

            string title = GetWindowTitle(hwnd);
            bool hasTitle = !string.IsNullOrWhiteSpace(title);
            bool preferredClass = PreferredMainWindowClasses.Contains(cls);

            // Require realistic main-window bounds (check normal placement if currently iconic)
            int w = 0, h = 0;
            if (GetWindowRect(hwnd, out RECT rc) && rc.Width > 0 && rc.Height > 0 && !IsIconic(hwnd))
            {
                w = rc.Width;
                h = rc.Height;
            }
            else
            {
                var wp = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
                if (GetWindowPlacement(hwnd, ref wp))
                {
                    w = wp.rcNormalPosition.Width;
                    h = wp.rcNormalPosition.Height;
                }
            }

            if (w < 240 || h < 160) return true;
            if (!hasTitle && !preferredClass) return true;

            int score = Math.Min(w * h / 1000, 1000);
            if (preferredClass) score += 2000;
            if (isAppWindow) score += 400;
            if (hasTitle) score += 600;
            if (hasTitle && titleHints is not null)
            {
                foreach (string hint in titleHints)
                {
                    if (!string.IsNullOrWhiteSpace(hint) &&
                        title.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 1500;
                        break;
                    }
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestHwnd = hwnd;
            }
            return true;
        }, 0);

        return bestHwnd;
    }

    public bool RevealHiddenWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        ShowWindow(hwnd, Win32Constants.SW_SHOW);
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, Win32Constants.SW_RESTORE);
        }
        BringWindowToTop(hwnd);
        return SetForegroundWindow(hwnd);
    }

    public bool IsForegroundFullscreen(DisplayInfo primary)
    {
        nint fg = GetForegroundWindow();
        if (fg == 0 || !IsWindowVisible(fg)) return false;

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _selfPid) return false;

        string cls = GetWindowClass(fg);
        if (IgnoredClasses.Contains(cls)) return false;

        if (!GetWindowRect(fg, out RECT rc)) return false;

        string exePath = GetProcessExePath(pid);
        string procName = !string.IsNullOrEmpty(exePath)
            ? Path.GetFileNameWithoutExtension(exePath)
            : TryGetProcessName((int)pid);
        long style = GetWindowLongPtrW(fg, Win32Constants.GWL_STYLE).ToInt64();

        return ShouldYieldTopBarForForeground(rc, primary.BoundsPx, cls, procName, style, IsZoomed(fg));
    }

    /// <summary>
    /// Pure testable decision for whether TopBar/Dock should yield for a foreground fullscreen or
    /// Remote Desktop (mstsc / TscShellContainerClass) fullscreen container.
    /// </summary>
    internal static bool ShouldYieldTopBarForForeground(
        RECT windowRectPx,
        Rect primaryBoundsPx,
        string? className,
        string? processName,
        long windowStyle,
        bool isZoomed)
    {
        const int tolerance = 2;
        bool coversFullMonitor =
            windowRectPx.Left <= primaryBoundsPx.Left + tolerance &&
            windowRectPx.Top <= primaryBoundsPx.Top + tolerance &&
            windowRectPx.Right >= primaryBoundsPx.Right - tolerance &&
            windowRectPx.Bottom >= primaryBoundsPx.Bottom - tolerance;

        if (coversFullMonitor)
            return true;

        // Remote Desktop fullscreen connection bar / container (e.g. mstsc.exe BBarWindowClass or TscShellContainerClass)
        // pinned directly to the top edge of the primary monitor.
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
        EnumWindows((hwnd, _) =>
        {
            if (!IsTaskbarCandidate(hwnd) || IsIconic(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == _selfPid) return true;

            if (IsZoomed(hwnd))
            {
                if (GetWindowRect(hwnd, out RECT rc))
                {
                    // Verify window is on the primary monitor
                    double cx = (rc.Left + rc.Right) / 2.0;
                    double cy = (rc.Top + rc.Bottom) / 2.0;
                    if (primary.BoundsPx.Contains(cx, cy))
                    {
                        found = true;
                        return false;
                    }
                }
            }
            return true;
        }, 0);
        return found;
    }

    public bool IsAnyWindowOverlappingRect(Rect dipRect, DisplayInfo primary, nint ignoreHwnd)
    {
        var pxRect = new Rect(
            dipRect.X * primary.DpiScaleX,
            dipRect.Y * primary.DpiScaleY,
            dipRect.Width * primary.DpiScaleX,
            dipRect.Height * primary.DpiScaleY);

        bool overlaps = false;
        EnumWindows((hwnd, _) =>
        {
            if (hwnd == ignoreHwnd || !IsTaskbarCandidate(hwnd) || IsIconic(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == _selfPid) return true;

            if (TryGetVisualBoundsPx(hwnd, out RECT rc))
            {
                var winRect = new Rect(rc.Left, rc.Top, Math.Max(0, rc.Width), Math.Max(0, rc.Height));
                if (winRect.IntersectsWith(pxRect))
                {
                    overlaps = true;
                    return false;
                }
            }
            return true;
        }, 0);

        return overlaps;
    }

    public Rect? GetWindowBoundsDip(nint hwnd, DisplayInfo primary)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd)) return null;
        if (!TryGetVisualBoundsPx(hwnd, out RECT rc)) return null;
        if (rc.Width <= 0 || rc.Height <= 0 || rc.Left <= -16000 || rc.Top <= -16000) return null;

        return new Rect(
            rc.Left / primary.DpiScaleX,
            rc.Top / primary.DpiScaleY,
            rc.Width / primary.DpiScaleX,
            rc.Height / primary.DpiScaleY);
    }

    public Rect? GetNormalWindowBoundsDip(nint hwnd, DisplayInfo primary)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return null;

        // If currently visible and not minimized, prefer exact DWM visual bounds
        if (!IsIconic(hwnd))
        {
            var live = GetWindowBoundsDip(hwnd, primary);
            if (live.HasValue) return live;
        }

        var wp = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hwnd, ref wp)) return null;

        // If window will restore maximized (WPF_RESTORETOMAXIMIZED = 0x0002), use primary work area
        const uint WPF_RESTORETOMAXIMIZED = 0x0002;
        if ((wp.flags & WPF_RESTORETOMAXIMIZED) != 0)
        {
            return primary.WorkAreaDip;
        }

        // rcNormalPosition is in workspace coordinates (offset by primary WorkArea origin)
        int w = wp.rcNormalPosition.Width;
        int h = wp.rcNormalPosition.Height;
        if (w <= 32 || h <= 32) return null;

        double leftPx = primary.WorkAreaPx.Left + wp.rcNormalPosition.Left;
        double topPx = primary.WorkAreaPx.Top + wp.rcNormalPosition.Top;
        return new Rect(
            leftPx / primary.DpiScaleX,
            topPx / primary.DpiScaleY,
            w / primary.DpiScaleX,
            h / primary.DpiScaleY);
    }

    public bool EnsureWindowBelowTopBar(nint hwnd, DisplayInfo primary, int topBarHeightPx)
    {
        if (hwnd == 0 || topBarHeightPx <= 0 || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;

        // Never fight an active user mouse drag
        if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0)
            return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == _selfPid) return false;

        string cls = GetWindowClass(hwnd);
        if (IgnoredClasses.Contains(cls) || string.Equals(cls, "BBarWindowClass", StringComparison.OrdinalIgnoreCase))
            return false;

        if (DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        long exStyle = GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
        if ((exStyle & Win32Constants.WS_EX_TOOLWINDOW) != 0) return false;

        long style = GetWindowLongPtrW(hwnd, Win32Constants.GWL_STYLE).ToInt64();
        if ((style & Win32Constants.WS_CHILD) != 0) return false;

        // Only guard real app windows with titlebar/frame chrome (skip transient popups/menus/splash overlays)
        bool hasCaption = (style & Win32Constants.WS_CAPTION) == Win32Constants.WS_CAPTION;
        bool hasFrame = (style & Win32Constants.WS_THICKFRAME) != 0 && (style & Win32Constants.WS_SYSMENU) != 0;
        if (!hasCaption && !hasFrame) return false;

        // Skip fullscreen windows (TopBar yields for those instead!)
        if (!GetWindowRect(hwnd, out RECT winRect)) return false;
        if (winRect.Width < 120 || winRect.Height < 60) return false;

        string exePath = GetProcessExePath(pid);
        string procName = !string.IsNullOrEmpty(exePath)
            ? Path.GetFileNameWithoutExtension(exePath)
            : TryGetProcessName((int)pid);

        bool isZoomed = IsZoomed(hwnd);
        if (ShouldYieldTopBarForForeground(winRect, primary.BoundsPx, cls, procName, style, isZoomed))
            return false;

        // Don't tamper with normal maximized windows (AppBar WorkArea governs those)
        if (isZoomed) return false;

        if (!TryGetVisualBoundsPx(hwnd, out RECT visualRect))
            visualRect = winRect;

        var clamped = ComputeClampedTopBarRect(winRect, visualRect, primary.BoundsPx, primary.WorkAreaPx, topBarHeightPx);
        if (!clamped.NeedsMove) return false;

        uint swpFlags = Win32Constants.SWP_NOZORDER | Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_NOOWNERZORDER;
        if (!clamped.NeedsResize)
            swpFlags |= Win32Constants.SWP_NOSIZE;

        return SetWindowPos(hwnd, 0, clamped.NewLeft, clamped.NewTop, clamped.NewWidth, clamped.NewHeight, swpFlags);
    }

    public int EnsureAllVisibleWindowsBelowTopBar(DisplayInfo primary, int topBarHeightPx)
    {
        if (topBarHeightPx <= 0) return 0;
        int adjusted = 0;
        EnumWindows((hwnd, _) =>
        {
            if (EnsureWindowBelowTopBar(hwnd, primary, topBarHeightPx))
            {
                adjusted++;
            }
            return true;
        }, 0);
        return adjusted;
    }

    internal readonly record struct ClampedWindowMove(
        bool NeedsMove,
        bool NeedsResize,
        int NewLeft,
        int NewTop,
        int NewWidth,
        int NewHeight);

    /// <summary>
    /// Pure unit-testable calculation that nudges a normal window on the primary monitor cleanly below TopBar
    /// whenever its visible titlebar edge (visualRect.Top) intrudes into [primaryTop, primaryTop + topBarHeightPx).
    /// </summary>
    internal static ClampedWindowMove ComputeClampedTopBarRect(
        RECT windowRectPx,
        RECT visualRectPx,
        Rect primaryBoundsPx,
        Rect primaryWorkAreaPx,
        int topBarHeightPx)
    {
        if (topBarHeightPx <= 0 || windowRectPx.Width <= 0 || windowRectPx.Height <= 0)
            return default;

        // Window must primarily live on the primary monitor horizontally
        double centerX = (visualRectPx.Left + visualRectPx.Right) * 0.5;
        if (centerX < primaryBoundsPx.Left || centerX > primaryBoundsPx.Right)
            return default;

        int safeTopPx = (int)Math.Round(primaryBoundsPx.Top) + topBarHeightPx;
        int primaryBottomPx = (int)Math.Round(primaryBoundsPx.Bottom);

        // Must overlap the primary monitor vertically and actually intrude above safeTopPx
        if (visualRectPx.Bottom <= primaryBoundsPx.Top || visualRectPx.Top >= safeTopPx)
            return default;

        // Ignore windows intentionally positioned far above primary monitor (e.g., upper stacked secondary monitor)
        if (visualRectPx.Top < primaryBoundsPx.Top - 64)
            return default;

        // Compute invisible DWM top border inset (usually 0 on Win11 top edge)
        int topInset = visualRectPx.Top - windowRectPx.Top;
        int newWinTop = safeTopPx - topInset;
        int newWinHeight = windowRectPx.Height;
        bool needsResize = false;

        int maxBottomPx = primaryWorkAreaPx.Bottom > safeTopPx + 100
            ? (int)Math.Round(primaryWorkAreaPx.Bottom)
            : primaryBottomPx;

        // Only shrink height if shifting down would push the bottom past the monitor work area
        int bottomInset = windowRectPx.Bottom - visualRectPx.Bottom;
        int projectedVisualBottom = safeTopPx + visualRectPx.Height;
        if (projectedVisualBottom > maxBottomPx)
        {
            int maxVisualHeight = Math.Max(160, maxBottomPx - safeTopPx);
            newWinHeight = maxVisualHeight + topInset + bottomInset;
            needsResize = newWinHeight != windowRectPx.Height;
        }

        return new ClampedWindowMove(
            NeedsMove: newWinTop != windowRectPx.Top || needsResize,
            NeedsResize: needsResize,
            NewLeft: windowRectPx.Left,
            NewTop: newWinTop,
            NewWidth: windowRectPx.Width,
            NewHeight: newWinHeight);
    }

    public (string Title, string ProcessName, nint Hwnd) GetForegroundWindowInfo()
    {
        nint fg = GetForegroundWindow();
        if (fg == 0) return (string.Empty, string.Empty, 0);

        string cls = GetWindowClass(fg);
        if (IgnoredClasses.Contains(cls)) return ("桌面", "Explorer", fg);

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _selfPid) return ("TaoView", "TaoView", fg);

        string title = GetWindowTitle(fg);
        string exe = GetProcessExePath(pid);
        string proc = !string.IsNullOrEmpty(exe) ? Path.GetFileNameWithoutExtension(exe) : TryGetProcessName((int)pid);
        return (title, proc, fg);
    }

    private bool IsTaskbarCandidate(nint hwnd)
    {
        if (!IsWindowVisible(hwnd)) return false;

        string cls = GetWindowClass(hwnd);
        if (IgnoredClasses.Contains(cls)) return false;

        // Filter DWM-cloaked UWP/virtual-desktop background windows
        if (DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        long exStyle = GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
        if ((exStyle & Win32Constants.WS_EX_TOOLWINDOW) != 0) return false;

        bool isAppWindow = (exStyle & Win32Constants.WS_EX_APPWINDOW) != 0;
        if (!isAppWindow)
        {
            nint owner = GetWindow(hwnd, 4); // GW_OWNER
            if (owner != 0) return false;

            nint rootOwner = GetAncestor(hwnd, GA_ROOTOWNER);
            if (rootOwner != 0)
            {
                nint lastPopup = GetLastActivePopup(rootOwner);
                if (lastPopup != hwnd && IsWindowVisible(lastPopup))
                {
                    // Skip shadowed owner windows only if popup is different and visible
                }
            }
        }

        if (GetWindowTextLengthW(hwnd) <= 0) return false;
        return true;
    }

    private static bool TryGetVisualBoundsPx(nint hwnd, out RECT rc)
    {
        if (DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_EXTENDED_FRAME_BOUNDS, out rc, Marshal.SizeOf<RECT>()) == 0
            && rc.Width > 0 && rc.Height > 0)
        {
            return true;
        }
        return GetWindowRect(hwnd, out rc);
    }

    private static string GetWindowTitle(nint hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetWindowClass(nint hwnd)
    {
        var sb = new StringBuilder(128);
        GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetProcessExePath(uint pid)
    {
        nint hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0) return string.Empty;
        try
        {
            var sb = new StringBuilder(520);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static string TryGetProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }
}
