using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// 1:1 Honor Magic 视界 Liquid Glass Squircle Icon Compositor.
/// Precomputes the 4-layer anisotropic frosted superellipse (Lamé n=4.2) template once per target size
/// (96px Desktop / 128px Dock), then composites any raw 256px icon in &lt;0.4ms into a frozen BitmapSource:
/// - Layer 1: Soft pure-black ambient drop shadow (+2.5% Y offset, 3.5% decay radius, peak alpha 42/255)
/// - Layer 2: Neutral translucent liquid-glass base (Desktop RGBA 136,136,136,47 / Dock 125,125,125,45 + subtle 9% hue tint)
/// - Layer 3: Anisotropic refractive specular rim (45° corners 47% &gt; top/bottom 41% &gt; left/right 25%, exponential decay)
/// - Layer 4: Transparent-edge-trimmed inner icon normalized to 68% (round/organic) or 65% with inner n=4.2 squircle clip
///   (eliminating sharp 90° square corners on legacy icons) + delicate top glass sheen.
/// </summary>
public static class IconCompositor
{
    private sealed class SquircleTemplate
    {
        public required int Size { get; init; }
        public required byte[] BaseBgra { get; init; }        // Premultiplied BGRA of Layers 1+2+3
        public required float[] InsideMask { get; init; }     // 0..1 coverage inside outer squircle (for subtle hue tint + sheen)
        public required float[] SheenMask { get; init; }      // 0..1 top reflection gradient (0..38%)
        public float? InteriorLuminance { get; init; }
    }

    private sealed class CustomFrameTemplateSet
    {
        public required string Key { get; init; }
        public required BitmapSource Source { get; init; }
        public ConcurrentDictionary<int, SquircleTemplate> ResizedCache { get; } = new();
    }

    private static readonly ConcurrentDictionary<(int Size, bool IsDock, string Style), SquircleTemplate> TemplateCache = new();
    private static volatile string _activeStyle = IconRenderStyles.LiquidGlass;
    private static volatile string? _packFallbackStyleOverride;
    private static volatile CustomFrameTemplateSet? _packFallbackFrame;

    public static string ActiveStyle => _activeStyle;
    public static string EffectiveStyle => _packFallbackStyleOverride ?? _activeStyle;
    public static bool HasCustomFallbackFrame => _packFallbackFrame is not null;

