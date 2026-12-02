#include "settings_window.h"
#include "autostart.h"
#include "tokens.h"
#include <commctrl.h>
#include <commdlg.h>
#include <dwmapi.h>
#include <uxtheme.h>
#include <psapi.h>
#include <cstdio>
#include <cstring>
#include <cmath>

namespace tao::settings {

namespace {

constexpr int kIdTabBase = 100;
constexpr int kIdCommitBase = 200;
constexpr int kIdBtnBrowseImg = 301;
constexpr int kIdBtnOpenStudio = 302;
constexpr int kIdBtnCheckUpdate = 303;
constexpr int kIdBtnClose = 304;
constexpr int kIdBtnApplyText = 305;

const wchar_t* kTabNames[10] = {
    L"常规设置",
    L"顶部状态栏",
    L"Dock 程序坞",
    L"桌面组件",
    L"桌面微网格",
    L"神奇效果 Genie",
    L"动态壁纸",
    L"全局快捷键",
    L"魔法组件 / API",
    L"关于与诊断"
};

} // namespace

bool SettingsWindow::ShowOrFocus(
    HINSTANCE hInst, HWND ownerNotify, const AppConfig& cfg,
    ConfigAppliedCallback onApplied, CheckUpdatesCallback onCheckUpdate,
    OpenMagicStudioCallback onOpenStudio, void* ctx) noexcept {

    m_hInst = hInst;
    m_notifyHwnd = ownerNotify;
    m_cfg = cfg;
    m_onApplied = onApplied;
    m_onCheckUpdate = onCheckUpdate;
    m_onOpenStudio = onOpenStudio;
    m_ctx = ctx;

    if (m_hwnd && IsWindow(m_hwnd)) {
        SyncFromConfig(cfg);
        RefreshDiagnosticsText();
        ShowWindow(m_hwnd, SW_SHOW);
        SetForegroundWindow(m_hwnd);
        return true;
    }

    INITCOMMONCONTROLSEX icc{ sizeof(icc), ICC_BAR_CLASSES };
    InitCommonControlsEx(&icc);

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeSettings10Tab";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hIcon = LoadIconW(hInst, MAKEINTRESOURCEW(101));
    wc.hIconSm = wc.hIcon;
    RegisterClassExW(&wc);

    m_dpiScale = static_cast<float>(GetDpiForSystem()) / 96.0f;
    if (m_dpiScale < 0.75f) m_dpiScale = 1.0f;
    auto px = [this](int dip) noexcept { return static_cast<int>(dip * m_dpiScale + 0.5f); };

    m_bgBrush = CreateSolidBrush(RGB(13, 17, 30));
    m_sideBrush = CreateSolidBrush(RGB(9, 12, 22));
    m_fontTitle = CreateFontW(-px(18), 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
    m_fontBody = CreateFontW(-px(13), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");

    int winW = px(760);
    int winH = px(520);
    int winX = CW_USEDEFAULT, winY = CW_USEDEFAULT;
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    if (GetMonitorInfoW(mon, &mi)) {
        winX = mi.rcWork.left + ((mi.rcWork.right - mi.rcWork.left) - winW) / 2;
        winY = mi.rcWork.top + ((mi.rcWork.bottom - mi.rcWork.top) - winH) / 2;
    }

    m_hwnd = CreateWindowExW(
        0, wc.lpszClassName, L"TaoView v3 设置中心",
        WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX,
        winX, winY, winW, winH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    BOOL darkMode = TRUE;
    DwmSetWindowAttribute(m_hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, &darkMode, sizeof(darkMode));

    CreateControls();
    PopulateFromConfig();
    SwitchTab(0);
    RefreshDiagnosticsText();
    ShowWindow(m_hwnd, SW_SHOW);
    SetForegroundWindow(m_hwnd);
    return true;
}

void SettingsWindow::CreateControls() noexcept {
    auto px = [this](int dip) noexcept { return static_cast<int>(dip * m_dpiScale + 0.5f); };
    auto add = [&](int tab, const wchar_t* cls, const wchar_t* txt, DWORD style,
                   int x, int y, int w, int h, int id, HFONT f = nullptr) -> HWND {
        HWND c = CreateWindowExW(0, cls, txt, WS_CHILD | WS_VISIBLE | style, px(x), px(y), px(w), px(h), m_hwnd,
                                 reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)), m_hInst, nullptr);
        if (c) {
            SendMessageW(c, WM_SETFONT, reinterpret_cast<WPARAM>(f ? f : m_fontBody), TRUE);
            if (_wcsicmp(cls, L"BUTTON") == 0 && (style & BS_AUTOCHECKBOX) == BS_AUTOCHECKBOX) {
                // Disable light-mode UxTheme text override so WM_CTLCOLORSTATIC renders crisp light text on dark navy
                SetWindowTheme(c, L"", L"");
            }
            if (tab >= 0 && tab < 10 && m_tabCtrlCounts[tab] < 16) {
                m_tabCtrls[tab][m_tabCtrlCounts[tab]++] = c;
            }
        }
        return c;
    };

    // Left 10-tab navigation sidebar
    for (int i = 0; i < 10; ++i) {
        m_tabBtns[i] = add(-1, L"BUTTON", kTabNames[i], BS_PUSHBUTTON, 14, 18 + i * 40, 148, 34, kIdTabBase + i);
    }

    const int cx = 186;
    // Tab 0: General
    add(0, L"STATIC", L"常规设置", 0, cx, 18, 300, 28, 0, m_fontTitle);
    m_chkAutoStart = add(0, L"BUTTON", L"开机自动启动 TaoView", BS_AUTOCHECKBOX, cx, 60, 320, 24, kIdCommitBase + 1);
    m_chkHideTaskbar = add(0, L"BUTTON", L"隐藏 Windows 原生任务栏（退出自动恢复）", BS_AUTOCHECKBOX, cx, 94, 380, 24, kIdCommitBase + 2);
    m_chkPauseFullscreen = add(0, L"BUTTON", L"全屏应用/游戏时暂停动态壁纸", BS_AUTOCHECKBOX, cx, 128, 360, 24, kIdCommitBase + 3);
    m_chkCleanRecycle = add(0, L"BUTTON", L"磁盘清理时一并清空回收站", BS_AUTOCHECKBOX, cx, 162, 340, 24, kIdCommitBase + 4);
    m_chkAutoUpdate = add(0, L"BUTTON", L"自动检测 GitHub 新版本", BS_AUTOCHECKBOX, cx, 196, 320, 24, kIdCommitBase + 5);
    add(0, L"STATIC", L"玻璃表面透明度:", 0, cx, 240, 130, 22, 0);
    m_trkOpacity = add(0, TRACKBAR_CLASSW, L"", TBS_HORZ | TBS_AUTOTICKS, cx + 135, 236, 220, 28, kIdCommitBase + 6);
    SendMessageW(m_trkOpacity, TBM_SETRANGE, TRUE, MAKELPARAM(40, 95));
    m_lblOpacityVal = add(0, L"STATIC", L"72%", 0, cx + 365, 240, 60, 22, 0);

    // Tab 1: TopBar
    add(1, L"STATIC", L"顶部状态栏 TopBar", 0, cx, 18, 300, 28, 0, m_fontTitle);
    m_chkTopBar = add(1, L"BUTTON", L"启用顶部状态栏（含硬件弹窗与农历）", BS_AUTOCHECKBOX, cx, 60, 360, 24, kIdCommitBase + 10);
    m_chkReserveWork = add(1, L"BUTTON", L"注册 AppBar 工作区避让（防止窗口被遮挡）", BS_AUTOCHECKBOX, cx, 94, 380, 24, kIdCommitBase + 11);
    add(1, L"STATIC", L"品牌文字:", 0, cx, 138, 86, 22, 0);
    m_edtBrand = add(1, L"EDIT", L"", WS_BORDER | ES_AUTOHSCROLL, cx + 90, 134, 180, 26, kIdCommitBase + 12);
    add(1, L"BUTTON", L"应用文字", BS_PUSHBUTTON, cx + 280, 134, 88, 26, kIdBtnApplyText);
    add(1, L"STATIC", L"状态栏高度:", 0, cx, 180, 90, 22, 0);
    m_trkTopBarH = add(1, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 96, 176, 200, 28, kIdCommitBase + 13);
    SendMessageW(m_trkTopBarH, TBM_SETRANGE, TRUE, MAKELPARAM(28, 44));
    m_lblTopBarH = add(1, L"STATIC", L"32 DIP", 0, cx + 306, 180, 70, 22, 0);

    // Tab 2: Dock
    add(2, L"STATIC", L"Dock 程序坞", 0, cx, 18, 300, 28, 0, m_fontTitle);
    m_chkDock = add(2, L"BUTTON", L"启用底部液态玻璃 Dock", BS_AUTOCHECKBOX, cx, 60, 320, 24, kIdCommitBase + 20);
    m_chkDockAutoHide = add(2, L"BUTTON", L"自动隐藏 Dock", BS_AUTOCHECKBOX, cx, 94, 280, 24, kIdCommitBase + 21);
    m_chkDockStart = add(2, L"BUTTON", L"显示开始菜单按钮（悬浮在 Dock 上方）", BS_AUTOCHECKBOX, cx, 128, 360, 24, kIdCommitBase + 22);
    m_chkDockTray = add(2, L"BUTTON", L"显示系统托盘展开按钮", BS_AUTOCHECKBOX, cx, 162, 320, 24, kIdCommitBase + 23);
    m_chkMag = add(2, L"BUTTON", L"启用悬停波浪放大效果 (±2 邻居)", BS_AUTOCHECKBOX, cx, 196, 320, 24, kIdCommitBase + 24);
    add(2, L"STATIC", L"放大倍率:", 0, cx, 236, 86, 22, 0);
    m_trkMag = add(2, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 92, 232, 220, 28, kIdCommitBase + 25);
    SendMessageW(m_trkMag, TBM_SETRANGE, TRUE, MAKELPARAM(110, 135));
    m_lblMagVal = add(2, L"STATIC", L"1.25x", 0, cx + 322, 236, 64, 22, 0);

    // Tab 3: Widgets
    add(3, L"STATIC", L"桌面组件（11 张内置卡片）", 0, cx, 18, 360, 28, 0, m_fontTitle);
    m_chkWidgets = add(3, L"BUTTON", L"启用桌面组件画布", BS_AUTOCHECKBOX, cx, 60, 320, 24, kIdCommitBase + 30);
    m_chkWidgetsLock = add(3, L"BUTTON", L"锁定卡片位置", BS_AUTOCHECKBOX, cx, 94, 280, 24, kIdCommitBase + 31);
    add(3, L"STATIC", L"天气城市:", 0, cx, 138, 86, 22, 0);
    m_edtWeatherCity = add(3, L"EDIT", L"", WS_BORDER | ES_AUTOHSCROLL, cx + 90, 134, 180, 26, kIdCommitBase + 32);
    add(3, L"BUTTON", L"更新城市", BS_PUSHBUTTON, cx + 280, 134, 88, 26, kIdBtnApplyText);

    // Tab 4: DesktopZones
    add(4, L"STATIC", L"桌面微网格与图标", 0, cx, 18, 320, 28, 0, m_fontTitle);
    m_chkZones = add(4, L"BUTTON", L"启用 16px 微网格桌面模式（单行 '+' 图标标签 + 悬浮完整展开）", BS_AUTOCHECKBOX, cx, 60, 480, 24, kIdCommitBase + 40);
    m_chkHideDeskIcons = add(4, L"BUTTON", L"隐藏 Windows 原生桌面图标并由 TaoView 接管（退出必恢复）", BS_AUTOCHECKBOX, cx, 96, 480, 24, kIdCommitBase + 41);

    // Tab 5: Genie
    add(5, L"STATIC", L"神奇效果 Genie 动画", 0, cx, 18, 320, 28, 0, m_fontTitle);
    m_chkGenie = add(5, L"BUTTON", L"启用最小化/还原 DComp Bezier 网格吸入动画", BS_AUTOCHECKBOX, cx, 60, 420, 24, kIdCommitBase + 50);

    // Tab 6: Wallpaper
    add(6, L"STATIC", L"动态壁纸 (DirectComposition Flip-Model)", 0, cx, 18, 420, 28, 0, m_fontTitle);
    m_chkWall = add(6, L"BUTTON", L"启用动态/自定义桌面壁纸", BS_AUTOCHECKBOX, cx, 56, 300, 24, kIdCommitBase + 60);
    add(6, L"STATIC", L"预设模式:", 0, cx, 94, 80, 22, 0);
    m_cmbPreset = add(6, L"COMBOBOX", L"", CBS_DROPDOWNLIST | WS_VSCROLL, cx + 86, 90, 210, 120, kIdCommitBase + 61);
    SendMessageW(m_cmbPreset, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"Orbit Wave 流体星轨"));
    SendMessageW(m_cmbPreset, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"自定义静态图片"));
    SendMessageW(m_cmbPreset, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"纯色极暗背景"));
    add(6, L"STATIC", L"图片路径:", 0, cx, 134, 80, 22, 0);
    m_edtCustomImg = add(6, L"EDIT", L"", WS_BORDER | ES_AUTOHSCROLL, cx + 86, 130, 310, 26, kIdCommitBase + 62);
    add(6, L"BUTTON", L"浏览...", BS_PUSHBUTTON, cx + 404, 130, 74, 26, kIdBtnBrowseImg);
    add(6, L"STATIC", L"动画速率:", 0, cx, 174, 80, 22, 0);
    m_trkSpeed = add(6, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 86, 170, 220, 28, kIdCommitBase + 63);
    SendMessageW(m_trkSpeed, TBM_SETRANGE, TRUE, MAKELPARAM(20, 250));
    m_lblSpeedVal = add(6, L"STATIC", L"1.0x", 0, cx + 314, 174, 60, 22, 0);
    add(6, L"STATIC", L"亮度:", 0, cx, 214, 80, 22, 0);
    m_trkBright = add(6, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 86, 210, 220, 28, kIdCommitBase + 64);
    SendMessageW(m_trkBright, TBM_SETRANGE, TRUE, MAKELPARAM(30, 150));
    m_lblBrightVal = add(6, L"STATIC", L"1.0x", 0, cx + 314, 214, 60, 22, 0);
    m_chkCursor = add(6, L"BUTTON", L"启用鼠标光标交互波纹", BS_AUTOCHECKBOX, cx, 254, 280, 24, kIdCommitBase + 65);

    // Tab 7: Hotkeys
    add(7, L"STATIC", L"全局快捷键", 0, cx, 18, 300, 28, 0, m_fontTitle);
    add(7, L"STATIC", L"桌面上一页:  Ctrl + Alt + Left\r\n桌面下一页:  Ctrl + Alt + Right\r\n快速设置:    托盘图标 / 顶栏 Brand", 0, cx, 64, 440, 120, 0);

    // Tab 8: MagicWidgets & Local API
    add(8, L"STATIC", L"魔法组件与本地 Loopback API", 0, cx, 18, 380, 28, 0, m_fontTitle);
    add(8, L"BUTTON", L"打开 Magic Studio 工作台...", BS_PUSHBUTTON, cx, 60, 220, 32, kIdBtnOpenStudio);
    m_chkLocalApi = add(8, L"BUTTON", L"启用 127.0.0.1 本地 API (Bearer Token + NTFS 用户 ACL)", BS_AUTOCHECKBOX, cx, 110, 440, 24, kIdCommitBase + 80);
    add(8, L"STATIC", L"监听端口:", 0, cx, 150, 80, 22, 0);
    m_edtApiPort = add(8, L"EDIT", L"29760", WS_BORDER | ES_NUMBER, cx + 86, 146, 100, 26, kIdCommitBase + 81);
    add(8, L"BUTTON", L"应用端口", BS_PUSHBUTTON, cx + 196, 146, 84, 26, kIdBtnApplyText);

    // Tab 9: About & Diagnostics
    add(9, L"STATIC", L"关于 TaoView v3 Native C++20", 0, cx, 18, 380, 28, 0, m_fontTitle);
    m_chkSilentConsole = add(9, L"BUTTON", L"启用后台静默控制台拦截（保留用户主动打开的终端）", BS_AUTOCHECKBOX, cx, 60, 450, 24, kIdCommitBase + 90);
    m_lblDiag = add(9, L"STATIC", L"正在采集实时性能诊断...", 0, cx, 100, 500, 120, 0);
    add(9, L"BUTTON", L"立即检测更新", BS_PUSHBUTTON, cx, 236, 140, 32, kIdBtnCheckUpdate);

    // Global bottom close button
    add(-1, L"BUTTON", L"关闭", BS_PUSHBUTTON, 636, 434, 92, 32, kIdBtnClose);
}

