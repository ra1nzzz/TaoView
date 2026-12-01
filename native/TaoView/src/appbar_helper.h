#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::topbar {

// Pure, deterministically testable geometry guard preventing foreground windows from sitting under the 32 DIP TopBar.
bool ComputeTopBarClearance(
    const RECT& winRect,
    const RECT& monitorRect,
    const RECT& workRect,
    int topBarBottomY,
    bool isMinimized,
    bool isFullscreen,
    RECT* outAdjusted) noexcept;

class AppBarHelper {
public:
    bool Register(HWND hwnd, int heightPx, const RECT& monitorRect) noexcept;
    bool UpdatePosition(int heightPx, const RECT& monitorRect) noexcept;
    void Unregister() noexcept;
    bool IsRegistered() const noexcept { return m_isRegistered; }

    static bool IsWindowFullscreenOnMonitor(HWND hwnd, const RECT& monitorRect) noexcept;
    static void EnsureForegroundWindowClearsTopBar(HWND topBarHwnd, int topBarBottomY) noexcept;

private:
    HWND m_hwnd = nullptr;
    UINT m_callbackMsg = 0;
    bool m_isRegistered = false;
};

} // namespace tao::topbar
