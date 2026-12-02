#include "settings_window.h"
#include "autostart.h"
#include "json_value.h"
#include "local_api.h"
#include "tokens.h"
#include "tray_icon.h"
#include <commctrl.h>
#include <commdlg.h>
#include <dwmapi.h>
#include <uxtheme.h>
#include <psapi.h>
#include <shellapi.h>
#include <cstdio>
#include <cstring>
#include <cmath>

namespace tao::settings {

namespace {

constexpr int kIdTabBase = 100;
constexpr int kIdCommitBase = 200;
constexpr int kIdCardBase = 350;
constexpr int kIdBtnBrowseImg = 301;
constexpr int kIdBtnOpenStudio = 302;
constexpr int kIdBtnCheckUpdate = 303;
constexpr int kIdBtnClose = 304;
constexpr int kIdBtnApplyText = 305;
constexpr int kIdBtnSafeExit = 306;
constexpr int kIdBtnReattachLayers = 307;
constexpr int kIdBtnResetLayout = 308;
constexpr int kIdBtnResetDefaults = 309;
constexpr int kIdBtnAddDockApp = 310;
constexpr int kIdBtnCopyApiAddr = 311;
constexpr int kIdBtnCopyApiToken = 312;
constexpr int kIdBtnRotateApiToken = 313;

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

bool CopyUtf8ToClipboard(HWND owner, const std::string& utf8) noexcept {
    wchar_t wbuf[512]{};
    json::Utf8ToWide(utf8.c_str(), utf8.size(), wbuf, _countof(wbuf));
    size_t len = std::wcslen(wbuf) + 1;
    if (!OpenClipboard(owner)) return false;
    EmptyClipboard();
    HGLOBAL hMem = GlobalAlloc(GMEM_MOVEABLE, len * sizeof(wchar_t));
    if (hMem) {
        void* dst = GlobalLock(hMem);
        if (dst) {
            std::memcpy(dst, wbuf, len * sizeof(wchar_t));
            GlobalUnlock(hMem);
            SetClipboardData(CF_UNICODETEXT, hMem);
        } else {
            GlobalFree(hMem);
        }
    }
    CloseClipboard();
    return true;
}

} // namespace

bool SettingsWindow::ShowOrFocus(
    HINSTANCE hInst, HWND ownerNotify, const AppConfig& cfg,
    ConfigAppliedCallback onApplied, CheckUpdatesCallback onCheckUpdate,
    OpenMagicStudioCallback onOpenStudio, void* ctx, api::LocalApiServer* localApi) noexcept {

    m_hInst = hInst;
    m_notifyHwnd = ownerNotify;
    m_cfg = cfg;
    m_onApplied = onApplied;
    m_onCheckUpdate = onCheckUpdate;
    m_onOpenStudio = onOpenStudio;
    m_ctx = ctx;
    if (localApi) m_localApi = localApi;

    if (m_hwnd && IsWindow(m_hwnd)) {
        SyncFromConfig(cfg);
        RefreshDiagnosticsText();
        RefreshLocalApiUi();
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

    int winW = px(820);
    int winH = px(580);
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
    RefreshLocalApiUi();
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
            if (tab >= 0 && tab < 10 && m_tabCtrlCounts[tab] < 32) {
                m_tabCtrls[tab][m_tabCtrlCounts[tab]++] = c;
            }
        }
        return c;
    };

    // Left 10-tab navigation sidebar + always-visible Safe Exit button
    for (int i = 0; i < 10; ++i) {
        m_tabBtns[i] = add(-1, L"BUTTON", kTabNames[i], BS_PUSHBUTTON, 14, 16 + i * 40, 148, 34, kIdTabBase + i);
    }
    add(-1, L"BUTTON", L"安全退出并恢复桌面", BS_PUSHBUTTON, 14, 488, 148, 38, kIdBtnSafeExit);

