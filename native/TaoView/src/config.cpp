#include "config.h"
#include "tokens.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>

namespace tao {

namespace {

bool ReadFileUtf8(const wchar_t* path, char* buf, size_t maxBytes, size_t* outLen) noexcept {
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart <= 0 || sz.QuadPart >= static_cast<LONGLONG>(maxBytes)) {
        CloseHandle(h);
        return false;
    }
    DWORD readBytes = 0;
    BOOL ok = ReadFile(h, buf, static_cast<DWORD>(sz.QuadPart), &readBytes, nullptr);
    CloseHandle(h);
    if (!ok) return false;
    buf[readBytes] = '\0';
    if (outLen) *outLen = readBytes;
    return true;
}

bool WriteFileUtf8(const wchar_t* path, const char* data, size_t len) noexcept {
    HANDLE h = CreateFileW(path, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD written = 0;
    BOOL ok = WriteFile(h, data, static_cast<DWORD>(len), &written, nullptr);
    CloseHandle(h);
    return ok && written == len;
}

const char* FindJsonValue(const char* json, const char* key) noexcept {
    char pat[96];
    std::snprintf(pat, sizeof(pat), "\"%s\"", key);
    const char* p = json;
    while ((p = std::strstr(p, pat)) != nullptr) {
        p += std::strlen(pat);
        while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') ++p;
        if (*p == ':') {
            ++p;
            while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') ++p;
            return p;
        }
    }
    return nullptr;
}

bool TryReadJsonDouble(const char* json, const char* key, double* outVal) noexcept {
    const char* v = FindJsonValue(json, key);
    if (!v) return false;
    char* endPtr = nullptr;
    double d = std::strtod(v, &endPtr);
    if (endPtr == v) return false;
    *outVal = d;
    return true;
}

bool TryReadJsonInt(const char* json, const char* key, int* outVal) noexcept {
    double d = 0.0;
    if (!TryReadJsonDouble(json, key, &d)) return false;
    *outVal = static_cast<int>(std::llround(d));
    return true;
}

bool TryReadJsonBool(const char* json, const char* key, bool* outVal) noexcept {
    const char* v = FindJsonValue(json, key);
    if (!v) return false;
    if (std::strncmp(v, "true", 4) == 0) { *outVal = true; return true; }
    if (std::strncmp(v, "false", 5) == 0) { *outVal = false; return true; }
    return false;
}

bool TryReadJsonWStr(const char* json, const char* key, wchar_t* outBuf, size_t cchOut) noexcept {
    const char* v = FindJsonValue(json, key);
    if (!v || *v != '"') return false;
    ++v;
    char tmp[1024];
    size_t n = 0;
    while (*v && *v != '"' && n + 1 < sizeof(tmp)) {
        if (*v == '\\' && v[1]) {
            ++v;
        }
        tmp[n++] = *v++;
    }
    tmp[n] = '\0';
    int wlen = MultiByteToWideChar(CP_UTF8, 0, tmp, -1, outBuf, static_cast<int>(cchOut));
    return wlen > 0;
}

void EscapeJsonUtf8(const wchar_t* src, char* dst, size_t maxBytes) noexcept {
    char utf8[1024];
    utf8[0] = '\0';
    WideCharToMultiByte(CP_UTF8, 0, src, -1, utf8, sizeof(utf8), nullptr, nullptr);
    size_t pos = 0;
    for (const char* p = utf8; *p && pos + 3 < maxBytes; ++p) {
        if (*p == '\\' || *p == '"') {
            dst[pos++] = '\\';
        }
        dst[pos++] = *p;
    }
    dst[pos] = '\0';
}

int ScaleCoord(int val, double ratio) noexcept {
    return static_cast<int>(std::llround(val * ratio));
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
    PWSTR appData = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_RoamingAppData, 0, nullptr, &appData)) || !appData) {
        return false;
    }
    std::swprintf(outDir, cchDir, L"%s\\TaoView", appData);
    CoTaskMemFree(appData);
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

    char presetUtf8[128];
    char imgUtf8[1024];
    EscapeJsonUtf8(cfg.wallpaperPreset, presetUtf8, sizeof(presetUtf8));
    EscapeJsonUtf8(cfg.customImagePath, imgUtf8, sizeof(imgUtf8));

    char json[4096];
    int len = std::snprintf(json, sizeof(json),
        "{\n"
        "  \"SchemaVersion\": %d,\n"
        "  \"Dock\": {\n"
        "    \"Enabled\": %s,\n"
        "    \"AutoHide\": %s,\n"
        "    \"EnableMagnification\": %s,\n"
        "    \"MagnificationScale\": %.2f\n"
        "  },\n"
        "  \"TopBar\": {\n"
        "    \"Enabled\": %s\n"
        "  },\n"
        "  \"Widgets\": {\n"
        "    \"Enabled\": %s\n"
        "  },\n"
        "  \"Wallpaper\": {\n"
        "    \"Enabled\": %s,\n"
        "    \"Preset\": \"%s\",\n"
        "    \"Speed\": %.2f,\n"
        "    \"Brightness\": %.2f,\n"
        "    \"FpsLimit\": %d,\n"
        "    \"CursorInteractive\": %s,\n"
        "    \"ImagePath\": \"%s\"\n"
        "  },\n"
        "  \"DesktopZones\": {\n"
        "    \"MicroGridUnitDip\": %.2f,\n"
        "    \"FluidOrbCol\": %d,\n"
        "    \"FluidOrbRow\": %d,\n"
        "    \"FluidOrbSpanCols\": %d,\n"
        "    \"FluidOrbSpanRows\": %d\n"
        "  }\n"
        "}\n",
        cfg.schemaVersion,
        cfg.dockEnabled ? "true" : "false",
        cfg.dockAutoHide ? "true" : "false",
        cfg.dockEnableMagnification ? "true" : "false",
        cfg.dockMagnificationScale,
        cfg.topBarEnabled ? "true" : "false",
        cfg.widgetsEnabled ? "true" : "false",
        cfg.wallpaperEnabled ? "true" : "false",
        presetUtf8,
        cfg.wallpaperSpeed,
        cfg.wallpaperBrightness,
        cfg.wallpaperFpsLimit,
        cfg.wallpaperCursorInteractive ? "true" : "false",
        imgUtf8,
        cfg.microGridUnitDip,
        cfg.fluidOrbCol,
        cfg.fluidOrbRow,
        cfg.fluidOrbSpanCols,
        cfg.fluidOrbSpanRows);
    if (len <= 0 || len >= static_cast<int>(sizeof(json))) return false;
    return WriteFileUtf8(path, json, static_cast<size_t>(len));
}

