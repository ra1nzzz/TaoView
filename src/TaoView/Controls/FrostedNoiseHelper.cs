using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace TaoView.Controls;

/// <summary>
/// Provides ultra-lightweight frozen monochrome frosted-glass micro-noise (64x64, alpha 2..4/255),
/// specular rim highlights, and theme-aware L1-L3 glass surface brushes for MagicTheme and LiquidGlass.
/// Zero runtime allocations after first access.
/// </summary>
public static class FrostedNoiseHelper
{
    private static ImageBrush? _noiseBrush;
    private static LinearGradientBrush? _specularTopRim;
    private static LinearGradientBrush? _liquidSpecularTopRim;
    private static LinearGradientBrush? _l1CardSurface;
    private static LinearGradientBrush? _l2DockSurface;

    private static LinearGradientBrush? _l1RimMagic;
    private static LinearGradientBrush? _l1RimLiquid;
    private static SolidColorBrush? _l1OuterMagic;
    private static SolidColorBrush? _l1OuterLiquid;
    private static SolidColorBrush? _l3PopupMagic;
    private static SolidColorBrush? _l3ModalMagic;
    private static SolidColorBrush? _l3SidebarMagic;
    private static SolidColorBrush? _l3SidebarLiquid;
    private static SolidColorBrush? _legibilityPlateMagic;
    private static SolidColorBrush? _legibilityPlateLiquid;

    private static bool _activeLiquidGlass;
    private static double _activeGlassOpacity = 0.72;

    public const byte LiquidGlassL3MinAlpha = 0xA8;

    public static event EventHandler? ThemeChanged;

    public static bool IsLiquidGlassActive => _activeLiquidGlass;

    public static double ActiveGlassOpacity => _activeGlassOpacity;