    const int cx = 192;
    // Tab 0: General
    add(0, L"STATIC", L"常规设置", 0, cx, 18, 300, 28, 0, m_fontTitle);
    m_chkAutoStart = add(0, L"BUTTON", L"开机自动启动 TaoView", BS_AUTOCHECKBOX, cx, 60, 320, 24, kIdCommitBase + 1);
    m_chkHideTaskbar = add(0, L"BUTTON", L"隐藏 Windows 原生任务栏（退出自动恢复）", BS_AUTOCHECKBOX, cx, 94, 420, 24, kIdCommitBase + 2);
    m_chkPauseFullscreen = add(0, L"BUTTON", L"全屏应用/游戏时暂停动态壁纸", BS_AUTOCHECKBOX, cx, 128, 380, 24, kIdCommitBase + 3);
    m_chkCleanRecycle = add(0, L"BUTTON", L"磁盘清理时一并清空回收站", BS_AUTOCHECKBOX, cx, 162, 360, 24, kIdCommitBase + 4);
    m_chkAutoUpdate = add(0, L"BUTTON", L"自动检测 GitHub 新版本", BS_AUTOCHECKBOX, cx, 196, 340, 24, kIdCommitBase + 5);
    add(0, L"STATIC", L"玻璃表面透明度:", 0, cx, 240, 130, 22, 0);
    m_trkOpacity = add(0, TRACKBAR_CLASSW, L"", TBS_HORZ | TBS_AUTOTICKS, cx + 135, 236, 220, 28, kIdCommitBase + 6);
    SendMessageW(m_trkOpacity, TBM_SETRANGE, TRUE, MAKELPARAM(40, 95));
    m_lblOpacityVal = add(0, L"STATIC", L"72%", 0, cx + 365, 240, 60, 22, 0);
    add(0, L"BUTTON", L"刷新桌面图层", BS_PUSHBUTTON, cx, 296, 132, 32, kIdBtnReattachLayers);
    add(0, L"BUTTON", L"重置默认布局", BS_PUSHBUTTON, cx + 144, 296, 132, 32, kIdBtnResetLayout);
    add(0, L"BUTTON", L"恢复默认配置", BS_PUSHBUTTON, cx + 288, 296, 132, 32, kIdBtnResetDefaults);

    // Tab 1: TopBar (all 11 segment/clock toggles)
    add(1, L"STATIC", L"顶部状态栏 TopBar", 0, cx, 18, 300, 28, 0, m_fontTitle);
    m_chkTopBar = add(1, L"BUTTON", L"启用顶部状态栏（含硬件弹窗与农历）", BS_AUTOCHECKBOX, cx, 56, 360, 24, kIdCommitBase + 10);
    m_chkReserveWork = add(1, L"BUTTON", L"注册 AppBar 工作区避让（防止窗口被遮挡）", BS_AUTOCHECKBOX, cx, 86, 400, 24, kIdCommitBase + 11);
    add(1, L"STATIC", L"品牌文字:", 0, cx, 124, 86, 22, 0);
    m_edtBrand = add(1, L"EDIT", L"", WS_BORDER | ES_AUTOHSCROLL, cx + 90, 120, 180, 26, kIdCommitBase + 12);
    add(1, L"BUTTON", L"应用文字", BS_PUSHBUTTON, cx + 280, 120, 88, 26, kIdBtnApplyText);
    add(1, L"STATIC", L"状态栏高度:", 0, cx, 162, 90, 22, 0);
    m_trkTopBarH = add(1, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 96, 158, 200, 28, kIdCommitBase + 13);
    SendMessageW(m_trkTopBarH, TBM_SETRANGE, TRUE, MAKELPARAM(28, 44));
    m_lblTopBarH = add(1, L"STATIC", L"32 DIP", 0, cx + 306, 162, 70, 22, 0);
    add(1, L"STATIC", L"显示组件与时钟:", 0, cx, 200, 180, 22, 0);
    m_chkTbActiveWin     = add(1, L"BUTTON", L"活动窗口标题", BS_AUTOCHECKBOX, cx,       230, 160, 22, kIdCommitBase + 14);
    m_chkTbClock         = add(1, L"BUTTON", L"日期与时钟",   BS_AUTOCHECKBOX, cx + 185, 230, 160, 22, kIdCommitBase + 15);
    m_chkTb24Hour        = add(1, L"BUTTON", L"24 小时制",    BS_AUTOCHECKBOX, cx + 370, 230, 160, 22, kIdCommitBase + 16);
    m_chkTbSeconds       = add(1, L"BUTTON", L"显示秒数",     BS_AUTOCHECKBOX, cx,       260, 160, 22, kIdCommitBase + 17);
    m_chkTbStats         = add(1, L"BUTTON", L"CPU / 内存占用", BS_AUTOCHECKBOX, cx + 185, 260, 160, 22, kIdCommitBase + 18);
    m_chkTbNetwork       = add(1, L"BUTTON", L"网络状态",     BS_AUTOCHECKBOX, cx + 370, 260, 160, 22, kIdCommitBase + 19);
    m_chkTbBluetooth     = add(1, L"BUTTON", L"蓝牙状态",     BS_AUTOCHECKBOX, cx,       290, 160, 22, kIdCommitBase + 70);
    m_chkTbVolume        = add(1, L"BUTTON", L"快捷音量",     BS_AUTOCHECKBOX, cx + 185, 290, 160, 22, kIdCommitBase + 71);
    m_chkTbIme           = add(1, L"BUTTON", L"输入法指示",   BS_AUTOCHECKBOX, cx + 370, 290, 160, 22, kIdCommitBase + 72);
    m_chkTbQuickPanel    = add(1, L"BUTTON", L"快捷控制面板", BS_AUTOCHECKBOX, cx,       320, 160, 22, kIdCommitBase + 73);
    m_chkTbNotifications = add(1, L"BUTTON", L"通知与勿扰",   BS_AUTOCHECKBOX, cx + 185, 320, 160, 22, kIdCommitBase + 74);

