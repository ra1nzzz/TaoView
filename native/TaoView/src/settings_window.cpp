#include "settings_window.h"
#include "tokens.h"
#include <commctrl.h>
#include <commdlg.h>
#include <dwmapi.h>
#include <cstdio>
#include <cstring>

namespace tao::settings {

namespace {
constexpr int kIdChkDock = 101;
constexpr int kIdChkAutoHide = 102;
constexpr int kIdChkHideTaskbar = 103;
constexpr int kIdChkMag = 104;
constexpr int kIdTrkMag = 105;
constexpr int kIdChkTopBar = 106;
constexpr int kIdChkWidgets = 107;
constexpr int kIdChkWall = 108;
constexpr int kIdCmbPreset = 109;
constexpr int kIdBtnBrowse = 110;
constexpr int kIdTrkSpeed = 111;
constexpr int kIdTrkBright = 112;
constexpr int kIdChkCursor = 113;
constexpr int kIdBtnUpdate = 114;
constexpr int kIdBtnClose = 115;
} // namespace

void SettingsWindow::CreateControls() noexcept {
    INITCOMMONCONTROLSEX icc{ sizeof(icc), ICC_BAR_CLASSES | ICC_STANDARD_CLASSES };
    InitCommonControlsEx(&icc);

    auto s = [this](int px) noexcept { return static_cast<int>(px * m_dpiScale); };
    m_fontTitle = CreateFontW(-s(18), 0, 0, 0, FW_BOLD, FALSE, FALSE, FALSE,
                              DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                              CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
    m_fontBody = CreateFontW(-s(13), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
                             DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                             CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
    m_bgBrush = CreateSolidBrush(RGB(14, 17, 26));
    m_cardBrush = CreateSolidBrush(RGB(22, 26, 40));

    auto addLabel = [&](const wchar_t* text, int x, int y, int w, int h, HFONT font) -> HWND {
        HWND ctl = CreateWindowExW(0, L"STATIC", text, WS_CHILD | WS_VISIBLE,
                                   s(x), s(y), s(w), s(h), m_hwnd, nullptr, m_hInst, nullptr);
        SendMessageW(ctl, WM_SETFONT, reinterpret_cast<WPARAM>(font), TRUE);
        return ctl;
    };
    auto addCheck = [&](const wchar_t* text, int id, int x, int y, int w) -> HWND {
        HWND ctl = CreateWindowExW(0, L"BUTTON", text, WS_CHILD | WS_VISIBLE | BS_AUTOCHECKBOX,
                                   s(x), s(y), s(w), s(24), m_hwnd,
                                   reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)), m_hInst, nullptr);
        SendMessageW(ctl, WM_SETFONT, reinterpret_cast<WPARAM>(m_fontBody), TRUE);
        return ctl;
    };
    auto addTrack = [&](int id, int x, int y, int w, int lo, int hi) -> HWND {
        HWND ctl = CreateWindowExW(0, TRACKBAR_CLASSW, L"", WS_CHILD | WS_VISIBLE | TBS_HORZ | TBS_NOTICKS,
                                   s(x), s(y), s(w), s(24), m_hwnd,
                                   reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)), m_hInst, nullptr);
        SendMessageW(ctl, TBM_SETRANGE, TRUE, MAKELPARAM(lo, hi));
        return ctl;
    };

    wchar_t hdr[64];
    std::swprintf(hdr, _countof(hdr), L"TaoView 设置中心 · v%s", tokens::kVersionW);
    addLabel(hdr, 20, 16, 360, 26, m_fontTitle);

    m_chkDock = addCheck(L"启用 Dock 栏", kIdChkDock, 20, 56, 150);
    m_chkAutoHide = addCheck(L"Dock 智能避让自动隐藏", kIdChkAutoHide, 190, 56, 220);
    m_chkHideTaskbar = addCheck(L"隐藏 Windows 原生任务栏（鼠标移底不弹出）", kIdChkHideTaskbar, 20, 86, 390);
    m_chkMag = addCheck(L"启用 Dock ±2 波浪放大", kIdChkMag, 20, 116, 190);
    m_trkMag = addTrack(kIdTrkMag, 215, 116, 140, 110, 135);
    m_lblMagVal = addLabel(L"1.25x", 362, 118, 60, 22, m_fontBody);

    m_chkTopBar = addCheck(L"启用顶栏（Win32 AppBar 自动避让其它窗口）", kIdChkTopBar, 20, 154, 390);
    m_chkWidgets = addCheck(L"启用桌面小组件（时钟 / 内存 / 流体球）", kIdChkWidgets, 20, 184, 390);

    addLabel(L"壁纸预设：", 20, 224, 80, 22, m_fontBody);
    m_chkWall = addCheck(L"启用动态桌面", kIdChkWall, 20, 252, 140);
    m_cmbPreset = CreateWindowExW(0, L"COMBOBOX", L"",
        WS_CHILD | WS_VISIBLE | CBS_DROPDOWNLIST | WS_VSCROLL,
        s(104), s(220), s(160), s(120), m_hwnd,
        reinterpret_cast<HMENU>(static_cast<INT_PTR>(kIdCmbPreset)), m_hInst, nullptr);
    SendMessageW(m_cmbPreset, WM_SETFONT, reinterpret_cast<WPARAM>(m_fontBody), TRUE);
    SendMessageW(m_cmbPreset, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"orbit-wave"));
    SendMessageW(m_cmbPreset, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"solid"));
    SendMessageW(m_cmbPreset, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"custom"));

    m_chkCursor = addCheck(L"鼠标流场交互", kIdChkCursor, 190, 252, 180);

    m_edtCustomImg = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", L"",
        WS_CHILD | WS_VISIBLE | ES_AUTOHSCROLL | ES_READONLY,
        s(20), s(286), s(310), s(24), m_hwnd, nullptr, m_hInst, nullptr);
    SendMessageW(m_edtCustomImg, WM_SETFONT, reinterpret_cast<WPARAM>(m_fontBody), TRUE);
    m_btnBrowseImg = CreateWindowExW(0, L"BUTTON", L"选择图片...", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON,
        s(338), s(286), s(92), s(24), m_hwnd,
        reinterpret_cast<HMENU>(static_cast<INT_PTR>(kIdBtnBrowse)), m_hInst, nullptr);
    SendMessageW(m_btnBrowseImg, WM_SETFONT, reinterpret_cast<WPARAM>(m_fontBody), TRUE);

    addLabel(L"流动速度：", 20, 324, 80, 22, m_fontBody);
    m_trkSpeed = addTrack(kIdTrkSpeed, 104, 322, 246, 20, 250);
    m_lblSpeedVal = addLabel(L"1.00x", 362, 324, 60, 22, m_fontBody);

    addLabel(L"壁纸亮度：", 20, 358, 80, 22, m_fontBody);
    m_trkBright = addTrack(kIdTrkBright, 104, 356, 246, 40, 140);
    m_lblBrightVal = addLabel(L"1.00", 362, 358, 60, 22, m_fontBody);

    m_btnCheckUpdate = CreateWindowExW(0, L"BUTTON", L"检查更新", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON,
        s(20), s(404), s(120), s(30), m_hwnd,
        reinterpret_cast<HMENU>(static_cast<INT_PTR>(kIdBtnUpdate)), m_hInst, nullptr);
    SendMessageW(m_btnCheckUpdate, WM_SETFONT, reinterpret_cast<WPARAM>(m_fontBody), TRUE);

    m_btnClose = CreateWindowExW(0, L"BUTTON", L"完成并保存", WS_CHILD | WS_VISIBLE | BS_DEFPUSHBUTTON,
        s(310), s(404), s(120), s(30), m_hwnd,
        reinterpret_cast<HMENU>(static_cast<INT_PTR>(kIdBtnClose)), m_hInst, nullptr);
    SendMessageW(m_btnClose, WM_SETFONT, reinterpret_cast<WPARAM>(m_fontBody), TRUE);
}