void SettingsWindow::SwitchTab(int tabIdx) noexcept {
    if (tabIdx < 0 || tabIdx >= 10) return;
    m_activeTab = tabIdx;
    for (int t = 0; t < 10; ++t) {
        int cmd = (t == tabIdx) ? SW_SHOW : SW_HIDE;
        for (int i = 0; i < m_tabCtrlCounts[t]; ++i) {
            if (m_tabCtrls[t][i]) ShowWindow(m_tabCtrls[t][i], cmd);
        }
    }
    if (tabIdx == 9) RefreshDiagnosticsText();
}

void SettingsWindow::RefreshDiagnosticsText() noexcept {
    if (!m_lblDiag) return;
    PROCESS_MEMORY_COUNTERS_EX pmc{};
    pmc.cb = sizeof(pmc);
    GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&pmc), sizeof(pmc));
    double wsMb = static_cast<double>(pmc.WorkingSetSize) / (1024.0 * 1024.0);
    double privMb = static_cast<double>(pmc.PrivateUsage) / (1024.0 * 1024.0);
    wchar_t buf[512];
    std::swprintf(buf, _countof(buf),
        L"版本: TaoView v%s (纯 C++20 / DirectComposition / Direct2D / D3D11)\r\n"
        L"实时内存占用: 工作集 %.1f MB  |  私有提交 %.1f MB\r\n"
        L"配置兼容: SchemaVersion 5 无损双向兼容 v2.4.7\r\n"
        L"壁纸引擎: DirectComposition Flip-Model SwapChain (Win11 26200 原生适配)",
        tokens::kVersionW, wsMb, privMb);
    SetWindowTextW(m_lblDiag, buf);
}