    public static void SetActiveStyle(string? style) => _activeStyle = IconRenderStyles.Normalize(style);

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
            return isHardSquare ? 0.56f : 0.58f; // Harmonized with Start tile outer diameter & liquid glass rim
        }
        return isHardSquare ? 0.65f : 0.68f;
    }

    public static BitmapSource Composite(BitmapSource rawSource, int targetSize, bool isDock)
    {
        if (_packFallbackFrame is { } customFrame)
        {
            return CompositeOntoCustomFrame(rawSource, customFrame, targetSize, isDock);
        }
        return Composite(rawSource, targetSize, isDock, EffectiveStyle);
    }

    internal static BitmapSource CompositeWithCustomFrame(BitmapSource rawSource, BitmapSource customFrame, int targetSize, bool isDock)
    {
        var frameSet = new CustomFrameTemplateSet
        {
            Key = "inline-test",
            Source = customFrame
        };
        return CompositeOntoCustomFrame(rawSource, frameSet, targetSize, isDock);
    }

    public static BitmapSource Composite(BitmapSource rawSource, int targetSize, bool isDock, string? iconStyle)
    {
        string style = IconRenderStyles.Normalize(iconStyle);
        int s = Math.Clamp(targetSize, 48, 256);

        // Convert raw source to Bgra32 for fast pixel access
        BitmapSource bgra = rawSource.Format == PixelFormats.Bgra32
            ? rawSource
            : new FormatConvertedBitmap(rawSource, PixelFormats.Bgra32, null, 0);

        int srcW = bgra.PixelWidth;
        int srcH = bgra.PixelHeight;
        if (srcW < 4 || srcH < 4) return rawSource;

        int srcStride = srcW * 4;
        byte[] srcPx = new byte[srcStride * srcH];
        bgra.CopyPixels(srcPx, srcStride, 0);

        // 1. Trim outer transparent margins (alpha < 12) so every app icon has identical visual area
        int minX = srcW, maxX = -1, minY = srcH, maxY = -1;
        long sumR = 0, sumG = 0, sumB = 0, hueWeight = 0;
        long lumSum = 0, lumWeight = 0;

        for (int y = 0; y < srcH; y++)
        {
            int row = y * srcStride;
            for (int x = 0; x < srcW; x++)
            {
                int idx = row + x * 4;
                byte a = srcPx[idx + 3];
                if (a >= 12)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;

                    if (a >= 120)
                    {
                        byte b = srcPx[idx];
                        byte g = srcPx[idx + 1];
                        byte r = srcPx[idx + 2];
                        lumSum += (r * 299L + g * 587L + b * 114L) / 1000L;
                        lumWeight++;
                        // Weight saturated colors higher for a luminous subtle glass tint
                        int maxC = Math.Max(r, Math.Max(g, b));
                        int minC = Math.Min(r, Math.Min(g, b));
                        int w = 1 + (maxC - minC) / 16;
                        sumR += r * w;
                        sumG += g * w;
                        sumB += b * w;
                        hueWeight += w;
                    }
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return rawSource;
        }

        int trimW = maxX - minX + 1;
        int trimH = maxY - minY + 1;

        // 2. Detect sharp square-bordered icons (4 corner 15% patches avg alpha >= 160 & opaque fill >= 0.80)
        bool isHardSquare = DetectHardSquare(srcPx, srcStride, minX, minY, trimW, trimH);

        if (style == IconRenderStyles.NativeBare)
        {
            return CompositeNativeBare(srcPx, srcStride, srcW, srcH, minX, minY, trimW, trimH, isHardSquare, s);
        }

        var tpl = TemplateCache.GetOrAdd((s, isDock, style), key =>
            key.Style == IconRenderStyles.DarkObsidian
                ? BuildObsidianTemplate(key.Size)
                : BuildTemplate(key.Size, key.IsDock));

        // Dominant icon hue for subtle glass tint / obsidian radial brand-hue glow
        float tintR = hueWeight > 0 ? (float)sumR / hueWeight : 180f;
        float tintG = hueWeight > 0 ? (float)sumG / hueWeight : 190f;
        float tintB = hueWeight > 0 ? (float)sumB / hueWeight : 210f;
        float avgLuminance = lumWeight > 0 ? (float)lumSum / lumWeight : 180f;

        // 3. Allocate output premultiplied Pbgra32 buffer from precomputed template
        byte[] dst = new byte[s * s * 4];
        Buffer.BlockCopy(tpl.BaseBgra, 0, dst, 0, dst.Length);

        if (style == IconRenderStyles.DarkObsidian)
        {
            // Apply 20% radial brand-hue under-glow + smooth cool-slate backlight lift for dark glyphs (< 76 lum)
            float darkFactor = Math.Clamp((76f - avgLuminance) / 40f, 0f, 1f);
            float cxObs = s * 0.5f;
            float cyObs = s * 0.49f;
            float maxRad = s * 0.42f;
            for (int y = 0; y < s; y++)
            {
                float dy = (y + 0.5f - cyObs) / maxRad;
                for (int x = 0; x < s; x++)
                {
                    int i = y * s + x;
                    float cov = tpl.InsideMask[i];
                    if (cov <= 0.001f) continue;

                    float dx = (x + 0.5f - cxObs) / maxRad;
                    float rNorm = MathF.Sqrt(dx * dx + dy * dy);
                    if (rNorm >= 1f) continue;

                    float falloff = MathF.Pow(1f - rNorm, 1.75f) * cov;
                    float glowA = 0.20f * falloff;
                    int p = i * 4;
                    float da = dst[p + 3] / 255f;
                    float invG = 1f - glowA;
                    float b = dst[p] * invG + tintB * glowA * da;
                    float g = dst[p + 1] * invG + tintG * glowA * da;
                    float r = dst[p + 2] * invG + tintR * glowA * da;
                    if (darkFactor > 0.001f)
                    {
                        float lift = (44f / 255f) * darkFactor * MathF.Pow(1f - rNorm, 1.4f) * cov * da;
                        b += 235f * lift;
                        g += 240f * lift;
                        r += 250f * lift;
                    }
                    float maxRgb = da * 255f;
                    dst[p] = (byte)Math.Clamp(b, 0, maxRgb);
                    dst[p + 1] = (byte)Math.Clamp(g, 0, maxRgb);
                    dst[p + 2] = (byte)Math.Clamp(r, 0, maxRgb);
                }
            }
        }
        else
        {
            // Apply subtle 9% dominant-color tint inside the liquid glass tile
            const float tintStrength = 0.09f;
            float tintAlphaBase = isDock ? 45f / 255f : 47f / 255f;
            for (int i = 0; i < s * s; i++)
            {
                float cov = tpl.InsideMask[i];
                if (cov <= 0.001f) continue;

                int p = i * 4;
                float addA = tintAlphaBase * tintStrength * cov;
                float ob = dst[p] + tintB * addA;
                float og = dst[p + 1] + tintG * addA;
                float orr = dst[p + 2] + tintR * addA;
                dst[p] = (byte)Math.Clamp(ob, 0, 255);
                dst[p + 1] = (byte)Math.Clamp(og, 0, 255);
                dst[p + 2] = (byte)Math.Clamp(orr, 0, 255);
            }
        }

        // 4. Scale & center trimmed inner icon into unified optical safe area
        float targetBox = s * ComputeInnerIconScale(isHardSquare, isDock, style);
        float scale = targetBox / Math.Max(trimW, trimH);
        float drawW = trimW * scale;
        float drawH = trimH * scale;
        float centerX = s * 0.5f;
        float centerY = s * 0.49f; // Match -1% upward tile bias above ambient shadow
        float startX = centerX - drawW * 0.5f;
        float startY = centerY - drawH * 0.5f;

        int x0 = Math.Max(0, (int)Math.Floor(startX));
        int y0 = Math.Max(0, (int)Math.Floor(startY));
        int x1 = Math.Min(s - 1, (int)Math.Ceiling(startX + drawW));
        int y1 = Math.Min(s - 1, (int)Math.Ceiling(startY + drawH));

        float halfInnerW = Math.Max(1f, drawW * 0.5f);
        float halfInnerH = Math.Max(1f, drawH * 0.5f);
        const float innerExp = 4.2f;

        if (style == IconRenderStyles.DarkObsidian)
        {
            ApplyInnerGlyphDropShadow(
                srcPx, srcStride, srcW, srcH,
                minX, minY, trimW, trimH,
                isHardSquare, s, tpl.InsideMask,
                scale, startX, startY, centerX, centerY, halfInnerW, halfInnerH, innerExp, dst);
        }

        for (int dy = y0; dy <= y1; dy++)
        {
            float fy = (dy + 0.5f - startY) / scale;
            if (fy < 0 || fy >= trimH) continue;

            float ny = (dy + 0.5f - centerY) / halfInnerH;
            float ay = MathF.Pow(MathF.Abs(ny), innerExp);

            for (int dx = x0; dx <= x1; dx++)
            {
                float fx = (dx + 0.5f - startX) / scale;
                if (fx < 0 || fx >= trimW) continue;

                float mask = 1f;
                if (isHardSquare)
                {
                    float nx = (dx + 0.5f - centerX) / halfInnerW;
                    float dist = MathF.Pow(MathF.Pow(MathF.Abs(nx), innerExp) + ay, 1f / innerExp);
                    // Smooth 1.2px anti-aliased inner squircle edge
                    float aa = 1.2f / Math.Min(halfInnerW, halfInnerH);
                    if (dist >= 1f + aa) continue;
                    if (dist > 1f - aa)
                        mask = Math.Clamp((1f + aa - dist) / (2f * aa), 0f, 1f);
                }

                // Clip strictly inside outer glass squircle too
                int dstIdx = dy * s + dx;
                float outerCov = tpl.InsideMask[dstIdx];
                if (outerCov <= 0.001f) continue;

                // Bilinear sample from trimmed source
                SampleBilinear(srcPx, srcStride, srcW, srcH, minX + fx - 0.5f, minY + fy - 0.5f,
                    out float sb, out float sg, out float sr, out float sa);

                sa *= mask * outerCov;
                if (sa <= 0.002f) continue;

                // Porter-Duff SrcOver onto premultiplied dst
                int p = dstIdx * 4;
                float invA = 1f - sa;
                float db = dst[p];
                float dg = dst[p + 1];
                float dr = dst[p + 2];
                float da = dst[p + 3] / 255f;

                float outB = sb * sa + db * invA;
                float outG = sg * sa + dg * invA;
                float outR = sr * sa + dr * invA;
                float outA = sa + da * invA;

                dst[p] = (byte)Math.Clamp(outB, 0, 255);
                dst[p + 1] = (byte)Math.Clamp(outG, 0, 255);
                dst[p + 2] = (byte)Math.Clamp(outR, 0, 255);
                dst[p + 3] = (byte)Math.Clamp(outA * 255f, 0, 255);
            }
        }

        // 5. Overlay delicate top glass sheen (0..38% linear RGBA 255,255,255,14 -> 0) so icon sits unified under glass
        for (int i = 0; i < s * s; i++)
        {
            float sheenA = tpl.SheenMask[i];
            if (sheenA <= 0.0005f) continue;

            int p = i * 4;
            float invA = 1f - sheenA;
            float add = 255f * sheenA;
            dst[p] = (byte)Math.Clamp(add + dst[p] * invA, 0, 255);
            dst[p + 1] = (byte)Math.Clamp(add + dst[p + 1] * invA, 0, 255);
            dst[p + 2] = (byte)Math.Clamp(add + dst[p + 2] * invA, 0, 255);
            float da = dst[p + 3] / 255f;
            dst[p + 3] = (byte)Math.Clamp((sheenA + da * invA) * 255f, 0, 255);
        }

        var wb = BitmapSource.Create(s, s, 96, 96, PixelFormats.Pbgra32, null, dst, s * 4);
        if (wb.CanFreeze) wb.Freeze();
        return wb;
    }

    private static BitmapSource CompositeOntoCustomFrame(
        BitmapSource rawSource,
        CustomFrameTemplateSet frameSet,
        int targetSize,
        bool isDock)
    {
        int s = Math.Clamp(targetSize, 48, 256);

        BitmapSource bgra = rawSource.Format == PixelFormats.Bgra32
            ? rawSource
            : new FormatConvertedBitmap(rawSource, PixelFormats.Bgra32, null, 0);

        int srcW = bgra.PixelWidth;
        int srcH = bgra.PixelHeight;
        if (srcW < 4 || srcH < 4) return rawSource;

        int srcStride = srcW * 4;
        byte[] srcPx = new byte[srcStride * srcH];
        bgra.CopyPixels(srcPx, srcStride, 0);

        int minX = srcW, maxX = -1, minY = srcH, maxY = -1;
        long lumSum = 0, lumWeight = 0;

        for (int y = 0; y < srcH; y++)
        {
            int row = y * srcStride;
            for (int x = 0; x < srcW; x++)
            {
                int idx = row + x * 4;
                byte a = srcPx[idx + 3];
                if (a >= 12)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;

                    if (a >= 120)
                    {
                        byte b = srcPx[idx];
                        byte g = srcPx[idx + 1];
                        byte r = srcPx[idx + 2];
                        lumSum += (r * 299L + g * 587L + b * 114L) / 1000L;
                        lumWeight++;
                    }
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return rawSource;
        }

        int trimW = maxX - minX + 1;
        int trimH = maxY - minY + 1;
        bool isHardSquare = DetectHardSquare(srcPx, srcStride, minX, minY, trimW, trimH);
        float avgLuminance = lumWeight > 0 ? (float)lumSum / lumWeight : 180f;

        var tpl = frameSet.ResizedCache.GetOrAdd(s, sz => BuildCustomFrameTemplate(frameSet.Source, sz));
        byte[] dst = new byte[s * s * 4];
        Buffer.BlockCopy(tpl.BaseBgra, 0, dst, 0, dst.Length);

        float frameLum = tpl.InteriorLuminance ?? 128f;
        if (frameLum < 80f && avgLuminance < 76f)
        {
            float darkFactor = Math.Clamp((76f - avgLuminance) / 40f, 0f, 1f);
            float cxObs = s * 0.5f;
            float cyObs = s * 0.49f;
            float maxRad = s * 0.40f;
            for (int y = 0; y < s; y++)
            {
                float dy = (y + 0.5f - cyObs) / maxRad;
                for (int x = 0; x < s; x++)
                {
                    int i = y * s + x;
                    float cov = tpl.InsideMask[i];
                    if (cov <= 0.001f) continue;
                    float dx = (x + 0.5f - cxObs) / maxRad;
                    float rNorm = MathF.Sqrt(dx * dx + dy * dy);
                    if (rNorm >= 1f) continue;

                    int p = i * 4;
                    float da = dst[p + 3] / 255f;
                    float lift = (44f / 255f) * darkFactor * MathF.Pow(1f - rNorm, 1.4f) * cov * da;
                    float maxRgb = da * 255f;
                    dst[p] = (byte)Math.Clamp(dst[p] + 235f * lift, 0, maxRgb);
                    dst[p + 1] = (byte)Math.Clamp(dst[p + 1] + 240f * lift, 0, maxRgb);
                    dst[p + 2] = (byte)Math.Clamp(dst[p + 2] + 250f * lift, 0, maxRgb);
                }
            }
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
        const float innerExp = 4.2f;

        ApplyInnerGlyphDropShadow(
            srcPx, srcStride, srcW, srcH,
            minX, minY, trimW, trimH,
            isHardSquare, s, tpl.InsideMask,
            scale, startX, startY, centerX, centerY, halfInnerW, halfInnerH, innerExp, dst);

        int x0 = Math.Max(0, (int)Math.Floor(startX));
        int y0 = Math.Max(0, (int)Math.Floor(startY));
        int x1 = Math.Min(s - 1, (int)Math.Ceiling(startX + drawW));
        int y1 = Math.Min(s - 1, (int)Math.Ceiling(startY + drawH));

        for (int dy = y0; dy <= y1; dy++)
        {
            float fy = (dy + 0.5f - startY) / scale;
            if (fy < 0 || fy >= trimH) continue;

            float ny = (dy + 0.5f - centerY) / halfInnerH;
            float ay = MathF.Pow(MathF.Abs(ny), innerExp);

            for (int dx = x0; dx <= x1; dx++)
            {
                float fx = (dx + 0.5f - startX) / scale;
                if (fx < 0 || fx >= trimW) continue;

                float mask = 1f;
                if (isHardSquare)
                {
                    float nx = (dx + 0.5f - centerX) / halfInnerW;
                    float dist = MathF.Pow(MathF.Pow(MathF.Abs(nx), innerExp) + ay, 1f / innerExp);
                    float aa = 1.2f / Math.Min(halfInnerW, halfInnerH);
                    if (dist >= 1f + aa) continue;
                    if (dist > 1f - aa)
                        mask = Math.Clamp((1f + aa - dist) / (2f * aa), 0f, 1f);
                }

                int dstIdx = dy * s + dx;
                float outerCov = tpl.InsideMask[dstIdx];
                if (outerCov <= 0.001f) continue;

                SampleBilinear(srcPx, srcStride, srcW, srcH, minX + fx - 0.5f, minY + fy - 0.5f,
                    out float sb, out float sg, out float sr, out float sa);

                sa *= mask * outerCov;
                if (sa <= 0.002f) continue;

                int p = dstIdx * 4;
                float invA = 1f - sa;
                float da = dst[p + 3] / 255f;

                dst[p] = (byte)Math.Clamp(sb * sa + dst[p] * invA, 0, 255);
                dst[p + 1] = (byte)Math.Clamp(sg * sa + dst[p + 1] * invA, 0, 255);
                dst[p + 2] = (byte)Math.Clamp(sr * sa + dst[p + 2] * invA, 0, 255);
                dst[p + 3] = (byte)Math.Clamp((sa + da * invA) * 255f, 0, 255);
            }
        }

        var wb = BitmapSource.Create(s, s, 96, 96, PixelFormats.Pbgra32, null, dst, s * 4);
        if (wb.CanFreeze) wb.Freeze();
        return wb;
    }

    private static SquircleTemplate BuildCustomFrameTemplate(BitmapSource frameSource, int s)
    {
        BitmapSource bgra = frameSource.Format == PixelFormats.Bgra32
            ? frameSource
            : new FormatConvertedBitmap(frameSource, PixelFormats.Bgra32, null, 0);

        int srcW = bgra.PixelWidth;
        int srcH = bgra.PixelHeight;
        int srcStride = srcW * 4;
        byte[] srcPx = new byte[srcStride * srcH];
        bgra.CopyPixels(srcPx, srcStride, 0);

        byte[] dst = new byte[s * s * 4];
        float[] insideMask = new float[s * s];
        float[] sheenMask = new float[s * s];

        float scaleX = (float)srcW / s;
        float scaleY = (float)srcH / s;

        int opaqueCount = 0;
        long lumSum = 0;
        long lumWeight = 0;

        for (int y = 0; y < s; y++)
        {
            float fy = (y + 0.5f) * scaleY - 0.5f;
            for (int x = 0; x < s; x++)
            {
                float fx = (x + 0.5f) * scaleX - 0.5f;
                SampleBilinear(srcPx, srcStride, srcW, srcH, fx, fy,
                    out float fb, out float fg, out float fr, out float fa);

                int idx = y * s + x;
                int p = idx * 4;
                dst[p] = (byte)Math.Clamp(fb * fa, 0, 255);
                dst[p + 1] = (byte)Math.Clamp(fg * fa, 0, 255);
                dst[p + 2] = (byte)Math.Clamp(fr * fa, 0, 255);
                dst[p + 3] = (byte)Math.Clamp(fa * 255f, 0, 255);

                float cov = fa >= 0.45f ? Math.Clamp((fa - 0.45f) / 0.35f, 0f, 1f) : 0f;
                insideMask[idx] = cov;
                if (cov > 0.5f)
                {
                    opaqueCount++;
                    lumSum += (long)((fr * 299f + fg * 587f + fb * 114f) / 1000f);
                    lumWeight++;
                }
            }
        }

        // If custom frame is mostly translucent glass, fall back to standard 90% Lamé n=4.2 squircle mask
        if (opaqueCount < s * s * 0.15f)
        {
            float tileSize = s * 0.90f;
            float halfA = tileSize * 0.5f;
            float cx = s * 0.5f;
            float cy = s * 0.49f;
            const float expN = 4.2f;
            float aaWidth = 1.0f / halfA;

            for (int y = 0; y < s; y++)
            {
                float ny = (y + 0.5f - cy) / halfA;
                float ay = MathF.Pow(MathF.Abs(ny), expN);
                for (int x = 0; x < s; x++)
                {
                    float nx = (x + 0.5f - cx) / halfA;
                    float distNorm = MathF.Pow(MathF.Pow(MathF.Abs(nx), expN) + ay, 1f / expN);
                    insideMask[y * s + x] = Math.Clamp((1f + aaWidth * 0.5f - distNorm) / aaWidth, 0f, 1f);
                }
            }
        }

        return new SquircleTemplate
        {
            Size = s,
            BaseBgra = dst,
            InsideMask = insideMask,
            SheenMask = sheenMask,
            InteriorLuminance = lumWeight > 0 ? (float)lumSum / lumWeight : null
        };
    }

    private static void ApplyInnerGlyphDropShadow(
        byte[] srcPx, int srcStride, int srcW, int srcH,
        int minX, int minY, int trimW, int trimH,
        bool isHardSquare, int s, float[] insideMask,
        float scale, float startX, float startY,
        float centerX, float centerY, float halfInnerW, float halfInnerH, float innerExp,
        byte[] dst)
    {
        float shadowOffsetY = Math.Max(1.0f, s * 0.018f);
        int x0 = Math.Max(0, (int)Math.Floor(startX));
        int y0 = Math.Max(0, (int)Math.Floor(startY + shadowOffsetY));
        int x1 = Math.Min(s - 1, (int)Math.Ceiling(startX + trimW * scale));
        int y1 = Math.Min(s - 1, (int)Math.Ceiling(startY + trimH * scale + shadowOffsetY));

        for (int dy = y0; dy <= y1; dy++)
        {
            float fy = (dy + 0.5f - shadowOffsetY - startY) / scale;
            if (fy < 0 || fy >= trimH) continue;

            float ny = (dy + 0.5f - shadowOffsetY - centerY) / halfInnerH;
            float ay = MathF.Pow(MathF.Abs(ny), innerExp);

            for (int dx = x0; dx <= x1; dx++)
            {
                float fx = (dx + 0.5f - startX) / scale;
                if (fx < 0 || fx >= trimW) continue;

                float mask = 1f;
                if (isHardSquare)
                {
                    float nx = (dx + 0.5f - centerX) / halfInnerW;
                    float dist = MathF.Pow(MathF.Pow(MathF.Abs(nx), innerExp) + ay, 1f / innerExp);
                    float aa = 1.2f / Math.Min(halfInnerW, halfInnerH);
                    if (dist >= 1f + aa) continue;
                    if (dist > 1f - aa)
                        mask = Math.Clamp((1f + aa - dist) / (2f * aa), 0f, 1f);
                }

                int dstIdx = dy * s + dx;
                float outerCov = insideMask[dstIdx];
                if (outerCov <= 0.001f) continue;

                SampleBilinear(srcPx, srcStride, srcW, srcH, minX + fx - 0.5f, minY + fy - 0.5f,
                    out _, out _, out _, out float sa);

                float shA = sa * mask * outerCov * 0.30f;
                if (shA <= 0.002f) continue;

                int p = dstIdx * 4;
                float invA = 1f - shA;
                float da = dst[p + 3] / 255f;
                dst[p] = (byte)Math.Clamp(dst[p] * invA, 0, 255);
                dst[p + 1] = (byte)Math.Clamp(dst[p + 1] * invA, 0, 255);
                dst[p + 2] = (byte)Math.Clamp(dst[p + 2] * invA, 0, 255);
                dst[p + 3] = (byte)Math.Clamp((shA + da * invA) * 255f, 0, 255);
            }
        }
    }

    private static bool DetectHardSquare(byte[] px, int stride, int minX, int minY, int w, int h)
    {
        if (w < 16 || h < 16) return false;
        // Aspect ratio must be roughly square
        float aspect = (float)Math.Min(w, h) / Math.Max(w, h);
        if (aspect < 0.82f) return false;

        int patchW = Math.Max(2, (int)(w * 0.14f));
        int patchH = Math.Max(2, (int)(h * 0.14f));

        double c1 = AvgAlpha(px, stride, minX, minY, patchW, patchH);
        double c2 = AvgAlpha(px, stride, minX + w - patchW, minY, patchW, patchH);
        double c3 = AvgAlpha(px, stride, minX, minY + h - patchH, patchW, patchH);
        double c4 = AvgAlpha(px, stride, minX + w - patchW, minY + h - patchH, patchW, patchH);
        double cornersAvg = (c1 + c2 + c3 + c4) * 0.25;
        if (cornersAvg < 155) return false;

        // Check overall opaque density >= 0.80
        int step = Math.Max(1, Math.Min(w, h) / 24);
        int opaque = 0, total = 0;
        for (int y = 0; y < h; y += step)
        {
            int row = (minY + y) * stride;
            for (int x = 0; x < w; x += step)
            {
                total++;
                if (px[row + (minX + x) * 4 + 3] >= 128) opaque++;
            }
        }
        return total > 0 && (double)opaque / total >= 0.80;
    }

    private static double AvgAlpha(byte[] px, int stride, int x0, int y0, int w, int h)
    {
        long sum = 0;
        int count = 0;
        for (int y = y0; y < y0 + h; y++)
        {
            int row = y * stride;
            for (int x = x0; x < x0 + w; x++)
            {
                sum += px[row + x * 4 + 3];
                count++;
            }
        }
        return count > 0 ? (double)sum / count : 0;
    }

    private static void SampleBilinear(byte[] px, int stride, int w, int h, float fx, float fy,
        out float b, out float g, out float r, out float a)
    {
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, w - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, h - 1);
        int x1 = Math.Clamp(x0 + 1, 0, w - 1);
        int y1 = Math.Clamp(y0 + 1, 0, h - 1);

        float tx = Math.Clamp(fx - x0, 0f, 1f);
        float ty = Math.Clamp(fy - y0, 0f, 1f);

        int i00 = y0 * stride + x0 * 4;
        int i10 = y0 * stride + x1 * 4;
        int i01 = y1 * stride + x0 * 4;
        int i11 = y1 * stride + x1 * 4;

        float w00 = (1f - tx) * (1f - ty);
        float w10 = tx * (1f - ty);
        float w01 = (1f - tx) * ty;
        float w11 = tx * ty;

        float a00 = px[i00 + 3] / 255f;
        float a10 = px[i10 + 3] / 255f;
        float a01 = px[i01 + 3] / 255f;
        float a11 = px[i11 + 3] / 255f;

        a = a00 * w00 + a10 * w10 + a01 * w01 + a11 * w11;
        if (a <= 0.001f)
        {
            b = g = r = 0f;
            return;
        }

        // Premultiplied interpolation prevents dark fringes around transparent icon edges
        b = (px[i00] * a00 * w00 + px[i10] * a10 * w10 + px[i01] * a01 * w01 + px[i11] * a11 * w11) / a;
        g = (px[i00 + 1] * a00 * w00 + px[i10 + 1] * a10 * w10 + px[i01 + 1] * a01 * w01 + px[i11 + 1] * a11 * w11) / a;
        r = (px[i00 + 2] * a00 * w00 + px[i10 + 2] * a10 * w10 + px[i01 + 2] * a01 * w01 + px[i11 + 2] * a11 * w11) / a;
    }

    private static SquircleTemplate BuildTemplate(int s, bool isDock)
    {
        byte[] bgra = new byte[s * s * 4];
        float[] insideMask = new float[s * s];
        float[] sheenMask = new float[s * s];

        float tileSize = s * 0.90f;
        float halfA = tileSize * 0.5f;
        float cx = s * 0.5f;
        float cy = s * 0.49f;
        float shadowCy = cy + s * 0.025f;
        float shadowDecayPx = Math.Max(1.5f, s * 0.035f);
        float rimWidthPx = Math.Max(1.8f, tileSize * 0.034f);

        const float expN = 4.2f;
        float aaWidth = 1.0f / halfA;

        // Layer 2 neutral frosted base (exact #76 measurements)
        float baseRgb = isDock ? 125f : 136f;
        float baseAlpha = isDock ? 45f / 255f : 47f / 255f;

        for (int y = 0; y < s; y++)
        {
            float py = y + 0.5f;
            float ny = (py - cy) / halfA;
            float sy = (py - shadowCy) / halfA;
            float ay = MathF.Pow(MathF.Abs(ny), expN);
            float say = MathF.Pow(MathF.Abs(sy), expN);

            // Top sheen factor (0..38% of tile height -> 14/255 fading linearly to 0)
            float relTop = (py - (cy - halfA)) / tileSize;
            float rawSheen = relTop is >= 0f and <= 0.38f
                ? (14f / 255f) * (1f - relTop / 0.38f)
                : 0f;

            for (int x = 0; x < s; x++)
            {
                float px = x + 0.5f;
                float nx = (px - cx) / halfA;
                float sx = (px - cx) / halfA;

                float distNorm = MathF.Pow(MathF.Pow(MathF.Abs(nx), expN) + ay, 1f / expN);
                float cov = Math.Clamp((1f + aaWidth * 0.5f - distNorm) / aaWidth, 0f, 1f);

                int idx = y * s + x;
                insideMask[idx] = cov;
                sheenMask[idx] = rawSheen * cov;

                float outR = 0f, outG = 0f, outB = 0f, outA = 0f;

                // Layer 1: Soft ambient drop shadow strictly outside the squircle
                if (cov < 0.999f)
                {
                    float shNorm = MathF.Pow(MathF.Pow(MathF.Abs(sx), expN) + say, 1f / expN);
                    if (shNorm > 0.95f)
                    {
                        float outsidePx = Math.Max(0f, (shNorm - 1f) * halfA);
                        float shAlpha = (42f / 255f) * MathF.Exp(-MathF.Pow(outsidePx / shadowDecayPx, 1.45f));
                        // Fade shadow cleanly where tile covers it
                        float visSh = shAlpha * (1f - cov);
                        outA = visSh;
                    }
                }

                // Layer 2 + Layer 3: Liquid glass base + Anisotropic directional specular bevel rim
                if (cov > 0.001f)
                {
                    float r = baseRgb;
                    float g = baseRgb;
                    float b = baseRgb;
                    float a = baseAlpha;

                    // Distance inward from squircle boundary in pixels
                    float distInPx = Math.Max(0f, (1f - distNorm) * halfA);
                    if (distInPx < rimWidthPx * 3.5f)
                    {
                        float theta = MathF.Atan2(ny, nx);
                        float sinT = MathF.Sin(theta);
                        float sin2T = MathF.Sin(2f * theta);
                        // Exact anisotropic specular curve: corners 0.47 > top/bottom 0.41 > sides 0.25
                        float rimPeak = 0.25f + 0.16f * (sinT * sinT) + 0.06f * (sin2T * sin2T);
                        float decay = MathF.Exp(-MathF.Pow(distInPx / rimWidthPx, 1.6f));
                        float rimA = Math.Clamp(rimPeak * decay, 0f, 0.55f);

                        // Blend silver-white (224,224,224) specular rim over neutral glass base
                        float invRim = 1f - rimA;
                        float totalA = rimA + a * invRim;
                        if (totalA > 0.0001f)
                        {
                            float mergedRgb = (224f * rimA + r * a * invRim) / totalA;
                            r = g = b = mergedRgb;
                            a = totalA;
                        }
                    }

                    // Composite tile (cov-weighted) over Layer 1 shadow
                    float tileA = a * cov;
                    float invTile = 1f - tileA;
                    outR = r * tileA + outR * invTile;
                    outG = g * tileA + outG * invTile;
                    outB = b * tileA + outB * invTile;
                    outA = tileA + outA * invTile;
                }

                int p = idx * 4;
                bgra[p] = (byte)Math.Clamp(outB, 0, 255);
                bgra[p + 1] = (byte)Math.Clamp(outG, 0, 255);
                bgra[p + 2] = (byte)Math.Clamp(outR, 0, 255);
                bgra[p + 3] = (byte)Math.Clamp(outA * 255f, 0, 255);
            }
        }

        return new SquircleTemplate
        {
            Size = s,
            BaseBgra = bgra,
            InsideMask = insideMask,
            SheenMask = sheenMask
        };
    }

    private static SquircleTemplate BuildObsidianTemplate(int s)
    {
        byte[] bgra = new byte[s * s * 4];
        float[] insideMask = new float[s * s];
        float[] sheenMask = new float[s * s];

        float tileSize = s * 0.90f;
        float halfA = tileSize * 0.5f;
        float cx = s * 0.5f;
        float cy = s * 0.49f;
        float shadowCy = cy + s * 0.028f;
        float shadowDecayPx = Math.Max(1.8f, s * 0.038f);
        float rimWidthPx = Math.Max(1.6f, tileSize * 0.028f);

        const float expN = 4.2f;
        float aaWidth = 1.0f / halfA;

        for (int y = 0; y < s; y++)
        {
            float py = y + 0.5f;
            float ny = (py - cy) / halfA;
            float sy = (py - shadowCy) / halfA;
            float ay = MathF.Pow(MathF.Abs(ny), expN);
            float say = MathF.Pow(MathF.Abs(sy), expN);

            float relTop = Math.Clamp((py - (cy - halfA)) / tileSize, 0f, 1f);
            float baseR = 39f + (18f - 39f) * relTop; // #272C3D -> #12151F
            float baseG = 44f + (21f - 44f) * relTop;
            float baseB = 61f + (31f - 61f) * relTop;
            float baseA = (242f + (248f - 242f) * relTop) / 255f;

            float sheen = relTop <= 0.34f
                ? (22f / 255f) * (1f - relTop / 0.34f)
                : 0f;

            for (int x = 0; x < s; x++)
            {
                float px = x + 0.5f;
                float nx = (px - cx) / halfA;
                float sx = (px - cx) / halfA;

                float distNorm = MathF.Pow(MathF.Pow(MathF.Abs(nx), expN) + ay, 1f / expN);
                float cov = Math.Clamp((1f + aaWidth * 0.5f - distNorm) / aaWidth, 0f, 1f);

                int idx = y * s + x;
                insideMask[idx] = cov;
                sheenMask[idx] = 0f;

                float outR = 0f, outG = 0f, outB = 0f, outA = 0f;

                if (cov < 0.999f)
                {
                    float shNorm = MathF.Pow(MathF.Pow(MathF.Abs(sx), expN) + say, 1f / expN);
                    if (shNorm > 0.95f)
                    {
                        float outsidePx = Math.Max(0f, (shNorm - 1f) * halfA);
                        float shAlpha = (80f / 255f) * MathF.Exp(-MathF.Pow(outsidePx / shadowDecayPx, 1.45f));
                        outA = shAlpha * (1f - cov);
                    }
                }

                if (cov > 0.001f)
                {
                    float r = baseR;
                    float g = baseG;
                    float b = baseB;
                    float a = baseA;

                    float distInPx = Math.Max(0f, (1f - distNorm) * halfA);
                    if (distInPx < rimWidthPx * 3.2f)
                    {
                        // Top-left directional specular bevel rim matching TaoObsidianIconRenderer
                        float dir = Math.Clamp(0.5f - 0.35f * (nx + ny), 0f, 1f);
                        float rimPeak = 0.09f + 0.24f * dir;
                        float decay = MathF.Exp(-MathF.Pow(distInPx / rimWidthPx, 1.7f));
                        float rimA = Math.Clamp(rimPeak * decay, 0f, 0.36f);

                        float invRim = 1f - rimA;
                        r = 255f * rimA + r * invRim;
                        g = 255f * rimA + g * invRim;
                        b = 255f * rimA + b * invRim;
                        a = Math.Clamp(rimA + a * invRim, 0f, 1f);
                    }

                    if (sheen > 0.001f)
                    {
                        float invS = 1f - sheen;
                        r = 255f * sheen + r * invS;
                        g = 255f * sheen + g * invS;
                        b = 255f * sheen + b * invS;
                    }

                    float tileA = a * cov;
                    float invTile = 1f - tileA;
                    outR = r * tileA + outR * invTile;
                    outG = g * tileA + outG * invTile;
                    outB = b * tileA + outB * invTile;
                    outA = tileA + outA * invTile;
                }

                int p = idx * 4;
                bgra[p] = (byte)Math.Clamp(outB, 0, 255);
                bgra[p + 1] = (byte)Math.Clamp(outG, 0, 255);
                bgra[p + 2] = (byte)Math.Clamp(outR, 0, 255);
                bgra[p + 3] = (byte)Math.Clamp(outA * 255f, 0, 255);
            }
        }

        return new SquircleTemplate
        {
            Size = s,
            BaseBgra = bgra,
            InsideMask = insideMask,
            SheenMask = sheenMask
        };
    }

    private static BitmapSource CompositeNativeBare(
        byte[] srcPx, int srcStride, int srcW, int srcH,
        int minX, int minY, int trimW, int trimH,
        bool isHardSquare, int s)
    {
        byte[] dst = new byte[s * s * 4];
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
        const float innerExp = 4.2f;
        float shadowOffsetY = Math.Max(1.5f, s * 0.02f);

        // Pass 1: Soft silhouette drop shadow (+2% Y)
        for (int dy = 0; dy < s; dy++)
        {
            float fy = (dy + 0.5f - shadowOffsetY - startY) / scale;
            if (fy < 0 || fy >= trimH) continue;
            float ny = (dy + 0.5f - shadowOffsetY - centerY) / halfInnerH;
            float ay = MathF.Pow(MathF.Abs(ny), innerExp);

            for (int dx = 0; dx < s; dx++)
            {
                float fx = (dx + 0.5f - startX) / scale;
                if (fx < 0 || fx >= trimW) continue;
                float mask = 1f;
                if (isHardSquare)
                {
                    float nx = (dx + 0.5f - centerX) / halfInnerW;
                    float dist = MathF.Pow(MathF.Pow(MathF.Abs(nx), innerExp) + ay, 1f / innerExp);
                    float aa = 1.2f / Math.Min(halfInnerW, halfInnerH);
                    if (dist >= 1f + aa) continue;
                    if (dist > 1f - aa) mask = Math.Clamp((1f + aa - dist) / (2f * aa), 0f, 1f);
                }

                SampleBilinear(srcPx, srcStride, srcW, srcH, minX + fx - 0.5f, minY + fy - 0.5f,
                    out _, out _, out _, out float sa);
                float shA = sa * mask * (52f / 255f);
                if (shA <= 0.002f) continue;
                dst[(dy * s + dx) * 4 + 3] = (byte)Math.Clamp(shA * 255f, 0, 255);
            }
        }

        // Pass 2: Main glyph (with squircle clip for hard-square legacy icons)
        int x0 = Math.Max(0, (int)Math.Floor(startX));
        int y0 = Math.Max(0, (int)Math.Floor(startY));
        int x1 = Math.Min(s - 1, (int)Math.Ceiling(startX + drawW));
        int y1 = Math.Min(s - 1, (int)Math.Ceiling(startY + drawH));

        for (int dy = y0; dy <= y1; dy++)
        {
            float fy = (dy + 0.5f - startY) / scale;
            if (fy < 0 || fy >= trimH) continue;
            float ny = (dy + 0.5f - centerY) / halfInnerH;
            float ay = MathF.Pow(MathF.Abs(ny), innerExp);

            for (int dx = x0; dx <= x1; dx++)
            {
                float fx = (dx + 0.5f - startX) / scale;
                if (fx < 0 || fx >= trimW) continue;

                float mask = 1f;
                if (isHardSquare)
                {
                    float nx = (dx + 0.5f - centerX) / halfInnerW;
                    float dist = MathF.Pow(MathF.Pow(MathF.Abs(nx), innerExp) + ay, 1f / innerExp);
                    float aa = 1.2f / Math.Min(halfInnerW, halfInnerH);
                    if (dist >= 1f + aa) continue;
                    if (dist > 1f - aa) mask = Math.Clamp((1f + aa - dist) / (2f * aa), 0f, 1f);
                }

                SampleBilinear(srcPx, srcStride, srcW, srcH, minX + fx - 0.5f, minY + fy - 0.5f,
                    out float sb, out float sg, out float sr, out float sa);
                sa *= mask;
                if (sa <= 0.002f) continue;

                int p = (dy * s + dx) * 4;
                float invA = 1f - sa;
                float da = dst[p + 3] / 255f;
                dst[p] = (byte)Math.Clamp(sb * sa + dst[p] * invA, 0, 255);
                dst[p + 1] = (byte)Math.Clamp(sg * sa + dst[p + 1] * invA, 0, 255);
                dst[p + 2] = (byte)Math.Clamp(sr * sa + dst[p + 2] * invA, 0, 255);
                dst[p + 3] = (byte)Math.Clamp((sa + da * invA) * 255f, 0, 255);
            }
        }

        var wb = BitmapSource.Create(s, s, 96, 96, PixelFormats.Pbgra32, null, dst, s * 4);
        if (wb.CanFreeze) wb.Freeze();
        return wb;
    }
}
