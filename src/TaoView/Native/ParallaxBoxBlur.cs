using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TaoView.Native;

/// <summary>
/// Sliding-window O(1)-per-pixel separable box blur (3 passes approximating Gaussian blur)
/// operating on premultiplied BGRA32 pixel buffers with pooled scratch memory and zero
/// managed array retention.
/// </summary>
internal static class ParallaxBoxBlur
{
    private const int StripWidth = 64;
    private const int MinParallelPixels = 65_536;

    // Exact unsigned 16-bit multiply-high + shift reciprocals for divisors 1..17 (sums in 0..4335).
    private static readonly ushort[] RecipMult16 =
    {
        0, 0, 32768, 43691, 16384, 52429, 43691, 37450, 8192,
        58255, 52429, 47663, 43691, 40330, 37450, 34953, 4096, 61681
    };

    private static readonly byte[] RecipShift16 =
    {
        0, 0, 0, 1, 0, 2, 2, 2, 0, 3, 3, 3, 3, 3, 3, 3, 0, 4
    };

    // Exact 32-bit multiply-shift reciprocals (shift = 20) for scalar horizontal pass.
    private static readonly uint[] RecipMult20 =
    {
        0,
        1_048_576, 524_288, 349_526, 262_144, 209_716, 174_763, 149_797, 131_072,
        116_509, 104_858, 95_326, 87_382, 80_660, 74_899, 69_906, 65_536, 61_681
    };

