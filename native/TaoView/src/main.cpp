#include "tokens.h"
#include "silent_run.h"
#include "config.h"
#include "glass_surface.h"
#include "wallpaper_window.h"
#include "dock_window.h"
#include "topbar_window.h"
#include "widgets_window.h"
#include "tray_icon.h"
#include "updater.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <psapi.h>
#include <shellapi.h>
#include <cstdio>
#include <cstring>

namespace {

struct AppContext {
    HINSTANCE hInst = nullptr;
    tao::AppConfig cfg{};
    tao::gfx::SharedGfxDevice gfx;
    tao::wallpaper::WallpaperWindow wallpaper;
    tao::dock::DockWindow dock;
    tao::topbar::TopBarWindow topbar;
    tao::widgets::WidgetsWindow widgets;
    tao::tray::TrayIconHost tray;
};

void WriteDiagnosticLog(const char* message) noexcept {
    if (!message) return;
    OutputDebugStringA(message);
    wchar_t dir[MAX_PATH]{};
    if (!tao::GetConfigDirectory(dir, MAX_PATH)) return;
    wchar_t logPath[MAX_PATH]{};
    std::swprintf(logPath, _countof(logPath), L"%s\\native-error.log", dir);
    HANDLE h = CreateFileW(logPath, FILE_APPEND_DATA, FILE_SHARE_READ, nullptr,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        SYSTEMTIME st{};
        GetLocalTime(&st);
        char line[512];
        int n = std::snprintf(line, sizeof(line), "[%04d-%02d-%02d %02d:%02d:%02d] %s\r\n",
                              st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, message);
        if (n > 0) {
            DWORD wr = 0;
            WriteFile(h, line, static_cast<DWORD>(n), &wr, nullptr);
        }
        CloseHandle(h);
    }
}

void ReinitializeGraphicsDevice(AppContext* app) noexcept {
    if (!app) return;
    WriteDiagnosticLog("DComp/DXGI device lost detected; recreating SharedGfxDevice and host surfaces.");
    app->gfx.Shutdown();
    if (!app->gfx.Initialize()) {
        WriteDiagnosticLog("ReinitializeGraphicsDevice failed in SharedGfxDevice::Initialize.");
        return;
    }
    app->dock.RecreateSurface(&app->gfx);
    app->topbar.RecreateSurface(&app->gfx);
    app->widgets.RecreateSurface(&app->gfx);
}

void OnWallpaperChangedFromWidget(void* ctx, const tao::AppConfig& updated) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app) return;
    app->cfg = updated;
    app->wallpaper.ApplyConfig(app->cfg);
}

void OnTrayCommand(void* ctx, UINT cmdId) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app) return;
    switch (cmdId) {
    case tao::gfx::kMsgGraphicsDeviceLost:
        ReinitializeGraphicsDevice(app);
        break;
    case tao::tray::kCmdToggleDock:
        app->cfg.dockEnabled = !app->cfg.dockEnabled;
        tao::SaveConfig(app->cfg);
        app->dock.ApplyConfig(app->cfg);
        break;
    case tao::tray::kCmdToggleTopBar:
        app->cfg.topBarEnabled = !app->cfg.topBarEnabled;
        tao::SaveConfig(app->cfg);
        app->topbar.ApplyConfig(app->cfg);
        break;
    case tao::tray::kCmdToggleWidgets:
        app->cfg.widgetsEnabled = !app->cfg.widgetsEnabled;
        tao::SaveConfig(app->cfg);
        app->widgets.ApplyConfig(app->cfg);
        break;
    case tao::tray::kCmdToggleWallpaper:
        app->cfg.wallpaperEnabled = !app->cfg.wallpaperEnabled;
        tao::SaveConfig(app->cfg);
        app->wallpaper.ApplyConfig(app->cfg);
        app->widgets.ApplyConfig(app->cfg);
        break;
    case tao::tray::kCmdCheckUpdate: {
        tao::updater::ReleaseInfo rel{};
        if (tao::updater::CheckLatestUpdateWinHttp(L"HX-YT/MagicView", &rel) &&
            tao::updater::CompareSemVer(rel.tagVersion, tao::tokens::kVersionA) > 0) {
            wchar_t msg[256];
            std::swprintf(msg, _countof(msg), L"发现新版本 %S (当前 %s)，请前往 GitHub Releases 更新。",
                          rel.tagVersion, tao::tokens::kVersionW);
            MessageBoxW(nullptr, msg, L"TaoView 更新检测", MB_OK | MB_ICONINFORMATION);
        } else {
            wchar_t msg[128];
            std::swprintf(msg, _countof(msg), L"当前已是最新原生版 v%s。", tao::tokens::kVersionW);
            MessageBoxW(nullptr, msg, L"TaoView 更新检测", MB_OK | MB_ICONINFORMATION);
        }
        break;
    }
    case tao::tray::kCmdExit:
        PostQuitMessage(0);
        break;
    }
}

bool HasCommandFlag(const wchar_t* flag) noexcept {
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv) return false;
    bool hit = false;
    for (int i = 1; i < argc; ++i) {
        if (_wcsicmp(argv[i], flag) == 0) { hit = true; break; }
    }
    LocalFree(argv);
    return hit;
}

