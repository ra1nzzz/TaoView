using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace TaoView.Controls;

/// <summary>
/// Managed wrapper for <c>Shaders/LiquidGlassRefraction.ps</c> (ps_3_0).
/// The CPU-baked <see cref="GlisseRimOverlay"/> remains the fallback when this effect
/// is unavailable (High Contrast, software rendering, or no backdrop source).
/// </summary>
public sealed class LiquidGlassRefractionEffect : ShaderEffect
{
    private static readonly PixelShader SharedShader = LoadShader("LiquidGlassRefraction.ps");

    internal static PixelShader LoadShader(string fileName)
    {
        var shader = new PixelShader
        {
            UriSource = new Uri(
                $"pack://application:,,,/TaoView;component/Shaders/{fileName}",
                UriKind.Absolute)
        };
        shader.Freeze();
        return shader;
    }

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty(nameof(Input), typeof(LiquidGlassRefractionEffect), 0, SamplingMode.Bilinear);

    public static readonly DependencyProperty ElementSizeProperty =
        DependencyProperty.Register(nameof(ElementSize), typeof(Size), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(new Size(200, 64), PixelShaderConstantCallback(0)));

    /// <summary>X = CornerRadius (DIP), Y = superellipse exponent, Z = bevel width, W = refract strength.</summary>
    public static readonly DependencyProperty ShapeParamsProperty =
        DependencyProperty.Register(nameof(ShapeParams), typeof(Point4D), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(new Point4D(24, 2.8, 14, 16), PixelShaderConstantCallback(1)));

    /// <summary>X = dispersion, Y = shine, Z = edge hairline alpha, W = top dome sheen.</summary>
    public static readonly DependencyProperty OpticalParamsProperty =
        DependencyProperty.Register(nameof(OpticalParams), typeof(Point4D), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(new Point4D(0.60, 0.46, 0.22, 0.085), PixelShaderConstantCallback(2)));

    /// <summary>XY = pointer UV (0..1), Z = pointer weight (0..1), W unused.</summary>
    public static readonly DependencyProperty PointerStateProperty =
        DependencyProperty.Register(nameof(PointerState), typeof(Point4D), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(new Point4D(0.18, 0.08, 0, 0), PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty TintColorProperty =
        DependencyProperty.Register(nameof(TintColor), typeof(Color), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(Color.FromArgb(0x86, 0x24, 0x29, 0x34), PixelShaderConstantCallback(4)));

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public Size ElementSize
    {
        get => (Size)GetValue(ElementSizeProperty);
        set => SetValue(ElementSizeProperty, value);
    }

    public Point4D ShapeParams
    {
        get => (Point4D)GetValue(ShapeParamsProperty);
        set => SetValue(ShapeParamsProperty, value);
    }

    public Point4D OpticalParams
    {
        get => (Point4D)GetValue(OpticalParamsProperty);
        set => SetValue(OpticalParamsProperty, value);
    }

    public Point4D PointerState
    {
        get => (Point4D)GetValue(PointerStateProperty);
        set => SetValue(PointerStateProperty, value);
    }

    public Color TintColor
    {
        get => (Color)GetValue(TintColorProperty);
        set => SetValue(TintColorProperty, value);
    }

    public LiquidGlassRefractionEffect()
    {
        PixelShader = SharedShader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ElementSizeProperty);
        UpdateShaderValue(ShapeParamsProperty);
        UpdateShaderValue(OpticalParamsProperty);
        UpdateShaderValue(PointerStateProperty);
        UpdateShaderValue(TintColorProperty);
    }
}
