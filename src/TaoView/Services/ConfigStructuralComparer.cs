using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Allocation-free typed structural equality comparisons for <see cref="TaoViewConfig"/> sections.
/// Replaces JSON serialization-based equality checks with early-exit field/collection comparisons.
/// </summary>
internal static class ConfigStructuralComparer
{
    public static bool EqualsConfig(TaoViewConfig? a, TaoViewConfig? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.SchemaVersion == b.SchemaVersion
            && EqualsGeneralExact(a.General, b.General)
            && EqualsTopBar(a.TopBar, b.TopBar)
            && EqualsDock(a.Dock, b.Dock)
            && EqualsWidgets(a.Widgets, b.Widgets)
            && EqualsDesktopZones(a.DesktopZones, b.DesktopZones)
            && EqualsGenie(a.Genie, b.Genie)
            && EqualsWallpaper(a.Wallpaper, b.Wallpaper)
            && EqualsHotkeys(a.Hotkeys, b.Hotkeys)
            && EqualsNotesSync(a.NotesSync, b.NotesSync)
            && EqualsMagicWidgets(a.MagicWidgets, b.MagicWidgets)
            && EqualsLocalApi(a.LocalApi, b.LocalApi)
            && EqualsSilentConsole(a.SilentConsole, b.SilentConsole)
            && EqualsExtensions(a.Extensions, b.Extensions)
            && EqualsAiQuota(a.AiQuota, b.AiQuota);
    }

    public static bool EqualsGeneralExact(GeneralSettings? a, GeneralSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.AutoStart == b.AutoStart
            && a.HasSeenWelcome == b.HasSeenWelcome
            && a.HideNativeTaskbar == b.HideNativeTaskbar
            && a.PauseOnFullscreen == b.PauseOnFullscreen
            && a.CleanRecycleBinOnDiskClean == b.CleanRecycleBinOnDiskClean
            && a.AutoCheckUpdates == b.AutoCheckUpdates
            && a.LastUpdateCheckUtc == b.LastUpdateCheckUtc
            && DoubleEquals(a.GlassOpacity, b.GlassOpacity)
            && DoubleEquals(a.GlassCornerRadius, b.GlassCornerRadius)
            && string.Equals(a.Theme, b.Theme, StringComparison.Ordinal)
            && string.Equals(a.MotionLevel, b.MotionLevel, StringComparison.Ordinal)
            && string.Equals(a.IconStyle, b.IconStyle, StringComparison.Ordinal)
            && string.Equals(a.AccentColor, b.AccentColor, StringComparison.Ordinal)
            && string.Equals(a.FluidOrbPalette, b.FluidOrbPalette, StringComparison.Ordinal)
            && string.Equals(a.CustomPaletteSpec, b.CustomPaletteSpec, StringComparison.Ordinal)
            && string.Equals(a.SkippedUpdateVersion, b.SkippedUpdateVersion, StringComparison.Ordinal);
    }

    public static bool EqualsTopBar(TopBarSettings? a, TopBarSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.Enabled == b.Enabled
            && a.Height == b.Height
            && a.ReserveWorkArea == b.ReserveWorkArea
            && a.ShowActiveWindow == b.ShowActiveWindow
            && a.ShowImeIndicator == b.ShowImeIndicator
            && a.ShowSystemStats == b.ShowSystemStats
            && a.ShowAiQuota == b.ShowAiQuota
            && a.ShowVolume == b.ShowVolume
            && a.ShowNetwork == b.ShowNetwork
            && a.ShowBluetooth == b.ShowBluetooth
            && a.ShowQuickPanel == b.ShowQuickPanel
            && a.ShowNotifications == b.ShowNotifications
            && a.ShowClock == b.ShowClock
            && a.ClockShowSeconds == b.ClockShowSeconds
            && a.Clock24Hour == b.Clock24Hour
            && string.Equals(a.BrandText, b.BrandText, StringComparison.Ordinal);
    }

    public static bool EqualsDock(DockSettings? a, DockSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        if (a.Enabled != b.Enabled
            || a.IconSize != b.IconSize
            || a.EnableMagnification != b.EnableMagnification
            || a.AutoHideMode != b.AutoHideMode
            || a.ShowRunningIndicator != b.ShowRunningIndicator
            || a.ShowSystemShortcuts != b.ShowSystemShortcuts
            || a.ShowStartButton != b.ShowStartButton
            || a.ShowTrayButton != b.ShowTrayButton
            || a.BottomMargin != b.BottomMargin
            || !DoubleEquals(a.MagnificationScale, b.MagnificationScale))
        {
            return false;
        }

        return EqualsPinnedAppList(a.PinnedApps, b.PinnedApps);
    }

