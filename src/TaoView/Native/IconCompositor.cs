using System.Buffers;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Liquid Glass / Dark Obsidian / Native Bare / Custom-Frame Icon Compositor.
/// Reuses precomputed geometric/radial templates (<see cref="IconCompositor"/> partial Templates),
/// pools temporary pixel buffers via <see cref="ArrayPool{T}"/>, and executes vectorized/precomputed
/// pixel kernels in <see cref="IconPixelKernels"/>.
/// </summary>
public static partial class IconCompositor
{
    private static volatile string _activeStyle = IconRenderStyles.LiquidGlass;
    private static volatile string? _packFallbackStyleOverride;
    private static volatile CustomFrameTemplateSet? _packFallbackFrame;
    private static int _styleRevision = 1;

    public static string ActiveStyle => _activeStyle;
    public static string EffectiveStyle => _packFallbackStyleOverride ?? _activeStyle;
    public static bool HasCustomFallbackFrame => _packFallbackFrame is not null;
    internal static int StyleRevision => Volatile.Read(ref _styleRevision);

    public static void SetActiveStyle(string? style)
    {
        string normalized = IconRenderStyles.Normalize(style);
        if (!string.Equals(_activeStyle, normalized, StringComparison.Ordinal))
        {
            _activeStyle = normalized;
            Interlocked.Increment(ref _styleRevision);
        }
    }

    public static void SetPackFallback(string? fallbackStyleOverride, BitmapSource? customFrameTemplate, string? frameCacheKey = null)
    {
        _packFallbackStyleOverride = string.IsNullOrWhiteSpace(fallbackStyleOverride)
            ? null
            : IconRenderStyles.Normalize(fallbackStyleOverride);
        _packFallbackFrame = customFrameTemplate is null
            ? null
            : new CustomFrameTemplateSet
            {
                Key = frameCacheKey ?? "custom",
                Source = customFrameTemplate
            };
        Interlocked.Increment(ref _styleRevision);
    }

    internal static float ComputeInnerIconScale(bool isHardSquare, bool isDock, string? style = null)
    {
        string norm = IconRenderStyles.Normalize(style ?? EffectiveStyle);
        if (norm == IconRenderStyles.NativeBare)
            return isHardSquare ? 0.78f : 0.84f;
        if (norm == IconRenderStyles.DarkObsidian)
            return isHardSquare ? 0.56f : 0.60f;
        if (isDock)
        {
            return isHardSquare ? 0.56f : 0.58f;
        }
        return isHardSquare ? 0.65f : 0.68f;
    }

    public static BitmapSource Composite(BitmapSource rawSource, int targetSize, bool isDock)
    {
        if (_packFallbackFrame is { } customFrame)
        {
            return CompositeOntoCustomFrame(rawSource, customFrame, targetSize);
        }
        return Composite(rawSource, targetSize, isDock, EffectiveStyle);
    }

    internal static BitmapSource CompositeWithCustomFrame(BitmapSource rawSource, BitmapSource customFrame, int targetSize, bool isDock)
    {
        int s = Math.Clamp(targetSize, 48, 256);
        var tpl = GetOrBuildInlineCustomFrameTemplate(customFrame, s);
        return CompositeOntoTemplate(rawSource, tpl, s);
    }

