using System.Text.Json.Serialization;

namespace TaoView.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DockAutoHideMode
{
    Never,
    OnOverlap,
    Always
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PinnedItemKind
{
    App,
    ThisPC,
    RecycleBin,
    Settings,
    Folder,
    StartMenu,
    WindowsSettings,
    TrayDrawer
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WidgetCardType
{
    // v2 1:1 Magic 视界 right-column cards
    WeatherClock,   // 17x8 (295x139 DIP) composite weather + big clock card
    CpuGpu,         // 8x8  (139x139 DIP) CPU / GPU metrics card
    RamSsd,         // 8x8  (139x139 DIP) RAM / SSD dual-ring + boost/clean card
    MonthCalendar,  // 8x8  (139x139 DIP) minimalist full-month + lunar calendar card
    FluidOrb,       // 8x8  (139x139 DIP) FluidOrb ambient companion card
    PhotoAlbum,     // 17x8 (295x139 DIP) optional full-bleed album carousel card
    QuickNotes,     // 17x8 (295x139 DIP) optional borderless quick notes card

    // Optional AI / Coding Agent widgets (all disabled by default)
    HerdrQuota,     // 17x8 (295x139 DIP) Herdr provider quota rings (requires Herdr installed)
    HerdrAgents,    // 17x8 (295x139 DIP) Herdr live working agents & TOK/S (requires Herdr installed)
    CodingTokens,   // 17x8 (295x139 DIP) Local all-agent token usage: today/month/total (independent of Herdr)
    NativeAiQuota,  // 17x8 (295x139 DIP) Native + local AI subscription quota rings (independent of Herdr)

    // Legacy v1 compatibility aliases
    ClockCalendar,
    SystemMonitor,
    QuickLaunch,
    Weather,

    // Custom AI-generated declarative native Magic widget
    MagicWidget,

    // Optional on-desktop Magic Widget creator card (disabled by default)
    MagicCreator
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DesktopItemCategory
{
    App,
    Document,
    Folder,
    Media,
    Other
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DesktopSortMode
{
    Default,
    Name,
    ModifiedDesc,
    Category
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SettingsTab
{
    General,
    TopBar,
    Dock,
    Widgets,
    DesktopZones,
    Genie,
    Wallpaper,
    Hotkeys,
    MagicWidgets,
    Extensions,
    About,
    Connections
}

public sealed class TaoViewConfig
{
    public int SchemaVersion { get; set; } = 5;
    public GeneralSettings General { get; set; } = new();
    public TopBarSettings TopBar { get; set; } = new();
    public DockSettings Dock { get; set; } = new();
    public WidgetsSettings Widgets { get; set; } = new();
    public DesktopZonesSettings DesktopZones { get; set; } = new();
    public GenieSettings Genie { get; set; } = new();
    public WallpaperSettings Wallpaper { get; set; } = new();
    public HotkeysSettings Hotkeys { get; set; } = new();
    public QuickNotesSyncSettings NotesSync { get; set; } = new();
    public MagicWidgetsSettings MagicWidgets { get; set; } = new();
    public LocalApiSettings LocalApi { get; set; } = new();
    public SilentConsoleSettings SilentConsole { get; set; } = new();
    public ExtensionsSettings Extensions { get; set; } = new();
    public AiQuotaSettings AiQuota { get; set; } = new();
}

public sealed class AiQuotaSettings
{
    public bool Enabled { get; set; } = false;
    public List<string> EnabledProviders { get; set; } = new() { "claude", "codex", "copilot" };
    public string DisplayMode { get; set; } = "Remaining"; // "Remaining" | "Used"
    public int PollIntervalSeconds { get; set; } = 300;
    public string PinnedTopBarProviderId { get; set; } = string.Empty;
    public Dictionary<string, string> EncryptedApiKeysBase64 { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ExtensionsSettings
{
    public bool IconPackEnabled { get; set; } = false;
    public string ActiveIconPackId { get; set; } = string.Empty;
    public List<string> EnabledExtensionIds { get; set; } = new();
}

public sealed class SilentConsoleSettings
{
    public bool Enabled { get; set; } = true;
    public List<string> Whitelist { get; set; } = new();
}

public sealed class LocalApiSettings
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 29760;
}

public static class IconRenderStyles
{
    public const string LiquidGlass = "LiquidGlass";
    public const string DarkObsidian = "DarkObsidian";
    public const string NativeBare = "NativeBare";

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return LiquidGlass;
        return raw.Trim().ToLowerInvariant() switch
        {
            "darkobsidian" or "obsidian" or "dark" or "ios18" => DarkObsidian,
            "nativebare" or "native" or "bare" or "minimal" => NativeBare,
            _ => LiquidGlass
        };
    }
}

public sealed class GeneralSettings
{
    public bool AutoStart { get; set; } = false;
    public string Theme { get; set; } = "MagicTheme";
    /// <summary>UI motion intensity: auto (follow system) / full / reduced / off.</summary>
    public string MotionLevel { get; set; } = "auto";
    /// <summary>First-run explainer has been shown (F4).</summary>
    public bool HasSeenWelcome { get; set; } = false;
    public string IconStyle { get; set; } = IconRenderStyles.LiquidGlass;
    public double GlassOpacity { get; set; } = 0.72;
    public double GlassCornerRadius { get; set; } = 20;
    public string AccentColor { get; set; } = "#3D7FFF";
    public bool HideNativeTaskbar { get; set; } = true;
    public bool PauseOnFullscreen { get; set; } = true;
    public string FluidOrbPalette { get; set; } = "aurora";
    public string? CustomPaletteSpec { get; set; }
    /// <summary>
    /// Disabled by default so disk cleanup never silently empties the Recycle Bin unless the user opts in.
    /// </summary>
    public bool CleanRecycleBinOnDiskClean { get; set; } = false;
    public bool AutoCheckUpdates { get; set; } = true;
    public string? SkippedUpdateVersion { get; set; }
    public DateTime? LastUpdateCheckUtc { get; set; }
}

public sealed class TopBarSettings
{
    public bool Enabled { get; set; } = true;
    public string BrandText { get; set; } = "TAOVIEW";
    public int Height { get; set; } = 32;
    public bool ReserveWorkArea { get; set; } = true;
    public bool ShowActiveWindow { get; set; } = true;
    public bool ShowImeIndicator { get; set; } = true;
    public bool ShowSystemStats { get; set; } = true;
    public bool ShowAiQuota { get; set; } = false;
    public bool ShowVolume { get; set; } = true;
    public bool ShowNetwork { get; set; } = true;
    public bool ShowBluetooth { get; set; } = true;
    public bool ShowQuickPanel { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public bool ShowClock { get; set; } = true;
    public bool ClockShowSeconds { get; set; } = false;
    public bool Clock24Hour { get; set; } = true;
}

public sealed class DockSettings
{
    public bool Enabled { get; set; } = true;
    public int IconSize { get; set; } = 48;
    public bool EnableMagnification { get; set; } = true;
    public double MagnificationScale { get; set; } = 1.25;
    public DockAutoHideMode AutoHideMode { get; set; } = DockAutoHideMode.OnOverlap;
    public bool ShowRunningIndicator { get; set; } = true;
    public bool ShowSystemShortcuts { get; set; } = true;
    public bool ShowStartButton { get; set; } = true;
    public bool ShowTrayButton { get; set; } = true;
    public int BottomMargin { get; set; } = 6;
    public List<PinnedAppItem> PinnedApps { get; set; } = new();
}

public sealed class PinnedAppItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string? Arguments { get; set; }
    public PinnedItemKind Kind { get; set; } = PinnedItemKind.App;
    public string? IconPath { get; set; }
    public string? AppUserModelId { get; set; }
}

public sealed class WidgetsSettings
{
    public bool Enabled { get; set; } = true;
    public bool Locked { get; set; } = false;
    public string WeatherCity { get; set; } = "auto";
    public List<DesktopCardConfig> Cards { get; set; } = new();
}

public sealed class DesktopCardConfig
{
    public string Id { get; set; } = string.Empty;
    public WidgetCardType Type { get; set; }
    public bool Enabled { get; set; } = true;

    // v2 16u micro-grid coordinates (u = 16.0 DIP): Small 9x9 (144x144), Wide 19x9 (304x144), Large 19x19 (304x304)
    public int PageId { get; set; } = 0;
    public int Col { get; set; } = -19;
    public int Row { get; set; } = 0;
    public int SpanCols { get; set; } = 19;
    public int SpanRows { get; set; } = 9;

    // Legacy pixel fallback / custom override coordinates
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 304;
    public double Height { get; set; } = 144;
    public double Opacity { get; set; } = 0.75;

    // Optional PhotoAlbum card configuration
    public string? AlbumFolderPath { get; set; }
    public string? AlbumImagePath { get; set; }

    // Optional MagicWidget binding (32-char lowercase hex Guid when Type == WidgetCardType.MagicWidget)
    public string? MagicWidgetId { get; set; }
}

public sealed class DesktopIconGridPosition
{
    public int PageId { get; set; }
    public int Col { get; set; }
    public int Row { get; set; }
}

public sealed class DesktopFileCardConfig
{
    public string Id { get; set; } = "fcard-" + Guid.NewGuid().ToString("N")[..8];
    public string Title { get; set; } = "桌面收纳";
    public int PageId { get; set; } = 0;
    public int Col { get; set; } = 20;
    public int Row { get; set; } = 39;
    public int SpanCols { get; set; } = 9;
    public int SpanRows { get; set; } = 9;
    public bool IsOverflowAutoCard { get; set; } = false;
    public List<string> FilePaths { get; set; } = new();
}

public sealed class DesktopZonesSettings
{
    public bool EnableDesktopZones { get; set; } = true;
    /// <summary>
    /// v2 defaults to true so TaoView renders the open bare-icon 16px micro-grid cleanly on top of wallpaper.
    /// Original SysListView32 visibility is ALWAYS backed up in backup.json and unconditionally restored on disable/exit/crash.
    /// </summary>
    public bool HideNativeDesktopIcons { get; set; } = true;
    /// <summary>
    /// True = Design System 2.0 16px micro-grid + on-demand 9x9 FileCards; False = legacy zone boxes.
    /// </summary>
    public bool OpenGridMode { get; set; } = true;
    public double MicroGridUnitDip { get; set; } = 16.0;
    public int MaxFirstPageIcons { get; set; } = 35;
    public bool Locked { get; set; } = false;
    public int IconSize { get; set; } = 48;
    public DesktopSortMode SortMode { get; set; } = DesktopSortMode.Default;

    public Dictionary<string, DesktopIconGridPosition> IconGridPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<DesktopFileCardConfig> FileCards { get; set; } = new();
    /// <summary>
    /// Normalized file paths explicitly dragged by the user into the auto-overflow "桌面收纳" card.
    /// </summary>
    public List<string> OverflowStoredPaths { get; set; } = new();

    /// <summary>
    /// Persisted title &amp; micro-grid coordinates for the auto-generated overflow FileCard ("__overflow__").
    /// Negative coordinates mean automatic default placement at the end of the left icon block.
    /// </summary>
    public string OverflowCardTitle { get; set; } = "桌面收纳";
    public int OverflowCardPageId { get; set; } = 0;
    public int OverflowCardCol { get; set; } = -1;
    public int OverflowCardRow { get; set; } = -1;

    // Legacy v1 zone boxes (kept for backward compatibility)
    public List<DesktopZoneConfig> Zones { get; set; } = new();
    public Dictionary<string, string> ItemZoneAssignments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DesktopZoneConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public DesktopItemCategory DefaultCategory { get; set; } = DesktopItemCategory.Other;
    public bool Collapsed { get; set; } = false;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 360;
    public double Height { get; set; } = 240;
    public double Opacity { get; set; } = 0.68;
}

public sealed class GenieSettings
{
    public bool EnableGenieAnimation { get; set; } = true;
    public int MinimizeDurationMs { get; set; } = 320;
    public int RestoreDurationMs { get; set; } = 340;
    public int MeshColumns { get; set; } = 10;
    public int MeshRows { get; set; } = 18;
}

public sealed class WallpaperSettings
{
    /// <summary>
    /// Disabled by default for ultra-low memory footprint; enabling lazily spawns a single WebView2 window.
    /// </summary>
    public bool Enabled { get; set; } = false;
    public string PresetId { get; set; } = WallpaperPresets.OrbitWave;
    public string? CustomMediaPath { get; set; }
    public int FpsLimit { get; set; } = 60;
    public bool InteractiveMouse { get; set; } = false;
    public double Brightness { get; set; } = 1.0;
    public double Speed { get; set; } = 1.0;
    public double RenderScale { get; set; } = 1.0;
    public string Palette { get; set; } = "aurora";
    /// <summary>Active crafted 2.5D parallax wallpaper id (library folder name) when PresetId == parallax.</summary>
    public string? ParallaxWallpaperId { get; set; }
}

public sealed class HotkeysSettings
{
    public string DesktopPrevPage { get; set; } = "Ctrl+Alt+Left";
    public string DesktopNextPage { get; set; } = "Ctrl+Alt+Right";
    public string OpenSettings { get; set; } = string.Empty;
    public string ToggleDesktopSearch { get; set; } = string.Empty;
    public string ToggleNativeDesktopIcons { get; set; } = string.Empty;
    public string OptimizeMemory { get; set; } = string.Empty;
    public string OpenTaskManager { get; set; } = string.Empty;
}

public sealed class QuickNotesSyncSettings
{
    public bool Enabled { get; set; } = false;
    public string Repository { get; set; } = string.Empty;
    public string Branch { get; set; } = "main";
    public string FilePath { get; set; } = "taoview-notes.json";
    /// <summary>
    /// DPAPI-encrypted (CryptProtectData, CurrentUser) Base64 token. Never stored in plaintext.
    /// </summary>
    public string EncryptedTokenBase64 { get; set; } = string.Empty;
    public bool AutoSyncOnEdit { get; set; } = true;
    /// <summary>
    /// "auto" | "default" | "local-proxy" | "doh-resolve" | "official-edge-race" | "custom-proxy"
    /// </summary>
    public string PreferredRoute { get; set; } = "auto";
    public string CustomProxyBaseUrl { get; set; } = string.Empty;
    public DateTime? LastSyncUtc { get; set; }
    public string LastSyncRoute { get; set; } = string.Empty;
    public int LastSyncLatencyMs { get; set; }
    public string LastSyncMessage { get; set; } = string.Empty;
}

public static class DefaultConfigFactory
{
    public static List<DesktopCardConfig> CreateDefaultV2Cards() => new()
    {
        // Row 0..8: 19x9 (304x144 DIP @ u=16) Weather + Big Clock composite card (right-aligned Col = -19)
        new() { Id = "card-weather-clock", Type = WidgetCardType.WeatherClock, Enabled = true, PageId = 0, Col = -19, Row = 0, SpanCols = 19, SpanRows = 9, Width = 304, Height = 144, Opacity = 0.80 },
        // Row 10..18: Dual 9x9 (144x144 DIP) square cards side-by-side with 1-unit (16 DIP) gap
        new() { Id = "card-cpugpu", Type = WidgetCardType.CpuGpu, Enabled = true, PageId = 0, Col = -19, Row = 10, SpanCols = 9, SpanRows = 9, Width = 144, Height = 144, Opacity = 0.80 },
        new() { Id = "card-ramssd", Type = WidgetCardType.RamSsd, Enabled = true, PageId = 0, Col = -9, Row = 10, SpanCols = 9, SpanRows = 9, Width = 144, Height = 144, Opacity = 0.80 },
        // Row 20..28: Dual 9x9 (144x144 DIP) Month Calendar + FluidOrb companion card
        new() { Id = "card-calendar", Type = WidgetCardType.MonthCalendar, Enabled = true, PageId = 0, Col = -19, Row = 20, SpanCols = 9, SpanRows = 9, Width = 144, Height = 144, Opacity = 0.80 },
        new() { Id = "card-fluidorb", Type = WidgetCardType.FluidOrb, Enabled = true, PageId = 0, Col = -9, Row = 20, SpanCols = 9, SpanRows = 9, Width = 144, Height = 144, Opacity = 0.80 },
        // Row 30..38: Optional wide cards (disabled by default to keep clean 3-row right column, toggleable in Settings)
        new() { Id = "card-notes", Type = WidgetCardType.QuickNotes, Enabled = false, PageId = 0, Col = -19, Row = 30, SpanCols = 19, SpanRows = 9, Width = 304, Height = 144, Opacity = 0.80 },
        new() { Id = "card-album", Type = WidgetCardType.PhotoAlbum, Enabled = false, PageId = 0, Col = -19, Row = 30, SpanCols = 19, SpanRows = 9, Width = 304, Height = 144, Opacity = 0.80 },
        // Optional AI / Herdr & Coding Agent widgets (strictly disabled by default)
        new() { Id = "card-herdr-quota", Type = WidgetCardType.HerdrQuota, Enabled = false, PageId = 0, Col = -19, Row = 30, SpanCols = 19, SpanRows = 9, Width = 304, Height = 144, Opacity = 0.80 },
        new() { Id = "card-herdr-agents", Type = WidgetCardType.HerdrAgents, Enabled = false, PageId = 0, Col = -19, Row = 40, SpanCols = 19, SpanRows = 9, Width = 304, Height = 144, Opacity = 0.80 },
        new() { Id = "card-coding-tokens", Type = WidgetCardType.CodingTokens, Enabled = false, PageId = 0, Col = -39, Row = 30, SpanCols = 19, SpanRows = 9, Width = 304, Height = 144, Opacity = 0.80 },
        new() { Id = "card-native-ai-quota", Type = WidgetCardType.NativeAiQuota, Enabled = false, PageId = 0, Col = -39, Row = 40, SpanCols = 19, SpanRows = 9, Width = 304, Height = 144, Opacity = 0.80 },
        // Optional on-desktop Magic Widget creator card (strictly disabled by default)
        new() { Id = "card-magic-creator", Type = WidgetCardType.MagicCreator, Enabled = false, PageId = 0, Col = -39, Row = 20, SpanCols = 19, SpanRows = 9, Width = 304, Height = 144, Opacity = 0.80 }
    };

    public static List<PinnedAppItem> CreateDefaultV2PinnedApps()
    {
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var edgePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        var explorerPath = System.IO.Path.Combine(windir, "explorer.exe");
        var notepadPath = System.IO.Path.Combine(windir, "System32", "notepad.exe");
        var wtPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Microsoft\WindowsApps\wt.exe");

        return new List<PinnedAppItem>
        {
            new() { Id = "pin-win-settings", Name = "Windows 设置", ExecutablePath = "ms-settings:", Kind = PinnedItemKind.WindowsSettings },
            new() { Id = "pin-explorer", Name = "文件资源管理器", ExecutablePath = explorerPath, Kind = PinnedItemKind.App },
            new() { Id = "pin-edge", Name = "Microsoft Edge", ExecutablePath = edgePath, Kind = PinnedItemKind.App },
            new() { Id = "pin-terminal", Name = "终端", ExecutablePath = System.IO.File.Exists(wtPath) ? wtPath : System.IO.Path.Combine(windir, "System32", "cmd.exe"), Kind = PinnedItemKind.App },
            new() { Id = "pin-notepad", Name = "记事本", ExecutablePath = notepadPath, Kind = PinnedItemKind.App },
            new() { Id = "sys-pc", Name = "此电脑", ExecutablePath = "shell:MyComputerFolder", Kind = PinnedItemKind.ThisPC },
            new() { Id = "sys-trash", Name = "回收站", ExecutablePath = "shell:RecycleBinFolder", Kind = PinnedItemKind.RecycleBin }
        };
    }

    public static TaoViewConfig CreateDefault()
    {
        var zones = new List<DesktopZoneConfig>
        {
            new() { Id = "zone-apps", Title = "常用应用", DefaultCategory = DesktopItemCategory.App, X = 380, Y = 54, Width = 420, Height = 290, Opacity = 0.66 },
            new() { Id = "zone-docs", Title = "文档资料", DefaultCategory = DesktopItemCategory.Document, X = 824, Y = 54, Width = 380, Height = 290, Opacity = 0.66 },
            new() { Id = "zone-tools", Title = "文件夹与工具", DefaultCategory = DesktopItemCategory.Folder, X = 380, Y = 368, Width = 420, Height = 250, Opacity = 0.66 }
        };

        return new TaoViewConfig
        {
            SchemaVersion = 5,
            General = new GeneralSettings(),
            TopBar = new TopBarSettings(),
            Dock = new DockSettings { PinnedApps = CreateDefaultV2PinnedApps() },
            Widgets = new WidgetsSettings { Cards = CreateDefaultV2Cards() },
            DesktopZones = new DesktopZonesSettings { Zones = zones },
            Genie = new GenieSettings(),
            Wallpaper = new WallpaperSettings(),
            Hotkeys = new HotkeysSettings(),
            NotesSync = new QuickNotesSyncSettings(),
            MagicWidgets = new MagicWidgetsSettings(),
            LocalApi = new LocalApiSettings()
        };
    }
}
