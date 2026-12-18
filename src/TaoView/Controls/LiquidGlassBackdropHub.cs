using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Controls;

/// <summary>
/// Supplies the small, frozen wallpaper frame shared by all L1/L2 refraction layers.
/// The wallpaper host publishes at most a few quarter-resolution frames per second;
/// layers only crop this bitmap with an <see cref="ImageBrush"/> Viewbox (no per-layer
/// GDI capture and no idle render loop).
/// </summary>
public static class LiquidGlassBackdropHub
{
    public sealed record Snapshot(BitmapSource Pixels, Rect BoundsDip, long Version);

    private static readonly object Gate = new();
    private static Snapshot? _current;
    private static long _version;

    public static Snapshot? Current
    {
        get { lock (Gate) return _current; }
    }

    /// <summary>Raised on the publishing UI thread after a new wallpaper frame is available.</summary>
    public static event EventHandler? Changed;

    public static void PublishWallpaper(BitmapSource source, Rect boundsDip)
    {
        if (boundsDip.Width < 1 || boundsDip.Height < 1 || source.PixelWidth < 1 || source.PixelHeight < 1)
            return;

        if (source.CanFreeze && !source.IsFrozen)
            source.Freeze();

        Snapshot snapshot;
        lock (Gate)
        {
            snapshot = new Snapshot(source, boundsDip, ++_version);
            _current = snapshot;
        }
        RaiseChanged();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            _current = null;
            _version++;
        }
        RaiseChanged();
    }

    private static void RaiseChanged()
    {
        EventHandler? handlers = Changed;
        if (handlers is null) return;
        foreach (Delegate callback in handlers.GetInvocationList())
        {
            try { ((EventHandler)callback)(null, EventArgs.Empty); }
            catch { /* one surface must not break the wallpaper publish loop */ }
        }
    }

    /// <summary>
    /// Nearest-neighbour downscale of an opaque BGRA/BGRX wallpaper frame into a bounded
    /// (default 480 px wide) frozen bitmap. Called only from the wallpaper host, throttled.
    /// </summary>
    public static bool PublishFromBgra32(uint[] pixels, int width, int height, Rect boundsDip, int maxWidth = 480)
    {
        if (pixels is null || width < 2 || height < 2 || boundsDip.Width < 1 || boundsDip.Height < 1)
            return false;

        int outW = Math.Clamp(Math.Min(width, Math.Max(64, maxWidth)), 2, width);
        int outH = Math.Max(2, (int)Math.Round(height * (double)outW / width));
        var scaled = new byte[outW * outH * 4];
        int stride = outW * 4;

        for (int y = 0; y < outH; y++)
        {
            int sy = (int)((y + 0.5) * height / outH);
            sy = Math.Clamp(sy, 0, height - 1);
            int srcRow = sy * width;
            int dstRow = y * stride;
            for (int x = 0; x < outW; x++)
            {
                int sx = Math.Clamp((int)((x + 0.5) * width / outW), 0, width - 1);
                uint p = pixels[srcRow + sx];
                int di = dstRow + x * 4;
                scaled[di] = (byte)(p & 0xFF);
                scaled[di + 1] = (byte)((p >> 8) & 0xFF);
                scaled[di + 2] = (byte)((p >> 16) & 0xFF);
                scaled[di + 3] = 0xFF;
            }
        }

        var bitmap = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgr32, null, scaled, stride);
        if (bitmap.CanFreeze) bitmap.Freeze();
        PublishWallpaper(bitmap, boundsDip);
        return true;
    }

    /// <summary>
    /// One-shot GDI capture of a physical screen rectangle, downscaled into a frozen BGR32
    /// bitmap. Used only by on-demand L3 surfaces; returns null on any failure and callers
    /// simply keep the existing gradient/rim fallback.
    /// </summary>
    public static BitmapSource? CaptureScreenPixels(Int32Rect physicalRect, int maxWidth = 480)
    {
        if (physicalRect.Width < 4 || physicalRect.Height < 4 ||
            physicalRect.Width > 8192 || physicalRect.Height > 8192)
            return null;

        int outW = Math.Clamp(Math.Min(physicalRect.Width, Math.Max(64, maxWidth)), 2, physicalRect.Width);
        int outH = Math.Max(2, (int)Math.Round(physicalRect.Height * (double)outW / physicalRect.Width));

        nint screenDc = 0;
        nint memDc = 0;
        nint dib = 0;
        nint oldObject = 0;
        try
        {
            screenDc = GetDC(0);
            if (screenDc == 0) return null;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return null;

            var bmi = CreateTopDownBgraInfo(outW, outH);
            dib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bits, 0, 0);
            if (dib == 0 || bits == 0) return null;
            oldObject = SelectObject(memDc, dib);

            SetStretchBltMode(memDc, HALFTONE);
            SetBrushOrgEx(memDc, 0, 0, 0);
            bool ok = StretchBlt(
                memDc, 0, 0, outW, outH,
                screenDc, physicalRect.X, physicalRect.Y, physicalRect.Width, physicalRect.Height,
                SRCCOPY | CAPTUREBLT);
            if (!ok) return null;

            int stride = outW * 4;
            var bytes = new byte[stride * outH];
            Marshal.Copy(bits, bytes, 0, bytes.Length);
            var bitmap = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgr32, null, bytes, stride);
            if (bitmap.CanFreeze) bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (memDc != 0 && oldObject != 0) SelectObject(memDc, oldObject);
            if (dib != 0) DeleteObject(dib);
            if (memDc != 0) DeleteDC(memDc);
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const int HALFTONE = 4;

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

    private static BITMAPINFO CreateTopDownBgraInfo(int w, int h) => new()
    {
        bmiHeader = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = w,
            biHeight = -h,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI_RGB
        }
    };

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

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
    private static extern bool StretchBlt(
        nint hdcDest, int xDest, int yDest, int wDest, int hDest,
        nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(nint hdc, int x, int y, nint lppt);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);
}
