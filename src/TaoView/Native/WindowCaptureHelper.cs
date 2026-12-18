using System.Buffers;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Native;

/// <summary>
/// Captures window snapshots via pure Win32 CreateDIBSection + PrintWindow(PW_RENDERFULLCONTENT) / BitBlt
/// with zero System.Drawing / GDI+ dependency. Downscales oversized captures (> 1024px) into a bounded
/// intermediate surface using GDI HALFTONE StretchBlt and pooled <see cref="ArrayPool{T}"/> buffers so
/// 4K captures avoid 31+ MiB managed transient allocations and never retain a full-res source graph.
/// </summary>
public sealed class WindowCaptureHelper : IWindowCaptureHelper
{
    private const int MaxCachedWindows = 3;
    private const int MaxSnapshotEdgePx = 1024;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int SRCCOPY = 0x00CC0020;
    private const int HALFTONE = 4;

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
    private static extern bool StretchBlt(
        nint hdcDest, int xDest, int yDest, int wDest, int hDest,
        nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc,
        int rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(nint hdc, int x, int y, nint lppt);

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

        nint hdcFull = 0;
        nint hDibFull = 0;
        nint oldFull = 0;
        nint hdcCompact = 0;
        nint hDibCompact = 0;
        nint oldCompact = 0;
        byte[]? rentedPixels = null;

        try
        {
            hdcFull = CreateCompatibleDC(0);
            if (hdcFull == 0) return null;

            var fullBmi = CreateTopDownBgraInfo(width, height);
            hDibFull = CreateDIBSection(hdcFull, ref fullBmi, DIB_RGB_COLORS, out nint fullBits, 0, 0);
            if (hDibFull == 0 || fullBits == 0) return null;

            oldFull = SelectObject(hdcFull, hDibFull);

            bool ok = PrintWindow(hwnd, hdcFull, Win32Constants.PW_RENDERFULLCONTENT)
                   || PrintWindow(hwnd, hdcFull, 0);
            if (!ok)
            {
                nint hdcSrc = GetWindowDC(hwnd);
                if (hdcSrc != 0)
                {
                    try { ok = BitBlt(hdcFull, 0, 0, width, height, hdcSrc, 0, 0, SRCCOPY); }
                    finally { ReleaseDC(hwnd, hdcSrc); }
                }
            }

            if (!ok) return null;

            ComputeCompactDimensions(width, height, out int outW, out int outH);
            nint readBits = fullBits;

            if (outW != width || outH != height)
            {
                hdcCompact = CreateCompatibleDC(0);
                if (hdcCompact == 0) return null;

                var compactBmi = CreateTopDownBgraInfo(outW, outH);
                hDibCompact = CreateDIBSection(hdcCompact, ref compactBmi, DIB_RGB_COLORS, out nint compactBits, 0, 0);
                if (hDibCompact == 0 || compactBits == 0) return null;

                oldCompact = SelectObject(hdcCompact, hDibCompact);
                SetStretchBltMode(hdcCompact, HALFTONE);
                SetBrushOrgEx(hdcCompact, 0, 0, 0);

                if (!StretchBlt(hdcCompact, 0, 0, outW, outH, hdcFull, 0, 0, width, height, SRCCOPY))
                    return null;

                readBits = compactBits;
            }

            int stride = outW * 4;
            int totalBytes = stride * outH;
            rentedPixels = ArrayPool<byte>.Shared.Rent(totalBytes);
            Marshal.Copy(readBits, rentedPixels, 0, totalBytes);

            BitmapSource result = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgra32, null, rentedPixels, stride);
            if (result.CanFreeze) result.Freeze();
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (rentedPixels is not null) ArrayPool<byte>.Shared.Return(rentedPixels);
            if (hdcCompact != 0 && oldCompact != 0) SelectObject(hdcCompact, oldCompact);
            if (hDibCompact != 0) DeleteObject(hDibCompact);
            if (hdcCompact != 0) DeleteDC(hdcCompact);
            if (hdcFull != 0 && oldFull != 0) SelectObject(hdcFull, oldFull);
            if (hDibFull != 0) DeleteObject(hDibFull);
            if (hdcFull != 0) DeleteDC(hdcFull);
        }
    }

    internal static void ComputeCompactDimensions(int width, int height, out int dstWidth, out int dstHeight)
    {
        int maxDim = Math.Max(width, height);
        if (maxDim <= MaxSnapshotEdgePx)
        {
            dstWidth = width;
            dstHeight = height;
            return;
        }

        double scale = (double)MaxSnapshotEdgePx / maxDim;
        dstWidth = Math.Max(1, (int)Math.Round(width * scale));
        dstHeight = Math.Max(1, (int)Math.Round(height * scale));
    }

    /// <summary>
    /// Downscales a BGRA32 surface directly into a pooled compact buffer (<= 1024px edge)
    /// and materializes a standalone frozen BitmapSource with zero full-frame managed copies.
    /// </summary>
    internal static BitmapSource CreateCompactSnapshotFromBgra32(
        ReadOnlySpan<byte> sourcePixels,
        int width,
        int height,
        int sourceStride)
    {
        ComputeCompactDimensions(width, height, out int outW, out int outH);
        int dstStride = outW * 4;
        int dstBytes = dstStride * outH;
        byte[] rented = ArrayPool<byte>.Shared.Rent(dstBytes);

        try
        {
            if (outW == width && outH == height)
            {
                for (int y = 0; y < height; y++)
                {
                    sourcePixels.Slice(y * sourceStride, dstStride)
                        .CopyTo(rented.AsSpan(y * dstStride, dstStride));
                }
            }
            else
            {
                DownscaleBgra32Bilinear(sourcePixels, width, height, sourceStride, rented.AsSpan(0, dstBytes), outW, outH);
            }

            var bmp = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgra32, null, rented, dstStride);
            if (bmp.CanFreeze) bmp.Freeze();
            return bmp;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void DownscaleBgra32Bilinear(
        ReadOnlySpan<byte> src,
        int srcW,
        int srcH,
        int srcStride,
        Span<byte> dst,
        int dstW,
        int dstH)
    {
        float scaleX = (float)srcW / dstW;
        float scaleY = (float)srcH / dstH;
        int dstStride = dstW * 4;

        int[] x0Arr = ArrayPool<int>.Shared.Rent(dstW);
        int[] x1Arr = ArrayPool<int>.Shared.Rent(dstW);
        int[] wxArr = ArrayPool<int>.Shared.Rent(dstW);

        try
        {
            for (int x = 0; x < dstW; x++)
            {
                float fx = (x + 0.5f) * scaleX - 0.5f;
                int ix0 = Math.Clamp((int)MathF.Floor(fx), 0, srcW - 1);
                x0Arr[x] = ix0 << 2;
                x1Arr[x] = Math.Min(ix0 + 1, srcW - 1) << 2;
                wxArr[x] = (int)(Math.Clamp(fx - ix0, 0f, 1f) * 256f + 0.5f);
            }

            for (int y = 0; y < dstH; y++)
            {
                float fy = (y + 0.5f) * scaleY - 0.5f;
                int iy0 = Math.Clamp((int)MathF.Floor(fy), 0, srcH - 1);
                int iy1 = Math.Min(iy0 + 1, srcH - 1);
                int wy = (int)(Math.Clamp(fy - iy0, 0f, 1f) * 256f + 0.5f);
                int iwy = 256 - wy;

                int row0 = iy0 * srcStride;
                int row1 = iy1 * srcStride;
                int dstRow = y * dstStride;

                for (int x = 0; x < dstW; x++)
                {
                    int wx = wxArr[x];
                    int iwx = 256 - wx;
                    int w00 = iwx * iwy;
                    int w10 = wx * iwy;
                    int w01 = iwx * wy;
                    int w11 = wx * wy;

                    int p00 = row0 + x0Arr[x];
                    int p10 = row0 + x1Arr[x];
                    int p01 = row1 + x0Arr[x];
                    int p11 = row1 + x1Arr[x];
                    int dp = dstRow + (x << 2);

                    dst[dp] = (byte)((src[p00] * w00 + src[p10] * w10 + src[p01] * w01 + src[p11] * w11 + 32768) >> 16);
                    dst[dp + 1] = (byte)((src[p00 + 1] * w00 + src[p10 + 1] * w10 + src[p01 + 1] * w01 + src[p11 + 1] * w11 + 32768) >> 16);
                    dst[dp + 2] = (byte)((src[p00 + 2] * w00 + src[p10 + 2] * w10 + src[p01 + 2] * w01 + src[p11 + 2] * w11 + 32768) >> 16);
                    dst[dp + 3] = (byte)((src[p00 + 3] * w00 + src[p10 + 3] * w10 + src[p01 + 3] * w01 + src[p11 + 3] * w11 + 32768) >> 16);
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(x0Arr);
            ArrayPool<int>.Shared.Return(x1Arr);
            ArrayPool<int>.Shared.Return(wxArr);
        }
    }

    private static BITMAPINFO CreateTopDownBgraInfo(int width, int height) => new()
    {
        bmiHeader = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI_RGB
        }
    };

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
