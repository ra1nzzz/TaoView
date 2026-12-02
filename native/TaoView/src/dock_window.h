#pragma once
#include "config.h"
#include "glass_surface.h"
#include "dock_math.h"
#include "dock_preview.h"
#include "window_enumerator.h"
#include "dock_policy.h"
#include "tray_bridge.h"
#include "genie_overlay.h"
#include <shellapi.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <vector>

namespace tao::dock {

enum class DockSlotKind : uint8_t {
    StartButton = 0,
    PinnedApp = 1,
    RunningApp = 2,
    ThisPC = 3,
    RecycleBin = 4,
    WindowsSettings = 5,
    TrayButton = 6
};

struct DockItem {
    DockSlotKind kind = DockSlotKind::RunningApp;
    bool isPinned = false;
    bool isRunning = false;
    std::wstring pinId;
    std::wstring groupKey;
    std::wstring title;
    std::wstring exePath;
    std::wstring arguments;
    std::wstring appUserModelId;
    std::vector<EnumeratedWindow> windows;
    HWND targetHwnd = nullptr;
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

    void LoadPinnedAppsFromConfig() noexcept;
    void SavePinnedAppsToConfig() noexcept;
    void RefreshItems() noexcept;
    void UpdatePlacementAndSurface(float dpiScale) noexcept;
    void EnsureBrushes(ID2D1DeviceContext* ctx) noexcept;
    void ReleaseBrushes() noexcept;
    void Render() noexcept;
    void UpdateAnimationTick() noexcept;
    float ComputeEffectivePitchDip() const noexcept;
    float ComputePillLeftDip(float pillW) const noexcept;
    int HitTestSlot(float dipX, float dipY) const noexcept;
    RECT GetSlotScreenRect(int slotIdx) const noexcept;
    void HandleSlotLeftClick(int slotIdx) noexcept;
    void HandleSlotMiddleClick(int slotIdx) noexcept;
    void HandleSlotRightClick(int slotIdx) noexcept;
    void HandleDroppedFiles(HDROP hDrop) noexcept;
    bool IsDipPointInActivePill(float dipX, float dipY) const noexcept;
    void UpdateHitRegion(bool expandedForHover) noexcept;
    void UpdateAutoHidePoll() noexcept;
    Microsoft::WRL::ComPtr<ID2D1Bitmap> ExtractIconBitmap(
        const DockItem& item, ID2D1DeviceContext* ctx,
        D2D1_RECT_F* outSrcRect, bool* outHasSrcRect) noexcept;

    static constexpr int kMaxItems = 28;

    HINSTANCE m_hInst = nullptr;
    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    HWND m_notifyHwnd = nullptr;
    DockPreviewWindow m_preview;
    genie::GenieOverlayWindow m_genie;
    AppConfig m_cfg{};

    HWND m_hwnd = nullptr;
    HWINEVENTHOOK m_hookSys = nullptr;
    HWINEVENTHOOK m_hookObj = nullptr;
    Microsoft::WRL::ComPtr<IWICImagingFactory> m_wic;

    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_fillBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_rimBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_tileBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_glyphBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_activeDotBrush;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_multiDotBrush;

    std::vector<shell::PinnedAppSpec> m_pinnedApps;
    DockItem m_items[kMaxItems]{};
    int m_itemCount = 0;

    bool m_hovering = false;
    bool m_autoHidden = false;
    bool m_regionExpanded = false;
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
