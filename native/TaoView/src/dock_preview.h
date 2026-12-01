#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <dwmapi.h>

namespace tao::dock {

using PreviewPointerLeftCallback = void (*)(void* ctx);

// Non-layered R16 native DwmRegisterThumbnail window preview popup.
// NEVER displays on unlaunched pinned icons, Start button, or Tray slots ("1 不弹").
class DockPreviewWindow {
public:
    bool Create(HINSTANCE hInst, PreviewPointerLeftCallback onLeave = nullptr, void* leaveCtx = nullptr) noexcept;
    void ShowForWindow(HWND targetWindow, const wchar_t* title, POINT anchorCenterBottom, float dpiScale) noexcept;
    void Hide() noexcept;
    void Destroy() noexcept;
    bool IsVisible() const noexcept { return m_visible; }
    bool IsPointerInside() const noexcept { return m_pointerInside; }
    HWND TargetWindow() const noexcept { return m_targetHwnd; }
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    void UnregisterThumb() noexcept;
    void EnsureGdiResources(float dpiScale) noexcept;
    void ReleaseGdiResources() noexcept;
    void PaintChrome(HDC hdc, int w, int h) noexcept;

    HWND m_hwnd = nullptr;
    HWND m_targetHwnd = nullptr;
    HTHUMBNAIL m_thumb = nullptr;
    bool m_visible = false;
    bool m_pointerInside = false;
    float m_dpiScale = 1.0f;
    int m_headerH = 26;
    wchar_t m_title[128] = {};
    HFONT m_font = nullptr;
    HBRUSH m_bgBrush = nullptr;
    HPEN m_rimPen = nullptr;
    PreviewPointerLeftCallback m_onLeave = nullptr;
    void* m_leaveCtx = nullptr;
};

} // namespace tao::dock