void SettingsWindow::PopulateFromConfig() noexcept {
    if (!m_hwnd) return;
    m_populating = true;

    auto setChk = [](HWND h, bool v) { SendMessageW(h, BM_SETCHECK, v ? BST_CHECKED : BST_UNCHECKED, 0); };
    setChk(m_chkDock, m_cfg.dockEnabled);
    setChk(m_chkAutoHide, m_cfg.dockAutoHide);
    setChk(m_chkHideTaskbar, m_cfg.hideNativeTaskbar);
    setChk(m_chkMag, m_cfg.dockEnableMagnification);
    setChk(m_chkTopBar, m_cfg.topBarEnabled);
    setChk(m_chkWidgets, m_cfg.widgetsEnabled);
    setChk(m_chkWall, m_cfg.wallpaperEnabled);
    setChk(m_chkCursor, m_cfg.wallpaperCursorInteractive);

    int magPos = static_cast<int>(m_cfg.dockMagnificationScale * 100.0f + 0.5f);
    if (magPos < 110) magPos = 110;
    if (magPos > 135) magPos = 135;
    SendMessageW(m_trkMag, TBM_SETPOS, TRUE, magPos);

    int spdPos = static_cast<int>(m_cfg.wallpaperSpeed * 100.0f + 0.5f);
    if (spdPos < 20) spdPos = 20;
    if (spdPos > 250) spdPos = 250;
    SendMessageW(m_trkSpeed, TBM_SETPOS, TRUE, spdPos);

    int brPos = static_cast<int>(m_cfg.wallpaperBrightness * 100.0f + 0.5f);
    if (brPos < 40) brPos = 40;
    if (brPos > 140) brPos = 140;
    SendMessageW(m_trkBright, TBM_SETPOS, TRUE, brPos);

    int idx = 0;
    if (_wcsicmp(m_cfg.wallpaperPreset, L"solid") == 0) idx = 1;
    else if (_wcsicmp(m_cfg.wallpaperPreset, L"custom") == 0) idx = 2;
    SendMessageW(m_cmbPreset, CB_SETCURSEL, idx, 0);
    SetWindowTextW(m_edtCustomImg, m_cfg.customImagePath);

    wchar_t buf[32];
    std::swprintf(buf, _countof(buf), L"%.2fx", magPos / 100.0f); SetWindowTextW(m_lblMagVal, buf);
    std::swprintf(buf, _countof(buf), L"%.2fx", spdPos / 100.0f); SetWindowTextW(m_lblSpeedVal, buf);
    std::swprintf(buf, _countof(buf), L"%.2f", brPos / 100.0f);  SetWindowTextW(m_lblBrightVal, buf);

    m_populating = false;
}

