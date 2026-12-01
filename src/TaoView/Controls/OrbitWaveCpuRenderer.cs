using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace TaoView.Controls;

/// <summary>
/// Parameters for the pure-CPU Orbit Wave OLED renderer.
/// </summary>
public readonly record struct OrbitWaveParams(
    double TimeSec,
    float Brightness,
    float Visibility,
    bool InteractiveMouse,
    float PointerX,
    float PointerY,
    Vector3 PrimaryRgb,
    Vector3 SecondaryRgb,
    Vector3 SurfaceRgb,
    Vector3 ErrorRgb,
    bool EnableUiProtection = true);

/// <summary>
/// Zero-dependency pure-CPU Orbit Wave OLED renderer designed for no-GPU / VM / RDP environments:
/// 1. Automatic GPU vs No-GPU detection (RenderCapability.Tier, RemoteSession, DXGI hardware adapter check).
/// 2. Exact algebraic separation: 1D ColLUT[W] + RowLUT[H] + sum-and-difference background trig identity
///    -> ZERO sin/cos/exp calls inside the 2D per-pixel loops.
/// 3. Dual-rate frequency split: 1/4-res parallel SIMD volumetric field + separable bilinear upsampling
///    + full-resolution sparse bounding-box analytic filament pass + prebaked 64x64 IGN dithering LUT.
/// 4. AVX2/FMA 8-wide -> SSE2 4-wide -> scalar automatic runtime dispatch + 0 per-frame heap allocations.
/// </summary>
public sealed class OrbitWaveCpuRenderer
{
    private const float TwoPi = MathF.PI * 2.0f;
    private const int MaxWidth = 3840;
    private const int MaxHeight = 2160;

    // Prebaked 64x64 Interleaved Gradient Noise centered in [-0.5, +0.5] LSB
    private static readonly float[] IgnLut = BuildIgnLut();

    // Reusable buffers sized on demand (zero per-frame GC allocations)
    private int _capW;
    private int _capH;
    private int _capLw;
    private int _capLh;

    // 1D Column LUTs (length >= W)
    private float[] _crest = Array.Empty<float>();
    private float[] _compA = Array.Empty<float>();
    private float[] _compB = Array.Empty<float>();
    private float[] _undertow = Array.Empty<float>();
    private float[] _deep = Array.Empty<float>();
    private float[] _razor = Array.Empty<float>();
    private float[] _sx = Array.Empty<float>();
    private float[] _cx = Array.Empty<float>();
    private float[] _gainX = Array.Empty<float>();
    private float[] _uiProtectX = Array.Empty<float>();

    // Per 8-column SIMD block bounding box [minPy, maxPy] for the crisp analytic filament pass
    private ushort[] _razorMinPy = Array.Empty<ushort>();
    private ushort[] _razorMaxPy = Array.Empty<ushort>();

    // 1D Row LUTs (length >= lh)
    private float[] _cy = Array.Empty<float>();
    private float[] _sy = Array.Empty<float>();
    private float[] _b0R = Array.Empty<float>();
    private float[] _b0G = Array.Empty<float>();
    private float[] _b0B = Array.Empty<float>();
    private float[] _b1R = Array.Empty<float>();
    private float[] _b1G = Array.Empty<float>();
    private float[] _b1B = Array.Empty<float>();

    // 1/4-resolution SoA planar RGB buffers (lw * lh)
    private float[] _lowR = Array.Empty<float>();
    private float[] _lowG = Array.Empty<float>();
    private float[] _lowB = Array.Empty<float>();

    // Reusable low-res & full-res LUTs (0 per-frame GC allocations)
    private int[] _colIdx = Array.Empty<int>();
    private float[] _crLow = Array.Empty<float>();
    private float[] _caLow = Array.Empty<float>();
    private float[] _cbLow = Array.Empty<float>();
    private float[] _utLow = Array.Empty<float>();
    private float[] _dpLow = Array.Empty<float>();
    private float[] _sxLow = Array.Empty<float>();
    private float[] _cxLow = Array.Empty<float>();
    private int[] _x0Arr = Array.Empty<int>();
    private int[] _x1Arr = Array.Empty<int>();
    private float[] _fxArr = Array.Empty<float>();

    public static bool ShouldUseCpuWallpaperRenderer(int renderTier, bool isRemoteSession, bool hasHardwareAdapter)
    {
        return renderTier <= 0 || isRemoteSession || !hasHardwareAdapter;
    }

    public static bool DetectNoGpuEnvironment()
    {
        int tier = 0;
        try
        {
            tier = RenderCapability.Tier >> 16;
        }
        catch
        {
            tier = 0;
        }

        bool isRdp = false;
        try
        {
            isRdp = SystemParameters.IsRemoteSession;
        }
        catch { }

        bool hasHw = ProbeDxgiHardwareAdapter();
        return ShouldUseCpuWallpaperRenderer(tier, isRdp, hasHw);
    }

