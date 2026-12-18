using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TaoView.Native;

/// <summary>
/// Allocation-free Span/SIMD pixel kernels for <see cref="IconCompositor"/>:
/// fast alpha-bound &amp; dominant-color scanning, precomputed-axis bilinear sampling,
/// thresholded Lamé squircle clipping, and precomputed-mask radial glow/tint/sheen blending.
/// </summary>
internal static class IconPixelKernels
{
    private const float InnerExp = 4.2f;
    private const float InvInnerExp = 1f / 4.2f;

    internal readonly record struct IconScanStats(
        int MinX, int MaxX, int MinY, int MaxY,
        float TintR, float TintG, float TintB, float AvgLuminance);

    public static bool ScanTrimAndColorStats(
        ReadOnlySpan<byte> srcPx, int srcW, int srcH, bool computeHue, out IconScanStats stats)
    {
        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(srcPx);
        int minX = srcW, maxX = -1, minY = srcH, maxY = -1;
        long sumR = 0, sumG = 0, sumB = 0, hueWeight = 0, lumSum = 0, lumWeight = 0;
        int vecCount = Vector<uint>.Count;

        for (int y = 0; y < srcH; y++)
        {
            ReadOnlySpan<uint> row = pixels.Slice(y * srcW, srcW);
            int x = 0;

            if (Vector.IsHardwareAccelerated && srcW >= vecCount)
            {
                int limit = srcW - vecCount;
                while (x <= limit)
                {
                    var v = new Vector<uint>(row.Slice(x, vecCount));
                    if (Vector.EqualsAll(v, Vector<uint>.Zero))
                    {
                        x += vecCount;
                        continue;
                    }

                    int blockEnd = x + vecCount;
                    for (; x < blockEnd; x++)
                    {
                        ProcessPixel(row[x], x, y, computeHue,
                            ref minX, ref maxX, ref minY, ref maxY,
                            ref sumR, ref sumG, ref sumB, ref hueWeight,
                            ref lumSum, ref lumWeight);
                    }
                }
            }

            for (; x < srcW; x++)
            {
                ProcessPixel(row[x], x, y, computeHue,
                    ref minX, ref maxX, ref minY, ref maxY,
                    ref sumR, ref sumG, ref sumB, ref hueWeight,
                    ref lumSum, ref lumWeight);
            }
        }

        if (maxX < minX || maxY < minY)
        {
            stats = default;
            return false;
        }

        stats = new IconScanStats(
            minX, maxX, minY, maxY,
            hueWeight > 0 ? (float)sumR / hueWeight : 180f,
            hueWeight > 0 ? (float)sumG / hueWeight : 190f,
            hueWeight > 0 ? (float)sumB / hueWeight : 210f,
            lumWeight > 0 ? (float)lumSum / lumWeight : 180f);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ProcessPixel(
        uint px, int x, int y, bool computeHue,
        ref int minX, ref int maxX, ref int minY, ref int maxY,
        ref long sumR, ref long sumG, ref long sumB, ref long hueWeight,
        ref long lumSum, ref long lumWeight)
    {
        uint a = px >> 24;
        if (a < 12) return;

        if (x < minX) minX = x;
        if (x > maxX) maxX = x;
        if (y < minY) minY = y;
        if (y > maxY) maxY = y;

        if (a >= 120)
        {
            int b = (int)(px & 0xFF);
            int g = (int)((px >> 8) & 0xFF);
            int r = (int)((px >> 16) & 0xFF);
            lumSum += (r * 77 + g * 150 + b * 29) >> 8;
            lumWeight++;

            if (computeHue)
            {
                int maxC = r >= g ? (r >= b ? r : b) : (g >= b ? g : b);
                int minC = r <= g ? (r <= b ? r : b) : (g <= b ? g : b);
                int w = 1 + ((maxC - minC) >> 4);
                sumR += r * w;
                sumG += g * w;
                sumB += b * w;
                hueWeight += w;
            }
        }
    }

    public static bool DetectHardSquare(ReadOnlySpan<byte> px, int stride, int minX, int minY, int w, int h)
    {
        if (w < 16 || h < 16) return false;
        if ((float)Math.Min(w, h) / Math.Max(w, h) < 0.82f) return false;

        int patchW = Math.Max(2, (int)(w * 0.14f));
        int patchH = Math.Max(2, (int)(h * 0.14f));
        double avg = (AvgAlpha(px, stride, minX, minY, patchW, patchH)
            + AvgAlpha(px, stride, minX + w - patchW, minY, patchW, patchH)
            + AvgAlpha(px, stride, minX, minY + h - patchH, patchW, patchH)
            + AvgAlpha(px, stride, minX + w - patchW, minY + h - patchH, patchW, patchH)) * 0.25;
        if (avg < 155.0) return false;

        int step = Math.Max(1, Math.Min(w, h) / 24);
        int opaque = 0, total = 0;
        for (int y = 0; y < h; y += step)
        {
            int row = (minY + y) * stride;
            for (int x = 0; x < w; x += step)
            {
                total++;
                if (px[row + ((minX + x) << 2) + 3] >= 128) opaque++;
            }
        }
        return total > 0 && (double)opaque / total >= 0.80;
    }

    private static double AvgAlpha(ReadOnlySpan<byte> px, int stride, int x0, int y0, int w, int h)
    {
        long sum = 0;
        int count = 0;
        for (int y = y0; y < y0 + h; y++)
        {
            int row = y * stride;
            for (int x = x0; x < x0 + w; x++) { sum += px[row + (x << 2) + 3]; count++; }
        }
        return count > 0 ? (double)sum / count : 0.0;
    }

    public static void ApplyLiquidGlassTint(
        Span<byte> dst, IconCompositor.SquircleTemplate tpl, float tintR, float tintG, float tintB, bool isDock)
    {
        if (tpl.MaxInsideY < tpl.MinInsideY) return;
        float factor = (isDock ? 45f / 255f : 47f / 255f) * 0.09f;
        float addB = tintB * factor, addG = tintG * factor, addR = tintR * factor;
        float[] insideMask = tpl.InsideMask;
        int startIdx = tpl.MinInsideY * tpl.Size;
        int endIdx = (tpl.MaxInsideY + 1) * tpl.Size;

        for (int i = startIdx; i < endIdx; i++)
        {
            float cov = insideMask[i];
            if (cov <= 0.001f) continue;
            int p = i << 2;
            dst[p] = ClampByte(dst[p] + addB * cov);
            dst[p + 1] = ClampByte(dst[p + 1] + addG * cov);
            dst[p + 2] = ClampByte(dst[p + 2] + addR * cov);
        }
    }

    public static void ApplyObsidianGlow(
        Span<byte> dst, IconCompositor.SquircleTemplate tpl, float tintR, float tintG, float tintB, float darkFactor)
    {
        float[]? glowMask = tpl.GlowFalloffMask;
        float[]? liftMask = tpl.LiftFalloffMask;
        if (glowMask is null || tpl.MaxInsideY < tpl.MinInsideY) return;

        int startIdx = tpl.MinInsideY * tpl.Size;
        int endIdx = (tpl.MaxInsideY + 1) * tpl.Size;
        bool hasLift = darkFactor > 0.001f && liftMask is not null;
        const float inv255 = 1f / 255f;

        for (int i = startIdx; i < endIdx; i++)
        {
            float glowA = glowMask[i];
            if (glowA <= 0.0001f) continue;
            int p = i << 2;
            float maxRgb = dst[p + 3];
            float da = maxRgb * inv255;
            float invG = 1f - glowA;
            float gda = glowA * da;
            float b = dst[p] * invG + tintB * gda;
            float g = dst[p + 1] * invG + tintG * gda;
            float r = dst[p + 2] * invG + tintR * gda;

            if (hasLift)
            {
                float lift = darkFactor * liftMask![i] * da;
                b += 235f * lift; g += 240f * lift; r += 250f * lift;
            }

            dst[p] = (byte)Math.Clamp(b, 0f, maxRgb);
            dst[p + 1] = (byte)Math.Clamp(g, 0f, maxRgb);
            dst[p + 2] = (byte)Math.Clamp(r, 0f, maxRgb);
        }
    }

    public static void ApplyCustomFrameLift(Span<byte> dst, IconCompositor.SquircleTemplate tpl, float darkFactor)
    {
        float[]? liftMask = tpl.LiftFalloffMask;
        if (liftMask is null || darkFactor <= 0.001f || tpl.MaxInsideY < tpl.MinInsideY) return;

        int startIdx = tpl.MinInsideY * tpl.Size;
        int endIdx = (tpl.MaxInsideY + 1) * tpl.Size;
        const float inv255 = 1f / 255f;

        for (int i = startIdx; i < endIdx; i++)
        {
            float baseLift = liftMask[i];
            if (baseLift <= 0.0001f) continue;
            int p = i << 2;
            float maxRgb = dst[p + 3];
            float lift = darkFactor * baseLift * (maxRgb * inv255);
            dst[p] = (byte)Math.Clamp(dst[p] + 235f * lift, 0f, maxRgb);
            dst[p + 1] = (byte)Math.Clamp(dst[p + 1] + 240f * lift, 0f, maxRgb);
            dst[p + 2] = (byte)Math.Clamp(dst[p + 2] + 250f * lift, 0f, maxRgb);
        }
    }

    public static void ApplyTopSheen(Span<byte> dst, IconCompositor.SquircleTemplate tpl)
    {
        if (tpl.MaxSheenY < 0) return;
        int endIdx = (tpl.MaxSheenY + 1) * tpl.Size;
        float[] sheenMask = tpl.SheenMask;
        const float inv255 = 1f / 255f;

        for (int i = 0; i < endIdx; i++)
        {
            float sheenA = sheenMask[i];
            if (sheenA <= 0.0005f) continue;
            int p = i << 2;
            float invA = 1f - sheenA;
            float add = 255f * sheenA;
            dst[p] = ClampByte(add + dst[p] * invA);
            dst[p + 1] = ClampByte(add + dst[p + 1] * invA);
            dst[p + 2] = ClampByte(add + dst[p + 2] * invA);
            dst[p + 3] = ClampByte((sheenA + dst[p + 3] * inv255 * invA) * 255f);
        }
    }

    public static void ApplyInnerGlyphDropShadow(
        ReadOnlySpan<byte> srcPx, int srcW, int srcH,
        int minX, int minY, int trimW, int trimH,
        bool isHardSquare, int s, float[]? insideMask,
        float scale, float startX, float startY,
        float centerX, float centerY, float halfInnerW, float halfInnerH,
        float shadowOffsetY, float shadowStrength, Span<byte> dst) =>
        RenderGlyphPass(
            srcPx, srcW, srcH, minX, minY, trimW, trimH,
            isHardSquare, s, insideMask, scale, startX, startY,
            centerX, centerY, halfInnerW, halfInnerH,
            shadowPass: true, shadowOffsetY, shadowStrength, dst);

    public static void CompositeInnerGlyph(
        ReadOnlySpan<byte> srcPx, int srcW, int srcH,
        int minX, int minY, int trimW, int trimH,
        bool isHardSquare, int s, float[]? insideMask,
        float scale, float startX, float startY,
        float centerX, float centerY, float halfInnerW, float halfInnerH,
        Span<byte> dst) =>
        RenderGlyphPass(
            srcPx, srcW, srcH, minX, minY, trimW, trimH,
            isHardSquare, s, insideMask, scale, startX, startY,
            centerX, centerY, halfInnerW, halfInnerH,
            shadowPass: false, shadowOffsetY: 0f, shadowStrength: 0f, dst);

    private static void RenderGlyphPass(
        ReadOnlySpan<byte> srcPx, int srcW, int srcH,
        int minX, int minY, int trimW, int trimH,
        bool isHardSquare, int s, float[]? insideMask,
        float scale, float startX, float startY,
        float centerX, float centerY, float halfInnerW, float halfInnerH,
        bool shadowPass, float shadowOffsetY, float shadowStrength, Span<byte> dst)
    {
        int x0 = Math.Max(0, (int)MathF.Floor(startX));
        int y0 = Math.Max(0, (int)MathF.Floor(startY + shadowOffsetY));
        int x1 = Math.Min(s - 1, (int)MathF.Ceiling(startX + trimW * scale));
        int y1 = Math.Min(s - 1, (int)MathF.Ceiling(startY + trimH * scale + shadowOffsetY));
        int countX = x1 - x0 + 1;
        if (countX <= 0 || y1 < y0) return;

        float invScale = 1f / scale;
        float aa = 1.2f / Math.Min(halfInnerW, halfInnerH);
        float invTwoAa = 1f / (2f * aa);
        float outerBound = 1f + aa;
        float innerThresh = MathF.Pow(Math.Max(0f, 1f - aa), InnerExp);
        float outerThresh = MathF.Pow(outerBound, InnerExp);

        Span<int> sx0 = stackalloc int[countX];
        Span<int> sx1 = stackalloc int[countX];
        Span<float> stx = stackalloc float[countX];
        Span<float> axArr = stackalloc float[countX];
        Span<byte> xValid = stackalloc byte[countX];

        for (int i = 0; i < countX; i++)
        {
            int dx = x0 + i;
            float fx = (dx + 0.5f - startX) * invScale;
            if (fx < 0f || fx >= trimW) continue;

            xValid[i] = 1;
            float sfx = minX + fx - 0.5f;
            int ix0 = Math.Clamp((int)MathF.Floor(sfx), 0, srcW - 1);
            sx0[i] = ix0;
            sx1[i] = Math.Min(ix0 + 1, srcW - 1);
            stx[i] = Math.Clamp(sfx - ix0, 0f, 1f);

            if (isHardSquare)
                axArr[i] = MathF.Pow(MathF.Abs((dx + 0.5f - centerX) / halfInnerW), InnerExp);
        }

        ReadOnlySpan<uint> srcU32 = MemoryMarshal.Cast<byte, uint>(srcPx);
        const float inv255 = 1f / 255f;

        for (int dy = y0; dy <= y1; dy++)
        {
            float fy = (dy + 0.5f - shadowOffsetY - startY) * invScale;
            if (fy < 0f || fy >= trimH) continue;

            float ay = 0f;
            if (isHardSquare)
            {
                ay = MathF.Pow(MathF.Abs((dy + 0.5f - shadowOffsetY - centerY) / halfInnerH), InnerExp);
                if (ay >= outerThresh) continue;
            }

            float sfy = minY + fy - 0.5f;
            int iy0 = Math.Clamp((int)MathF.Floor(sfy), 0, srcH - 1);
            int iy1 = Math.Min(iy0 + 1, srcH - 1);
            float ty = Math.Clamp(sfy - iy0, 0f, 1f);
            int row0 = iy0 * srcW;
            int row1 = iy1 * srcW;
            int dstRow = dy * s;

            for (int i = 0; i < countX; i++)
            {
                if (xValid[i] == 0) continue;

                float mask = 1f;
                if (isHardSquare)
                {
                    float s42 = axArr[i] + ay;
                    if (s42 >= outerThresh) continue;
                    if (s42 > innerThresh)
                        mask = Math.Clamp((outerBound - MathF.Pow(s42, InvInnerExp)) * invTwoAa, 0f, 1f);
                }

                int dstIdx = dstRow + x0 + i;
                float outerCov = insideMask is not null ? insideMask[dstIdx] : 1f;
                if (outerCov <= 0.001f) continue;

                int p = dstIdx << 2;
                if (shadowPass)
                {
                    float shA = SampleBilinearAlpha(srcU32, row0, row1, sx0[i], sx1[i], stx[i], ty)
                        * mask * outerCov * shadowStrength;
                    if (shA <= 0.002f) continue;

                    if (insideMask is null)
                    {
                        dst[p + 3] = ClampByte(shA * 255f);
                    }
                    else
                    {
                        float invA = 1f - shA;
                        dst[p] = ClampByte(dst[p] * invA);
                        dst[p + 1] = ClampByte(dst[p + 1] * invA);
                        dst[p + 2] = ClampByte(dst[p + 2] * invA);
                        dst[p + 3] = ClampByte((shA + dst[p + 3] * inv255 * invA) * 255f);
                    }
                }
                else
                {
                    SampleBilinearU32(srcU32, row0, row1, sx0[i], sx1[i], stx[i], ty,
                        out float sb, out float sg, out float sr, out float sa);
                    sa *= mask * outerCov;
                    if (sa <= 0.002f) continue;

                    float invA = 1f - sa;
                    dst[p] = ClampByte(sb * sa + dst[p] * invA);
                    dst[p + 1] = ClampByte(sg * sa + dst[p + 1] * invA);
                    dst[p + 2] = ClampByte(sr * sa + dst[p + 2] * invA);
                    dst[p + 3] = ClampByte((sa + dst[p + 3] * inv255 * invA) * 255f);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SampleBilinearPrecomputed(
        ReadOnlySpan<byte> srcPx, int row0, int row1, int x0, int x1, float tx, float ty,
        out float b, out float g, out float r, out float a) =>
        SampleBilinearU32(MemoryMarshal.Cast<byte, uint>(srcPx), row0, row1, x0, x1, tx, ty, out b, out g, out r, out a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SampleBilinearU32(
        ReadOnlySpan<uint> pixels, int row0, int row1, int x0, int x1, float tx, float ty,
        out float b, out float g, out float r, out float a)
    {
        uint p00 = pixels[row0 + x0], p10 = pixels[row0 + x1];
        uint p01 = pixels[row1 + x0], p11 = pixels[row1 + x1];
        uint a00i = p00 >> 24, a10i = p10 >> 24, a01i = p01 >> 24, a11i = p11 >> 24;
        if ((a00i | a10i | a01i | a11i) == 0) { b = g = r = a = 0f; return; }

        float itx = 1f - tx, ity = 1f - ty;
        float wa00 = a00i * (itx * ity), wa10 = a10i * (tx * ity);
        float wa01 = a01i * (itx * ty), wa11 = a11i * (tx * ty);
        float aSum255 = wa00 + wa10 + wa01 + wa11;
        a = aSum255 * (1f / 255f);
        if (a <= 0.001f) { b = g = r = 0f; return; }

        float invASum = 1f / aSum255;
        b = ((p00 & 0xFF) * wa00 + (p10 & 0xFF) * wa10 + (p01 & 0xFF) * wa01 + (p11 & 0xFF) * wa11) * invASum;
        g = (((p00 >> 8) & 0xFF) * wa00 + ((p10 >> 8) & 0xFF) * wa10 + ((p01 >> 8) & 0xFF) * wa01 + ((p11 >> 8) & 0xFF) * wa11) * invASum;
        r = (((p00 >> 16) & 0xFF) * wa00 + ((p10 >> 16) & 0xFF) * wa10 + ((p01 >> 16) & 0xFF) * wa01 + ((p11 >> 16) & 0xFF) * wa11) * invASum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SampleBilinearAlpha(
        ReadOnlySpan<uint> pixels, int row0, int row1, int x0, int x1, float tx, float ty)
    {
        uint a00 = pixels[row0 + x0] >> 24, a10 = pixels[row0 + x1] >> 24;
        uint a01 = pixels[row1 + x0] >> 24, a11 = pixels[row1 + x1] >> 24;
        if ((a00 | a10 | a01 | a11) == 0) return 0f;
        float itx = 1f - tx, ity = 1f - ty;
        return (a00 * (itx * ity) + a10 * (tx * ity) + a01 * (itx * ty) + a11 * (tx * ty)) * (1f / 255f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(float v) => v <= 0f ? (byte)0 : (v >= 255f ? (byte)255 : (byte)v);
}
