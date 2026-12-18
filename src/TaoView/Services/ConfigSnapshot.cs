using System.Runtime.CompilerServices;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Explicit typed deep-cloner for <see cref="TaoViewConfig"/>.
/// Replaces JSON round-trip cloning while preserving dictionary comparers, nested collections,
/// and immutable string references.
/// </summary>
internal static class ConfigSnapshot
{
    public static TaoViewConfig Clone(TaoViewConfig? source)
    {
        if (source is null)
            return DefaultConfigFactory.CreateDefault();

        var target = new TaoViewConfig
        {
            SchemaVersion = source.SchemaVersion
        };

        CopyGeneral(source.General, target.General);
        CopyTopBar(source.TopBar, target.TopBar);
        CopyDock(source.Dock, target.Dock);
        CopyWidgets(source.Widgets, target.Widgets);
        CopyDesktopZones(source.DesktopZones, target.DesktopZones);
        CopyGenie(source.Genie, target.Genie);
        CopyWallpaper(source.Wallpaper, target.Wallpaper);
        CopyHotkeys(source.Hotkeys, target.Hotkeys);
        CopyNotesSync(source.NotesSync, target.NotesSync);
        CopyMagicWidgets(source.MagicWidgets, target.MagicWidgets);
        CopyLocalApi(source.LocalApi, target.LocalApi);
        CopySilentConsole(source.SilentConsole, target.SilentConsole);
        CopyExtensions(source.Extensions, target.Extensions);
        CopyAiQuota(source.AiQuota, target.AiQuota);

        return target;
    }

    private static void CopyGeneral(GeneralSettings? src, GeneralSettings dst)
    {
        if (src is null) return;
        dst.AutoStart = src.AutoStart;
        dst.Theme = src.Theme;
        dst.MotionLevel = src.MotionLevel;
        dst.HasSeenWelcome = src.HasSeenWelcome;
        dst.IconStyle = src.IconStyle;
        dst.GlassOpacity = src.GlassOpacity;
        dst.GlassCornerRadius = src.GlassCornerRadius;
        dst.AccentColor = src.AccentColor;
        dst.HideNativeTaskbar = src.HideNativeTaskbar;
        dst.PauseOnFullscreen = src.PauseOnFullscreen;
        dst.FluidOrbPalette = src.FluidOrbPalette;
        dst.CustomPaletteSpec = src.CustomPaletteSpec;
        dst.CleanRecycleBinOnDiskClean = src.CleanRecycleBinOnDiskClean;
        dst.AutoCheckUpdates = src.AutoCheckUpdates;
        dst.SkippedUpdateVersion = src.SkippedUpdateVersion;
        dst.LastUpdateCheckUtc = src.LastUpdateCheckUtc;
    }

    private static void CopyTopBar(TopBarSettings? src, TopBarSettings dst)
    {
        if (src is null) return;
        dst.Enabled = src.Enabled;
        dst.BrandText = src.BrandText;
        dst.Height = src.Height;
        dst.ReserveWorkArea = src.ReserveWorkArea;
        dst.ShowActiveWindow = src.ShowActiveWindow;
        dst.ShowImeIndicator = src.ShowImeIndicator;
        dst.ShowSystemStats = src.ShowSystemStats;
        dst.ShowAiQuota = src.ShowAiQuota;
        dst.ShowVolume = src.ShowVolume;
        dst.ShowNetwork = src.ShowNetwork;
        dst.ShowBluetooth = src.ShowBluetooth;
        dst.ShowQuickPanel = src.ShowQuickPanel;
        dst.ShowNotifications = src.ShowNotifications;
        dst.ShowClock = src.ShowClock;
        dst.ClockShowSeconds = src.ClockShowSeconds;
        dst.Clock24Hour = src.Clock24Hour;
    }

