#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <dwmapi.h>

namespace tao::dock {

// Non-layered R16 native DwmRegisterThumbnail window preview popup.
// NEVER displays on unlaunched pinned icons, Start button, or Tray slots ("1 不弹").
class DockPreviewWindow {
public:
    bool Create(HINSTANCE hInst) noexcept;
    void ShowForWindow(HWND targetWindow, const wchar_t* title, POINT anchorCenterBottom, float dpiScale) noexcept;
    void Hide() noexcept;
    void Destroy() noexcept;
    bool IsVisible() const noexcept { return m_visible; }
    HWND TargetWindow() const noexcept { return m_targetHwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    void UnregisterThumb() noexcept;
    void PaintChrome(HDC hdc, int w, int h) noexcept;

    HWND m_hwnd = nullptr;
    HWND m_targetHwnd = nullptr;
    HTHUMBNAIL m_thumb = nullptr;
    bool m_visible = false;
    wchar_t m_title[128] = {};
    HFONT m_font = nullptr;
};

} // namespace tao::dock
