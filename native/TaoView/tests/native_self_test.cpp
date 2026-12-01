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

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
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

    std::printf("=== Native Summary: %d passed, %d failed ===\n", g_passed, g_failed);
    return g_failed == 0 ? 0 : 1;
}
