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

    // Dock
    bool dockEnabled = true;
    bool dockAutoHide = false;
    bool dockEnableMagnification = true;
    float dockMagnificationScale = 1.25f;
    int dockIconSize = 48;
    int dockBottomMargin = 6;
    bool dockShowStartButton = true;
    bool dockShowTrayButton = true;

    // Widgets & DesktopZones
    bool widgetsEnabled = true;
    bool widgetsLocked = false;
    wchar_t weatherCity[64] = L"auto";
    bool desktopZonesEnabled = true;
    bool hideNativeDesktopIcons = false; // stays false until M4 open micro-grid canvas parity ships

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

// Migrates a legacy v4 (17.35 DIP grid) config buffer to v5 (16.0 DIP grid),
// creating `config.v2.bak.json` once before overwriting `config.json`, while preserving rich sections.
bool MigrateLegacyJsonInDir(const wchar_t* dirPath, AppConfig* outCfg, bool* outBackupCreated = nullptr) noexcept;

} // namespace tao
