using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TaoView.Native;

/// <summary>
/// Specialized zero-allocation pixel kernels and reusable parallel row dispatcher
/// for 2.5D parallax wallpaper compositing (premultiplied BGRA32).
/// </summary>
internal static class ParallaxPixelKernels
{
    private const int MinParallelPixels = 65_536;
    private static readonly int MaxWorkers = Math.Clamp(Environment.ProcessorCount, 1, 12);
    private static RowWorkBatch? _cachedBatch;

    private enum WorkKind : byte
    {
        None, HorizontalBlur, VerticalBlur, CopyBrightness, BrightnessInPlace,
        NoRotationBilinear, GeneralAffineBilinear, IntegerShiftOpaque, IntegerShiftBlend, ClearBuffer
    }

    private struct WorkArgs
    {
        public WorkKind Kind;
        public uint[] Src, Dst;
        public int SrcW, SrcH, OutW, OutH, ClipMinX, ClipMaxX, ClipMinY, ClipMaxY, Dx, Dy, Radius;
        public double Cos, Sin, OutCxTx, OutCyTy, SrcCx, SrcCy, Factor;
        public bool OverwriteDst, FuseBrightness;
    }

    internal static void ClearBuffer(uint[] dst, int outW, int outH)
    {
        int len = outW * outH;
        if (len <= 0) return;
        if (len < 262_144) { Array.Clear(dst, 0, len); return; }
        var args = new WorkArgs { Kind = WorkKind.ClearBuffer, Dst = dst, OutW = outW, OutH = outH };
        DispatchRange(in args, 0, outH, 32);
    }

    internal static void DispatchHorizontalBlur(uint[] src, uint[] dst, int w, int h, int radius)
    {
        var args = new WorkArgs { Kind = WorkKind.HorizontalBlur, Src = src, Dst = dst, OutW = w, OutH = h, Radius = radius };
        DispatchRange(in args, 0, h, 16);
    }

    internal static void DispatchVerticalBlur(uint[] src, uint[] dst, int w, int h, int radius)
    {
        var args = new WorkArgs { Kind = WorkKind.VerticalBlur, Src = src, Dst = dst, OutW = w, OutH = h, Radius = radius };
        DispatchRange(in args, 0, (w + 63) >> 6, 2);
    }

    internal static void CopyIdentityOpaque(uint[] src, uint[] dst, int width, int height, double brightnessFactor, bool applyBrightness)
    {
        int len = width * height;
        if (!applyBrightness) { src.AsSpan(0, len).CopyTo(dst.AsSpan(0, len)); return; }
        if (len < MinParallelPixels) { CopyWithBrightnessRange(src, dst, width, 0, height, brightnessFactor); return; }
        var args = new WorkArgs { Kind = WorkKind.CopyBrightness, Src = src, Dst = dst, OutW = width, OutH = height, Factor = brightnessFactor };
        DispatchRange(in args, 0, height, 32);
    }

    internal static void CompositeIntegerShiftOpaque(
        uint[] src, int srcW, int srcH, uint[] dst, int outW, int outH,
        int dx, int dy, double brightnessFactor, bool applyBrightness)
    {
        int len = outW * outH;
        if (len < MinParallelPixels || (!applyBrightness && len <= 2_200_000))
        {
            IntegerShiftOpaqueRange(src, srcW, srcH, dst, outW, outH, dx, dy, 0, outH, brightnessFactor, applyBrightness);
            return;
        }
        var args = new WorkArgs
        {
            Kind = WorkKind.IntegerShiftOpaque, Src = src, Dst = dst, SrcW = srcW, SrcH = srcH,
            OutW = outW, OutH = outH, Dx = dx, Dy = dy, Factor = brightnessFactor, FuseBrightness = applyBrightness
        };
        DispatchRange(in args, 0, outH, 32);
    }

