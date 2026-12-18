using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Native;

public static partial class IconCompositor
{
    internal sealed class SquircleTemplate
    {
        public required int Size { get; init; }
        public required byte[] BaseBgra { get; init; }
        public required float[] InsideMask { get; init; }
        public required float[] SheenMask { get; init; }
        public float[]? GlowFalloffMask { get; init; }
        public float[]? LiftFalloffMask { get; init; }
        public int MinInsideY { get; init; }
        public int MaxInsideY { get; init; }
        public int MaxSheenY { get; init; }
        public float? InteriorLuminance { get; init; }
    }

    internal sealed class CustomFrameTemplateSet
    {
        public required string Key { get; init; }
        public required BitmapSource Source { get; init; }
        public ConcurrentDictionary<int, SquircleTemplate> ResizedCache { get; } = new();
    }

    private static readonly ConcurrentDictionary<(int Size, bool IsDock, string Style), SquircleTemplate> TemplateCache = new();
    private static readonly ConditionalWeakTable<BitmapSource, ConcurrentDictionary<int, SquircleTemplate>> InlineCustomFrameCache = new();

    private static SquircleTemplate GetOrBuildInlineCustomFrameTemplate(BitmapSource frameSource, int s)
    {
        var bySize = InlineCustomFrameCache.GetOrCreateValue(frameSource);
        return bySize.GetOrAdd(s, sz => BuildCustomFrameTemplate(frameSource, sz));
    }

