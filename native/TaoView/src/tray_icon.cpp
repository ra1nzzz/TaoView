#include "tray_icon.h"
#include "tokens.h"
#include "glass_surface.h"
#include <shellapi.h>
#include <cstdio>

namespace tao::tray {

namespace {
constexpr UINT kTrayMsg = WM_APP + 50;
constexpr UINT_PTR kRetryTrayTimerId = 99;
} // namespace

bool TrayIconHost::AddTrayIcon() noexcept {
    if (!m_hwnd) return false;
    NOTIFYICONDATAW nid{};
    nid.cbSize = sizeof(nid);
    nid.hWnd = m_hwnd;
    nid.uID = 1;
    nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    nid.uCallbackMessage = kTrayMsg;
    nid.hIcon = LoadIconW(m_hInst, MAKEINTRESOURCEW(101));
    if (!nid.hIcon) nid.hIcon = LoadIconW(nullptr, IDI_APPLICATION);
    std::swprintf(nid.szTip, _countof(nid.szTip), L"TaoView %s Native", tokens::kVersionW);
    m_added = Shell_NotifyIconW(NIM_ADD, &nid) != FALSE;
    return m_added;
}

bool TrayIconHost::Create(HINSTANCE hInst, TrayCommandCallback onCmd, void* ctx) noexcept {
    m_hInst = hInst;
    m_onCmd = onCmd;
    m_ctx = ctx;
    m_msgTaskbarCreated = RegisterWindowMessageW(L"TaskbarCreated");

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeTrayHost";
    RegisterClassExW(&wc);

    // Hidden top-level tool window (NOT HWND_MESSAGE) so explorer TaskbarCreated & WM_ENDSESSION broadcasts arrive
    m_hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, wc.lpszClassName, L"",
                             WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;
    if (!AddTrayIcon()) {
        m_retryCount = 0;
        SetTimer(m_hwnd, kRetryTrayTimerId, 1500, nullptr);
    }
    return true;
}

void TrayIconHost::Destroy() noexcept {
    if (m_hwnd) {
        KillTimer(m_hwnd, kRetryTrayTimerId);
    }
    if (m_hwnd && m_added) {
        NOTIFYICONDATAW nid{};
        nid.cbSize = sizeof(nid);
        nid.hWnd = m_hwnd;
        nid.uID = 1;
        Shell_NotifyIconW(NIM_DELETE, &nid);
        m_added = false;
    }
    if (m_hwnd) {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
}

LRESULT CALLBACK TrayIconHost::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<TrayIconHost*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    if (self->m_msgTaskbarCreated != 0 && msg == self->m_msgTaskbarCreated) {
        self->AddTrayIcon();
        if (self->m_onCmd) self->m_onCmd(self->m_ctx, kCmdTaskbarCreatedEvent);
        return 0;
    }
    if (msg == kMsgAppCommand) {
        if (self->m_onCmd) self->m_onCmd(self->m_ctx, static_cast<UINT>(wp));
        return 0;
    }
    if (msg == tao::gfx::kMsgGraphicsDeviceLost) {
        if (self->m_onCmd) self->m_onCmd(self->m_ctx, tao::gfx::kMsgGraphicsDeviceLost);
        return 0;
    }
    if (msg == tao::gfx::kMsgGraphicsDeviceLost + 1) {
        if (self->m_onCmd) self->m_onCmd(self->m_ctx, kCmdOpenSettings);
        return 0;
    }
    if (msg == tao::gfx::kMsgGraphicsDeviceLost + 2) {
        if (self->m_onCmd) self->m_onCmd(self->m_ctx, kCmdMagicChanged);
        return 0;
    }
    if (msg == WM_TIMER && wp == kRetryTrayTimerId) {
        if (self->AddTrayIcon() || ++self->m_retryCount >= 5) {
            KillTimer(hwnd, kRetryTrayTimerId);
        }
        return 0;
    }
    if (msg == WM_CLOSE) {
        if (self->m_onCmd) self->m_onCmd(self->m_ctx, kCmdExit);
        return 0;
    }
    if (msg == WM_ENDSESSION || msg == WM_QUERYENDSESSION) {
        if (msg == WM_ENDSESSION && wp != 0 && self->m_onCmd) {
            self->m_onCmd(self->m_ctx, kCmdExit);
        }
        return TRUE;
    }
    if (msg == kTrayMsg && LOWORD(lp) == WM_LBUTTONDBLCLK) {
        if (self->m_onCmd) self->m_onCmd(self->m_ctx, kCmdOpenSettings);
        return 0;
    }
    if (msg == kTrayMsg && (LOWORD(lp) == WM_RBUTTONUP || LOWORD(lp) == WM_LBUTTONUP)) {
        POINT pt{};
        GetCursorPos(&pt);
        SetForegroundWindow(hwnd);
        HMENU menu = CreatePopupMenu();
        AppendMenuW(menu, MF_STRING, kCmdOpenSettings, L"打开设置面板");
        AppendMenuW(menu, MF_STRING, kCmdOpenMagicStudio, L"打开 Magic Studio");
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
        AppendMenuW(menu, MF_STRING, kCmdToggleDock, L"显示 / 隐藏 Dock");
        AppendMenuW(menu, MF_STRING, kCmdToggleTopBar, L"显示 / 隐藏 顶栏");
        AppendMenuW(menu, MF_STRING, kCmdToggleWidgets, L"显示 / 隐藏 小组件");
        AppendMenuW(menu, MF_STRING, kCmdToggleWallpaper, L"切换动态壁纸");
        AppendMenuW(menu, MF_STRING, kCmdToggleHideTaskbar, L"切换隐藏 Win 原生任务栏");
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
        wchar_t updLabel[64];
        std::swprintf(updLabel, _countof(updLabel), L"检查更新 (v%s)", tokens::kVersionW);
        AppendMenuW(menu, MF_STRING, kCmdCheckUpdate, updLabel);
        AppendMenuW(menu, MF_STRING, kCmdExit, L"退出 TaoView");
        int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, nullptr);
        DestroyMenu(menu);
        if (cmd > 0 && self->m_onCmd) {
            self->m_onCmd(self->m_ctx, static_cast<UINT>(cmd));
        }
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::tray
