using System.Runtime.InteropServices;

namespace TaoView.Native;

/// <summary>
/// Safely toggles native Windows desktop icons (SHELLDLL_DefView / SysListView32) visibility.
/// Handles both Win11 Build 26200 (Progman direct child) and classic WorkerW layouts.
/// Always restores original visibility on disable/exit/crash.
/// </summary>
public sealed class DesktopIconsToggle : IDesktopIconsToggle
{
    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    internal Func<nint> FindDesktopListViewFunc { get; set; } = FindDesktopListView;
    internal Func<nint, int, bool> ShowWindowFunc { get; set; } = (hwnd, cmd) => ShowWindow(hwnd, cmd);

    public bool IsHiddenByTaoView { get; private set; }

    public static nint FindShellDefView()
    {
        nint progman = FindWindowW("Progman", null);
        if (progman != 0)
        {
            nint defView = FindWindowExW(progman, 0, "SHELLDLL_DefView", null);
            if (defView != 0) return defView;
        }

        nint found = 0;
        EnumWindows((topHwnd, _) =>
        {
            nint candidate = FindWindowExW(topHwnd, 0, "SHELLDLL_DefView", null);
            if (candidate != 0)
            {
                found = candidate;
                return false;
            }
            return true;
        }, 0);

        return found;
    }

    private static nint FindDesktopListView()
    {
        nint defView = FindShellDefView();
        if (defView == 0) return 0;
        nint listView = FindWindowExW(defView, 0, "SysListView32", "FolderView");
        return listView != 0 ? listView : defView;
    }

    public bool SetNativeDesktopIconsVisible(bool visible, string backupFilePath)
    {
        nint target = FindDesktopListView();
        if (target == 0) return false;

        var backup = BackupStateStore.Load(backupFilePath);
        if (!backup.OriginalDesktopIconsVisible.HasValue)
        {
            bool originallyVisible = IsWindowVisible(target);
            BackupStateStore.Update(backupFilePath, s =>
            {
                s.OriginalDesktopIconsVisible ??= originallyVisible;
            });
        }

        if (!visible)
        {
            ShowWindow(target, Win32Constants.SW_HIDE);
            IsHiddenByTaoView = true;
            return true;
        }
        else
        {
            RestoreOriginalState(backupFilePath);
            return true;
        }
    }

    public void RestoreOriginalState(string backupFilePath)
    {
        TryRestoreOriginalState(backupFilePath);
    }

    internal bool TryRestoreOriginalState(string backupFilePath)
    {
        try
        {
            var backup = BackupStateStore.Load(backupFilePath);
            if (backup.OriginalDesktopIconsVisible.HasValue)
            {
                nint target = FindDesktopListViewFunc();
                if (target == 0)
                {
                    // Desktop ListView missing (e.g. Explorer restarting); retain backup record for retry
                    return false;
                }
                ShowWindowFunc(target, backup.OriginalDesktopIconsVisible.Value
                    ? Win32Constants.SW_SHOW
                    : Win32Constants.SW_HIDE);
                BackupStateStore.Update(backupFilePath, s => s.OriginalDesktopIconsVisible = null);
                IsHiddenByTaoView = false;
                return true;
            }
            else if (IsHiddenByTaoView)
            {
                nint target = FindDesktopListViewFunc();
                if (target == 0) return false;
                ShowWindowFunc(target, Win32Constants.SW_SHOW);
                IsHiddenByTaoView = false;
                return true;
            }
            IsHiddenByTaoView = false;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