    private static SquircleTemplate BuildCustomFrameTemplate(BitmapSource frameSource, int s)
    {
        BitmapSource bgra = frameSource.Format == PixelFormats.Bgra32
            ? frameSource
            : new FormatConvertedBitmap(frameSource, PixelFormats.Bgra32, null, 0);

        int srcW = bgra.PixelWidth;
        int srcH = bgra.PixelHeight;
        int srcStride = srcW * 4;
        int srcByteLen = srcStride * srcH;
        byte[] rentedSrc = ArrayPool<byte>.Shared.Rent(srcByteLen);

        try
        {
            bgra.CopyPixels(rentedSrc, srcStride, 0);
            ReadOnlySpan<byte> srcSpan = rentedSrc.AsSpan(0, srcByteLen);

            byte[] dst = new byte[s * s * 4];
            float[] insideMask = new float[s * s];
            float[] sheenMask = new float[s * s];

            float scaleX = (float)srcW / s;
            float scaleY = (float)srcH / s;

            int opaqueCount = 0;
            long lumSum = 0;
            long lumWeight = 0;

            Span<int> x0Arr = stackalloc int[s];
            Span<int> x1Arr = stackalloc int[s];
            Span<float> txArr = stackalloc float[s];
            for (int x = 0; x < s; x++)
            {
                float fx = (x + 0.5f) * scaleX - 0.5f;
                int ix0 = Math.Clamp((int)MathF.Floor(fx), 0, srcW - 1);
                x0Arr[x] = ix0;
                x1Arr[x] = Math.Min(ix0 + 1, srcW - 1);
                txArr[x] = Math.Clamp(fx - ix0, 0f, 1f);
            }

            for (int y = 0; y < s; y++)
            {
                float fy = (y + 0.5f) * scaleY - 0.5f;
                int iy0 = Math.Clamp((int)MathF.Floor(fy), 0, srcH - 1);
                int iy1 = Math.Min(iy0 + 1, srcH - 1);
                float ty = Math.Clamp(fy - iy0, 0f, 1f);
                int row0 = iy0 * srcW;
                int row1 = iy1 * srcW;

                for (int x = 0; x < s; x++)
                {
                    IconPixelKernels.SampleBilinearPrecomputed(
                        srcSpan, row0, row1, x0Arr[x], x1Arr[x], txArr[x], ty,
                        out float fb, out float fg, out float fr, out float fa);

                    int idx = y * s + x;
                    int p = idx << 2;
                    dst[p] = (byte)Math.Clamp(fb * fa, 0f, 255f);
                    dst[p + 1] = (byte)Math.Clamp(fg * fa, 0f, 255f);
                    dst[p + 2] = (byte)Math.Clamp(fr * fa, 0f, 255f);
                    dst[p + 3] = (byte)Math.Clamp(fa * 255f, 0f, 255f);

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

            if (opaqueCount < s * s * 0.15f)
            {
                FillStandardSquircleMask(insideMask, s);
            }

            ComputeMaskBounds(insideMask, sheenMask, s, out int minInsideY, out int maxInsideY, out int maxSheenY);
            float? interiorLum = lumWeight > 0 ? (float)lumSum / lumWeight : null;
            float[]? liftMask = (interiorLum ?? 128f) < 80f
                ? BuildRadialLiftMask(insideMask, s, maxRadScale: 0.40f)
                : null;

            return new SquircleTemplate
            {
                Size = s,
                BaseBgra = dst,
                InsideMask = insideMask,
                SheenMask = sheenMask,
                LiftFalloffMask = liftMask,
                MinInsideY = minInsideY,
                MaxInsideY = maxInsideY,
                MaxSheenY = maxSheenY,
                InteriorLuminance = interiorLum
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedSrc);
        }
    }

    private static void FillStandardSquircleMask(float[] insideMask, int s)
    {
        float tileSize = s * 0.90f;
        float halfA = tileSize * 0.5f;
        float cx = s * 0.5f;
        float cy = s * 0.49f;
        const float expN = 4.2f;
        float aaWidth = 1.0f / halfA;

        Span<float> axArr = stackalloc float[s];
        for (int x = 0; x < s; x++)
        {
            float nx = (x + 0.5f - cx) / halfA;
            axArr[x] = MathF.Pow(MathF.Abs(nx), expN);
        }

        for (int y = 0; y < s; y++)
        {
            float ny = (y + 0.5f - cy) / halfA;
            float ay = MathF.Pow(MathF.Abs(ny), expN);
            int rowOffset = y * s;
            for (int x = 0; x < s; x++)
            {
                float distNorm = MathF.Pow(axArr[x] + ay, 1f / expN);
                insideMask[rowOffset + x] = Math.Clamp((1f + aaWidth * 0.5f - distNorm) / aaWidth, 0f, 1f);
            }
        }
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

        float baseRgb = isDock ? 125f : 136f;
        float baseAlpha = isDock ? 45f / 255f : 47f / 255f;

        Span<float> nxArr = stackalloc float[s];
        Span<float> axArr = stackalloc float[s];
        for (int x = 0; x < s; x++)
        {
            float nx = (x + 0.5f - cx) / halfA;
            nxArr[x] = nx;
            axArr[x] = MathF.Pow(MathF.Abs(nx), expN);
        }

        for (int y = 0; y < s; y++)
        {
            float py = y + 0.5f;
            float ny = (py - cy) / halfA;
            float sy = (py - shadowCy) / halfA;
            float ay = MathF.Pow(MathF.Abs(ny), expN);
            float say = MathF.Pow(MathF.Abs(sy), expN);

            float relTop = (py - (cy - halfA)) / tileSize;
            float rawSheen = relTop is >= 0f and <= 0.38f
                ? (14f / 255f) * (1f - relTop / 0.38f)
                : 0f;

            for (int x = 0; x < s; x++)
            {
                float nx = nxArr[x];
                float ax = axArr[x];

                float distNorm = MathF.Pow(ax + ay, 1f / expN);
                float cov = Math.Clamp((1f + aaWidth * 0.5f - distNorm) / aaWidth, 0f, 1f);

                int idx = y * s + x;
                insideMask[idx] = cov;
                sheenMask[idx] = rawSheen * cov;

                float outR = 0f, outG = 0f, outB = 0f, outA = 0f;

                if (cov < 0.999f)
                {
                    float shNorm = MathF.Pow(ax + say, 1f / expN);
                    if (shNorm > 0.95f)
                    {
                        float outsidePx = Math.Max(0f, (shNorm - 1f) * halfA);
                        float shAlpha = (42f / 255f) * MathF.Exp(-MathF.Pow(outsidePx / shadowDecayPx, 1.45f));
                        outA = shAlpha * (1f - cov);
                    }
                }

                if (cov > 0.001f)
                {
                    float r = baseRgb;
                    float g = baseRgb;
                    float b = baseRgb;
                    float a = baseAlpha;

                    float distInPx = Math.Max(0f, (1f - distNorm) * halfA);
                    if (distInPx < rimWidthPx * 3.5f)
                    {
                        float theta = MathF.Atan2(ny, nx);
                        float sinT = MathF.Sin(theta);
                        float sin2T = MathF.Sin(2f * theta);
                        float rimPeak = 0.25f + 0.16f * (sinT * sinT) + 0.06f * (sin2T * sin2T);
                        float decay = MathF.Exp(-MathF.Pow(distInPx / rimWidthPx, 1.6f));
                        float rimA = Math.Clamp(rimPeak * decay, 0f, 0.55f);

                        float invRim = 1f - rimA;
                        float totalA = rimA + a * invRim;
                        if (totalA > 0.0001f)
                        {
                            float mergedRgb = (224f * rimA + r * a * invRim) / totalA;
                            r = g = b = mergedRgb;
                            a = totalA;
                        }
                    }

                    float tileA = a * cov;
                    float invTile = 1f - tileA;
                    outR = r * tileA + outR * invTile;
                    outG = g * tileA + outG * invTile;
                    outB = b * tileA + outB * invTile;
                    outA = tileA + outA * invTile;
                }

                int p = idx << 2;
                bgra[p] = (byte)Math.Clamp(outB, 0f, 255f);
                bgra[p + 1] = (byte)Math.Clamp(outG, 0f, 255f);
                bgra[p + 2] = (byte)Math.Clamp(outR, 0f, 255f);
                bgra[p + 3] = (byte)Math.Clamp(outA * 255f, 0f, 255f);
            }
        }

        ComputeMaskBounds(insideMask, sheenMask, s, out int minInsideY, out int maxInsideY, out int maxSheenY);
        return new SquircleTemplate
        {
            Size = s,
            BaseBgra = bgra,
            InsideMask = insideMask,
            SheenMask = sheenMask,
            MinInsideY = minInsideY,
            MaxInsideY = maxInsideY,
            MaxSheenY = maxSheenY
        };
    }

    private static SquircleTemplate BuildObsidianTemplate(int s)
    {
        byte[] bgra = new byte[s * s * 4];
        float[] insideMask = new float[s * s];
        float[] sheenMask = new float[s * s];
        float[] glowMask = new float[s * s];
        float[] liftMask = new float[s * s];

        float tileSize = s * 0.90f;
        float halfA = tileSize * 0.5f;
        float cx = s * 0.5f;
        float cy = s * 0.49f;
        float shadowCy = cy + s * 0.028f;
        float shadowDecayPx = Math.Max(1.8f, s * 0.038f);
        float rimWidthPx = Math.Max(1.6f, tileSize * 0.028f);
        float maxRad = s * 0.42f;

        const float expN = 4.2f;
        float aaWidth = 1.0f / halfA;

        Span<float> nxArr = stackalloc float[s];
        Span<float> axArr = stackalloc float[s];
        Span<float> radDxSq = stackalloc float[s];
        for (int x = 0; x < s; x++)
        {
            float px = x + 0.5f;
            float nx = (px - cx) / halfA;
            nxArr[x] = nx;
            axArr[x] = MathF.Pow(MathF.Abs(nx), expN);
            float dxRad = (px - cx) / maxRad;
            radDxSq[x] = dxRad * dxRad;
        }

        for (int y = 0; y < s; y++)
        {
            float py = y + 0.5f;
            float ny = (py - cy) / halfA;
            float sy = (py - shadowCy) / halfA;
            float ay = MathF.Pow(MathF.Abs(ny), expN);
            float say = MathF.Pow(MathF.Abs(sy), expN);
            float dyRad = (py - cy) / maxRad;
            float dyRadSq = dyRad * dyRad;

            float relTop = Math.Clamp((py - (cy - halfA)) / tileSize, 0f, 1f);
            float baseR = 39f + (18f - 39f) * relTop;
            float baseG = 44f + (21f - 44f) * relTop;
            float baseB = 61f + (31f - 61f) * relTop;
            float baseA = (242f + (248f - 242f) * relTop) / 255f;

            float sheen = relTop <= 0.34f
                ? (22f / 255f) * (1f - relTop / 0.34f)
                : 0f;

            for (int x = 0; x < s; x++)
            {
                float nx = nxArr[x];
                float ax = axArr[x];

                float distNorm = MathF.Pow(ax + ay, 1f / expN);
                float cov = Math.Clamp((1f + aaWidth * 0.5f - distNorm) / aaWidth, 0f, 1f);

                int idx = y * s + x;
                insideMask[idx] = cov;
                sheenMask[idx] = 0f;

                if (cov > 0.001f)
                {
                    float rSq = radDxSq[x] + dyRadSq;
                    if (rSq < 1f)
                    {
                        float oneMinusR = 1f - MathF.Sqrt(rSq);
                        glowMask[idx] = 0.20f * MathF.Pow(oneMinusR, 1.75f) * cov;
                        liftMask[idx] = (44f / 255f) * MathF.Pow(oneMinusR, 1.4f) * cov;
                    }
                }

                float outR = 0f, outG = 0f, outB = 0f, outA = 0f;

                if (cov < 0.999f)
                {
                    float shNorm = MathF.Pow(ax + say, 1f / expN);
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

                int p = idx << 2;
                bgra[p] = (byte)Math.Clamp(outB, 0f, 255f);
                bgra[p + 1] = (byte)Math.Clamp(outG, 0f, 255f);
                bgra[p + 2] = (byte)Math.Clamp(outR, 0f, 255f);
                bgra[p + 3] = (byte)Math.Clamp(outA * 255f, 0f, 255f);
            }
        }

        ComputeMaskBounds(insideMask, sheenMask, s, out int minInsideY, out int maxInsideY, out int maxSheenY);
        return new SquircleTemplate
        {
            Size = s,
            BaseBgra = bgra,
            InsideMask = insideMask,
            SheenMask = sheenMask,
            GlowFalloffMask = glowMask,
            LiftFalloffMask = liftMask,
            MinInsideY = minInsideY,
            MaxInsideY = maxInsideY,
            MaxSheenY = maxSheenY
        };
    }

    private static float[] BuildRadialLiftMask(float[] insideMask, int s, float maxRadScale)
    {
        float[] liftMask = new float[s * s];
        float cx = s * 0.5f;
        float cy = s * 0.49f;
        float maxRad = s * maxRadScale;

        for (int y = 0; y < s; y++)
        {
            float dy = (y + 0.5f - cy) / maxRad;
            float dySq = dy * dy;
            int row = y * s;
            for (int x = 0; x < s; x++)
            {
                int idx = row + x;
                float cov = insideMask[idx];
                if (cov <= 0.001f) continue;

                float dx = (x + 0.5f - cx) / maxRad;
                float rSq = dx * dx + dySq;
                if (rSq >= 1f) continue;

                float oneMinusR = 1f - MathF.Sqrt(rSq);
                liftMask[idx] = (44f / 255f) * MathF.Pow(oneMinusR, 1.4f) * cov;
            }
        }
        return liftMask;
    }

    private static void ComputeMaskBounds(
        float[] insideMask,
        float[] sheenMask,
        int s,
        out int minInsideY,
        out int maxInsideY,
        out int maxSheenY)
    {
        minInsideY = s;
        maxInsideY = -1;
        maxSheenY = -1;

        for (int y = 0; y < s; y++)
        {
            int row = y * s;
            bool rowHasInside = false;
            bool rowHasSheen = false;
            for (int x = 0; x < s; x++)
            {
                if (!rowHasInside && insideMask[row + x] > 0.001f)
                    rowHasInside = true;
                if (!rowHasSheen && sheenMask[row + x] > 0.0005f)
                    rowHasSheen = true;
                if (rowHasInside && rowHasSheen)
                    break;
            }

            if (rowHasInside)
            {
                if (y < minInsideY) minInsideY = y;
                maxInsideY = y;
            }
            if (rowHasSheen)
            {
                maxSheenY = y;
            }
        }

        if (minInsideY > maxInsideY)
        {
            minInsideY = 0;
            maxInsideY = -1;
        }
    }
}