void SettingsWindow::CommitControlsToConfig() noexcept {
    if (!m_hwnd || m_populating) return;
    auto isChk = [](HWND h) { return SendMessageW(h, BM_GETCHECK, 0, 0) == BST_CHECKED; };

    m_cfg.dockEnabled = isChk(m_chkDock);
    m_cfg.dockAutoHide = isChk(m_chkAutoHide);
    m_cfg.hideNativeTaskbar = isChk(m_chkHideTaskbar);
    m_cfg.dockEnableMagnification = isChk(m_chkMag);
    m_cfg.topBarEnabled = isChk(m_chkTopBar);
    m_cfg.widgetsEnabled = isChk(m_chkWidgets);
    m_cfg.wallpaperEnabled = isChk(m_chkWall);
    m_cfg.wallpaperCursorInteractive = isChk(m_chkCursor);

    int magPos = static_cast<int>(SendMessageW(m_trkMag, TBM_GETPOS, 0, 0));
    int spdPos = static_cast<int>(SendMessageW(m_trkSpeed, TBM_GETPOS, 0, 0));
    int brPos = static_cast<int>(SendMessageW(m_trkBright, TBM_GETPOS, 0, 0));
    m_cfg.dockMagnificationScale = magPos / 100.0f;
    m_cfg.wallpaperSpeed = spdPos / 100.0f;
    m_cfg.wallpaperBrightness = brPos / 100.0f;

    wchar_t buf[32];
    std::swprintf(buf, _countof(buf), L"%.2fx", m_cfg.dockMagnificationScale); SetWindowTextW(m_lblMagVal, buf);
    std::swprintf(buf, _countof(buf), L"%.2fx", m_cfg.wallpaperSpeed); SetWindowTextW(m_lblSpeedVal, buf);
    std::swprintf(buf, _countof(buf), L"%.2f", m_cfg.wallpaperBrightness); SetWindowTextW(m_lblBrightVal, buf);

    LRESULT sel = SendMessageW(m_cmbPreset, CB_GETCURSEL, 0, 0);
    if (sel == 1) std::wcscpy(m_cfg.wallpaperPreset, L"solid");
    else if (sel == 2) std::wcscpy(m_cfg.wallpaperPreset, L"custom");
    else std::wcscpy(m_cfg.wallpaperPreset, L"orbit-wave");

    SaveConfig(m_cfg);
    if (m_onApplied) m_onApplied(m_ctx, m_cfg);
}

