#include "taskbar_helper.h"
#include "backup_store.h"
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

void TaskbarHelper::SetHidden(bool hide, const wchar_t* backupPath) noexcept {
    if (!m_hasOrigAutoHide) {
        BackupState st{};
        if (backupPath && *backupPath && LoadBackupState(backupPath, &st) && st.hasOriginalTaskbarAutoHide) {
            m_origAutoHide = st.originalTaskbarAutoHide;
        } else {
            m_origAutoHide = GetCurrentAutoHideState();
        }
        m_hasOrigAutoHide = true;
    }
    if (hide) {
        if (backupPath && *backupPath) {
            BackupState st{};
            LoadBackupState(backupPath, &st);
            if (!st.hasOriginalTaskbarAutoHide) {
                st.hasOriginalTaskbarAutoHide = true;
                st.originalTaskbarAutoHide = m_origAutoHide;
                SaveBackupState(backupPath, st);
            }
        }
        ApplyAutoHideState(true);
        m_isHidden = true;
        HideAllTaskbarWindows();
    } else {
        RestoreOriginalState(backupPath);
    }
}

void TaskbarHelper::EnsureHiddenIfEnabled() noexcept {
    if (!m_isHidden) return;
    HideAllTaskbarWindows();
}

void TaskbarHelper::RestoreOriginalState(const wchar_t* backupPath) noexcept {
    bool wasHidden = m_isHidden;
    m_isHidden = false;
    bool hasBackup = false;
    bool backupOrigAutoHide = false;
    if (backupPath && *backupPath) {
        BackupState st{};
        if (LoadBackupState(backupPath, &st) && st.hasOriginalTaskbarAutoHide) {
            hasBackup = true;
            backupOrigAutoHide = st.originalTaskbarAutoHide;
        }
    }
    if (!wasHidden && !hasBackup) {
        return;
    }
    ShowAllTaskbarWindows();
    if (hasBackup) {
        ApplyAutoHideState(backupOrigAutoHide);
        // Clear restored flag so a future run with hiding disabled won't clobber user OS preferences
        BackupState st{};
        if (LoadBackupState(backupPath, &st)) {
            st.hasOriginalTaskbarAutoHide = false;
            SaveBackupState(backupPath, st);
        }
    } else if (m_hasOrigAutoHide) {
        ApplyAutoHideState(m_origAutoHide);
    }
}

} // namespace tao::taskbar
