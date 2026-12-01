#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::tray {

using TrayCommandCallback = void (*)(void* ctx, UINT cmdId);

inline constexpr UINT kCmdToggleDock = 4001;
inline constexpr UINT kCmdToggleTopBar = 4002;
inline constexpr UINT kCmdToggleWidgets = 4003;
inline constexpr UINT kCmdToggleWallpaper = 4004;
inline constexpr UINT kCmdCheckUpdate = 4005;
inline constexpr UINT kCmdExit = 4006;

class TrayIconHost {
public:
    bool Create(HINSTANCE hInst, TrayCommandCallback onCmd, void* ctx) noexcept;
    void Destroy() noexcept;

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    HWND m_hwnd = nullptr;
    TrayCommandCallback m_onCmd = nullptr;
    void* m_ctx = nullptr;
    bool m_added = false;
};

} // namespace tao::tray