void SettingsWindow::PopulateFromConfig() noexcept {
    m_populating = true;
    auto setChk = [](HWND h, bool v) { if (h) SendMessageW(h, BM_SETCHECK, v ? BST_CHECKED : BST_UNCHECKED, 0); };

    setChk(m_chkAutoStart, m_cfg.autoStart);
    setChk(m_chkHideTaskbar, m_cfg.hideNativeTaskbar);
    setChk(m_chkPauseFullscreen, m_cfg.pauseOnFullscreen);
    setChk(m_chkCleanRecycle, m_cfg.cleanRecycleBinOnDiskClean);
    setChk(m_chkAutoUpdate, m_cfg.autoCheckUpdates);
    int op = static_cast<int>(m_cfg.glassOpacity * 100.0 + 0.5);
    if (m_trkOpacity) SendMessageW(m_trkOpacity, TBM_SETPOS, TRUE, op);
    wchar_t numBuf[32];
    std::swprintf(numBuf, _countof(numBuf), L"%d%%", op);
    if (m_lblOpacityVal) SetWindowTextW(m_lblOpacityVal, numBuf);

    setChk(m_chkTopBar, m_cfg.topBarEnabled);
    setChk(m_chkReserveWork, m_cfg.topBarReserveWorkArea);
    if (m_edtBrand) SetWindowTextW(m_edtBrand, m_cfg.topBarBrandText);
    if (m_trkTopBarH) SendMessageW(m_trkTopBarH, TBM_SETPOS, TRUE, m_cfg.topBarHeight);
    std::swprintf(numBuf, _countof(numBuf), L"%d DIP", m_cfg.topBarHeight);
    if (m_lblTopBarH) SetWindowTextW(m_lblTopBarH, numBuf);

    setChk(m_chkDock, m_cfg.dockEnabled);
    setChk(m_chkDockAutoHide, m_cfg.dockAutoHide);
    setChk(m_chkDockStart, m_cfg.dockShowStartButton);
    setChk(m_chkDockTray, m_cfg.dockShowTrayButton);
    setChk(m_chkMag, m_cfg.dockEnableMagnification);
    int magP = static_cast<int>(m_cfg.dockMagnificationScale * 100.0f + 0.5f);
    if (m_trkMag) SendMessageW(m_trkMag, TBM_SETPOS, TRUE, magP);
    std::swprintf(numBuf, _countof(numBuf), L"%.2fx", m_cfg.dockMagnificationScale);
    if (m_lblMagVal) SetWindowTextW(m_lblMagVal, numBuf);

    setChk(m_chkWidgets, m_cfg.widgetsEnabled);
    setChk(m_chkWidgetsLock, m_cfg.widgetsLocked);
    if (m_edtWeatherCity) SetWindowTextW(m_edtWeatherCity, m_cfg.weatherCity);

    setChk(m_chkZones, m_cfg.desktopZonesEnabled);
    setChk(m_chkHideDeskIcons, m_cfg.hideNativeDesktopIcons);
    setChk(m_chkGenie, m_cfg.genieEnabled);

    setChk(m_chkWall, m_cfg.wallpaperEnabled);
    int presetIdx = 0;
    if (_wcsicmp(m_cfg.wallpaperPreset, L"custom") == 0) presetIdx = 1;
    else if (_wcsicmp(m_cfg.wallpaperPreset, L"solid") == 0) presetIdx = 2;
    if (m_cmbPreset) SendMessageW(m_cmbPreset, CB_SETCURSEL, presetIdx, 0);
    if (m_edtCustomImg) SetWindowTextW(m_edtCustomImg, m_cfg.customImagePath);
    if (m_trkSpeed) SendMessageW(m_trkSpeed, TBM_SETPOS, TRUE, static_cast<int>(m_cfg.wallpaperSpeed * 100.0f + 0.5f));
    std::swprintf(numBuf, _countof(numBuf), L"%.2fx", m_cfg.wallpaperSpeed);
    if (m_lblSpeedVal) SetWindowTextW(m_lblSpeedVal, numBuf);
    if (m_trkBright) SendMessageW(m_trkBright, TBM_SETPOS, TRUE, static_cast<int>(m_cfg.wallpaperBrightness * 100.0f + 0.5f));
    std::swprintf(numBuf, _countof(numBuf), L"%.2fx", m_cfg.wallpaperBrightness);
    if (m_lblBrightVal) SetWindowTextW(m_lblBrightVal, numBuf);
    setChk(m_chkCursor, m_cfg.wallpaperCursorInteractive);

    setChk(m_chkLocalApi, m_cfg.localApiEnabled);
    std::swprintf(numBuf, _countof(numBuf), L"%d", m_cfg.localApiPort);
    if (m_edtApiPort) SetWindowTextW(m_edtApiPort, numBuf);

    setChk(m_chkSilentConsole, m_cfg.silentConsoleEnabled);
    m_populating = false;
}

