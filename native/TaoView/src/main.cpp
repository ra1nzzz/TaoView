#include "tokens.h"
#include "silent_run.h"
#include "config.h"
#include "backup_store.h"
#include "desktop_icons.h"
#include "hotkey_manager.h"
#include "glass_surface.h"
#include "wallpaper_window.h"
#include "dock_window.h"
#include "topbar_window.h"
#include "widgets_window.h"
#include "settings_window.h"
#include "tray_icon.h"
#include "taskbar_helper.h"
#include "updater.h"
#include "magic_core.h"
#include "magic_studio.h"
#include "local_api.h"
#include "silent_console.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <psapi.h>
#include <shellapi.h>
#include <cstdio>
#include <cstring>

namespace {

constexpr int kHkPrevPage = 101;
constexpr int kHkNextPage = 102;

struct AppContext {
    HINSTANCE hInst = nullptr;
    tao::AppConfig cfg{};
    wchar_t dataDir[MAX_PATH]{};
    wchar_t backupPath[MAX_PATH]{};

    tao::gfx::SharedGfxDevice gfx;
    tao::taskbar::TaskbarHelper taskbar;
    tao::DesktopIconsToggle desktopIcons;
    tao::GlobalHotkeyManager hotkeys;
    tao::console::SilentConsoleService silentConsole;
    tao::magic::MagicWidgetService magicSvc;
    tao::api::LocalApiServer localApi;

    tao::wallpaper::WallpaperWindow wallpaper;
    tao::dock::DockWindow dock;
    tao::topbar::TopBarWindow topbar;
    tao::widgets::WidgetsWindow widgets;
    tao::settings::SettingsWindow settings;
    tao::magic::MagicStudioWindow magicStudio;
    tao::tray::TrayIconHost tray;
};

AppContext* g_appCtx = nullptr;

void TrimOwnWorkingSet() noexcept {
    // Release cold startup pages so idle working set stays well below 40 MB target
    SetProcessWorkingSetSizeEx(GetCurrentProcess(), static_cast<SIZE_T>(-1), static_cast<SIZE_T>(-1), 0);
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

void OnMagicChanged(void* ctx) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app) return;
    // Marshal onto UI thread so LocalApiServer background thread never invokes D2D/DComp directly
    if (app->tray.Hwnd() && IsWindow(app->tray.Hwnd())) {
        PostMessageW(app->tray.Hwnd(), tao::gfx::kMsgGraphicsDeviceLost + 2, 0, 0);
    }
}

void OpenMagicStudioAction(void* ctx) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app) return;
    app->magicStudio.ShowOrFocus(app->hInst, &app->magicSvc, OnMagicChanged, app);
}

void ApplyConfigEverywhere(void* ctx, const tao::AppConfig& updated) {
    auto* app = static_cast<AppContext*>(ctx);
    if (!app) return;
    app->cfg = updated;
    app->taskbar.SetHidden(app->cfg.hideNativeTaskbar, app->backupPath);
    app->desktopIcons.SetNativeDesktopIconsVisible(!app->cfg.hideNativeDesktopIcons, app->backupPath);
    app->silentConsole.SetEnabled(app->cfg.silentConsoleEnabled);
    if (app->cfg.localApiEnabled) {
        if (!app->localApi.Status().isRunning || app->localApi.Status().port != app->cfg.localApiPort) {
            app->localApi.Start(app->dataDir, app->cfg.localApiPort, &app->magicSvc, OnMagicChanged, app);
        }
    } else {
        app->localApi.Stop();
    }
    app->wallpaper.ApplyConfig(app->cfg);
    app->dock.ApplyConfig(app->cfg);
    app->topbar.ApplyConfig(app->cfg);
    app->widgets.ApplyConfig(app->cfg);
}

