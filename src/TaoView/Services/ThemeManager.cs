using System.Windows;
using System.Windows.Media;
using TaoView.Controls;
using TaoView.Models;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace TaoView.Services;

/// <summary>
/// Manages TaoView 2.x visual themes (default MagicTheme and Glissé-modeled LiquidGlass)
/// and updates dynamic WPF resources and frosted surface helpers for zero-restart live switching.
/// </summary>
public static class ThemeManager
{
    public const string MagicThemeId = "MagicTheme";
    public const string LiquidGlassId = "LiquidGlass";

    public static string CurrentTheme { get; private set; } = MagicThemeId;
    public static bool CurrentIsLiquidGlass => string.Equals(CurrentTheme, LiquidGlassId, StringComparison.Ordinal);
    private static string? _lastAppliedKey;

    public static string NormalizeThemeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return MagicThemeId;
        string normalized = raw.Trim().ToLowerInvariant();
        return normalized switch
        {
            "liquidglass" or "liquid-glass" or "liquid_glass" or "glisse" or "glass" => LiquidGlassId,
            _ => MagicThemeId
        };
    }

    public static bool IsLiquidGlass(TaoViewConfig? cfg)
        => string.Equals(NormalizeThemeKey(cfg?.General?.Theme), LiquidGlassId, StringComparison.Ordinal);

    public static void ApplyTheme(TaoViewConfig? cfg, bool force = false)
    {
        string themeKey = NormalizeThemeKey(cfg?.General?.Theme);
        string motionLevel = (cfg?.General?.MotionLevel ?? "auto").Trim().ToLowerInvariant();
        double glassOpacity = cfg?.General?.GlassOpacity ?? 0.72;
        string cacheKey = $"{themeKey}|{motionLevel}|{glassOpacity:F3}";

        CurrentTheme = themeKey;
        Controls.Motion.TaoMotion.SetAppMotionLevel(cfg?.General?.MotionLevel);

        if (!force && string.Equals(_lastAppliedKey, cacheKey, StringComparison.Ordinal))
        {
            return;
        }
        _lastAppliedKey = cacheKey;

        bool isLiquid = string.Equals(themeKey, LiquidGlassId, StringComparison.Ordinal);

        FrostedNoiseHelper.SetTheme(isLiquid, glassOpacity);

        var res = System.Windows.Application.Current?.Resources;
        if (res is null) return;

        if (isLiquid)
        {
            // Glissé (https://glisse.kelvinzhang.com/) optical dark Liquid Glass palette tokens
            SetColorAndBrush(res, "TaoAccentColor", "TaoAccentBrush", Color.FromRgb(0x00, 0x91, 0xFF));
            SetColorAndBrush(res, "TaoAccentCyanColor", "TaoAccentCyanBrush", Color.FromRgb(0x5A, 0xC8, 0xFA));
            SetColorAndBrush(res, "TaoAccentVioletColor", "TaoAccentVioletBrush", Color.FromRgb(0x00, 0x91, 0xFF));
            SetColorAndBrush(res, "TaoSuccessColor", "TaoSuccessBrush", Color.FromRgb(0x30, 0xD1, 0x58));
            SetColorAndBrush(res, "TaoDangerColor", "TaoDangerBrush", Color.FromRgb(0xFF, 0x42, 0x45));

            SetColorAndBrush(res, "TaoGlassBgColor", "TaoGlassBgBrush", Color.FromArgb(0x78, 0x22, 0x26, 0x2E));
            SetColorAndBrush(res, "TaoGlassCardColor", "TaoGlassCardBrush", Color.FromArgb(0x82, 0x26, 0x2A, 0x34));
            res["TaoGlassElevatedColor"] = Color.FromArgb(0xA4, 0x26, 0x2A, 0x34);
            res["TaoGlassElevatedBrush"] = FrostedNoiseHelper.GetL3ModalSurfaceBrush(true, glassOpacity);
            res["TaoGlassPopupColor"] = Color.FromArgb(0xB4, 0x26, 0x2A, 0x34);
            res["TaoGlassPopupBrush"] = FrostedNoiseHelper.GetL3PopupSurfaceBrush(true, glassOpacity);

            SetColorAndBrush(res, "TaoGlassHoverColor", "TaoGlassHoverBrush", Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassPressedColor", "TaoGlassPressedBrush", Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassSubtleFillColor", "TaoGlassSubtleFillBrush", Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassControlFillColor", "TaoGlassControlFillBrush", Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));

            SetColorAndBrush(res, "TaoGlassBorderColor", "TaoGlassBorderBrush", Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassBorderHighlightColor", "TaoGlassBorderHighlightBrush", Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassBorderSubtleColor", "TaoGlassBorderSubtleBrush", Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassModalBorderColor", "TaoGlassModalBorderBrush", Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF));

            res["TaoAccentSoftBgBrush"] = FreezeSolid(Color.FromArgb(0x42, 0x00, 0x91, 0xFF));
            res["TaoAccentSoftBorderBrush"] = FreezeSolid(Color.FromArgb(0x8E, 0x00, 0x91, 0xFF));
            res["TaoAccentHoverBgBrush"] = FreezeSolid(Color.FromArgb(0x38, 0x00, 0x91, 0xFF));
            res["TaoAccentSelectedBgBrush"] = FreezeSolid(Color.FromArgb(0x28, 0x00, 0x91, 0xFF));
            res["TaoAccentSelectedBorderBrush"] = FreezeSolid(Color.FromArgb(0x55, 0x00, 0x91, 0xFF));
            res["TaoDangerSoftBgBrush"] = FreezeSolid(Color.FromArgb(0x32, 0xFF, 0x42, 0x45));
            res["TaoDangerSoftBorderBrush"] = FreezeSolid(Color.FromArgb(0x7C, 0xFF, 0x42, 0x45));
            res["TaoContextMenuSurfaceBrush"] = FrostedNoiseHelper.GetL3PopupSurfaceBrush(true, glassOpacity);
            res["TaoContextMenuBorderBrush"] = FrostedNoiseHelper.GetL1RimBrush(true);
            res["TaoContextMenuCornerRadius"] = new CornerRadius(18);
            res["TaoContextMenuGlisseCornerRadius"] = 18.0;
            res["TaoGlisseOverlayVisibility"] = Visibility.Visible;
            res["TaoMenuItemHoverBgBrush"] = FreezeSolid(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
            res["TaoMenuItemHoverBorderBrush"] = FreezeSolid(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));

            res["TaoGlassRimBrush"] = FrostedNoiseHelper.GetL1RimBrush(true);
            res["TaoSpecularTopHighlightBrush"] = FrostedNoiseHelper.GetSpecularTopRimBrush(true);
            res["TaoGlassSurfaceGradient"] = FrostedNoiseHelper.GetL1CardSurfaceBrush(true, glassOpacity);
            res["TaoDockSurfaceGradient"] = FrostedNoiseHelper.GetL2DockSurfaceBrush(true, glassOpacity);
            res["TaoAccentGradient"] = FreezeHorizontalGradient(
                Color.FromRgb(0x1A, 0xA0, 0xFF),
                Color.FromRgb(0x00, 0x7C, 0xE6));
        }
        else
        {
            // MagicTheme: original Neutral Smoked Charcoal + #3D7FFF single accent
            SetColorAndBrush(res, "TaoAccentColor", "TaoAccentBrush", Color.FromRgb(0x3D, 0x7F, 0xFF));
            SetColorAndBrush(res, "TaoAccentCyanColor", "TaoAccentCyanBrush", Color.FromRgb(0x59, 0xA4, 0xFF));
            SetColorAndBrush(res, "TaoAccentVioletColor", "TaoAccentVioletBrush", Color.FromRgb(0x3D, 0x7F, 0xFF));
            SetColorAndBrush(res, "TaoSuccessColor", "TaoSuccessBrush", Color.FromRgb(0x3A, 0xD2, 0x9F));
            SetColorAndBrush(res, "TaoDangerColor", "TaoDangerBrush", Color.FromRgb(0xE5, 0x48, 0x4D));

            SetColorAndBrush(res, "TaoGlassBgColor", "TaoGlassBgBrush", Color.FromArgb(0x99, 0x14, 0x14, 0x16));
            SetColorAndBrush(res, "TaoGlassCardColor", "TaoGlassCardBrush", Color.FromArgb(0xBC, 0x14, 0x14, 0x16));
            SetColorAndBrush(res, "TaoGlassElevatedColor", "TaoGlassElevatedBrush", Color.FromArgb(0xEC, 0x16, 0x16, 0x18));
            SetColorAndBrush(res, "TaoGlassPopupColor", "TaoGlassPopupBrush", Color.FromArgb(0xF0, 0x16, 0x16, 0x18));

            SetColorAndBrush(res, "TaoGlassHoverColor", "TaoGlassHoverBrush", Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassPressedColor", "TaoGlassPressedBrush", Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassSubtleFillColor", "TaoGlassSubtleFillBrush", Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassControlFillColor", "TaoGlassControlFillBrush", Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));

            SetColorAndBrush(res, "TaoGlassBorderColor", "TaoGlassBorderBrush", Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassBorderHighlightColor", "TaoGlassBorderHighlightBrush", Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassBorderSubtleColor", "TaoGlassBorderSubtleBrush", Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
            SetColorAndBrush(res, "TaoGlassModalBorderColor", "TaoGlassModalBorderBrush", Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));

            res["TaoAccentSoftBgBrush"] = FreezeSolid(Color.FromArgb(0x40, 0x3D, 0x7F, 0xFF));
            res["TaoAccentSoftBorderBrush"] = FreezeSolid(Color.FromArgb(0x88, 0x3D, 0x7F, 0xFF));
            res["TaoAccentHoverBgBrush"] = FreezeSolid(Color.FromArgb(0x28, 0x3D, 0x7F, 0xFF));
            res["TaoAccentSelectedBgBrush"] = FreezeSolid(Color.FromArgb(0x24, 0x3D, 0x7F, 0xFF));
            res["TaoAccentSelectedBorderBrush"] = FreezeSolid(Color.FromArgb(0x44, 0x3D, 0x7F, 0xFF));
            res["TaoDangerSoftBgBrush"] = FreezeSolid(Color.FromArgb(0x2E, 0xE5, 0x48, 0x4D));
            res["TaoDangerSoftBorderBrush"] = FreezeSolid(Color.FromArgb(0x75, 0xE5, 0x48, 0x4D));
            res["TaoContextMenuSurfaceBrush"] = FreezeGradient(
                Color.FromArgb(0xF6, 0x20, 0x22, 0x29),
                Color.FromArgb(0xF2, 0x15, 0x16, 0x1B));
            res["TaoContextMenuBorderBrush"] = FreezeSolid(Color.FromArgb(0x29, 0xFF, 0xFF, 0xFF));
            res["TaoContextMenuCornerRadius"] = new CornerRadius(TaoTokens.RadiusFloat);
            res["TaoContextMenuGlisseCornerRadius"] = 16.0;
            res["TaoGlisseOverlayVisibility"] = Visibility.Collapsed;
            res["TaoMenuItemHoverBgBrush"] = FreezeSolid(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
            res["TaoMenuItemHoverBorderBrush"] = FreezeSolid(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));

            res["TaoGlassRimBrush"] = FrostedNoiseHelper.GetL1RimBrush(false);
            res["TaoSpecularTopHighlightBrush"] = FrostedNoiseHelper.GetSpecularTopRimBrush(false);
            res["TaoGlassSurfaceGradient"] = FrostedNoiseHelper.GetL1CardSurfaceBrush(false, glassOpacity);
            res["TaoDockSurfaceGradient"] = FrostedNoiseHelper.GetL2DockSurfaceBrush(false, glassOpacity);
            res["TaoAccentGradient"] = FreezeHorizontalGradient(
                Color.FromRgb(0x3D, 0x7F, 0xFF),
                Color.FromRgb(0x5E, 0x98, 0xFF));
        }
    }

    private static void SetColorAndBrush(ResourceDictionary res, string colorKey, string brushKey, Color color)
    {
        res[colorKey] = color;
        res[brushKey] = FreezeSolid(color);
    }

    private static SolidColorBrush FreezeSolid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush FreezeGradient(Color top, Color bottom)
    {
        var g = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush FreezeHorizontalGradient(Color left, Color right)
    {
        var g = new LinearGradientBrush(left, right, new Point(0, 0), new Point(1, 0));
        g.Freeze();
        return g;
    }
}
