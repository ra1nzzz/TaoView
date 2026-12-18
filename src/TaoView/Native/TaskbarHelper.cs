using System.Runtime.InteropServices;
using System.Text;

namespace TaoView.Native;

/// <summary>
/// Completely hides the native Windows 11 taskbar (Shell_TrayWnd + all Shell_SecondaryTrayWnd)
/// while releasing bottom WorkingArea via SHAppBarMessage(ABS_AUTOHIDE) — zero DLL injection, zero explorer kill.
/// Persists original state in backup.json and unconditionally restores visibility + AutoHide state on disable/exit/crash.
/// </summary>
public sealed class TaskbarHelper : ITaskbarHelper
{
    [DllImport("shell32.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern nuint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(nint hWnd, bool bEnable);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    private volatile bool _silentSamplingActive;

    internal Func<nint> FindPrimaryTrayFunc { get; set; } = () => FindWindowW("Shell_TrayWnd", null);
    internal Func<nint, nint> FindSecondaryTrayFunc { get; set; } = after => FindWindowExW(0, after, "Shell_SecondaryTrayWnd", null);
    internal Func<nint, bool> ShowAllTaskbarsFunc { get; set; } = DefaultShowAllTaskbarWindows;
    internal Func<bool, bool> ApplyAutoHideFunc { get; set; } = DefaultApplyAutoHideState;

    public bool IsHiddenByTaoView { get; private set; }

    public void SetSilentSamplingGuard(bool active)
    {
        _silentSamplingActive = active;
        if (!active && IsHiddenByTaoView)
        {
            HideAllTaskbarWindows();
        }
    }

    public static bool IsTaskbarWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        var sb = new StringBuilder(64);
        if (GetClassNameW(hwnd, sb, sb.Capacity) <= 0) return false;
        string cls = sb.ToString();
        return cls.Equals("Shell_TrayWnd", StringComparison.Ordinal) ||
               cls.Equals("Shell_SecondaryTrayWnd", StringComparison.Ordinal);
    }

    public void BackupOriginalState(string backupFilePath)
    {
        var state = BackupStateStore.Load(backupFilePath);
        if (state.OriginalTaskbarAutoHide.HasValue) return;

        bool currentAutoHide = GetCurrentAutoHideState();
        BackupStateStore.Update(backupFilePath, s =>
        {
            s.OriginalTaskbarAutoHide ??= currentAutoHide;
        });
    }

    public bool SetAutoHide(bool hide, string backupFilePath)
    {
        BackupOriginalState(backupFilePath);

        if (hide)
        {
            // 1. Release bottom 48px WorkingArea via ABS_AUTOHIDE
            ApplyAutoHideState(true);
            // 2. Truly hide primary & secondary taskbar HWNDs so bottom edge hover / Win key never peeks them
            IsHiddenByTaoView = true;
            HideAllTaskbarWindows();
            return true;
        }
        else
        {
            RestoreOriginalState(backupFilePath);
            return true;
        }
    }

    public void EnsureHiddenIfEnabled()
    {
        if (!IsHiddenByTaoView || _silentSamplingActive) return;
        HideAllTaskbarWindows();
    }

    public void RestoreOriginalState(string backupFilePath)
    {
        TryRestoreOriginalState(backupFilePath);
    }

    internal bool TryRestoreOriginalState(string backupFilePath)
    {
        // Clear flag FIRST so event-driven re-hide guard does not fight restore
        IsHiddenByTaoView = false;

        try
        {
            if (FindPrimaryTrayFunc() == 0)
            {
                // Taskbar window missing (e.g. Explorer restarting); keep backup intact for retry
                return false;
            }

            if (!ShowAllTaskbarsFunc(FindPrimaryTrayFunc()))
            {
                return false;
            }

            var state = BackupStateStore.Load(backupFilePath);
            if (state.OriginalTaskbarAutoHide.HasValue)
            {
                if (!ApplyAutoHideFunc(state.OriginalTaskbarAutoHide.Value))
                {
                    return false;
                }
                BackupStateStore.Update(backupFilePath, s => s.OriginalTaskbarAutoHide = null);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void HideAllTaskbarWindows()
    {
        nint primary = FindWindowW("Shell_TrayWnd", null);
        if (primary != 0 && IsWindowVisible(primary))
        {
            ShowWindow(primary, Win32Constants.SW_HIDE);
        }

        nint sec = 0;
        int guard = 0;
        while ((sec = FindWindowExW(0, sec, "Shell_SecondaryTrayWnd", null)) != 0 && guard++ < 16)
        {
            if (IsWindowVisible(sec))
            {
                ShowWindow(sec, Win32Constants.SW_HIDE);
            }
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    private const uint LWA_ALPHA = 0x00000002;

    private static bool DefaultShowAllTaskbarWindows(nint primary)
    {
        if (primary == 0) return false;
        long ex = GetWindowLongPtrW(primary, Win32Constants.GWL_EXSTYLE).ToInt64();
        if ((ex & Win32Constants.WS_EX_LAYERED) != 0)
        {
            SetLayeredWindowAttributes(primary, 0, 255, LWA_ALPHA);
        }
        if ((ex & Win32Constants.WS_EX_TRANSPARENT) != 0)
        {
            SetWindowLongPtrW(primary, Win32Constants.GWL_EXSTYLE, new nint(ex & ~Win32Constants.WS_EX_TRANSPARENT));
        }
        EnableWindow(primary, true);
        ShowWindow(primary, Win32Constants.SW_SHOW);

        nint sec = 0;
        int guard = 0;
        while ((sec = FindWindowExW(0, sec, "Shell_SecondaryTrayWnd", null)) != 0 && guard++ < 16)
        {
            EnableWindow(sec, true);
            ShowWindow(sec, Win32Constants.SW_SHOW);
        }
        return true;
    }

    private static bool GetCurrentAutoHideState()
    {
        var abd = new APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
            hWnd = FindWindowW("Shell_TrayWnd", null)
        };
        nuint state = SHAppBarMessage(Win32Constants.ABM_GETSTATE, ref abd);
        return ((int)state & Win32Constants.ABS_AUTOHIDE) != 0;
    }

    private static bool ApplyAutoHideState(bool autoHide) => DefaultApplyAutoHideState(autoHide);

    private static bool DefaultApplyAutoHideState(bool autoHide)
    {
        nint tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == 0) return false;

        var abd = new APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
            hWnd = tray,
            lParam = autoHide
                ? Win32Constants.ABS_AUTOHIDE | Win32Constants.ABS_ALWAYSONTOP
                : Win32Constants.ABS_ALWAYSONTOP
        };
        nuint res = SHAppBarMessage(Win32Constants.ABM_SETSTATE, ref abd);
        return res != 0;
    }
}