    public static BitmapSource Composite(BitmapSource rawSource, int targetSize, bool isDock, string? iconStyle)
    {
        string style = IconRenderStyles.Normalize(iconStyle);
        int s = Math.Clamp(targetSize, 48, 256);

        BitmapSource bgra = rawSource.Format == PixelFormats.Bgra32
            ? rawSource
            : new FormatConvertedBitmap(rawSource, PixelFormats.Bgra32, null, 0);

        int srcW = bgra.PixelWidth;
        int srcH = bgra.PixelHeight;
        if (srcW < 4 || srcH < 4) return rawSource;

        int srcStride = srcW * 4;
        int srcByteLen = srcStride * srcH;
        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(srcByteLen);
        byte[]? dstBuf = null;

        try
        {
            bgra.CopyPixels(srcBuf, srcStride, 0);
            ReadOnlySpan<byte> srcSpan = srcBuf.AsSpan(0, srcByteLen);

            if (!IconPixelKernels.ScanTrimAndColorStats(
                    srcSpan, srcW, srcH,
                    computeHue: style != IconRenderStyles.NativeBare,
                    out var stats))
            {
                return rawSource;
            }

            int trimW = stats.MaxX - stats.MinX + 1;
            int trimH = stats.MaxY - stats.MinY + 1;
            bool isHardSquare = IconPixelKernels.DetectHardSquare(srcSpan, srcStride, stats.MinX, stats.MinY, trimW, trimH);

            int dstByteLen = s * s * 4;
            dstBuf = ArrayPool<byte>.Shared.Rent(dstByteLen);
            Span<byte> dstSpan = dstBuf.AsSpan(0, dstByteLen);

            if (style == IconRenderStyles.NativeBare)
            {
                dstSpan.Clear();
                return RenderNativeBare(srcSpan, srcW, srcH, stats.MinX, stats.MinY, trimW, trimH, isHardSquare, s, dstBuf, dstSpan);
            }

            var tpl = TemplateCache.GetOrAdd((s, isDock, style), static key =>
                key.Style == IconRenderStyles.DarkObsidian
                    ? BuildObsidianTemplate(key.Size)
                    : BuildTemplate(key.Size, key.IsDock));

            Buffer.BlockCopy(tpl.BaseBgra, 0, dstBuf, 0, dstByteLen);

            if (style == IconRenderStyles.DarkObsidian)
            {
                float darkFactor = Math.Clamp((76f - stats.AvgLuminance) / 40f, 0f, 1f);
                IconPixelKernels.ApplyObsidianGlow(dstSpan, tpl, stats.TintR, stats.TintG, stats.TintB, darkFactor);
            }
            else
            {
                IconPixelKernels.ApplyLiquidGlassTint(dstSpan, tpl, stats.TintR, stats.TintG, stats.TintB, isDock);
            }

            float targetBox = s * ComputeInnerIconScale(isHardSquare, isDock, style);
            float scale = targetBox / Math.Max(trimW, trimH);
            float drawW = trimW * scale;
            float drawH = trimH * scale;
            float centerX = s * 0.5f;
            float centerY = s * 0.49f;
            float startX = centerX - drawW * 0.5f;
            float startY = centerY - drawH * 0.5f;
            float halfInnerW = Math.Max(1f, drawW * 0.5f);
            float halfInnerH = Math.Max(1f, drawH * 0.5f);

            if (style == IconRenderStyles.DarkObsidian)
            {
                IconPixelKernels.ApplyInnerGlyphDropShadow(
                    srcSpan, srcW, srcH,
                    stats.MinX, stats.MinY, trimW, trimH,
                    isHardSquare, s, tpl.InsideMask,
                    scale, startX, startY, centerX, centerY, halfInnerW, halfInnerH,
                    shadowOffsetY: Math.Max(1.0f, s * 0.018f),
                    shadowStrength: 0.30f,
                    dstSpan);
            }

            IconPixelKernels.CompositeInnerGlyph(
                srcSpan, srcW, srcH,
                stats.MinX, stats.MinY, trimW, trimH,
                isHardSquare, s, tpl.InsideMask,
                scale, startX, startY, centerX, centerY, halfInnerW, halfInnerH,
                dstSpan);

            IconPixelKernels.ApplyTopSheen(dstSpan, tpl);

            var wb = BitmapSource.Create(s, s, 96, 96, PixelFormats.Pbgra32, null, dstBuf, s * 4);
            if (wb.CanFreeze) wb.Freeze();
            return wb;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcBuf);
            if (dstBuf is not null) ArrayPool<byte>.Shared.Return(dstBuf);
        }
    }

    private static BitmapSource CompositeOntoCustomFrame(
        BitmapSource rawSource,
        CustomFrameTemplateSet frameSet,
        int targetSize)
    {
        int s = Math.Clamp(targetSize, 48, 256);
        var tpl = frameSet.ResizedCache.GetOrAdd(s, sz => BuildCustomFrameTemplate(frameSet.Source, sz));
        return CompositeOntoTemplate(rawSource, tpl, s);
    }

    private static BitmapSource CompositeOntoTemplate(
        BitmapSource rawSource,
        SquircleTemplate tpl,
        int s)
    {
        BitmapSource bgra = rawSource.Format == PixelFormats.Bgra32
            ? rawSource
            : new FormatConvertedBitmap(rawSource, PixelFormats.Bgra32, null, 0);

        int srcW = bgra.PixelWidth;
        int srcH = bgra.PixelHeight;
        if (srcW < 4 || srcH < 4) return rawSource;

        int srcStride = srcW * 4;
        int srcByteLen = srcStride * srcH;
        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(srcByteLen);
        byte[]? dstBuf = null;

        try
        {
            bgra.CopyPixels(srcBuf, srcStride, 0);
            ReadOnlySpan<byte> srcSpan = srcBuf.AsSpan(0, srcByteLen);

            if (!IconPixelKernels.ScanTrimAndColorStats(srcSpan, srcW, srcH, computeHue: false, out var stats))
                return rawSource;

            int trimW = stats.MaxX - stats.MinX + 1;
            int trimH = stats.MaxY - stats.MinY + 1;
            bool isHardSquare = IconPixelKernels.DetectHardSquare(srcSpan, srcStride, stats.MinX, stats.MinY, trimW, trimH);

            int dstByteLen = s * s * 4;
            dstBuf = ArrayPool<byte>.Shared.Rent(dstByteLen);
            Span<byte> dstSpan = dstBuf.AsSpan(0, dstByteLen);
            Buffer.BlockCopy(tpl.BaseBgra, 0, dstBuf, 0, dstByteLen);

            float frameLum = tpl.InteriorLuminance ?? 128f;
            if (frameLum < 80f && stats.AvgLuminance < 76f)
            {
                float darkFactor = Math.Clamp((76f - stats.AvgLuminance) / 40f, 0f, 1f);
                IconPixelKernels.ApplyCustomFrameLift(dstSpan, tpl, darkFactor);
            }

            float innerRatio = isHardSquare ? 0.56f : 0.60f;
            float targetBox = s * innerRatio;
            float scale = targetBox / Math.Max(trimW, trimH);
            float drawW = trimW * scale;
            float drawH = trimH * scale;
            float centerX = s * 0.5f;
            float centerY = s * 0.49f;
            float startX = centerX - drawW * 0.5f;
            float startY = centerY - drawH * 0.5f;
            float halfInnerW = Math.Max(1f, drawW * 0.5f);
            float halfInnerH = Math.Max(1f, drawH * 0.5f);

            IconPixelKernels.ApplyInnerGlyphDropShadow(
                srcSpan, srcW, srcH,
                stats.MinX, stats.MinY, trimW, trimH,
                isHardSquare, s, tpl.InsideMask,
                scale, startX, startY, centerX, centerY, halfInnerW, halfInnerH,
                shadowOffsetY: Math.Max(1.0f, s * 0.018f),
                shadowStrength: 0.30f,
                dstSpan);

            IconPixelKernels.CompositeInnerGlyph(
                srcSpan, srcW, srcH,
                stats.MinX, stats.MinY, trimW, trimH,
                isHardSquare, s, tpl.InsideMask,
                scale, startX, startY, centerX, centerY, halfInnerW, halfInnerH,
                dstSpan);

            var wb = BitmapSource.Create(s, s, 96, 96, PixelFormats.Pbgra32, null, dstBuf, s * 4);
            if (wb.CanFreeze) wb.Freeze();
            return wb;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcBuf);
            if (dstBuf is not null) ArrayPool<byte>.Shared.Return(dstBuf);
        }
    }

    private static BitmapSource RenderNativeBare(
        ReadOnlySpan<byte> srcSpan,
        int srcW,
        int srcH,
        int minX,
        int minY,
        int trimW,
        int trimH,
        bool isHardSquare,
        int s,
        byte[] dstBuf,
        Span<byte> dstSpan)
    {
        float targetBox = s * (isHardSquare ? 0.78f : 0.84f);
        float scale = targetBox / Math.Max(trimW, trimH);
        float drawW = trimW * scale;
        float drawH = trimH * scale;
        float centerX = s * 0.5f;
        float centerY = s * 0.49f;
        float startX = centerX - drawW * 0.5f;
        float startY = centerY - drawH * 0.5f;
        float halfInnerW = Math.Max(1f, drawW * 0.5f);
        float halfInnerH = Math.Max(1f, drawH * 0.5f);

        IconPixelKernels.ApplyInnerGlyphDropShadow(
            srcSpan, srcW, srcH,
            minX, minY, trimW, trimH,
            isHardSquare, s, insideMask: null,
            scale, startX, startY, centerX, centerY, halfInnerW, halfInnerH,
            shadowOffsetY: Math.Max(1.5f, s * 0.02f),
            shadowStrength: 52f / 255f,
            dstSpan);

        IconPixelKernels.CompositeInnerGlyph(
            srcSpan, srcW, srcH,
            minX, minY, trimW, trimH,
            isHardSquare, s, insideMask: null,
            scale, startX, startY, centerX, centerY, halfInnerW, halfInnerH,
            dstSpan);

        var wb = BitmapSource.Create(s, s, 96, 96, PixelFormats.Pbgra32, null, dstBuf, s * 4);
        if (wb.CanFreeze) wb.Freeze();
        return wb;
    }
}
