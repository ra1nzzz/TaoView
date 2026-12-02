#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::tray {

using TrayCommandCallback = void (*)(void* ctx, UINT cmdId);

inline constexpr UINT kCmdOpenSettings = 4000;
inline constexpr UINT kCmdToggleDock = 4001;
inline constexpr UINT kCmdToggleTopBar = 4002;
inline constexpr UINT kCmdToggleWidgets = 4003;
inline constexpr UINT kCmdToggleWallpaper = 4004;
inline constexpr UINT kCmdCheckUpdate = 4005;
inline constexpr UINT kCmdExit = 4006;
inline constexpr UINT kCmdToggleHideTaskbar = 4007;
inline constexpr UINT kCmdTaskbarCreatedEvent = 4008;
inline constexpr UINT kCmdOpenMagicStudio = 4009;
inline constexpr UINT kCmdMagicChanged = 4010;
inline constexpr UINT kCmdToggleNativeIcons = 4011;
inline constexpr UINT kCmdReattachLayers = 4012;
inline constexpr UINT kCmdResetLayout = 4013;
inline constexpr UINT kCmdResetDefaults = 4014;
inline constexpr UINT kCmdReloadWidgets = 4015;

inline constexpr UINT kMsgAppCommand = WM_APP + 50;

class TrayIconHost {
public:
    bool Create(HINSTANCE hInst, TrayCommandCallback onCmd, void* ctx) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    bool AddTrayIcon() noexcept;

    HINSTANCE m_hInst = nullptr;
    HWND m_hwnd = nullptr;
    TrayCommandCallback m_onCmd = nullptr;
    void* m_ctx = nullptr;
    UINT m_msgTaskbarCreated = 0;
    bool m_added = false;
    int m_retryCount = 0;
};

} // namespace tao::tray