    public static bool EqualsWidgets(WidgetsSettings? a, WidgetsSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        if (a.Enabled != b.Enabled
            || a.Locked != b.Locked
            || !string.Equals(a.WeatherCity, b.WeatherCity, StringComparison.Ordinal))
        {
            return false;
        }

        return EqualsCardList(a.Cards, b.Cards);
    }

    public static bool EqualsDesktopZones(DesktopZonesSettings? a, DesktopZonesSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        if (a.EnableDesktopZones != b.EnableDesktopZones
            || a.HideNativeDesktopIcons != b.HideNativeDesktopIcons
            || a.OpenGridMode != b.OpenGridMode
            || a.MaxFirstPageIcons != b.MaxFirstPageIcons
            || a.Locked != b.Locked
            || a.IconSize != b.IconSize
            || a.SortMode != b.SortMode
            || a.OverflowCardPageId != b.OverflowCardPageId
            || a.OverflowCardCol != b.OverflowCardCol
            || a.OverflowCardRow != b.OverflowCardRow
            || !DoubleEquals(a.MicroGridUnitDip, b.MicroGridUnitDip)
            || !string.Equals(a.OverflowCardTitle, b.OverflowCardTitle, StringComparison.Ordinal))
        {
            return false;
        }

        return EqualsStringList(a.OverflowStoredPaths, b.OverflowStoredPaths)
            && EqualsFileCardList(a.FileCards, b.FileCards)
            && EqualsZoneList(a.Zones, b.Zones)
            && EqualsGridPositionDictionary(a.IconGridPositions, b.IconGridPositions)
            && EqualsStringDictionary(a.ItemZoneAssignments, b.ItemZoneAssignments);
    }

    public static bool EqualsGenie(GenieSettings? a, GenieSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.EnableGenieAnimation == b.EnableGenieAnimation
            && a.MinimizeDurationMs == b.MinimizeDurationMs
            && a.RestoreDurationMs == b.RestoreDurationMs
            && a.MeshColumns == b.MeshColumns
            && a.MeshRows == b.MeshRows;
    }

    public static bool EqualsWallpaper(WallpaperSettings? a, WallpaperSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.Enabled == b.Enabled
            && a.FpsLimit == b.FpsLimit
            && a.InteractiveMouse == b.InteractiveMouse
            && DoubleEquals(a.Brightness, b.Brightness)
            && DoubleEquals(a.Speed, b.Speed)
            && DoubleEquals(a.RenderScale, b.RenderScale)
            && string.Equals(a.PresetId, b.PresetId, StringComparison.Ordinal)
            && string.Equals(a.CustomMediaPath, b.CustomMediaPath, StringComparison.Ordinal)
            && string.Equals(a.Palette, b.Palette, StringComparison.Ordinal)
            && string.Equals(a.ParallaxWallpaperId, b.ParallaxWallpaperId, StringComparison.Ordinal);
    }

    public static bool EqualsHotkeys(HotkeysSettings? a, HotkeysSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return string.Equals(a.DesktopPrevPage, b.DesktopPrevPage, StringComparison.Ordinal)
            && string.Equals(a.DesktopNextPage, b.DesktopNextPage, StringComparison.Ordinal)
            && string.Equals(a.OpenSettings, b.OpenSettings, StringComparison.Ordinal)
            && string.Equals(a.ToggleDesktopSearch, b.ToggleDesktopSearch, StringComparison.Ordinal)
            && string.Equals(a.ToggleNativeDesktopIcons, b.ToggleNativeDesktopIcons, StringComparison.Ordinal)
            && string.Equals(a.OptimizeMemory, b.OptimizeMemory, StringComparison.Ordinal)
            && string.Equals(a.OpenTaskManager, b.OpenTaskManager, StringComparison.Ordinal);
    }

