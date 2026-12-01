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

constexpr LONGLONG kMaxConfigBytes = 4LL * 1024LL * 1024LL; // 4 MiB guard

enum class ReadStatus {
    Ok,
    NotFound,
    ErrorOrTooLarge
};

ReadStatus ReadFileUtf8Dynamic(const wchar_t* path, char** outBuf, size_t* outLen) noexcept {
    *outBuf = nullptr;
    *outLen = 0;
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        return (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
            ? ReadStatus::NotFound
            : ReadStatus::ErrorOrTooLarge;
    }
    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart <= 0 || sz.QuadPart >= kMaxConfigBytes) {
        CloseHandle(h);
        return ReadStatus::ErrorOrTooLarge;
    }
    size_t bytes = static_cast<size_t>(sz.QuadPart);
    char* buf = static_cast<char*>(HeapAlloc(GetProcessHeap(), 0, bytes + 1));
    if (!buf) {
        CloseHandle(h);
        return ReadStatus::ErrorOrTooLarge;
    }
    DWORD total = 0;
    while (total < bytes) {
        DWORD chunk = 0;
        if (!ReadFile(h, buf + total, static_cast<DWORD>(bytes - total), &chunk, nullptr) || chunk == 0) {
            break;
        }
        total += chunk;
    }
    CloseHandle(h);
    if (total != bytes) {
        HeapFree(GetProcessHeap(), 0, buf);
        return ReadStatus::ErrorOrTooLarge;
    }
    buf[total] = '\0';
    *outBuf = buf;
    *outLen = total;
    return ReadStatus::Ok;
}

