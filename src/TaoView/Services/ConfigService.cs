using System.IO;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

public sealed class ConfigService : IConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    private readonly string _configPath;
    private readonly string _notesPath;

    public TaoViewConfig Current { get; private set; }
    public string DataDirectory { get; }
    public string BackupFilePath { get; }

    public event Action<TaoViewConfig>? ConfigChanged;

    public ConfigService()
    {
        // Support portable mode if a `portable.flag` file sits beside TaoView.exe; otherwise store in %LOCALAPPDATA%\TaoView.
        string baseDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(baseDir, "portable.flag")))
        {
            DataDirectory = Path.Combine(baseDir, "data");
        }
        else
        {
            DataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TaoView");
        }

        Directory.CreateDirectory(DataDirectory);
        _configPath = Path.Combine(DataDirectory, "config.json");
        BackupFilePath = Path.Combine(DataDirectory, "backup.json");
        _notesPath = Path.Combine(DataDirectory, "quick-notes.txt");

        Current = LoadOrCreate();
    }

    public void Update(Action<TaoViewConfig> mutate)
    {
        TaoViewConfig snapshot;
        lock (_lock)
        {
            mutate(Current);
            Normalize(Current);
            SaveInternal(Current);
            snapshot = Current;
        }
        ConfigChanged?.Invoke(snapshot);
    }

    public void ResetToDefaults()
    {
        TaoViewConfig fresh;
        lock (_lock)
        {
            Current = DefaultConfigFactory.CreateDefault();
            SaveInternal(Current);
            fresh = Current;
        }
        ConfigChanged?.Invoke(fresh);
    }

    public string LoadQuickNotes()
    {
        try
        {
            return File.Exists(_notesPath) ? File.ReadAllText(_notesPath) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public void SaveQuickNotes(string content)
    {
        try
        {
            var tmp = _notesPath + ".tmp";
            File.WriteAllText(tmp, content ?? string.Empty);
            File.Move(tmp, _notesPath, overwrite: true);
        }
        catch
        {
            // Ignore transient IO failures
        }
    }

    private TaoViewConfig LoadOrCreate()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var json = File.ReadAllText(_configPath);
                var loaded = JsonSerializer.Deserialize<TaoViewConfig>(json, JsonOptions);
                if (loaded is not null)
                {
                    bool migrated = false;
                    if (loaded.SchemaVersion < 2)
                    {
                        loaded.SchemaVersion = 2;
                        loaded.General ??= new GeneralSettings();
                        loaded.General.HideNativeTaskbar = true;
                        migrated = true;
                    }
                    if (loaded.SchemaVersion < 3)
                    {
                        loaded.SchemaVersion = 3;
                        loaded.General ??= new GeneralSettings();
                        loaded.General.AccentColor = "#3D7FFF";
                        loaded.General.GlassCornerRadius = 20;
                        loaded.General.GlassOpacity = 0.72;
                        loaded.General.FluidOrbPalette ??= "aurora";

                        loaded.Dock ??= new DockSettings();
                        loaded.Dock.ShowStartButton = true;
                        loaded.Dock.ShowTrayButton = true;
                        loaded.Dock.BottomMargin = 6;
                        loaded.Dock.PinnedApps ??= new List<PinnedAppItem>();
                        // Remove old duplicate TaoView gear from Dock & prepend native Windows Settings
                        loaded.Dock.PinnedApps.RemoveAll(p => p.Kind == PinnedItemKind.Settings);
                        if (!loaded.Dock.PinnedApps.Any(p => p.Kind == PinnedItemKind.WindowsSettings))
                        {
                            loaded.Dock.PinnedApps.Insert(0, new PinnedAppItem
                            {
                                Id = "pin-win-settings",
                                Name = "Windows 设置",
                                ExecutablePath = "ms-settings:",
                                Kind = PinnedItemKind.WindowsSettings
                            });
                        }

                        loaded.Widgets ??= new WidgetsSettings();
                        // Upgrade v1 legacy card types to 1:1 Magic 视界 v2 right-column cards
                        bool hasV2Cards = loaded.Widgets.Cards != null && loaded.Widgets.Cards.Any(c =>
                            c.Type is WidgetCardType.WeatherClock or WidgetCardType.CpuGpu or WidgetCardType.RamSsd or WidgetCardType.MonthCalendar or WidgetCardType.FluidOrb);
                        if (!hasV2Cards)
                        {
                            loaded.Widgets.Cards = DefaultConfigFactory.CreateDefaultV2Cards();
                        }

                        loaded.DesktopZones ??= new DesktopZonesSettings();
                        loaded.DesktopZones.OpenGridMode = true;
                        loaded.DesktopZones.HideNativeDesktopIcons = true;
                        loaded.DesktopZones.MicroGridUnitDip = 17.35;
                        loaded.DesktopZones.MaxFirstPageIcons = 35;

                        migrated = true;
                    }
                    if (loaded.SchemaVersion < 4)
                    {
                        loaded.SchemaVersion = 4;
                        loaded.MagicWidgets ??= new MagicWidgetsSettings();
                        migrated = true;
                    }
                    bool hadHotkeysSection = json.Contains("\"Hotkeys\"", StringComparison.OrdinalIgnoreCase);
                    bool hadNotesSyncSection = json.Contains("\"NotesSync\"", StringComparison.OrdinalIgnoreCase);
                    bool hadMagicSection = json.Contains("\"MagicWidgets\"", StringComparison.OrdinalIgnoreCase);
                    bool hadLocalApiSection = json.Contains("\"LocalApi\"", StringComparison.OrdinalIgnoreCase);
                    bool appended = Normalize(loaded);
                    if (migrated || appended || !hadHotkeysSection || !hadNotesSyncSection || !hadMagicSection || !hadLocalApiSection) SaveInternal(loaded);
                    return loaded;
                }
            }
        }
        catch
        {
            // Preserve corrupted config before resetting to defaults so user data is never silently lost
            try
            {
                if (File.Exists(_configPath))
                    File.Copy(_configPath, _configPath + ".corrupt.bak", overwrite: true);
            }
            catch { }
        }

        var defaults = DefaultConfigFactory.CreateDefault();
        defaults.SchemaVersion = 4;
        SaveInternal(defaults);
        return defaults;
    }

    private static bool Normalize(TaoViewConfig cfg)
    {
        bool appendedNewDefaults = false;
        cfg.General ??= new GeneralSettings();
        cfg.TopBar ??= new TopBarSettings();
        cfg.Dock ??= new DockSettings();
        cfg.Widgets ??= new WidgetsSettings();
        cfg.DesktopZones ??= new DesktopZonesSettings();
        cfg.Genie ??= new GenieSettings();
        cfg.Wallpaper ??= new WallpaperSettings();
        if (cfg.Hotkeys is null)
        {
            cfg.Hotkeys = new HotkeysSettings();
            appendedNewDefaults = true;
        }
        cfg.Hotkeys.DesktopPrevPage ??= string.Empty;
        cfg.Hotkeys.DesktopNextPage ??= string.Empty;
        cfg.Hotkeys.OpenSettings ??= string.Empty;
        cfg.Hotkeys.ToggleDesktopSearch ??= string.Empty;
        cfg.Hotkeys.ToggleNativeDesktopIcons ??= string.Empty;
        cfg.Hotkeys.OptimizeMemory ??= string.Empty;

        if (cfg.NotesSync is null)
        {
            cfg.NotesSync = new QuickNotesSyncSettings();
            appendedNewDefaults = true;
        }
        cfg.NotesSync.Repository ??= string.Empty;
        if (string.IsNullOrWhiteSpace(cfg.NotesSync.Branch))
            cfg.NotesSync.Branch = "main";
        if (string.IsNullOrWhiteSpace(cfg.NotesSync.FilePath))
            cfg.NotesSync.FilePath = "taoview-notes.json";
        cfg.NotesSync.EncryptedTokenBase64 ??= string.Empty;
        if (string.IsNullOrWhiteSpace(cfg.NotesSync.PreferredRoute))
            cfg.NotesSync.PreferredRoute = "auto";
        cfg.NotesSync.CustomProxyBaseUrl ??= string.Empty;
        cfg.NotesSync.LastSyncRoute ??= string.Empty;
        cfg.NotesSync.LastSyncMessage ??= string.Empty;

        if (cfg.MagicWidgets is null)
        {
            cfg.MagicWidgets = new MagicWidgetsSettings();
            appendedNewDefaults = true;
        }
        if (string.IsNullOrWhiteSpace(cfg.MagicWidgets.PreferredProvider))
            cfg.MagicWidgets.PreferredProvider = "auto";
        cfg.MagicWidgets.DisabledProviders ??= new List<string>();

        if (cfg.LocalApi is null)
        {
            cfg.LocalApi = new LocalApiSettings();
            appendedNewDefaults = true;
        }
        if (cfg.LocalApi.Port < 1024 || cfg.LocalApi.Port > 65535)
            cfg.LocalApi.Port = 29760;

        if (string.IsNullOrWhiteSpace(cfg.TopBar.BrandText))
            cfg.TopBar.BrandText = "TAOVIEW";

        if (string.IsNullOrWhiteSpace(cfg.General.AccentColor))
            cfg.General.AccentColor = "#3D7FFF";

        if (string.IsNullOrWhiteSpace(cfg.General.FluidOrbPalette))
            cfg.General.FluidOrbPalette = "aurora";

        cfg.TopBar.Height = Math.Clamp(cfg.TopBar.Height, 26, 48);
        cfg.Dock.IconSize = Math.Clamp(cfg.Dock.IconSize, 32, 72);
        cfg.Dock.MagnificationScale = Math.Clamp(cfg.Dock.MagnificationScale, 1.0, 1.8);
        cfg.Genie.MinimizeDurationMs = Math.Clamp(cfg.Genie.MinimizeDurationMs, 150, 900);
        cfg.Genie.RestoreDurationMs = Math.Clamp(cfg.Genie.RestoreDurationMs, 150, 900);
        cfg.Genie.MeshColumns = Math.Clamp(cfg.Genie.MeshColumns, 8, 32);
        cfg.Genie.MeshRows = Math.Clamp(cfg.Genie.MeshRows, 10, 40);

        if (cfg.DesktopZones.MicroGridUnitDip < 10 || cfg.DesktopZones.MicroGridUnitDip > 32)
            cfg.DesktopZones.MicroGridUnitDip = 17.35;
        cfg.DesktopZones.MaxFirstPageIcons = Math.Clamp(cfg.DesktopZones.MaxFirstPageIcons, 10, 80);

        cfg.Dock.PinnedApps?.RemoveAll(p => p is null);
        if (cfg.Dock.PinnedApps is null || cfg.Dock.PinnedApps.Count == 0)
            cfg.Dock.PinnedApps = DefaultConfigFactory.CreateDefaultV2PinnedApps();

        cfg.Widgets.Cards?.RemoveAll(c => c is null);
        if (cfg.Widgets.Cards is null || cfg.Widgets.Cards.Count == 0)
        {
            cfg.Widgets.Cards = DefaultConfigFactory.CreateDefaultV2Cards();
        }
        else
        {
            // Copy-on-write snapshot so background threads iterating Current.Widgets.Cards never race with mutations
            var cardsCopy = new List<DesktopCardConfig>(cfg.Widgets.Cards);
            // Ensure opt-in AI/Herdr & MagicCreator widgets exist in config (strictly disabled by default) without disturbing existing layout
            foreach (var defCard in DefaultConfigFactory.CreateDefaultV2Cards())
            {
                if (defCard.Type is WidgetCardType.HerdrQuota or WidgetCardType.HerdrAgents or WidgetCardType.CodingTokens or WidgetCardType.MagicCreator)
                {
                    if (!cardsCopy.Any(c => c.Type == defCard.Type))
                    {
                        cardsCopy.Add(defCard);
                        appendedNewDefaults = true;
                    }
                }
            }
            cfg.Widgets.Cards = cardsCopy;
        }

        cfg.DesktopZones.Zones?.RemoveAll(z => z is null);
        if (cfg.DesktopZones.Zones is null || cfg.DesktopZones.Zones.Count == 0)
            cfg.DesktopZones.Zones = DefaultConfigFactory.CreateDefault().DesktopZones.Zones;

        cfg.DesktopZones.ItemZoneAssignments ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.DesktopZones.IconGridPositions ??= new Dictionary<string, DesktopIconGridPosition>(StringComparer.OrdinalIgnoreCase);
        cfg.DesktopZones.FileCards ??= new List<DesktopFileCardConfig>();
        cfg.DesktopZones.FileCards.RemoveAll(f => f is null);
        cfg.DesktopZones.OverflowStoredPaths ??= new List<string>();
        cfg.DesktopZones.OverflowStoredPaths.RemoveAll(string.IsNullOrWhiteSpace);
        if (string.IsNullOrWhiteSpace(cfg.DesktopZones.OverflowCardTitle))
            cfg.DesktopZones.OverflowCardTitle = "桌面收纳";

        return appendedNewDefaults;
    }

    private void SaveInternal(TaoViewConfig cfg)
    {
        var tmp = _configPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOptions));
        File.Move(tmp, _configPath, overwrite: true);
    }
}