    public static bool EqualsNotesSync(QuickNotesSyncSettings? a, QuickNotesSyncSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.Enabled == b.Enabled
            && a.AutoSyncOnEdit == b.AutoSyncOnEdit
            && a.LastSyncLatencyMs == b.LastSyncLatencyMs
            && a.LastSyncUtc == b.LastSyncUtc
            && string.Equals(a.Repository, b.Repository, StringComparison.Ordinal)
            && string.Equals(a.Branch, b.Branch, StringComparison.Ordinal)
            && string.Equals(a.FilePath, b.FilePath, StringComparison.Ordinal)
            && string.Equals(a.EncryptedTokenBase64, b.EncryptedTokenBase64, StringComparison.Ordinal)
            && string.Equals(a.PreferredRoute, b.PreferredRoute, StringComparison.Ordinal)
            && string.Equals(a.CustomProxyBaseUrl, b.CustomProxyBaseUrl, StringComparison.Ordinal)
            && string.Equals(a.LastSyncRoute, b.LastSyncRoute, StringComparison.Ordinal)
            && string.Equals(a.LastSyncMessage, b.LastSyncMessage, StringComparison.Ordinal);
    }

    public static bool EqualsMagicWidgets(MagicWidgetsSettings? a, MagicWidgetsSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return string.Equals(a.PreferredProvider, b.PreferredProvider, StringComparison.Ordinal)
            && EqualsStringList(a.DisabledProviders, b.DisabledProviders);
    }

    public static bool EqualsLocalApi(LocalApiSettings? a, LocalApiSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.Enabled == b.Enabled && a.Port == b.Port;
    }

    public static bool EqualsSilentConsole(SilentConsoleSettings? a, SilentConsoleSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.Enabled == b.Enabled
            && EqualsStringList(a.Whitelist, b.Whitelist);
    }

    public static bool EqualsExtensions(ExtensionsSettings? a, ExtensionsSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.IconPackEnabled == b.IconPackEnabled
            && string.Equals(a.ActiveIconPackId, b.ActiveIconPackId, StringComparison.Ordinal)
            && EqualsStringList(a.EnabledExtensionIds, b.EnabledExtensionIds);
    }

    public static bool EqualsAiQuota(AiQuotaSettings? a, AiQuotaSettings? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.Enabled == b.Enabled
            && a.PollIntervalSeconds == b.PollIntervalSeconds
            && string.Equals(a.DisplayMode, b.DisplayMode, StringComparison.Ordinal)
            && string.Equals(a.PinnedTopBarProviderId, b.PinnedTopBarProviderId, StringComparison.Ordinal)
            && EqualsStringList(a.EnabledProviders, b.EnabledProviders)
            && EqualsStringDictionary(a.EncryptedApiKeysBase64, b.EncryptedApiKeysBase64);
    }

