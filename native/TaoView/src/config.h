#pragma once
#include <cstdint>

namespace tao {

struct AppConfig {
    int schemaVersion = 5;
    double microGridUnitDip = 16.0;

    bool dockEnabled = true;
    bool dockAutoHide = false;
    bool hideNativeTaskbar = true;
    bool dockEnableMagnification = true;
    float dockMagnificationScale = 1.25f;

    bool topBarEnabled = true;
    bool widgetsEnabled = true;

    bool wallpaperEnabled = true;
    wchar_t wallpaperPreset[32] = L"orbit-wave"; // "orbit-wave" | "custom" | "solid"
    float wallpaperSpeed = 1.0f;
    float wallpaperBrightness = 1.0f;
    int wallpaperFpsLimit = 60;
    bool wallpaperCursorInteractive = false;
    wchar_t customImagePath[512] = L"";

    bool fluidOrbMovedByMigration = false;
    int fluidOrbCol = 10;
    int fluidOrbRow = 0;
    int fluidOrbSpanCols = 9;
    int fluidOrbSpanRows = 9;
};

void InitDefaultConfig(AppConfig* cfg) noexcept;
void SetConfigDirectoryOverride(const wchar_t* dirPath) noexcept;
bool GetConfigDirectory(wchar_t* outDir, size_t cchDir) noexcept;
bool LoadOrMigrateConfig(AppConfig* outCfg, const wchar_t* overrideDir = nullptr) noexcept;
bool SaveConfig(const AppConfig& cfg, const wchar_t* overrideDir = nullptr) noexcept;

// Migrates a legacy v4 (17.35 DIP grid) config buffer to v5 (16.0 DIP grid),
// creating `config.v2.bak.json` once before overwriting `config.json`.
bool MigrateLegacyJsonInDir(const wchar_t* dirPath, AppConfig* outCfg, bool* outBackupCreated = nullptr) noexcept;

} // namespace tao