    // Tab 2: Dock
    add(2, L"STATIC", L"Dock 程序坞", 0, cx, 18, 300, 28, 0, m_fontTitle);
    m_chkDock = add(2, L"BUTTON", L"启用底部液态玻璃 Dock", BS_AUTOCHECKBOX, cx, 56, 320, 24, kIdCommitBase + 20);
    m_chkDockAutoHide = add(2, L"BUTTON", L"自动隐藏 Dock（鼠标贴近屏幕底边唤出）", BS_AUTOCHECKBOX, cx, 86, 400, 24, kIdCommitBase + 21);
    m_chkDockStart = add(2, L"BUTTON", L"显示开始菜单按钮", BS_AUTOCHECKBOX, cx, 116, 240, 24, kIdCommitBase + 22);
    m_chkDockTray = add(2, L"BUTTON", L"显示系统托盘展开按钮", BS_AUTOCHECKBOX, cx + 260, 116, 260, 24, kIdCommitBase + 23);
    m_chkDockRunningDot = add(2, L"BUTTON", L"显示运行状态指示点", BS_AUTOCHECKBOX, cx, 146, 240, 24, kIdCommitBase + 26);
    m_chkDockSysShortcuts = add(2, L"BUTTON", L"显示此电脑与回收站", BS_AUTOCHECKBOX, cx + 260, 146, 260, 24, kIdCommitBase + 27);
    m_chkMag = add(2, L"BUTTON", L"启用悬停波浪放大效果 (±2 邻居)", BS_AUTOCHECKBOX, cx, 176, 360, 24, kIdCommitBase + 24);
    add(2, L"STATIC", L"放大倍率:", 0, cx, 214, 86, 22, 0);
    m_trkMag = add(2, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 92, 210, 220, 28, kIdCommitBase + 25);
    SendMessageW(m_trkMag, TBM_SETRANGE, TRUE, MAKELPARAM(110, 135));
    m_lblMagVal = add(2, L"STATIC", L"1.25x", 0, cx + 322, 214, 64, 22, 0);
    add(2, L"STATIC", L"图标尺寸:", 0, cx, 252, 86, 22, 0);
    m_trkDockIconSize = add(2, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 92, 248, 220, 28, kIdCommitBase + 28);
    SendMessageW(m_trkDockIconSize, TBM_SETRANGE, TRUE, MAKELPARAM(36, 64));
    m_lblDockIconSize = add(2, L"STATIC", L"48 px", 0, cx + 322, 252, 64, 22, 0);
    add(2, L"STATIC", L"底部间距:", 0, cx, 290, 86, 22, 0);
    m_trkDockBottomMargin = add(2, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 92, 286, 220, 28, kIdCommitBase + 29);
    SendMessageW(m_trkDockBottomMargin, TBM_SETRANGE, TRUE, MAKELPARAM(4, 24));
    m_lblDockBottomMargin = add(2, L"STATIC", L"6 px", 0, cx + 322, 290, 64, 22, 0);
    add(2, L"BUTTON", L"+ 添加应用到 Dock...", BS_PUSHBUTTON, cx, 338, 170, 32, kIdBtnAddDockApp);

