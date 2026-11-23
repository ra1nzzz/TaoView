using System.Runtime.InteropServices;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Registers a top-edge Windows AppBar via SHAppBarMessage so maximized windows never overlap TaoView TopBar.
/// Always calls ABM_REMOVE on dispose/exit.
/// </summary>
public sealed class AppBarHelper : IAppBarHelper
{
    private nint _hwnd;
    private uint _callbackMessage;
    private bool _isRegistered;

    [DllImport("shell32.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern nuint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(nint hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    public bool IsRegistered => _isRegistered;

    public bool Register(nint hwnd, int heightPx, DisplayInfo display)
    {
        if (hwnd == 0) return false;
        if (_isRegistered && _hwnd == hwnd)
        {
            return UpdatePosition(heightPx, display);
        }

        if (_isRegistered)
        {
            Unregister();
        }

        _hwnd = hwnd;
        _callbackMessage = RegisterWindowMessageW("TaoView_AppBarCallback_" + Environment.ProcessId);

        var abd = new APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
            hWnd = _hwnd,
            uCallbackMessage = _callbackMessage
        };

        var res = SHAppBarMessage(Win32Constants.ABM_NEW, ref abd);
        if (res == 0)
        {
            return false;
        }

        _isRegistered = true;
        return UpdatePosition(heightPx, display);
    }

    public bool UpdatePosition(int heightPx, DisplayInfo display)
    {
        if (!_isRegistered || _hwnd == 0) return false;

        int left = (int)Math.Round(display.BoundsPx.Left);
        int top = (int)Math.Round(display.BoundsPx.Top);
        int right = (int)Math.Round(display.BoundsPx.Right);
        int clampedHeight = Math.Clamp(heightPx, 24, 64);

        var abd = new APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
            hWnd = _hwnd,
            uEdge = Win32Constants.ABE_TOP,
            rc = new RECT
            {
                Left = left,
                Top = top,
                Right = right,
                Bottom = top + clampedHeight
            }
        };

        SHAppBarMessage(Win32Constants.ABM_QUERYPOS, ref abd);
        abd.rc.Bottom = abd.rc.Top + clampedHeight;
        SHAppBarMessage(Win32Constants.ABM_SETPOS, ref abd);

        MoveWindow(_hwnd, abd.rc.Left, abd.rc.Top, abd.rc.Width, abd.rc.Height, true);
        return true;
    }

    public void Unregister()
    {
        if (!_isRegistered || _hwnd == 0) return;

        try
        {
            var abd = new APPBARDATA
            {
                cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
                hWnd = _hwnd
            };
            SHAppBarMessage(Win32Constants.ABM_REMOVE, ref abd);
        }
        catch
        {
            // Never throw during shutdown
        }
        finally
        {
            _isRegistered = false;
            _hwnd = 0;
        }
    }

    public void Dispose() => Unregister();
}
