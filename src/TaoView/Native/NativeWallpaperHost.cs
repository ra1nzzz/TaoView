using System.Runtime.InteropServices;
using System.Windows;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Pure Win32 HWND wallpaper surface for Orbit Wave BGRA32 & custom static images.
/// Avoids WPF D3D9 SwapChain blanking when attached as WS_CHILD | WS_EX_LAYERED beneath Win11 Build 26200 Progman.
/// </summary>
public sealed class NativeWallpaperHost : IDisposable
{
    private const string WindowClassName = "TaoViewNativeWallpaperHost";
    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int COLORONCOLOR = 3;
    private const int HALFTONE = 4;
    private const uint DIB_RGB_COLORS = 0;
    private const uint SRCCOPY = 0x00CC0020;

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    // Keep delegate rooted for app lifetime so GC never collects WndProc callback.
    private static readonly WndProcDelegate StaticWndProc = WindowProc;
    private static readonly object ClassLock = new();
    private static readonly Dictionary<nint, NativeWallpaperHost> Instances = new();
    private static ushort _classAtom;

    private uint[]? _latestPixels;
    private int _srcW;
    private int _srcH;
    private bool _highQualityStretch;
    private bool _disposed;

    public nint Handle { get; private set; }
    public bool IsCreated => Handle != 0 && IsWindow(Handle);
    public bool IsVisible => IsCreated && IsWindowVisible(Handle);
    public long PresentedFrameCount { get; private set; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public nint hdc;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fErase;
        public RECT rcPaint;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fRestore;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int X, int Y, int nWidth, int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint Msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint hWnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(nint hWnd, ref PAINTSTRUCT lpPaint);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern int StretchDIBits(
        nint hdc,
        int xDest, int yDest, int DestWidth, int DestHeight,
        int xSrc, int ySrc, int SrcWidth, int SrcHeight,
        nint lpBits,
        ref BITMAPINFOHEADER lpbmi,
        uint iUsage,
        uint rop);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint crColor);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint hDC, ref RECT lprc, nint hbr);

    public bool Create(DisplayInfo display)
    {
        if (_disposed || IsCreated) return IsCreated;

        nint hInst = GetModuleHandleW(null);
        EnsureClassRegistered(hInst);

        int x = (int)Math.Round(display.BoundsPx.Left);
        int y = (int)Math.Round(display.BoundsPx.Top);
        int w = Math.Max(64, (int)Math.Round(display.BoundsPx.Width));
        int h = Math.Max(64, (int)Math.Round(display.BoundsPx.Height));

        uint exStyle = unchecked((uint)(Win32Constants.WS_EX_TOOLWINDOW |
                                          Win32Constants.WS_EX_NOACTIVATE |
                                          Win32Constants.WS_EX_TRANSPARENT));

        nint hwnd = CreateWindowExW(
            exStyle,
            WindowClassName,
            "TaoView Native Wallpaper",
            Win32Constants.WS_POPUP,
            x, y, w, h,
            0, 0, hInst, 0);

        if (hwnd == 0) return false;
        Handle = hwnd;
        lock (ClassLock)
        {
            Instances[hwnd] = this;
        }
        return true;
    }

    public void Show()
    {
        if (!IsCreated) return;
        ShowWindow(Handle, Win32Constants.SW_SHOWNOACTIVATE);
    }

    public void Hide()
    {
        if (!IsCreated) return;
        ShowWindow(Handle, Win32Constants.SW_HIDE);
    }

    public void UpdateBounds(DisplayInfo display)
    {
        if (!IsCreated) return;
        int x = (int)Math.Round(display.BoundsPx.Left);
        int y = (int)Math.Round(display.BoundsPx.Top);
        int w = Math.Max(64, (int)Math.Round(display.BoundsPx.Width));
        int h = Math.Max(64, (int)Math.Round(display.BoundsPx.Height));
        SetWindowPos(
            Handle, 0, x, y, w, h,
            Win32Constants.SWP_NOZORDER | Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_FRAMECHANGED);
    }

    public unsafe void PresentBgra32(uint[] pixels, int srcW, int srcH, bool highQualityStretch = false)
    {
        if (_disposed || !IsCreated || pixels == null || srcW <= 0 || srcH <= 0 || pixels.Length < srcW * srcH)
            return;

        _latestPixels = pixels;
        _srcW = srcW;
        _srcH = srcH;
        _highQualityStretch = highQualityStretch;

        nint hdc = GetDC(Handle);
        if (hdc != 0)
        {
            try
            {
                BlitToDc(hdc);
                PresentedFrameCount++;
            }
            finally
            {
                ReleaseDC(Handle, hdc);
            }
        }
    }

    public void Repaint()
    {
        if (_disposed || !IsCreated || _latestPixels is null) return;
        nint hdc = GetDC(Handle);
        if (hdc != 0)
        {
            try
            {
                BlitToDc(hdc);
            }
            finally
            {
                ReleaseDC(Handle, hdc);
            }
        }
    }

    private unsafe void BlitToDc(nint hdc)
    {
        if (!GetClientRect(Handle, out RECT rc)) return;
        int dstW = rc.Width;
        int dstH = rc.Height;
        if (dstW <= 0 || dstH <= 0) return;

        var pixels = _latestPixels;
        if (pixels == null || _srcW <= 0 || _srcH <= 0 || pixels.Length < _srcW * _srcH)
        {
            nint br = CreateSolidBrush(0x00070505);
            if (br != 0)
            {
                FillRect(hdc, ref rc, br);
                DeleteObject(br);
            }
            return;
        }

        SetStretchBltMode(hdc, _highQualityStretch ? HALFTONE : COLORONCOLOR);

        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = _srcW,
            biHeight = -_srcH, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        fixed (uint* ptr = pixels)
        {
            StretchDIBits(
                hdc,
                0, 0, dstW, dstH,
                0, 0, _srcW, _srcH,
                (nint)ptr,
                ref bmi,
                DIB_RGB_COLORS,
                SRCCOPY);
        }
    }

    private static void EnsureClassRegistered(nint hInst)
    {
        if (_classAtom != 0) return;
        lock (ClassLock)
        {
            if (_classAtom != 0) return;
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = StaticWndProc,
                hInstance = hInst,
                lpszClassName = WindowClassName
            };
            _classAtom = RegisterClassExW(ref wc);
        }
    }

    private static nint WindowProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_ERASEBKGND)
        {
            return 1;
        }

        if (msg == WM_PAINT)
        {
            NativeWallpaperHost? host;
            lock (ClassLock)
            {
                Instances.TryGetValue(hWnd, out host);
            }
            if (host is not null && !host._disposed)
            {
                nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                try
                {
                    if (hdc != 0) host.BlitToDc(hdc);
                }
                finally
                {
                    EndPaint(hWnd, ref ps);
                }
                return 0;
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        nint hwnd = Handle;
        Handle = 0;
        _latestPixels = null;

        if (hwnd != 0)
        {
            lock (ClassLock)
            {
                Instances.Remove(hwnd);
            }
            try
            {
                if (IsWindow(hwnd)) DestroyWindow(hwnd);
            }
            catch { }
        }
    }
}