    // Tab 3: Widgets + all 11 built-in cards
    add(3, L"STATIC", L"桌面组件（11 张内置卡片）", 0, cx, 18, 360, 28, 0, m_fontTitle);
    m_chkWidgets = add(3, L"BUTTON", L"启用桌面组件画布", BS_AUTOCHECKBOX, cx, 56, 240, 24, kIdCommitBase + 30);
    m_chkWidgetsLock = add(3, L"BUTTON", L"锁定卡片位置", BS_AUTOCHECKBOX, cx + 260, 56, 220, 24, kIdCommitBase + 31);
    add(3, L"STATIC", L"天气城市:", 0, cx, 92, 86, 22, 0);
    m_edtWeatherCity = add(3, L"EDIT", L"", WS_BORDER | ES_AUTOHSCROLL, cx + 90, 88, 180, 26, kIdCommitBase + 32);
    add(3, L"BUTTON", L"更新城市", BS_PUSHBUTTON, cx + 280, 88, 88, 26, kIdBtnApplyText);
    add(3, L"STATIC", L"内置卡片开关（勾选立即生效）:", 0, cx, 128, 300, 22, 0);
    for (int i = 0; i < kBuiltInCardCount; ++i) {
        int col = i % 2;
        int row = i / 2;
        m_chkCards[i] = add(3, L"BUTTON", kBuiltInCardLabels[i], BS_AUTOCHECKBOX,
                            cx + col * 240, 158 + row * 30, 220, 24, kIdCardBase + i);
    }
    add(3, L"BUTTON", L"打开魔法面板 (Studio)", BS_PUSHBUTTON, cx, 356, 170, 32, kIdBtnOpenStudio);
    add(3, L"BUTTON", L"重置卡片默认布局", BS_PUSHBUTTON, cx + 184, 356, 160, 32, kIdBtnResetLayout);

    // Tab 4: DesktopZones
    add(4, L"STATIC", L"桌面微网格与图标", 0, cx, 18, 320, 28, 0, m_fontTitle);
    m_chkZones = add(4, L"BUTTON", L"启用 16px 微网格桌面模式（单行 '+' 图标标签 + 悬浮完整展开）", BS_AUTOCHECKBOX, cx, 60, 520, 24, kIdCommitBase + 40);
    m_chkHideDeskIcons = add(4, L"BUTTON", L"隐藏 Windows 原生桌面图标并由 TaoView 接管（退出必恢复）", BS_AUTOCHECKBOX, cx, 94, 520, 24, kIdCommitBase + 41);
    m_chkZonesLocked = add(4, L"BUTTON", L"锁定桌面图标网格位置", BS_AUTOCHECKBOX, cx, 128, 300, 24, kIdCommitBase + 42);
    add(4, L"STATIC", L"图标尺寸:", 0, cx, 170, 86, 22, 0);
    m_trkZoneIconSize = add(4, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 92, 166, 220, 28, kIdCommitBase + 43);
    SendMessageW(m_trkZoneIconSize, TBM_SETRANGE, TRUE, MAKELPARAM(36, 56));
    m_lblZoneIconSize = add(4, L"STATIC", L"48 px", 0, cx + 322, 170, 64, 22, 0);

    // Tab 5: Genie
    add(5, L"STATIC", L"神奇效果 Genie 动画", 0, cx, 18, 320, 28, 0, m_fontTitle);
    m_chkGenie = add(5, L"BUTTON", L"启用最小化/还原 DComp Bezier 网格吸入动画", BS_AUTOCHECKBOX, cx, 60, 440, 24, kIdCommitBase + 50);
    add(5, L"STATIC", L"最小化时长:", 0, cx, 108, 96, 22, 0);
    m_trkGenieMinMs = add(5, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 102, 104, 220, 28, kIdCommitBase + 51);
    SendMessageW(m_trkGenieMinMs, TBM_SETRANGE, TRUE, MAKELPARAM(240, 720));
    m_lblGenieMinMs = add(5, L"STATIC", L"300 ms", 0, cx + 332, 108, 70, 22, 0);
    add(5, L"STATIC", L"还原时长:", 0, cx, 148, 96, 22, 0);
    m_trkGenieRestoreMs = add(5, TRACKBAR_CLASSW, L"", TBS_HORZ, cx + 102, 144, 220, 28, kIdCommitBase + 52);
    SendMessageW(m_trkGenieRestoreMs, TBM_SETRANGE, TRUE, MAKELPARAM(240, 720));
    m_lblGenieRestoreMs = add(5, L"STATIC", L"300 ms", 0, cx + 332, 148, 70, 22, 0);

    // Tab 6: Wallpaper
    add(6, L"STATIC", L"动态壁纸 (DirectComposition Flip-Model)", 0, cx, 18, 440, 28, 0, m_fontTitle);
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
    add(7, L"STATIC",
        L"桌面上一页:  Ctrl + Alt + Left  (支持桌面滚轮切页)\r\n"
        L"桌面下一页:  Ctrl + Alt + Right\r\n"
        L"品牌中心 / 退出:  点击顶栏左上角 TAOVIEW\r\n"
        L"音量快捷调节:  悬停顶栏音量段滚轮 / 中键静音",
        0, cx, 64, 480, 140, 0);