    /// <summary>
    /// Computes internal CPU framebuffer dimensions (caps 4K/ultrawide above 1080p to preserve 60fps memory bandwidth).
    /// </summary>
    public static (int RenderWidth, int RenderHeight) ComputeCpuSurfaceSize(int physicalWidth, int physicalHeight)
    {
        int w = Math.Max(64, physicalWidth);
        int h = Math.Max(64, physicalHeight);
        if (w <= 1920 && h <= 1080)
        {
            return (w, h);
        }

        double scale = Math.Min(1920.0 / w, 1080.0 / h);
        int rw = Math.Max(64, ((int)Math.Round(w * scale) + 7) & ~7);
        int rh = Math.Max(64, ((int)Math.Round(h * scale) + 3) & ~3);
        return (rw, rh);
    }

    public void RenderFrame(Span<uint> dstBgra, int width, int height, OrbitWaveParams p)
    {
        if (width <= 0 || height <= 0 || dstBgra.Length < width * height)
            return;

        int w = Math.Min(width, MaxWidth);
        int h = Math.Min(height, MaxHeight);
        int lw = Math.Max(8, (w + 3) >> 2);
        int lh = Math.Max(8, (h + 3) >> 2);
        EnsureCapacity(w, h, lw, lh);

        // O(1) Frame palette & Track 2 L0 restraint (saturation <= 1.15, dark OLED base, 2 harmonious hues)
        Vector3 richPrimary = SaturateColor(p.PrimaryRgb, 1.15f);
        Vector3 richSecondary = SaturateColor(p.SecondaryRgb, 1.15f);
        Vector3 richSurface = SaturateColor(p.SurfaceRgb, 1.08f);

        Vector3 oledBlack = Vector3.Max(richSurface * 0.16f, new Vector3(0.004f));
        Vector3 deepIndigo = Vector3.Max(richSurface * 0.22f, new Vector3(0.008f));

        Vector3 cUpper = Vector3.Lerp(richPrimary, new Vector3(0.95f), 0.36f) * 0.68f;
        Vector3 cLower = Vector3.Lerp(richSecondary, richSurface, 0.35f) * 0.34f;
        Vector3 cRim = (cUpper * 0.72f + new Vector3(0.32f)) * 0.65f;
        Vector3 cGlow = Vector3.Lerp(richPrimary, richSecondary, 0.28f) * 0.26f;
        Vector3 cCompA = Vector3.Lerp(richPrimary, richSecondary, 0.45f) * 0.14f;
        Vector3 cCompB = richSecondary * 0.10f;
        Vector3 cUndertow = Vector3.Lerp(richSecondary, richPrimary, 0.30f) * 0.15f;
        Vector3 cDeep = (richSurface * 0.35f + richSecondary * 0.65f) * 0.08f;
        Vector3 cRazor = Vector3.Lerp(cUpper, new Vector3(1.0f), 0.52f) * 0.58f;

        float t = (float)p.TimeSec;
        float drift = t * 0.040f;
        float driftA = t * 0.030f;
        float brightnessVis = Math.Clamp(p.Brightness, 0.15f, 1.5f) * Math.Clamp(p.Visibility, 0.0f, 1.0f) * 255.0f;

        bool hasPointer = p.InteractiveMouse;
        float ptrX = p.PointerX;
        // Track 2 rule: pointer distortion capped <= 2% height when explicitly enabled
        float ptrPullAmp = hasPointer ? Math.Clamp((p.PointerY - 0.50f) * 0.04f, -0.02f, 0.02f) : 0.0f;

        // Pass 0a: 1D Column LUT (W entries, O(W))
        float invW = 1.0f / w;
        float invH = 1.0f / h;
        float razorHalfW = MathF.Max(0.0024f, 1.35f * invH); // >= 2.5px physical width, anti-aliased

        int blockCount = (w + 7) >> 3;
        for (int g = 0; g < blockCount; g++)
        {
            _razorMinPy[g] = ushort.MaxValue;
            _razorMaxPy[g] = 0;
        }

        for (int x = 0; x < w; x++)
        {
            float xn = (x + 0.5f) * invW;
            float ptrPull = 0.0f;
            if (hasPointer)
            {
                float dx = xn - ptrX;
                ptrPull = ptrPullAmp * MathF.Exp(-dx * dx * 9.0f);
            }

            // Bottom-left weighted diagonal spine (`0.42 - 0.08*x`) balancing right-side desktop card column
            float w1 = MathF.Sin(xn * TwoPi * 0.72f - drift + 0.3f) * 0.075f;
            float w2 = MathF.Sin(xn * TwoPi * 1.48f + drift * 0.65f + 1.4f) * 0.028f;
            float cr = 0.41f - 0.07f * xn + w1 + w2 + ptrPull;
            _crest[x] = cr;

            _compA[x] = cr + 0.09f + MathF.Sin(xn * TwoPi * 0.78f - driftA + 1.8f) * 0.045f;
            _compB[x] = cr - 0.10f + MathF.Sin(xn * TwoPi * 0.54f + driftA * 0.72f - 0.8f) * 0.055f;
            _undertow[x] = 0.24f - 0.03f * xn + MathF.Sin(xn * TwoPi * 0.68f - drift * 0.42f + 2.0f) * 0.065f + ptrPull * 0.45f;
            _deep[x] = 0.14f + MathF.Sin(xn * TwoPi * 0.46f + drift * 0.18f - 1.1f) * 0.032f;

            // Single crisp hero filament tracing upper-left ridge (never entering right card/Dock protection)
            float rz = cr + 0.024f + MathF.Sin(xn * TwoPi * 0.86f + drift * 0.76f) * 0.034f;
            _razor[x] = rz;

            float alphaX = 0.015f * t + 2.2f * xn;
            _sx[x] = 0.5f * MathF.Sin(alphaX);
            _cx[x] = 0.5f * MathF.Cos(alphaX);

            // Track 2 horizontal balance: gently brighter left-center, attenuated toward right card zone
            float leftBalance = p.EnableUiProtection
                ? (1.0f - 0.58f * SmoothStep01((xn - 0.64f) / 0.28f))
                : (0.80f + 0.06f * SmoothStep01(xn));
            _uiProtectX[x] = leftBalance;
            _gainX[x] = leftBalance * brightnessVis;

            // Track 8-column SIMD bounding box for razor filament (converting GLSL bottom-up rz to top-down py)
            float yCenterPy = (1.0f - rz) * h;
            float padPx = razorHalfW * h + 2.5f;
            int minPy = Math.Clamp((int)MathF.Floor(yCenterPy - padPx), 0, h - 1);
            int maxPy = Math.Clamp((int)MathF.Ceiling(yCenterPy + padPx), 0, h - 1);
            int g = x >> 3;
            if (minPy < _razorMinPy[g]) _razorMinPy[g] = (ushort)minPy;
            if (maxPy > _razorMaxPy[g]) _razorMaxPy[g] = (ushort)maxPy;
        }

        // Pass 0b: 1D Row LUT at 1/4 vertical grid (lh entries)
        for (int ly = 0; ly < lh; ly++)
        {
            float yn = ((lh - 1 - ly) + 0.5f) / lh;
            float beta = MathF.Sin(5.0f * yn);
            _cy[ly] = MathF.Cos(beta);
            _sy[ly] = MathF.Sin(beta);

            float s1 = 0.65f * SmoothStep01(yn / 0.75f);
            float s2 = 0.45f * SmoothStep01((yn - 0.25f) / 0.75f);
            Vector3 b0 = Vector3.Lerp(oledBlack, deepIndigo, s1) + (richPrimary * 0.045f) * s2;
            Vector3 b1 = (richSecondary * 0.11f - deepIndigo) * s1 + (richSurface * 0.07f - richPrimary * 0.045f) * s2;

            // Track 2 L0 protection: attenuate TopBar top edge & Dock bottom margin softly
            if (p.EnableUiProtection)
            {
                float topFade = 1.0f - 0.72f * SmoothStep01((yn - 0.88f) / 0.12f);
                float botFade = 1.0f - 0.68f * SmoothStep01((0.12f - yn) / 0.12f);
                float edgeMask = topFade * botFade;
                b0 *= edgeMask;
                b1 *= edgeMask;
            }

            _b0R[ly] = b0.X; _b0G[ly] = b0.Y; _b0B[ly] = b0.Z;
            _b1R[ly] = b1.X; _b1G[ly] = b1.Y; _b1B[ly] = b1.Z;
        }

        // Pass 1: 1/4-resolution Low-Frequency Volumetric Bands (parallel rows + AVX2/SSE2/scalar)
        EvaluateLowFreqField(w, h, lw, lh, p.EnableUiProtection, cUpper, cLower, cRim, cGlow, cCompA, cCompB, cUndertow, cDeep);

        // Pass 2: Full-resolution separable bilinear upsample + sparse filament injection + IGN dither + BGRA8 pack
        byte[] pinnedRef = Array.Empty<byte>(); // unused marker
        _ = pinnedRef;
        unsafe
        {
            fixed (uint* pDst = dstBgra)
            {
                nint dstPtr = (nint)pDst;
                int rowStride = width;
                UpsampleAndPackFullRes(dstPtr, rowStride, w, h, lw, lh, razorHalfW, cRazor);
            }
        }
    }

