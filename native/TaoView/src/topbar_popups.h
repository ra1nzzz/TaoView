#pragma once
#include "glass_surface.h"
#include "input_method.h"
#include "topbar_hw.h"
#include <dwrite.h>
#include <wrl/client.h>

namespace tao::topbar {

enum class TopBarPopupKind {
    None,
    BrandHub,
    Ime,
    Network,
    Bluetooth,
    Volume,
    QuickPanel,
    Notifications,
    Calendar
};

using PopupActionCallback = void (*)(void* ctx, int actionId);

class TopBarPopupWindow {
public:
    bool Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, PopupActionCallback onAction, void* ctx) noexcept;
    bool RecreateSurface(gfx::SharedGfxDevice* shared) noexcept;
    void SetBrandHubState(bool widgetsEnabled, bool wallpaperEnabled, bool hideNativeIcons) noexcept;
    void ShowPopup(TopBarPopupKind kind, int anchorScreenX, int anchorScreenY, float dpiScale, HWND lastFgHwnd) noexcept;
    void Hide() noexcept;
    void Destroy() noexcept;

    bool IsVisible() const noexcept { return m_visible; }
    TopBarPopupKind ActiveKind() const noexcept { return m_kind; }
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);

    void RefreshPopupData() noexcept;
    void EnsureBrushes(ID2D1DeviceContext* ctx) noexcept;
    void ReleaseBrushes() noexcept;
    void Render() noexcept;
    void HandleClick(float dipX, float dipY) noexcept;
    void HandleDrag(float dipX, float dipY) noexcept;

    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    PopupActionCallback m_onAction = nullptr;
    void* m_ctx = nullptr;
    HWND m_hwnd = nullptr;
    HWND m_lastFgHwnd = nullptr;
    TopBarPopupKind m_kind = TopBarPopupKind::None;
    bool m_visible = false;
    bool m_draggingVol = false;
    bool m_draggingBright = false;
    float m_hoverY = -1.0f;
    bool m_hubWidgetsEnabled = true;
    bool m_hubWallpaperEnabled = true;
    bool m_hubHideNativeIcons = false;

    int m_winW = 300;
    int m_winH = 260;
    float m_logW = 300.0f;
    float m_logH = 260.0f;
    float m_dpiScale = 1.0f;

    // Cached popup data snapshots
    ime::InputMethodSnapshot m_ime{};
    hw::NetworkSnapshot m_net{};
    hw::BluetoothSnapshot m_bt{};
    hw::AudioSnapshot m_audio{};
    hw::BrightnessSnapshot m_bright{};
    hw::NotificationSnapshot m_notif{};
    int m_calYear = 2026;
    int m_calMonth = 1;

    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontTitle;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontBody;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontSmall;

    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_bgBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_cardBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_rimBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_textPrim;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_textSec;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_accentBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_greenBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_trackBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_hoverBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_dangerBgBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_dangerRimBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_dangerTextBrush;
};

} // namespace tao::topbar
