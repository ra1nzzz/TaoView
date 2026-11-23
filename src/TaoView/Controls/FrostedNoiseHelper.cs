using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace TaoView.Controls;

/// <summary>
/// Provides ultra-lightweight frozen monochrome frosted-glass micro-noise (64x64, alpha 2..4/255)
/// and specular parabolic top-edge rim highlight brushes for L1-L3 surfaces.
/// Zero runtime allocations after first access.
/// </summary>
public static class FrostedNoiseHelper
{
    private static ImageBrush? _noiseBrush;
    private static LinearGradientBrush? _specularTopRim;
    private static LinearGradientBrush? _l1CardSurface;
    private static LinearGradientBrush? _l2DockSurface;

    /// <summary>
    /// 64x64 monochrome subtle noise tile (Alpha 2..4/255) for L2 (TopBar/Dock) and L3 (Settings/Popovers).
    /// </summary>
    public static ImageBrush NoiseBrush => _noiseBrush ??= BuildNoiseBrush();

    /// <summary>
    /// Parabolic specular top-edge highlight: #00FFFFFF -> #47FFFFFF -> #00FFFFFF.
    /// </summary>
    public static LinearGradientBrush SpecularTopRimBrush => _specularTopRim ??= BuildSpecularTopRim();

    /// <summary>
    /// L1 Neutral Smoked Charcoal desktop card surface (#B8141416 -> #C4121214).
    /// </summary>
    public static LinearGradientBrush L1CardSurfaceBrush => _l1CardSurface ??= BuildVerticalGradient(
        Color.FromArgb(0xB8, 0x14, 0x14, 0x16),
        Color.FromArgb(0xC4, 0x12, 0x12, 0x14));

    /// <summary>
    /// L2 Dock frosted glass capsule surface (#D8161618 -> #E4121214).
    /// </summary>
    public static LinearGradientBrush L2DockSurfaceBrush => _l2DockSurface ??= BuildVerticalGradient(
        Color.FromArgb(0xD8, 0x16, 0x16, 0x18),
        Color.FromArgb(0xE4, 0x12, 0x12, 0x14));

    private static ImageBrush BuildNoiseBrush()
    {
        const int size = 64;
        var pixels = new byte[size * size * 4];
        // Deterministic fast PRNG for crisp uniform monochrome grain
        uint seed = 0x51A7F3C9u;
        for (int i = 0; i < size * size; i++)
        {
            seed ^= seed << 13;
            seed ^= seed >> 17;
            seed ^= seed << 5;

            byte luma = (byte)(180 + (seed & 0x4F));
            byte alpha = (byte)(2 + ((seed >> 8) % 3)); // Strictly 2..4 / 255

            int idx = i * 4;
            // Premultiplied BGRA32
            byte premul = (byte)((luma * alpha) / 255);
            pixels[idx + 0] = premul;
            pixels[idx + 1] = premul;
            pixels[idx + 2] = premul;
            pixels[idx + 3] = alpha;
        }

        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, pixels, size * 4);
        bmp.Freeze();

        var brush = new ImageBrush(bmp)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, size, size),
            Stretch = Stretch.None
        };
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush BuildSpecularTopRim()
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF), 0.5));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush BuildVerticalGradient(Color top, Color bottom)
    {
        var g = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
        g.Freeze();
        return g;
    }
}
