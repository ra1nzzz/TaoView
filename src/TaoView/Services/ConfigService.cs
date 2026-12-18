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
    private readonly object _notifyGate = new();
    private readonly Queue<TaoViewConfig> _pendingNotifications = new(4);
    private readonly string _configPath;
    private readonly string _notesPath;
    private bool _drainingNotifications;

    public TaoViewConfig Current { get; private set; }
    public string DataDirectory { get; }
    public string BackupFilePath { get; }

    public event Action<TaoViewConfig>? ConfigChanged;

    public ConfigService() : this(ResolveDefaultDataDirectory()) { }

    internal ConfigService(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        Directory.CreateDirectory(DataDirectory);
        _configPath = Path.Combine(DataDirectory, "config.json");
        BackupFilePath = Path.Combine(DataDirectory, "backup.json");
        _notesPath = Path.Combine(DataDirectory, "quick-notes.txt");

        Current = LoadOrCreate();
    }

    internal static string ResolveDefaultDataDirectory()
    {
        // Support portable mode if a `portable.flag` file sits beside TaoView.exe; otherwise store in %LOCALAPPDATA%\TaoView.
        string baseDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(baseDir, "portable.flag")))
            return Path.Combine(baseDir, "data");

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TaoView");
    }

    public void Update(Action<TaoViewConfig> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        bool shouldDrain = false;
        lock (_lock)
        {
            // Mutate a typed deep clone and persist atomically BEFORE committing Current or firing ConfigChanged.
            // Genuine no-op updates skip serialization and disk writes completely.
            // If disk write fails, Current remains untouched so retries never falsely think state is already saved.
            var current = Current;
            var candidate = ConfigSnapshot.Clone(current);
            mutate(candidate);
            Normalize(candidate);
            TaoViewConfig snapshot;
            if (ConfigStructuralComparer.EqualsConfig(current, candidate))
            {
                snapshot = current;
            }
            else
            {
                SaveInternal(candidate);
                Current = candidate;
                snapshot = candidate;
            }
            if (ConfigChanged is not null)
            {
                _pendingNotifications.Enqueue(snapshot);
                shouldDrain = true;
            }
        }
        if (shouldDrain) DrainNotifications();
    }

    public void ResetToDefaults()
    {
        bool shouldDrain = false;
        lock (_lock)
        {
            var candidate = DefaultConfigFactory.CreateDefault();
            SaveInternal(candidate);
            Current = candidate;
            if (ConfigChanged is not null)
            {
                _pendingNotifications.Enqueue(candidate);
                shouldDrain = true;
            }
        }
        if (shouldDrain) DrainNotifications();
    }

    private void DrainNotifications()
    {
        lock (_notifyGate)
        {
            if (_drainingNotifications) return;
            _drainingNotifications = true;
            try
            {
                while (true)
                {
                    TaoViewConfig next;
                    lock (_lock)
                    {
                        if (_pendingNotifications.Count == 0)
                            return;
                        next = _pendingNotifications.Dequeue();
                    }
                    ConfigChanged?.Invoke(next);
                }
            }
            finally
            {
                _drainingNotifications = false;
            }
        }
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
                    if (loaded.SchemaVersion < 5)
                    {
                        migrated |= MigrateGrid1735To16(loaded, _configPath);
                    }
                    bool hadHotkeysSection = json.Contains("\"Hotkeys\"", StringComparison.OrdinalIgnoreCase);
                    bool hadNotesSyncSection = json.Contains("\"NotesSync\"", StringComparison.OrdinalIgnoreCase);
                    bool hadMagicSection = json.Contains("\"MagicWidgets\"", StringComparison.OrdinalIgnoreCase);
                    bool hadLocalApiSection = json.Contains("\"LocalApi\"", StringComparison.OrdinalIgnoreCase);
                    bool hadExtensionsSection = json.Contains("\"Extensions\"", StringComparison.OrdinalIgnoreCase);
                    bool appended = Normalize(loaded);
                    if (migrated || appended || !hadHotkeysSection || !hadNotesSyncSection || !hadMagicSection || !hadLocalApiSection || !hadExtensionsSection) SaveInternal(loaded);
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

        if (cfg.Extensions is null)
        {
            cfg.Extensions = new ExtensionsSettings();
            appendedNewDefaults = true;
        }
        cfg.Extensions.ActiveIconPackId ??= string.Empty;
        cfg.Extensions.EnabledExtensionIds ??= new List<string>();

        if (string.IsNullOrWhiteSpace(cfg.TopBar.BrandText))
            cfg.TopBar.BrandText = "TAOVIEW";

        string normalizedTheme = ThemeManager.NormalizeThemeKey(cfg.General.Theme);
        if (!string.Equals(cfg.General.Theme, normalizedTheme, StringComparison.Ordinal))
        {
            cfg.General.Theme = normalizedTheme;
            appendedNewDefaults = true;
        }

        string normalizedIconStyle = IconRenderStyles.Normalize(cfg.General.IconStyle);
        if (!string.Equals(cfg.General.IconStyle, normalizedIconStyle, StringComparison.Ordinal))
        {
            cfg.General.IconStyle = normalizedIconStyle;
            appendedNewDefaults = true;
        }

        if (string.IsNullOrWhiteSpace(cfg.General.AccentColor))
            cfg.General.AccentColor = "#3D7FFF";

        cfg.General.FluidOrbPalette = TaoThemeTokens.NormalizePaletteKey(cfg.General.FluidOrbPalette);
        if (cfg.General.FluidOrbPalette == "random" &&
            !TaoThemeTokens.TryParseCustomPaletteSpec(cfg.General.CustomPaletteSpec, out _, out _, out _, out _, out _))
        {
            cfg.General.FluidOrbPalette = "aurora";
        }

        cfg.Wallpaper.PresetId = WallpaperPresets.Normalize(cfg.Wallpaper.PresetId);
        cfg.Wallpaper.Palette = string.IsNullOrWhiteSpace(cfg.Wallpaper.Palette)
            ? cfg.General.FluidOrbPalette
            : TaoThemeTokens.NormalizePaletteKey(cfg.Wallpaper.Palette);
        cfg.Wallpaper.Speed = double.IsFinite(cfg.Wallpaper.Speed) ? Math.Clamp(cfg.Wallpaper.Speed, 0.1, 2.5) : 1.0;
        cfg.Wallpaper.Brightness = double.IsFinite(cfg.Wallpaper.Brightness) ? Math.Clamp(cfg.Wallpaper.Brightness, 0.2, 1.5) : 1.0;
        cfg.Wallpaper.RenderScale = (double.IsFinite(cfg.Wallpaper.RenderScale) && cfg.Wallpaper.RenderScale > 0)
            ? Math.Clamp(cfg.Wallpaper.RenderScale, 0.5, 1.0)
            : 1.0;
        cfg.Wallpaper.FpsLimit = Math.Clamp(cfg.Wallpaper.FpsLimit, 15, 120);

        cfg.TopBar.Height = Math.Clamp(cfg.TopBar.Height, 26, 48);
        cfg.Dock.IconSize = Math.Clamp(cfg.Dock.IconSize, 32, 72);
        cfg.Dock.MagnificationScale = Math.Clamp(cfg.Dock.MagnificationScale, 1.0, 1.8);
        cfg.Genie.MinimizeDurationMs = Math.Clamp(cfg.Genie.MinimizeDurationMs, 150, 900);
        cfg.Genie.RestoreDurationMs = Math.Clamp(cfg.Genie.RestoreDurationMs, 150, 900);
        cfg.Genie.MeshColumns = Math.Clamp(cfg.Genie.MeshColumns, 8, 32);
        cfg.Genie.MeshRows = Math.Clamp(cfg.Genie.MeshRows, 10, 40);

        if (cfg.DesktopZones.MicroGridUnitDip < 10 || cfg.DesktopZones.MicroGridUnitDip > 32)
            cfg.DesktopZones.MicroGridUnitDip = 16.0;
        cfg.DesktopZones.MaxFirstPageIcons = Math.Clamp(cfg.DesktopZones.MaxFirstPageIcons, 10, 80);

        if (cfg.Dock.PinnedApps is not null) RemoveNulls(cfg.Dock.PinnedApps);
        if (cfg.Dock.PinnedApps is null || cfg.Dock.PinnedApps.Count == 0)
            cfg.Dock.PinnedApps = DefaultConfigFactory.CreateDefaultV2PinnedApps();

        if (cfg.Widgets.Cards is not null) RemoveNulls(cfg.Widgets.Cards);
        if (cfg.Widgets.Cards is null || cfg.Widgets.Cards.Count == 0)
        {
            cfg.Widgets.Cards = DefaultConfigFactory.CreateDefaultV2Cards();
        }
        else
        {
            // Fast single-pass bitmask check so already-normalized updates allocate zero default cards.
            int presentMask = 0;
            var cards = cfg.Widgets.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                presentMask |= cards[i].Type switch
                {
                    WidgetCardType.HerdrQuota => 1 << 0,
                    WidgetCardType.HerdrAgents => 1 << 1,
                    WidgetCardType.CodingTokens => 1 << 2,
                    WidgetCardType.NativeAiQuota => 1 << 3,
                    WidgetCardType.MagicCreator => 1 << 4,
                    _ => 0
                };
            }

            if (presentMask != 0b11111)
            {
                foreach (var defCard in DefaultConfigFactory.CreateDefaultV2Cards())
                {
                    int bit = defCard.Type switch
                    {
                        WidgetCardType.HerdrQuota => 1 << 0,
                        WidgetCardType.HerdrAgents => 1 << 1,
                        WidgetCardType.CodingTokens => 1 << 2,
                        WidgetCardType.NativeAiQuota => 1 << 3,
                        WidgetCardType.MagicCreator => 1 << 4,
                        _ => 0
                    };
                    if (bit != 0 && (presentMask & bit) == 0)
                    {
                        cards.Add(defCard);
                        presentMask |= bit;
                        appendedNewDefaults = true;
                    }
                }
            }
        }

        if (cfg.DesktopZones.Zones is not null) RemoveNulls(cfg.DesktopZones.Zones);
        if (cfg.DesktopZones.Zones is null || cfg.DesktopZones.Zones.Count == 0)
            cfg.DesktopZones.Zones = DefaultConfigFactory.CreateDefault().DesktopZones.Zones;

        // Always restore OrdinalIgnoreCase so Windows file-path keys never split across case variants.
        cfg.DesktopZones.ItemZoneAssignments = EnsureIgnoreCaseDictionary(cfg.DesktopZones.ItemZoneAssignments);

        cfg.AiQuota ??= new AiQuotaSettings();
        cfg.AiQuota.EnabledProviders ??= new List<string> { "claude", "codex", "copilot" };
        cfg.AiQuota.DisplayMode = string.Equals(cfg.AiQuota.DisplayMode, "Used", StringComparison.OrdinalIgnoreCase) ? "Used" : "Remaining";
        cfg.AiQuota.PollIntervalSeconds = Math.Clamp(cfg.AiQuota.PollIntervalSeconds <= 0 ? 300 : cfg.AiQuota.PollIntervalSeconds, 60, 1800);
        cfg.AiQuota.EncryptedApiKeysBase64 = EnsureIgnoreCaseDictionary(cfg.AiQuota.EncryptedApiKeysBase64);
        cfg.DesktopZones.IconGridPositions = EnsureIgnoreCaseDictionary(cfg.DesktopZones.IconGridPositions);
        cfg.DesktopZones.FileCards ??= new List<DesktopFileCardConfig>();
        RemoveNulls(cfg.DesktopZones.FileCards);
        cfg.DesktopZones.OverflowStoredPaths ??= new List<string>();
        RemoveNullOrWhiteSpace(cfg.DesktopZones.OverflowStoredPaths);
        if (string.IsNullOrWhiteSpace(cfg.DesktopZones.OverflowCardTitle))
            cfg.DesktopZones.OverflowCardTitle = "桌面收纳";

        cfg.SilentConsole ??= new SilentConsoleSettings();
        cfg.SilentConsole.Whitelist ??= new List<string>();

        return appendedNewDefaults;
    }

    internal static bool MigrateGrid1735To16(TaoViewConfig cfg, string? configFilePath = null)
    {
        if (cfg.SchemaVersion >= 5) return false;

        if (!string.IsNullOrWhiteSpace(configFilePath) && File.Exists(configFilePath))
        {
            try
            {
                string dir = Path.GetDirectoryName(configFilePath)!;
                string backupPath = Path.Combine(dir, "config.v2.bak.json");
                if (!File.Exists(backupPath))
                {
                    File.Copy(configFilePath, backupPath, overwrite: false);
                }
            }
            catch { }
        }

        cfg.DesktopZones ??= new DesktopZonesSettings();
        double oldU = cfg.DesktopZones.MicroGridUnitDip is >= 10.0 and <= 32.0 ? cfg.DesktopZones.MicroGridUnitDip : 17.35;
        double ratio = oldU / TaoTokens.MicroGridUnitDip;

        static int MapSpan(int oldSpan, double r) => oldSpan switch
        {
            8 => TaoTokens.CardSmallCols,
            17 => TaoTokens.CardMediumCols,
            _ => Math.Max(4, (int)Math.Round(oldSpan * r))
        };

        static int MapCol(int oldCol, double r)
        {
            if (oldCol < 0)
            {
                return oldCol switch
                {
                    -8 => -9,
                    -17 => -19,
                    -35 => -39,
                    _ => (int)Math.Round(oldCol * r)
                };
            }
            return (int)Math.Round(oldCol * r);
        }

        static int MapRow(int oldRow, double r)
        {
            if (oldRow < 0) return oldRow;
            return oldRow switch
            {
                0 => 0,
                9 => 10,
                18 => 20,
                27 => 30,
                36 => 40,
                _ => (int)Math.Round(oldRow * r)
            };
        }

        if (cfg.Widgets?.Cards != null)
        {
            foreach (var c in cfg.Widgets.Cards)
            {
                c.Col = MapCol(c.Col, ratio);
                c.Row = MapRow(c.Row, ratio);
                c.SpanCols = MapSpan(c.SpanCols, ratio);
                c.SpanRows = MapSpan(c.SpanRows, ratio);
                c.Width = Math.Round(c.SpanCols * TaoTokens.MicroGridUnitDip);
                c.Height = Math.Round(c.SpanRows * TaoTokens.MicroGridUnitDip);
            }
        }

        foreach (var fc in cfg.DesktopZones.FileCards)
        {
            fc.Col = MapCol(fc.Col, ratio);
            fc.Row = MapRow(fc.Row, ratio);
            fc.SpanCols = MapSpan(fc.SpanCols, ratio);
            fc.SpanRows = MapSpan(fc.SpanRows, ratio);
        }

        if (cfg.DesktopZones.IconGridPositions != null)
        {
            foreach (var pos in cfg.DesktopZones.IconGridPositions.Values)
            {
                pos.Col = (int)Math.Round(pos.Col * ratio);
                pos.Row = (int)Math.Round(pos.Row * ratio);
            }
        }

        cfg.DesktopZones.MicroGridUnitDip = TaoTokens.MicroGridUnitDip;
        cfg.SchemaVersion = 5;
        return true;
    }

    private static Dictionary<string, TValue> EnsureIgnoreCaseDictionary<TValue>(Dictionary<string, TValue>? source)
    {
        if (source is null)
            return new Dictionary<string, TValue>(StringComparer.OrdinalIgnoreCase);
        if (ReferenceEquals(source.Comparer, StringComparer.OrdinalIgnoreCase))
            return source;

        var normalized = new Dictionary<string, TValue>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in source)
            normalized[kv.Key] = kv.Value;
        return normalized;
    }

    private static void RemoveNulls<T>(List<T> list) where T : class
    {
        int write = 0;
        int count = list.Count;
        for (int read = 0; read < count; read++)
        {
            var item = list[read];
            if (item is not null)
            {
                if (write != read) list[write] = item;
                write++;
            }
        }
        if (write < count)
            list.RemoveRange(write, count - write);
    }

    private static void RemoveNullOrWhiteSpace(List<string> list)
    {
        int write = 0;
        int count = list.Count;
        for (int read = 0; read < count; read++)
        {
            var item = list[read];
            if (!string.IsNullOrWhiteSpace(item))
            {
                if (write != read) list[write] = item;
                write++;
            }
        }
        if (write < count)
            list.RemoveRange(write, count - write);
    }

    private void SaveInternal(TaoViewConfig cfg)
    {
        var tmp = _configPath + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384))
            {
                JsonSerializer.Serialize(fs, cfg, JsonOptions);
            }
            File.Move(tmp, _configPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
