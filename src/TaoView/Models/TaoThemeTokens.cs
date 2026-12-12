using System.Globalization;
using Color = System.Windows.Media.Color;

namespace TaoView.Models;

public static class WallpaperPresets
{
    public const string OrbitWave = "orbit-wave";
    public const string WebGlFluid = "webgl-fluid";
    public const string Custom = "custom";
    public const string Parallax = "parallax";

    public static string Normalize(string? presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId)) return OrbitWave;
        return presetId.Trim().ToLowerInvariant() switch
        {
            OrbitWave => OrbitWave,
            WebGlFluid => WebGlFluid,
            Custom => Custom,
            Parallax => Parallax,
            _ => OrbitWave
        };
    }
}

public readonly record struct RgbFloat(float R, float G, float B)
{
    public static RgbFloat FromColor(Color color) => new(color.R / 255f, color.G / 255f, color.B / 255f);

    public float[] ToArray() => new[] { R, G, B };
}

/// <summary>
/// Single source of truth resolving TaoView's active global theme &amp; GlassTheme.xaml tokens
/// into normalized 4-channel OLED shader colors (primary, secondary, surface, error) + FluidOrb tertiary.
/// </summary>
public sealed record TaoThemeTokens(
    string PaletteKey,
    Color Primary,
    Color Secondary,
    Color Tertiary,
    Color Surface,
    Color Error)
{
    // Tokyo-Night fallbacks when host theme tokens are missing or unparseable
    public static readonly Color FallbackPrimary = Color.FromRgb(0x7A, 0xA2, 0xF7);
    public static readonly Color FallbackSecondary = Color.FromRgb(0xBB, 0x9A, 0xF7);
    public static readonly Color FallbackTertiary = Color.FromRgb(0x7D, 0xCF, 0xFF);
    public static readonly Color FallbackSurface = Color.FromRgb(0x24, 0x28, 0x3B);
    public static readonly Color FallbackError = Color.FromRgb(0xF7, 0x76, 0x8E);

    private static readonly Color OledDeepAnchor = Color.FromRgb(0x14, 0x17, 0x24);

    public RgbFloat PrimaryRgb => RgbFloat.FromColor(Primary);
    public RgbFloat SecondaryRgb => RgbFloat.FromColor(Secondary);
    public RgbFloat SurfaceRgb => RgbFloat.FromColor(Surface);
    public RgbFloat ErrorRgb => RgbFloat.FromColor(Error);

    public string ToSpecString() =>
        string.Join(',',
            FormatHex(Primary),
            FormatHex(Secondary),
            FormatHex(Tertiary),
            FormatHex(Surface),
            FormatHex(Error));

    public static string NormalizePaletteKey(string? palette)
    {
        if (string.IsNullOrWhiteSpace(palette)) return "aurora";
        return palette.Trim().ToLowerInvariant() switch
        {
            "sunset" => "rareflare",
            "aurora" => "aurora",
            "nebula" => "nebula",
            "emerald" => "emerald",
            "rareflare" => "rareflare",
            "random" => "random",
            _ => "aurora"
        };
    }

    public static TaoThemeTokens Resolve(TaoViewConfig cfg)
    {
        bool isLightTheme = string.Equals(cfg.General.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        string paletteKey = !string.IsNullOrWhiteSpace(cfg.General.FluidOrbPalette)
            ? cfg.General.FluidOrbPalette
            : cfg.Wallpaper.Palette;

        return ResolveByPalette(
            paletteKey,
            cfg.General.AccentColor,
            cfg.General.CustomPaletteSpec,
            isLightTheme);
    }

    public static TaoThemeTokens ResolveByPalette(
        string? palette,
        string? accentColorHex = null,
        string? customPaletteSpec = null,
        bool isLightTheme = false)
    {
        string key = NormalizePaletteKey(palette);

        if (key == "random" && TryParseCustomPaletteSpec(
                customPaletteSpec,
                out Color rPrimary,
                out Color rSecondary,
                out Color rTertiary,
                out Color rSurface,
                out Color rError))
        {
            return new TaoThemeTokens(
                "random",
                rPrimary,
                rSecondary,
                rTertiary,
                ProtectOledSurface(rSurface, isLightTheme),
                rError);
        }

        Color? appAccent = TryFindAppColor("TaoAccentColor");
        Color? appSurface = TryFindAppColor("TaoL1CardBottomColor") ?? TryFindAppColor("TaoGlassBgColor");
        Color? appError = TryFindAppColor("TaoDangerColor");

        Color baseAccent = TryParseHexColor(accentColorHex, out Color parsedAccent)
            ? parsedAccent
            : appAccent ?? FallbackPrimary;
        Color baseSurface = ProtectOledSurface(appSurface ?? FallbackSurface, isLightTheme);
        Color baseError = appError ?? FallbackError;

        return key switch
        {
            "nebula" => new TaoThemeTokens(
                "nebula",
                Color.FromRgb(0x6B, 0x38, 0xFA),
                Color.FromRgb(0xD8, 0x3E, 0x9E),
                Color.FromRgb(0x3D, 0x7F, 0xFF),
                ProtectOledSurface(Blend(baseSurface, Color.FromRgb(0x1C, 0x10, 0x26), 0.35), isLightTheme),
                baseError),
            "emerald" => new TaoThemeTokens(
                "emerald",
                Color.FromRgb(0x16, 0xB8, 0x90),
                Color.FromRgb(0x1E, 0x7A, 0xD6),
                Color.FromRgb(0x38, 0xE2, 0xB8),
                ProtectOledSurface(Blend(baseSurface, Color.FromRgb(0x0E, 0x1D, 0x1C), 0.35), isLightTheme),
                baseError),
            "rareflare" => new TaoThemeTokens(
                "rareflare",
                Color.FromRgb(0xF7, 0x50, 0x01),
                Color.FromRgb(0xD6, 0x33, 0x6C),
                Color.FromRgb(0x5A, 0x45, 0xD6),
                ProtectOledSurface(Blend(baseSurface, Color.FromRgb(0x20, 0x10, 0x14), 0.35), isLightTheme),
                baseError),
            "random" => new TaoThemeTokens(
                "random",
                FallbackPrimary,
                FallbackSecondary,
                FallbackTertiary,
                ProtectOledSurface(FallbackSurface, isLightTheme),
                FallbackError),
            _ => new TaoThemeTokens(
                "aurora",
                baseAccent,
                Color.FromRgb(0x2E, 0xC8, 0xC4),
                Color.FromRgb(0x74, 0x5E, 0xF5),
                ProtectOledSurface(Blend(baseSurface, Color.FromRgb(0x12, 0x18, 0x28), 0.35), isLightTheme),
                baseError)
        };
    }

    /// <summary>
    /// Ensures bright or light-theme surfaces are darkened into OLED range while keeping subtle hue.
    /// </summary>
    public static Color ProtectOledSurface(Color surface, bool isLightTheme = false)
    {
        double luma = RelativeLuminance(surface);
        if (!isLightTheme && luma <= 0.16)
        {
            return Color.FromRgb(surface.R, surface.G, surface.B);
        }

        double targetLuma = 0.11;
        double scale = luma > 0.001 ? Math.Min(1.0, targetLuma / luma) : 1.0;
        var scaled = Color.FromRgb(
            (byte)Math.Clamp(Math.Round(surface.R * scale), 0, 255),
            (byte)Math.Clamp(Math.Round(surface.G * scale), 0, 255),
            (byte)Math.Clamp(Math.Round(surface.B * scale), 0, 255));

        Color protectedColor = Blend(scaled, OledDeepAnchor, 0.45);
        if (RelativeLuminance(protectedColor) > 0.16)
        {
            return OledDeepAnchor;
        }
        return protectedColor;
    }

    public static double RelativeLuminance(Color c) =>
        (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    public static (string Spec, TaoThemeTokens Tokens) GenerateRandomPalette(TaoThemeTokens? avoid = null, Random? rng = null)
    {
        var r = rng ?? Random.Shared;
        double avoidHue = avoid is not null ? GetHue(avoid.Primary) : -999.0;

        double primaryHue = r.NextDouble() * 360.0;
        if (avoid is not null)
        {
            for (int i = 0; i < 12; i++)
            {
                double diff = Math.Abs(primaryHue - avoidHue);
                diff = Math.Min(diff, 360.0 - diff);
                if (diff >= 45.0) break;
                primaryHue = r.NextDouble() * 360.0;
            }
        }

        double secondaryHue = (primaryHue + r.Next(40, 151)) % 360.0;
        double tertiaryHue = (primaryHue + r.Next(210, 321)) % 360.0;

        Color primary = HslToColor(primaryHue, NextRange(r, 0.78, 0.92), NextRange(r, 0.56, 0.68));
        Color secondary = HslToColor(secondaryHue, NextRange(r, 0.72, 0.90), NextRange(r, 0.52, 0.66));
        Color tertiary = HslToColor(tertiaryHue, NextRange(r, 0.72, 0.88), NextRange(r, 0.56, 0.68));
        Color surface = ProtectOledSurface(HslToColor(primaryHue, NextRange(r, 0.38, 0.55), NextRange(r, 0.11, 0.15)));

        // Bias 65% toward vibrant rose/magenta band for the undertow accent filament, 35% complementary
        double errorHue = r.NextDouble() < 0.65
            ? (330.0 + r.NextDouble() * 48.0) % 360.0
            : (primaryHue + r.Next(150, 211)) % 360.0;
        Color error = HslToColor(errorHue, NextRange(r, 0.78, 0.92), NextRange(r, 0.58, 0.66));

        var tokens = new TaoThemeTokens("random", primary, secondary, tertiary, surface, error);
        return (tokens.ToSpecString(), tokens);
    }

    public static bool TryParseCustomPaletteSpec(
        string? spec,
        out Color primary,
        out Color secondary,
        out Color tertiary,
        out Color surface,
        out Color error)
    {
        primary = secondary = tertiary = surface = error = default;
        if (string.IsNullOrWhiteSpace(spec)) return false;

        var parts = spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4) return false;

        if (parts.Length == 4)
        {
            if (!TryParseHexColor(parts[0], out primary) ||
                !TryParseHexColor(parts[1], out secondary) ||
                !TryParseHexColor(parts[2], out surface) ||
                !TryParseHexColor(parts[3], out error))
            {
                return false;
            }
            tertiary = Blend(primary, secondary, 0.5);
            return true;
        }

        return TryParseHexColor(parts[0], out primary) &&
               TryParseHexColor(parts[1], out secondary) &&
               TryParseHexColor(parts[2], out tertiary) &&
               TryParseHexColor(parts[3], out surface) &&
               TryParseHexColor(parts[4], out error);
    }

    public static bool TryParseHexColor(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];

        if (s.Length == 6 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            color = Color.FromRgb(r, g, b);
            return true;
        }

        if (s.Length == 8 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
            byte.TryParse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8))
        {
            color = Color.FromArgb(a, r8, g8, b8);
            return true;
        }

        return false;
    }

    private static Color? TryFindAppColor(string resourceKey)
    {
        try
        {
            var app = System.Windows.Application.Current;
            if (app is null) return null;
            if (app.TryFindResource(resourceKey) is Color c)
                return Color.FromRgb(c.R, c.G, c.B);
        }
        catch
        {
            // Ignore outside WPF Application lifecycle (e.g., headless tests)
        }
        return null;
    }

    private static Color Blend(Color a, Color b, double t)
    {
        double k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * k),
            (byte)Math.Round(a.G + (b.G - a.G) * k),
            (byte)Math.Round(a.B + (b.B - a.B) * k));
    }

    private static string FormatHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static double NextRange(Random r, double min, double max) => min + r.NextDouble() * (max - min);

    private static double GetHue(Color c)
    {
        double r = c.R / 255.0;
        double g = c.G / 255.0;
        double b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        if (delta < 1e-6) return 0.0;
        double h = max == r ? ((g - b) / delta) % 6.0 : max == g ? (b - r) / delta + 2.0 : (r - g) / delta + 4.0;
        h *= 60.0;
        return h < 0 ? h + 360.0 : h;
    }

    private static Color HslToColor(double hDeg, double s, double l)
    {
        double h = ((hDeg % 360.0) + 360.0) % 360.0;
        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = l - c / 2.0;

        (double r1, double g1, double b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255.0), 0, 255));
    }
}
