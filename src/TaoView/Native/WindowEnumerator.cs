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

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);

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

    public bool IsForegroundFullscreen(DisplayInfo primary)
    {
        nint fg = GetForegroundWindow();
        if (fg == 0 || !IsWindowVisible(fg)) return false;

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _selfPid) return false;

        string cls = GetWindowClass(fg);
        if (IgnoredClasses.Contains(cls)) return false;

        if (!GetWindowRect(fg, out RECT rc)) return false;

        const int tolerance = 2;
        return rc.Left <= primary.BoundsPx.Left + tolerance &&
               rc.Top <= primary.BoundsPx.Top + tolerance &&
               rc.Right >= primary.BoundsPx.Right - tolerance &&
               rc.Bottom >= primary.BoundsPx.Bottom - tolerance;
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
        if (hwnd == 0 || !IsWindow(hwnd)) return null;
        if (!TryGetVisualBoundsPx(hwnd, out RECT rc)) return null;
        if (rc.Width <= 0 || rc.Height <= 0) return null;

        return new Rect(
            rc.Left / primary.DpiScaleX,
            rc.Top / primary.DpiScaleY,
            rc.Width / primary.DpiScaleX,
            rc.Height / primary.DpiScaleY);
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
