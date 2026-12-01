#pragma once
#include "config.h"
#include "glass_surface.h"
#include "appbar_helper.h"
#include <dwrite.h>
#include <wrl/client.h>

namespace tao::topbar {

inline constexpr UINT kCmdOpenSettingsFromTopBar = 4007;

class TopBarWindow {
public:
    bool Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, const AppConfig& cfg) noexcept;
    bool RecreateSurface(gfx::SharedGfxDevice* shared) noexcept;
    void ApplyConfig(const AppConfig& cfg) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    static void CALLBACK ForeEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD);

    void UpdatePlacementAndSurface(float dpiScale) noexcept;
    void SyncAppBarState() noexcept;
    void ScheduleNextMinuteTick() noexcept;
    void UpdateForegroundAndClearance() noexcept;
    void SampleTelemetry() noexcept;
    void EnsureBrushes(ID2D1DeviceContext* ctx) noexcept;
    void ReleaseBrushes() noexcept;
    void Render() noexcept;

    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    AppBarHelper m_appBar;
    HWND m_notifyHwnd = nullptr;
    AppConfig m_cfg{};
    HWND m_hwnd = nullptr;
    HWINEVENTHOOK m_hook = nullptr;
    UINT m_msgTaskbarCreated = 0;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_font;

    // Cached D2D brushes (0 COM allocations per render)
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_bgBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_lineBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_textBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_dimBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_accentBrush;

    int m_winW = 1920;
    int m_winH = 32;
    int m_monTop = 0;
    float m_dpiScale = 1.0f;
    wchar_t m_activeTitle[128] = L"TaoView Desktop";
    int m_cpuPct = 0;
    int m_ramPct = 0;
    ULONGLONG m_prevIdle = 0;
    ULONGLONG m_prevKernel = 0;
    ULONGLONG m_prevUser = 0;
    bool m_fullscreenYielded = false;
    bool m_deviceLostPosted = false;

    static TopBarWindow* s_instance;
};

} // namespace tao::topbar
