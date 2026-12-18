#include "tokens.h"
#include "silent_run.h"
#include "config.h"
#include "glass_surface.h"
#include "wallpaper_window.h"
#include "dock_window.h"
#include "topbar_window.h"
#include "widgets_window.h"
#include "tray_icon.h"
#include "taskbar_helper.h"
#include "settings_window.h"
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
    tao::taskbar::TaskbarHelper taskbar;
    tao::wallpaper::WallpaperWindow wallpaper;
    tao::dock::DockWindow dock;
    tao::topbar::TopBarWindow topbar;
    tao::widgets::WidgetsWindow widgets;
    tao::settings::SettingsWindow settings;
    tao::tray::TrayIconHost tray;
    volatile LONG updateCheckInFlight = 0;
};

AppContext* g_appCtx = nullptr;

LONG WINAPI NativeUnhandledExceptionFilter(EXCEPTION_POINTERS*) noexcept {
    if (g_appCtx) {
        g_appCtx->taskbar.RestoreOriginalState();
        g_appCtx->topbar.Destroy();
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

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

void ApplyConfigEverywhere(void* ctx, const tao::AppConfig& updated) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app) return;
    app->cfg = updated;
    app->taskbar.SetHidden(app->cfg.hideNativeTaskbar);
    app->wallpaper.ApplyConfig(app->cfg);
    app->dock.ApplyConfig(app->cfg);
    app->topbar.ApplyConfig(app->cfg);
    app->widgets.ApplyConfig(app->cfg);
}

struct UpdateWorkerContext {
    HWND notifyHwnd = nullptr;
};

DWORD WINAPI UpdateCheckWorkerProc(LPVOID param) {
    auto* worker = static_cast<UpdateWorkerContext*>(param);
    if (!worker) return 0;
    HWND target = worker->notifyHwnd;
    HeapFree(GetProcessHeap(), 0, worker);

    auto* res = static_cast<tao::updater::UpdateCheckResult*>(
        HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(tao::updater::UpdateCheckResult)));
    if (!res) return 0;

    *res = tao::updater::CheckLatestUpdateDetailedWinHttp(L"ra1nzzz/TaoView", tao::tokens::kVersionA);
    if (!target || !IsWindow(target) ||
        !PostMessageW(target, tao::tray::kMsgUpdateCheckComplete, 0, reinterpret_cast<LPARAM>(res))) {
        HeapFree(GetProcessHeap(), 0, res);
    }
    return 0;
}

void OnUpdateCheckComplete(void* ctx, LPARAM lp) {
    auto* app = static_cast<AppContext*>(ctx);
    auto* res = reinterpret_cast<tao::updater::UpdateCheckResult*>(lp);
    if (app) {
        InterlockedExchange(&app->updateCheckInFlight, 0);
    }
    if (!res) return;

    switch (res->status) {
    case tao::updater::UpdateCheckStatus::UpdateAvailable: {
        wchar_t msg[384];
        std::swprintf(msg, _countof(msg),
                      L"发现新版本 %S（当前 v%s）。\n\n是否立即打开发布页下载更新？",
                      res->release.tagVersion, tao::tokens::kVersionW);
        if (MessageBoxW(nullptr, msg, L"TaoView 更新检测", MB_YESNO | MB_ICONINFORMATION) == IDYES) {
            const wchar_t* targetUrl = res->release.htmlUrl[0]
                ? res->release.htmlUrl
                : L"https://github.com/ra1nzzz/TaoView/releases";
            ShellExecuteW(nullptr, L"open", targetUrl, nullptr, nullptr, SW_SHOWNORMAL);
        }
        break;
    }
    case tao::updater::UpdateCheckStatus::UpToDate:
        MessageBoxW(nullptr, res->detail, L"TaoView 更新检测", MB_OK | MB_ICONINFORMATION);
        break;
    case tao::updater::UpdateCheckStatus::NoStableRelease:
        MessageBoxW(nullptr, res->detail, L"TaoView 更新检测", MB_OK | MB_ICONINFORMATION);
        break;
    case tao::updater::UpdateCheckStatus::NetworkError:
    case tao::updater::UpdateCheckStatus::HttpError:
    case tao::updater::UpdateCheckStatus::ParseError:
        MessageBoxW(nullptr, res->detail, L"TaoView 更新检测失败", MB_OK | MB_ICONWARNING);
        break;
    }

    HeapFree(GetProcessHeap(), 0, res);
}