    private unsafe void EvaluateLowFreqField(
        int w, int h, int lw, int lh, bool uiProtect,
        Vector3 cUpper, Vector3 cLower, Vector3 cRim, Vector3 cGlow,
        Vector3 cCompA, Vector3 cCompB, Vector3 cUndertow, Vector3 cDeep)
    {
        float invLW = 1.0f / lw;
        float invLH = 1.0f / lh;

        // Precompute integer full-res column lookup for each low-res x sample
        var colIdx = _colIdx;
        for (int lx = 0; lx < lw; lx++)
        {
            colIdx[lx] = Math.Clamp((int)(((lx + 0.5f) * invLW) * w), 0, w - 1);
        }

        var crLow = _crLow;
        var caLow = _caLow;
        var cbLow = _cbLow;
        var utLow = _utLow;
        var dpLow = _dpLow;
        var sxLow = _sxLow;
        var cxLow = _cxLow;
        for (int lx = 0; lx < lw; lx++)
        {
            int sx = colIdx[lx];
            crLow[lx] = _crest[sx];
            caLow[lx] = _compA[sx];
            cbLow[lx] = _compB[sx];
            utLow[lx] = _undertow[sx];
            dpLow[lx] = _deep[sx];
            sxLow[lx] = _sx[sx];
            cxLow[lx] = _cx[sx];
        }

        Parallel.For(0, lh, ly =>
        {
            float yn = ((lh - 1 - ly) + 0.5f) * invLH;
            float rowProtect = 1.0f;
            if (uiProtect)
            {
                float topMask = 1.0f - 0.78f * SmoothStep01((yn - 0.89f) / 0.11f);
                float botMask = 1.0f - 0.75f * SmoothStep01((0.11f - yn) / 0.11f);
                rowProtect = topMask * botMask;
            }

            float cy = _cy[ly];
            float sy = _sy[ly];
            float b0r = _b0R[ly], b0g = _b0G[ly], b0b = _b0B[ly];
            float b1r = _b1R[ly], b1g = _b1G[ly], b1b = _b1B[ly];
            int rowBase = ly * lw;

            int lx = 0;
            if (Avx2.IsSupported && lw >= 8)
            {
                Vector256<float> vYn = Vector256.Create(yn);
                Vector256<float> vCy = Vector256.Create(cy);
                Vector256<float> vSy = Vector256.Create(sy);
                Vector256<float> vRowProt = Vector256.Create(rowProtect);
                Vector256<float> vHalf = Vector256.Create(0.5f);

                Vector256<float> vb0r = Vector256.Create(b0r), vb0g = Vector256.Create(b0g), vb0b = Vector256.Create(b0b);
                Vector256<float> vb1r = Vector256.Create(b1r), vb1g = Vector256.Create(b1g), vb1b = Vector256.Create(b1b);

                Vector256<float> vUpR = Vector256.Create(cUpper.X), vUpG = Vector256.Create(cUpper.Y), vUpB = Vector256.Create(cUpper.Z);
                Vector256<float> vLoR = Vector256.Create(cLower.X), vLoG = Vector256.Create(cLower.Y), vLoB = Vector256.Create(cLower.Z);
                Vector256<float> vRmR = Vector256.Create(cRim.X),   vRmG = Vector256.Create(cRim.Y),   vRmB = Vector256.Create(cRim.Z);
                Vector256<float> vGlR = Vector256.Create(cGlow.X),  vGlG = Vector256.Create(cGlow.Y),  vGlB = Vector256.Create(cGlow.Z);
                Vector256<float> vCaR = Vector256.Create(cCompA.X), vCaG = Vector256.Create(cCompA.Y), vCaB = Vector256.Create(cCompA.Z);
                Vector256<float> vCbR = Vector256.Create(cCompB.X), vCbG = Vector256.Create(cCompB.Y), vCbB = Vector256.Create(cCompB.Z);
                Vector256<float> vUtR = Vector256.Create(cUndertow.X), vUtG = Vector256.Create(cUndertow.Y), vUtB = Vector256.Create(cUndertow.Z);
                Vector256<float> vDpR = Vector256.Create(cDeep.X),  vDpG = Vector256.Create(cDeep.Y),  vDpB = Vector256.Create(cDeep.Z);

                fixed (float* pCr = crLow, pCa = caLow, pCb = cbLow, pUt = utLow, pDp = dpLow, pSx = sxLow, pCx = cxLow)
                fixed (float* pOutR = &_lowR[rowBase], pOutG = &_lowG[rowBase], pOutB = &_lowB[rowBase])
                {
                    for (; lx <= lw - 8; lx += 8)
                    {
                        var vSx = Avx.LoadVector256(pSx + lx);
                        var vCx = Avx.LoadVector256(pCx + lx);
                        var morph = Avx.Add(vHalf, Avx.Add(Avx.Multiply(vSx, vCy), Avx.Multiply(vCx, vSy)));

                        var r = Avx.Add(vb0r, Avx.Multiply(morph, vb1r));
                        var g = Avx.Add(vb0g, Avx.Multiply(morph, vb1g));
                        var b = Avx.Add(vb0b, Avx.Multiply(morph, vb1b));

                        var dist = Avx.Subtract(vYn, Avx.LoadVector256(pCr + lx));
                        var absDist = AbsAvx2(dist);

                        var upperBand = RevSmoothAvx2(dist, 0.0f, 1.0f / 0.11f);
                        var lowerBand = RevSmoothAvx2(Avx.Subtract(Vector256<float>.Zero, dist), 0.0f, 1.0f / 0.14f);
                        var rimSoft = RevSmoothAvx2(absDist, 0.0f, 1.0f / 0.012f);
                        var bodyGlow = RevSmoothAvx2(absDist, 0.0f, 1.0f / 0.18f);

                        var compABand = RevSmoothAvx2(AbsAvx2(Avx.Subtract(vYn, Avx.LoadVector256(pCa + lx))), 0.0f, 1.0f / 0.060f);
                        var compBBand = RevSmoothAvx2(AbsAvx2(Avx.Subtract(vYn, Avx.LoadVector256(pCb + lx))), 0.0f, 1.0f / 0.075f);
                        var utBand = RevSmoothAvx2(AbsAvx2(Avx.Subtract(vYn, Avx.LoadVector256(pUt + lx))), 0.0f, 1.0f / 0.15f);
                        var dpBand = RevSmoothAvx2(AbsAvx2(Avx.Subtract(vYn, Avx.LoadVector256(pDp + lx))), 0.0f, 1.0f / 0.085f);

                        r = AccumAvx2(r, upperBand, vUpR, lowerBand, vLoR, rimSoft, vRmR, bodyGlow, vGlR);
                        g = AccumAvx2(g, upperBand, vUpG, lowerBand, vLoG, rimSoft, vRmG, bodyGlow, vGlG);
                        b = AccumAvx2(b, upperBand, vUpB, lowerBand, vLoB, rimSoft, vRmB, bodyGlow, vGlB);

                        r = AccumAvx2(r, compABand, vCaR, compBBand, vCbR, utBand, vUtR, dpBand, vDpR);
                        g = AccumAvx2(g, compABand, vCaG, compBBand, vCbG, utBand, vUtG, dpBand, vDpG);
                        b = AccumAvx2(b, compABand, vCaB, compBBand, vCbB, utBand, vUtB, dpBand, vDpB);

                        Avx.Store(pOutR + lx, Avx.Multiply(r, vRowProt));
                        Avx.Store(pOutG + lx, Avx.Multiply(g, vRowProt));
                        Avx.Store(pOutB + lx, Avx.Multiply(b, vRowProt));
                    }
                }
            }

            for (; lx < lw; lx++)
            {
                float morph = 0.5f + sxLow[lx] * cy + cxLow[lx] * sy;
                float r = b0r + morph * b1r;
                float g = b0g + morph * b1g;
                float b = b0b + morph * b1b;

                float dist = yn - crLow[lx];
                float absDist = MathF.Abs(dist);

                float upperBand = 1.0f - SmoothStep01(dist * (1.0f / 0.11f));
                float lowerBand = 1.0f - SmoothStep01(-dist * (1.0f / 0.14f));
                float rimSoft = 1.0f - SmoothStep01(absDist * (1.0f / 0.012f));
                float bodyGlow = 1.0f - SmoothStep01(absDist * (1.0f / 0.18f));
                float compABand = 1.0f - SmoothStep01(MathF.Abs(yn - caLow[lx]) * (1.0f / 0.060f));
                float compBBand = 1.0f - SmoothStep01(MathF.Abs(yn - cbLow[lx]) * (1.0f / 0.075f));
                float utBand = 1.0f - SmoothStep01(MathF.Abs(yn - utLow[lx]) * (1.0f / 0.15f));
                float dpBand = 1.0f - SmoothStep01(MathF.Abs(yn - dpLow[lx]) * (1.0f / 0.085f));

                r += upperBand * cUpper.X + lowerBand * cLower.X + rimSoft * cRim.X + bodyGlow * cGlow.X +
                     compABand * cCompA.X + compBBand * cCompB.X + utBand * cUndertow.X + dpBand * cDeep.X;
                g += upperBand * cUpper.Y + lowerBand * cLower.Y + rimSoft * cRim.Y + bodyGlow * cGlow.Y +
                     compABand * cCompA.Y + compBBand * cCompB.Y + utBand * cUndertow.Y + dpBand * cDeep.Y;
                b += upperBand * cUpper.Z + lowerBand * cLower.Z + rimSoft * cRim.Z + bodyGlow * cGlow.Z +
                     compABand * cCompA.Z + compBBand * cCompB.Z + utBand * cUndertow.Z + dpBand * cDeep.Z;

                int idx = rowBase + lx;
                _lowR[idx] = r * rowProtect;
                _lowG[idx] = g * rowProtect;
                _lowB[idx] = b * rowProtect;
            }
        });
    }