    internal static void CompositeIntegerShiftBlend(
        uint[] src, int srcW, int srcH, uint[] dst, int outW, int outH,
        int dx, int dy, int clipMinX, int clipMaxX, int clipMinY, int clipMaxY, bool overwriteDst)
    {
        int area = (clipMaxX - clipMinX) * (clipMaxY - clipMinY);
        if (area <= 0) return;
        if (area < MinParallelPixels)
        {
            IntegerShiftBlendRange(src, srcW, srcH, dst, outW, dx, dy, clipMinX, clipMaxX, clipMinY, clipMaxY, overwriteDst);
            return;
        }
        var args = new WorkArgs
        {
            Kind = WorkKind.IntegerShiftBlend, Src = src, Dst = dst, SrcW = srcW, SrcH = srcH, OutW = outW, OutH = outH,
            Dx = dx, Dy = dy, ClipMinX = clipMinX, ClipMaxX = clipMaxX, ClipMinY = clipMinY, ClipMaxY = clipMaxY, OverwriteDst = overwriteDst
        };
        DispatchRange(in args, clipMinY, clipMaxY, 24);
    }

    internal static void CompositeNoRotation(
        uint[] src, int srcW, int srcH, uint[] dst, int outW, int outH,
        double invScale, double outCxTx, double outCyTy, double srcCx, double srcCy,
        int clipMinX, int clipMaxX, int clipMinY, int clipMaxY, bool overwriteDst)
    {
        int area = (clipMaxX - clipMinX) * (clipMaxY - clipMinY);
        if (area <= 0) return;
        if (area < MinParallelPixels)
        {
            NoRotationBilinearRange(src, srcW, srcH, dst, outW, invScale, outCxTx, outCyTy, srcCx, srcCy, clipMinX, clipMaxX, clipMinY, clipMaxY, overwriteDst);
            return;
        }
        var args = new WorkArgs
        {
            Kind = WorkKind.NoRotationBilinear, Src = src, Dst = dst, SrcW = srcW, SrcH = srcH, OutW = outW, OutH = outH,
            Cos = invScale, OutCxTx = outCxTx, OutCyTy = outCyTy, SrcCx = srcCx, SrcCy = srcCy,
            ClipMinX = clipMinX, ClipMaxX = clipMaxX, ClipMinY = clipMinY, ClipMaxY = clipMaxY, OverwriteDst = overwriteDst
        };
        DispatchRange(in args, clipMinY, clipMaxY, 16);
    }

    internal static void CompositeGeneralAffine(
        uint[] src, int srcW, int srcH, uint[] dst, int outW, int outH,
        double cos, double sin, double outCxTx, double outCyTy, double srcCx, double srcCy,
        int clipMinX, int clipMaxX, int clipMinY, int clipMaxY, bool overwriteDst)
    {
        int area = (clipMaxX - clipMinX) * (clipMaxY - clipMinY);
        if (area <= 0) return;
        if (area < MinParallelPixels)
        {
            GeneralAffineBilinearRange(src, srcW, srcH, dst, outW, cos, sin, outCxTx, outCyTy, srcCx, srcCy, clipMinX, clipMaxX, clipMinY, clipMaxY, overwriteDst);
            return;
        }
        var args = new WorkArgs
        {
            Kind = WorkKind.GeneralAffineBilinear, Src = src, Dst = dst, SrcW = srcW, SrcH = srcH, OutW = outW, OutH = outH,
            Cos = cos, Sin = sin, OutCxTx = outCxTx, OutCyTy = outCyTy, SrcCx = srcCx, SrcCy = srcCy,
            ClipMinX = clipMinX, ClipMaxX = clipMaxX, ClipMinY = clipMinY, ClipMaxY = clipMaxY, OverwriteDst = overwriteDst
        };
        DispatchRange(in args, clipMinY, clipMaxY, 16);
    }

    internal static void ApplyBrightnessInPlace(uint[] output, int outW, int outH, double factor)
    {
        factor = Math.Clamp(factor, 0.0, 1.5);
        int len = outW * outH;
        if (factor <= 0.004) { Array.Clear(output, 0, len); return; }
        if (len < MinParallelPixels) { CopyWithBrightnessRange(output, output, outW, 0, outH, factor); return; }
        var args = new WorkArgs { Kind = WorkKind.BrightnessInPlace, Src = output, Dst = output, OutW = outW, OutH = outH, Factor = factor };
        DispatchRange(in args, 0, outH, 32);
    }

