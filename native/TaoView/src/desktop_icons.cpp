#include "desktop_icons.h"
#include "backup_store.h"

namespace tao {

namespace {

BOOL CALLBACK FindDefViewEnum(HWND topHwnd, LPARAM lparam) noexcept {
    HWND candidate = FindWindowExW(topHwnd, nullptr, L"SHELLDLL_DefView", nullptr);
    if (candidate) {
        *reinterpret_cast<HWND*>(lparam) = candidate;
        return FALSE;
    }
    return TRUE;
}

} // namespace

HWND DesktopIconsToggle::FindShellDefView() noexcept {
    HWND progman = FindWindowW(L"Progman", nullptr);
    if (progman) {
        HWND defView = FindWindowExW(progman, nullptr, L"SHELLDLL_DefView", nullptr);
        if (defView) return defView;
    }

    HWND found = nullptr;
    EnumWindows(FindDefViewEnum, reinterpret_cast<LPARAM>(&found));
    return found;
}

HWND DesktopIconsToggle::FindDesktopListView() noexcept {
    HWND defView = FindShellDefView();
    if (!defView) return nullptr;
    HWND listView = FindWindowExW(defView, nullptr, L"SysListView32", L"FolderView");
    return listView ? listView : defView;
}

bool DesktopIconsToggle::SetNativeDesktopIconsVisible(bool visible, const wchar_t* backupPath) noexcept {
    HWND target = FindDesktopListView();
    if (!target) return false;

    BackupState st{};
    LoadBackupState(backupPath, &st);
    if (!st.hasOriginalDesktopIconsVisible) {
        st.hasOriginalDesktopIconsVisible = true;
        st.originalDesktopIconsVisible = (IsWindowVisible(target) != FALSE);
        SaveBackupState(backupPath, st);
    }

    if (!visible) {
        ShowWindow(target, SW_HIDE);
        m_hiddenByTaoView = true;
    } else {
        ShowWindow(target, SW_SHOWNA);
        m_hiddenByTaoView = false;
    }
    return true;
}

void DesktopIconsToggle::RestoreOriginalState(const wchar_t* backupPath) noexcept {
    BackupState st{};
    bool loaded = (backupPath && *backupPath) ? LoadBackupState(backupPath, &st) : false;
    if (!m_hiddenByTaoView && (!loaded || !st.hasOriginalDesktopIconsVisible)) {
        return;
    }
    bool shouldShow = (!loaded || !st.hasOriginalDesktopIconsVisible) ? true : st.originalDesktopIconsVisible;
    HWND target = FindDesktopListView();
    if (target) {
        ShowWindow(target, shouldShow ? SW_SHOWNA : SW_HIDE);
    }
    if (loaded && st.hasOriginalDesktopIconsVisible && backupPath && *backupPath) {
        st.hasOriginalDesktopIconsVisible = false;
        SaveBackupState(backupPath, st);
    }
    m_hiddenByTaoView = false;
}

} // namespace tao
