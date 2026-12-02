#include <winsock2.h>
#include <ws2tcpip.h>
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include "../src/tokens.h"
#include "../src/json_value.h"
#include "../src/config.h"
#include "../src/backup_store.h"
#include "../src/desktop_icons.h"
#include "../src/autostart.h"
#include "../src/hotkey_manager.h"
#include "../src/system_metrics.h"
#include "../src/dock_math.h"
#include "../src/orbit_wave_cpu.h"
#include "../src/updater.h"
#include "../src/appbar_helper.h"
#include "../src/window_identity.h"
#include "../src/lunar_calendar.h"
#include "../src/input_method.h"
#include "../src/topbar_hw.h"
#include "../src/window_enumerator.h"
#include "../src/dock_policy.h"
#include "../src/genie_overlay.h"
#include "../src/icon_label_formatter.h"
#include "../src/dpapi_helper.h"
#include "../src/desktop_items.h"
#include "../src/desktop_services.h"
#include "../src/magic_expr.h"
#include "../src/magic_validator.h"
#include "../src/magic_core.h"
#include "../src/local_api.h"
#include "../src/console_classifier.h"

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>

namespace {

int g_passed = 0;
int g_failed = 0;

void Check(const char* name, bool cond) noexcept {
    if (cond) {
        ++g_passed;
        std::printf("[PASS] %s\n", name);
    } else {
        ++g_failed;
        std::printf("[FAIL] %s\n", name);
    }
}

bool RunChildAndCapture(const wchar_t* exePath, const wchar_t* args,
                        double* outElapsedMs, DWORD* outExitCode,
                        char* outStdout, size_t maxStdout) noexcept {
    SECURITY_ATTRIBUTES sa{ sizeof(sa), nullptr, TRUE };
    HANDLE hRead = nullptr, hWrite = nullptr;
    if (!CreatePipe(&hRead, &hWrite, &sa, 0)) return false;
    SetHandleInformation(hRead, HANDLE_FLAG_INHERIT, 0);

    wchar_t cmd[2048];
    std::swprintf(cmd, _countof(cmd), L"\"%s\" %s", exePath, args);

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
    si.hStdOutput = hWrite;
    si.hStdError = hWrite;
    si.wShowWindow = SW_HIDE;

    LARGE_INTEGER freq{}, t0{}, t1{};
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t0);

    PROCESS_INFORMATION pi{};
    BOOL ok = CreateProcessW(nullptr, cmd, nullptr, nullptr, TRUE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi);
    CloseHandle(hWrite);
    if (!ok) {
        CloseHandle(hRead);
        return false;
    }

    size_t pos = 0;
    if (outStdout && maxStdout > 1) {
        DWORD got = 0;
        while (pos + 1 < maxStdout &&
               ReadFile(hRead, outStdout + pos, static_cast<DWORD>(maxStdout - 1 - pos), &got, nullptr) &&
               got > 0) {
            pos += got;
        }
        outStdout[pos] = '\0';
    }
    CloseHandle(hRead);

    WaitForSingleObject(pi.hProcess, 15000);
    QueryPerformanceCounter(&t1);

    DWORD ec = 999;
    GetExitCodeProcess(pi.hProcess, &ec);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);

    if (outExitCode) *outExitCode = ec;
    if (outElapsedMs) {
        *outElapsedMs = static_cast<double>(t1.QuadPart - t0.QuadPart) * 1000.0 / static_cast<double>(freq.QuadPart);
    }
    return true;
}

struct StressWorkerArg {
    int id;
    bool ok;
};

DWORD WINAPI CpuStressThread(LPVOID param) {
    auto* a = static_cast<StressWorkerArg*>(param);
    int w = (a->id % 2 == 0) ? 1280 : 1920;
    int h = (a->id % 2 == 0) ? 720 : 1080;
    uint32_t* buf = static_cast<uint32_t*>(_aligned_malloc(static_cast<size_t>(w) * h * 4, 32));
    if (!buf) { a->ok = false; return 1; }
    for (int f = 0; f < 3; ++f) {
        tao::wallpaper::RenderOrbitWaveCpuFrame(buf, w, h, 1.0f + f * 0.1f, 1.0f, 1.0f, 0.5f, 0.5f, false, false);
    }
    a->ok = (buf[0] & 0xFF000000u) == 0xFF000000u;
    _aligned_free(buf);
    return 0;
}

} // namespace

