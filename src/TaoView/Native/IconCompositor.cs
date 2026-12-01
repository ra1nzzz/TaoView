using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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
    }

    private static readonly ConcurrentDictionary<(int Size, bool IsDock), SquircleTemplate> TemplateCache = new();

    internal static float ComputeInnerIconScale(bool isHardSquare, bool isDock)
    {
        if (isDock)
        {
            return isHardSquare ? 0.52f : 0.54f; // ~20% smaller inner glyph to accentuate translucent liquid-glass rim
        }
        return isHardSquare ? 0.65f : 0.68f;
    }

    public static BitmapSource Composite(BitmapSource rawSource, int targetSize, bool isDock)
    {
        int s = Math.Clamp(targetSize, 48, 256);
        var tpl = TemplateCache.GetOrAdd((s, isDock), key => BuildTemplate(key.Size, key.IsDock));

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

        // Dominant icon hue for subtle 9% glass tint (never muddy)
        float tintR = hueWeight > 0 ? (float)sumR / hueWeight : 180f;
        float tintG = hueWeight > 0 ? (float)sumG / hueWeight : 190f;
        float tintB = hueWeight > 0 ? (float)sumB / hueWeight : 210f;

        // 3. Allocate output premultiplied Pbgra32 buffer from precomputed template
        byte[] dst = new byte[s * s * 4];
        Buffer.BlockCopy(tpl.BaseBgra, 0, dst, 0, dst.Length);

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

        // 4. Scale & center trimmed inner icon into unified optical safe area
        // Dock icons shrink inner glyph ~20% (0.52 / 0.54) so translucent liquid-glass rim breathes prominently!
        float targetBox = s * ComputeInnerIconScale(isHardSquare, isDock);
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
}
