#include "config.h"
#include "json_value.h"
#include "tokens.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>
#include <cmath>
#include <cstdio>
#include <cstring>

namespace tao {

namespace {

using json::JsonValue;

int ScaleCoord(int val, double ratio) noexcept {
    return static_cast<int>(std::llround(val * ratio));
}

int ClampInt(int v, int lo, int hi) noexcept {
    if (v < lo) return lo;
    if (v > hi) return hi;
    return v;
}

double ClampDouble(double v, double lo, double hi) noexcept {
    if (!std::isfinite(v)) return lo;
    if (v < lo) return lo;
    if (v > hi) return hi;
    return v;
}

void ReadBoolKey(const JsonValue& obj, const char* key, bool* dst) noexcept {
    if (!dst) return;
    const JsonValue* v = obj.Find(key);
    if (v) v->TryGetBool(dst);
}

void ReadIntKey(const JsonValue& obj, const char* key, int* dst) noexcept {
    if (!dst) return;
    const JsonValue* v = obj.Find(key);
    if (v) v->TryGetInt(dst);
}

void ReadDoubleKey(const JsonValue& obj, const char* key, double* dst) noexcept {
    if (!dst) return;
    const JsonValue* v = obj.Find(key);
    if (v) v->TryGetDouble(dst);
}

void ReadFloatKey(const JsonValue& obj, const char* key, float* dst) noexcept {
    if (!dst) return;
    double d = 0.0;
    const JsonValue* v = obj.Find(key);
    if (v && v->TryGetDouble(&d)) *dst = static_cast<float>(d);
}

template <size_t N>
void ReadWideKey(const JsonValue& obj, const char* key, wchar_t (&dst)[N]) noexcept {
    const JsonValue* v = obj.Find(key);
    if (v) v->TryGetWide(dst, N);
}

int MapScaledCol(int oldCol, double ratio) noexcept {
    if (oldCol < 0) {
        if (oldCol == -8) return -9;
        if (oldCol == -17) return -19;
        if (oldCol == -35) return -39;
        return ScaleCoord(oldCol, ratio);
    }
    return ScaleCoord(oldCol, ratio);
}

int MapScaledRow(int oldRow, double ratio) noexcept {
    if (oldRow < 0) return oldRow;
    switch (oldRow) {
    case 0: return 0;
    case 9: return 10;
    case 18: return 20;
    case 27: return 30;
    case 36: return 40;
    default: return ScaleCoord(oldRow, ratio);
    }
}

int MapScaledSpan(int oldSpan, double ratio) noexcept {
    if (oldSpan == 8) return tokens::kCardSmallCols;
    if (oldSpan == 17) return tokens::kCardMediumCols;
    int scaled = ScaleCoord(oldSpan, ratio);
    return scaled > 4 ? scaled : 4;
}

void PatchJsonWithConfig(JsonValue& doc, const AppConfig& cfg) {
    if (!doc.IsObject()) doc = JsonValue::MakeObject();
    doc.Set("SchemaVersion", JsonValue::MakeInt(cfg.schemaVersion));

    JsonValue& gen = doc.EnsureObject("General");
    gen.Set("AutoStart", JsonValue::MakeBool(cfg.autoStart));
    gen.Set("PauseOnFullscreen", JsonValue::MakeBool(cfg.pauseOnFullscreen));
    gen.Set("HideNativeTaskbar", JsonValue::MakeBool(cfg.hideNativeTaskbar));
    gen.Set("CleanRecycleBinOnDiskClean", JsonValue::MakeBool(cfg.cleanRecycleBinOnDiskClean));
    gen.Set("AutoCheckUpdates", JsonValue::MakeBool(cfg.autoCheckUpdates));
    gen.Set("GlassOpacity", JsonValue::MakeNumber(cfg.glassOpacity));
    gen.Set("FluidOrbPalette", JsonValue::FromWide(cfg.fluidOrbPalette));

    JsonValue& tb = doc.EnsureObject("TopBar");
    tb.Set("Enabled", JsonValue::MakeBool(cfg.topBarEnabled));
    tb.Set("BrandText", JsonValue::FromWide(cfg.topBarBrandText));
    tb.Set("Height", JsonValue::MakeInt(cfg.topBarHeight));
    tb.Set("ReserveWorkArea", JsonValue::MakeBool(cfg.topBarReserveWorkArea));

    JsonValue& dk = doc.EnsureObject("Dock");
    dk.Set("Enabled", JsonValue::MakeBool(cfg.dockEnabled));
    dk.Set("AutoHide", JsonValue::MakeBool(cfg.dockAutoHide));
    dk.Set("HideNativeTaskbar", JsonValue::MakeBool(cfg.hideNativeTaskbar));
    dk.Set("IconSize", JsonValue::MakeInt(cfg.dockIconSize));
    dk.Set("EnableMagnification", JsonValue::MakeBool(cfg.dockEnableMagnification));
    dk.Set("MagnificationScale", JsonValue::MakeNumber(cfg.dockMagnificationScale));
    dk.Set("BottomMargin", JsonValue::MakeInt(cfg.dockBottomMargin));
    dk.Set("ShowStartButton", JsonValue::MakeBool(cfg.dockShowStartButton));
    dk.Set("ShowTrayButton", JsonValue::MakeBool(cfg.dockShowTrayButton));

    JsonValue& wg = doc.EnsureObject("Widgets");
    wg.Set("Enabled", JsonValue::MakeBool(cfg.widgetsEnabled));
    wg.Set("Locked", JsonValue::MakeBool(cfg.widgetsLocked));
    wg.Set("WeatherCity", JsonValue::FromWide(cfg.weatherCity));

    JsonValue& wp = doc.EnsureObject("Wallpaper");
    wp.Set("Enabled", JsonValue::MakeBool(cfg.wallpaperEnabled));
    wp.Set("Preset", JsonValue::FromWide(cfg.wallpaperPreset));
    wp.Set("PresetId", JsonValue::FromWide(cfg.wallpaperPreset));
    wp.Set("Speed", JsonValue::MakeNumber(cfg.wallpaperSpeed));
    wp.Set("Brightness", JsonValue::MakeNumber(cfg.wallpaperBrightness));
    wp.Set("FpsLimit", JsonValue::MakeInt(cfg.wallpaperFpsLimit));
    wp.Set("CursorInteractive", JsonValue::MakeBool(cfg.wallpaperCursorInteractive));
    wp.Set("InteractiveMouse", JsonValue::MakeBool(cfg.wallpaperCursorInteractive));
    wp.Set("ImagePath", JsonValue::FromWide(cfg.customImagePath));
    wp.Set("CustomMediaPath", JsonValue::FromWide(cfg.customImagePath));

    JsonValue& dz = doc.EnsureObject("DesktopZones");
    dz.Set("EnableDesktopZones", JsonValue::MakeBool(cfg.desktopZonesEnabled));
    dz.Set("HideNativeDesktopIcons", JsonValue::MakeBool(cfg.hideNativeDesktopIcons));
    dz.Set("MicroGridUnitDip", JsonValue::MakeNumber(cfg.microGridUnitDip));
    dz.Set("FluidOrbCol", JsonValue::MakeInt(cfg.fluidOrbCol));
    dz.Set("FluidOrbRow", JsonValue::MakeInt(cfg.fluidOrbRow));
    dz.Set("FluidOrbSpanCols", JsonValue::MakeInt(cfg.fluidOrbSpanCols));
    dz.Set("FluidOrbSpanRows", JsonValue::MakeInt(cfg.fluidOrbSpanRows));

    JsonValue& gn = doc.EnsureObject("Genie");
    gn.Set("EnableGenieAnimation", JsonValue::MakeBool(cfg.genieEnabled));

    JsonValue& api = doc.EnsureObject("LocalApi");
    api.Set("Enabled", JsonValue::MakeBool(cfg.localApiEnabled));
    api.Set("Port", JsonValue::MakeInt(cfg.localApiPort));

    JsonValue& sc = doc.EnsureObject("SilentConsole");
    sc.Set("Enabled", JsonValue::MakeBool(cfg.silentConsoleEnabled));
}

bool ScaleV4RichSectionsInDom(JsonValue& doc, double ratio) noexcept {
    bool touched = false;
    if (JsonValue* wg = doc.Find("Widgets")) {
        if (JsonValue* cards = wg->Find("Cards")) {
            if (cards->IsArray()) {
                for (auto& c : cards->arrVal) {
                    if (!c.IsObject()) continue;
                    int col = 0, row = 0, sc = 9, sr = 9;
                    if (c.Find("Col") && c.Find("Col")->TryGetInt(&col)) {
                        c.Set("Col", JsonValue::MakeInt(MapScaledCol(col, ratio)));
                    }
                    if (c.Find("Row") && c.Find("Row")->TryGetInt(&row)) {
                        c.Set("Row", JsonValue::MakeInt(MapScaledRow(row, ratio)));
                    }
                    if (c.Find("SpanCols") && c.Find("SpanCols")->TryGetInt(&sc)) {
                        sc = MapScaledSpan(sc, ratio);
                        c.Set("SpanCols", JsonValue::MakeInt(sc));
                        c.Set("Width", JsonValue::MakeNumber(std::round(sc * tokens::kGridU)));
                    }
                    if (c.Find("SpanRows") && c.Find("SpanRows")->TryGetInt(&sr)) {
                        sr = MapScaledSpan(sr, ratio);
                        c.Set("SpanRows", JsonValue::MakeInt(sr));
                        c.Set("Height", JsonValue::MakeNumber(std::round(sr * tokens::kGridU)));
                    }
                    touched = true;
                }
            }
        }
    }

    if (JsonValue* dz = doc.Find("DesktopZones")) {
        if (JsonValue* fcs = dz->Find("FileCards")) {
            if (fcs->IsArray()) {
                for (auto& fc : fcs->arrVal) {
                    if (!fc.IsObject()) continue;
                    int col = 0, row = 0, sc = 9, sr = 9;
                    if (fc.Find("Col") && fc.Find("Col")->TryGetInt(&col))
                        fc.Set("Col", JsonValue::MakeInt(MapScaledCol(col, ratio)));
                    if (fc.Find("Row") && fc.Find("Row")->TryGetInt(&row))
                        fc.Set("Row", JsonValue::MakeInt(MapScaledRow(row, ratio)));
                    if (fc.Find("SpanCols") && fc.Find("SpanCols")->TryGetInt(&sc))
                        fc.Set("SpanCols", JsonValue::MakeInt(MapScaledSpan(sc, ratio)));
                    if (fc.Find("SpanRows") && fc.Find("SpanRows")->TryGetInt(&sr))
                        fc.Set("SpanRows", JsonValue::MakeInt(MapScaledSpan(sr, ratio)));
                    touched = true;
                }
            }
        }
        if (JsonValue* posMap = dz->Find("IconGridPositions")) {
            if (posMap->IsObject()) {
                for (auto& kv : posMap->objVal) {
                    if (!kv.second.IsObject()) continue;
                    int col = 0, row = 0;
                    if (kv.second.Find("Col") && kv.second.Find("Col")->TryGetInt(&col))
                        kv.second.Set("Col", JsonValue::MakeInt(ScaleCoord(col, ratio)));
                    if (kv.second.Find("Row") && kv.second.Find("Row")->TryGetInt(&row))
                        kv.second.Set("Row", JsonValue::MakeInt(ScaleCoord(row, ratio)));
                    touched = true;
                }
            }
        }
    }
    return touched;
}

} // namespace

void InitDefaultConfig(AppConfig* cfg) noexcept {
    if (!cfg) return;
    *cfg = AppConfig{};
    cfg->schemaVersion = tokens::kConfigSchemaVersion;
    cfg->microGridUnitDip = tokens::kGridU;
    cfg->dockMagnificationScale = tokens::kDockMagnificationDefault;
    cfg->fluidOrbSpanCols = tokens::kCardSmallCols;
    cfg->fluidOrbSpanRows = tokens::kCardSmallRows;
}

bool GetConfigDirectory(wchar_t* outDir, size_t cchDir) noexcept {
    if (!outDir || cchDir < 32) return false;
    // Align with C# ConfigService: check portable.flag beside executable first, else %LOCALAPPDATA%\TaoView
    wchar_t exeDir[MAX_PATH]{};
    if (GetModuleFileNameW(nullptr, exeDir, MAX_PATH) > 0) {
        wchar_t* sep = std::wcsrchr(exeDir, L'\\');
        if (sep) {
            *(sep + 1) = L'\0';
            wchar_t flagPath[MAX_PATH];
            std::swprintf(flagPath, MAX_PATH, L"%sportable.flag", exeDir);
            if (GetFileAttributesW(flagPath) != INVALID_FILE_ATTRIBUTES) {
                std::swprintf(outDir, cchDir, L"%sdata", exeDir);
                CreateDirectoryW(outDir, nullptr);
                return true;
            }
        }
    }

    PWSTR localAppData = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &localAppData)) || !localAppData) {
        return false;
    }
    std::swprintf(outDir, cchDir, L"%s\\TaoView", localAppData);
    CoTaskMemFree(localAppData);
    CreateDirectoryW(outDir, nullptr);
    return true;
}