    public static void ApplyGaussianBlurInPlace(uint[] pixels, int w, int h, double sigma)
    {
        if (w <= 0 || h <= 0 || pixels.Length < w * h) return;

        int radius = Math.Clamp((int)Math.Round(sigma * 2.0), 1, 8);
        int len = w * h;
        uint[] tmp = ArrayPool<uint>.Shared.Rent(len);
        try
        {
            bool useParallel = len >= MinParallelPixels && h >= 16 && w >= 64;
            for (int pass = 0; pass < 3; pass++)
            {
                if (useParallel)
                {
                    ParallaxPixelKernels.DispatchHorizontalBlur(pixels, tmp, w, h, radius);
                    ParallaxPixelKernels.DispatchVerticalBlur(tmp, pixels, w, h, radius);
                }
                else
                {
                    BlurHorizontalRange(pixels, tmp, w, 0, h, radius);
                    BlurVerticalRange(tmp, pixels, w, h, 0, w, radius);
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(tmp);
        }
    }

    internal static unsafe void BlurHorizontalRange(uint[] src, uint[] dst, int w, int yStart, int yEnd, int radius)
    {
        fixed (uint* pSrcBase = src)
        fixed (uint* pDstBase = dst)
        {
            int fullSpan = radius * 2 + 1;
            uint fullRecip = RecipMult20[fullSpan];
            bool hasInterior = w > fullSpan;

            for (int y = yStart; y < yEnd; y++)
            {
                uint* pSrc = pSrcBase + y * w;
                uint* pDst = pDstBase + y * w;

                uint sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                int initEnd = Math.Min(w, radius);
                for (int i = 0; i < initEnd; i++)
                {
                    uint p = pSrc[i];
                    sumB += p & 0xFF; sumG += (p >> 8) & 0xFF;
                    sumR += (p >> 16) & 0xFF; sumA += (p >> 24) & 0xFF;
                }

                if (!hasInterior)
                {
                    int count = initEnd;
                    for (int x = 0; x < w; x++)
                    {
                        int right = x + radius;
                        if (right < w)
                        {
                            uint p = pSrc[right];
                            sumB += p & 0xFF; sumG += (p >> 8) & 0xFF;
                            sumR += (p >> 16) & 0xFF; sumA += (p >> 24) & 0xFF;
                            count++;
                        }
                        int left = x - radius - 1;
                        if (left >= 0)
                        {
                            uint p = pSrc[left];
                            sumB -= p & 0xFF; sumG -= (p >> 8) & 0xFF;
                            sumR -= (p >> 16) & 0xFF; sumA -= (p >> 24) & 0xFF;
                            count--;
                        }
                        pDst[x] = PackRecip20(sumB, sumG, sumR, sumA, RecipMult20[count]);
                    }
                    continue;
                }

                int cnt = initEnd;
                for (int x = 0; x <= radius; x++)
                {
                    uint pAdd = pSrc[x + radius];
                    sumB += pAdd & 0xFF; sumG += (pAdd >> 8) & 0xFF;
                    sumR += (pAdd >> 16) & 0xFF; sumA += (pAdd >> 24) & 0xFF;
                    pDst[x] = PackRecip20(sumB, sumG, sumR, sumA, RecipMult20[++cnt]);
                }

                int interiorEnd = w - radius;
                uint* pAddPtr = pSrc + fullSpan;
                uint* pSubPtr = pSrc;
                for (int x = radius + 1; x < interiorEnd; x++)
                {
                    uint pAdd = *pAddPtr++, pSub = *pSubPtr++;
                    sumB += (pAdd & 0xFF) - (pSub & 0xFF);
                    sumG += ((pAdd >> 8) & 0xFF) - ((pSub >> 8) & 0xFF);
                    sumR += ((pAdd >> 16) & 0xFF) - ((pSub >> 16) & 0xFF);
                    sumA += ((pAdd >> 24) & 0xFF) - ((pSub >> 24) & 0xFF);
                    pDst[x] = PackRecip20(sumB, sumG, sumR, sumA, fullRecip);
                }

                cnt = fullSpan;
                for (int x = interiorEnd; x < w; x++)
                {
                    uint pSub = *pSubPtr++;
                    sumB -= pSub & 0xFF; sumG -= (pSub >> 8) & 0xFF;
                    sumR -= (pSub >> 16) & 0xFF; sumA -= (pSub >> 24) & 0xFF;
                    pDst[x] = PackRecip20(sumB, sumG, sumR, sumA, RecipMult20[--cnt]);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PackRecip20(uint sumB, uint sumG, uint sumR, uint sumA, uint rcp) =>
        ((sumB * rcp) >> 20)
        | (((sumG * rcp) >> 20) << 8)
        | (((sumR * rcp) >> 20) << 16)
        | (((sumA * rcp) >> 20) << 24);

    internal static unsafe void BlurVerticalRange(uint[] src, uint[] dst, int w, int h, int xStart, int xEnd, int radius)
    {
        ushort* sums = stackalloc ushort[StripWidth * 4];
        fixed (uint* pSrcBase = src)
        fixed (uint* pDstBase = dst)
        {
            bool useAvx2 = Avx2.IsSupported;
            for (int sx = xStart; sx < xEnd; sx += StripWidth)
            {
                int stripLen = Math.Min(StripWidth, xEnd - sx);
                Unsafe.InitBlock(sums, 0, (uint)(stripLen * 4 * sizeof(ushort)));

                int initRows = Math.Min(h, radius);
                for (int y = 0; y < initRows; y++)
                    AddRowToSums((byte*)(pSrcBase + y * w + sx), sums, stripLen, useAvx2);

                int count = initRows;
                for (int y = 0; y < h; y++)
                {
                    int addY = y + radius;
                    if (addY < h) { AddRowToSums((byte*)(pSrcBase + addY * w + sx), sums, stripLen, useAvx2); count++; }
                    int subY = y - radius - 1;
                    if (subY >= 0) { SubRowFromSums((byte*)(pSrcBase + subY * w + sx), sums, stripLen, useAvx2); count--; }
                    StoreDividedRow(sums, (byte*)(pDstBase + y * w + sx), stripLen, count, useAvx2);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void AddRowToSums(byte* pSrc, ushort* pSums, int pixelCount, bool useAvx2)
    {
        int i = 0, byteCount = pixelCount * 4;
        if (useAvx2)
        {
            for (; i + 16 <= byteCount; i += 16)
            {
                Vector256<ushort> vals = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(pSrc + i)).AsUInt16();
                Avx.Store(pSums + i, Avx2.Add(Avx.LoadVector256(pSums + i), vals));
            }
        }
        for (; i < byteCount; i++) pSums[i] = (ushort)(pSums[i] + pSrc[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void SubRowFromSums(byte* pSrc, ushort* pSums, int pixelCount, bool useAvx2)
    {
        int i = 0, byteCount = pixelCount * 4;
        if (useAvx2)
        {
            for (; i + 16 <= byteCount; i += 16)
            {
                Vector256<ushort> vals = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(pSrc + i)).AsUInt16();
                Avx.Store(pSums + i, Avx2.Subtract(Avx.LoadVector256(pSums + i), vals));
            }
        }
        for (; i < byteCount; i++) pSums[i] = (ushort)(pSums[i] - pSrc[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreAvx2Pack(Vector256<ushort> prod, byte* pDst)
    {
        Vector256<byte> packed = Avx2.PackUnsignedSaturate(prod.AsInt16(), prod.AsInt16());
        Sse2.Store(pDst, Avx2.Permute4x64(packed.AsInt64(), 0b11_01_10_00).GetLower().AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreDividedRow(ushort* pSums, byte* pDst, int pixelCount, int count, bool useAvx2)
    {
        int i = 0, byteCount = pixelCount * 4;
        if (count <= 1) { for (; i < byteCount; i++) pDst[i] = (byte)pSums[i]; return; }

        if (useAvx2)
        {
            Vector256<ushort> multVec = Vector256.Create(RecipMult16[count]);
            switch (RecipShift16[count])
            {
                case 0:
                    for (; i + 16 <= byteCount; i += 16)
                        StoreAvx2Pack(Avx2.MultiplyHigh(Avx.LoadVector256(pSums + i), multVec), pDst + i);
                    break;
                case 1:
                    for (; i + 16 <= byteCount; i += 16)
                        StoreAvx2Pack(Avx2.ShiftRightLogical(Avx2.MultiplyHigh(Avx.LoadVector256(pSums + i), multVec), 1), pDst + i);
                    break;
                case 2:
                    for (; i + 16 <= byteCount; i += 16)
                        StoreAvx2Pack(Avx2.ShiftRightLogical(Avx2.MultiplyHigh(Avx.LoadVector256(pSums + i), multVec), 2), pDst + i);
                    break;
                case 3:
                    for (; i + 16 <= byteCount; i += 16)
                        StoreAvx2Pack(Avx2.ShiftRightLogical(Avx2.MultiplyHigh(Avx.LoadVector256(pSums + i), multVec), 3), pDst + i);
                    break;
                default:
                    for (; i + 16 <= byteCount; i += 16)
                        StoreAvx2Pack(Avx2.ShiftRightLogical(Avx2.MultiplyHigh(Avx.LoadVector256(pSums + i), multVec), 4), pDst + i);
                    break;
            }
        }

        uint rcp = RecipMult20[count];
        for (; i < byteCount; i++) pDst[i] = (byte)((pSums[i] * rcp) >> 20);
    }
}