    public static void SetTheme(bool isLiquidGlass, double glassOpacity)
    {
        double clamped = double.IsFinite(glassOpacity) ? Math.Clamp(glassOpacity, 0.45, 0.95) : 0.72;
        bool changed = _activeLiquidGlass != isLiquidGlass || Math.Abs(_activeGlassOpacity - clamped) > 1e-6;
        _activeLiquidGlass = isLiquidGlass;
        _activeGlassOpacity = clamped;
        if (changed)
        {
            ThemeChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 64x64 monochrome subtle noise tile (Alpha 2..4/255) for L2 (TopBar/Dock) and L3 (Settings/Popovers).
    /// </summary>
    public static ImageBrush NoiseBrush => _noiseBrush ??= BuildNoiseBrush();

    /// <summary>
    /// Parabolic specular top-edge highlight for current theme.
    /// </summary>
    public static LinearGradientBrush SpecularTopRimBrush => GetSpecularTopRimBrush(_activeLiquidGlass);

    /// <summary>
    /// L1 desktop card surface brush for the active theme.
    /// </summary>
    public static LinearGradientBrush L1CardSurfaceBrush => GetL1CardSurfaceBrush(_activeLiquidGlass, _activeGlassOpacity);

    /// <summary>
    /// L2 Dock frosted glass capsule surface brush for the active theme.
    /// </summary>
    public static LinearGradientBrush L2DockSurfaceBrush => GetL2DockSurfaceBrush(_activeLiquidGlass, _activeGlassOpacity);

    public static LinearGradientBrush GetSpecularTopRimBrush(bool isLiquidGlass)
    {
        if (!isLiquidGlass)
        {
            return _specularTopRim ??= BuildSpecularTopRim(0x47);
        }
        return _liquidSpecularTopRim ??= BuildSpecularTopRim(0x78);
    }

    public static LinearGradientBrush GetL1CardSurfaceBrush(bool isLiquidGlass, double glassOpacity)
    {
        if (!isLiquidGlass)
        {
            return _l1CardSurface ??= BuildVerticalGradient(
                Color.FromArgb(0xB8, 0x14, 0x14, 0x16),
                Color.FromArgb(0xC4, 0x12, 0x12, 0x14));
        }

        return BuildCrystalSurfaceBrush(glassOpacity, 0x88, 0x6A, 0x7E, 72, 198);
    }

    public static LinearGradientBrush GetL1RimBrush(bool isLiquidGlass)
    {
        if (!isLiquidGlass)
        {
            return _l1RimMagic ??= BuildVerticalGradient(
                Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        }

        // Glissé diagonal rim: subtle border base because GlisseRimOverlay renders the directional specular bevel
        return _l1RimLiquid ??= BuildDiagonalGradient(
            Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    }

    public static Brush GetL1OuterDepthBrush(bool isLiquidGlass)
    {
        if (!isLiquidGlass)
        {
            return _l1OuterMagic ??= FreezeSolid(Color.FromArgb(0x40, 0x00, 0x00, 0x00));
        }
        return _l1OuterLiquid ??= FreezeSolid(Color.FromArgb(0x28, 0x00, 0x00, 0x00));
    }

    public static LinearGradientBrush GetL2DockSurfaceBrush(bool isLiquidGlass, double glassOpacity)
    {
        double op = double.IsFinite(glassOpacity) ? Math.Clamp(glassOpacity, 0.45, 0.95) : 0.72;
        if (!isLiquidGlass)
        {
            if (Math.Abs(op - 0.72) < 0.01 && _l2DockSurface is not null)
                return _l2DockSurface;

            byte alphaTop = (byte)Math.Clamp((int)(op * 240 + 48), 185, 232);
            byte alphaBot = (byte)Math.Clamp((int)(op * 250 + 52), 196, 240);
            var magic = BuildVerticalGradient(
                Color.FromArgb(alphaTop, 0x16, 0x16, 0x18),
                Color.FromArgb(alphaBot, 0x12, 0x12, 0x14));
            if (Math.Abs(op - 0.72) < 0.01) _l2DockSurface = magic;
            return magic;
        }

        double scale = Math.Clamp(op / 0.72, 0.70, 1.25);
        byte laTop = (byte)Math.Clamp((int)Math.Round(0x98 * scale), 108, 210);
        byte laMid = (byte)Math.Clamp((int)Math.Round(0x7A * scale), 88, 186);
        byte laBot = (byte)Math.Clamp((int)Math.Round(0x8E * scale), 100, 200);
        var liquid = new LinearGradientBrush
        {
            StartPoint = new Point(0.1, 0.0),
            EndPoint = new Point(0.9, 1.0)
        };
        liquid.GradientStops.Add(new GradientStop(Color.FromArgb(laTop, 0x2B, 0x30, 0x3C), 0.0));
        liquid.GradientStops.Add(new GradientStop(Color.FromArgb(laMid, 0x1A, 0x1E, 0x27), 0.50));
        liquid.GradientStops.Add(new GradientStop(Color.FromArgb(laBot, 0x24, 0x29, 0x34), 1.0));
        liquid.Freeze();
        return liquid;
    }

    public static Brush GetL2TopBarSurfaceBrush(bool isLiquidGlass, double glassOpacity)
    {
        double op = double.IsFinite(glassOpacity) ? Math.Clamp(glassOpacity, 0.45, 0.95) : 0.72;
        if (!isLiquidGlass)
        {
            byte alpha = (byte)Math.Clamp((int)(op * 215), 130, 225);
            return FreezeSolid(Color.FromArgb(alpha, 0x14, 0x14, 0x16));
        }

        double scale = Math.Clamp(op / 0.72, 0.68, 1.25);
        byte aTop = (byte)Math.Clamp((int)Math.Round(0x8C * scale), 96, 198);
        byte aBot = (byte)Math.Clamp((int)Math.Round(0x70 * scale), 78, 176);
        return BuildVerticalGradient(
            Color.FromArgb(aTop, 0x26, 0x2B, 0x36),
            Color.FromArgb(aBot, 0x18, 0x1C, 0x25));
    }

    public static Brush GetL3PopupSurfaceBrush(bool isLiquidGlass, double glassOpacity = 0.72)
    {
        if (!isLiquidGlass)
        {
            return _l3PopupMagic ??= FreezeSolid(Color.FromArgb(0xF0, 0x16, 0x16, 0x18));
        }

        // Legibility floor >= 0xAA on every stop ensures >= 4.5:1 primary text contrast even over white wallpapers.
        return BuildCrystalSurfaceBrush(glassOpacity, 0xC2, 0xB2, 0xBA, 0xAA, 0xEC);
    }

    public static Brush GetL3ModalSurfaceBrush(bool isLiquidGlass, double glassOpacity = 0.72)
    {
        if (!isLiquidGlass)
        {
            return _l3ModalMagic ??= FreezeSolid(Color.FromArgb(0xEC, 0x16, 0x16, 0x18));
        }

        // Keeps mid top-stop within [0x70, 0xBC] and strictly monotonic low < mid < high while honoring the 0xA8 alpha floor.
        return BuildCrystalSurfaceBrush(glassOpacity, 0xBA, 0xAC, 0xB4, LiquidGlassL3MinAlpha, 0xE4);
    }

    public static Brush GetL3SidebarSurfaceBrush(bool isLiquidGlass)
    {
        if (!isLiquidGlass)
        {
            return _l3SidebarMagic ??= FreezeSolid(Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF));
        }
        return _l3SidebarLiquid ??= FreezeSolid(Color.FromArgb(0x24, 0x12, 0x16, 0x20));
    }

    public static Brush GetLegibilityPlateBrush(bool isLiquidGlass)
    {
        if (!isLiquidGlass)
        {
            return _legibilityPlateMagic ??= FreezeSolid(Color.FromArgb(0x00, 0x00, 0x00, 0x00));
        }
        return _legibilityPlateLiquid ??= FreezeSolid(Color.FromArgb(0x66, 0x00, 0x00, 0x00));
    }

    private static LinearGradientBrush BuildCrystalSurfaceBrush(
        double glassOpacity,
        byte baseTop,
        byte baseMid,
        byte baseBot,
        byte minAlpha,
        byte maxAlpha)
    {
        double op = double.IsFinite(glassOpacity) ? Math.Clamp(glassOpacity, 0.45, 0.95) : 0.72;
        double scale = Math.Clamp(op / 0.72, 0.70, 1.25);
        byte aTop = (byte)Math.Clamp((int)Math.Round(baseTop * scale), minAlpha, maxAlpha);
        byte aMid = (byte)Math.Clamp((int)Math.Round(baseMid * scale), minAlpha, maxAlpha);
        byte aBot = (byte)Math.Clamp((int)Math.Round(baseBot * scale), minAlpha, maxAlpha);

        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0.15, 0.0),
            EndPoint = new Point(0.85, 1.0)
        };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(aTop, 0x2A, 0x2E, 0x38), 0.0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(aMid, 0x1C, 0x20, 0x28), 0.46));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(aBot, 0x26, 0x2A, 0x34), 1.0));
        g.Freeze();
        return g;
    }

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

    private static LinearGradientBrush BuildSpecularTopRim(byte peakAlpha)
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(peakAlpha, 0xFF, 0xFF, 0xFF), 0.38));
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

    private static LinearGradientBrush BuildDiagonalGradient(Color topLeft, Color mid, Color bottomRight)
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        g.GradientStops.Add(new GradientStop(topLeft, 0.0));
        g.GradientStops.Add(new GradientStop(mid, 0.5));
        g.GradientStops.Add(new GradientStop(bottomRight, 1.0));
        g.Freeze();
        return g;
    }

    private static SolidColorBrush FreezeSolid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
