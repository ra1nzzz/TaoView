#include "config.h"
#include "json_dom.h"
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
wchar_t g_configDirOverride[MAX_PATH]{};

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

int ScaleCoord(int val, double ratio) noexcept {
    return static_cast<int>(std::llround(val * ratio));
}

bool IsRichCrossVersionConfig(const json::JsonValue& root) noexcept {
    if (root.type != json::JsonType::Object) return false;
    static const char* kWpfTopKeys[] = {
        "General", "Hotkeys", "NotesSync", "MagicWidgets",
        "LocalApi", "SilentConsole", "Extensions", "AiQuota", "Genie"
    };
    for (const char* k : kWpfTopKeys) {
        if (root.Find(k, true)) return true;
    }
    if (const auto* dock = root.Find("Dock", true)) {
        if (dock->Find("PinnedApps", true) || dock->Find("AutoHideMode", true)) return true;
    }
    if (const auto* widgets = root.Find("Widgets", true)) {
        if (widgets->Find("Cards", true)) return true;
    }
    if (const auto* dz = root.Find("DesktopZones", true)) {
        if (dz->Find("IconGridPositions", true) || dz->Find("FileCards", true) ||
            dz->Find("Zones", true) || dz->Find("OverflowStoredPaths", true)) {
            return true;
        }
    }
    if (const auto* wp = root.Find("Wallpaper", true)) {
        if (wp->Find("ParallaxWallpaperId", true) || wp->Find("RenderScale", true)) return true;
    }
    return false;
}

void ParseAppConfigFromDom(const json::JsonValue& root, AppConfig* outCfg, int* outSchema) noexcept {
    int schema = 4;
    if (const auto* sv = root.Find("SchemaVersion", true)) {
        int s = 0;
        if (sv->GetInt(&s)) schema = s;
    }
    if (outSchema) *outSchema = schema;

    if (const auto* dock = root.Find("Dock", true); dock && dock->type == json::JsonType::Object) {
        if (const auto* v = dock->Find("Enabled", true)) v->GetBool(&outCfg->dockEnabled);
        if (const auto* v = dock->Find("AutoHide", true)) {
            v->GetBool(&outCfg->dockAutoHide);
        } else if (const auto* mode = dock->Find("AutoHideMode", true)) {
            char modeBuf[32]{};
            if (mode->GetUtf8(modeBuf, sizeof(modeBuf))) {
                outCfg->dockAutoHide = (_stricmp(modeBuf, "Never") != 0);
            }
        }
        if (const auto* v = dock->Find("HideNativeTaskbar", true)) v->GetBool(&outCfg->hideNativeTaskbar);
        if (const auto* v = dock->Find("EnableMagnification", true)) v->GetBool(&outCfg->dockEnableMagnification);
        if (const auto* v = dock->Find("MagnificationScale", true)) {
            double mag = outCfg->dockMagnificationScale;
            if (v->GetDouble(&mag)) {
                if (mag < 1.10) mag = 1.10;
                if (mag > 1.35) mag = 1.35;
                outCfg->dockMagnificationScale = static_cast<float>(mag);
            }
        }
    }

    if (const auto* gen = root.Find("General", true); gen && gen->type == json::JsonType::Object) {
        if (const auto* v = gen->Find("HideWindowsTaskbar", true)) v->GetBool(&outCfg->hideNativeTaskbar);
        if (const auto* v = gen->Find("HideNativeTaskbar", true)) v->GetBool(&outCfg->hideNativeTaskbar);
    }

    if (const auto* top = root.Find("TopBar", true); top && top->type == json::JsonType::Object) {
        if (const auto* v = top->Find("Enabled", true)) v->GetBool(&outCfg->topBarEnabled);
    }

    if (const auto* wid = root.Find("Widgets", true); wid && wid->type == json::JsonType::Object) {
        if (const auto* v = wid->Find("Enabled", true)) v->GetBool(&outCfg->widgetsEnabled);
    }

    if (const auto* wp = root.Find("Wallpaper", true); wp && wp->type == json::JsonType::Object) {
        if (const auto* v = wp->Find("Enabled", true)) v->GetBool(&outCfg->wallpaperEnabled);
        if (const auto* v = wp->Find("Preset", true)) {
            wchar_t tmp[32]{};
            if (v->GetWString(tmp, _countof(tmp)) && tmp[0]) {
                std::wcsncpy(outCfg->wallpaperPreset, tmp, _countof(outCfg->wallpaperPreset) - 1);
                outCfg->wallpaperPreset[_countof(outCfg->wallpaperPreset) - 1] = L'\0';
            }
        }
        if (const auto* v = wp->Find("PresetId", true)) {
            wchar_t tmp[32]{};
            if (v->GetWString(tmp, _countof(tmp)) && tmp[0]) {
                std::wcsncpy(outCfg->wallpaperPreset, tmp, _countof(outCfg->wallpaperPreset) - 1);
                outCfg->wallpaperPreset[_countof(outCfg->wallpaperPreset) - 1] = L'\0';
            }
        }
        if (const auto* v = wp->Find("ImagePath", true)) {
            wchar_t tmp[512]{};
            if (v->GetWString(tmp, _countof(tmp))) {
                std::wcsncpy(outCfg->customImagePath, tmp, _countof(outCfg->customImagePath) - 1);
                outCfg->customImagePath[_countof(outCfg->customImagePath) - 1] = L'\0';
            }
        }
        if (const auto* v = wp->Find("CustomMediaPath", true)) {
            if (v->type == json::JsonType::String) {
                wchar_t tmp[512]{};
                if (v->GetWString(tmp, _countof(tmp))) {
                    std::wcsncpy(outCfg->customImagePath, tmp, _countof(outCfg->customImagePath) - 1);
                    outCfg->customImagePath[_countof(outCfg->customImagePath) - 1] = L'\0';
                }
            }
        }
        if (const auto* v = wp->Find("Speed", true)) {
            double d = 1.0;
            if (v->GetDouble(&d)) outCfg->wallpaperSpeed = static_cast<float>(d);
        }
        if (const auto* v = wp->Find("Brightness", true)) {
            double d = 1.0;
            if (v->GetDouble(&d)) outCfg->wallpaperBrightness = static_cast<float>(d);
        }
        if (const auto* v = wp->Find("FpsLimit", true)) v->GetInt(&outCfg->wallpaperFpsLimit);
        if (const auto* v = wp->Find("CursorInteractive", true)) v->GetBool(&outCfg->wallpaperCursorInteractive);
        if (const auto* v = wp->Find("InteractiveMouse", true)) v->GetBool(&outCfg->wallpaperCursorInteractive);
    }

    double u = (schema >= 5) ? 16.0 : 17.35;
    int fsc = (schema < 5) ? 8 : 9;
    int fsr = (schema < 5) ? 8 : 9;
    if (const auto* dz = root.Find("DesktopZones", true); dz && dz->type == json::JsonType::Object) {
        if (const auto* v = dz->Find("MicroGridUnitDip", true)) v->GetDouble(&u);
        if (const auto* v = dz->Find("FluidOrbCol", true)) v->GetInt(&outCfg->fluidOrbCol);
        if (const auto* v = dz->Find("FluidOrbRow", true)) v->GetInt(&outCfg->fluidOrbRow);
        if (const auto* v = dz->Find("FluidOrbSpanCols", true)) v->GetInt(&fsc);
        if (const auto* v = dz->Find("FluidOrbSpanRows", true)) v->GetInt(&fsr);
    }
    outCfg->fluidOrbSpanCols = fsc;
    outCfg->fluidOrbSpanRows = fsr;
    outCfg->microGridUnitDip = u;
}

