using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TaoView.Native;

/// <summary>
/// Keeps the Widgets/Desktop Zones WPF window cleanly pinned to the desktop layer:
/// - WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE (hidden from Alt+Tab and taskbar)
/// - Always forced to HWND_BOTTOM on WM_WINDOWPOSCHANGING so it never covers normal apps
/// - Survives Win+D by using the desktop shell host (Progman/SHELLDLL_DefView parent) as owner
///   without breaking WPF AllowsTransparency.
/// </summary>
public sealed class DesktopLayerHelper : IDesktopLayerHelper
{
    private const int GWLP_HWNDPARENT = -8;

    private HwndSource? _hwndSource;
    private nint _hwnd;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    public void AttachToDesktopLayer(Window window)
    {
        Detach();

        var helper = new WindowInteropHelper(window);
        _hwnd = helper.Handle;
        if (_hwnd == 0) return;

        DwmGlassHelper.SetToolWindow(_hwnd, noActivate: true, clickThrough: false);

        // Set owner to Progman / SHELLDLL_DefView host so Win+D keeps desktop cards visible
        // while still permitting WPF AllowsTransparency.
        nint owner = ResolveDesktopOwner();
        if (owner != 0)
        {
            SetWindowLongPtrW(_hwnd, GWLP_HWNDPARENT, owner);
        }

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        SendToDesktopBottom(_hwnd);
    }

    public void SendToDesktopBottom(nint hwnd)
    {
        if (hwnd == 0) return;
        SetWindowPos(
            hwnd,
            Win32Constants.HWND_BOTTOM,
            0, 0, 0, 0,
            Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE |
            Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_NOOWNERZORDER);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32Constants.WM_WINDOWPOSCHANGING && lParam != 0)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            wp.hwndInsertAfter = Win32Constants.HWND_BOTTOM;
            wp.flags |= Win32Constants.SWP_NOOWNERZORDER;
            wp.flags &= ~Win32Constants.SWP_NOZORDER;
            Marshal.StructureToPtr(wp, lParam, false);
        }
        return 0;
    }

    private static nint ResolveDesktopOwner()
    {
        nint defView = DesktopIconsToggle.FindShellDefView();
        if (defView != 0)
        {
            nint host = GetParent(defView);
            if (host != 0) return host;
        }
        return FindWindowW("Progman", null);
    }

    public void Detach()
    {
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        if (_hwnd != 0)
        {
            SetWindowLongPtrW(_hwnd, GWLP_HWNDPARENT, 0);
            _hwnd = 0;
        }
    }

    public void Dispose() => Detach();
}