bool SaveConfig(const AppConfig& cfg, const wchar_t* overrideDir) noexcept {
    wchar_t dir[MAX_PATH];
    if (overrideDir && *overrideDir) {
        std::swprintf(dir, MAX_PATH, L"%s", overrideDir);
        CreateDirectoryW(dir, nullptr);
    } else if (!GetConfigDirectory(dir, MAX_PATH)) {
        return false;
    }

    wchar_t path[MAX_PATH];
    std::swprintf(path, MAX_PATH, L"%s\\config.json", dir);

    // Lossless merge: load existing JSON DOM if present so C# rich sections (PinnedApps, Cards, FileCards, IconGridPositions, Hotkeys, NotesSync, MagicWidgets) stay intact!
    JsonValue doc;
    bool notFound = false;
    if (!json::ReadJsonFile(path, &doc, &notFound)) {
        if (!notFound) {
            // Preserve unreadable / locked / non-empty corrupted config rather than blindly clobbering user data
            return false;
        }
        doc = JsonValue::MakeObject();
    }

    PatchJsonWithConfig(doc, cfg);
    return json::WriteJsonFileAtomic(path, doc, 2);
}

bool MigrateLegacyJsonInDir(const wchar_t* dirPath, AppConfig* outCfg, bool* outBackupCreated) noexcept {
    if (!dirPath || !outCfg) return false;
    if (outBackupCreated) *outBackupCreated = false;
    InitDefaultConfig(outCfg);

    wchar_t cfgPath[MAX_PATH];
    std::swprintf(cfgPath, MAX_PATH, L"%s\\config.json", dirPath);

    JsonValue doc;
    bool notFound = false;
    if (!json::ReadJsonFile(cfgPath, &doc, &notFound)) {
        if (notFound) {
            SaveConfig(*outCfg, dirPath);
            return true;
        }
        return false;
    }
    if (!doc.IsObject()) return false;

    int schema = 0;
    if (const JsonValue* sv = doc.Find("SchemaVersion"); !sv || !sv->TryGetInt(&schema)) {
        schema = 4;
    }

    if (const JsonValue* gen = doc.Find("General"); gen && gen->IsObject()) {
        ReadBoolKey(*gen, "AutoStart", &outCfg->autoStart);
        ReadBoolKey(*gen, "PauseOnFullscreen", &outCfg->pauseOnFullscreen);
        ReadBoolKey(*gen, "HideNativeTaskbar", &outCfg->hideNativeTaskbar);
        ReadBoolKey(*gen, "HideWindowsTaskbar", &outCfg->hideNativeTaskbar);
        ReadBoolKey(*gen, "CleanRecycleBinOnDiskClean", &outCfg->cleanRecycleBinOnDiskClean);
        ReadBoolKey(*gen, "AutoCheckUpdates", &outCfg->autoCheckUpdates);
        double op = outCfg->glassOpacity;
        ReadDoubleKey(*gen, "GlassOpacity", &op);
        outCfg->glassOpacity = ClampDouble(op, 0.45, 0.95);
        ReadWideKey(*gen, "FluidOrbPalette", outCfg->fluidOrbPalette);
    }

    if (const JsonValue* tb = doc.Find("TopBar"); tb && tb->IsObject()) {
        ReadBoolKey(*tb, "Enabled", &outCfg->topBarEnabled);
        ReadWideKey(*tb, "BrandText", outCfg->topBarBrandText);
        ReadIntKey(*tb, "Height", &outCfg->topBarHeight);
        outCfg->topBarHeight = ClampInt(outCfg->topBarHeight, 26, 48);
        ReadBoolKey(*tb, "ReserveWorkArea", &outCfg->topBarReserveWorkArea);
    }

    if (const JsonValue* dk = doc.Find("Dock"); dk && dk->IsObject()) {
        ReadBoolKey(*dk, "Enabled", &outCfg->dockEnabled);
        ReadBoolKey(*dk, "AutoHide", &outCfg->dockAutoHide);
        ReadBoolKey(*dk, "HideNativeTaskbar", &outCfg->hideNativeTaskbar);
        ReadIntKey(*dk, "IconSize", &outCfg->dockIconSize);
        outCfg->dockIconSize = ClampInt(outCfg->dockIconSize, 32, 72);
        ReadBoolKey(*dk, "EnableMagnification", &outCfg->dockEnableMagnification);
        double mag = outCfg->dockMagnificationScale;
        ReadDoubleKey(*dk, "MagnificationScale", &mag);
        outCfg->dockMagnificationScale = static_cast<float>(ClampDouble(mag, 1.10, 1.35));
        ReadIntKey(*dk, "BottomMargin", &outCfg->dockBottomMargin);
        outCfg->dockBottomMargin = ClampInt(outCfg->dockBottomMargin, 4, 24);
        ReadBoolKey(*dk, "ShowStartButton", &outCfg->dockShowStartButton);
        ReadBoolKey(*dk, "ShowTrayButton", &outCfg->dockShowTrayButton);
    }

    if (const JsonValue* wg = doc.Find("Widgets"); wg && wg->IsObject()) {
        ReadBoolKey(*wg, "Enabled", &outCfg->widgetsEnabled);
        ReadBoolKey(*wg, "Locked", &outCfg->widgetsLocked);
        ReadWideKey(*wg, "WeatherCity", outCfg->weatherCity);
    }

    if (const JsonValue* wp = doc.Find("Wallpaper"); wp && wp->IsObject()) {
        ReadBoolKey(*wp, "Enabled", &outCfg->wallpaperEnabled);
        ReadWideKey(*wp, "PresetId", outCfg->wallpaperPreset);
        ReadWideKey(*wp, "Preset", outCfg->wallpaperPreset);
        ReadWideKey(*wp, "CustomMediaPath", outCfg->customImagePath);
        ReadWideKey(*wp, "ImagePath", outCfg->customImagePath);
        ReadFloatKey(*wp, "Speed", &outCfg->wallpaperSpeed);
        outCfg->wallpaperSpeed = static_cast<float>(ClampDouble(outCfg->wallpaperSpeed, 0.1, 2.5));
        ReadFloatKey(*wp, "Brightness", &outCfg->wallpaperBrightness);
        outCfg->wallpaperBrightness = static_cast<float>(ClampDouble(outCfg->wallpaperBrightness, 0.2, 1.5));
        ReadIntKey(*wp, "FpsLimit", &outCfg->wallpaperFpsLimit);
        outCfg->wallpaperFpsLimit = ClampInt(outCfg->wallpaperFpsLimit, 15, 120);
        ReadBoolKey(*wp, "InteractiveMouse", &outCfg->wallpaperCursorInteractive);
        ReadBoolKey(*wp, "CursorInteractive", &outCfg->wallpaperCursorInteractive);
    }

    if (const JsonValue* gn = doc.Find("Genie"); gn && gn->IsObject()) {
        ReadBoolKey(*gn, "EnableGenieAnimation", &outCfg->genieEnabled);
    }
    if (const JsonValue* api = doc.Find("LocalApi"); api && api->IsObject()) {
        ReadBoolKey(*api, "Enabled", &outCfg->localApiEnabled);
        ReadIntKey(*api, "Port", &outCfg->localApiPort);
        outCfg->localApiPort = ClampInt(outCfg->localApiPort, 1024, 65535);
    }
    if (const JsonValue* sc = doc.Find("SilentConsole"); sc && sc->IsObject()) {
        ReadBoolKey(*sc, "Enabled", &outCfg->silentConsoleEnabled);
    }

    double u = (schema >= 5) ? 16.0 : 17.35;
    if (const JsonValue* dz = doc.Find("DesktopZones"); dz && dz->IsObject()) {
        ReadBoolKey(*dz, "EnableDesktopZones", &outCfg->desktopZonesEnabled);
        ReadBoolKey(*dz, "HideNativeDesktopIcons", &outCfg->hideNativeDesktopIcons);
        ReadDoubleKey(*dz, "MicroGridUnitDip", &u);
        ReadIntKey(*dz, "FluidOrbCol", &outCfg->fluidOrbCol);
        ReadIntKey(*dz, "FluidOrbRow", &outCfg->fluidOrbRow);
        int fsc = (schema < 5) ? 8 : tokens::kCardSmallCols;
        int fsr = (schema < 5) ? 8 : tokens::kCardSmallRows;
        ReadIntKey(*dz, "FluidOrbSpanCols", &fsc);
        ReadIntKey(*dz, "FluidOrbSpanRows", &fsr);
        outCfg->fluidOrbSpanCols = fsc;
        outCfg->fluidOrbSpanRows = fsr;
    } else {
        outCfg->fluidOrbSpanCols = (schema < 5) ? 8 : tokens::kCardSmallCols;
        outCfg->fluidOrbSpanRows = (schema < 5) ? 8 : tokens::kCardSmallRows;
    }
    outCfg->microGridUnitDip = u;

    if (schema < 5 || std::fabs(outCfg->microGridUnitDip - tokens::kGridU) > 0.2) {
        wchar_t bakPath[MAX_PATH];
        std::swprintf(bakPath, MAX_PATH, L"%s\\config.v2.bak.json", dirPath);
        if (GetFileAttributesW(bakPath) == INVALID_FILE_ATTRIBUTES) {
            if (CopyFileW(cfgPath, bakPath, TRUE) && outBackupCreated) {
                *outBackupCreated = true;
            }
        }
        double oldU = (outCfg->microGridUnitDip >= 10.0 && outCfg->microGridUnitDip <= 32.0)
            ? outCfg->microGridUnitDip : 17.35;
        double ratio = oldU / tokens::kGridU;
        outCfg->fluidOrbCol = MapScaledCol(outCfg->fluidOrbCol, ratio);
        outCfg->fluidOrbRow = MapScaledRow(outCfg->fluidOrbRow, ratio);
        outCfg->fluidOrbSpanCols = MapScaledSpan(outCfg->fluidOrbSpanCols, ratio);
        outCfg->fluidOrbSpanRows = MapScaledSpan(outCfg->fluidOrbSpanRows, ratio);
        outCfg->microGridUnitDip = tokens::kGridU;
        outCfg->schemaVersion = tokens::kConfigSchemaVersion;
        outCfg->fluidOrbMovedByMigration = true;

        ScaleV4RichSectionsInDom(doc, ratio);
        PatchJsonWithConfig(doc, *outCfg);
        json::WriteJsonFileAtomic(cfgPath, doc, 2);
    }

    return true;
}

bool LoadOrMigrateConfig(AppConfig* outCfg, const wchar_t* overrideDir) noexcept {
    wchar_t dir[MAX_PATH];
    if (overrideDir && *overrideDir) {
        std::swprintf(dir, MAX_PATH, L"%s", overrideDir);
        CreateDirectoryW(dir, nullptr);
    } else if (!GetConfigDirectory(dir, MAX_PATH)) {
        InitDefaultConfig(outCfg);
        return false;
    }
    return MigrateLegacyJsonInDir(dir, outCfg, nullptr);
}

} // namespace tao
