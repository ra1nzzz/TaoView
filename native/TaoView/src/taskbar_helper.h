#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::taskbar {

// Completely hides the native Windows taskbar (Shell_TrayWnd + Shell_SecondaryTrayWnd)
// while releasing bottom WorkingArea via SHAppBarMessage(ABM_SETSTATE, ABS_AUTOHIDE).
// Always restores original visibility and AutoHide state on disable, exit, or WM_ENDSESSION.
class TaskbarHelper {
public:
    void SetHidden(bool hide, const wchar_t* backupPath = nullptr) noexcept;
    void EnsureHiddenIfEnabled() noexcept;
    void RestoreOriginalState(const wchar_t* backupPath = nullptr) noexcept;
    bool IsHiddenByTaoView() const noexcept { return m_isHidden; }
    static bool IsTaskbarWindow(HWND hwnd) noexcept;

private:
    static bool GetCurrentAutoHideState() noexcept;
    static void ApplyAutoHideState(bool autoHide) noexcept;
    static void HideAllTaskbarWindows() noexcept;
    static void ShowAllTaskbarWindows() noexcept;

    bool m_isHidden = false;
    bool m_hasOrigAutoHide = false;
    bool m_origAutoHide = false;
};

} // namespace tao::taskbar