    public static bool EqualsStringList(List<string>? a, List<string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        int count = a.Count;
        if (count != b.Count) return false;
        for (int i = 0; i < count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool EqualsPinnedAppList(List<PinnedAppItem>? a, List<PinnedAppItem>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        int count = a.Count;
        if (count != b.Count) return false;
        for (int i = 0; i < count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (ReferenceEquals(x, y)) continue;
            if (x is null || y is null) return false;
            if (x.Kind != y.Kind
                || !string.Equals(x.Id, y.Id, StringComparison.Ordinal)
                || !string.Equals(x.Name, y.Name, StringComparison.Ordinal)
                || !string.Equals(x.ExecutablePath, y.ExecutablePath, StringComparison.Ordinal)
                || !string.Equals(x.Arguments, y.Arguments, StringComparison.Ordinal)
                || !string.Equals(x.IconPath, y.IconPath, StringComparison.Ordinal)
                || !string.Equals(x.AppUserModelId, y.AppUserModelId, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool EqualsCardList(List<DesktopCardConfig>? a, List<DesktopCardConfig>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        int count = a.Count;
        if (count != b.Count) return false;
        for (int i = 0; i < count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (ReferenceEquals(x, y)) continue;
            if (x is null || y is null) return false;
            if (x.Type != y.Type
                || x.Enabled != y.Enabled
                || x.PageId != y.PageId
                || x.Col != y.Col
                || x.Row != y.Row
                || x.SpanCols != y.SpanCols
                || x.SpanRows != y.SpanRows
                || !DoubleEquals(x.X, y.X)
                || !DoubleEquals(x.Y, y.Y)
                || !DoubleEquals(x.Width, y.Width)
                || !DoubleEquals(x.Height, y.Height)
                || !DoubleEquals(x.Opacity, y.Opacity)
                || !string.Equals(x.Id, y.Id, StringComparison.Ordinal)
                || !string.Equals(x.AlbumFolderPath, y.AlbumFolderPath, StringComparison.Ordinal)
                || !string.Equals(x.AlbumImagePath, y.AlbumImagePath, StringComparison.Ordinal)
                || !string.Equals(x.MagicWidgetId, y.MagicWidgetId, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool EqualsFileCardList(List<DesktopFileCardConfig>? a, List<DesktopFileCardConfig>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        int count = a.Count;
        if (count != b.Count) return false;
        for (int i = 0; i < count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (ReferenceEquals(x, y)) continue;
            if (x is null || y is null) return false;
            if (x.PageId != y.PageId
                || x.Col != y.Col
                || x.Row != y.Row
                || x.SpanCols != y.SpanCols
                || x.SpanRows != y.SpanRows
                || x.IsOverflowAutoCard != y.IsOverflowAutoCard
                || !string.Equals(x.Id, y.Id, StringComparison.Ordinal)
                || !string.Equals(x.Title, y.Title, StringComparison.Ordinal)
                || !EqualsStringList(x.FilePaths, y.FilePaths))
            {
                return false;
            }
        }
        return true;
    }

    private static bool EqualsZoneList(List<DesktopZoneConfig>? a, List<DesktopZoneConfig>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        int count = a.Count;
        if (count != b.Count) return false;
        for (int i = 0; i < count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (ReferenceEquals(x, y)) continue;
            if (x is null || y is null) return false;
            if (x.DefaultCategory != y.DefaultCategory
                || x.Collapsed != y.Collapsed
                || !DoubleEquals(x.X, y.X)
                || !DoubleEquals(x.Y, y.Y)
                || !DoubleEquals(x.Width, y.Width)
                || !DoubleEquals(x.Height, y.Height)
                || !DoubleEquals(x.Opacity, y.Opacity)
                || !string.Equals(x.Id, y.Id, StringComparison.Ordinal)
                || !string.Equals(x.Title, y.Title, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool EqualsGridPositionDictionary(
        Dictionary<string, DesktopIconGridPosition>? a,
        Dictionary<string, DesktopIconGridPosition>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        int count = a.Count;
        if (count != b.Count) return false;
        if (count == 0) return true;

        var eA = a.GetEnumerator();
        var eB = b.GetEnumerator();
        bool sameOrder = true;
        while (eA.MoveNext())
        {
            var kvA = eA.Current;
            if (sameOrder && eB.MoveNext())
            {
                var kvB = eB.Current;
                if (string.Equals(kvA.Key, kvB.Key, StringComparison.Ordinal))
                {
                    if (!EqualsGridPosition(kvA.Value, kvB.Value))
                        return false;
                    continue;
                }
                sameOrder = false;
            }

            if (!b.TryGetValue(kvA.Key, out var bVal) || !EqualsGridPosition(kvA.Value, bVal))
                return false;
        }

        if (!sameOrder && !Equals(a.Comparer, b.Comparer))
        {
            foreach (var kv in b)
            {
                if (!a.ContainsKey(kv.Key))
                    return false;
            }
        }

        return true;
    }

    private static bool EqualsGridPosition(DesktopIconGridPosition? aVal, DesktopIconGridPosition? bVal)
    {
        if (ReferenceEquals(aVal, bVal)) return true;
        if (aVal is null || bVal is null) return false;
        return aVal.PageId == bVal.PageId && aVal.Col == bVal.Col && aVal.Row == bVal.Row;
    }

    private static bool EqualsStringDictionary(
        Dictionary<string, string>? a,
        Dictionary<string, string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        int count = a.Count;
        if (count != b.Count) return false;
        if (count == 0) return true;

        var eA = a.GetEnumerator();
        var eB = b.GetEnumerator();
        bool sameOrder = true;
        while (eA.MoveNext())
        {
            var kvA = eA.Current;
            if (sameOrder && eB.MoveNext())
            {
                var kvB = eB.Current;
                if (string.Equals(kvA.Key, kvB.Key, StringComparison.Ordinal))
                {
                    if (!string.Equals(kvA.Value, kvB.Value, StringComparison.Ordinal))
                        return false;
                    continue;
                }
                sameOrder = false;
            }

            if (!b.TryGetValue(kvA.Key, out var bVal) || !string.Equals(kvA.Value, bVal, StringComparison.Ordinal))
                return false;
        }

        if (!sameOrder && !Equals(a.Comparer, b.Comparer))
        {
            foreach (var kv in b)
            {
                if (!a.ContainsKey(kv.Key))
                    return false;
            }
        }

        return true;
    }

    private static bool DoubleEquals(double a, double b) =>
        a == b || (double.IsNaN(a) && double.IsNaN(b));
}