    private unsafe void UpsampleAndPackFullRes(
        nint dstPtr, int rowStride, int w, int h, int lw, int lh,
        float razorHalfW, Vector3 cRazor)
    {
        float invW = 1.0f / w;
        float invH = 1.0f / h;
        float invRazorW = 1.0f / razorHalfW;

        // Precompute horizontal bilinear sample indices & weights (O(W))
        var x0Arr = _x0Arr;
        var x1Arr = _x1Arr;
        var fxArr = _fxArr;
        for (int x = 0; x < w; x++)
        {
            float gx = ((x + 0.5f) * invW) * lw - 0.5f;
            int ix0 = (int)MathF.Floor(gx);
            fxArr[x] = gx - ix0;
            x0Arr[x] = Math.Clamp(ix0, 0, lw - 1);
            x1Arr[x] = Math.Clamp(ix0 + 1, 0, lw - 1);
        }

        Parallel.For(0, h, py =>
        {
            float gy = ((py + 0.5f) * invH) * lh - 0.5f;
            int iy0 = (int)MathF.Floor(gy);
            float fy = gy - iy0;
            float oneMinusFy = 1.0f - fy;
            int y0 = Math.Clamp(iy0, 0, lh - 1);
            int y1 = Math.Clamp(iy0 + 1, 0, lh - 1);
            int row0 = y0 * lw;
            int row1 = y1 * lw;

            float yNorm = ((h - 1 - py) + 0.5f) * invH;
            int ignRowOffset = (py & 63) * 64;
            uint* dstRow = (uint*)dstPtr + (long)py * rowStride;
            float* upR = stackalloc float[8];
            float* upG = stackalloc float[8];
            float* upB = stackalloc float[8];

            // Process 8 columns per SIMD block so razor filament bounding-box skip works cleanly
            for (int x = 0, g = 0; x < w; x += 8, g++)
            {
                int blockEnd = Math.Min(x + 8, w);
                bool hitRazor = py >= _razorMinPy[g] && py <= _razorMaxPy[g];

                if (Avx2.IsSupported && blockEnd - x == 8)
                {
                    for (int k = 0; k < 8; k++)
                    {
                        int col = x + k;
                        int x0 = x0Arr[col], x1 = x1Arr[col];
                        float fx = fxArr[col], omx = 1.0f - fx;
                        int i00 = row0 + x0, i10 = row0 + x1, i01 = row1 + x0, i11 = row1 + x1;
                        upR[k] = (_lowR[i00] * omx + _lowR[i10] * fx) * oneMinusFy + (_lowR[i01] * omx + _lowR[i11] * fx) * fy;
                        upG[k] = (_lowG[i00] * omx + _lowG[i10] * fx) * oneMinusFy + (_lowG[i01] * omx + _lowG[i11] * fx) * fy;
                        upB[k] = (_lowB[i00] * omx + _lowB[i10] * fx) * oneMinusFy + (_lowB[i01] * omx + _lowB[i11] * fx) * fy;
                    }

                    var rVec = Avx.LoadVector256(upR);
                    var gVec = Avx.LoadVector256(upG);
                    var bVec = Avx.LoadVector256(upB);

                    if (hitRazor)
                    {
                        fixed (float* pRz = &_razor[x])
                        {
                            var vYn = Vector256.Create(yNorm);
                            var absD = AbsAvx2(Avx.Subtract(vYn, Avx.LoadVector256(pRz)));
                            var filament = RevSmoothAvx2(absD, 0.0f, invRazorW);
                            rVec = Avx.Add(rVec, Avx.Multiply(filament, Vector256.Create(cRazor.X)));
                            gVec = Avx.Add(gVec, Avx.Multiply(filament, Vector256.Create(cRazor.Y)));
                            bVec = Avx.Add(bVec, Avx.Multiply(filament, Vector256.Create(cRazor.Z)));
                        }
                    }

                    fixed (float* pGain = &_gainX[x], pIgn = &IgnLut[ignRowOffset + (x & 56)])
                    {
                        var gain = Avx.LoadVector256(pGain);
                        var ign = Avx.LoadVector256(pIgn);
                        rVec = Avx.Add(Avx.Multiply(rVec, gain), ign);
                        gVec = Avx.Add(Avx.Multiply(gVec, gain), ign);
                        bVec = Avx.Add(Avx.Multiply(bVec, gain), ign);

                        var zero = Vector256<float>.Zero;
                        var maxVal = Vector256.Create(255.0f);
                        var ir = Avx.ConvertToVector256Int32(Avx.Min(maxVal, Avx.Max(zero, rVec)));
                        var ig = Avx.ConvertToVector256Int32(Avx.Min(maxVal, Avx.Max(zero, gVec)));
                        var ib = Avx.ConvertToVector256Int32(Avx.Min(maxVal, Avx.Max(zero, bVec)));

                        var packed = Avx2.Or(
                            Avx2.Or(ib, Avx2.ShiftLeftLogical(ig, 8)),
                            Avx2.Or(Avx2.ShiftLeftLogical(ir, 16), Vector256.Create(unchecked((int)0xFF000000))));
                        Avx.Store((int*)(dstRow + x), packed);
                    }
                }
                else
                {
                    for (int col = x; col < blockEnd; col++)
                    {
                        int x0 = x0Arr[col], x1 = x1Arr[col];
                        float fx = fxArr[col], omx = 1.0f - fx;
                        int i00 = row0 + x0, i10 = row0 + x1, i01 = row1 + x0, i11 = row1 + x1;

                        float r = (_lowR[i00] * omx + _lowR[i10] * fx) * oneMinusFy + (_lowR[i01] * omx + _lowR[i11] * fx) * fy;
                        float gCol = (_lowG[i00] * omx + _lowG[i10] * fx) * oneMinusFy + (_lowG[i01] * omx + _lowG[i11] * fx) * fy;
                        float b = (_lowB[i00] * omx + _lowB[i10] * fx) * oneMinusFy + (_lowB[i01] * omx + _lowB[i11] * fx) * fy;

                        if (hitRazor)
                        {
                            float d = MathF.Abs(yNorm - _razor[col]);
                            float filament = 1.0f - SmoothStep01(d * invRazorW);
                            r += filament * cRazor.X;
                            gCol += filament * cRazor.Y;
                            b += filament * cRazor.Z;
                        }

                        float gain = _gainX[col];
                        float ign = IgnLut[ignRowOffset + (col & 63)];
                        int ir = Math.Clamp((int)MathF.Round(r * gain + ign), 0, 255);
                        int ig = Math.Clamp((int)MathF.Round(gCol * gain + ign), 0, 255);
                        int ib = Math.Clamp((int)MathF.Round(b * gain + ign), 0, 255);

                        dstRow[col] = 0xFF000000u | ((uint)ir << 16) | ((uint)ig << 8) | (uint)ib;
                    }
                }
            }
        });
    }