bool SettingsWindow::ShowOrFocus(HINSTANCE hInst, HWND ownerNotify, const AppConfig& cfg,
                                 ConfigAppliedCallback onApplied, CheckUpdatesCallback onCheckUpdate,
                                 void* ctx) noexcept {
    m_hInst = hInst;
    m_notifyHwnd = ownerNotify;
    m_cfg = cfg;
    m_onApplied = onApplied;
    m_onCheckUpdate = onCheckUpdate;
    m_ctx = ctx;

    if (m_hwnd && IsWindow(m_hwnd)) {
        PopulateFromConfig();
        ShowWindow(m_hwnd, SW_SHOWNORMAL);
        SetForegroundWindow(m_hwnd);
        return true;
    }

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeSettings";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hIcon = LoadIconW(hInst, MAKEINTRESOURCEW(101));
    RegisterClassExW(&wc);

    m_dpiScale = static_cast<float>(GetDpiForSystem()) / 96.0f;
    if (m_dpiScale < 1.0f) m_dpiScale = 1.0f;
    int winW = static_cast<int>(456.0f * m_dpiScale);
    int winH = static_cast<int>(488.0f * m_dpiScale);

    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    int left = mi.rcWork.left + ((mi.rcWork.right - mi.rcWork.left) - winW) / 2;
    int top = mi.rcWork.top + ((mi.rcWork.bottom - mi.rcWork.top) - winH) / 2;

    m_hwnd = CreateWindowExW(
        WS_EX_APPWINDOW,
        wc.lpszClassName, L"TaoView 设置中心",
        WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
        left, top, winW, winH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    BOOL dark = TRUE;
    DwmSetWindowAttribute(m_hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, &dark, sizeof(dark));
    int corner = 2; // DWMWCP_ROUND
    DwmSetWindowAttribute(m_hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, &corner, sizeof(corner));

    CreateControls();
    PopulateFromConfig();
    ShowWindow(m_hwnd, SW_SHOWNORMAL);
    SetForegroundWindow(m_hwnd);
    return true;
}

void SettingsWindow::SyncFromConfig(const AppConfig& cfg) noexcept {
    m_cfg = cfg;
    if (m_hwnd && IsWindow(m_hwnd)) {
        PopulateFromConfig();
    }
}

void SettingsWindow::Destroy() noexcept {
    if (m_hwnd) {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
    if (m_fontTitle) { DeleteObject(m_fontTitle); m_fontTitle = nullptr; }
    if (m_fontBody) { DeleteObject(m_fontBody); m_fontBody = nullptr; }
    if (m_bgBrush) { DeleteObject(m_bgBrush); m_bgBrush = nullptr; }
    if (m_cardBrush) { DeleteObject(m_cardBrush); m_cardBrush = nullptr; }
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
    case WM_ERASEBKGND:
        if (self->m_bgBrush) {
            RECT rc{};
            GetClientRect(hwnd, &rc);
            FillRect(reinterpret_cast<HDC>(wp), &rc, self->m_bgBrush);
            return 1;
        }
        break;
    case WM_CTLCOLORSTATIC:
    case WM_CTLCOLORBTN: {
        HDC hdc = reinterpret_cast<HDC>(wp);
        SetTextColor(hdc, RGB(236, 240, 248));
        SetBkColor(hdc, RGB(14, 17, 26));
        return reinterpret_cast<LRESULT>(self->m_bgBrush);
    }
    case WM_HSCROLL:
        self->CommitControlsToConfig();
        return 0;
    case WM_COMMAND: {
        int id = LOWORD(wp);
        int code = HIWORD(wp);
        if (id == kIdBtnClose) {
            self->CommitControlsToConfig();
            ShowWindow(hwnd, SW_HIDE);
            return 0;
        }
        if (id == kIdBtnUpdate) {
            if (self->m_onCheckUpdate) self->m_onCheckUpdate(self->m_ctx);
            return 0;
        }
        if (id == kIdBtnBrowse) {
            wchar_t file[512]{};
            OPENFILENAMEW ofn{};
            ofn.lStructSize = sizeof(ofn);
            ofn.hwndOwner = hwnd;
            ofn.lpstrFilter = L"图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)\0*.png;*.jpg;*.jpeg;*.webp;*.bmp\0所有文件 (*.*)\0*.*\0";
            ofn.lpstrFile = file;
            ofn.nMaxFile = _countof(file);
            ofn.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST;
            if (GetOpenFileNameW(&ofn)) {
                std::wcsncpy(self->m_cfg.customImagePath, file, _countof(self->m_cfg.customImagePath) - 1);
                self->m_cfg.customImagePath[_countof(self->m_cfg.customImagePath) - 1] = L'\0';
                SetWindowTextW(self->m_edtCustomImg, self->m_cfg.customImagePath);
                SendMessageW(self->m_cmbPreset, CB_SETCURSEL, 2, 0); // "custom"
                self->CommitControlsToConfig();
            }
            return 0;
        }
        if (id == kIdChkDock || id == kIdChkAutoHide || id == kIdChkHideTaskbar ||
            id == kIdChkMag || id == kIdChkTopBar || id == kIdChkWidgets ||
            id == kIdChkWall || id == kIdChkCursor ||
            (id == kIdCmbPreset && code == CBN_SELCHANGE)) {
            self->CommitControlsToConfig();
            return 0;
        }
        break;
    }
    case WM_CLOSE:
        ShowWindow(hwnd, SW_HIDE);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::settings