void CheckUpdatesAction(void* ctx) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app || !app->tray.Hwnd()) return;
    if (InterlockedCompareExchange(&app->updateCheckInFlight, 1, 0) != 0) {
        return;
    }

    auto* worker = static_cast<UpdateWorkerContext*>(
        HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(UpdateWorkerContext)));
    if (!worker) {
        InterlockedExchange(&app->updateCheckInFlight, 0);
        return;
    }
    worker->notifyHwnd = app->tray.Hwnd();

    HANDLE hThread = CreateThread(nullptr, 0, UpdateCheckWorkerProc, worker, 0, nullptr);
    if (!hThread) {
        HeapFree(GetProcessHeap(), 0, worker);
        InterlockedExchange(&app->updateCheckInFlight, 0);
        MessageBoxW(nullptr, L"无法启动后台更新检测线程。", L"TaoView 更新检测失败", MB_OK | MB_ICONWARNING);
        return;
    }
    CloseHandle(hThread);
}

void OnWallpaperChangedFromWidget(void* ctx, const tao::AppConfig& updated) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app) return;
    app->cfg = updated;
    app->wallpaper.ApplyConfig(app->cfg);
    app->settings.SyncFromConfig(app->cfg);
}

void CALLBACK TaskbarShowEventProc(HWINEVENTHOOK, DWORD, HWND hwnd, LONG idObj, LONG, DWORD, DWORD) {
    if (idObj == OBJID_WINDOW && g_appCtx && g_appCtx->taskbar.IsHiddenByTaoView() &&
        tao::taskbar::TaskbarHelper::IsTaskbarWindow(hwnd)) {
        g_appCtx->taskbar.EnsureHiddenIfEnabled();
    }
}

void OnTrayCommand(void* ctx, UINT cmdId) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app) return;
    switch (cmdId) {
    case tao::gfx::kMsgGraphicsDeviceLost:
        ReinitializeGraphicsDevice(app);
        break;
    case tao::tray::kCmdOpenSettings:
        app->settings.ShowOrFocus(app->hInst, app->tray.Hwnd(), app->cfg,
                                  ApplyConfigEverywhere, CheckUpdatesAction, app);
        break;
    case tao::tray::kCmdToggleDock:
        app->cfg.dockEnabled = !app->cfg.dockEnabled;
        tao::SaveConfig(app->cfg);
        app->dock.ApplyConfig(app->cfg);
        app->settings.SyncFromConfig(app->cfg);
        break;
    case tao::tray::kCmdToggleTopBar:
        app->cfg.topBarEnabled = !app->cfg.topBarEnabled;
        tao::SaveConfig(app->cfg);
        app->topbar.ApplyConfig(app->cfg);
        app->settings.SyncFromConfig(app->cfg);
        break;
    case tao::tray::kCmdToggleWidgets:
        app->cfg.widgetsEnabled = !app->cfg.widgetsEnabled;
        tao::SaveConfig(app->cfg);
        app->widgets.ApplyConfig(app->cfg);
        app->settings.SyncFromConfig(app->cfg);
        break;
    case tao::tray::kCmdToggleWallpaper:
        app->cfg.wallpaperEnabled = !app->cfg.wallpaperEnabled;
        tao::SaveConfig(app->cfg);
        app->wallpaper.ApplyConfig(app->cfg);
        app->widgets.ApplyConfig(app->cfg);
        app->settings.SyncFromConfig(app->cfg);
        break;
    case tao::tray::kCmdToggleHideTaskbar:
        app->cfg.hideNativeTaskbar = !app->cfg.hideNativeTaskbar;
        tao::SaveConfig(app->cfg);
        app->taskbar.SetHidden(app->cfg.hideNativeTaskbar);
        app->settings.SyncFromConfig(app->cfg);
        break;
    case tao::tray::kCmdTaskbarCreatedEvent:
        if (app->cfg.hideNativeTaskbar) {
            app->taskbar.EnsureHiddenIfEnabled();
        } else {
            app->taskbar.TryRetryPendingRestore();
        }
        break;
    case tao::tray::kCmdCheckUpdate:
        CheckUpdatesAction(app);
        break;
    case tao::tray::kCmdExitNowSyncRestore:
        app->taskbar.RestoreOriginalState();
        app->topbar.Destroy();
        PostQuitMessage(0);
        break;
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

bool TryGetCommandOption(const wchar_t* optName, wchar_t* outBuf, size_t cchOut) noexcept {
    if (!optName || !outBuf || cchOut == 0) return false;
    outBuf[0] = L'\0';
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv) return false;
    bool found = false;
    for (int i = 1; i + 1 < argc; ++i) {
        if (_wcsicmp(argv[i], optName) == 0 && argv[i + 1][0] != L'\0') {
            std::wcsncpy(outBuf, argv[i + 1], cchOut - 1);
            outBuf[cchOut - 1] = L'\0';
            found = true;
            break;
        }
    }
    LocalFree(argv);
    return found;
}