    private static void CopyDock(DockSettings? src, DockSettings dst)
    {
        if (src is null) return;
        dst.Enabled = src.Enabled;
        dst.IconSize = src.IconSize;
        dst.EnableMagnification = src.EnableMagnification;
        dst.MagnificationScale = src.MagnificationScale;
        dst.AutoHideMode = src.AutoHideMode;
        dst.ShowRunningIndicator = src.ShowRunningIndicator;
        dst.ShowSystemShortcuts = src.ShowSystemShortcuts;
        dst.ShowStartButton = src.ShowStartButton;
        dst.ShowTrayButton = src.ShowTrayButton;
        dst.BottomMargin = src.BottomMargin;

        var srcPins = src.PinnedApps;
        if (srcPins is null)
        {
            dst.PinnedApps = new List<PinnedAppItem>();
            return;
        }

        int count = srcPins.Count;
        if (count == 0) return;

        var dstPins = new List<PinnedAppItem>(count);
        for (int i = 0; i < count; i++)
        {
            var pin = srcPins[i];
            dstPins.Add(pin is null ? null! : ClonePinnedApp(pin));
        }
        dst.PinnedApps = dstPins;
    }

    private static PinnedAppItem ClonePinnedApp(PinnedAppItem src)
    {
        // Bypass default Guid.NewGuid().ToString("N") initializer since all fields are assigned below.
        var copy = (PinnedAppItem)RuntimeHelpers.GetUninitializedObject(typeof(PinnedAppItem));
        copy.Id = src.Id;
        copy.Name = src.Name;
        copy.ExecutablePath = src.ExecutablePath;
        copy.Arguments = src.Arguments;
        copy.Kind = src.Kind;
        copy.IconPath = src.IconPath;
        copy.AppUserModelId = src.AppUserModelId;
        return copy;
    }

    private static void CopyWidgets(WidgetsSettings? src, WidgetsSettings dst)
    {
        if (src is null) return;
        dst.Enabled = src.Enabled;
        dst.Locked = src.Locked;
        dst.WeatherCity = src.WeatherCity;

        var srcCards = src.Cards;
        if (srcCards is null)
        {
            dst.Cards = new List<DesktopCardConfig>();
            return;
        }

        int count = srcCards.Count;
        if (count == 0) return;

        var dstCards = new List<DesktopCardConfig>(count);
        for (int i = 0; i < count; i++)
        {
            var card = srcCards[i];
            dstCards.Add(card is null ? null! : CloneCard(card));
        }
        dst.Cards = dstCards;
    }

    private static DesktopCardConfig CloneCard(DesktopCardConfig src) => new()
    {
        Id = src.Id,
        Type = src.Type,
        Enabled = src.Enabled,
        PageId = src.PageId,
        Col = src.Col,
        Row = src.Row,
        SpanCols = src.SpanCols,
        SpanRows = src.SpanRows,
        X = src.X,
        Y = src.Y,
        Width = src.Width,
        Height = src.Height,
        Opacity = src.Opacity,
        AlbumFolderPath = src.AlbumFolderPath,
        AlbumImagePath = src.AlbumImagePath,
        MagicWidgetId = src.MagicWidgetId
    };

    private static void CopyDesktopZones(DesktopZonesSettings? src, DesktopZonesSettings dst)
    {
        if (src is null) return;
        dst.EnableDesktopZones = src.EnableDesktopZones;
        dst.HideNativeDesktopIcons = src.HideNativeDesktopIcons;
        dst.OpenGridMode = src.OpenGridMode;
        dst.MicroGridUnitDip = src.MicroGridUnitDip;
        dst.MaxFirstPageIcons = src.MaxFirstPageIcons;
        dst.Locked = src.Locked;
        dst.IconSize = src.IconSize;
        dst.SortMode = src.SortMode;
        dst.OverflowCardTitle = src.OverflowCardTitle;
        dst.OverflowCardPageId = src.OverflowCardPageId;
        dst.OverflowCardCol = src.OverflowCardCol;
        dst.OverflowCardRow = src.OverflowCardRow;

        dst.IconGridPositions = CloneGridPositions(src.IconGridPositions, dst.IconGridPositions);
        dst.FileCards = CloneFileCards(src.FileCards, dst.FileCards);
        dst.OverflowStoredPaths = CloneStringList(src.OverflowStoredPaths, dst.OverflowStoredPaths);
        dst.Zones = CloneZones(src.Zones, dst.Zones);
        dst.ItemZoneAssignments = CloneStringDictionary(src.ItemZoneAssignments, dst.ItemZoneAssignments);
    }

