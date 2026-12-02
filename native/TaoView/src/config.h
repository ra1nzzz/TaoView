#pragma once
#include <cstdint>

namespace tao {

struct AppConfig {
    int schemaVersion = 5;
    double microGridUnitDip = 16.0;

    // General
    bool autoStart = false;
    bool pauseOnFullscreen = true;
    bool hideNativeTaskbar = true;
    bool cleanRecycleBinOnDiskClean = false;
    bool autoCheckUpdates = true;
    double glassOpacity = 0.72;
    wchar_t fluidOrbPalette[32] = L"aurora";

    // TopBar
    bool topBarEnabled = true;
    wchar_t topBarBrandText[64] = L"TAOVIEW";
    int topBarHeight = 32;
    bool topBarReserveWorkArea = true;
    bool topBarShowActiveWindow = true;
    bool topBarShowClock = true;
    bool topBarClock24Hour = true;
    bool topBarClockShowSeconds = false;
    bool topBarShowStats = true;
    bool topBarShowNetwork = true;
    bool topBarShowBluetooth = true;
    bool topBarShowVolume = true;
    bool topBarShowIme = true;
    bool topBarShowQuickPanel = true;
    bool topBarShowNotifications = true;

    // Dock
    bool dockEnabled = true;
    bool dockAutoHide = false;
    bool dockEnableMagnification = true;
    float dockMagnificationScale = 1.25f;
    int dockIconSize = 48;
    int dockBottomMargin = 6;
    bool dockShowStartButton = true;
    bool dockShowTrayButton = true;
    bool dockShowRunningDot = true;
    bool dockShowSystemShortcuts = true;

    // Widgets & DesktopZones
    bool widgetsEnabled = true;
    bool widgetsLocked = false;
    wchar_t weatherCity[64] = L"auto";
    bool desktopZonesEnabled = true;
    bool desktopZonesLocked = false;
    int desktopZoneIconSize = 48;
    bool hideNativeDesktopIcons = false;

    // Wallpaper
    bool wallpaperEnabled = true;
    wchar_t wallpaperPreset[32] = L"orbit-wave"; // "orbit-wave" | "custom" | "solid"
    float wallpaperSpeed = 1.0f;
    float wallpaperBrightness = 1.0f;
    int wallpaperFpsLimit = 60;
    bool wallpaperCursorInteractive = false;
    wchar_t customImagePath[512] = L"";

    // Genie / LocalApi / SilentConsole
    bool genieEnabled = true;
    int genieMinimizeMs = 300;
    int genieRestoreMs = 300;
    bool localApiEnabled = false;
    int localApiPort = 29760;
    bool silentConsoleEnabled = true;

    // Legacy FluidOrb card coords (kept for v3 compatibility & v4->v5 migration tests)
    bool fluidOrbMovedByMigration = false;
    int fluidOrbCol = 10;
    int fluidOrbRow = 0;
    int fluidOrbSpanCols = 9;
    int fluidOrbSpanRows = 9;
};

void InitDefaultConfig(AppConfig* cfg) noexcept;
bool GetConfigDirectory(wchar_t* outDir, size_t cchDir) noexcept;
bool LoadOrMigrateConfig(AppConfig* outCfg, const wchar_t* overrideDir = nullptr) noexcept;
bool SaveConfig(const AppConfig& cfg, const wchar_t* overrideDir = nullptr) noexcept;

// Built-in desktop widget card toggles & layout helpers (synced 1:1 with v2.4.x config.json)
inline constexpr int kBuiltInCardCount = 11;
extern const char* const kBuiltInCardTypes[kBuiltInCardCount];
extern const wchar_t* const kBuiltInCardLabels[kBuiltInCardCount];
bool LoadCardEnabledStates(const wchar_t* overrideDir, bool outEnabled[kBuiltInCardCount]) noexcept;
bool SetBuiltInCardEnabledInConfig(const char* cardTypeName, bool enabled, const wchar_t* overrideDir = nullptr) noexcept;
bool ResetDesktopLayoutInConfig(const wchar_t* overrideDir = nullptr) noexcept;

// Migrates a legacy v4 (17.35 DIP grid) config buffer to v5 (16.0 DIP grid),
// creating `config.v2.bak.json` once before overwriting `config.json`, while preserving rich sections.
bool MigrateLegacyJsonInDir(const wchar_t* dirPath, AppConfig* outCfg, bool* outBackupCreated = nullptr) noexcept;

} // namespace tao