void DeleteDirectoryFilesAndRemove(const wchar_t* dirPath) noexcept {
    if (!dirPath || !*dirPath) return;
    wchar_t pattern[MAX_PATH];
    std::swprintf(pattern, _countof(pattern), L"%s\\*", dirPath);
    WIN32_FIND_DATAW fd{};
    HANDLE hFind = FindFirstFileW(pattern, &fd);
    if (hFind != INVALID_HANDLE_VALUE) {
        do {
            if (std::wcscmp(fd.cFileName, L".") == 0 || std::wcscmp(fd.cFileName, L"..") == 0) continue;
            wchar_t child[MAX_PATH];
            std::swprintf(child, _countof(child), L"%s\\%s", dirPath, fd.cFileName);
            if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) {
                DeleteFileW(child);
            }
        } while (FindNextFileW(hFind, &fd));
        FindClose(hFind);
    }
    RemoveDirectoryW(dirPath);
}

int RunSmokeTest(HINSTANCE hInst, LARGE_INTEGER qpcFreq, LARGE_INTEGER qpcEntry) noexcept {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

    wchar_t explicitDir[MAX_PATH]{};
    bool hasExplicitDir = TryGetCommandOption(L"--config-dir", explicitDir, _countof(explicitDir));
    if (!hasExplicitDir) {
        DWORD envLen = GetEnvironmentVariableW(L"TAOVIEW_CONFIG_DIR", explicitDir, MAX_PATH);
        hasExplicitDir = (envLen > 0 && envLen < MAX_PATH && explicitDir[0] != L'\0');
    }

    wchar_t tempSmokeDir[MAX_PATH]{};
    bool createdTempSmokeDir = false;
    if (!hasExplicitDir) {
        wchar_t tempRoot[MAX_PATH]{};
        GetTempPathW(_countof(tempRoot), tempRoot);
        std::swprintf(tempSmokeDir, _countof(tempSmokeDir), L"%sTaoViewSmoke_%lu_%llu",
                      tempRoot, GetCurrentProcessId(), static_cast<unsigned long long>(GetTickCount64()));
        CreateDirectoryW(tempSmokeDir, nullptr);
        tao::SetConfigDirectoryOverride(tempSmokeDir);
        createdTempSmokeDir = true;
    }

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
    if (createdTempSmokeDir) {
        tao::SetConfigDirectoryOverride(nullptr);
        DeleteDirectoryFilesAndRemove(tempSmokeDir);
    }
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

    wchar_t cliConfigDir[MAX_PATH]{};
    if (TryGetCommandOption(L"--config-dir", cliConfigDir, _countof(cliConfigDir))) {
        tao::SetConfigDirectoryOverride(cliConfigDir);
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
    g_appCtx = &app;
    app.hInst = hInst;
    SetUnhandledExceptionFilter(NativeUnhandledExceptionFilter);
    tao::LoadOrMigrateConfig(&app.cfg);

    // Phase 1: Establish tray escape hatch before creating surfaces or touching OS desktop state
    if (!app.tray.Create(hInst, OnTrayCommand, &app)) {
        WriteDiagnosticLog("TrayIconHost::Create failed; aborting native shell startup.");
        g_appCtx = nullptr;
        CoUninitialize();
        if (hMutex) CloseHandle(hMutex);
        return 1;
    }
    app.tray.SetUpdateCompleteHandler(OnUpdateCheckComplete, &app);
    HWND notifyHwnd = app.tray.Hwnd();

    if (!app.gfx.Initialize()) {
        WriteDiagnosticLog("SharedGfxDevice::Initialize failed; aborting native shell startup.");
        app.tray.Destroy();
        g_appCtx = nullptr;
        CoUninitialize();
        if (hMutex) CloseHandle(hMutex);
        return 1;
    }

    // Phase 2: Create core windows; roll back in reverse order if essential shell surfaces fail
    bool wallpaperOk = app.wallpaper.Create(hInst, app.cfg);
    if (!wallpaperOk) WriteDiagnosticLog("WallpaperWindow::Create failed.");
    bool dockOk = app.dock.Create(hInst, &app.gfx, notifyHwnd, app.cfg);
    if (!dockOk) WriteDiagnosticLog("DockWindow::Create failed.");
    bool topbarOk = app.topbar.Create(hInst, &app.gfx, notifyHwnd, app.cfg);
    if (!topbarOk) WriteDiagnosticLog("TopBarWindow::Create failed.");
    bool widgetsOk = app.widgets.Create(hInst, &app.gfx, notifyHwnd, &app.cfg, OnWallpaperChangedFromWidget, &app);
    if (!widgetsOk) WriteDiagnosticLog("WidgetsWindow::Create failed.");

    if ((app.cfg.dockEnabled && !dockOk) ||
        (app.cfg.topBarEnabled && !topbarOk) ||
        (app.cfg.hideNativeTaskbar && !dockOk)) {
        WriteDiagnosticLog("Core shell window creation failed; rolling back startup without hiding taskbar.");
        app.widgets.Destroy();
        app.topbar.Destroy();
        app.dock.Destroy();
        app.wallpaper.Destroy();
        app.gfx.Shutdown();
        app.tray.Destroy();
        g_appCtx = nullptr;
        CoUninitialize();
        if (hMutex) CloseHandle(hMutex);
        return 1;
    }

    // Phase 3: Only take over native taskbar once core shell & tray are ready
    if (app.cfg.hideNativeTaskbar) {
        app.taskbar.SetHidden(true);
    } else {
        app.taskbar.TryRetryPendingRestore();
    }

    HWINEVENTHOOK taskbarShowHook = SetWinEventHook(
        EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, nullptr, TaskbarShowEventProc,
        0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    if (taskbarShowHook) UnhookWinEvent(taskbarShowHook);
    app.taskbar.RestoreOriginalState();
    app.settings.Destroy();
    app.tray.Destroy();
    app.widgets.Destroy();
    app.topbar.Destroy();
    app.dock.Destroy();
    app.wallpaper.Destroy();
    app.gfx.Shutdown();
    g_appCtx = nullptr;
    CoUninitialize();
    if (hMutex) CloseHandle(hMutex);
    return static_cast<int>(msg.wParam);
}
