using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Native;

/// <summary>
/// Captures window snapshots via pure Win32 CreateDIBSection + PrintWindow(PW_RENDERFULLCONTENT) / BitBlt
/// with zero System.Drawing / GDI+ dependency, downscaling via GPU-free WPF TransformedBitmap into a frozen BGRA32 BitmapSource.
/// </summary>
public sealed class WindowCaptureHelper : IWindowCaptureHelper
{
    private const int MaxCachedWindows = 3;
    private const int MaxSnapshotEdgePx = 1024;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int SRCCOPY = 0x00CC0020;

    private readonly object _lock = new();
    private readonly LinkedList<(nint Hwnd, BitmapSource Bitmap, DateTime CapturedAt)> _cache = new();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern nint GetWindowDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint hObject);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    public BitmapSource? CaptureWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd)) return null;
        if (!GetWindowRect(hwnd, out RECT rc)) return null;

        int width = rc.Width;
        int height = rc.Height;
        if (width < 16 || height < 16 || width > 8192 || height > 8192) return null;

        nint hdcMem = 0;
        nint hDib = 0;
        nint oldObj = 0;
        try
        {
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down BGRA32
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            hdcMem = CreateCompatibleDC(0);
            if (hdcMem == 0) return null;

            hDib = CreateDIBSection(hdcMem, ref bmi, DIB_RGB_COLORS, out nint bits, 0, 0);
            if (hDib == 0 || bits == 0) return null;

            oldObj = SelectObject(hdcMem, hDib);

            bool ok = PrintWindow(hwnd, hdcMem, Win32Constants.PW_RENDERFULLCONTENT)
                   || PrintWindow(hwnd, hdcMem, 0);
            if (!ok)
            {
                nint hdcSrc = GetWindowDC(hwnd);
                if (hdcSrc != 0)
                {
                    try { ok = BitBlt(hdcMem, 0, 0, width, height, hdcSrc, 0, 0, SRCCOPY); }
                    finally { ReleaseDC(hwnd, hdcSrc); }
                }
            }

            if (!ok) return null;

            int stride = width * 4;
            int totalBytes = stride * height;
            byte[] pixels = new byte[totalBytes];
            Marshal.Copy(bits, pixels, 0, totalBytes);

            BitmapSource full = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            int maxDim = Math.Max(width, height);
            if (maxDim > MaxSnapshotEdgePx)
            {
                double scale = (double)MaxSnapshotEdgePx / maxDim;
                var scaled = new TransformedBitmap(full, new ScaleTransform(scale, scale));
                if (scaled.CanFreeze) scaled.Freeze();
                return scaled;
            }

            if (full.CanFreeze) full.Freeze();
            return full;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hdcMem != 0 && oldObj != 0) SelectObject(hdcMem, oldObj);
            if (hDib != 0) DeleteObject(hDib);
            if (hdcMem != 0) DeleteDC(hdcMem);
        }
    }

    public BitmapSource? GetOrCaptureSnapshot(nint hwnd)
    {
        lock (_lock)
        {
            for (var node = _cache.First; node is not null; node = node.Next)
            {
                if (node.Value.Hwnd == hwnd) return node.Value.Bitmap;
            }
        }

        var fresh = CaptureWindow(hwnd);
        if (fresh is not null) StoreInCache(hwnd, fresh);
        return fresh;
    }

    public BitmapSource? TryGetCachedSnapshot(nint hwnd, TimeSpan maxAge)
    {
        DateTime cutoff = DateTime.UtcNow - maxAge;
        lock (_lock)
        {
            for (var node = _cache.First; node is not null; node = node.Next)
            {
                if (node.Value.Hwnd == hwnd)
                    return node.Value.CapturedAt >= cutoff ? node.Value.Bitmap : null;
            }
        }
        return null;
    }

    public void CaptureAndCacheForeground(nint hwnd)
    {
        var bmp = CaptureWindow(hwnd);
        if (bmp is not null) StoreInCache(hwnd, bmp);
    }

    public void ClearCache()
    {
        lock (_lock) { _cache.Clear(); }
    }

    private void StoreInCache(nint hwnd, BitmapSource bmp)
    {
        lock (_lock)
        {
            for (var node = _cache.First; node is not null; node = node.Next)
            {
                if (node.Value.Hwnd == hwnd)
                {
                    _cache.Remove(node);
                    break;
                }
            }

            _cache.AddFirst((hwnd, bmp, DateTime.UtcNow));
            while (_cache.Count > MaxCachedWindows)
            {
                _cache.RemoveLast();
            }
        }
    }

    public void Dispose() => ClearCache();
}