bool WriteFileUtf8Atomic(const wchar_t* path, const char* data, size_t len) noexcept {
    wchar_t tmpPath[MAX_PATH];
    std::swprintf(tmpPath, MAX_PATH, L"%s.tmp", path);
    HANDLE h = CreateFileW(tmpPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD written = 0;
    BOOL ok = WriteFile(h, data, static_cast<DWORD>(len), &written, nullptr);
    if (ok) FlushFileBuffers(h);
    CloseHandle(h);
    if (!ok || written != len) {
        DeleteFileW(tmpPath);
        return false;
    }
    if (!MoveFileExW(tmpPath, path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
        DeleteFileW(tmpPath);
        return false;
    }
    return true;
}

// Finds enclosing '{ ... }' span for a top-level section object to prevent cross-section bleed.
bool FindJsonObjectSpan(const char* begin, const char* end, const char* sectionKey,
                        const char** outObjStart, const char** outObjEnd) noexcept {
    char pat[96];
    std::snprintf(pat, sizeof(pat), "\"%s\"", sectionKey);
    const char* p = begin;
    while (p < end) {
        const char* hit = std::strstr(p, pat);
        if (!hit || hit >= end) return false;
        const char* q = hit + std::strlen(pat);
        while (q < end && (*q == ' ' || *q == '\t' || *q == '\r' || *q == '\n')) ++q;
        if (q < end && *q == ':') {
            ++q;
            while (q < end && (*q == ' ' || *q == '\t' || *q == '\r' || *q == '\n')) ++q;
            if (q < end && *q == '{') {
                int depth = 0;
                bool inStr = false;
                for (const char* cur = q; cur < end; ++cur) {
                    if (inStr) {
                        if (*cur == '\\' && cur + 1 < end) { ++cur; continue; }
                        if (*cur == '"') inStr = false;
                    } else {
                        if (*cur == '"') inStr = true;
                        else if (*cur == '{') ++depth;
                        else if (*cur == '}') {
                            --depth;
                            if (depth == 0) {
                                *outObjStart = q;
                                *outObjEnd = cur + 1;
                                return true;
                            }
                        }
                    }
                }
                return false;
            }
        }
        p = hit + 1;
    }
    return false;
}

// Finds key value strictly at direct object depth 1 (avoiding nested sub-arrays/objects).
const char* FindJsonValueScoped(const char* begin, const char* end, const char* key) noexcept {
    size_t klen = std::strlen(key);
    int depth = 0;
    bool inStr = false;
    for (const char* p = begin; p < end; ++p) {
        if (inStr) {
            if (*p == '\\' && p + 1 < end) { ++p; continue; }
            if (*p == '"') inStr = false;
            continue;
        }
        if (*p == '{' || *p == '[') { ++depth; continue; }
        if (*p == '}' || *p == ']') { --depth; continue; }
        if (*p == '"') {
            const char* kStart = p + 1;
            const char* kEnd = kStart;
            while (kEnd < end && *kEnd != '"') {
                if (*kEnd == '\\' && kEnd + 1 < end) kEnd += 2;
                else ++kEnd;
            }
            if (kEnd >= end) break;
            bool match = (depth == 1) &&
                         (static_cast<size_t>(kEnd - kStart) == klen) &&
                         (std::strncmp(kStart, key, klen) == 0);
            const char* q = kEnd + 1;
            while (q < end && (*q == ' ' || *q == '\t' || *q == '\r' || *q == '\n')) ++q;
            if (match && q < end && *q == ':') {
                ++q;
                while (q < end && (*q == ' ' || *q == '\t' || *q == '\r' || *q == '\n')) ++q;
                return (q < end) ? q : nullptr;
            }
            p = kEnd;
        }
    }
    return nullptr;
}

// Fallback top-level or unscoped key scan for top-level keys such as SchemaVersion.
const char* FindJsonValueAnyDepth(const char* begin, const char* end, const char* key) noexcept {
    const char* direct = FindJsonValueScoped(begin, end, key);
    if (direct) return direct;
    char pat[96];
    std::snprintf(pat, sizeof(pat), "\"%s\"", key);
    const char* p = begin;
    while (p < end) {
        const char* hit = std::strstr(p, pat);
        if (!hit || hit >= end) return nullptr;
        hit += std::strlen(pat);
        while (hit < end && (*hit == ' ' || *hit == '\t' || *hit == '\r' || *hit == '\n')) ++hit;
        if (hit < end && *hit == ':') {
            ++hit;
            while (hit < end && (*hit == ' ' || *hit == '\t' || *hit == '\r' || *hit == '\n')) ++hit;
            return (hit < end) ? hit : nullptr;
        }
        p = hit;
    }
    return nullptr;
}

bool TryReadJsonDouble(const char* begin, const char* end, const char* key, double* outVal, bool scopedOnly = false) noexcept {
    const char* v = scopedOnly ? FindJsonValueScoped(begin, end, key) : FindJsonValueAnyDepth(begin, end, key);
    if (!v) return false;
    char* endPtr = nullptr;
    double d = std::strtod(v, &endPtr);
    if (endPtr == v) return false;
    *outVal = d;
    return true;
}

bool TryReadJsonInt(const char* begin, const char* end, const char* key, int* outVal, bool scopedOnly = false) noexcept {
    double d = 0.0;
    if (!TryReadJsonDouble(begin, end, key, &d, scopedOnly)) return false;
    *outVal = static_cast<int>(std::llround(d));
    return true;
}

bool TryReadJsonBool(const char* begin, const char* end, const char* key, bool* outVal, bool scopedOnly = false) noexcept {
    const char* v = scopedOnly ? FindJsonValueScoped(begin, end, key) : FindJsonValueAnyDepth(begin, end, key);
    if (!v) return false;
    if (std::strncmp(v, "true", 4) == 0) { *outVal = true; return true; }
    if (std::strncmp(v, "false", 5) == 0) { *outVal = false; return true; }
    return false;
}

bool TryReadJsonWStr(const char* begin, const char* end, const char* key, wchar_t* outBuf, size_t cchOut, bool scopedOnly = false) noexcept {
    const char* v = scopedOnly ? FindJsonValueScoped(begin, end, key) : FindJsonValueAnyDepth(begin, end, key);
    if (!v || *v != '"') return false;
    ++v;
    char tmp[1024];
    size_t n = 0;
    while (v < end && *v != '"' && n + 1 < sizeof(tmp)) {
        if (*v == '\\' && v + 1 < end) {
            ++v;
            switch (*v) {
            case 'n': tmp[n++] = '\n'; break;
            case 'r': tmp[n++] = '\r'; break;
            case 't': tmp[n++] = '\t'; break;
            default: tmp[n++] = *v; break;
            }
            ++v;
        } else {
            tmp[n++] = *v++;
        }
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
    for (const unsigned char* p = reinterpret_cast<const unsigned char*>(utf8); *p && pos + 6 < maxBytes; ++p) {
        if (*p == '\\' || *p == '"') {
            dst[pos++] = '\\';
            dst[pos++] = static_cast<char>(*p);
        } else if (*p == '\n') {
            dst[pos++] = '\\'; dst[pos++] = 'n';
        } else if (*p == '\r') {
            dst[pos++] = '\\'; dst[pos++] = 'r';
        } else if (*p == '\t') {
            dst[pos++] = '\\'; dst[pos++] = 't';
        } else if (*p < 0x20) {
            pos += static_cast<size_t>(std::snprintf(dst + pos, maxBytes - pos, "\\u%04x", *p));
        } else {
            dst[pos++] = static_cast<char>(*p);
        }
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
        "    \"HideNativeTaskbar\": %s,\n"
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
        cfg.hideNativeTaskbar ? "true" : "false",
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
    return WriteFileUtf8Atomic(path, json, static_cast<size_t>(len));
}

bool MigrateLegacyJsonInDir(const wchar_t* dirPath, AppConfig* outCfg, bool* outBackupCreated) noexcept {
    if (!dirPath || !outCfg) return false;
    if (outBackupCreated) *outBackupCreated = false;
    InitDefaultConfig(outCfg);

    wchar_t cfgPath[MAX_PATH];
    std::swprintf(cfgPath, MAX_PATH, L"%s\\config.json", dirPath);

    char* raw = nullptr;
    size_t len = 0;
    ReadStatus rs = ReadFileUtf8Dynamic(cfgPath, &raw, &len);
    if (rs == ReadStatus::NotFound) {
        SaveConfig(*outCfg, dirPath);
        return true;
    }
    if (rs != ReadStatus::Ok || !raw) {
        // NEVER overwrite an existing config on transient sharing lock or unexpected read error
        return false;
    }

    const char* begin = raw;
    const char* end = raw + len;

    int schema = 0;
    bool hasSchema = TryReadJsonInt(begin, end, "SchemaVersion", &schema, true);
    if (!hasSchema) schema = 4;

    const char* s = nullptr;
    const char* e = nullptr;
    if (FindJsonObjectSpan(begin, end, "Dock", &s, &e)) {
        TryReadJsonBool(s, e, "Enabled", &outCfg->dockEnabled, true);
        TryReadJsonBool(s, e, "AutoHide", &outCfg->dockAutoHide, true);
        TryReadJsonBool(s, e, "HideNativeTaskbar", &outCfg->hideNativeTaskbar, true);
        TryReadJsonBool(s, e, "EnableMagnification", &outCfg->dockEnableMagnification, true);
        double mag = outCfg->dockMagnificationScale;
        if (TryReadJsonDouble(s, e, "MagnificationScale", &mag, true)) {
            if (mag < 1.10) mag = 1.10;
            if (mag > 1.35) mag = 1.35;
            outCfg->dockMagnificationScale = static_cast<float>(mag);
        }
    }
    if (FindJsonObjectSpan(begin, end, "General", &s, &e)) {
        TryReadJsonBool(s, e, "HideWindowsTaskbar", &outCfg->hideNativeTaskbar, true);
    }
    if (FindJsonObjectSpan(begin, end, "TopBar", &s, &e)) {
        TryReadJsonBool(s, e, "Enabled", &outCfg->topBarEnabled, true);
    }
    if (FindJsonObjectSpan(begin, end, "Widgets", &s, &e)) {
        TryReadJsonBool(s, e, "Enabled", &outCfg->widgetsEnabled, true);
    }
    if (FindJsonObjectSpan(begin, end, "Wallpaper", &s, &e)) {
        TryReadJsonBool(s, e, "Enabled", &outCfg->wallpaperEnabled, true);
        TryReadJsonWStr(s, e, "Preset", outCfg->wallpaperPreset, _countof(outCfg->wallpaperPreset), true);
        TryReadJsonWStr(s, e, "PresetId", outCfg->wallpaperPreset, _countof(outCfg->wallpaperPreset), true);
        TryReadJsonWStr(s, e, "ImagePath", outCfg->customImagePath, _countof(outCfg->customImagePath), true);
        TryReadJsonWStr(s, e, "CustomMediaPath", outCfg->customImagePath, _countof(outCfg->customImagePath), true);
        double spd = 1.0, br = 1.0;
        if (TryReadJsonDouble(s, e, "Speed", &spd, true)) outCfg->wallpaperSpeed = static_cast<float>(spd);
        if (TryReadJsonDouble(s, e, "Brightness", &br, true)) outCfg->wallpaperBrightness = static_cast<float>(br);
        TryReadJsonInt(s, e, "FpsLimit", &outCfg->wallpaperFpsLimit, true);
        TryReadJsonBool(s, e, "CursorInteractive", &outCfg->wallpaperCursorInteractive, true);
    }

    double u = (schema >= 5) ? 16.0 : 17.35;
    if (FindJsonObjectSpan(begin, end, "DesktopZones", &s, &e)) {
        TryReadJsonDouble(s, e, "MicroGridUnitDip", &u, true);
        TryReadJsonInt(s, e, "FluidOrbCol", &outCfg->fluidOrbCol, true);
        TryReadJsonInt(s, e, "FluidOrbRow", &outCfg->fluidOrbRow, true);
        int fsc = (schema < 5) ? 8 : 9;
        int fsr = (schema < 5) ? 8 : 9;
        TryReadJsonInt(s, e, "FluidOrbSpanCols", &fsc, true);
        TryReadJsonInt(s, e, "FluidOrbSpanRows", &fsr, true);
        outCfg->fluidOrbSpanCols = fsc;
        outCfg->fluidOrbSpanRows = fsr;
    } else {
        outCfg->fluidOrbSpanCols = (schema < 5) ? 8 : 9;
        outCfg->fluidOrbSpanRows = (schema < 5) ? 8 : 9;
    }
    outCfg->microGridUnitDip = u;

    // Preserve rich full C# DesktopZones/PinnedApps configs without destructive overwrite
    bool hasRichSections = (std::strstr(raw, "\"PinnedApps\"") != nullptr) ||
                           (std::strstr(raw, "\"IconGridPositions\"") != nullptr);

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
        if (!hasRichSections) {
            SaveConfig(*outCfg, dirPath);
        }
    }

    HeapFree(GetProcessHeap(), 0, raw);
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
