#pragma once
#include "config.h"
#include "glass_surface.h"
#include <dwrite.h>
#include <wrl/client.h>

namespace tao::widgets {

enum class FluidOrbClickOutcome {
    ToggleEnabledWallpaper,
    PromptUserConfirmedEnable,
    UserDeclinedPrompt
};

// Prompt-before-enable gate for Fluid Orb card when dynamic Orbit Wave wallpaper is disabled/custom.
FluidOrbClickOutcome ResolveFluidOrbClick(bool wallpaperEnabled, const wchar_t* preset, bool promptConfirmed) noexcept;

using WallpaperChangedCallback = void (*)(void* userCtx, const AppConfig& updatedCfg);

class WidgetsWindow {
public:
    bool Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, AppConfig* cfg,
                WallpaperChangedCallback onWallpaperChanged, void* userCtx) noexcept;
    bool RecreateSurface(gfx::SharedGfxDevice* shared) noexcept;
    void ApplyConfig(const AppConfig& cfg) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);

    void UpdatePlacementAndSurface(float dpiScale) noexcept;
    void ScheduleNextMinuteTick() noexcept;
    void StartTimers() noexcept;
    void StopTimers() noexcept;
    void TriggerOrbPulse(DWORD durationMs) noexcept;
    void SampleTelemetry() noexcept;
    void EnsureBrushes(ID2D1DeviceContext* ctx) noexcept;
    void ReleaseBrushes() noexcept;
    void Render() noexcept;
    int HitTestCard(float dipX, float dipY) const noexcept; // 0=Clock, 1=RamSsd, 2=FluidOrb

    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    HWND m_notifyHwnd = nullptr;
    AppConfig* m_cfgPtr = nullptr;
    WallpaperChangedCallback m_onWallpaperChanged = nullptr;
    void* m_userCtx = nullptr;

    HWND m_hwnd = nullptr;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontLarge;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontTitle;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontBody;

    // Cached Direct2D brushes (0 COM allocations per frame)
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_cardBg;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_cardRim;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_innerBg;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_textPrim;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_textSec;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_accentBlue;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_accentViolet;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_orbHoverRim;

    int m_winW = 336;
    int m_winH = 336;
    float m_dpiScale = 1.0f;
    int m_ramPct = 0;
    int m_ssdFreeGb = 0;
    float m_orbPhase = 0.0f;
    bool m_orbHovered = false;
    bool m_orbAnimating = false;
    ULONGLONG m_orbAnimDeadlineTick = 0;
    bool m_timersActive = false;
    bool m_deviceLostPosted = false;
};

} // namespace tao::widgets
