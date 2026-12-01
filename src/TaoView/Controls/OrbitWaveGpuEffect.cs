using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace TaoView.Controls;

/// <summary>
/// Hardware GPU HLSL ps_3_0 ShaderEffect for Orbit Wave OLED wallpaper (zero WebView2 / Chromium).
/// Compiled once in-memory using system d3dcompiler_47.dll.
/// </summary>
public sealed class OrbitWaveGpuEffect : ShaderEffect
{
    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty(nameof(Input), typeof(OrbitWaveGpuEffect), 0);

    public static readonly DependencyProperty TimeProperty =
        DependencyProperty.Register(nameof(Time), typeof(double), typeof(OrbitWaveGpuEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty ParamsAProperty =
        DependencyProperty.Register(nameof(ParamsA), typeof(Color), typeof(OrbitWaveGpuEffect),
            new UIPropertyMetadata(Color.FromArgb(255, 255, 128, 128), PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty PrimaryColorProperty =
        DependencyProperty.Register(nameof(PrimaryColor), typeof(Color), typeof(OrbitWaveGpuEffect),
            new UIPropertyMetadata(Color.FromRgb(0x3D, 0x7F, 0xFF), PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty SecondaryColorProperty =
        DependencyProperty.Register(nameof(SecondaryColor), typeof(Color), typeof(OrbitWaveGpuEffect),
            new UIPropertyMetadata(Color.FromRgb(0x38, 0xD9, 0xC0), PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty SurfaceColorProperty =
        DependencyProperty.Register(nameof(SurfaceColor), typeof(Color), typeof(OrbitWaveGpuEffect),
            new UIPropertyMetadata(Color.FromRgb(0x0B, 0x0C, 0x10), PixelShaderConstantCallback(4)));

    public static readonly DependencyProperty PointerStateProperty =
        DependencyProperty.Register(nameof(PointerState), typeof(Point), typeof(OrbitWaveGpuEffect),
            new UIPropertyMetadata(new Point(0.5, 0.5), PixelShaderConstantCallback(5)));

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public double Time
    {
        get => (double)GetValue(TimeProperty);
        set => SetValue(TimeProperty, value);
    }

    /// <summary>
    /// Packed normalized scalars: R=brightness/1.5, G=visibility, B=pointerStrength(0 or 1), A=uiProtect(1 or 0).
    /// </summary>
    public Color ParamsA
    {
        get => (Color)GetValue(ParamsAProperty);
        set => SetValue(ParamsAProperty, value);
    }

    public Color PrimaryColor
    {
        get => (Color)GetValue(PrimaryColorProperty);
        set => SetValue(PrimaryColorProperty, value);
    }

    public Color SecondaryColor
    {
        get => (Color)GetValue(SecondaryColorProperty);
        set => SetValue(SecondaryColorProperty, value);
    }

    public Color SurfaceColor
    {
        get => (Color)GetValue(SurfaceColorProperty);
        set => SetValue(SurfaceColorProperty, value);
    }

    public Point PointerState
    {
        get => (Point)GetValue(PointerStateProperty);
        set => SetValue(PointerStateProperty, value);
    }

    public OrbitWaveGpuEffect(PixelShader sharedShader)
    {
        PixelShader = sharedShader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(TimeProperty);
        UpdateShaderValue(ParamsAProperty);
        UpdateShaderValue(PrimaryColorProperty);
        UpdateShaderValue(SecondaryColorProperty);
        UpdateShaderValue(SurfaceColorProperty);
        UpdateShaderValue(PointerStateProperty);
    }
}

internal static class OrbitWaveShaderCompiler
{
    private static readonly object Sync = new();
    private static bool _attempted;
    private static PixelShader? _sharedShader;

    private const string HlslSource = @"
float uTime : register(c0);
float4 uParamsA : register(c1);
float4 uPrimary : register(c2);
float4 uSecondary : register(c3);
float4 uSurface : register(c4);
float4 uPointer : register(c5);

float3 satColor(float3 c, float boost) {
    float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
    return saturate(lum + (c - lum) * boost);
}

float revSmooth(float d, float r) {
    float t = saturate(d / r);
    return 1.0 - (t * t * (3.0 - 2.0 * t));
}

float4 main(float2 uv : TEXCOORD) : COLOR {
    float x = uv.x;
    float y = 1.0 - uv.y;
    float t = uTime;
    float drift = t * 0.040;
    float driftA = t * 0.030;

    float ptrPull = 0.0;
    if (uParamsA.b > 0.5) {
        float dx = x - uPointer.x;
        ptrPull = clamp((uPointer.y - 0.5) * 0.04, -0.02, 0.02) * exp(-dx * dx * 9.0);
    }

    float w1 = sin(x * 6.28318 * 0.72 - drift + 0.3) * 0.075;
    float w2 = sin(x * 6.28318 * 1.48 + drift * 0.65 + 1.4) * 0.028;
    float crest = 0.41 - 0.07 * x + w1 + w2 + ptrPull;
    float dist = y - crest;
    float absD = abs(dist);

    float compA = crest + 0.09 + sin(x * 6.28318 * 0.78 - driftA + 1.8) * 0.045;
    float compB = crest - 0.10 + sin(x * 6.28318 * 0.54 + driftA * 0.72 - 0.8) * 0.055;
    float undertow = 0.24 - 0.03 * x + sin(x * 6.28318 * 0.68 - drift * 0.42 + 2.0) * 0.065 + ptrPull * 0.45;
    float deepC = 0.14 + sin(x * 6.28318 * 0.46 + drift * 0.18 - 1.1) * 0.032;
    float razorC = crest + 0.024 + sin(x * 6.28318 * 0.86 + drift * 0.76) * 0.034;

    float3 richP = satColor(uPrimary.rgb, 1.15);
    float3 richS = satColor(uSecondary.rgb, 1.15);
    float3 richU = satColor(uSurface.rgb, 1.08);

    float3 oledBlack = max(richU * 0.16, 0.004);
    float3 deepInd = max(richU * 0.22, 0.008);
    float3 cUpper = lerp(richP, 0.95, 0.36) * 0.68;
    float3 cLower = lerp(richS, richU, 0.35) * 0.34;
    float3 cRim = (cUpper * 0.72 + 0.32) * 0.65;
    float3 cGlow = lerp(richP, richS, 0.28) * 0.26;
    float3 cRazor = lerp(cUpper, 1.0, 0.52) * 0.58;

    float morph = 0.5 + 0.5 * sin(t * 0.015 + x * 2.2 + sin(y * 5.0));
    float s1 = smoothstep(0.0, 0.75, y) * 0.65;
    float s2 = smoothstep(0.25, 1.0, y) * 0.45;
    float3 bg = lerp(oledBlack, lerp(deepInd, richS * 0.11, morph), s1)
              + lerp(richP * 0.045, richU * 0.07, morph) * s2;

    float3 col = bg;
    col += cUpper * revSmooth(max(dist, 0.0), 0.11);
    col += cLower * revSmooth(max(-dist, 0.0), 0.14);
    col += cRim * revSmooth(absD, 0.012);
    col += cGlow * revSmooth(absD, 0.18);
    col += lerp(richP, richS, 0.45) * (0.14 * revSmooth(abs(y - compA), 0.060));
    col += richS * (0.10 * revSmooth(abs(y - compB), 0.075));
    col += lerp(richS, richP, 0.30) * (0.15 * revSmooth(abs(y - undertow), 0.15));
    col += (richU * 0.35 + richS * 0.65) * (0.08 * revSmooth(abs(y - deepC), 0.085));
    col += cRazor * revSmooth(abs(y - razorC), 0.0024);

    if (uParamsA.a > 0.5) {
        float leftBal = 1.0 - 0.58 * smoothstep(0.64, 0.92, x);
        float topMask = 1.0 - 0.78 * smoothstep(0.89, 1.0, y);
        float botMask = 1.0 - 0.75 * smoothstep(0.11, 0.0, y);
        col *= (leftBal * topMask * botMask);
    }

    float brightness = uParamsA.r * 1.5 * uParamsA.g;
    col *= brightness;
    float ign = frac(52.9829189 * frac(dot(uv * float2(1920.0, 1080.0), float2(0.06711056, 0.00583715))));
    col = saturate(col + (ign - 0.5) / 255.0);
    return float4(col, 1.0);
}
";

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall, PreserveSig = true)]
    private static extern int D3DCompile(
        [MarshalAs(UnmanagedType.LPStr)] string pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    [ComImport, Guid("8BA5FB08-5195-40E2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig] nint GetBufferPointer();
        [PreserveSig] nuint GetBufferSize();
    }

    public static OrbitWaveGpuEffect? CreateEffectOrNull()
    {
        if (!_attempted)
        {
            lock (Sync)
            {
                if (!_attempted)
                {
                    _attempted = true;
                    _sharedShader = TryCompilePixelShader();
                }
            }
        }

        return _sharedShader != null ? new OrbitWaveGpuEffect(_sharedShader) : null;
    }

    private static PixelShader? TryCompilePixelShader()
    {
        nint codePtr = 0;
        nint errPtr = 0;
        try
        {
            byte[] srcBytes = Encoding.ASCII.GetBytes(HlslSource);
            int hr = D3DCompile(HlslSource, (nuint)srcBytes.Length, "OrbitWave.hlsl", 0, 0, "main", "ps_3_0", 0x8000, 0, out codePtr, out errPtr);
            if (hr != 0 || codePtr == 0) return null;

            var blob = (ID3DBlob)Marshal.GetObjectForIUnknown(codePtr);
            int size = checked((int)blob.GetBufferSize());
            byte[] bytecode = new byte[size];
            Marshal.Copy(blob.GetBufferPointer(), bytecode, 0, size);

            var ps = new PixelShader();
            ps.SetStreamSource(new System.IO.MemoryStream(bytecode, writable: false));
            ps.Freeze();
            return ps;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (errPtr != 0) try { Marshal.Release(errPtr); } catch { }
            if (codePtr != 0) try { Marshal.Release(codePtr); } catch { }
        }
    }
}