void CheckUpdatesAction(void* ctx) {
    (void)ctx;
    tao::updater::ReleaseInfo rel{};
    if (tao::updater::CheckLatestUpdateWinHttp(L"ra1nzzz/TaoView", &rel) &&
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
                                  ApplyConfigEverywhere, CheckUpdatesAction, OpenMagicStudioAction,
                                  app, &app->localApi);
        break;
    case tao::tray::kCmdOpenMagicStudio:
        OpenMagicStudioAction(app);
        break;
    case tao::tray::kCmdMagicChanged:
    case tao::tray::kCmdReloadWidgets:
        app->widgets.ReloadCardsAndIcons();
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
        app->taskbar.SetHidden(app->cfg.hideNativeTaskbar, app->backupPath);
        app->settings.SyncFromConfig(app->cfg);
        break;
    case tao::tray::kCmdToggleNativeIcons:
        app->cfg.hideNativeDesktopIcons = !app->cfg.hideNativeDesktopIcons;
        tao::SaveConfig(app->cfg);
        app->desktopIcons.SetNativeDesktopIconsVisible(!app->cfg.hideNativeDesktopIcons, app->backupPath);
        app->settings.SyncFromConfig(app->cfg);
        break;
    case tao::tray::kCmdReattachLayers:
        app->wallpaper.ReattachAndRefresh();
        app->widgets.ReloadCardsAndIcons();
        app->topbar.ApplyConfig(app->cfg);
        app->dock.ApplyConfig(app->cfg);
        break;
    case tao::tray::kCmdResetLayout:
        tao::ResetDesktopLayoutInConfig();
        app->widgets.ReloadCardsAndIcons();
        break;
    case tao::tray::kCmdResetDefaults:
        tao::InitDefaultConfig(&app->cfg);
        tao::ResetDesktopLayoutInConfig();
        tao::SaveConfig(app->cfg);
        ApplyConfigEverywhere(app, app->cfg);
        app->settings.SyncFromConfig(app->cfg);
        break;
    case tao::tray::kCmdTaskbarCreatedEvent:
        app->taskbar.EnsureHiddenIfEnabled();
        app->wallpaper.ReattachAndRefresh();
        break;
    case tao::tray::kCmdCheckUpdate:
        CheckUpdatesAction(app);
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

int RunSmokeTest(HINSTANCE hInst, LARGE_INTEGER qpcFreq, LARGE_INTEGER qpcEntry) noexcept {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    AppContext app{};
    app.hInst = hInst;
    tao::GetConfigDirectory(app.dataDir, MAX_PATH);
    tao::LoadOrMigrateConfig(&app.cfg);
    app.magicSvc.Initialize(app.dataDir);

    tao::wallpaper::NoGpuReport gpuRep{};
    bool noGpu = tao::wallpaper::DetectNoGpuEnvironment(&gpuRep);
    bool gfxOk = app.gfx.Initialize();
    bool uiOk = false;
    if (gfxOk) {
        bool d = app.dock.Create(hInst, &app.gfx, nullptr, app.cfg);
        bool t = app.topbar.Create(hInst, &app.gfx, nullptr, app.cfg);
        bool w = app.widgets.Create(hInst, &app.gfx, nullptr, &app.cfg, &app.magicSvc,
                                    OnWallpaperChangedFromWidget, OpenMagicStudioAction, &app);
        uiOk = d && t && w;
    }

    TrimOwnWorkingSet();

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
    g_appCtx = &app;
    app.hInst = hInst;
    tao::GetConfigDirectory(app.dataDir, MAX_PATH);
    std::swprintf(app.backupPath, _countof(app.backupPath), L"%s\\backup.json", app.dataDir);
    tao::LoadOrMigrateConfig(&app.cfg);

    // M5: Initialize MagicWidgetService + v2.4.2 orphan DesktopCardConfig self-heal
    app.magicSvc.Initialize(app.dataDir);
    app.magicSvc.SelfHealOrphanDesktopCards(app.dataDir);

    if (!app.tray.Create(hInst, OnTrayCommand, &app)) {
        WriteDiagnosticLog("TrayIconHost::Create failed.");
    }
    HWND notifyHwnd = app.tray.Hwnd();

    if (!app.gfx.Initialize()) {
        WriteDiagnosticLog("SharedGfxDevice::Initialize failed; aborting native shell startup.");
        app.tray.Destroy();
        g_appCtx = nullptr;
        CoUninitialize();
        if (hMutex) CloseHandle(hMutex);
        return 1;
    }

    if (!app.wallpaper.Create(hInst, app.cfg)) WriteDiagnosticLog("WallpaperWindow::Create failed.");
    if (!app.dock.Create(hInst, &app.gfx, notifyHwnd, app.cfg)) WriteDiagnosticLog("DockWindow::Create failed.");
    if (!app.topbar.Create(hInst, &app.gfx, notifyHwnd, app.cfg)) WriteDiagnosticLog("TopBarWindow::Create failed.");
    if (!app.widgets.Create(hInst, &app.gfx, notifyHwnd, &app.cfg, &app.magicSvc,
                            OnWallpaperChangedFromWidget, OpenMagicStudioAction, &app)) {
        WriteDiagnosticLog("WidgetsWindow::Create failed.");
    }

    if (notifyHwnd) {
        app.hotkeys.Register(notifyHwnd, kHkPrevPage, L"Ctrl+Alt+Left");
        app.hotkeys.Register(notifyHwnd, kHkNextPage, L"Ctrl+Alt+Right");
    }

    app.taskbar.SetHidden(app.cfg.hideNativeTaskbar, app.backupPath);
    if (app.cfg.hideNativeDesktopIcons) {
        app.desktopIcons.SetNativeDesktopIconsVisible(false, app.backupPath);
    }
    app.silentConsole.SetEnabled(app.cfg.silentConsoleEnabled);
    if (app.cfg.localApiEnabled) {
        app.localApi.Start(app.dataDir, app.cfg.localApiPort, &app.magicSvc, OnMagicChanged, &app);
    }

    HWINEVENTHOOK taskbarShowHook = SetWinEventHook(
        EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, nullptr, TaskbarShowEventProc,
        0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

    TrimOwnWorkingSet();

    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        if (msg.message == WM_HOTKEY) {
            if (msg.wParam == kHkPrevPage) app.widgets.SwitchPage(-1);
            else if (msg.wParam == kHkNextPage) app.widgets.SwitchPage(1);
            continue;
        }
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    if (taskbarShowHook) UnhookWinEvent(taskbarShowHook);
    if (notifyHwnd) app.hotkeys.UnregisterAll(notifyHwnd);
    app.localApi.Stop();
    app.silentConsole.Shutdown();
    app.desktopIcons.RestoreOriginalState(app.backupPath);
    app.taskbar.RestoreOriginalState(app.backupPath);
    app.magicStudio.Destroy();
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
