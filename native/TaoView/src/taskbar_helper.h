#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::taskbar {

struct TaskbarOsOps {
    HWND (*findPrimaryTray)() noexcept = nullptr;
    HWND (*findSecondaryTray)(HWND after) noexcept = nullptr;
    bool (*isWindowVisible)(HWND hwnd) noexcept = nullptr;
    bool (*showWindow)(HWND hwnd, int cmdShow) noexcept = nullptr;
    bool (*getAutoHide)(HWND trayWnd, bool* outAutoHide) noexcept = nullptr;
    bool (*setAutoHide)(HWND trayWnd, bool autoHide) noexcept = nullptr;
};

// Completely hides the native Windows taskbar (Shell_TrayWnd + Shell_SecondaryTrayWnd)
// while releasing bottom WorkingArea via SHAppBarMessage(ABM_SETSTATE, ABS_AUTOHIDE).
// Persists original state in shared backup.json and only clears it after verified restore.
class TaskbarHelper {
public:
    TaskbarHelper() noexcept;

    void SetBackupFilePath(const wchar_t* path) noexcept;
    void SetOsOpsForTesting(const TaskbarOsOps& ops) noexcept;

    bool SetHidden(bool hide) noexcept;
    void EnsureHiddenIfEnabled() noexcept;
    bool RestoreOriginalState() noexcept;
    bool TryRetryPendingRestore() noexcept;
    bool IsHiddenByTaoView() const noexcept { return m_isHidden; }
    static bool IsTaskbarWindow(HWND hwnd) noexcept;

private:
    void ResolveBackupPath(wchar_t* outPath, size_t cchPath) const noexcept;
    bool ReadBackupAutoHide(bool* outHas, bool* outVal) const noexcept;
    bool WriteBackupAutoHide(bool hasVal, bool val) const noexcept;
    void HideAllTaskbarWindows() const noexcept;
    bool ShowAllTaskbarWindows() const noexcept;

    TaskbarOsOps m_ops{};
    wchar_t m_backupPath[MAX_PATH]{};
    bool m_isHidden = false;
    bool m_hasOrigAutoHide = false;
    bool m_origAutoHide = false;
};

} // namespace tao::taskbar
