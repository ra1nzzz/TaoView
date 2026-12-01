#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao {

class DesktopIconsToggle {
public:
    static HWND FindShellDefView() noexcept;
    static HWND FindDesktopListView() noexcept;

    bool SetNativeDesktopIconsVisible(bool visible, const wchar_t* backupPath) noexcept;
    void RestoreOriginalState(const wchar_t* backupPath) noexcept;
    bool IsHiddenByTaoView() const noexcept { return m_hiddenByTaoView; }

private:
    bool m_hiddenByTaoView = false;
};

} // namespace tao
