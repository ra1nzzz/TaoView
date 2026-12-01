#pragma once
#include "config.h"
#include "glass_surface.h"
#include "dock_math.h"
#include "dock_preview.h"
#include <wincodec.h>
#include <wrl/client.h>

namespace tao::dock {

struct DockItem {
    bool isStartButton = false;
    bool isRunning = false;
    HWND targetHwnd = nullptr;
    wchar_t title[128] = {};
    wchar_t exePath[260] = {};
    SpringState scaleSpring{};
    Microsoft::WRL::ComPtr<ID2D1Bitmap> iconBmp;
    D2D1_RECT_F iconSrcRect{};
    bool hasSrcRect = false;
};

class DockWindow {
public:
    bool Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, const AppConfig& cfg) noexcept;
    bool RecreateSurface(gfx::SharedGfxDevice* shared) noexcept;
    void ApplyConfig(const AppConfig& cfg) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    static void CALLBACK WinEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD);
    static void OnPreviewPointerLeft(void* ctx) noexcept;

    void RefreshItems() noexcept;
    void UpdatePlacementAndSurface(float dpiScale) noexcept;
    void EnsureBrushes(ID2D1DeviceContext* ctx) noexcept;
    void ReleaseBrushes() noexcept;
    void Render() noexcept;
    void UpdateAnimationTick() noexcept;
    float ComputeEffectivePitchDip() const noexcept;
    float ComputePillLeftDip(float pillW) const noexcept;
    int HitTestSlot(float dipX, float dipY) const noexcept;
    Microsoft::WRL::ComPtr<ID2D1Bitmap> ExtractIconBitmap(
        HWND hwnd, const wchar_t* exePath, ID2D1DeviceContext* ctx,
        D2D1_RECT_F* outSrcRect, bool* outHasSrcRect) noexcept;

    static constexpr int kMaxItems = 24;

    HINSTANCE m_hInst = nullptr;
    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    HWND m_notifyHwnd = nullptr;
    DockPreviewWindow m_preview;
    AppConfig m_cfg{};

    HWND m_hwnd = nullptr;
    HWINEVENTHOOK m_hook = nullptr;
    Microsoft::WRL::ComPtr<IWICImagingFactory> m_wic;

    // Cached Direct2D brushes (0 COM allocations per animation frame)
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_fillBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_rimBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_tileBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_glyphBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_activeDotBrush;

    DockItem m_items[kMaxItems]{};
    int m_itemCount = 0;

    bool m_hovering = false;
    float m_hoverDipX = -1.0f;
    int m_hoveredSlot = -1;
    int m_winW = 680;
    int m_winH = 128;
    float m_monLogW = 1920.0f;
    float m_dpiScale = 1.0f;
    bool m_animating = false;
    bool m_deviceLostPosted = false;
    LARGE_INTEGER m_qpcFreq{};
    LARGE_INTEGER m_lastTick{};

    static DockWindow* s_instance;
};

} // namespace tao::dock