bool MigrateLegacyJsonInDir(const wchar_t* dirPath, AppConfig* outCfg, bool* outBackupCreated) noexcept {
    if (!dirPath || !outCfg) return false;
    if (outBackupCreated) *outBackupCreated = false;
    InitDefaultConfig(outCfg);

    wchar_t cfgPath[MAX_PATH];
    std::swprintf(cfgPath, MAX_PATH, L"%s\\config.json", dirPath);

    static char raw[65536];
    size_t len = 0;
    if (!ReadFileUtf8(cfgPath, raw, sizeof(raw), &len)) {
        SaveConfig(*outCfg, dirPath);
        return true;
    }

    int schema = 0;
    bool hasSchema = TryReadJsonInt(raw, "SchemaVersion", &schema);
    if (!hasSchema) schema = 4;

    TryReadJsonBool(raw, "AutoHide", &outCfg->dockAutoHide);
    TryReadJsonBool(raw, "EnableMagnification", &outCfg->dockEnableMagnification);
    double mag = outCfg->dockMagnificationScale;
    if (TryReadJsonDouble(raw, "MagnificationScale", &mag)) {
        if (mag < 1.10) mag = 1.10;
        if (mag > 1.35) mag = 1.35;
        outCfg->dockMagnificationScale = static_cast<float>(mag);
    }

    double u = 17.35;
    TryReadJsonDouble(raw, "MicroGridUnitDip", &u);
    outCfg->microGridUnitDip = u;

    TryReadJsonWStr(raw, "Preset", outCfg->wallpaperPreset, _countof(outCfg->wallpaperPreset));
    TryReadJsonWStr(raw, "ImagePath", outCfg->customImagePath, _countof(outCfg->customImagePath));
    double spd = 1.0, br = 1.0;
    if (TryReadJsonDouble(raw, "Speed", &spd)) outCfg->wallpaperSpeed = static_cast<float>(spd);
    if (TryReadJsonDouble(raw, "Brightness", &br)) outCfg->wallpaperBrightness = static_cast<float>(br);
    TryReadJsonInt(raw, "FpsLimit", &outCfg->wallpaperFpsLimit);
    TryReadJsonBool(raw, "CursorInteractive", &outCfg->wallpaperCursorInteractive);

    TryReadJsonInt(raw, "FluidOrbCol", &outCfg->fluidOrbCol);
    TryReadJsonInt(raw, "FluidOrbRow", &outCfg->fluidOrbRow);
    int fsc = 8, fsr = 8;
    if (TryReadJsonInt(raw, "FluidOrbSpanCols", &fsc)) outCfg->fluidOrbSpanCols = fsc;
    else outCfg->fluidOrbSpanCols = (schema < 5) ? 8 : 9;
    if (TryReadJsonInt(raw, "FluidOrbSpanRows", &fsr)) outCfg->fluidOrbSpanRows = fsr;
    else outCfg->fluidOrbSpanRows = (schema < 5) ? 8 : 9;

    // Parse section-scoped "Enabled" flags by searching inside section braces if present
    const char* pDock = std::strstr(raw, "\"Dock\"");
    if (pDock) TryReadJsonBool(pDock, "Enabled", &outCfg->dockEnabled);
    const char* pTop = std::strstr(raw, "\"TopBar\"");
    if (pTop) TryReadJsonBool(pTop, "Enabled", &outCfg->topBarEnabled);
    const char* pWid = std::strstr(raw, "\"Widgets\"");
    if (pWid) TryReadJsonBool(pWid, "Enabled", &outCfg->widgetsEnabled);
    const char* pWal = std::strstr(raw, "\"Wallpaper\"");
    if (pWal) TryReadJsonBool(pWal, "Enabled", &outCfg->wallpaperEnabled);

    if (schema < 5 || std::fabs(outCfg->microGridUnitDip - 16.0) > 0.2) {
        wchar_t bakPath[MAX_PATH];
        std::swprintf(bakPath, MAX_PATH, L"%s\\config.v2.bak.json", dirPath);
        if (GetFileAttributesW(bakPath) == INVALID_FILE_ATTRIBUTES) {
            if (CopyFileW(cfgPath, bakPath, TRUE) && outBackupCreated) {
                *outBackupCreated = true;
            }
        }
        double oldU = (outCfg->microGridUnitDip >= 10.0 && outCfg->microGridUnitDip <= 32.0)
            ? outCfg->microGridUnitDip : 17.35;
        double ratio = oldU / 16.0;
        auto mapSpan = [&](int span) noexcept -> int {
            if (span == 8) return 9;
            if (span == 17) return 19;
            int scaled = ScaleCoord(span, ratio);
            return scaled > 1 ? scaled : 1;
        };
        outCfg->fluidOrbCol = ScaleCoord(outCfg->fluidOrbCol, ratio);
        outCfg->fluidOrbRow = ScaleCoord(outCfg->fluidOrbRow, ratio);
        outCfg->fluidOrbSpanCols = mapSpan(outCfg->fluidOrbSpanCols);
        outCfg->fluidOrbSpanRows = mapSpan(outCfg->fluidOrbSpanRows);
        outCfg->microGridUnitDip = tokens::kGridU;
        outCfg->schemaVersion = tokens::kConfigSchemaVersion;
        outCfg->fluidOrbMovedByMigration = true;
        SaveConfig(*outCfg, dirPath);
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
