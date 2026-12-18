using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace TaoView.Native;

/// <summary>
/// Consolidated Win32 interop declarations and pooled character-buffer helpers
/// for window enumeration and process metadata probing with zero StringBuilder churn.
/// </summary>
internal static class WindowEnumerationInterop
{
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint GA_ROOTOWNER = 3;
    public const uint GW_OWNER = 4;
    public const int VK_LBUTTON = 0x01;
    public const uint WPF_RESTORETOMAXIMIZED = 0x0002;
    public const long WS_CHILD_BIT = 0x40000000L;

    public static readonly string[] IgnoredClassesArray =
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow",
        "TaskListThumbnailWnd", "NotifyIconOverflowWindow", "ForegroundStaging",
        "MultitaskingViewFrame", "Shell_InputSwitchTopLevelWindow"
    };

    public static readonly string[] HiddenHelperClassesArray =
    {
        "IME", "MSCTFIME UI", "Default IME", "GDI+ Hook Window Class",
        "OleMainThreadWndClass", "CicMarshalWndClass", "Chrome_MessageWindow",
        "TrayIconMessageWindow", "DummyDWMListenerWindow", "Qt5QWindowToolSaveBits",
        "Qt6QWindowToolSaveBits", "QToolTip", "tooltips_class32", "Static", "Button"
    };

    public static readonly string[] PreferredMainWindowClassesArray =
    {
        "WeChatMainWndForPC", "mmui::MainWindow", "Qt51514QWindowIcon",
        "TXGuiFoundation", "Chrome_WidgetWin_1"
    };

    public delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] public static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] public static extern bool IsZoomed(nint hWnd);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern nint GetWindow(nint hWnd, uint uCmd);
    [DllImport("user32.dll")] public static extern nint GetAncestor(nint hWnd, uint gaFlags);
    [DllImport("user32.dll")] public static extern nint GetLastActivePopup(nint hWnd);
    [DllImport("user32.dll")] public static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(nint hWnd, [Out] char[] lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLengthW(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(nint hWnd, [Out] char[] lpClassName, int nMaxCount);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out RECT pvAttribute, int cbAttribute);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(nint hWnd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] public static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CloseHandle(nint hObject);

    public static bool TryGetVisualBoundsPx(nint hwnd, out RECT rc)
    {
        if (DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_EXTENDED_FRAME_BOUNDS, out rc, Marshal.SizeOf<RECT>()) == 0
            && rc.Width > 0 && rc.Height > 0)
            return true;
        return GetWindowRect(hwnd, out rc);
    }

    public static bool IsTaskbarCandidate(nint hwnd, char[] classBuf)
    {
        if (!IsWindowVisible(hwnd)) return false;

        int clsLen = ReadWindowClassInto(hwnd, classBuf);
        if (clsLen > 0 && SpanEqualsAnyIgnoreCase(classBuf.AsSpan(0, clsLen), IgnoredClassesArray))
            return false;

        if (DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        long exStyle = GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
        if ((exStyle & Win32Constants.WS_EX_TOOLWINDOW) != 0) return false;

        if ((exStyle & Win32Constants.WS_EX_APPWINDOW) == 0 && GetWindow(hwnd, GW_OWNER) != 0)
            return false;

        return true;
    }

    public static nint FindHiddenRestorableWindowForPids(IReadOnlyCollection<int> pids, IReadOnlyList<string> titleHints)
    {
        if (pids is null || pids.Count == 0) return 0;
        var pidSet = pids is HashSet<int> hs ? hs : new HashSet<int>(pids);

        nint bestHwnd = 0;
        int bestScore = int.MinValue;
        char[] classBuf = ArrayPool<char>.Shared.Rent(128);
        char[] titleBuf = ArrayPool<char>.Shared.Rent(256);
        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out uint rawPid);
                if (!pidSet.Contains(unchecked((int)rawPid))) return true;

                int clsLen = ReadWindowClassInto(hwnd, classBuf);
                if (clsLen <= 0) return true;
                ReadOnlySpan<char> clsSpan = classBuf.AsSpan(0, clsLen);
                if (SpanEqualsAnyIgnoreCase(clsSpan, IgnoredClassesArray) ||
                    SpanEqualsAnyIgnoreCase(clsSpan, HiddenHelperClassesArray))
                    return true;

                if ((GetWindowLongPtrW(hwnd, Win32Constants.GWL_STYLE).ToInt64() & WS_CHILD_BIT) != 0) return true;
                long exStyle = GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
                if ((exStyle & Win32Constants.WS_EX_TOOLWINDOW) != 0) return true;

                bool isAppWindow = (exStyle & Win32Constants.WS_EX_APPWINDOW) != 0;
                if (!isAppWindow && GetWindow(hwnd, GW_OWNER) != 0) return true;

                int titleLen = ReadWindowTitleInto(hwnd, titleBuf);
                ReadOnlySpan<char> titleSpan = titleBuf.AsSpan(0, titleLen);
                bool hasTitle = titleLen > 0 && !IsBlankSpan(titleSpan);
                bool preferredClass = SpanEqualsAnyIgnoreCase(clsSpan, PreferredMainWindowClassesArray);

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

                if (w < 240 || h < 160 || (!hasTitle && !preferredClass)) return true;

                int score = Math.Min(w * h / 1000, 1000)
                    + (preferredClass ? 2000 : 0)
                    + (isAppWindow ? 400 : 0)
                    + (hasTitle ? 600 : 0);

                if (hasTitle && titleHints is not null)
                {
                    for (int i = 0; i < titleHints.Count; i++)
                    {
                        string hint = titleHints[i];
                        if (!string.IsNullOrWhiteSpace(hint) &&
                            titleSpan.Contains(hint.AsSpan(), StringComparison.OrdinalIgnoreCase))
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
        }
        finally
        {
            ArrayPool<char>.Shared.Return(classBuf);
            ArrayPool<char>.Shared.Return(titleBuf);
        }
        return bestHwnd;
    }

    public static int ReadWindowClassInto(nint hwnd, char[] buffer)
    {
        int len = GetClassNameW(hwnd, buffer, buffer.Length);
        return len > 0 ? len : 0;
    }

    public static string GetWindowClass(nint hwnd)
    {
        char[] buf = ArrayPool<char>.Shared.Rent(128);
        try
        {
            int len = GetClassNameW(hwnd, buf, buf.Length);
            return len > 0 ? new string(buf, 0, len) : string.Empty;
        }
        finally { ArrayPool<char>.Shared.Return(buf); }
    }

    public static string GetWindowTitle(nint hwnd, char[]? scratch = null)
    {
        char[]? rented = scratch is null ? ArrayPool<char>.Shared.Rent(512) : null;
        char[] buf = scratch ?? rented!;
        try
        {
            int len = GetWindowTextW(hwnd, buf, buf.Length);
            if (len <= 0) return string.Empty;
            if (len >= buf.Length - 1)
            {
                int fullLen = GetWindowTextLengthW(hwnd);
                if (fullLen > len)
                {
                    char[] large = ArrayPool<char>.Shared.Rent(fullLen + 1);
                    try
                    {
                        int actual = GetWindowTextW(hwnd, large, large.Length);
                        return actual > 0 ? new string(large, 0, actual) : string.Empty;
                    }
                    finally { ArrayPool<char>.Shared.Return(large); }
                }
            }
            return new string(buf, 0, len);
        }
        finally { if (rented is not null) ArrayPool<char>.Shared.Return(rented); }
    }

    public static int ReadWindowTitleInto(nint hwnd, char[] buffer)
    {
        int len = GetWindowTextW(hwnd, buffer, buffer.Length);
        return len > 0 ? len : 0;
    }

    public static bool IsBlankSpan(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
            if (!char.IsWhiteSpace(span[i])) return false;
        return true;
    }

    public static string GetProcessExePath(uint pid, char[]? scratch = null)
    {
        nint hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0) return string.Empty;
        char[]? rented = scratch is null ? ArrayPool<char>.Shared.Rent(520) : null;
        char[] buf = scratch ?? rented!;
        try
        {
            uint size = (uint)buf.Length;
            return QueryFullProcessImageNameW(hProc, 0, buf, ref size) && size > 0
                ? new string(buf, 0, (int)size)
                : string.Empty;
        }
        catch { return string.Empty; }
        finally
        {
            CloseHandle(hProc);
            if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    public static string? TryGetProcessImagePathSafe(int pid)
    {
        if (pid <= 0) return null;
        string path = GetProcessExePath(unchecked((uint)pid));
        return path.Length > 0 ? path : null;
    }

    public static string TryGetProcessName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch { return string.Empty; }
    }

    public static bool SpanEqualsAnyIgnoreCase(ReadOnlySpan<char> candidate, string[] items)
    {
        for (int i = 0; i < items.Length; i++)
            if (candidate.Equals(items[i].AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