int RunSmokeTest(HINSTANCE hInst, LARGE_INTEGER qpcFreq, LARGE_INTEGER qpcEntry) noexcept {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    AppContext app{};
    app.hInst = hInst;
    tao::LoadOrMigrateConfig(&app.cfg);

    tao::wallpaper::NoGpuReport gpuRep{};
    bool noGpu = tao::wallpaper::DetectNoGpuEnvironment(&gpuRep);
    bool gfxOk = app.gfx.Initialize();
    bool uiOk = false;
    if (gfxOk) {
        bool d = app.dock.Create(hInst, &app.gfx, nullptr, app.cfg);
        bool t = app.topbar.Create(hInst, &app.gfx, nullptr, app.cfg);
        bool w = app.widgets.Create(hInst, &app.gfx, nullptr, &app.cfg, OnWallpaperChangedFromWidget, &app);
        uiOk = d && t && w;
    }

    LARGE_INTEGER qpcReady{};
    QueryPerformanceCounter(&qpcReady);
    double startupMs = static_cast<double>(qpcReady.QuadPart - qpcEntry.QuadPart) * 1000.0 /
                       static_cast<double>(qpcFreq.QuadPart);

    PROCESS_MEMORY_COUNTERS_EX pmc{};
    pmc.cb = sizeof(pmc);
    GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pmc), sizeof(pmc));

    char line[256];
    int len = std::snprintf(line, sizeof(line),
        "SMOKE_OK StartupMs=%.2f WorkingSetBytes=%zu PrivateBytes=%zu NoGpu=%d Warp=%d GfxOk=%d UiOk=%d Version=%s\n",
        startupMs,
        static_cast<size_t>(pmc.WorkingSetSize),
        static_cast<size_t>(pmc.PrivateUsage),
        noGpu ? 1 : 0,
        app.gfx.isWarp ? 1 : 0,
        gfxOk ? 1 : 0,
        uiOk ? 1 : 0,
        tao::tokens::kVersionA);

    HANDLE hOut = GetStdHandle(STD_OUTPUT_HANDLE);
    if (hOut && hOut != INVALID_HANDLE_VALUE && len > 0) {
        DWORD written = 0;
        WriteFile(hOut, line, static_cast<DWORD>(len), &written, nullptr);
    }

    app.widgets.Destroy();
    app.topbar.Destroy();
    app.dock.Destroy();
    app.gfx.Shutdown();
    CoUninitialize();
    return (gfxOk && uiOk) ? 0 : 1;
}

} // namespace

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, PWSTR, int) {
    LARGE_INTEGER qpcFreq{}, qpcEntry{};
    QueryPerformanceFrequency(&qpcFreq);
    QueryPerformanceCounter(&qpcEntry);

    // Zero-overhead CLI fast path BEFORE COM / DX / Window creation
    int silentRc = 0;
    if (tao::TryHandleSilentRunEarly(&silentRc)) {
        return silentRc;
    }
    if (HasCommandFlag(L"--smoke-test")) {
        return RunSmokeTest(hInst, qpcFreq, qpcEntry);
    }

    HANDLE hMutex = CreateMutexW(nullptr, TRUE, L"Local\\TaoViewNativeSingleInstance");
    if (hMutex && GetLastError() == ERROR_ALREADY_EXISTS) {
        CloseHandle(hMutex);
        return 0;
    }

    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

    AppContext app{};
    app.hInst = hInst;
    tao::LoadOrMigrateConfig(&app.cfg);

    if (!app.tray.Create(hInst, OnTrayCommand, &app)) {
        WriteDiagnosticLog("TrayIconHost::Create failed.");
    }
    HWND notifyHwnd = app.tray.Hwnd();

    if (!app.gfx.Initialize()) {
        WriteDiagnosticLog("SharedGfxDevice::Initialize failed; aborting native shell startup.");
        app.tray.Destroy();
        CoUninitialize();
        if (hMutex) CloseHandle(hMutex);
        return 1;
    }

    if (!app.wallpaper.Create(hInst, app.cfg)) WriteDiagnosticLog("WallpaperWindow::Create failed.");
    if (!app.dock.Create(hInst, &app.gfx, notifyHwnd, app.cfg)) WriteDiagnosticLog("DockWindow::Create failed.");
    if (!app.topbar.Create(hInst, &app.gfx, notifyHwnd, app.cfg)) WriteDiagnosticLog("TopBarWindow::Create failed.");
    if (!app.widgets.Create(hInst, &app.gfx, notifyHwnd, &app.cfg, OnWallpaperChangedFromWidget, &app)) {
        WriteDiagnosticLog("WidgetsWindow::Create failed.");
    }

    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    app.tray.Destroy();
    app.widgets.Destroy();
    app.topbar.Destroy();
    app.dock.Destroy();
    app.wallpaper.Destroy();
    app.gfx.Shutdown();
    CoUninitialize();
    if (hMutex) CloseHandle(hMutex);
    return static_cast<int>(msg.wParam);
}