    // Tab 8: MagicWidgets & Local API
    add(8, L"STATIC", L"魔法组件与本地 Loopback API", 0, cx, 18, 380, 28, 0, m_fontTitle);
    add(8, L"BUTTON", L"打开 Magic Studio 工作台...", BS_PUSHBUTTON, cx, 60, 220, 32, kIdBtnOpenStudio);
    m_chkLocalApi = add(8, L"BUTTON", L"启用 127.0.0.1 本地 API (Bearer Token + NTFS 用户 ACL)", BS_AUTOCHECKBOX, cx, 110, 480, 24, kIdCommitBase + 80);
    add(8, L"STATIC", L"监听端口:", 0, cx, 150, 80, 22, 0);
    m_edtApiPort = add(8, L"EDIT", L"29760", WS_BORDER | ES_NUMBER, cx + 86, 146, 100, 26, kIdCommitBase + 81);
    add(8, L"BUTTON", L"应用端口", BS_PUSHBUTTON, cx + 196, 146, 84, 26, kIdBtnApplyText);
    m_lblApiStatus = add(8, L"STATIC", L"接口状态: 未启用", 0, cx, 188, 480, 44, 0);
    add(8, L"BUTTON", L"复制地址", BS_PUSHBUTTON, cx, 242, 110, 30, kIdBtnCopyApiAddr);
    add(8, L"BUTTON", L"复制令牌", BS_PUSHBUTTON, cx + 120, 242, 110, 30, kIdBtnCopyApiToken);
    add(8, L"BUTTON", L"重置令牌", BS_PUSHBUTTON, cx + 240, 242, 110, 30, kIdBtnRotateApiToken);

    // Tab 9: About & Diagnostics
    add(9, L"STATIC", L"关于 TaoView v3 Native C++20", 0, cx, 18, 380, 28, 0, m_fontTitle);
    m_chkSilentConsole = add(9, L"BUTTON", L"启用后台静默控制台拦截（保留用户主动打开的终端）", BS_AUTOCHECKBOX, cx, 60, 480, 24, kIdCommitBase + 90);
    m_lblDiag = add(9, L"STATIC", L"正在采集实时性能诊断...", 0, cx, 100, 520, 120, 0);
    add(9, L"BUTTON", L"立即检测更新", BS_PUSHBUTTON, cx, 236, 140, 34, kIdBtnCheckUpdate);
    add(9, L"BUTTON", L"安全退出并恢复原生桌面", BS_PUSHBUTTON, cx + 154, 236, 200, 34, kIdBtnSafeExit);

    // Global bottom close button
    add(-1, L"BUTTON", L"关闭窗口", BS_PUSHBUTTON, 690, 490, 96, 34, kIdBtnClose);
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
    if (tabIdx == 3) RefreshCardCheckboxes();
    if (tabIdx == 8) RefreshLocalApiUi();
    if (tabIdx == 9) RefreshDiagnosticsText();
}

void SettingsWindow::RefreshCardCheckboxes() noexcept {
    bool enabled[kBuiltInCardCount]{};
    LoadCardEnabledStates(nullptr, enabled);
    bool prev = m_populating;
    m_populating = true;
    for (int i = 0; i < kBuiltInCardCount; ++i) {
        if (m_chkCards[i]) {
            SendMessageW(m_chkCards[i], BM_SETCHECK, enabled[i] ? BST_CHECKED : BST_UNCHECKED, 0);
        }
    }
    m_populating = prev;
}

