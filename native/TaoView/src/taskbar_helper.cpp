#include "taskbar_helper.h"
#include <shellapi.h>
#include <stdlib.h>

namespace tao::taskbar {

bool TaskbarHelper::IsTaskbarWindow(HWND hwnd) noexcept {
    if (!hwnd) return false;
    wchar_t cls[64]{};
    if (GetClassNameW(hwnd, cls, _countof(cls)) <= 0) return false;
    return _wcsicmp(cls, L"Shell_TrayWnd") == 0 ||
           _wcsicmp(cls, L"Shell_SecondaryTrayWnd") == 0;
}

bool TaskbarHelper::GetCurrentAutoHideState() noexcept {
    APPBARDATA abd{};
    abd.cbSize = sizeof(abd);
    abd.hWnd = FindWindowW(L"Shell_TrayWnd", nullptr);
    UINT_PTR st = SHAppBarMessage(ABM_GETSTATE, &abd);
    return (st & ABS_AUTOHIDE) != 0;
}

void TaskbarHelper::ApplyAutoHideState(bool autoHide) noexcept {
    APPBARDATA abd{};
    abd.cbSize = sizeof(abd);
    abd.hWnd = FindWindowW(L"Shell_TrayWnd", nullptr);
    abd.lParam = autoHide ? ABS_AUTOHIDE : 0;
    SHAppBarMessage(ABM_SETSTATE, &abd);
}

void TaskbarHelper::HideAllTaskbarWindows() noexcept {
    HWND primary = FindWindowW(L"Shell_TrayWnd", nullptr);
    if (primary && IsWindowVisible(primary)) {
        ShowWindow(primary, SW_HIDE);
    }
    HWND sec = nullptr;
    while ((sec = FindWindowExW(nullptr, sec, L"Shell_SecondaryTrayWnd", nullptr)) != nullptr) {
        if (IsWindowVisible(sec)) {
            ShowWindow(sec, SW_HIDE);
        }
    }
}

void TaskbarHelper::ShowAllTaskbarWindows() noexcept {
    HWND primary = FindWindowW(L"Shell_TrayWnd", nullptr);
    if (primary && !IsWindowVisible(primary)) {
        ShowWindow(primary, SW_SHOW);
    }
    HWND sec = nullptr;
    while ((sec = FindWindowExW(nullptr, sec, L"Shell_SecondaryTrayWnd", nullptr)) != nullptr) {
        if (!IsWindowVisible(sec)) {
            ShowWindow(sec, SW_SHOW);
        }
    }
}

void TaskbarHelper::SetHidden(bool hide) noexcept {
    if (!m_hasOrigAutoHide) {
        m_origAutoHide = GetCurrentAutoHideState();
        m_hasOrigAutoHide = true;
    }
    if (hide) {
        ApplyAutoHideState(true);
        m_isHidden = true;
        HideAllTaskbarWindows();
    } else {
        RestoreOriginalState();
    }
}

void TaskbarHelper::EnsureHiddenIfEnabled() noexcept {
    if (!m_isHidden) return;
    HideAllTaskbarWindows();
}

void TaskbarHelper::RestoreOriginalState() noexcept {
    m_isHidden = false;
    ShowAllTaskbarWindows();
    if (m_hasOrigAutoHide) {
        ApplyAutoHideState(m_origAutoHide);
    }
}

} // namespace tao::taskbar
