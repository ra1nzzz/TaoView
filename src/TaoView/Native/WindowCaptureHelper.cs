using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Native;

/// <summary>
/// Captures crisp window snapshots via PrintWindow(PW_RENDERFULLCONTENT) with BitBlt fallback.
/// Maintains a strict 2-slot foreground LRU cache bounded under ~15 MB RAM even on 4K displays.
/// </summary>
public sealed class WindowCaptureHelper : IWindowCaptureHelper
{
    private const int MaxCachedWindows = 3;
    private const int MaxSnapshotEdgePx = 1024; // Crisp during 320ms motion warp & ultra-fast texture upload (< 9MB total)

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
    private static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    private const int SRCCOPY = 0x00CC0020;

    public BitmapSource? CaptureWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd)) return null;
        if (!GetWindowRect(hwnd, out RECT rc)) return null;

        int width = rc.Width;
        int height = rc.Height;
        if (width < 16 || height < 16 || width > 8192 || height > 8192) return null;

        try
        {
            using var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                nint hdcDest = g.GetHdc();
                bool ok = false;
                try
                {
                    ok = PrintWindow(hwnd, hdcDest, Win32Constants.PW_RENDERFULLCONTENT);
                    if (!ok)
                    {
                        ok = PrintWindow(hwnd, hdcDest, 0);
                    }
                    if (!ok)
                    {
                        nint hdcSrc = GetWindowDC(hwnd);
                        if (hdcSrc != 0)
                        {
                            try
                            {
                                ok = BitBlt(hdcDest, 0, 0, width, height, hdcSrc, 0, 0, SRCCOPY);
                            }
                            finally
                            {
                                ReleaseDC(hwnd, hdcSrc);
                            }
                        }
                    }
                }
                finally
                {
                    g.ReleaseHdc(hdcDest);
                }

                if (!ok) return null;
            }

            return ConvertAndDownscale(bmp);
        }
        catch
        {
            return null;
        }
    }

    public BitmapSource? GetOrCaptureSnapshot(nint hwnd)
    {
        lock (_lock)
        {
            for (var node = _cache.First; node is not null; node = node.Next)
            {
                if (node.Value.Hwnd == hwnd)
                {
                    return node.Value.Bitmap;
                }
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
                {
                    return node.Value.CapturedAt >= cutoff ? node.Value.Bitmap : null;
                }
            }
        }
        return null;
    }

    public void CaptureAndCacheForeground(nint hwnd)
    {
        var bmp = CaptureWindow(hwnd);
        if (bmp is not null)
        {
            StoreInCache(hwnd, bmp);
        }
    }

    public void ClearCache()
    {
        lock (_lock)
        {
            _cache.Clear();
        }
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

    private static BitmapSource? ConvertAndDownscale(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        double scale = 1.0;
        int maxDim = Math.Max(w, h);
        if (maxDim > MaxSnapshotEdgePx)
        {
            scale = (double)MaxSnapshotEdgePx / maxDim;
        }

        Bitmap sourceBmp = bmp;
        Bitmap? resized = null;
        try
        {
            if (scale < 0.99)
            {
                int nw = Math.Max(16, (int)Math.Round(w * scale));
                int nh = Math.Max(16, (int)Math.Round(h * scale));
                resized = new Bitmap(nw, nh, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using var g = Graphics.FromImage(resized);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighSpeed;
                g.DrawImage(bmp, 0, 0, nw, nh);
                sourceBmp = resized;
            }

            nint hBitmap = sourceBmp.GetHbitmap();
            try
            {
                var bs = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    0,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                if (bs.CanFreeze) bs.Freeze();
                return bs;
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
        finally
        {
            resized?.Dispose();
        }
    }

    public void Dispose() => ClearCache();
}