    private static void DispatchRange(in WorkArgs args, int start, int end, int minUnitsPerWorker)
    {
        int total = end - start;
        if (total <= 0) return;
        int workers = Math.Min(MaxWorkers, total / Math.Max(1, minUnitsPerWorker));
        if (workers <= 1) { ExecuteSlice(in args, start, end); return; }

        var batch = Interlocked.Exchange(ref _cachedBatch, null) ?? new RowWorkBatch(MaxWorkers);
        try { batch.Run(in args, start, end, workers); }
        finally { Interlocked.CompareExchange(ref _cachedBatch, batch, null); }
    }

    private static void ExecuteSlice(in WorkArgs a, int start, int end)
    {
        switch (a.Kind)
        {
            case WorkKind.HorizontalBlur: ParallaxBoxBlur.BlurHorizontalRange(a.Src, a.Dst, a.OutW, start, end, a.Radius); break;
            case WorkKind.VerticalBlur:
                int xs = start << 6, xe = Math.Min(a.OutW, end << 6);
                if (xs < xe) ParallaxBoxBlur.BlurVerticalRange(a.Src, a.Dst, a.OutW, a.OutH, xs, xe, a.Radius);
                break;
            case WorkKind.CopyBrightness:
            case WorkKind.BrightnessInPlace: CopyWithBrightnessRange(a.Src, a.Dst, a.OutW, start, end, a.Factor); break;
            case WorkKind.IntegerShiftOpaque: IntegerShiftOpaqueRange(a.Src, a.SrcW, a.SrcH, a.Dst, a.OutW, a.OutH, a.Dx, a.Dy, start, end, a.Factor, a.FuseBrightness); break;
            case WorkKind.IntegerShiftBlend: IntegerShiftBlendRange(a.Src, a.SrcW, a.SrcH, a.Dst, a.OutW, a.Dx, a.Dy, a.ClipMinX, a.ClipMaxX, start, end, a.OverwriteDst); break;
            case WorkKind.NoRotationBilinear: NoRotationBilinearRange(a.Src, a.SrcW, a.SrcH, a.Dst, a.OutW, a.Cos, a.OutCxTx, a.OutCyTy, a.SrcCx, a.SrcCy, a.ClipMinX, a.ClipMaxX, start, end, a.OverwriteDst); break;
            case WorkKind.GeneralAffineBilinear: GeneralAffineBilinearRange(a.Src, a.SrcW, a.SrcH, a.Dst, a.OutW, a.Cos, a.Sin, a.OutCxTx, a.OutCyTy, a.SrcCx, a.SrcCy, a.ClipMinX, a.ClipMaxX, start, end, a.OverwriteDst); break;
            case WorkKind.ClearBuffer: Array.Clear(a.Dst, start * a.OutW, (end - start) * a.OutW); break;
        }
    }

