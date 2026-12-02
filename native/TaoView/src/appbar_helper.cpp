#include "appbar_helper.h"
#include <shellapi.h>
#include <dwmapi.h>
#include <stdlib.h>
#include <cstring>

namespace tao::topbar {

bool ComputeTopBarClearance(
    const RECT& winRect,
    const RECT& monitorRect,
    const RECT& workRect,
    int topBarBottomY,
    bool isMinimized,
    bool isFullscreen,
    RECT* outAdjusted) noexcept {
    if (!outAdjusted || isMinimized || isFullscreen) return false;
    int w = winRect.right - winRect.left;
    int h = winRect.bottom - winRect.top;
    if (w <= 0 || h <= 0) return false;

    // Only adjust windows primarily living on the primary monitor
    int cx = winRect.left + w / 2;
    int cy = winRect.top + h / 2;
    if (cx < monitorRect.left || cx >= monitorRect.right ||
        cy < monitorRect.top || cy >= monitorRect.bottom) {
        return false;
    }

    if (winRect.top >= topBarBottomY) return false;

    int availH = workRect.bottom - topBarBottomY;
    if (availH < 120) availH = 120;
    int clampedH = (h <= availH) ? h : availH;

    outAdjusted->left = winRect.left;
    outAdjusted->top = topBarBottomY;
    outAdjusted->right = winRect.right;
    outAdjusted->bottom = topBarBottomY + clampedH;
    return true;
}

bool AppBarHelper::Register(HWND hwnd, int heightPx, const RECT& monitorRect) noexcept {
    if (!hwnd) return false;
    if (m_isRegistered && m_hwnd == hwnd) {
        return UpdatePosition(heightPx, monitorRect);
    }
    if (m_isRegistered) Unregister();

    m_hwnd = hwnd;
    if (m_callbackMsg == 0) {
        m_callbackMsg = RegisterWindowMessageW(L"TaoViewNative_AppBarCallback");
    }

    APPBARDATA abd{};
    abd.cbSize = sizeof(abd);
    abd.hWnd = m_hwnd;
    abd.uCallbackMessage = m_callbackMsg;
    if (!SHAppBarMessage(ABM_NEW, &abd)) {
        return false;
    }
    m_isRegistered = true;
    return UpdatePosition(heightPx, monitorRect);
}

bool AppBarHelper::UpdatePosition(int heightPx, const RECT& monitorRect) noexcept {
    if (!m_isRegistered || !m_hwnd) return false;
    int clampedH = heightPx;
    if (clampedH < 24) clampedH = 24;
    if (clampedH > 144) clampedH = 144;

    APPBARDATA abd{};
    abd.cbSize = sizeof(abd);
    abd.hWnd = m_hwnd;
    abd.uEdge = ABE_TOP;
    abd.rc.left = monitorRect.left;
    abd.rc.top = monitorRect.top;
    abd.rc.right = monitorRect.right;
    abd.rc.bottom = monitorRect.top + clampedH;

    SHAppBarMessage(ABM_QUERYPOS, &abd);
    abd.rc.bottom = abd.rc.top + clampedH;
    SHAppBarMessage(ABM_SETPOS, &abd);

    MoveWindow(m_hwnd, abd.rc.left, abd.rc.top,
               abd.rc.right - abd.rc.left, abd.rc.bottom - abd.rc.top, TRUE);
    return true;
}

void AppBarHelper::Unregister() noexcept {
    if (!m_isRegistered || !m_hwnd) return;
    APPBARDATA abd{};
    abd.cbSize = sizeof(abd);
    abd.hWnd = m_hwnd;
    SHAppBarMessage(ABM_REMOVE, &abd);
    m_isRegistered = false;
    m_hwnd = nullptr;
}

bool AppBarHelper::IsWindowFullscreenOnMonitor(HWND hwnd, const RECT& monitorRect) noexcept {
    if (!hwnd || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;
    wchar_t cls[64]{};
    GetClassNameW(hwnd, cls, _countof(cls));
    if (_wcsicmp(cls, L"Progman") == 0 || _wcsicmp(cls, L"WorkerW") == 0 ||
        _wcsicmp(cls, L"Shell_TrayWnd") == 0 || _wcsicmp(cls, L"Shell_SecondaryTrayWnd") == 0 ||
        wcsncmp(cls, L"TaoView", 7) == 0) {
        return false;
    }
    RECT rc{};
    if (!GetWindowRect(hwnd, &rc)) return false;
    return rc.left <= monitorRect.left && rc.top <= monitorRect.top &&
           rc.right >= monitorRect.right && rc.bottom >= monitorRect.bottom;
}

void AppBarHelper::EnsureForegroundWindowClearsTopBar(HWND topBarHwnd, int topBarBottomY) noexcept {
    HWND fg = GetForegroundWindow();
    if (!fg || fg == topBarHwnd || !IsWindowVisible(fg) || IsIconic(fg)) return;

    LONG_PTR style = GetWindowLongPtrW(fg, GWL_STYLE);
    LONG_PTR ex = GetWindowLongPtrW(fg, GWL_EXSTYLE);
    if ((ex & WS_EX_TOOLWINDOW) || (style & WS_CHILD)) return;

    wchar_t cls[64]{};
    GetClassNameW(fg, cls, _countof(cls));
    if (_wcsicmp(cls, L"Progman") == 0 || _wcsicmp(cls, L"WorkerW") == 0 ||
        _wcsicmp(cls, L"Shell_TrayWnd") == 0 || _wcsicmp(cls, L"Shell_SecondaryTrayWnd") == 0 ||
        _wcsicmp(cls, L"Windows.UI.Core.CoreWindow") == 0 ||
        wcsncmp(cls, L"TaoView", 7) == 0) {
        return;
    }

    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    if (!GetMonitorInfoW(mon, &mi)) return;

    RECT wr{};
    if (FAILED(DwmGetWindowAttribute(fg, DWMWA_EXTENDED_FRAME_BOUNDS, &wr, sizeof(wr)))) {
        if (!GetWindowRect(fg, &wr)) return;
    }

    bool full = IsWindowFullscreenOnMonitor(fg, mi.rcMonitor);
    RECT adj{};
    if (ComputeTopBarClearance(wr, mi.rcMonitor, mi.rcWork, topBarBottomY, false, full, &adj)) {
        // Account for invisible DWM drop-shadow margin if DWMWA_EXTENDED_FRAME_BOUNDS differed from GetWindowRect
        RECT raw{};
        GetWindowRect(fg, &raw);
        int offLeft = raw.left - wr.left;
        int offTop = raw.top - wr.top;
        int offW = (raw.right - raw.left) - (wr.right - wr.left);
        int offH = (raw.bottom - raw.top) - (wr.bottom - wr.top);
        SetWindowPos(fg, nullptr,
                     adj.left + offLeft, adj.top + offTop,
                     (adj.right - adj.left) + offW, (adj.bottom - adj.top) + offH,
                     SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

} // namespace tao::topbar
