#include "../src/tokens.h"
#include "../src/config.h"
#include "../src/json_dom.h"
#include "../src/dock_math.h"
#include "../src/orbit_wave_cpu.h"
#include "../src/updater.h"
#include "../src/appbar_helper.h"
#include "../src/taskbar_helper.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>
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

struct PipeReaderCtx {
    HANDLE hRead = nullptr;
    char* outStdout = nullptr;
    size_t maxStdout = 0;
};

DWORD WINAPI PipeReaderThreadProc(LPVOID param) noexcept {
    auto* ctx = static_cast<PipeReaderCtx*>(param);
    if (!ctx || !ctx->hRead) return 0;
    size_t pos = 0;
    char scratch[1024];
    for (;;) {
        DWORD got = 0;
        if (!ReadFile(ctx->hRead, scratch, sizeof(scratch), &got, nullptr) || got == 0) {
            break;
        }
        if (ctx->outStdout && ctx->maxStdout > 1 && pos + 1 < ctx->maxStdout) {
            size_t avail = ctx->maxStdout - 1 - pos;
            size_t take = got < avail ? got : avail;
            std::memcpy(ctx->outStdout + pos, scratch, take);
            pos += take;
        }
    }
    if (ctx->outStdout && ctx->maxStdout > 0) {
        ctx->outStdout[pos] = '\0';
    }
    return 0;
}