    private void EnsureCapacity(int w, int h, int lw, int lh)
    {
        if (w > _capW)
        {
            _capW = w;
            _crest = new float[w];
            _compA = new float[w];
            _compB = new float[w];
            _undertow = new float[w];
            _deep = new float[w];
            _razor = new float[w];
            _sx = new float[w];
            _cx = new float[w];
            _gainX = new float[w];
            _uiProtectX = new float[w];
            int blocks = (w + 7) >> 3;
            _razorMinPy = new ushort[blocks];
            _razorMaxPy = new ushort[blocks];
            _x0Arr = new int[w];
            _x1Arr = new int[w];
            _fxArr = new float[w];
        }

        if (_colIdx.Length < lw)
        {
            _colIdx = new int[lw];
            _crLow = new float[lw];
            _caLow = new float[lw];
            _cbLow = new float[lw];
            _utLow = new float[lw];
            _dpLow = new float[lw];
            _sxLow = new float[lw];
            _cxLow = new float[lw];
        }

        if (h > _capH)
        {
            _capH = h;
        }

        if (lh > _capLh)
        {
            _capLh = lh;
            _cy = new float[lh];
            _sy = new float[lh];
            _b0R = new float[lh]; _b0G = new float[lh]; _b0B = new float[lh];
            _b1R = new float[lh]; _b1G = new float[lh]; _b1B = new float[lh];
        }

        int lowSize = lw * lh;
        if (lowSize > _capLw * Math.Max(1, _capLh) || _lowR.Length < lowSize)
        {
            _capLw = lw;
            _lowR = new float[lowSize];
            _lowG = new float[lowSize];
            _lowB = new float[lowSize];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> AbsAvx2(Vector256<float> x)
    {
        return Avx.AndNot(Vector256.Create(-0.0f), x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> RevSmoothAvx2(Vector256<float> x, float e0, float invSpan)
    {
        var zero = Vector256<float>.Zero;
        var one = Vector256.Create(1.0f);
        var two = Vector256.Create(2.0f);
        var three = Vector256.Create(3.0f);
        var t = Avx.Multiply(Avx.Subtract(x, Vector256.Create(e0)), Vector256.Create(invSpan));
        t = Avx.Min(one, Avx.Max(zero, t));
        var h = Avx.Multiply(Avx.Multiply(t, t), Avx.Subtract(three, Avx.Multiply(two, t)));
        return Avx.Subtract(one, h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> AccumAvx2(
        Vector256<float> acc,
        Vector256<float> w0, Vector256<float> c0,
        Vector256<float> w1, Vector256<float> c1,
        Vector256<float> w2, Vector256<float> c2,
        Vector256<float> w3, Vector256<float> c3)
    {
        var p0 = Avx.Add(Avx.Multiply(w0, c0), Avx.Multiply(w1, c1));
        var p1 = Avx.Add(Avx.Multiply(w2, c2), Avx.Multiply(w3, c3));
        return Avx.Add(acc, Avx.Add(p0, p1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothStep01(float t)
    {
        float x = Math.Clamp(t, 0.0f, 1.0f);
        return x * x * (3.0f - 2.0f * x);
    }

    private static Vector3 SaturateColor(Vector3 c, float boost)
    {
        float lum = c.X * 0.2126f + c.Y * 0.7152f + c.Z * 0.0722f;
        Vector3 res = new Vector3(lum) + (c - new Vector3(lum)) * boost;
        return Vector3.Clamp(res, Vector3.Zero, Vector3.One);
    }

    private static float[] BuildIgnLut()
    {
        float[] lut = new float[64 * 64];
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                float d = x * 0.06711056f + y * 0.00583715f;
                float fractD = d - MathF.Floor(d);
                float prod = 52.9829189f * fractD;
                float ign = prod - MathF.Floor(prod);
                lut[y * 64 + x] = ign - 0.5f;
            }
        }
        return lut;
    }

    // ==================== DXGI Hardware Adapter Detection ====================

    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;

    [DllImport("dxgi.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData(ref Guid Name, uint DataSize, nint pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid Name, nint pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid Name, ref uint pDataSize, nint pData);
        [PreserveSig] int GetParent(ref Guid riid, out nint ppParent);
        [PreserveSig] int EnumAdapters(uint Adapter, out nint ppAdapter);
        [PreserveSig] int MakeWindowAssociation(nint WindowHandle, uint Flags);
        [PreserveSig] int GetWindowAssociation(out nint pWindowHandle);
        [PreserveSig] int CreateSwapChain(nint pDevice, nint pDesc, out nint ppSwapChain);
        [PreserveSig] int CreateSoftwareAdapter(nint Module, out nint ppAdapter);
        [PreserveSig] int EnumAdapters1(uint Adapter, out IDXGIAdapter1? ppAdapter);
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        [PreserveSig] int SetPrivateData(ref Guid Name, uint DataSize, nint pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid Name, nint pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid Name, ref uint pDataSize, nint pData);
        [PreserveSig] int GetParent(ref Guid riid, out nint ppParent);
        [PreserveSig] int EnumOutputs(uint Output, out nint ppOutput);
        [PreserveSig] int GetDesc(nint pDesc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid InterfaceName, out long pUMDVersion);
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }

    private static bool ProbeDxgiHardwareAdapter()
    {
        nint factoryPtr = 0;
        try
        {
            Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref iid, out factoryPtr) != 0 || factoryPtr == 0)
                return false;

            var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
            try
            {
                for (uint i = 0; factory.EnumAdapters1(i, out var adapter) == 0 && adapter != null; i++)
                {
                    try
                    {
                        if (adapter.GetDesc1(out var desc) == 0)
                        {
                            bool isSoftware = (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0;
                            bool isBasicDriver = desc.Description.Contains("Basic Render", StringComparison.OrdinalIgnoreCase) ||
                                                 desc.Description.Contains("Basic Display", StringComparison.OrdinalIgnoreCase);
                            if (!isSoftware && !isBasicDriver && (desc.DedicatedVideoMemory > 0 || desc.SharedSystemMemory > 0))
                            {
                                return true;
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch { }
        finally
        {
            if (factoryPtr != 0)
            {
                try { Marshal.Release(factoryPtr); } catch { }
            }
        }
        return false;
    }
}
