#include "tray_icon.h"
#include "glass_surface.h"
#include <shellapi.h>

namespace tao::tray {

namespace {
constexpr UINT kTrayMsg = WM_APP + 50;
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
    wcscpy_s(nid.szTip, L"TaoView 3.0.1 Native");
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

    // Hidden top-level tool window (NOT HWND_MESSAGE) so explorer TaskbarCreated broadcasts arrive
    m_hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, wc.lpszClassName, L"",
                             WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;
    return AddTrayIcon();
}

void TrayIconHost::Destroy() noexcept {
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
        return 0;
    }
    if (msg == tao::gfx::kMsgGraphicsDeviceLost) {
        if (self->m_onCmd) self->m_onCmd(self->m_ctx, tao::gfx::kMsgGraphicsDeviceLost);
        return 0;
    }
    if (msg == kTrayMsg && (LOWORD(lp) == WM_RBUTTONUP || LOWORD(lp) == WM_LBUTTONUP)) {
        POINT pt{};
        GetCursorPos(&pt);
        SetForegroundWindow(hwnd);
        HMENU menu = CreatePopupMenu();
        AppendMenuW(menu, MF_STRING, kCmdToggleDock, L"显示 / 隐藏 Dock");
        AppendMenuW(menu, MF_STRING, kCmdToggleTopBar, L"显示 / 隐藏 顶栏");
        AppendMenuW(menu, MF_STRING, kCmdToggleWidgets, L"显示 / 隐藏 小组件");
        AppendMenuW(menu, MF_STRING, kCmdToggleWallpaper, L"切换动态壁纸");
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
        AppendMenuW(menu, MF_STRING, kCmdCheckUpdate, L"检查更新 (v3.0.1)");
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