bool RunChildAndCapture(const wchar_t* exePath, const wchar_t* args,
                        double* outElapsedMs, DWORD* outExitCode,
                        char* outStdout, size_t maxStdout,
                        DWORD timeoutMs = 15000, bool* outTimedOut = nullptr) noexcept {
    if (outTimedOut) *outTimedOut = false;
    if (outStdout && maxStdout > 0) outStdout[0] = '\0';

    SECURITY_ATTRIBUTES sa{ sizeof(sa), nullptr, TRUE };
    HANDLE hRead = nullptr, hWrite = nullptr;
    if (!CreatePipe(&hRead, &hWrite, &sa, 0)) return false;
    SetHandleInformation(hRead, HANDLE_FLAG_INHERIT, 0);

    wchar_t cmd[2048];
    if (args && *args) {
        std::swprintf(cmd, _countof(cmd), L"\"%s\" %s", exePath, args);
    } else {
        std::swprintf(cmd, _countof(cmd), L"\"%s\"", exePath);
    }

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

    PipeReaderCtx readerCtx{ hRead, outStdout, maxStdout };
    HANDLE hReader = CreateThread(nullptr, 0, PipeReaderThreadProc, &readerCtx, 0, nullptr);

    DWORD waitRc = WaitForSingleObject(pi.hProcess, timeoutMs);
    bool timedOut = (waitRc == WAIT_TIMEOUT);
    if (timedOut) {
        if (outTimedOut) *outTimedOut = true;
        TerminateProcess(pi.hProcess, 1);
        WaitForSingleObject(pi.hProcess, 2000);
    }

    QueryPerformanceCounter(&t1);

    DWORD ec = 999;
    GetExitCodeProcess(pi.hProcess, &ec);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);

    if (hReader) {
        if (timedOut || WaitForSingleObject(hReader, 1500) == WAIT_TIMEOUT) {
            CancelSynchronousIo(hReader);
            CloseHandle(hRead);
            WaitForSingleObject(hReader, 1000);
        } else {
            CloseHandle(hRead);
        }
        CloseHandle(hReader);
    } else {
        CloseHandle(hRead);
    }

    if (outExitCode) *outExitCode = ec;
    if (outElapsedMs) {
        *outElapsedMs = static_cast<double>(t1.QuadPart - t0.QuadPart) * 1000.0 / static_cast<double>(freq.QuadPart);
    }
    return !timedOut;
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

    // 6. End-to-End TaoView.exe --silent-run, --smoke-test isolation (M16), & Timeout Guard (M17)
    wchar_t exeDir[MAX_PATH];
    GetModuleFileNameW(nullptr, exeDir, _countof(exeDir));
    wchar_t* slash = std::wcsrchr(exeDir, L'\\');
    if (slash) *(slash + 1) = L'\0';
    wchar_t taoExe[MAX_PATH];
    std::swprintf(taoExe, _countof(taoExe), L"%sTaoView.exe", exeDir);

    // Snapshot %LOCALAPPDATA%\TaoView\config.json before smoke-test to prove M16 isolation
    wchar_t realCfgPath[MAX_PATH]{};
    bool realCfgExistedBefore = false;
    FILETIME realCfgMtimeBefore{};
    {
        PWSTR localApp = nullptr;
        if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &localApp)) && localApp) {
            std::swprintf(realCfgPath, _countof(realCfgPath), L"%s\\TaoView\\config.json", localApp);
            CoTaskMemFree(localApp);
            WIN32_FILE_ATTRIBUTE_DATA rFad{};
            if (GetFileAttributesExW(realCfgPath, GetFileExInfoStandard, &rFad)) {
                realCfgExistedBefore = true;
                realCfgMtimeBefore = rFad.ftLastWriteTime;
            }
        }
    }

    double silentMs = 0.0, silentEscMs = 0.0, smokeRunMs = 0.0;
    DWORD silentEc = 999, silentEscEc = 999, smokeEc = 999;
    char smokeOut[512]{};

    bool silentOk = RunChildAndCapture(taoExe, L"--silent-run cmd.exe /c exit 0", &silentMs, &silentEc, nullptr, 0);
    bool silentEscOk = RunChildAndCapture(taoExe, L"--silent-run cmd.exe /c \"\" \"a\\\"b\\\\\"", &silentEscMs, &silentEscEc, nullptr, 0);
    bool smokeOk = RunChildAndCapture(taoExe, L"--smoke-test", &smokeRunMs, &smokeEc, smokeOut, sizeof(smokeOut));

    bool smokeIsolated = true;
    if (realCfgPath[0]) {
        WIN32_FILE_ATTRIBUTE_DATA rFadAfter{};
        bool existsAfter = GetFileAttributesExW(realCfgPath, GetFileExInfoStandard, &rFadAfter) != FALSE;
        if (!realCfgExistedBefore && existsAfter) {
            smokeIsolated = false;
        } else if (realCfgExistedBefore && existsAfter &&
                   CompareFileTime(&realCfgMtimeBefore, &rFadAfter.ftLastWriteTime) != 0) {
            smokeIsolated = false;
        }
    }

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
    Check("TaoView.exe --smoke-test initializes native DComp/D3D11 stack, isolates user config (M16) & exits 0",
        smokeOk && smokeEc == 0 && std::strstr(smokeOut, "SMOKE_OK") != nullptr &&
        std::strstr(smokeOut, verNeedle) != nullptr && smokeIsolated);

    // M17: RunChildAndCapture enforces total wall-clock timeout even when child keeps stdout open
    {
        double toMs = 0.0;
        DWORD toEc = 0;
        bool timedOut = false;
        bool toRunOk = RunChildAndCapture(
            L"C:\\Windows\\System32\\cmd.exe",
            L"/c ping -n 6 127.0.0.1 >nul",
            &toMs, &toEc, nullptr, 0, 450, &timedOut);
        Check("M17: RunChildAndCapture enforces total timeout on hung child keeping pipe open",
            !toRunOk && timedOut && toMs < 3500.0);
    }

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

    // 8. P0-H02 & M11: Lossless WPF <-> Native config preservation, \uXXXX Chinese path decoding, & backup-failure abort
    {
        wchar_t rtDir[MAX_PATH];
        GetTempPathW(_countof(rtDir), rtDir);
        std::wcscat(rtDir, L"TaoViewNativeWpfRoundTrip");
        CreateDirectoryW(rtDir, nullptr);
        wchar_t rtCfgPath[MAX_PATH], rtBakPath[MAX_PATH];
        std::swprintf(rtCfgPath, _countof(rtCfgPath), L"%s\\config.json", rtDir);
        std::swprintf(rtBakPath, _countof(rtBakPath), L"%s\\config.wpf.bak.json", rtDir);
        DeleteFileW(rtBakPath);

        // WPF System.Text.Json escapes Chinese chars as \uXXXX ("D:\\壁纸\\风景.png")
        const char* wpfJson =
            "{\n"
            "  \"SchemaVersion\": 5,\n"
            "  \"General\": { \"Theme\": \"LiquidGlass\", \"HideNativeTaskbar\": false },\n"
            "  \"Dock\": { \"Enabled\": true, \"AutoHideMode\": \"OnOverlap\", \"PinnedApps\": [{\"Name\": \"Code\", \"ExecutablePath\": \"C:\\\\code.exe\"}] },\n"
            "  \"TopBar\": { \"Enabled\": true, \"BrandText\": \"TAOVIEW\" },\n"
            "  \"Widgets\": { \"Enabled\": true, \"Cards\": [{\"Id\": \"card-1\", \"Type\": \"WeatherClock\"}] },\n"
            "  \"DesktopZones\": { \"MicroGridUnitDip\": 16.0, \"IconGridPositions\": {\"a.txt\": {\"PageId\": 0, \"Col\": 5, \"Row\": 6}} },\n"
            "  \"Wallpaper\": { \"Enabled\": true, \"PresetId\": \"custom\", \"CustomMediaPath\": \"D:\\\\\\u58c1\\u7eb8\\\\\\u98ce\\u666f.png\", \"InteractiveMouse\": true },\n"
            "  \"Hotkeys\": { \"DesktopNextPage\": \"Ctrl+Alt+Right\" },\n"
            "  \"NotesSync\": { \"Enabled\": true, \"Repository\": \"user/notes\" },\n"
            "  \"MagicWidgets\": { \"PreferredProvider\": \"codex\" }\n"
            "}\n";
        {
            HANDLE h = CreateFileW(rtCfgPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            DWORD wr = 0;
            WriteFile(h, wpfJson, static_cast<DWORD>(std::strlen(wpfJson)), &wr, nullptr);
            CloseHandle(h);
        }

        tao::AppConfig loaded{};
        bool loadOk = tao::LoadOrMigrateConfig(&loaded, rtDir);
        bool unicodeOk = (std::wcscmp(loaded.customImagePath, L"D:\\\u58c1\u7eb8\\\u98ce\u666f.png") == 0);
        bool fieldsOk = !loaded.hideNativeTaskbar && loaded.wallpaperCursorInteractive &&
                        (std::wcscmp(loaded.wallpaperPreset, L"custom") == 0);

        loaded.topBarEnabled = false;
        bool saveOk = tao::SaveConfig(loaded, rtDir);
        bool bakExists = GetFileAttributesW(rtBakPath) != INVALID_FILE_ATTRIBUTES;

        // Re-read saved JSON and verify all WPF sections & Chinese path survive
        bool preservedOk = false;
        HANDLE hr = CreateFileW(rtCfgPath, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hr != INVALID_HANDLE_VALUE) {
            char buf[8192]{};
            DWORD rd = 0;
            ReadFile(hr, buf, sizeof(buf) - 1, &rd, nullptr);
            CloseHandle(hr);
            tao::json::JsonValue dom;
            if (tao::json::JsonValue::ParseUtf8(buf, rd, &dom)) {
                bool tb = true;
                if (const auto* top = dom.Find("TopBar", true)) {
                    if (const auto* en = top->Find("Enabled", true)) en->GetBool(&tb);
                }
                preservedOk = !tb &&
                    dom.Find("Hotkeys", true) != nullptr &&
                    dom.Find("NotesSync", true) != nullptr &&
                    dom.Find("MagicWidgets", true) != nullptr &&
                    dom.Find("Dock", true) && dom.Find("Dock", true)->Find("PinnedApps", true) != nullptr &&
                    dom.Find("DesktopZones", true) && dom.Find("DesktopZones", true)->Find("IconGridPositions", true) != nullptr;
            }
        }

        // Verify backup-failure aborts SaveConfig without touching config.json
        DeleteFileW(rtBakPath);
        CreateDirectoryW(rtBakPath, nullptr); // block backup creation with directory
        loaded.topBarEnabled = true;
        bool blockedSave = tao::SaveConfig(loaded, rtDir);
        tao::AppConfig afterBlocked{};
        tao::LoadOrMigrateConfig(&afterBlocked, rtDir);
        RemoveDirectoryW(rtBakPath);
        DeleteFileW(rtCfgPath);
        RemoveDirectoryW(rtDir);

        Check("P0-H02 & M11: Native preserves full WPF config, decodes \\uXXXX Chinese paths, creates backup & aborts if backup fails",
            loadOk && unicodeOk && fieldsOk && saveOk && bakExists && preservedOk && !blockedSave && !afterBlocked.topBarEnabled);
    }

    // 9. P0-H06-Native: Persistent backup.json taskbar restore keeps backup on failure and clears on verified success
    {
        static HWND g_mockTray = reinterpret_cast<HWND>(static_cast<uintptr_t>(0x1234));
        static bool g_trayPresent = true;
        static bool g_origAutoHide = false;
        static bool g_curAutoHide = false;
        g_trayPresent = true;
        g_origAutoHide = false;
        g_curAutoHide = false;

        wchar_t tbDir[MAX_PATH];
        GetTempPathW(_countof(tbDir), tbDir);
        std::wcscat(tbDir, L"TaoViewNativeTaskbarBakTest");
        CreateDirectoryW(tbDir, nullptr);
        wchar_t bakJsonPath[MAX_PATH];
        std::swprintf(bakJsonPath, _countof(bakJsonPath), L"%s\\backup.json", tbDir);
        {
            const char* initBak = "{ \"OriginalDesktopIconsVisible\": true }\n";
            HANDLE h = CreateFileW(bakJsonPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            DWORD wr = 0;
            WriteFile(h, initBak, static_cast<DWORD>(std::strlen(initBak)), &wr, nullptr);
            CloseHandle(h);
        }

        tao::taskbar::TaskbarOsOps ops{};
        ops.findPrimaryTray = []() noexcept -> HWND { return g_trayPresent ? g_mockTray : nullptr; };
        ops.findSecondaryTray = [](HWND) noexcept -> HWND { return nullptr; };
        ops.isWindowVisible = [](HWND) noexcept -> bool { return true; };
        ops.showWindow = [](HWND, int) noexcept -> bool { return g_trayPresent; };
        ops.getAutoHide = [](HWND, bool* out) noexcept -> bool { *out = g_curAutoHide; return g_trayPresent; };
        ops.setAutoHide = [](HWND, bool ah) noexcept -> bool { if (!g_trayPresent) return false; g_curAutoHide = ah; return true; };

        tao::taskbar::TaskbarHelper helper;
        helper.SetBackupFilePath(bakJsonPath);
        helper.SetOsOpsForTesting(ops);

        bool hidOk = helper.SetHidden(true);
        g_trayPresent = false; // Simulate Explorer absent during restore
        bool restoreFail = !helper.RestoreOriginalState();

        // Verify OriginalTaskbarAutoHide is still persisted in backup.json
        bool keptBackupOnFail = false;
        {
            HANDLE hr = CreateFileW(bakJsonPath, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hr != INVALID_HANDLE_VALUE) {
                char b[1024]{}; DWORD rd = 0; ReadFile(hr, b, sizeof(b) - 1, &rd, nullptr); CloseHandle(hr);
                tao::json::JsonValue d;
                bool ah = true;
                if (tao::json::JsonValue::ParseUtf8(b, rd, &d)) {
                    const auto* f = d.Find("OriginalTaskbarAutoHide", true);
                    keptBackupOnFail = f && f->GetBool(&ah) && !ah;
                }
            }
        }

        g_trayPresent = true;
        bool retryOk = helper.TryRetryPendingRestore();
        bool clearedOnSuccess = false;
        {
            HANDLE hr = CreateFileW(bakJsonPath, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hr != INVALID_HANDLE_VALUE) {
                char b[1024]{}; DWORD rd = 0; ReadFile(hr, b, sizeof(b) - 1, &rd, nullptr); CloseHandle(hr);
                tao::json::JsonValue d;
                bool iconsVis = false;
                if (tao::json::JsonValue::ParseUtf8(b, rd, &d)) {
                    const auto* f = d.Find("OriginalTaskbarAutoHide", true);
                    const auto* ic = d.Find("OriginalDesktopIconsVisible", true);
                    clearedOnSuccess = f && f->type == tao::json::JsonType::Null &&
                                       ic && ic->GetBool(&iconsVis) && iconsVis;
                }
            }
        }

        DeleteFileW(bakJsonPath);
        RemoveDirectoryW(tbDir);
        Check("P0-H06-Native: TaskbarHelper persists backup.json, keeps backup on restore failure, & clears only on verified restore",
            hidOk && restoreFail && keptBackupOnFail && retryOk && !g_curAutoHide && clearedOnSuccess);
    }

    // 10. P1-M12: Release JSON body mentioning "draft": true does not false-trigger draft skip
    {
        tao::updater::ReleaseInfo bodyRel{};
        bool bodyOk = tao::updater::ParseLatestReleaseJson(
            "{\"tag_name\":\"v3.1.1\",\"draft\":false,\"prerelease\":false,"
            "\"body\":\"Fixed \\\"draft\\\": true handling in parser\","
            "\"assets\":[{\"browser_download_url\":\"https://github.com/ra1nzzz/TaoView/releases/download/v3.1.1/TaoView-Setup-3.1.1-win-x64.exe\"}]}",
            &bodyRel);
        Check("P1-M12: ParseLatestReleaseJson ignores '\"draft\": true' inside release body text",
            bodyOk && bodyRel.found && std::strcmp(bodyRel.tagVersion, "v3.1.1") == 0);
    }

    std::printf("=== Native Summary: %d passed, %d failed ===\n", g_passed, g_failed);
    return g_failed == 0 ? 0 : 1;
}