    private static unsafe void CopyWithBrightnessRange(uint[] src, uint[] dst, int width, int yStart, int yEnd, double factor)
    {
        bool useQ8 = factor <= 1.0;
        ushort scale = useQ8 ? (ushort)Math.Clamp((int)Math.Round(factor * 256.0), 0, 256) : (ushort)Math.Clamp((int)Math.Round(factor * 128.0), 0, 192);
        fixed (uint* pSrcBase = src)
        fixed (uint* pDstBase = dst)
        {
            byte* pSrc = (byte*)(pSrcBase + yStart * width);
            byte* pDst = (byte*)(pDstBase + yStart * width);
            int byteCount = (yEnd - yStart) * width * 4;
            if (useQ8) ScaleBytesSimdQ8(pSrc, pDst, byteCount, scale);
            else ScaleBytesSimdQ7(pSrc, pDst, byteCount, scale);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ScaleBytesSimdQ8(byte* pSrc, byte* pDst, int byteCount, ushort scale)
    {
        int i = 0;
        if (Avx2.IsSupported && byteCount >= 32)
        {
            Vector256<ushort> sv = Vector256.Create(scale), rv = Vector256.Create((ushort)128);
            for (; i + 32 <= byteCount; i += 32)
            {
                Vector256<ushort> lo = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(Avx2.ConvertToVector256Int16(Sse2.LoadVector128(pSrc + i)).AsUInt16(), sv), rv), 8);
                Vector256<ushort> hi = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(Avx2.ConvertToVector256Int16(Sse2.LoadVector128(pSrc + i + 16)).AsUInt16(), sv), rv), 8);
                Vector256<byte> pk = Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());
                Avx.Store(pDst + i, Avx2.Permute4x64(pk.AsInt64(), 0b11_01_10_00).AsByte());
            }
        }
        else if (Sse2.IsSupported && byteCount >= 16)
        {
            Vector128<byte> z = Vector128<byte>.Zero;
            Vector128<ushort> sv = Vector128.Create(scale), rv = Vector128.Create((ushort)128);
            for (; i + 16 <= byteCount; i += 16)
            {
                Vector128<byte> raw = Sse2.LoadVector128(pSrc + i);
                Vector128<ushort> lo = Sse2.ShiftRightLogical(Sse2.Add(Sse2.MultiplyLow(Sse2.UnpackLow(raw, z).AsUInt16(), sv), rv), 8);
                Vector128<ushort> hi = Sse2.ShiftRightLogical(Sse2.Add(Sse2.MultiplyLow(Sse2.UnpackHigh(raw, z).AsUInt16(), sv), rv), 8);
                Sse2.Store(pDst + i, Sse2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16()));
            }
        }
        for (; i < byteCount; i++) { int v = (pSrc[i] * scale + 128) >> 8; pDst[i] = v > 255 ? (byte)255 : (byte)v; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ScaleBytesSimdQ7(byte* pSrc, byte* pDst, int byteCount, ushort scale)
    {
        int i = 0;
        if (Avx2.IsSupported && byteCount >= 32)
        {
            Vector256<ushort> sv = Vector256.Create(scale), rv = Vector256.Create((ushort)64);
            for (; i + 32 <= byteCount; i += 32)
            {
                Vector256<ushort> lo = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(Avx2.ConvertToVector256Int16(Sse2.LoadVector128(pSrc + i)).AsUInt16(), sv), rv), 7);
                Vector256<ushort> hi = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(Avx2.ConvertToVector256Int16(Sse2.LoadVector128(pSrc + i + 16)).AsUInt16(), sv), rv), 7);
                Vector256<byte> pk = Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());
                Avx.Store(pDst + i, Avx2.Permute4x64(pk.AsInt64(), 0b11_01_10_00).AsByte());
            }
        }
        for (; i < byteCount; i++) { int v = (pSrc[i] * scale + 64) >> 7; pDst[i] = v > 255 ? (byte)255 : (byte)v; }
    }

    private static unsafe void IntegerShiftOpaqueRange(
        uint[] src, int srcW, int srcH, uint[] dst, int outW, int outH,
        int dx, int dy, int yStart, int yEnd, double factor, bool fuseBrightness)
    {
        int dstX0 = Math.Max(0, dx), dstX1 = Math.Min(outW, dx + srcW), copyW = Math.Max(0, dstX1 - dstX0), srcX0 = dstX0 - dx;
        bool useQ8 = factor <= 1.0;
        ushort scale = useQ8 ? (ushort)Math.Clamp((int)Math.Round(factor * 256.0), 0, 256) : (ushort)Math.Clamp((int)Math.Round(factor * 128.0), 0, 192);

        fixed (uint* pSrcBase = src)
        fixed (uint* pDstBase = dst)
        {
            for (int y = yStart; y < yEnd; y++)
            {
                uint* pDstRow = pDstBase + y * outW;
                int sy = y - dy;
                if ((uint)sy >= (uint)srcH || copyW == 0) { Unsafe.InitBlock(pDstRow, 0, (uint)(outW * 4)); continue; }
                if (dstX0 > 0) Unsafe.InitBlock(pDstRow, 0, (uint)(dstX0 * 4));
                uint* pSrcRow = pSrcBase + sy * srcW + srcX0;
                if (fuseBrightness)
                {
                    if (useQ8) ScaleBytesSimdQ8((byte*)pSrcRow, (byte*)(pDstRow + dstX0), copyW * 4, scale);
                    else ScaleBytesSimdQ7((byte*)pSrcRow, (byte*)(pDstRow + dstX0), copyW * 4, scale);
                }
                else Buffer.MemoryCopy(pSrcRow, pDstRow + dstX0, (long)copyW * 4, (long)copyW * 4);
                int rightGap = outW - dstX1;
                if (rightGap > 0) Unsafe.InitBlock(pDstRow + dstX1, 0, (uint)(rightGap * 4));
            }
        }
    }

    private static unsafe void IntegerShiftBlendRange(
        uint[] src, int srcW, int srcH, uint[] dst, int outW,
        int dx, int dy, int clipMinX, int clipMaxX, int yStart, int yEnd, bool overwriteDst)
    {
        int x0 = Math.Max(clipMinX, dx), x1 = Math.Min(clipMaxX, dx + srcW);
        if (x0 >= x1) return;
        fixed (uint* pSrcBase = src)
        fixed (uint* pDstBase = dst)
        {
            int count = x1 - x0;
            for (int y = yStart; y < yEnd; y++)
            {
                int sy = y - dy;
                if ((uint)sy >= (uint)srcH) continue;
                uint* pSrc = pSrcBase + sy * srcW + (x0 - dx);
                uint* pDst = pDstBase + y * outW + x0;
                if (overwriteDst) { Buffer.MemoryCopy(pSrc, pDst, (long)count * 4, (long)count * 4); continue; }
                for (int i = 0; i < count; i++)
                {
                    uint sp = pSrc[i], a = sp >> 24;
                    if (a == 0) continue;
                    pDst[i] = a == 255 ? sp : SrcOverPremul(sp, pDst[i], a);
                }
            }
        }
    }

    private static unsafe void NoRotationBilinearRange(
        uint[] src, int srcW, int srcH, uint[] dst, int outW,
        double invScale, double outCxTx, double outCyTy, double srcCx, double srcCy,
        int clipMinX, int clipMaxX, int yStart, int yEnd, bool overwriteDst)
    {
        long dxsFix = (long)Math.Round(invScale * 65536.0);
        long sxZeroFix = (long)Math.Round((-invScale * outCxTx + srcCx) * 65536.0);
        int maxInteriorX = srcW - 1, maxInteriorY = srcH - 1;

        int intXStart = clipMinX;
        while (intXStart < clipMaxX && (int)((sxZeroFix + intXStart * dxsFix) >> 16) < 0) intXStart++;
        int intXEnd = intXStart;
        if (dxsFix > 0 && maxInteriorX > 0)
        {
            long limitFix = ((long)maxInteriorX << 16) - 1, curFix = sxZeroFix + intXStart * dxsFix;
            if (curFix <= limitFix) intXEnd = (int)Math.Min((long)clipMaxX, intXStart + (limitFix - curFix) / dxsFix + 1);
        }

        fixed (uint* pSrcBase = src)
        fixed (uint* pDstBase = dst)
        {
            for (int y = yStart; y < yEnd; y++)
            {
                uint* pDstRow = pDstBase + y * outW;
                double sy = invScale * (y - outCyTy) + srcCy;
                int y0 = (int)Math.Floor(sy);
                if (y0 < -1 || y0 >= srcH)
                {
                    if (overwriteDst) Unsafe.InitBlock(pDstRow + clipMinX, 0, (uint)((clipMaxX - clipMinX) * 4));
                    continue;
                }

                uint fy = (uint)Math.Clamp((int)Math.Round((sy - y0) * 256.0), 0, 256), iy = 256u - fy;
                bool yInterior = (uint)y0 < (uint)maxInteriorY;
                uint* pRow0 = (uint)y0 < (uint)srcH ? pSrcBase + y0 * srcW : null;
                uint* pRow1 = (uint)(y0 + 1) < (uint)srcH ? pSrcBase + (y0 + 1) * srcW : null;

                if (yInterior && intXEnd > intXStart)
                {
                    if (intXStart > clipMinX) NoRotationEdgeSegment(pRow0, pRow1, srcW, pDstRow, sxZeroFix, dxsFix, clipMinX, intXStart, fy, iy, overwriteDst);
                    long sxFix = sxZeroFix + intXStart * dxsFix;
                    if (overwriteDst)
                    {
                        for (int x = intXStart; x < intXEnd; x++, sxFix += dxsFix)
                        {
                            int x0 = (int)(sxFix >> 16);
                            ulong t2 = *(ulong*)(pRow0 + x0), b2 = *(ulong*)(pRow1 + x0);
                            if (((t2 | b2) & 0xFF000000_FF000000UL) == 0) { pDstRow[x] = 0; continue; }
                            uint sp = BilinearSwar((uint)t2, (uint)(t2 >> 32), (uint)b2, (uint)(b2 >> 32), (uint)(((sxFix & 0xFFFF) + 128) >> 8), fy, iy);
                            pDstRow[x] = (sp & 0xFF000000u) == 0 ? 0u : sp;
                        }
                    }
                    else
                    {
                        for (int x = intXStart; x < intXEnd; x++, sxFix += dxsFix)
                        {
                            int x0 = (int)(sxFix >> 16);
                            ulong t2 = *(ulong*)(pRow0 + x0), b2 = *(ulong*)(pRow1 + x0);
                            if (((t2 | b2) & 0xFF000000_FF000000UL) == 0) continue;
                            uint sp = BilinearSwar((uint)t2, (uint)(t2 >> 32), (uint)b2, (uint)(b2 >> 32), (uint)(((sxFix & 0xFFFF) + 128) >> 8), fy, iy);
                            uint a = sp >> 24;
                            if (a == 0) continue;
                            pDstRow[x] = a == 255 ? sp : SrcOverPremul(sp, pDstRow[x], a);
                        }
                    }
                    if (intXEnd < clipMaxX) NoRotationEdgeSegment(pRow0, pRow1, srcW, pDstRow, sxZeroFix, dxsFix, intXEnd, clipMaxX, fy, iy, overwriteDst);
                }
                else NoRotationEdgeSegment(pRow0, pRow1, srcW, pDstRow, sxZeroFix, dxsFix, clipMinX, clipMaxX, fy, iy, overwriteDst);
            }
        }
    }

    private static unsafe void NoRotationEdgeSegment(
        uint* pRow0, uint* pRow1, int srcW, uint* pDstRow,
        long sxZeroFix, long dxsFix, int xStart, int xEnd, uint fy, uint iy, bool overwriteDst)
    {
        long sxFix = sxZeroFix + xStart * dxsFix;
        for (int x = xStart; x < xEnd; x++, sxFix += dxsFix)
        {
            int x0 = (int)(sxFix >> 16);
            if (x0 < -1 || x0 >= srcW) { if (overwriteDst) pDstRow[x] = 0; continue; }
            uint c00 = (pRow0 != null && (uint)x0 < (uint)srcW) ? pRow0[x0] : 0u;
            uint c10 = (pRow0 != null && (uint)(x0 + 1) < (uint)srcW) ? pRow0[x0 + 1] : 0u;
            uint c01 = (pRow1 != null && (uint)x0 < (uint)srcW) ? pRow1[x0] : 0u;
            uint c11 = (pRow1 != null && (uint)(x0 + 1) < (uint)srcW) ? pRow1[x0 + 1] : 0u;
            if (((c00 | c10 | c01 | c11) & 0xFF000000u) == 0) { if (overwriteDst) pDstRow[x] = 0; continue; }
            uint sp = BilinearSwar(c00, c10, c01, c11, (uint)(((sxFix & 0xFFFF) + 128) >> 8), fy, iy);
            uint a = sp >> 24;
            if (a == 0) { if (overwriteDst) pDstRow[x] = 0; continue; }
            pDstRow[x] = (overwriteDst || a == 255) ? sp : SrcOverPremul(sp, pDstRow[x], a);
        }
    }

    private static unsafe void GeneralAffineBilinearRange(
        uint[] src, int srcW, int srcH, uint[] dst, int outW,
        double cos, double sin, double outCxTx, double outCyTy, double srcCx, double srcCy,
        int clipMinX, int clipMaxX, int yStart, int yEnd, bool overwriteDst)
    {
        long dxsFix = (long)Math.Round(cos * 65536.0), dysFix = (long)Math.Round(-sin * 65536.0);
        int maxInteriorX = srcW - 1, maxInteriorY = srcH - 1;

        fixed (uint* pSrcBase = src)
        fixed (uint* pDstBase = dst)
        {
            for (int y = yStart; y < yEnd; y++)
            {
                double oy = y - outCyTy;
                long sxFix = (long)Math.Round((sin * oy - cos * outCxTx + srcCx + clipMinX * cos) * 65536.0);
                long syFix = (long)Math.Round((cos * oy + sin * outCxTx + srcCy - clipMinX * sin) * 65536.0);
                uint* pDstRow = pDstBase + y * outW;

                for (int x = clipMinX; x < clipMaxX; x++, sxFix += dxsFix, syFix += dysFix)
                {
                    int x0 = (int)(sxFix >> 16), y0 = (int)(syFix >> 16);
                    uint sp;
                    if ((uint)x0 < (uint)maxInteriorX && (uint)y0 < (uint)maxInteriorY)
                    {
                        uint* pRow0 = pSrcBase + y0 * srcW + x0;
                        ulong t2 = *(ulong*)pRow0, b2 = *(ulong*)(pRow0 + srcW);
                        if (((t2 | b2) & 0xFF000000_FF000000UL) == 0) { if (overwriteDst) pDstRow[x] = 0; continue; }
                        uint fx = (uint)(((sxFix & 0xFFFF) + 128) >> 8), fy = (uint)(((syFix & 0xFFFF) + 128) >> 8);
                        sp = BilinearSwar((uint)t2, (uint)(t2 >> 32), (uint)b2, (uint)(b2 >> 32), fx, fy, 256u - fy);
                    }
                    else
                    {
                        if (x0 < -1 || y0 < -1 || x0 >= srcW || y0 >= srcH) { if (overwriteDst) pDstRow[x] = 0; continue; }
                        uint c00 = SampleEdge(pSrcBase, srcW, srcH, x0, y0);
                        uint c10 = SampleEdge(pSrcBase, srcW, srcH, x0 + 1, y0);
                        uint c01 = SampleEdge(pSrcBase, srcW, srcH, x0, y0 + 1);
                        uint c11 = SampleEdge(pSrcBase, srcW, srcH, x0 + 1, y0 + 1);
                        if (((c00 | c10 | c01 | c11) & 0xFF000000u) == 0) { if (overwriteDst) pDstRow[x] = 0; continue; }
                        uint fx = (uint)(((sxFix & 0xFFFF) + 128) >> 8), fy = (uint)(((syFix & 0xFFFF) + 128) >> 8);
                        sp = BilinearSwar(c00, c10, c01, c11, fx, fy, 256u - fy);
                    }
                    uint a = sp >> 24;
                    if (a == 0) { if (overwriteDst) pDstRow[x] = 0; continue; }
                    pDstRow[x] = (overwriteDst || a == 255) ? sp : SrcOverPremul(sp, pDstRow[x], a);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe uint SampleEdge(uint* pSrc, int w, int h, int x, int y) =>
        ((uint)x < (uint)w && (uint)y < (uint)h) ? pSrc[y * w + x] : 0u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint BilinearSwar(uint c00, uint c10, uint c01, uint c11, uint fx, uint fy, uint iy)
    {
        uint ix = 256u - fx;
        ulong br0 = (((ulong)(c00 & 0x00FF00FFu) * ix + (ulong)(c10 & 0x00FF00FFu) * fx) >> 8) & 0x00FF00FFUL;
        ulong br1 = (((ulong)(c01 & 0x00FF00FFu) * ix + (ulong)(c11 & 0x00FF00FFu) * fx) >> 8) & 0x00FF00FFUL;
        ulong br = ((br0 * iy + br1 * fy + 0x00800080UL) >> 8) & 0x00FF00FFUL;

        ulong ag0 = (((ulong)((c00 >> 8) & 0x00FF00FFu) * ix + (ulong)((c10 >> 8) & 0x00FF00FFu) * fx) >> 8) & 0x00FF00FFUL;
        ulong ag1 = (((ulong)((c01 >> 8) & 0x00FF00FFu) * ix + (ulong)((c11 >> 8) & 0x00FF00FFu) * fx) >> 8) & 0x00FF00FFUL;
        ulong ag = ((ag0 * iy + ag1 * fy + 0x00800080UL) >> 8) & 0x00FF00FFUL;
        return (uint)(br | (ag << 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SrcOverPremul(uint src, uint dst, uint srcA)
    {
        uint inv = 255u - srcA;
        ulong tBr = (ulong)(dst & 0x00FF00FFu) * inv + 0x00800080UL;
        ulong dBr = ((tBr + ((tBr >> 8) & 0x00FF00FFUL)) >> 8) & 0x00FF00FFUL;
        ulong tAg = (ulong)((dst >> 8) & 0x00FF00FFu) * inv + 0x00800080UL;
        ulong dAg = ((tAg + ((tAg >> 8) & 0x00FF00FFUL)) >> 8) & 0x00FF00FFUL;

        uint b = (src & 0xFFu) + (uint)(dBr & 0xFFu);
        uint r = ((src >> 16) & 0xFFu) + (uint)((dBr >> 16) & 0xFFu);
        uint g = ((src >> 8) & 0xFFu) + (uint)(dAg & 0xFFu);
        uint a = srcA + (uint)((dAg >> 16) & 0xFFu);
        return (b > 255u ? 255u : b) | ((g > 255u ? 255u : g) << 8) | ((r > 255u ? 255u : r) << 16) | ((a > 255u ? 255u : a) << 24);
    }

    private sealed class RowWorkBatch
    {
        private readonly WorkerItem[] _workers;
        private readonly ManualResetEventSlim _done = new(false);
        private WorkArgs _args;
        private int _remaining;
        private Exception? _error;

        public RowWorkBatch(int maxWorkers)
        {
            _workers = new WorkerItem[Math.Max(1, maxWorkers - 1)];
            for (int i = 0; i < _workers.Length; i++) _workers[i] = new WorkerItem(this);
        }

        public void Run(in WorkArgs args, int start, int end, int workerCount)
        {
            _args = args;
            _error = null;
            int total = end - start, queued = workerCount - 1;
            _remaining = queued;
            _done.Reset();

            int chunk = total / workerCount, rem = total % workerCount;
            int selfEnd = start + chunk + (rem > 0 ? 1 : 0);
            int cursor = selfEnd;

            for (int i = 0; i < queued; i++)
            {
                int nextEnd = cursor + chunk + ((i + 1) < rem ? 1 : 0);
                var w = _workers[i];
                w.Start = cursor; w.End = nextEnd; cursor = nextEnd;
                ThreadPool.UnsafeQueueUserWorkItem(w, preferLocal: false);
            }

            try { ExecuteSlice(in _args, start, selfEnd); }
            catch (Exception ex) { Interlocked.CompareExchange(ref _error, ex, null); }

            if (Volatile.Read(ref _remaining) > 0) _done.Wait();
            _args = default;
            if (_error is not null) throw _error;
        }

        private void RunWorker(int start, int end)
        {
            try { ExecuteSlice(in _args, start, end); }
            catch (Exception ex) { Interlocked.CompareExchange(ref _error, ex, null); }
            finally { if (Interlocked.Decrement(ref _remaining) == 0) _done.Set(); }
        }

        private sealed class WorkerItem(RowWorkBatch owner) : IThreadPoolWorkItem
        {
            public int Start, End;
            public void Execute() => owner.RunWorker(Start, End);
        }
    }
}