bool ApplyAppConfigToDom(const AppConfig& cfg, json::JsonValue* root, bool isRichExisting) noexcept {
    if (!root) return false;
    if (root->type != json::JsonType::Object) root->SetObject();

    if (!root->SetInt64("SchemaVersion", cfg.schemaVersion, true)) return false;

    if (isRichExisting || root->Find("General", true)) {
        if (auto* gen = root->EnsureObject("General", true)) {
            gen->SetBool("HideNativeTaskbar", cfg.hideNativeTaskbar, true);
        }
    }

    if (auto* dock = root->EnsureObject("Dock", true)) {
        dock->SetBool("Enabled", cfg.dockEnabled, true);
        dock->SetBool("AutoHide", cfg.dockAutoHide, true);
        dock->SetBool("HideNativeTaskbar", cfg.hideNativeTaskbar, true);
        dock->SetBool("EnableMagnification", cfg.dockEnableMagnification, true);
        dock->SetDouble("MagnificationScale", cfg.dockMagnificationScale, 2, true);
    }

    if (auto* top = root->EnsureObject("TopBar", true)) {
        top->SetBool("Enabled", cfg.topBarEnabled, true);
    }

    if (auto* wid = root->EnsureObject("Widgets", true)) {
        wid->SetBool("Enabled", cfg.widgetsEnabled, true);
    }

    if (auto* wp = root->EnsureObject("Wallpaper", true)) {
        wp->SetBool("Enabled", cfg.wallpaperEnabled, true);
        wp->SetWString("Preset", cfg.wallpaperPreset, true);
        if (!isRichExisting || wp->Find("PresetId", true)) {
            wp->SetWString("PresetId", cfg.wallpaperPreset, true);
        }
        wp->SetDouble("Speed", cfg.wallpaperSpeed, 2, true);
        wp->SetDouble("Brightness", cfg.wallpaperBrightness, 2, true);
        wp->SetInt64("FpsLimit", cfg.wallpaperFpsLimit, true);
        wp->SetBool("CursorInteractive", cfg.wallpaperCursorInteractive, true);
        if (!isRichExisting || wp->Find("InteractiveMouse", true)) {
            wp->SetBool("InteractiveMouse", cfg.wallpaperCursorInteractive, true);
        }
        wp->SetWString("ImagePath", cfg.customImagePath, true);
        if (cfg.customImagePath[0] != L'\0') {
            wp->SetWString("CustomMediaPath", cfg.customImagePath, true);
        } else if (wp->Find("CustomMediaPath", true)) {
            wp->SetNull("CustomMediaPath", true);
        }
    }

    if (auto* dz = root->EnsureObject("DesktopZones", true)) {
        dz->SetDouble("MicroGridUnitDip", cfg.microGridUnitDip, 2, true);
        dz->SetInt64("FluidOrbCol", cfg.fluidOrbCol, true);
        dz->SetInt64("FluidOrbRow", cfg.fluidOrbRow, true);
        dz->SetInt64("FluidOrbSpanCols", cfg.fluidOrbSpanCols, true);
        dz->SetInt64("FluidOrbSpanRows", cfg.fluidOrbSpanRows, true);
    }

    return true;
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

void SetConfigDirectoryOverride(const wchar_t* dirPath) noexcept {
    if (!dirPath || !*dirPath) {
        g_configDirOverride[0] = L'\0';
        return;
    }
    std::wcsncpy(g_configDirOverride, dirPath, MAX_PATH - 1);
    g_configDirOverride[MAX_PATH - 1] = L'\0';
}

bool GetConfigDirectory(wchar_t* outDir, size_t cchDir) noexcept {
    if (!outDir || cchDir < 32) return false;

    if (g_configDirOverride[0] != L'\0') {
        std::wcsncpy(outDir, g_configDirOverride, cchDir - 1);
        outDir[cchDir - 1] = L'\0';
        CreateDirectoryW(outDir, nullptr);
        return true;
    }

    wchar_t envDir[MAX_PATH]{};
    DWORD envLen = GetEnvironmentVariableW(L"TAOVIEW_CONFIG_DIR", envDir, MAX_PATH);
    if (envLen > 0 && envLen < MAX_PATH && envDir[0] != L'\0') {
        std::wcsncpy(outDir, envDir, cchDir - 1);
        outDir[cchDir - 1] = L'\0';
        CreateDirectoryW(outDir, nullptr);
        return true;
    }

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

    json::JsonValue root;
    bool isRich = false;

    char* existingRaw = nullptr;
    size_t existingLen = 0;
    ReadStatus rs = ReadFileUtf8Dynamic(path, &existingRaw, &existingLen);
    if (rs == ReadStatus::ErrorOrTooLarge) {
        return false;
    }
    if (rs == ReadStatus::Ok) {
        bool parsed = existingRaw && json::JsonValue::ParseUtf8(existingRaw, existingLen, &root) &&
                      root.type == json::JsonType::Object;
        if (!parsed) {
            HeapFree(GetProcessHeap(), 0, existingRaw);
            return false;
        }
        isRich = IsRichCrossVersionConfig(root);
        if (isRich) {
            wchar_t bakPath[MAX_PATH];
            std::swprintf(bakPath, MAX_PATH, L"%s\\config.wpf.bak.json", dir);
            DWORD bakAttrs = GetFileAttributesW(bakPath);
            if (bakAttrs == INVALID_FILE_ATTRIBUTES || (bakAttrs & FILE_ATTRIBUTE_DIRECTORY) != 0) {
                if (!WriteFileUtf8Atomic(bakPath, existingRaw, existingLen)) {
                    HeapFree(GetProcessHeap(), 0, existingRaw);
                    return false;
                }
            }
        }
        HeapFree(GetProcessHeap(), 0, existingRaw);
    } else {
        root.SetObject();
    }

    if (!ApplyAppConfigToDom(cfg, &root, isRich)) return false;

    char* outJson = nullptr;
    size_t outLen = 0;
    if (!root.SerializeUtf8(&outJson, &outLen) || !outJson) return false;
    bool ok = WriteFileUtf8Atomic(path, outJson, outLen);
    HeapFree(GetProcessHeap(), 0, outJson);
    return ok;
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
        return false;
    }

    json::JsonValue root;
    if (!json::JsonValue::ParseUtf8(raw, len, &root) || root.type != json::JsonType::Object) {
        HeapFree(GetProcessHeap(), 0, raw);
        return false;
    }

    int schema = 4;
    ParseAppConfigFromDom(root, outCfg, &schema);

    bool hasRichSections = IsRichCrossVersionConfig(root);

    if (schema < 5 || std::fabs(outCfg->microGridUnitDip - 16.0) > 0.2) {
        wchar_t bakPath[MAX_PATH];
        std::swprintf(bakPath, MAX_PATH, L"%s\\config.v2.bak.json", dirPath);
        if (GetFileAttributesW(bakPath) == INVALID_FILE_ATTRIBUTES) {
            if (!WriteFileUtf8Atomic(bakPath, raw, len)) {
                HeapFree(GetProcessHeap(), 0, raw);
                return false;
            }
            if (outBackupCreated) *outBackupCreated = true;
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
