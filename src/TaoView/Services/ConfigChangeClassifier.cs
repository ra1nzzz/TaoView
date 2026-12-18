using TaoView.Models;

namespace TaoView.Services;

[Flags]
public enum ConfigChangeDomains
{
    None = 0,
    Theme = 1 << 0,
    NativeSystem = 1 << 1,
    TopBar = 1 << 2,
    Dock = 1 << 3,
    WidgetsLayout = 1 << 4,
    DesktopZones = 1 << 5,
    Wallpaper = 1 << 6,
    OrbPalette = 1 << 7,
    MagicCreator = 1 << 8,
    NotesSync = 1 << 9,
    Updates = 1 << 10,
    Hotkeys = 1 << 11,
    Extensions = 1 << 12,
    Other = 1 << 13,
    All = Theme | NativeSystem | TopBar | Dock | WidgetsLayout | DesktopZones |
          Wallpaper | OrbPalette | MagicCreator | NotesSync | Updates | Hotkeys | Extensions | Other
}

/// <summary>
/// Classifies committed TaoViewConfig transitions by domain using zero-allocation typed
/// structural comparisons so unrelated updates (such as NotesSync status, update check timestamps,
/// or hotkey edits) do not trigger redundant theme reloads or desktop canvas rebuilds.
/// </summary>
public static class ConfigChangeClassifier
{
    public static TaoViewConfig Snapshot(TaoViewConfig cfg) => ConfigSnapshot.Clone(cfg);

    public static ConfigChangeDomains Classify(TaoViewConfig? previous, TaoViewConfig current)
    {
        if (previous is null) return ConfigChangeDomains.All;
        if (ReferenceEquals(previous, current)) return ConfigChangeDomains.None;

        var domains = ConfigChangeDomains.None;
        var prevGen = previous.General;
        var currGen = current.General;

        if (!string.Equals(prevGen.Theme, currGen.Theme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(prevGen.MotionLevel, currGen.MotionLevel, StringComparison.OrdinalIgnoreCase) ||
            Math.Abs(prevGen.GlassOpacity - currGen.GlassOpacity) > 0.001 ||
            Math.Abs(prevGen.GlassCornerRadius - currGen.GlassCornerRadius) > 0.01 ||
            !string.Equals(prevGen.AccentColor, currGen.AccentColor, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(prevGen.IconStyle, currGen.IconStyle, StringComparison.OrdinalIgnoreCase))
        {
            domains |= ConfigChangeDomains.Theme;
        }

        if (prevGen.HideNativeTaskbar != currGen.HideNativeTaskbar ||
            previous.DesktopZones.HideNativeDesktopIcons != current.DesktopZones.HideNativeDesktopIcons)
        {
            domains |= ConfigChangeDomains.NativeSystem;
        }

        bool pauseChanged = prevGen.PauseOnFullscreen != currGen.PauseOnFullscreen;

        if (!ConfigStructuralComparer.EqualsTopBar(previous.TopBar, current.TopBar) || pauseChanged)
        {
            domains |= ConfigChangeDomains.TopBar;
        }

        if (!ConfigStructuralComparer.EqualsDock(previous.Dock, current.Dock))
        {
            domains |= ConfigChangeDomains.Dock;
        }

        if (!ConfigStructuralComparer.EqualsWidgets(previous.Widgets, current.Widgets))
        {
            domains |= ConfigChangeDomains.WidgetsLayout;
        }

        if (!ConfigStructuralComparer.EqualsDesktopZones(previous.DesktopZones, current.DesktopZones))
        {
            domains |= ConfigChangeDomains.DesktopZones;
        }

        if (!ConfigStructuralComparer.EqualsWallpaper(previous.Wallpaper, current.Wallpaper) || pauseChanged)
        {
            domains |= ConfigChangeDomains.Wallpaper;
        }

        if (!string.Equals(prevGen.FluidOrbPalette, currGen.FluidOrbPalette, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(prevGen.CustomPaletteSpec, currGen.CustomPaletteSpec, StringComparison.Ordinal))
        {
            domains |= ConfigChangeDomains.OrbPalette;
        }

        if (!string.Equals(previous.MagicWidgets.PreferredProvider, current.MagicWidgets.PreferredProvider, StringComparison.OrdinalIgnoreCase) ||
            !ConfigStructuralComparer.EqualsStringList(previous.MagicWidgets.DisabledProviders, current.MagicWidgets.DisabledProviders))
        {
            domains |= ConfigChangeDomains.MagicCreator;
        }

        if (!ConfigStructuralComparer.EqualsNotesSync(previous.NotesSync, current.NotesSync))
        {
            domains |= ConfigChangeDomains.NotesSync;
        }

        if (prevGen.AutoCheckUpdates != currGen.AutoCheckUpdates ||
            !string.Equals(prevGen.SkippedUpdateVersion, currGen.SkippedUpdateVersion, StringComparison.OrdinalIgnoreCase) ||
            prevGen.LastUpdateCheckUtc != currGen.LastUpdateCheckUtc)
        {
            domains |= ConfigChangeDomains.Updates;
        }

        if (!ConfigStructuralComparer.EqualsHotkeys(previous.Hotkeys, current.Hotkeys))
        {
            domains |= ConfigChangeDomains.Hotkeys;
        }

        if (!ConfigStructuralComparer.EqualsExtensions(previous.Extensions, current.Extensions))
        {
            domains |= ConfigChangeDomains.Extensions;
        }

        if (!ConfigStructuralComparer.EqualsAiQuota(previous.AiQuota, current.AiQuota) ||
            !ConfigStructuralComparer.EqualsGenie(previous.Genie, current.Genie) ||
            !ConfigStructuralComparer.EqualsLocalApi(previous.LocalApi, current.LocalApi) ||
            !ConfigStructuralComparer.EqualsSilentConsole(previous.SilentConsole, current.SilentConsole) ||
            previous.SchemaVersion != current.SchemaVersion ||
            prevGen.AutoStart != currGen.AutoStart ||
            prevGen.HasSeenWelcome != currGen.HasSeenWelcome ||
            prevGen.CleanRecycleBinOnDiskClean != currGen.CleanRecycleBinOnDiskClean)
        {
            domains |= ConfigChangeDomains.Other;
        }

        return domains;
    }
}
