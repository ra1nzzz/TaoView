using System.Runtime.InteropServices;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Attaches the optional WallpaperWindow behind Windows desktop icons without DLL injection.
/// Supports BOTH:
/// 1) Windows 11 24H2/25H2 (Build 26100/26200+) Raised Desktop where SHELLDLL_DefView and WorkerW
///    are direct children of Progman (sets parent to Progman and inserts directly behind SHELLDLL_DefView).
/// 2) Classic Windows 10/11 where 0x052C spawns a top-level WorkerW sibling behind the WorkerW hosting SHELLDLL_DefView.
/// </summary>
public sealed class WorkerWHelper : IWorkerWHelper
{
    private const uint WM_SPAWN_WORKER = 0x052C;
    private const uint SMTO_NORMAL = 0x0000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint LWA_ALPHA = 0x00000002;

    private nint _wallpaperHwnd;
    private nint _hostParent;
    private nint _defViewHwnd;
    private bool _isAttached;
    private string _attachedMode = "Idle";

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint hWnd, uint Msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetParent(nint hWndChild, nint hWndNewParent);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(nint hWnd, ref POINT lpPoint);

    public bool IsAttached => _isAttached;
    public string AttachedMode => _attachedMode;

    public bool AttachWallpaperWindow(nint wallpaperHwnd, DisplayInfo display)
    {
        if (wallpaperHwnd == 0) return false;
        Detach();

        nint progman = FindWindowW("Progman", "Program Manager");
        if (progman == 0) progman = FindWindowW("Progman", null);
        if (progman == 0)
        {
            _attachedMode = "FallbackBottom(NoProgman)";
            return AttachFallbackBottom(wallpaperHwnd, display);
        }

        // Trigger Windows shell to ensure the wallpaper WorkerW layer exists.
        // Confirmed on Win11 Build 26200 (24H2/25H2): 0x052C with wParam=0x0D, lParam=0x01 spawns child WorkerW under Progman.
        SendMessageTimeoutW(progman, WM_SPAWN_WORKER, 0x0D, 0x01, SMTO_NORMAL, 1000, out _);

        // Case 1: Win11 24H2/25H2 Build 26200 Raised Desktop:
        // Progman directly owns BOTH SHELLDLL_DefView (child[0]) and child WorkerW (child[1]).
        nint progmanDefView = FindWindowExW(progman, 0, "SHELLDLL_DefView", null);
        nint progmanChildWorker = FindWindowExW(progman, 0, "WorkerW", null);

        if (progmanDefView != 0 && progmanChildWorker != 0)
        {
            return AttachToParent(wallpaperHwnd, progman, progmanDefView, display, "Win11-26200-ProgmanChild", raisedDesktop: true);
        }

        // Classic Win10/23H2 fallback trigger
        SendMessageTimeoutW(progman, WM_SPAWN_WORKER, 0, 0, SMTO_NORMAL, 1000, out _);

        // Case 2: Classic Win10/11 top-level WorkerW sibling behind the WorkerW hosting SHELLDLL_DefView.
        nint classicWorker = 0;
        EnumWindows((topHwnd, _) =>
        {
            nint defView = FindWindowExW(topHwnd, 0, "SHELLDLL_DefView", null);
            if (defView != 0)
            {
                classicWorker = FindWindowExW(0, topHwnd, "WorkerW", null);
                return false;
            }
            return true;
        }, 0);

        if (classicWorker != 0)
        {
            return AttachToParent(wallpaperHwnd, classicWorker, 0, display, "Classic-WorkerW", raisedDesktop: false);
        }

        // Case 3: Progman has SHELLDLL_DefView without separate child WorkerW — attach to Progman behind SHELLDLL_DefView.
        if (progmanDefView != 0)
        {
            return AttachToParent(wallpaperHwnd, progman, progmanDefView, display, "Progman-BehindDefView", raisedDesktop: true);
        }

        _attachedMode = "FallbackBottom";
        return AttachFallbackBottom(wallpaperHwnd, display);
    }