void SettingsWindow::RefreshLocalApiUi() noexcept {
    if (!m_lblApiStatus) return;
    if (!m_localApi) {
        SetWindowTextW(m_lblApiStatus, m_cfg.localApiEnabled ? L"接口状态: 已启用（监听中）" : L"接口状态: 未启用");
        return;
    }
    auto st = m_localApi->Status();
    wchar_t buf[256]{};
    if (st.isRunning) {
        wchar_t urlW[128]{};
        json::Utf8ToWide(st.baseUrl.c_str(), st.baseUrl.size(), urlW, _countof(urlW));
        std::swprintf(buf, _countof(buf), L"接口状态: 运行中\r\n访问地址: %s", urlW);
    } else {
        std::swprintf(buf, _countof(buf), L"接口状态: %s (端口 %d)",
                      m_cfg.localApiEnabled ? L"等待启动" : L"未启用", m_cfg.localApiPort);
    }
    SetWindowTextW(m_lblApiStatus, buf);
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
        L"配置兼容: SchemaVersion 5 无损双向兼容 v2.4.8\r\n"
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
    setChk(m_chkTbActiveWin, m_cfg.topBarShowActiveWindow);
    setChk(m_chkTbClock, m_cfg.topBarShowClock);
    setChk(m_chkTb24Hour, m_cfg.topBarClock24Hour);
    setChk(m_chkTbSeconds, m_cfg.topBarClockShowSeconds);
    setChk(m_chkTbStats, m_cfg.topBarShowStats);
    setChk(m_chkTbNetwork, m_cfg.topBarShowNetwork);
    setChk(m_chkTbBluetooth, m_cfg.topBarShowBluetooth);
    setChk(m_chkTbVolume, m_cfg.topBarShowVolume);
    setChk(m_chkTbIme, m_cfg.topBarShowIme);
    setChk(m_chkTbQuickPanel, m_cfg.topBarShowQuickPanel);
    setChk(m_chkTbNotifications, m_cfg.topBarShowNotifications);

    setChk(m_chkDock, m_cfg.dockEnabled);
    setChk(m_chkDockAutoHide, m_cfg.dockAutoHide);
    setChk(m_chkDockStart, m_cfg.dockShowStartButton);
    setChk(m_chkDockTray, m_cfg.dockShowTrayButton);
    setChk(m_chkDockRunningDot, m_cfg.dockShowRunningDot);
    setChk(m_chkDockSysShortcuts, m_cfg.dockShowSystemShortcuts);
    setChk(m_chkMag, m_cfg.dockEnableMagnification);
    int magP = static_cast<int>(m_cfg.dockMagnificationScale * 100.0f + 0.5f);
    if (m_trkMag) SendMessageW(m_trkMag, TBM_SETPOS, TRUE, magP);
    std::swprintf(numBuf, _countof(numBuf), L"%.2fx", m_cfg.dockMagnificationScale);
    if (m_lblMagVal) SetWindowTextW(m_lblMagVal, numBuf);
    if (m_trkDockIconSize) SendMessageW(m_trkDockIconSize, TBM_SETPOS, TRUE, m_cfg.dockIconSize);
    std::swprintf(numBuf, _countof(numBuf), L"%d px", m_cfg.dockIconSize);
    if (m_lblDockIconSize) SetWindowTextW(m_lblDockIconSize, numBuf);
    if (m_trkDockBottomMargin) SendMessageW(m_trkDockBottomMargin, TBM_SETPOS, TRUE, m_cfg.dockBottomMargin);
    std::swprintf(numBuf, _countof(numBuf), L"%d px", m_cfg.dockBottomMargin);
    if (m_lblDockBottomMargin) SetWindowTextW(m_lblDockBottomMargin, numBuf);

    setChk(m_chkWidgets, m_cfg.widgetsEnabled);
    setChk(m_chkWidgetsLock, m_cfg.widgetsLocked);
    if (m_edtWeatherCity) SetWindowTextW(m_edtWeatherCity, m_cfg.weatherCity);

    setChk(m_chkZones, m_cfg.desktopZonesEnabled);
    setChk(m_chkHideDeskIcons, m_cfg.hideNativeDesktopIcons);
    setChk(m_chkZonesLocked, m_cfg.desktopZonesLocked);
    if (m_trkZoneIconSize) SendMessageW(m_trkZoneIconSize, TBM_SETPOS, TRUE, m_cfg.desktopZoneIconSize);
    std::swprintf(numBuf, _countof(numBuf), L"%d px", m_cfg.desktopZoneIconSize);
    if (m_lblZoneIconSize) SetWindowTextW(m_lblZoneIconSize, numBuf);

    setChk(m_chkGenie, m_cfg.genieEnabled);
    if (m_trkGenieMinMs) SendMessageW(m_trkGenieMinMs, TBM_SETPOS, TRUE, m_cfg.genieMinimizeMs);
    std::swprintf(numBuf, _countof(numBuf), L"%d ms", m_cfg.genieMinimizeMs);
    if (m_lblGenieMinMs) SetWindowTextW(m_lblGenieMinMs, numBuf);
    if (m_trkGenieRestoreMs) SendMessageW(m_trkGenieRestoreMs, TBM_SETPOS, TRUE, m_cfg.genieRestoreMs);
    std::swprintf(numBuf, _countof(numBuf), L"%d ms", m_cfg.genieRestoreMs);
    if (m_lblGenieRestoreMs) SetWindowTextW(m_lblGenieRestoreMs, numBuf);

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
    RefreshCardCheckboxes();
    RefreshLocalApiUi();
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
    m_cfg.topBarShowActiveWindow = getChk(m_chkTbActiveWin);
    m_cfg.topBarShowClock = getChk(m_chkTbClock);
    m_cfg.topBarClock24Hour = getChk(m_chkTb24Hour);
    m_cfg.topBarClockShowSeconds = getChk(m_chkTbSeconds);
    m_cfg.topBarShowStats = getChk(m_chkTbStats);
    m_cfg.topBarShowNetwork = getChk(m_chkTbNetwork);
    m_cfg.topBarShowBluetooth = getChk(m_chkTbBluetooth);
    m_cfg.topBarShowVolume = getChk(m_chkTbVolume);
    m_cfg.topBarShowIme = getChk(m_chkTbIme);
    m_cfg.topBarShowQuickPanel = getChk(m_chkTbQuickPanel);
    m_cfg.topBarShowNotifications = getChk(m_chkTbNotifications);

    m_cfg.dockEnabled = getChk(m_chkDock);
    m_cfg.dockAutoHide = getChk(m_chkDockAutoHide);
    m_cfg.dockShowStartButton = getChk(m_chkDockStart);
    m_cfg.dockShowTrayButton = getChk(m_chkDockTray);
    m_cfg.dockShowRunningDot = getChk(m_chkDockRunningDot);
    m_cfg.dockShowSystemShortcuts = getChk(m_chkDockSysShortcuts);
    m_cfg.dockEnableMagnification = getChk(m_chkMag);
    if (m_trkMag) {
        m_cfg.dockMagnificationScale = static_cast<float>(SendMessageW(m_trkMag, TBM_GETPOS, 0, 0)) / 100.0f;
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%.2fx", m_cfg.dockMagnificationScale);
        if (m_lblMagVal) SetWindowTextW(m_lblMagVal, b);
    }
    if (m_trkDockIconSize) {
        m_cfg.dockIconSize = static_cast<int>(SendMessageW(m_trkDockIconSize, TBM_GETPOS, 0, 0));
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%d px", m_cfg.dockIconSize);
        if (m_lblDockIconSize) SetWindowTextW(m_lblDockIconSize, b);
    }
    if (m_trkDockBottomMargin) {
        m_cfg.dockBottomMargin = static_cast<int>(SendMessageW(m_trkDockBottomMargin, TBM_GETPOS, 0, 0));
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%d px", m_cfg.dockBottomMargin);
        if (m_lblDockBottomMargin) SetWindowTextW(m_lblDockBottomMargin, b);
    }

    m_cfg.widgetsEnabled = getChk(m_chkWidgets);
    m_cfg.widgetsLocked = getChk(m_chkWidgetsLock);
    if (m_edtWeatherCity) GetWindowTextW(m_edtWeatherCity, m_cfg.weatherCity, _countof(m_cfg.weatherCity));

    m_cfg.desktopZonesEnabled = getChk(m_chkZones);
    m_cfg.hideNativeDesktopIcons = getChk(m_chkHideDeskIcons);
    m_cfg.desktopZonesLocked = getChk(m_chkZonesLocked);
    if (m_trkZoneIconSize) {
        m_cfg.desktopZoneIconSize = static_cast<int>(SendMessageW(m_trkZoneIconSize, TBM_GETPOS, 0, 0));
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%d px", m_cfg.desktopZoneIconSize);
        if (m_lblZoneIconSize) SetWindowTextW(m_lblZoneIconSize, b);
    }

    m_cfg.genieEnabled = getChk(m_chkGenie);
    if (m_trkGenieMinMs) {
        m_cfg.genieMinimizeMs = static_cast<int>(SendMessageW(m_trkGenieMinMs, TBM_GETPOS, 0, 0));
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%d ms", m_cfg.genieMinimizeMs);
        if (m_lblGenieMinMs) SetWindowTextW(m_lblGenieMinMs, b);
    }
    if (m_trkGenieRestoreMs) {
        m_cfg.genieRestoreMs = static_cast<int>(SendMessageW(m_trkGenieRestoreMs, TBM_GETPOS, 0, 0));
        wchar_t b[16]; std::swprintf(b, _countof(b), L"%d ms", m_cfg.genieRestoreMs);
        if (m_lblGenieRestoreMs) SetWindowTextW(m_lblGenieRestoreMs, b);
    }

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
    RefreshLocalApiUi();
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
        RECT side{ 0, 0, static_cast<LONG>(176.0f * self->m_dpiScale + 0.5f), rc.bottom };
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
        if (id == kIdBtnSafeExit) {
            if (self->m_notifyHwnd) {
                PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdExit), 0);
            }
            return 0;
        }
        if (id == kIdBtnReattachLayers && self->m_notifyHwnd) {
            PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdReattachLayers), 0);
            return 0;
        }
        if (id == kIdBtnResetLayout && self->m_notifyHwnd) {
            PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdResetLayout), 0);
            return 0;
        }
        if (id == kIdBtnResetDefaults && self->m_notifyHwnd) {
            if (MessageBoxW(hwnd, L"确定要将所有设置恢复为默认配置吗？", L"恢复默认配置", MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2) == IDYES) {
                PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdResetDefaults), 0);
            }
            return 0;
        }
        if (id == kIdBtnAddDockApp) {
            wchar_t filePath[MAX_PATH]{};
            OPENFILENAMEW ofn{};
            ofn.lStructSize = sizeof(ofn);
            ofn.hwndOwner = hwnd;
            ofn.lpstrFilter = L"应用程序 (*.exe;*.lnk)\0*.exe;*.lnk\0所有文件 (*.*)\0*.*\0";
            ofn.lpstrFile = filePath;
            ofn.nMaxFile = MAX_PATH;
            ofn.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST;
            if (GetOpenFileNameW(&ofn) && filePath[0]) {
                wchar_t cfgPath[MAX_PATH]{};
                wchar_t dir[MAX_PATH]{};
                if (GetConfigDirectory(dir, MAX_PATH)) {
                    std::swprintf(cfgPath, MAX_PATH, L"%s\\config.json", dir);
                    json::JsonValue doc;
                    bool nf = false;
                    if (json::ReadJsonFile(cfgPath, &doc, &nf) && doc.IsObject()) {
                        json::JsonValue& dk = doc.EnsureObject("Dock");
                        json::JsonValue* arr = dk.Find("PinnedApps");
                        if (!arr || !arr->IsArray()) {
                            dk.Set("PinnedApps", json::JsonValue::MakeArray());
                            arr = dk.Find("PinnedApps");
                        }
                        const wchar_t* sl = std::wcsrchr(filePath, L'\\');
                        std::wstring nm = sl ? (sl + 1) : filePath;
                        size_t dot = nm.find_last_of(L'.');
                        if (dot != std::wstring::npos) nm = nm.substr(0, dot);
                        wchar_t idBuf[48];
                        std::swprintf(idBuf, _countof(idBuf), L"pin-%llu", static_cast<unsigned long long>(GetTickCount64()));
                        json::JsonValue item = json::JsonValue::MakeObject();
                        item.Set("Id", json::JsonValue::FromWide(idBuf));
                        item.Set("Name", json::JsonValue::FromWide(nm.c_str()));
                        item.Set("ExecutablePath", json::JsonValue::FromWide(filePath));
                        item.Set("Kind", json::JsonValue::MakeInt(0));
                        arr->arrVal.push_back(std::move(item));
                        json::WriteJsonFileAtomic(cfgPath, doc, 2);
                        if (self->m_onApplied) self->m_onApplied(self->m_ctx, self->m_cfg);
                    }
                }
            }
            return 0;
        }
        if (id == kIdBtnCopyApiAddr && self->m_localApi) {
            CopyUtf8ToClipboard(hwnd, self->m_localApi->Status().baseUrl);
            return 0;
        }
        if (id == kIdBtnCopyApiToken && self->m_localApi) {
            CopyUtf8ToClipboard(hwnd, self->m_localApi->GetToken());
            return 0;
        }
        if (id == kIdBtnRotateApiToken && self->m_localApi) {
            self->m_localApi->RotateToken();
            self->RefreshLocalApiUi();
            return 0;
        }
        if (id >= kIdCardBase && id < kIdCardBase + kBuiltInCardCount && code == BN_CLICKED) {
            int idx = id - kIdCardBase;
            bool checked = SendMessageW(self->m_chkCards[idx], BM_GETCHECK, 0, 0) == BST_CHECKED;
            SetBuiltInCardEnabledInConfig(kBuiltInCardTypes[idx], checked);
            if (self->m_notifyHwnd) {
                PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdReloadWidgets), 0);
            }
            return 0;
        }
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
