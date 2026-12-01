#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <d2d1_1.h>
#include <dcomp.h>
#include <dwrite.h>
#include <wrl/client.h>
#include <cstdint>

namespace tao::gfx {

inline constexpr UINT kMsgGraphicsDeviceLost = WM_APP + 99;

enum class EndDrawStatus {
    Ok,
    DeviceLost,
    Error
};

struct SharedGfxDevice {
    Microsoft::WRL::ComPtr<ID3D11Device> d3dDevice;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> d3dContext;
    Microsoft::WRL::ComPtr<IDXGIDevice> dxgiDevice;
    Microsoft::WRL::ComPtr<IDXGIFactory2> dxgiFactory;
    Microsoft::WRL::ComPtr<ID2D1Factory1> d2dFactory;
    Microsoft::WRL::ComPtr<ID2D1Device> d2dDevice;
    Microsoft::WRL::ComPtr<IDCompositionDevice> dcompDevice;
    Microsoft::WRL::ComPtr<IDWriteFactory> dwriteFactory;
    bool isWarp = false;

    bool Initialize() noexcept;
    void Shutdown() noexcept;
};

class DCompSurfaceHost {
public:
    bool Create(SharedGfxDevice* shared, HWND hwnd, int pixelW, int pixelH, float dpiScale) noexcept;
    bool Resize(int pixelW, int pixelH, float dpiScale) noexcept;
    ID2D1DeviceContext* BeginDraw() noexcept;
    EndDrawStatus EndDraw() noexcept;
    void Destroy() noexcept;

    int PixelWidth() const noexcept { return m_pixelW; }
    int PixelHeight() const noexcept { return m_pixelH; }
    float DpiScale() const noexcept { return m_dpiScale; }
    bool IsValid() const noexcept { return m_swapChain != nullptr && m_d2dCtx != nullptr; }

private:
    bool CreateSwapChainBuffers(int pixelW, int pixelH, float dpiScale) noexcept;

    SharedGfxDevice* m_shared = nullptr;
    HWND m_hwnd = nullptr;
    int m_pixelW = 0;
    int m_pixelH = 0;
    float m_dpiScale = 1.0f;

    Microsoft::WRL::ComPtr<IDXGISwapChain1> m_swapChain;
    Microsoft::WRL::ComPtr<ID2D1DeviceContext> m_d2dCtx;
    Microsoft::WRL::ComPtr<ID2D1Bitmap1> m_targetBitmap;
    Microsoft::WRL::ComPtr<IDCompositionTarget> m_dcompTarget;
    Microsoft::WRL::ComPtr<IDCompositionVisual> m_dcompVisual;
};

void ConfigureWin11GlassAttributes(HWND hwnd, int cornerPref /* 2 = Round (R8/R16), 3 = RoundSmall */) noexcept;

} // namespace tao::gfx