int main() {
    std::printf("=== TaoView v%s Native C++20 Automated Self-Tests ===\n", tao::tokens::kVersionA);

    // 1. Design System 2.0 Tokens
    Check("TaoTokens concentric corner radius & 16px modular grid invariants",
        tao::tokens::VerifyConcentricInvariants() &&
        tao::tokens::kRadiusFloat == 16.0f &&
        tao::tokens::kDockInnerIconScale == 0.56f &&
        tao::tokens::kDockInnerIconScale < tao::tokens::kDesktopInnerIconScale);

    // 2. Dock +-2 Neighbor Wave & Critically Damped Spring
    float f0 = tao::dock::ComputeDockWaveFactor(0.0f);
    float f1 = tao::dock::ComputeDockWaveFactor(1.0f);
    float f2 = tao::dock::ComputeDockWaveFactor(2.0f);
    float f3 = tao::dock::ComputeDockWaveFactor(3.0f);
    tao::dock::SpringState spr{};
    for (int i = 0; i < 60; ++i) spr.Step(1.25f, 1.0f / 60.0f);
    Check("Dock +-2 wave propagates across center + +-2 neighbors and hits 0 at +-3",
        std::fabs(f0 - 1.0f) < 1e-4f &&
        f1 > 0.45f && f1 < f0 &&
        f2 > 0.05f && f2 < f1 &&
        f3 == 0.0f &&
        std::fabs(spr.value - 1.25f) < 0.01f);

    // 3. OrbitWaveCpuRenderer 4K->1080p Cap, AVX2 vs SSE2 Parity, Performance (<16.6ms) & OLED Contrast
    int cw = 0, ch = 0;
    tao::wallpaper::ComputeCpuSurfaceSize(3840, 2160, &cw, &ch);
    Check("OrbitWaveCpuRenderer caps 4K surface at <= 1920x1080", cw == 1920 && ch == 1080);

    const int W = 1920, H = 1080;
    uint32_t* bufAvx = static_cast<uint32_t*>(_aligned_malloc(static_cast<size_t>(W) * H * 4, 32));
    uint32_t* bufSse = static_cast<uint32_t*>(_aligned_malloc(static_cast<size_t>(W) * H * 4, 32));

    tao::wallpaper::RenderOrbitWaveCpuFrame(bufAvx, W, H, 2.5f, 1.0f, 1.0f, 0.5f, 0.5f, false, false);
    LARGE_INTEGER freq{}, t0{}, t1{};
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t0);
    tao::wallpaper::RenderOrbitWaveCpuFrame(bufAvx, W, H, 2.6f, 1.0f, 1.0f, 0.5f, 0.5f, false, false);
    QueryPerformanceCounter(&t1);
    double frameMs = static_cast<double>(t1.QuadPart - t0.QuadPart) * 1000.0 / static_cast<double>(freq.QuadPart);

    tao::wallpaper::RenderOrbitWaveCpuFrame(bufSse, W, H, 2.6f, 1.0f, 1.0f, 0.5f, 0.5f, false, true);

    int maxDiff = 0;
    uint8_t minLum = 255, maxBlue = 0;
    for (int i = 0; i < W * H; i += 7) {
        uint32_t a = bufAvx[i], b = bufSse[i];
        int dr = std::abs(static_cast<int>((a >> 16) & 0xFF) - static_cast<int>((b >> 16) & 0xFF));
        int dg = std::abs(static_cast<int>((a >> 8) & 0xFF) - static_cast<int>((b >> 8) & 0xFF));
        int db = std::abs(static_cast<int>(a & 0xFF) - static_cast<int>(b & 0xFF));
        if (dr > maxDiff) maxDiff = dr;
        if (dg > maxDiff) maxDiff = dg;
        if (db > maxDiff) maxDiff = db;
        uint8_t cr = static_cast<uint8_t>((a >> 16) & 0xFF);
        uint8_t cg = static_cast<uint8_t>((a >> 8) & 0xFF);
        uint8_t cb = static_cast<uint8_t>(a & 0xFF);
        if (cb > maxBlue) maxBlue = cb;
        uint8_t mx = cr > cg ? (cr > cb ? cr : cb) : (cg > cb ? cg : cb);
        if (mx < minLum) minLum = mx;
    }
    _aligned_free(bufAvx);
    _aligned_free(bufSse);

    std::printf("  [Info] Native 1080p OrbitWave CPU frame: %.2f ms (AVX2=%d, maxDiff=%d, minLum=%u, maxBlue=%u)\n",
                frameMs, tao::wallpaper::IsAvx2Supported() ? 1 : 0, maxDiff, minLum, maxBlue);
    Check("OrbitWaveCpuRenderer renders 1080p <16.6ms with AVX2/SSE2 parity & OLED contrast",
        frameMs < 16.6 && maxDiff <= 3 && minLum <= 24 && maxBlue >= 170);

    // 3b. Multi-threaded CPU OrbitWave concurrency stress test (YT-P1-09)
    StressWorkerArg args[4]{ {0, false}, {1, false}, {2, false}, {3, false} };
    HANDLE threads[4]{};
    for (int i = 0; i < 4; ++i) threads[i] = CreateThread(nullptr, 0, CpuStressThread, &args[i], 0, nullptr);
    WaitForMultipleObjects(4, threads, TRUE, 15000);
    for (int i = 0; i < 4; ++i) CloseHandle(threads[i]);
    Check("OrbitWaveCpuRenderer 4-thread concurrent stress passes safely without race/UAF",
        args[0].ok && args[1].ok && args[2].ok && args[3].ok);

    // 4. Config 17.35 -> 16.0 Migration, >65KB preservation & section brace isolation (YT-P0-07, YT-P1-08)
    wchar_t tmpDir[MAX_PATH];
    GetTempPathW(_countof(tmpDir), tmpDir);
    std::wcscat(tmpDir, L"TaoViewNativeMigTest");
    CreateDirectoryW(tmpDir, nullptr);
    wchar_t cfgPath[MAX_PATH], bakPath[MAX_PATH];
    std::swprintf(cfgPath, _countof(cfgPath), L"%s\\config.json", tmpDir);
    std::swprintf(bakPath, _countof(bakPath), L"%s\\config.v2.bak.json", tmpDir);
    DeleteFileW(bakPath);
    {
        // Widgets omits Enabled; Wallpaper sets Enabled=false -> section scope must keep widgetsEnabled=true!
        // Also pad >70KB inside PinnedApps to verify dynamic >64KB read preserves user data!
        size_t bigCap = 80000;
        char* bigJson = static_cast<char*>(std::malloc(bigCap));
        int off = std::snprintf(bigJson, bigCap,
            "{\n"
            "  \"SchemaVersion\": 4,\n"
            "  \"Dock\": { \"Enabled\": true, \"MagnificationScale\": 1.25 },\n"
            "  \"Widgets\": { \"Cards\": [{\"Enabled\": false}] },\n"
            "  \"Wallpaper\": { \"Enabled\": false, \"Preset\": \"orbit-wave\" },\n"
            "  \"DesktopZones\": { \"MicroGridUnitDip\": 17.35, \"FluidOrbCol\": 10, \"FluidOrbRow\": 0, \"FluidOrbSpanCols\": 8, \"FluidOrbSpanRows\": 8 },\n"
            "  \"PinnedApps\": \"");
        while (off < 72000) bigJson[off++] = 'A';
        off += std::snprintf(bigJson + off, bigCap - off, "\"\n}\n");

        HANDLE h = CreateFileW(cfgPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        DWORD wr = 0;
        WriteFile(h, bigJson, static_cast<DWORD>(off), &wr, nullptr);
        CloseHandle(h);
        std::free(bigJson);
    }
    tao::AppConfig migCfg{};
    bool bakCreated = false;
    bool migOk = tao::MigrateLegacyJsonInDir(tmpDir, &migCfg, &bakCreated);
    Check("Config migration preserves >65KB JSON, isolates sections, creates v2 backup & converts 17.35->16.0",
        migOk && bakCreated &&
        GetFileAttributesW(bakPath) != INVALID_FILE_ATTRIBUTES &&
        migCfg.schemaVersion == 5 &&
        migCfg.widgetsEnabled && !migCfg.wallpaperEnabled &&
        std::fabs(migCfg.microGridUnitDip - 16.0) < 1e-6 &&
        migCfg.fluidOrbCol == 11 &&
        migCfg.fluidOrbSpanCols == 9 &&
        migCfg.fluidOrbSpanRows == 9);
    DeleteFileW(cfgPath);
    DeleteFileW(bakPath);
    RemoveDirectoryW(tmpDir);

    // 5. Updater SemVer (including numeric prerelease beta.10 > beta.2), URL Allowlist, Prerelease & BCrypt SHA-256
    char hex65[65]{};
    const uint8_t abc[] = { 'a', 'b', 'c' };
    bool shaOk = tao::updater::ComputeBufferSha256Hex(abc, 3, hex65);
    tao::updater::ReleaseInfo rel{};
    bool relOk = tao::updater::ParseLatestReleaseJson(
        "{\"tag_name\":\"v3.1.0\",\"draft\":false,\"prerelease\":false,\"assets\":["
        "{\"browser_download_url\":\"https://github.com/HX-YT/MagicView/releases/download/v3.1.0/TaoView-Setup-3.1.0-win-x64.exe.sig\"},"
        "{\"browser_download_url\":\"https://github.com/HX-YT/MagicView/releases/download/v3.1.0/TaoView-Setup-3.1.0-win-x64.exe\"}]}",
        &rel);
    tao::updater::ReleaseInfo relPre{};
    bool preSkipped = !tao::updater::ParseLatestReleaseJson(
        "{\"tag_name\":\"v3.2.0-rc.1\",\"draft\":false,\"prerelease\":true,\"assets\":[{\"browser_download_url\":\"https://github.com/HX-YT/MagicView/releases/download/v3.2.0-rc.1/TaoView-Setup-3.2.0-win-x64.exe\"}]}",
        &relPre);
    Check("Updater SemVer (numeric beta.10 > beta.2), prerelease skip, strict .exe match & BCrypt SHA-256 pass",
        tao::updater::CompareSemVer("v3.1.0", "3.0.1") > 0 &&
        tao::updater::CompareSemVer("3.0.1-beta.10", "3.0.1-beta.2") > 0 &&
        tao::updater::CompareSemVer("3.0.1-beta.1", "3.0.1") < 0 &&
        tao::updater::IsTrustedDownloadUrl(L"https://github.com/HX-YT/MagicView/a.exe") &&
        !tao::updater::IsTrustedDownloadUrl(L"http://github.com/a.exe") &&
        !tao::updater::IsTrustedDownloadUrl(L"https://evil.example.com/a.exe") &&
        shaOk && std::strcmp(hex65, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad") == 0 &&
        relOk && std::strcmp(rel.tagVersion, "v3.1.0") == 0 &&
        std::wcsstr(rel.setupUrl, L".exe.sig") == nullptr &&
        preSkipped);

    // 6. End-to-End TaoView.exe --silent-run (quotes/backslash/empty arg) & --smoke-test Benchmarks
    wchar_t exeDir[MAX_PATH];
    GetModuleFileNameW(nullptr, exeDir, _countof(exeDir));
    wchar_t* slash = std::wcsrchr(exeDir, L'\\');
    if (slash) *(slash + 1) = L'\0';
    wchar_t taoExe[MAX_PATH];
    std::swprintf(taoExe, _countof(taoExe), L"%sTaoView.exe", exeDir);

    double silentMs = 0.0, silentEscMs = 0.0, smokeRunMs = 0.0;
    DWORD silentEc = 999, silentEscEc = 999, smokeEc = 999;
    char smokeOut[512]{};

    bool silentOk = RunChildAndCapture(taoExe, L"--silent-run cmd.exe /c exit 0", &silentMs, &silentEc, nullptr, 0);
    bool silentEscOk = RunChildAndCapture(taoExe, L"--silent-run cmd.exe /c \"\" \"a\\\"b\\\\\"", &silentEscMs, &silentEscEc, nullptr, 0);
    bool smokeOk = RunChildAndCapture(taoExe, L"--smoke-test", &smokeRunMs, &smokeEc, smokeOut, sizeof(smokeOut));

    WIN32_FILE_ATTRIBUTE_DATA fad{};
    GetFileAttributesExW(taoExe, GetFileExInfoStandard, &fad);
    double exeKb = static_cast<double>(fad.nFileSizeLow) / 1024.0;

    std::printf("  [Info] TaoView.exe size: %.1f KB | --silent-run wall time: %.2f ms (rc=%lu)\n",
                exeKb, silentMs, silentEc);
    std::printf("  [Info] --smoke-test output: %s", smokeOut[0] ? smokeOut : "(empty)\n");

    char verNeedle[64];
    std::snprintf(verNeedle, sizeof(verNeedle), "Version=%s", tao::tokens::kVersionA);
    Check("TaoView.exe --silent-run (basic & escaped quote/empty args) exits 0 cleanly",
        silentOk && silentEc == 0 && silentEscOk && silentEscEc == 0);
    Check("TaoView.exe --smoke-test initializes native DComp/D3D11 stack & exits 0",
        smokeOk && smokeEc == 0 && std::strstr(smokeOut, "SMOKE_OK") != nullptr &&
        std::strstr(smokeOut, verNeedle) != nullptr);

    // 7. Win32 AppBar ComputeTopBarClearance & HideNativeTaskbar config behavior
    {
        RECT mon{ 0, 0, 1920, 1080 };
        RECT work{ 0, 32, 1920, 1080 };
        RECT adj{};

        // Normal y=0 window shifted below 32px TopBar while preserving 600px height
        RECT w1{ 100, 0, 900, 600 };
        bool r1 = tao::topbar::ComputeTopBarClearance(w1, mon, work, 32, false, false, &adj);

        // Tall window clamped so bottom does not exceed workRect.bottom
        RECT adjTall{};
        RECT w2{ 100, 0, 1200, 1080 };
        bool r2 = tao::topbar::ComputeTopBarClearance(w2, mon, work, 32, false, false, &adjTall);

        // Fullscreen & secondary monitor windows left untouched
        RECT adjFs{}, adjSec{};
        RECT wSec{ -1200, 0, -200, 800 };
        bool rFs = tao::topbar::ComputeTopBarClearance(w1, mon, work, 32, false, true, &adjFs);
        bool rSec = tao::topbar::ComputeTopBarClearance(wSec, mon, work, 32, false, false, &adjSec);

        tao::AppConfig defCfg{};
        wchar_t cfgTestDir[MAX_PATH];
        GetTempPathW(_countof(cfgTestDir), cfgTestDir);
        std::wcscat(cfgTestDir, L"TaoViewNativeTaskbarCfg");
        CreateDirectoryW(cfgTestDir, nullptr);
        wchar_t tbCfgPath[MAX_PATH], tbBakPath[MAX_PATH];
        std::swprintf(tbCfgPath, _countof(tbCfgPath), L"%s\\config.json", cfgTestDir);
        std::swprintf(tbBakPath, _countof(tbBakPath), L"%s\\config.v2.bak.json", cfgTestDir);
        DeleteFileW(tbBakPath);
        const char* tbJson = "{\n  \"SchemaVersion\": 5,\n  \"Dock\": { \"HideNativeTaskbar\": false }\n}\n";
        HANDLE th = CreateFileW(tbCfgPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        DWORD twr = 0;
        WriteFile(th, tbJson, static_cast<DWORD>(std::strlen(tbJson)), &twr, nullptr);
        CloseHandle(th);
        tao::AppConfig parsedTbCfg{};
        bool tbBak = false;
        bool tbLoaded = tao::MigrateLegacyJsonInDir(cfgTestDir, &parsedTbCfg, &tbBak);
        DeleteFileW(tbCfgPath);
        DeleteFileW(tbBakPath);
        RemoveDirectoryW(cfgTestDir);

        Check("AppBar ComputeTopBarClearance shifts/clamps y=0 windows, yields fullscreen/2nd monitor, & HideNativeTaskbar defaults true / reads false",
            r1 && adj.top == 32 && adj.bottom == 632 &&
            r2 && adjTall.top == 32 && adjTall.bottom == 1080 &&
            !rFs && !rSec &&
            defCfg.hideNativeTaskbar && tbLoaded && !parsedTbCfg.hideNativeTaskbar);
    }

    // 8. M1: Exception-free RFC 8259 JsonValue DOM (UTF-8, \uXXXX + surrogate pair, round-trip & malformed rejection)
    {
        const char* sample = "\xEF\xBB\xBF{\"title\":\"TaoView \\u4E2D\\u6587 \\uD83D\\uDE80\",\"n\":42,\"f\":1.25,\"ok\":true,\"arr\":[1,false,null]}";
        tao::json::JsonValue parsed, reparsed;
        bool pOk = tao::json::JsonValue::Parse(sample, std::strlen(sample), &parsed);
        std::string pretty = parsed.SerializePretty(2);
        bool rOk = tao::json::JsonValue::Parse(pretty.data(), pretty.size(), &reparsed);
        std::string titleUtf8;
        int nVal = 0;
        double fVal = 0.0;
        bool bVal = false;
        tao::json::JsonValue bad;
        bool badTrailing = tao::json::JsonValue::Parse("{\"a\":1} trailing", 16, &bad);
        bool badLeadingZero = tao::json::JsonValue::Parse("{\"a\":01}", 8, &bad);
        bool badControl = tao::json::JsonValue::Parse("{\"a\":\"\n\"}", 8, &bad);
        Check("JsonValue parses BOM, UTF-8/surrogates, round-trips pretty & rejects malformed JSON",
            pOk && rOk &&
            reparsed.Find("title") && reparsed.Find("title")->TryGetUtf8(&titleUtf8) &&
            titleUtf8 == "TaoView \xE4\xB8\xAD\xE6\x96\x87 \xF0\x9F\x9A\x80" &&
            reparsed.Find("n") && reparsed.Find("n")->TryGetInt(&nVal) && nVal == 42 &&
            reparsed.Find("f") && reparsed.Find("f")->TryGetDouble(&fVal) && std::fabs(fVal - 1.25) < 1e-9 &&
            reparsed.Find("ok") && reparsed.Find("ok")->TryGetBool(&bVal) && bVal &&
            reparsed.Find("arr") && reparsed.Find("arr")->IsArray() && reparsed.Find("arr")->arrVal.size() == 3 &&
            !badTrailing && !badLeadingZero && !badControl);
    }

    // 9. M1: Lossless full v2.4.2 config.json round-trip preserves PinnedApps, MagicWidget cards, IconGridPositions & NotesSync
    {
        wchar_t lossDir[MAX_PATH];
        GetTempPathW(_countof(lossDir), lossDir);
        std::wcscat(lossDir, L"TaoViewNativeLosslessCfg");
        CreateDirectoryW(lossDir, nullptr);
        wchar_t lossCfgPath[MAX_PATH];
        std::swprintf(lossCfgPath, _countof(lossCfgPath), L"%s\\config.json", lossDir);
        const char* richV242 =
            "{\n"
            "  \"SchemaVersion\": 5,\n"
            "  \"General\": { \"AutoStart\": true, \"HideNativeTaskbar\": true, \"GlassOpacity\": 0.80 },\n"
            "  \"Dock\": { \"Enabled\": true, \"PinnedApps\": [ { \"Id\": \"pin-edge\", \"Name\": \"Edge\" } ] },\n"
            "  \"Widgets\": { \"Enabled\": true, \"Cards\": [ { \"Id\": \"card-magic-1\", \"Type\": 99, \"MagicWidgetId\": \"abc123\", \"Enabled\": true } ] },\n"
            "  \"DesktopZones\": { \"MicroGridUnitDip\": 16.0, \"IconGridPositions\": { \"C:\\\\Desk\\\\a.lnk\": { \"PageId\": 0, \"Col\": 2, \"Row\": 4 } } },\n"
            "  \"NotesSync\": { \"Enabled\": true, \"Repository\": \"user/notes\", \"EncryptedTokenBase64\": \"AQAAANCMnd8\" }\n"
            "}\n";
        HANDLE fh = CreateFileW(lossCfgPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        DWORD wr = 0;
        WriteFile(fh, richV242, static_cast<DWORD>(std::strlen(richV242)), &wr, nullptr);
        CloseHandle(fh);

        tao::AppConfig cfg{};
        bool loadedOk = tao::LoadOrMigrateConfig(&cfg, lossDir);
        cfg.wallpaperSpeed = 1.6f;
        cfg.topBarHeight = 36;
        bool savedOk = tao::SaveConfig(cfg, lossDir);

        tao::json::JsonValue afterDoc;
        bool notFound = false;
        bool readAfter = tao::json::ReadJsonFile(lossCfgPath, &afterDoc, &notFound);

        const auto* dk = afterDoc.Find("Dock");
        const auto* pins = dk ? dk->Find("PinnedApps") : nullptr;
        const auto* wg = afterDoc.Find("Widgets");
        const auto* cards = wg ? wg->Find("Cards") : nullptr;
        const auto* dz = afterDoc.Find("DesktopZones");
        const auto* pos = dz ? dz->Find("IconGridPositions") : nullptr;
        const auto* ns = afterDoc.Find("NotesSync");
        const auto* tok = ns ? ns->Find("EncryptedTokenBase64") : nullptr;
        const auto* tb = afterDoc.Find("TopBar");
        int tbH = 0;
        if (tb && tb->Find("Height")) tb->Find("Height")->TryGetInt(&tbH);

        DeleteFileW(lossCfgPath);
        RemoveDirectoryW(lossDir);

        Check("SaveConfig losslessly preserves PinnedApps, MagicWidget Cards, IconGridPositions & NotesSync token",
            loadedOk && cfg.autoStart && std::fabs(cfg.glassOpacity - 0.80) < 1e-4 &&
            savedOk && readAfter && tbH == 36 &&
            pins && pins->IsArray() && pins->arrVal.size() == 1 &&
            cards && cards->IsArray() && cards->arrVal.size() == 1 &&
            pos && pos->IsObject() && pos->Find("C:\\Desk\\a.lnk") != nullptr &&
            tok && tok->IsString() && tok->strVal == "AQAAANCMnd8");
    }

    // 10. M1: BackupStateStore round-trip
    {
        wchar_t bakTestPath[MAX_PATH];
        GetTempPathW(_countof(bakTestPath), bakTestPath);
        std::wcscat(bakTestPath, L"taoview_native_backup_test.json");
        DeleteFileW(bakTestPath);

        tao::BackupState inSt{};
        inSt.hasOriginalTaskbarAutoHide = true;
        inSt.originalTaskbarAutoHide = false;
        inSt.hasOriginalDesktopIconsVisible = true;
        inSt.originalDesktopIconsVisible = true;

        bool saved = tao::SaveBackupState(bakTestPath, inSt);
        tao::BackupState outSt{};
        bool loaded = tao::LoadBackupState(bakTestPath, &outSt);
        DeleteFileW(bakTestPath);

        Check("BackupStateStore persists & reloads OriginalTaskbarAutoHide and OriginalDesktopIconsVisible",
            saved && loaded &&
            outSt.hasOriginalTaskbarAutoHide && !outSt.originalTaskbarAutoHide &&
            outSt.hasOriginalDesktopIconsVisible && outSt.originalDesktopIconsVisible);
    }

    // 11. M1: GlobalHotkeyManager ParseHotkeyChord valid & invalid chords
    {
        UINT m1 = 0, v1 = 0, m2 = 0, v2 = 0, m3 = 0, v3 = 0, mb = 0, vb = 0;
        bool c1 = tao::ParseHotkeyChord(L"Ctrl+Alt+S", &m1, &v1);
        bool c2 = tao::ParseHotkeyChord(L"Win+Shift+F1", &m2, &v2);
        bool c3 = tao::ParseHotkeyChord(L"Alt+Left", &m3, &v3);
        bool b1 = tao::ParseHotkeyChord(L"", &mb, &vb);
        bool b2 = tao::ParseHotkeyChord(L"K", &mb, &vb);
        bool b3 = tao::ParseHotkeyChord(L"Ctrl+NotAKey", &mb, &vb);
        bool b4 = tao::ParseHotkeyChord(L"Ctrl+A+B", &mb, &vb);
        Check("ParseHotkeyChord parses Ctrl+Alt+S / Win+Shift+F1 / Alt+Left and rejects invalid chords",
            c1 && m1 == (MOD_CONTROL | MOD_ALT | MOD_NOREPEAT) && v1 == 'S' &&
            c2 && m2 == (MOD_WIN | MOD_SHIFT | MOD_NOREPEAT) && v2 == VK_F1 &&
            c3 && m3 == (MOD_ALT | MOD_NOREPEAT) && v3 == VK_LEFT &&
            !b1 && !b2 && !b3 && !b4);
    }

    // 12. M1: SystemMetricsCollector live probe
    {
        tao::SystemMetricsCollector metrics;
        auto s1 = metrics.Sample();
        Sleep(40);
        auto s2 = metrics.Sample();
        std::printf("  [Info] Live SystemMetrics: CPU=%.1f%%, RAM=%.1f/%.1f GB (%.0f%%), SSD=%.1f/%.1f GB (%.0f%%)\n",
                    s2.cpuPercent, s2.ramUsedGb, s2.ramTotalGb, s2.ramPercent,
                    s2.ssdUsedGb, s2.ssdTotalGb, s2.ssdPercent);
        Check("SystemMetricsCollector live probe returns valid RAM/SSD/CPU bounds",
            s1.ramTotalGb > 0.5 && s2.ramTotalGb > 0.5 &&
            s2.ssdTotalGb > 1.0 &&
            s2.cpuPercent >= 0.0 && s2.cpuPercent <= 100.0 &&
            s2.ramPercent >= 0.0 && s2.ramPercent <= 100.0 &&
            s2.ssdPercent >= 0.0 && s2.ssdPercent <= 100.0);
    }

    // 13. M2: WindowIdentityHelper standalone Edge PWA vs normal browser isolation
    {
        const wchar_t* edgeExe = L"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
        tao::shell::PinnedAppSpec edgePin{};
        edgePin.id = L"pin-edge";
        edgePin.name = L"Microsoft Edge";
        edgePin.executablePath = edgeExe;
        edgePin.kind = 0;

        auto museId = tao::shell::ClassifyIdentity(
            L"msedge", edgeExe, L"muse.ai-B8452CE7_e417885h3ma38!App", nullptr, nullptr, nullptr);
        tao::shell::WindowIdentityProbe museWin{};
        museWin.processName = L"msedge";
        museWin.executablePath = edgeExe;
        museWin.appUserModelId = museId.appUserModelId;
        museWin.isStandaloneApp = museId.isStandaloneApp;
        museWin.appGroupKey = museId.appGroupKey;

        auto normId = tao::shell::ClassifyIdentity(
            L"msedge", edgeExe, L"MSEdge", L"\"msedge.exe\" --profile-directory=Default", nullptr, L"Edge");
        tao::shell::WindowIdentityProbe normWin{};
        normWin.processName = L"msedge";
        normWin.executablePath = edgeExe;
        normWin.appUserModelId = normId.appUserModelId;
        normWin.relaunchCommand = normId.relaunchCommand;
        normWin.isStandaloneApp = normId.isStandaloneApp;
        normWin.appGroupKey = normId.appGroupKey;

        auto classicId = tao::shell::ClassifyIdentity(
            L"msedge", edgeExe, L"MSEdge._crx_abcdef123456",
            L"\"msedge_proxy.exe\" --app-id=abcdef123456", nullptr, L"MyWebApp");

        Check("M2 WindowIdentity isolates MSIX & --app-id Edge PWAs while normal Edge matches pin-edge",
            museId.isStandaloneApp &&
            museId.appGroupKey == L"aumid:muse.ai-B8452CE7_e417885h3ma38!App" &&
            !tao::shell::IsPinnedAppMatch(edgePin, museWin) &&
            !normId.isStandaloneApp &&
            tao::shell::IsPinnedAppMatch(edgePin, normWin) &&
            classicId.isStandaloneApp &&
            tao::shell::ExtractChromiumAppId(L"--profile=1 --app-id=\"xyz999\"") == L"xyz999");
    }

    // 14. M2: LunarCalendar accuracy & TopBar hardware virtual adapter filtering
    {
        auto ld2026Spring = tao::lunar::SolarToLunar(2026, 2, 17); // 2026-02-17 = 丙午马年 正月初一
        auto fullStr = tao::lunar::GetFullLunarString(2026, 2, 17);
        auto shortStr = tao::lunar::GetShortLunarDay(2026, 2, 17);
        bool v1 = tao::hw::IsVirtualOrTunnelAdapterName(L"vEthernet (WSL)", L"Hyper-V Virtual Ethernet");
        bool v2 = tao::hw::IsVirtualOrTunnelAdapterName(L"Clash", L"Wintun Userspace Tunnel");
        bool p1 = !tao::hw::IsVirtualOrTunnelAdapterName(L"WLAN", L"Intel(R) Wi-Fi 6E AX211 160MHz");
        auto imeSnap = tao::ime::QuerySnapshot(nullptr);
        Check("M2 LunarCalendar (2026 Spring Festival), virtual NIC filter & live TSF/HKL IME query",
            ld2026Spring.valid && ld2026Spring.year == 2026 && ld2026Spring.month == 1 && ld2026Spring.day == 1 &&
            fullStr.find(L"丙午马年") != std::wstring::npos &&
            shortStr == L"正月" &&
            v1 && v2 && p1 && !imeSnap.activeBadge.empty());
    }

    // 15. M3: DockActivationPolicy (tray-resident guard, multi-window cycle) & v2.4.7 Recycle Bin confirm formatting
    {
        tao::shell::PinnedAppSpec wxPin{};
        wxPin.name = L"微信";
        wxPin.executablePath = L"C:\\Program Files\\Tencent\\Weixin\\Weixin.exe";
        wxPin.kind = 0;

        bool wxTray = tao::dock::IsTrayResidentSingleInstanceApp(wxPin);
        bool wxNoDup = !tao::dock::ShouldFallbackLaunchWhenProcessRunning(wxPin, false, false);
        bool wxMatchAlias = tao::dock::MatchesRunningProcess(wxPin, L"wechat", nullptr);

        std::vector<tao::dock::EnumeratedWindow> multi(2);
        multi[0].hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(0x1001));
        multi[0].isActive = true;
        multi[1].hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(0x1002));
        multi[1].isMinimized = true;
        auto actCycle = tao::dock::ChooseMultiWindowAction(multi, multi[0].hwnd);

        tao::dock::RecycleBinInfo rbSample{ true, 12, 5LL * 1024 * 1024 };
        auto confirmMsg = tao::dock::BuildEmptyRecycleBinConfirmMessage(rbSample);
        auto rbLive = tao::dock::QueryRecycleBin();

        Check("M3 DockActivationPolicy protects Weixin/WeChat, cycles multi-windows & formats v2.4.7 Recycle Bin confirm",
            wxTray && wxNoDup && wxMatchAlias &&
            actCycle.kind == tao::dock::DockWindowGroupActionKind::Restore &&
            actCycle.targetHwnd == multi[1].hwnd &&
            confirmMsg.find(L"12 个项目") != std::wstring::npos &&
            confirmMsg.find(L"5.0 MB") != std::wstring::npos &&
            rbLive.itemCount >= 0);
    }

    // 16. M3: Genie tight-union bounds & Bezier funnel mesh vertices
    {
        tao::genie::RectF winDip{ 200, 100, 800, 600 };
        tao::genie::RectF iconDip{ 580, 1010, 48, 48 };
        tao::genie::RectF monDip{ 0, 0, 1920, 1080 };
        auto tight = tao::genie::ComputeTightOverlayBounds(winDip, iconDip, monDip);
        std::vector<tao::genie::GenieVertex> verts;
        tao::genie::ComputeGenieMeshVertices({ 0, 0, 800, 600 }, { 380, 910, 48, 48 }, 10, 18, 0.5f, &verts);
        Check("M3 Genie ComputeTightOverlayBounds shrinks surface & Bezier mesh emits (cols+1)*(rows+1) vertices",
            tight.left >= 0.0f && tight.width < 1200.0f && tight.Bottom() <= 1080.0f &&
            verts.size() == 11 * 19);
    }

    // 17. M4: v2.4.5 IconLabelFormatter single-line '+' truncation (newlines, width overflow, surrogate-safe)
    {
        auto monoWidth = [](const std::wstring& s, void*) noexcept -> float {
            return static_cast<float>(s.size()) * 10.0f;
        };
        auto rShort = tao::desktop::FormatSingleLineLabel(L"Notes", 80.0f, monoWidth, nullptr);
        auto rWrap = tao::desktop::FormatSingleLineLabel(L"FirstLine\nSecondLine", 120.0f, monoWidth, nullptr);
        auto rOver = tao::desktop::FormatSingleLineLabel(L"VeryLongDesktopShortcutName", 80.0f, monoWidth, nullptr);
        auto rZero = tao::desktop::FormatSingleLineLabel(L"Any", 0.0f, monoWidth, nullptr);
        Check("M4 v2.4.5 IconLabelFormatter fits short text, drops extra lines with '+', truncates overflow with '+'",
            !rShort.isTruncated && rShort.displayText == L"Notes" &&
            rWrap.isTruncated && rWrap.displayText == L"FirstLine+" &&
            rOver.isTruncated && rOver.displayText.back() == L'+' && monoWidth(rOver.displayText, nullptr) <= 80.0f &&
            rZero.isTruncated && rZero.displayText == L"+");
    }

    // 18. M4: DPAPI CurrentUser protection & GitHubNotesSync SSRF/envelope round-trip
    {
        std::string enc = tao::sec::ProtectToBase64("ghp_test_secret_token_v3");
        std::string dec = tao::sec::UnprotectFromBase64(enc);

        std::string normOk;
        bool blkLocal = !tao::services::TryNormalizeCustomBaseUrl("https://localhost/api", &normOk);
        bool blkPriv = !tao::services::TryNormalizeCustomBaseUrl("https://192.168.1.10/api", &normOk);
        bool blkHttp = !tao::services::TryNormalizeCustomBaseUrl("http://gh-proxy.example.com", &normOk);
        bool allowPub = tao::services::TryNormalizeCustomBaseUrl("https://gh-proxy.example.com/", &normOk) &&
                        normOk == "https://gh-proxy.example.com";

        std::vector<tao::services::QuickNoteEntry> notes = {
            { "n1", "测试便签", "round-trip", "2026-12-01T00:00:00Z", "2026-12-01T00:00:00Z" }
        };
        std::string envJson = tao::services::SerializeNotesEnvelope(notes);
        std::vector<tao::services::QuickNoteEntry> outNotes;
        bool badJsonFail = !tao::services::TryDeserializeNotesEnvelope("{broken", &outNotes);
        bool badShapeFail = !tao::services::TryDeserializeNotesEnvelope("{\"unexpected\":1}", &outNotes);
        bool rtOk = tao::services::TryDeserializeNotesEnvelope(envJson, &outNotes) &&
                    outNotes.size() == 1 && outNotes[0].id == "n1" && outNotes[0].content == "round-trip";

        Check("M4 DPAPI token round-trip & GitHubNotesSync SSRF guard / fail-closed envelope",
            !enc.empty() && enc != "ghp_test_secret_token_v3" && dec == "ghp_test_secret_token_v3" &&
            blkLocal && blkPriv && blkHttp && allowPub && badJsonFail && badShapeFail && rtOk);
    }

    // 19. M5: MagicValidator (golden Pomodoro, duplicate key block, unknown field block, >16 children block, icon normalize, SSRF URL block)
    {
        const std::string golden =
            "{\"schemaVersion\":\"magic-widget-v1\",\"id\":\"ignored\",\"title\":\"番茄专注\",\"icon\":\"timer\","
            "\"sizePreset\":\"17x8\",\"state\":{\"pomo\":{\"type\":\"timer\",\"mode\":\"countdown\",\"durationSeconds\":1500},"
            "\"done\":{\"type\":\"number\",\"default\":0}},\"root\":{\"type\":\"vstack\",\"children\":["
            "{\"id\":\"btnToggle\",\"type\":\"button\",\"label\":{\"expr\":\"isRunning(state.pomo)?'暂停':'开始'\"},"
            "\"onClick\":[{\"op\":\"timerToggle\",\"target\":\"pomo\"}]}]}}";
        std::string wid = tao::magic::GenerateWidgetIdHex();
        auto vr = tao::magic::ValidateAndCompileManifest(golden, wid);
        bool hasClock = false;
        for (const auto& c : vr.plan.capabilities) if (c == "clock") hasClock = true;

        auto badDup = tao::magic::ValidateAndCompileManifest(
            "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"A\",\"title\":\"B\",\"root\":{\"type\":\"text\",\"text\":\"x\"}}", wid);
        auto badTop = tao::magic::ValidateAndCompileManifest(
            "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"A\",\"evil\":1,\"root\":{\"type\":\"text\",\"text\":\"x\"}}", wid);
        auto normIcon = tao::magic::ValidateAndCompileManifest(
            "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"A\",\"icon\":\"unknown_xyz\",\"root\":{\"type\":\"text\",\"text\":\"x\"}}", wid);

        std::string many = "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"Over\",\"root\":{\"type\":\"vstack\",\"children\":[";
        for (int i = 0; i < 17; ++i) { if (i) many += ","; many += "{\"type\":\"text\",\"text\":\"n\"}"; }
        many += "]}}";
        auto badMany = tao::magic::ValidateAndCompileManifest(many, wid);

        Check("M5 MagicValidator enforces schema, overwrites ID, derives clock, blocks dup keys/unknown fields/>16 children & normalizes icons",
            vr.outcome == tao::magic::MagicOutcome::Ok && vr.plan.widgetId == wid && hasClock &&
            badDup.outcome == tao::magic::MagicOutcome::Invalid &&
            badTop.outcome == tao::magic::MagicOutcome::Invalid &&
            badMany.outcome == tao::magic::MagicOutcome::Invalid &&
            normIcon.outcome == tao::magic::MagicOutcome::Ok && normIcon.plan.icon == "Sparkles" &&
            !tao::magic::TryValidatePublicHttpsUri("https://192.168.1.10/api") &&
            !tao::magic::TryValidatePublicHttpsUri("https://localhost/api") &&
            !tao::magic::TryValidatePublicHttpsUri("http://api.coingecko.com/ping") &&
            !tao::magic::TryValidatePublicHttpsUri("https://api.coingecko.com:8443/ping") &&
            tao::magic::TryValidatePublicHttpsUri("https://api.coingecko.com/api/v3/ping"));
    }

    // 20. M5: MagicExpressionEngine, Countdown auto-stop, SSRF IP guard, XXE-safe RSS, ProviderAdapters & Circuit Breaker + v2.4.2 Self-Heal
    {
        tao::magic::MagicStateBag st{};
        int64_t nowMs = 1795348800000LL;
        st.values["cups"] = tao::magic::MagicValue::MakeNumber(5.0);
        tao::magic::MagicTimerValue pomo{ tao::magic::MagicTimerMode::Countdown, 1500.0, 60.0, true, nowMs - 30000 };
        tao::magic::MagicTimerValue sw{ tao::magic::MagicTimerMode::Stopwatch, 0.0, 3665.0, false, 0 };
        st.values["pomo"] = tao::magic::MagicValue::MakeTimer(pomo);
        st.values["sw"] = tao::magic::MagicValue::MakeTimer(sw);
        tao::magic::MagicEvalContext ectx{ &st, nullptr, nowMs };

        tao::magic::MagicValue v1, v2, v3, v4, v5;
        std::string err5;
        bool e1 = tao::magic::EvaluateExpression("\"已喝 \" + state.cups + \" 杯\"", ectx, &v1, nullptr) && v1.sVal == "已喝 5 杯";
        bool e2 = tao::magic::EvaluateExpression("formatDuration(remaining(state.pomo))", ectx, &v2, nullptr) && v2.sVal == "23:30";
        bool e3 = tao::magic::EvaluateExpression("formatDuration(elapsed(state.sw))", ectx, &v3, nullptr) && v3.sVal == "1:01:05";
        bool e4 = tao::magic::EvaluateExpression("formatNumber(94520.5, 2)", ectx, &v4, nullptr) && v4.sVal == "94,520.50";
        bool e5 = !tao::magic::EvaluateExpression("10 / 0", ectx, &v5, &err5) && err5.find("0") != std::string::npos;

        bool stopped = tao::magic::AdvanceCountdownCompletions(&st, nowMs + 1500000LL) &&
                       !st.values["pomo"].timerVal.isRunning;

        bool ipGuard = !tao::magic::IsPublicGlobalUnicastIp("127.0.0.1") &&
                       !tao::magic::IsPublicGlobalUnicastIp("10.0.0.1") &&
                       !tao::magic::IsPublicGlobalUnicastIp("172.16.5.1") &&
                       !tao::magic::IsPublicGlobalUnicastIp("192.168.1.10") &&
                       !tao::magic::IsPublicGlobalUnicastIp("169.254.169.254") &&
                       !tao::magic::IsPublicGlobalUnicastIp("100.64.0.1") &&
                       !tao::magic::IsPublicGlobalUnicastIp("::1") &&
                       !tao::magic::IsPublicGlobalUnicastIp("fc00::1") &&
                       !tao::magic::IsPublicGlobalUnicastIp("::ffff:192.168.1.1") &&
                       tao::magic::IsPublicGlobalUnicastIp("140.82.121.6");

        std::vector<tao::magic::FeedItem> items;
        bool xxeBlocked = !tao::magic::ParseRssOrAtomSafe("<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><rss/>", &items);
        bool rssOk = tao::magic::ParseRssOrAtomSafe("<rss><channel><item><title>TaoView v3</title><link>https://example.com</link></item></channel></rss>", &items) &&
                     items.size() == 1 && items[0].title == "TaoView v3";

        auto decAgy = tao::magic::ExtractCandidateJson(tao::magic::MagicProvider::Agy,
            "{\"response\":\"junk\",\"structured_output\":{\"manifestJson\":\"{\\\"schemaVersion\\\":\\\"magic-widget-v1\\\",\\\"title\\\":\\\"OK\\\"}\"}}");
        auto decFence = tao::magic::ExtractCandidateJson(tao::magic::MagicProvider::Kimi,
            "```json\n{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"Fenced\"}\n```");
        auto decUnsup = tao::magic::ExtractCandidateJson(tao::magic::MagicProvider::Kimi, "{\"unsupported\":true}");

        // Circuit breaker + v2.4.2 orphan DesktopCardConfig self-heal
        wchar_t magicTmp[MAX_PATH];
        GetTempPathW(_countof(magicTmp), magicTmp);
        std::wcscat(magicTmp, L"TaoViewMagicSelfTest");
        CreateDirectoryW(magicTmp, nullptr);
        tao::magic::MagicWidgetService msvc;
        msvc.Initialize(magicTmp);
        std::string instWid;
        auto instOc = msvc.InstallManifest(
            "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"熔断测试\",\"icon\":\"timer\",\"sizePreset\":\"8x8\",\"root\":{\"type\":\"text\",\"text\":\"ok\"}}",
            &instWid);
        msvc.ReportRenderFault(instWid, "fault1", 1000);
        bool deg1 = msvc.FindById(instWid) && msvc.FindById(instWid)->health == tao::magic::MagicHealth::Degraded;
        msvc.ReportRenderFault(instWid, "fault2", 2000);
        msvc.ReportRenderFault(instWid, "fault3", 3000);
        bool trip3 = msvc.FindById(instWid) && msvc.FindById(instWid)->health == tao::magic::MagicHealth::Tripped;
        bool recov = msvc.RetryIfTripped(instWid) && !msvc.RetryIfTripped(instWid) &&
                     msvc.FindById(instWid)->health == tao::magic::MagicHealth::Healthy;
        int healed = msvc.SelfHealOrphanDesktopCards(magicTmp);

        // Regression: RemoveWidget must prune DesktopCardConfig from config.json, and TickCountdowns must tick running timers
        std::string timerWid;
        auto timerOc = msvc.InstallManifest(
            "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"番茄测试\",\"icon\":\"timer\",\"sizePreset\":\"8x8\","
            "\"state\":{\"pomo\":{\"type\":\"timer\",\"mode\":\"countdown\",\"durationSeconds\":60}},"
            "\"root\":{\"id\":\"btn\",\"type\":\"button\",\"label\":\"Start\",\"onClick\":[{\"op\":\"timerToggle\",\"target\":\"pomo\"}]}}",
            &timerWid);
        bool tickIdle = !msvc.TickCountdowns(5000);
        bool startedTimer = msvc.DispatchWidgetClick(timerWid, "btn", 5000);
        bool tickRunning = msvc.TickCountdowns(6000);
        tao::magic::MagicRenderNode snapTree{};
        std::string snapAccent;
        tao::magic::MagicHealth snapHealth = tao::magic::MagicHealth::Tripped;
        bool snapOkBefore = msvc.TryBuildRenderSnapshot(instWid, 6000, &snapTree, &snapAccent, &snapHealth) &&
                            snapHealth == tao::magic::MagicHealth::Healthy;
        msvc.RemoveWidget(instWid);
        bool snapGoneAfter = !msvc.TryBuildRenderSnapshot(instWid, 6000, &snapTree, &snapAccent, &snapHealth);
        tao::json::JsonValue afterCfg;
        bool cfgNf = false;
        bool prunedCard = false;
        if (tao::json::ReadJsonFile((std::wstring(magicTmp) + L"\\config.json").c_str(), &afterCfg, &cfgNf)) {
            const auto* wg = afterCfg.Find("Widgets");
            const auto* cards = wg ? wg->Find("Cards") : nullptr;
            prunedCard = (cards && cards->IsArray() && cards->arrVal.empty());
        }
        msvc.RemoveWidget(timerWid);
        DeleteFileW((std::wstring(magicTmp) + L"\\config.json").c_str());
        RemoveDirectoryW((std::wstring(magicTmp) + L"\\magic-widgets").c_str());
        RemoveDirectoryW(magicTmp);

        Check("M5 MagicExpressionEngine, SSRF IP guard, XXE-safe RSS, ProviderAdapters, CircuitBreaker, prune & ticking timer",
            e1 && e2 && e3 && e4 && e5 && stopped && ipGuard && xxeBlocked && rssOk &&
            decAgy.ok && decAgy.candidateJson.find("\"OK\"") != std::string::npos &&
            decFence.ok && !decUnsup.ok && decUnsup.isUnsupported &&
            instOc == tao::magic::MagicOutcome::Ok && deg1 && trip3 && recov && healed >= 1 &&
            timerOc == tao::magic::MagicOutcome::Ok && tickIdle && startedTimer && tickRunning &&
            snapOkBefore && snapGoneAfter && prunedCard);
    }

    // 21. M5: Loopback LocalApiServer live HTTP security gates (Origin 403, Host 403, Bearer 401, /health 200, /api/v1/surfaces 200)
    {
        WSADATA wsa{};
        WSAStartup(MAKEWORD(2, 2), &wsa);

        wchar_t apiDir[MAX_PATH];
        GetTempPathW(_countof(apiDir), apiDir);
        std::wcscat(apiDir, L"TaoViewApiTest");
        CreateDirectoryW(apiDir, nullptr);

        tao::magic::MagicWidgetService apiMagic;
        apiMagic.Initialize(apiDir);
        std::string apiWid;
        apiMagic.InstallManifest(
            "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"API测试\",\"icon\":\"coffee\",\"sizePreset\":\"8x8\","
            "\"state\":{\"cups\":{\"type\":\"number\",\"default\":0}},"
            "\"root\":{\"type\":\"text\",\"text\":{\"expr\":\"state.cups\"}}}",
            &apiWid);
        tao::api::LocalApiServer srv;
        bool started = srv.Start(apiDir, 29770, &apiMagic);
        int port = srv.Status().port;
        std::string token = srv.GetToken();

        auto httpReq = [&](const std::string& rawReq) -> int {
            SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
            if (s == INVALID_SOCKET) return -1;
            sockaddr_in addr{};
            addr.sin_family = AF_INET;
            addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
            addr.sin_port = htons(static_cast<u_short>(port));
            if (connect(s, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0) {
                closesocket(s);
                return -1;
            }
            send(s, rawReq.data(), static_cast<int>(rawReq.size()), 0);
            char resp[512]{};
            int n = recv(s, resp, sizeof(resp) - 1, 0);
            closesocket(s);
            if (n < 12) return -1;
            return std::atoi(resp + 9);
        };

        char hbuf[64];
        std::snprintf(hbuf, sizeof(hbuf), "127.0.0.1:%d", port);
        int stHealth = started ? httpReq(std::string("GET /health HTTP/1.1\r\nHost: ") + hbuf + "\r\n\r\n") : -1;
        int stOrigin = started ? httpReq(std::string("GET /api/v1/surfaces HTTP/1.1\r\nHost: ") + hbuf + "\r\nOrigin: https://evil.com\r\nAuthorization: Bearer " + token + "\r\n\r\n") : -1;
        int stHost   = started ? httpReq(std::string("GET /api/v1/surfaces HTTP/1.1\r\nHost: evil.com:") + std::to_string(port) + "\r\nAuthorization: Bearer " + token + "\r\n\r\n") : -1;
        int stNoAuth = started ? httpReq(std::string("GET /api/v1/surfaces HTTP/1.1\r\nHost: ") + hbuf + "\r\n\r\n") : -1;
        int stAuthed = started ? httpReq(std::string("GET /api/v1/surfaces HTTP/1.1\r\nHost: ") + hbuf + "\r\nAuthorization: Bearer " + token + "\r\n\r\n") : -1;
        int stList   = started ? httpReq(std::string("GET /api/v1/magic/widgets HTTP/1.1\r\nHost: ") + hbuf + "\r\nAuthorization: Bearer " + token + "\r\n\r\n") : -1;
        const std::string patchBody = "{\"cups\":7}";
        int stPatch  = (started && !apiWid.empty()) ? httpReq(
            std::string("POST /api/v1/magic/widgets/") + apiWid + "/state HTTP/1.1\r\nHost: " + hbuf +
            "\r\nAuthorization: Bearer " + token +
            "\r\nContent-Type: application/json\r\nContent-Length: " + std::to_string(patchBody.size()) +
            "\r\n\r\n" + patchBody) : -1;
        bool stateUpdated = !apiWid.empty() && apiMagic.FindById(apiWid) &&
                            apiMagic.FindById(apiWid)->state.values["cups"].nVal == 7.0;

        srv.Stop();
        if (!apiWid.empty()) apiMagic.RemoveWidget(apiWid);
        DeleteFileW((std::wstring(apiDir) + L"\\api-token").c_str());
        DeleteFileW((std::wstring(apiDir) + L"\\api-endpoint.json").c_str());
        RemoveDirectoryW((std::wstring(apiDir) + L"\\magic-widgets").c_str());
        RemoveDirectoryW(apiDir);
        WSACleanup();
        Check("M5 LocalApiServer enforces 127.0.0.1 bind, /health 200, Origin 403, Host 403, Bearer 401/200 & widget list/state POST",
            started && token.size() == 64 &&
            stHealth == 200 && stOrigin == 403 && stHost == 403 && stNoAuth == 401 && stAuthed == 200 &&
            stList == 200 && stPatch == 200 && stateUpdated);
    }

    // 22. M6: ConsoleOriginClassifier preserves user terminals & silences scheduled-task/service/script consoles
    {
        auto vUserWt = tao::console::ClassifyConsoleOrigin(L"wt.exe", L"explorer.exe", L"", L"wt.exe");
        auto vUserCmd = tao::console::ClassifyConsoleOrigin(L"cmd.exe", L"explorer.exe", L"", L"cmd.exe");
        auto vSvcPs = tao::console::ClassifyConsoleOrigin(L"powershell.exe", L"svchost.exe", L"", L"powershell -File sync.ps1");
        auto vAgentPy = tao::console::ClassifyConsoleOrigin(L"python.exe", L"codex.exe", L"", L"python worker.py");
        std::vector<std::wstring> wl = { L"my-debug-tool" };
        auto vWl = tao::console::ClassifyConsoleOrigin(L"cmd.exe", L"svchost.exe", L"", L"cmd /c my-debug-tool.bat", &wl);

        Check("M6 ConsoleOriginClassifier preserves user terminals & whitelist, silences svchost/agent script consoles",
            vUserWt == tao::console::ConsoleOriginVerdict::AllowUserInteractive &&
            vUserCmd == tao::console::ConsoleOriginVerdict::AllowUserInteractive &&
            vSvcPs == tao::console::ConsoleOriginVerdict::SilenceBackground &&
            vAgentPy == tao::console::ConsoleOriginVerdict::SilenceBackground &&
            vWl == tao::console::ConsoleOriginVerdict::AllowUserInteractive);
    }

    // 23. M7: Performance Gate Verification (Binary < 2 MB, Cold Startup < 300 ms, Trimmed WS < 40 MB)
    {
        double smokeStartupMs = 9999.0;
        size_t smokeWsBytes = 999999999;
        if (const char* p = std::strstr(smokeOut, "StartupMs=")) smokeStartupMs = std::atof(p + 10);
        if (const char* p = std::strstr(smokeOut, "WorkingSetBytes=")) smokeWsBytes = static_cast<size_t>(std::strtoull(p + 16, nullptr, 10));
        double wsMb = static_cast<double>(smokeWsBytes) / (1024.0 * 1024.0);
        std::printf("  [PerfGate] ExeSize=%.1f KB (<2048 KB) | Startup=%.2f ms (<300 ms) | WorkingSet=%.2f MB (<40 MB)\n",
                    exeKb, smokeStartupMs, wsMb);
        Check("M7 Performance targets met (<2MB exe, <300ms cold start, <40MB working set)",
            exeKb < 2048.0 && smokeStartupMs < 300.0 && wsMb < 40.0);
    }

    // 24. v3.3.0 Parity: Expanded TopBar/Dock/DesktopZones/Genie config, 11 card toggles & LocalNotes round-trip
    {
        wchar_t parityTmp[MAX_PATH]{};
        wchar_t testDir[MAX_PATH]{};
        GetTempPathW(MAX_PATH, parityTmp);
        std::swprintf(testDir, MAX_PATH, L"%sTaoViewParity33Test_%lu", parityTmp, GetCurrentProcessId());
        CreateDirectoryW(testDir, nullptr);

        tao::AppConfig c1{};
        tao::InitDefaultConfig(&c1);
        c1.topBarShowActiveWindow = false;
        c1.topBarClock24Hour = false;
        c1.topBarClockShowSeconds = true;
        c1.topBarShowBluetooth = false;
        c1.dockShowRunningDot = false;
        c1.dockShowSystemShortcuts = false;
        c1.desktopZonesLocked = true;
        c1.desktopZoneIconSize = 42;
        c1.genieMinimizeMs = 460;
        c1.genieRestoreMs = 520;
        bool savedCfg = tao::SaveConfig(c1, testDir);

        tao::AppConfig c2{};
        bool loadedCfg = tao::LoadOrMigrateConfig(&c2, testDir);
        bool cfgMatch = savedCfg && loadedCfg &&
            !c2.topBarShowActiveWindow && !c2.topBarClock24Hour && c2.topBarClockShowSeconds &&
            !c2.topBarShowBluetooth && !c2.dockShowRunningDot && !c2.dockShowSystemShortcuts &&
            c2.desktopZonesLocked && c2.desktopZoneIconSize == 42 &&
            c2.genieMinimizeMs == 460 && c2.genieRestoreMs == 520;

        bool enOn = tao::SetBuiltInCardEnabledInConfig("QuickNotes", true, testDir);
        bool enOff = tao::SetBuiltInCardEnabledInConfig("CpuGpu", false, testDir);
        bool states[tao::kBuiltInCardCount]{};
        bool loadedStates = tao::LoadCardEnabledStates(testDir, states);
        bool cardsOk = enOn && enOff && loadedStates &&
            states[0] && !states[1] && states[6]; // WeatherClock=0(true), CpuGpu=1(false), QuickNotes=6(true)

        bool resetOk = tao::ResetDesktopLayoutInConfig(testDir);
        bool statesAfter[tao::kBuiltInCardCount]{};
        tao::LoadCardEnabledStates(testDir, statesAfter);
        bool resetMatch = resetOk && statesAfter[0] && statesAfter[1] && !statesAfter[6];

        std::vector<tao::services::QuickNoteEntry> notesIn = {
            { "n-1", "会议纪要", "第一行内容\n第二行内容", "2026-12-02T10:00:00Z", "2026-12-02T10:00:00Z" }
        };
        std::vector<tao::services::QuickNoteEntry> notesOut;
        bool nsSaved = tao::services::SaveLocalNotes(testDir, notesIn);
        bool nsLoaded = tao::services::LoadLocalNotes(testDir, &notesOut);
        bool notesOk = nsSaved && nsLoaded && notesOut.size() == 1 &&
            notesOut[0].id == "n-1" && notesOut[0].content == "第一行内容\n第二行内容";

        DeleteFileW((std::wstring(testDir) + L"\\config.json").c_str());
        DeleteFileW((std::wstring(testDir) + L"\\notes.json").c_str());
        RemoveDirectoryW(testDir);

        Check("v3.3.0 Expanded config, 11-card toggles/layout reset & QuickNotes round-trip",
            cfgMatch && cardsOk && resetMatch && notesOk);
    }

    std::printf("=== Native Summary: %d passed, %d failed ===\n", g_passed, g_failed);
    return g_failed == 0 ? 0 : 1;
}