    private static Dictionary<string, DesktopIconGridPosition> CloneGridPositions(
        Dictionary<string, DesktopIconGridPosition>? src,
        Dictionary<string, DesktopIconGridPosition> defaultEmpty)
    {
        if (src is null)
            return defaultEmpty;

        var comparer = src.Comparer ?? StringComparer.OrdinalIgnoreCase;
        if (src.Count == 0 && ReferenceEquals(comparer, defaultEmpty.Comparer))
            return defaultEmpty;

        var dst = new Dictionary<string, DesktopIconGridPosition>(src.Count, comparer);
        foreach (var kv in src)
        {
            var pos = kv.Value;
            dst[kv.Key] = pos is null
                ? null!
                : new DesktopIconGridPosition
                {
                    PageId = pos.PageId,
                    Col = pos.Col,
                    Row = pos.Row
                };
        }
        return dst;
    }

    private static List<DesktopFileCardConfig> CloneFileCards(
        List<DesktopFileCardConfig>? src,
        List<DesktopFileCardConfig> defaultEmpty)
    {
        if (src is null || src.Count == 0)
            return defaultEmpty;

        int count = src.Count;
        var dst = new List<DesktopFileCardConfig>(count);
        for (int i = 0; i < count; i++)
        {
            var fc = src[i];
            dst.Add(fc is null ? null! : CloneFileCard(fc));
        }
        return dst;
    }

    private static DesktopFileCardConfig CloneFileCard(DesktopFileCardConfig src)
    {
        var copy = (DesktopFileCardConfig)RuntimeHelpers.GetUninitializedObject(typeof(DesktopFileCardConfig));
        copy.Id = src.Id;
        copy.Title = src.Title;
        copy.PageId = src.PageId;
        copy.Col = src.Col;
        copy.Row = src.Row;
        copy.SpanCols = src.SpanCols;
        copy.SpanRows = src.SpanRows;
        copy.IsOverflowAutoCard = src.IsOverflowAutoCard;
        copy.FilePaths = CloneStringList(src.FilePaths, null);
        return copy;
    }

    private static List<DesktopZoneConfig> CloneZones(
        List<DesktopZoneConfig>? src,
        List<DesktopZoneConfig> defaultEmpty)
    {
        if (src is null || src.Count == 0)
            return defaultEmpty;

        int count = src.Count;
        var dst = new List<DesktopZoneConfig>(count);
        for (int i = 0; i < count; i++)
        {
            var z = src[i];
            dst.Add(z is null ? null! : CloneZone(z));
        }
        return dst;
    }

    private static DesktopZoneConfig CloneZone(DesktopZoneConfig src)
    {
        var copy = (DesktopZoneConfig)RuntimeHelpers.GetUninitializedObject(typeof(DesktopZoneConfig));
        copy.Id = src.Id;
        copy.Title = src.Title;
        copy.DefaultCategory = src.DefaultCategory;
        copy.Collapsed = src.Collapsed;
        copy.X = src.X;
        copy.Y = src.Y;
        copy.Width = src.Width;
        copy.Height = src.Height;
        copy.Opacity = src.Opacity;
        return copy;
    }

    private static void CopyGenie(GenieSettings? src, GenieSettings dst)
    {
        if (src is null) return;
        dst.EnableGenieAnimation = src.EnableGenieAnimation;
        dst.MinimizeDurationMs = src.MinimizeDurationMs;
        dst.RestoreDurationMs = src.RestoreDurationMs;
        dst.MeshColumns = src.MeshColumns;
        dst.MeshRows = src.MeshRows;
    }

    private static void CopyWallpaper(WallpaperSettings? src, WallpaperSettings dst)
    {
        if (src is null) return;
        dst.Enabled = src.Enabled;
        dst.PresetId = src.PresetId;
        dst.CustomMediaPath = src.CustomMediaPath;
        dst.FpsLimit = src.FpsLimit;
        dst.InteractiveMouse = src.InteractiveMouse;
        dst.Brightness = src.Brightness;
        dst.Speed = src.Speed;
        dst.RenderScale = src.RenderScale;
        dst.Palette = src.Palette;
        dst.ParallaxWallpaperId = src.ParallaxWallpaperId;
    }