    public void UpdateBounds(DisplayInfo display)
    {
        if (!_isAttached || _wallpaperHwnd == 0) return;

        int x = (int)Math.Round(display.BoundsPx.Left);
        int y = (int)Math.Round(display.BoundsPx.Top);
        int w = (int)Math.Round(display.BoundsPx.Width);
        int h = (int)Math.Round(display.BoundsPx.Height);

        if (_hostParent != 0)
        {
            var pt = new POINT { X = x, Y = y };
            ScreenToClient(_hostParent, ref pt);
            x = pt.X;
            y = pt.Y;
        }

        nint insertAfter = _defViewHwnd != 0 ? _defViewHwnd : Win32Constants.HWND_BOTTOM;
        SetWindowPos(
            _wallpaperHwnd,
            insertAfter,
            x, y, w, h,
            Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_SHOWWINDOW);
    }

    public void Detach()
    {
        if (_wallpaperHwnd != 0)
        {
            try
            {
                if (_hostParent != 0)
                {
                    SetParent(_wallpaperHwnd, 0);
                }
            }
            catch
            {
                // Best-effort detach
            }
        }

        _wallpaperHwnd = 0;
        _hostParent = 0;
        _defViewHwnd = 0;
        _isAttached = false;
        _attachedMode = "Idle";
    }

    private bool AttachToParent(nint wallpaperHwnd, nint parentHwnd, nint defViewHwnd, DisplayInfo display, string mode, bool raisedDesktop)
    {
        DwmGlassHelper.SetToolWindow(wallpaperHwnd, noActivate: true, clickThrough: true);

        // Ensure WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS when reparenting under Progman/WorkerW
        long style = GetWindowLongPtrW(wallpaperHwnd, Win32Constants.GWL_STYLE).ToInt64();
        style &= ~Win32Constants.WS_POPUP;
        style |= Win32Constants.WS_CHILD | Win32Constants.WS_VISIBLE | WS_CLIPSIBLINGS;
        SetWindowLongPtrW(wallpaperHwnd, Win32Constants.GWL_STYLE, new nint(style));

        long ex = GetWindowLongPtrW(wallpaperHwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
        if (raisedDesktop || (ex & Win32Constants.WS_EX_LAYERED) != 0)
        {
            // On Win11 Build 26200 Progman has WS_EX_NOREDIRECTIONBITMAP; keep WS_EX_LAYERED with full alpha
            // so child surfaces remain visible beneath SHELLDLL_DefView, and never leave Classic-WorkerW at alpha=0.
            ex |= Win32Constants.WS_EX_LAYERED;
            SetWindowLongPtrW(wallpaperHwnd, Win32Constants.GWL_EXSTYLE, new nint(ex));
            SetLayeredWindowAttributes(wallpaperHwnd, 0, 255, LWA_ALPHA);
        }

        if (SetParent(wallpaperHwnd, parentHwnd) == 0 && Marshal.GetLastWin32Error() != 0)
        {
            return AttachFallbackBottom(wallpaperHwnd, display);
        }

        _wallpaperHwnd = wallpaperHwnd;
        _hostParent = parentHwnd;
        _defViewHwnd = defViewHwnd;
        _isAttached = true;
        _attachedMode = mode;

        UpdateBounds(display);
        return true;
    }

    private bool AttachFallbackBottom(nint wallpaperHwnd, DisplayInfo display)
    {
        DwmGlassHelper.SetToolWindow(wallpaperHwnd, noActivate: true, clickThrough: true);
        SetLayeredWindowAttributes(wallpaperHwnd, 0, 255, LWA_ALPHA);
        _wallpaperHwnd = wallpaperHwnd;
        _hostParent = 0;
        _defViewHwnd = 0;
        _isAttached = true;

        SetWindowPos(
            wallpaperHwnd,
            Win32Constants.HWND_BOTTOM,
            (int)Math.Round(display.BoundsPx.Left),
            (int)Math.Round(display.BoundsPx.Top),
            (int)Math.Round(display.BoundsPx.Width),
            (int)Math.Round(display.BoundsPx.Height),
            Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_SHOWWINDOW);
        return true;
    }

    public void Dispose() => Detach();
}
