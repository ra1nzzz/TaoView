using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TaoView.Native;

/// <summary>
/// Safe Win11 DWM glass/acrylic, rounded corners, and extended window style helpers.
/// Usable directly by WPF Views in OnSourceInitialized.
/// </summary>
public static class DwmGlassHelper
{
    private const int WCA_ACCENT_POLICY = 19;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(nint hwnd, ref WindowCompositionAttributeData data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(nint hwndDestination, nint hwndSource, out nint phThumbnailId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(nint hThumbnailId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmQueryThumbnailSourceSize(nint hThumbnail, out NativeSize pSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(nint hThumbnailId, ref DwmThumbnailProperties ptnProperties);

    private const uint DWM_TNP_RECTDESTINATION = 0x00000001;
    private const uint DWM_TNP_OPACITY = 0x00000004;
    private const uint DWM_TNP_VISIBLE = 0x00000008;
    private const uint DWM_TNP_SOURCECLIENTAREAONLY = 0x00000010;

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmThumbnailProperties
    {
        public uint dwFlags;
        public NativeRect rcDestination;
        public NativeRect rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fSourceClientAreaOnly;
    }

    public static nint RegisterThumbnail(nint destinationHwnd, nint sourceHwnd)
    {
        if (destinationHwnd == 0 || sourceHwnd == 0) return 0;
        return DwmRegisterThumbnail(destinationHwnd, sourceHwnd, out nint thumbId) == 0 ? thumbId : 0;
    }

    public static void UnregisterThumbnail(nint thumbnailId)
    {
        if (thumbnailId != 0)
        {
            try { DwmUnregisterThumbnail(thumbnailId); } catch { }
        }
    }

    public static bool QueryThumbnailSourceSize(nint thumbnailId, out NativeSize size)
    {
        size = default;
        return thumbnailId != 0 && DwmQueryThumbnailSourceSize(thumbnailId, out size) == 0 && size.Width > 0 && size.Height > 0;
    }

    public static bool UpdateThumbnailDestination(nint thumbnailId, NativeRect destRect, byte opacity = 255, bool sourceClientAreaOnly = false)
    {
        if (thumbnailId == 0) return false;
        var props = new DwmThumbnailProperties
        {
            dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = destRect,
            opacity = opacity,
            fVisible = true,
            fSourceClientAreaOnly = sourceClientAreaOnly
        };
        return DwmUpdateThumbnailProperties(thumbnailId, ref props) == 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    public static nint GetHwnd(Window window) => new WindowInteropHelper(window).Handle;

    public static void SetToolWindow(nint hwnd, bool noActivate = false, bool clickThrough = false)
    {
        if (hwnd == 0) return;
        long ex = GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
        ex |= Win32Constants.WS_EX_TOOLWINDOW;
        ex &= ~Win32Constants.WS_EX_APPWINDOW;
        if (noActivate) ex |= Win32Constants.WS_EX_NOACTIVATE;
        if (clickThrough) ex |= Win32Constants.WS_EX_TRANSPARENT | Win32Constants.WS_EX_LAYERED;
        SetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE, new nint(ex));
        SetWindowPos(hwnd, 0, 0, 0, 0, 0,
            Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE | Win32Constants.SWP_NOZORDER |
            Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_FRAMECHANGED);
    }

    public static void SetClickThrough(nint hwnd, bool clickThrough)
    {
        if (hwnd == 0) return;
        long ex = GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
        if (clickThrough)
            ex |= Win32Constants.WS_EX_TRANSPARENT | Win32Constants.WS_EX_LAYERED;
        else
            ex &= ~Win32Constants.WS_EX_TRANSPARENT;
        SetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE, new nint(ex));
    }

    public static void ApplyWin11DarkMode(nint hwnd, bool dark = true)
    {
        if (hwnd == 0) return;
        int val = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, sizeof(int));
    }

    public static void ApplyCornerPreference(nint hwnd, DwmWindowCornerPreference pref)
    {
        if (hwnd == 0) return;
        int val = (int)pref;
        DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_WINDOW_CORNER_PREFERENCE, ref val, sizeof(int));
    }

    public static void ApplySystemBackdrop(nint hwnd, DwmSystemBackdropType backdrop)
    {
        if (hwnd == 0) return;
        int val = (int)backdrop;
        DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_SYSTEMBACKDROP_TYPE, ref val, sizeof(int));
    }

    /// <summary>
    /// Applies Windows 11 Acrylic blur behind a layered/borderless WPF window.
    /// tintAbgr format: 0xAABBGGRR (e.g., 0x99201A18 for dark frosted glass).
    /// </summary>
    public static void EnableAcrylicBlur(nint hwnd, uint tintAbgr = 0x991C1816)
    {
        if (hwnd == 0) return;
        var accent = new AccentPolicy
        {
            AccentState = AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND,
            AccentFlags = 2,
            GradientColor = tintAbgr
        };
        int size = Marshal.SizeOf(accent);
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                SizeOfData = size,
                Data = ptr
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public static void DisableBlur(nint hwnd)
    {
        if (hwnd == 0) return;
        var accent = new AccentPolicy { AccentState = AccentState.ACCENT_DISABLED };
        int size = Marshal.SizeOf(accent);
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                SizeOfData = size,
                Data = ptr
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