void SettingsWindow::CommitControlsToConfig() noexcept {
    if (m_populating) return;
    auto getChk = [](HWND h) { return h && (SendMessageW(h, BM_GETCHECK, 0, 0) == BST_CHECKED); };

    bool prevAuto = m_cfg.autoStart;
    m_cfg.autoStart = getChk(m_chkAutoStart);
    if (m_cfg.autoStart != prevAuto) SetAutoStartEnabled(m_cfg.autoStart);

    m_cfg.hideNativeTaskbar = getChk(m_chkHideTaskbar);
    m_cfg.pauseOnFullscreen = getChk(m_chkPauseFullscreen);
    m_cfg.cleanRecycleBinOnDiskClean = getChk(m_chkCleanRecycle);
    m_cfg.autoCheckUpdates = getChk(m_chkAutoUpdate);
    if (m_trkOpacity) {
        int op = static_cast<int>(SendMessageW(m_trkOpacity, TBM_GETPOS, 0, 0));
        m_cfg.glassOpacity = static_cast<double>(op) / 100.0;
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%d%%", op);
        if (m_lblOpacityVal) SetWindowTextW(m_lblOpacityVal, b);
    }

    m_cfg.topBarEnabled = getChk(m_chkTopBar);
    m_cfg.topBarReserveWorkArea = getChk(m_chkReserveWork);
    if (m_edtBrand) GetWindowTextW(m_edtBrand, m_cfg.topBarBrandText, _countof(m_cfg.topBarBrandText));
    if (m_trkTopBarH) {
        m_cfg.topBarHeight = static_cast<int>(SendMessageW(m_trkTopBarH, TBM_GETPOS, 0, 0));
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%d DIP", m_cfg.topBarHeight);
        if (m_lblTopBarH) SetWindowTextW(m_lblTopBarH, b);
    }

    m_cfg.dockEnabled = getChk(m_chkDock);
    m_cfg.dockAutoHide = getChk(m_chkDockAutoHide);
    m_cfg.dockShowStartButton = getChk(m_chkDockStart);
    m_cfg.dockShowTrayButton = getChk(m_chkDockTray);
    m_cfg.dockEnableMagnification = getChk(m_chkMag);
    if (m_trkMag) {
        m_cfg.dockMagnificationScale = static_cast<float>(SendMessageW(m_trkMag, TBM_GETPOS, 0, 0)) / 100.0f;
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%.2fx", m_cfg.dockMagnificationScale);
        if (m_lblMagVal) SetWindowTextW(m_lblMagVal, b);
    }

    m_cfg.widgetsEnabled = getChk(m_chkWidgets);
    m_cfg.widgetsLocked = getChk(m_chkWidgetsLock);
    if (m_edtWeatherCity) GetWindowTextW(m_edtWeatherCity, m_cfg.weatherCity, _countof(m_cfg.weatherCity));

    m_cfg.desktopZonesEnabled = getChk(m_chkZones);
    m_cfg.hideNativeDesktopIcons = getChk(m_chkHideDeskIcons);
    m_cfg.genieEnabled = getChk(m_chkGenie);

    m_cfg.wallpaperEnabled = getChk(m_chkWall);
    if (m_cmbPreset) {
        int p = static_cast<int>(SendMessageW(m_cmbPreset, CB_GETCURSEL, 0, 0));
        std::wcscpy(m_cfg.wallpaperPreset, p == 1 ? L"custom" : (p == 2 ? L"solid" : L"orbit-wave"));
    }
    if (m_edtCustomImg) GetWindowTextW(m_edtCustomImg, m_cfg.customImagePath, _countof(m_cfg.customImagePath));
    if (m_trkSpeed) {
        m_cfg.wallpaperSpeed = static_cast<float>(SendMessageW(m_trkSpeed, TBM_GETPOS, 0, 0)) / 100.0f;
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%.2fx", m_cfg.wallpaperSpeed);
        if (m_lblSpeedVal) SetWindowTextW(m_lblSpeedVal, b);
    }
    if (m_trkBright) {
        m_cfg.wallpaperBrightness = static_cast<float>(SendMessageW(m_trkBright, TBM_GETPOS, 0, 0)) / 100.0f;
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%.2fx", m_cfg.wallpaperBrightness);
        if (m_lblBrightVal) SetWindowTextW(m_lblBrightVal, b);
    }
    m_cfg.wallpaperCursorInteractive = getChk(m_chkCursor);

    m_cfg.localApiEnabled = getChk(m_chkLocalApi);
    if (m_edtApiPort) {
        wchar_t pbuf[16]{};
        GetWindowTextW(m_edtApiPort, pbuf, _countof(pbuf));
        int port = _wtoi(pbuf);
        if (port >= 1024 && port <= 65500) m_cfg.localApiPort = port;
    }

    m_cfg.silentConsoleEnabled = getChk(m_chkSilentConsole);

    SaveConfig(m_cfg);
    if (m_onApplied) m_onApplied(m_ctx, m_cfg);
}