    private static void CopyHotkeys(HotkeysSettings? src, HotkeysSettings dst)
    {
        if (src is null) return;
        dst.DesktopPrevPage = src.DesktopPrevPage;
        dst.DesktopNextPage = src.DesktopNextPage;
        dst.OpenSettings = src.OpenSettings;
        dst.ToggleDesktopSearch = src.ToggleDesktopSearch;
        dst.ToggleNativeDesktopIcons = src.ToggleNativeDesktopIcons;
        dst.OptimizeMemory = src.OptimizeMemory;
        dst.OpenTaskManager = src.OpenTaskManager;
    }

    private static void CopyNotesSync(QuickNotesSyncSettings? src, QuickNotesSyncSettings dst)
    {
        if (src is null) return;
        dst.Enabled = src.Enabled;
        dst.Repository = src.Repository;
        dst.Branch = src.Branch;
        dst.FilePath = src.FilePath;
        dst.EncryptedTokenBase64 = src.EncryptedTokenBase64;
        dst.AutoSyncOnEdit = src.AutoSyncOnEdit;
        dst.PreferredRoute = src.PreferredRoute;
        dst.CustomProxyBaseUrl = src.CustomProxyBaseUrl;
        dst.LastSyncUtc = src.LastSyncUtc;
        dst.LastSyncRoute = src.LastSyncRoute;
        dst.LastSyncLatencyMs = src.LastSyncLatencyMs;
        dst.LastSyncMessage = src.LastSyncMessage;
    }

    private static void CopyMagicWidgets(MagicWidgetsSettings? src, MagicWidgetsSettings dst)
    {
        if (src is null) return;
        dst.PreferredProvider = src.PreferredProvider;
        dst.DisabledProviders = CloneStringList(src.DisabledProviders, dst.DisabledProviders);
    }

    private static void CopyLocalApi(LocalApiSettings? src, LocalApiSettings dst)
    {
        if (src is null) return;
        dst.Enabled = src.Enabled;
        dst.Port = src.Port;
    }

    private static void CopySilentConsole(SilentConsoleSettings? src, SilentConsoleSettings dst)
    {
        if (src is null) return;
        dst.Enabled = src.Enabled;
        dst.Whitelist = CloneStringList(src.Whitelist, dst.Whitelist);
    }

    private static void CopyExtensions(ExtensionsSettings? src, ExtensionsSettings dst)
    {
        if (src is null) return;
        dst.IconPackEnabled = src.IconPackEnabled;
        dst.ActiveIconPackId = src.ActiveIconPackId;
        dst.EnabledExtensionIds = CloneStringList(src.EnabledExtensionIds, dst.EnabledExtensionIds);
    }

    private static void CopyAiQuota(AiQuotaSettings? src, AiQuotaSettings dst)
    {
        if (src is null) return;
        dst.Enabled = src.Enabled;
        dst.DisplayMode = src.DisplayMode;
        dst.PollIntervalSeconds = src.PollIntervalSeconds;
        dst.PinnedTopBarProviderId = src.PinnedTopBarProviderId;
        dst.EnabledProviders = CloneStringList(src.EnabledProviders, null);
        dst.EncryptedApiKeysBase64 = CloneStringDictionary(src.EncryptedApiKeysBase64, dst.EncryptedApiKeysBase64);
    }

    private static List<string> CloneStringList(List<string>? src, List<string>? defaultEmpty)
    {
        if (src is null || src.Count == 0)
            return defaultEmpty ?? new List<string>();

        int count = src.Count;
        var dst = new List<string>(count);
        for (int i = 0; i < count; i++)
            dst.Add(src[i]);
        return dst;
    }

    private static Dictionary<string, string> CloneStringDictionary(
        Dictionary<string, string>? src,
        Dictionary<string, string> defaultEmpty)
    {
        if (src is null)
            return defaultEmpty;

        var comparer = src.Comparer ?? StringComparer.OrdinalIgnoreCase;
        if (src.Count == 0 && ReferenceEquals(comparer, defaultEmpty.Comparer))
            return defaultEmpty;

        var dst = new Dictionary<string, string>(src.Count, comparer);
        foreach (var kv in src)
            dst[kv.Key] = kv.Value;
        return dst;
    }
}
