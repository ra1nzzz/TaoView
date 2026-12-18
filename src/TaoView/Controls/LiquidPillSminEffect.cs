using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace TaoView.Controls;

/// <summary>Managed wrapper for the gooey smooth-min pill shader (ps_3_0).</summary>
public sealed class LiquidPillSminEffect : ShaderEffect
{
    private static readonly PixelShader SharedShader = LiquidGlassRefractionEffect.LoadShader("LiquidPillSmin.ps");

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty(nameof(Input), typeof(LiquidPillSminEffect), 0, SamplingMode.Bilinear);

    public static readonly DependencyProperty ElementSizeProperty =
        DependencyProperty.Register(nameof(ElementSize), typeof(Size), typeof(LiquidPillSminEffect),
            new UIPropertyMetadata(new Size(220, 6), PixelShaderConstantCallback(0)));

    /// <summary>XY = center DIP, Z = half width, W = radius.</summary>
    public static readonly DependencyProperty CapsuleAProperty =
        DependencyProperty.Register(nameof(CapsuleA), typeof(Point4D), typeof(LiquidPillSminEffect),
            new UIPropertyMetadata(new Point4D(12, 3, 9, 3), PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty CapsuleBProperty =
        DependencyProperty.Register(nameof(CapsuleB), typeof(Point4D), typeof(LiquidPillSminEffect),
            new UIPropertyMetadata(new Point4D(12, 3, 9, 3), PixelShaderConstantCallback(2)));

    /// <summary>X = smooth-min K (DIP), Y = rim strength.</summary>
    public static readonly DependencyProperty BlendParamsProperty =
        DependencyProperty.Register(nameof(BlendParams), typeof(Point), typeof(LiquidPillSminEffect),
            new UIPropertyMetadata(new Point(9.0, 0.28), PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty FillColorProperty =
        DependencyProperty.Register(nameof(FillColor), typeof(Color), typeof(LiquidPillSminEffect),
            new UIPropertyMetadata(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), PixelShaderConstantCallback(4)));

    public Size ElementSize
    {
        get => (Size)GetValue(ElementSizeProperty);
        set => SetValue(ElementSizeProperty, value);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public Point4D CapsuleA
    {
        get => (Point4D)GetValue(CapsuleAProperty);
        set => SetValue(CapsuleAProperty, value);
    }

    public Point4D CapsuleB
    {
        get => (Point4D)GetValue(CapsuleBProperty);
        set => SetValue(CapsuleBProperty, value);
    }

    public Point BlendParams
    {
        get => (Point)GetValue(BlendParamsProperty);
        set => SetValue(BlendParamsProperty, value);
    }

    public Color FillColor
    {
        get => (Color)GetValue(FillColorProperty);
        set => SetValue(FillColorProperty, value);
    }

    public LiquidPillSminEffect()
    {
        PixelShader = SharedShader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ElementSizeProperty);
        UpdateShaderValue(CapsuleAProperty);
        UpdateShaderValue(CapsuleBProperty);
        UpdateShaderValue(BlendParamsProperty);
        UpdateShaderValue(FillColorProperty);
    }
}