void SettingsWindow::SyncFromConfig(const AppConfig& cfg) noexcept {
    m_cfg = cfg;
    if (m_hwnd && IsWindow(m_hwnd)) PopulateFromConfig();
}

void SettingsWindow::Destroy() noexcept {
    if (m_hwnd) { DestroyWindow(m_hwnd); m_hwnd = nullptr; }
    if (m_fontTitle) { DeleteObject(m_fontTitle); m_fontTitle = nullptr; }
    if (m_fontBody) { DeleteObject(m_fontBody); m_fontBody = nullptr; }
    if (m_bgBrush) { DeleteObject(m_bgBrush); m_bgBrush = nullptr; }
    if (m_sideBrush) { DeleteObject(m_sideBrush); m_sideBrush = nullptr; }
}

LRESULT CALLBACK SettingsWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<SettingsWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    switch (msg) {
    case WM_CTLCOLORSTATIC:
    case WM_CTLCOLORBTN: {
        HDC hdc = reinterpret_cast<HDC>(wp);
        SetTextColor(hdc, RGB(236, 240, 248));
        SetBkColor(hdc, RGB(13, 17, 30));
        return reinterpret_cast<LRESULT>(self->m_bgBrush);
    }
    case WM_ERASEBKGND: {
        HDC hdc = reinterpret_cast<HDC>(wp);
        RECT rc{};
        GetClientRect(hwnd, &rc);
        FillRect(hdc, &rc, self->m_bgBrush);
        RECT side{ 0, 0, static_cast<LONG>(174.0f * self->m_dpiScale + 0.5f), rc.bottom };
        FillRect(hdc, &side, self->m_sideBrush);
        return 1;
    }
    case WM_HSCROLL:
        self->CommitControlsToConfig();
        return 0;
    case WM_COMMAND: {
        int id = LOWORD(wp);
        int code = HIWORD(wp);
        if (id >= kIdTabBase && id < kIdTabBase + 10) {
            self->SwitchTab(id - kIdTabBase);
            return 0;
        }
        if (id == kIdBtnClose) { ShowWindow(hwnd, SW_HIDE); return 0; }
        if (id == kIdBtnCheckUpdate && self->m_onCheckUpdate) { self->m_onCheckUpdate(self->m_ctx); return 0; }
        if (id == kIdBtnOpenStudio && self->m_onOpenStudio) { self->m_onOpenStudio(self->m_ctx); return 0; }
        if (id == kIdBtnApplyText) { self->CommitControlsToConfig(); return 0; }
        if (id == kIdBtnBrowseImg) {
            wchar_t path[512]{};
            OPENFILENAMEW ofn{};
            ofn.lStructSize = sizeof(ofn);
            ofn.hwndOwner = hwnd;
            ofn.lpstrFilter = L"图片文件 (*.png;*.jpg;*.jpeg;*.bmp;*.webp)\0*.png;*.jpg;*.jpeg;*.bmp;*.webp\0";
            ofn.lpstrFile = path;
            ofn.nMaxFile = _countof(path);
            ofn.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST;
            if (GetOpenFileNameW(&ofn) && path[0]) {
                SetWindowTextW(self->m_edtCustomImg, path);
                SendMessageW(self->m_cmbPreset, CB_SETCURSEL, 1, 0);
                self->CommitControlsToConfig();
            }
            return 0;
        }
        if (id >= kIdCommitBase && id < kIdCommitBase + 100 &&
            (code == BN_CLICKED || code == CBN_SELCHANGE)) {
            self->CommitControlsToConfig();
        }
        return 0;
    }
    case WM_CLOSE:
        ShowWindow(hwnd, SW_HIDE);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::settings
