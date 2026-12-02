#pragma once
#include "config.h"
#include "glass_surface.h"
#include "appbar_helper.h"
#include "topbar_popups.h"
#include "topbar_hw.h"
#include "input_method.h"
#include <dwrite.h>
#include <wrl/client.h>
#include <string>

namespace tao::topbar {

inline constexpr UINT kCmdOpenSettingsFromTopBar = 4007;

enum class TopBarSegment : int {
    None = -1,
    Brand = 0,
    Stats = 1,
    Ime = 2,
    Network = 3,
    Bluetooth = 4,
    Volume = 5,
    QuickPanel = 6,
    Notifications = 7,
    Clock = 8
};

struct SegmentRect {
    TopBarSegment seg = TopBarSegment::None;
    float left = 0.0f;
    float right = 0.0f;
};

class TopBarWindow {
public:
    bool Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, const AppConfig& cfg) noexcept;
    bool RecreateSurface(gfx::SharedGfxDevice* shared) noexcept;
    void ApplyConfig(const AppConfig& cfg) noexcept;
    void SetMagicTopBarSummary(const wchar_t* text) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    static void CALLBACK ForeEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD);
    static void OnPopupAction(void* ctx, int actionId) noexcept;

    void UpdatePlacementAndSurface(float dpiScale) noexcept;
    void SyncAppBarState() noexcept;
    void ScheduleNextMinuteTick() noexcept;
    void UpdateForegroundAndClearance() noexcept;
    void SampleTelemetry() noexcept;
    void SampleHardwareStatus() noexcept;
    void EnsureBrushes(ID2D1DeviceContext* ctx) noexcept;
    void ReleaseBrushes() noexcept;
    void Render() noexcept;
    TopBarSegment HitTestSegment(float dipX) const noexcept;
    float GetSegmentCenterX(TopBarSegment seg) const noexcept;

    HINSTANCE m_hInst = nullptr;
    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    AppBarHelper m_appBar;
    TopBarPopupWindow m_popup;
    HWND m_notifyHwnd = nullptr;
    AppConfig m_cfg{};
    HWND m_hwnd = nullptr;
    HWND m_lastFgHwnd = nullptr;
    HWINEVENTHOOK m_hook = nullptr;
    UINT m_msgTaskbarCreated = 0;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_font;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontBold;

    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_bgBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_hoverBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_lineBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_textBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_dimBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_accentBrush;

    int m_winW = 1920;
    int m_winH = 32;
    int m_monLeft = 0;
    int m_monTop = 0;
    float m_dpiScale = 1.0f;
    wchar_t m_activeAppName[64] = L"桌面";
    wchar_t m_activeTitle[128] = L"TaoView Desktop";
    wchar_t m_magicSummary[96] = L"";
    std::wstring m_imeBadge = L"英";
    bool m_netOnline = true;
    bool m_netWifi = false;
    bool m_btOn = false;
    int m_volPct = 50;
    bool m_volMuted = false;
    bool m_dndOn = false;

    int m_cpuPct = 0;
    int m_ramPct = 0;
    ULONGLONG m_prevIdle = 0;
    ULONGLONG m_prevKernel = 0;
    ULONGLONG m_prevUser = 0;
    bool m_fullscreenYielded = false;
    bool m_deviceLostPosted = false;
    TopBarSegment m_hoveredSeg = TopBarSegment::None;
    SegmentRect m_segRects[10]{};
    int m_segCount = 0;

    static TopBarWindow* s_instance;
};

} // namespace tao::topbar
