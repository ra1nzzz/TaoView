#pragma once
#include "glass_surface.h"
#include <d3d11.h>
#include <dxgi1_2.h>
#include <dcomp.h>
#include <wrl/client.h>
#include <cstdint>
#include <vector>

namespace tao::genie {

struct RectF {
    float left = 0.0f;
    float top = 0.0f;
    float width = 0.0f;
    float height = 0.0f;
    bool IsEmpty() const noexcept { return width <= 0.0f || height <= 0.0f; }
    float Right() const noexcept { return left + width; }
    float Bottom() const noexcept { return top + height; }
};

struct GenieVertex {
    float x, y;
    float u, v;
};

// Tight-union overlay rect helper matching v2.4 GenieOverlayWindow::ComputeTightOverlayBounds
RectF ComputeTightOverlayBounds(RectF windowDip, RectF targetIconDip, RectF fallbackPrimaryDip) noexcept;

// Generates 2D Bezier genie-warp mesh vertices at progress t in [0, 1] (minimize: 0->1, restore: 1->0)
void ComputeGenieMeshVertices(
    const RectF& winLocal,
    const RectF& targetLocal,
    int cols, int rows,
    float progress,
    std::vector<GenieVertex>* outVerts) noexcept;

// Disables/restores Windows native minimize/maximize window animations cleanly
class SystemAnimationHelper {
public:
    void SuppressNativeMinAnimation() noexcept;
    void RestoreOriginalState() noexcept;
private:
    bool m_saved = false;
    int m_origMinAnimate = 1;
};

// Captures a BGRA32 snapshot of a live HWND via PrintWindow (PW_RENDERFULLCONTENT) with BitBlt fallback
bool CaptureWindowBgra(HWND targetHwnd, int* outW, int* outH, std::vector<uint32_t>* outPixels) noexcept;

class GenieOverlayWindow {
public:
    bool Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared) noexcept;
    void PlayMinimize(HWND targetHwnd, RECT targetIconPx, int durationMs = 280) noexcept;
    void PlayRestore(HWND targetHwnd, RECT targetIconPx, int durationMs = 300) noexcept;
    void Destroy() noexcept;
    bool IsPlaying() const noexcept { return m_playing; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    void StartAnimation(HWND targetHwnd, RECT targetIconPx, bool isRestore, int durationMs) noexcept;
    void RenderFrame() noexcept;
    void StopAnimation(bool applyFinalWindowState) noexcept;

    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    SystemAnimationHelper m_sysAnim;
    HWND m_hwnd = nullptr;
    HWND m_targetHwnd = nullptr;
    bool m_isRestore = false;
    bool m_playing = false;
    int m_durationMs = 280;
    float m_dpiScale = 1.0f;
    RECT m_overlayPx{};
    RectF m_winLocal{};
    RectF m_iconLocal{};
    LARGE_INTEGER m_qpcFreq{};
    LARGE_INTEGER m_startTick{};
    Microsoft::WRL::ComPtr<ID2D1Bitmap> m_snapBmp;
};

} // namespace tao::genie
