#include "glass_surface.h"
#include <dwmapi.h>

using Microsoft::WRL::ComPtr;

namespace tao::gfx {

#ifndef DWMWA_WINDOW_CORNER_PREFERENCE
#define DWMWA_WINDOW_CORNER_PREFERENCE 33
#endif
#ifndef DWMWA_SYSTEMBACKDROP_TYPE
#define DWMWA_SYSTEMBACKDROP_TYPE 38
#endif

bool SharedGfxDevice::Initialize() noexcept {
    Shutdown();

    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    D3D_FEATURE_LEVEL levels[] = {
        D3D_FEATURE_LEVEL_11_1,
        D3D_FEATURE_LEVEL_11_0,
        D3D_FEATURE_LEVEL_10_1,
        D3D_FEATURE_LEVEL_10_0
    };

    HRESULT hr = D3D11CreateDevice(
        nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
        levels, _countof(levels), D3D11_SDK_VERSION,
        &d3dDevice, nullptr, &d3dContext);
    if (FAILED(hr)) {
        isWarp = true;
        hr = D3D11CreateDevice(
            nullptr, D3D_DRIVER_TYPE_WARP, nullptr, flags,
            levels, _countof(levels), D3D11_SDK_VERSION,
            &d3dDevice, nullptr, &d3dContext);
        if (FAILED(hr)) return false;
    }

    if (FAILED(d3dDevice.As(&dxgiDevice))) { Shutdown(); return false; }
    ComPtr<IDXGIAdapter> adapter;
    if (FAILED(dxgiDevice->GetAdapter(&adapter))) { Shutdown(); return false; }
    if (FAILED(adapter->GetParent(IID_PPV_ARGS(&dxgiFactory)))) { Shutdown(); return false; }

    D2D1_FACTORY_OPTIONS opts{};
    if (FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, __uuidof(ID2D1Factory1),
                                 &opts, reinterpret_cast<void**>(d2dFactory.GetAddressOf())))) {
        Shutdown();
        return false;
    }
    if (FAILED(d2dFactory->CreateDevice(dxgiDevice.Get(), &d2dDevice))) { Shutdown(); return false; }
    if (FAILED(DCompositionCreateDevice(dxgiDevice.Get(), IID_PPV_ARGS(&dcompDevice)))) { Shutdown(); return false; }

    DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
                        reinterpret_cast<IUnknown**>(dwriteFactory.GetAddressOf()));
    return true;
}

void SharedGfxDevice::Shutdown() noexcept {
    dwriteFactory.Reset();
    dcompDevice.Reset();
    d2dDevice.Reset();
    d2dFactory.Reset();
    dxgiFactory.Reset();
    dxgiDevice.Reset();
    d3dContext.Reset();
    d3dDevice.Reset();
    isWarp = false;
}

bool DCompSurfaceHost::Create(SharedGfxDevice* shared, HWND hwnd, int pixelW, int pixelH, float dpiScale) noexcept {
    Destroy();
    if (!shared || !shared->dcompDevice || !shared->dxgiFactory || !shared->d2dDevice || !hwnd) return false;
    m_shared = shared;
    m_hwnd = hwnd;

    if (FAILED(shared->d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &m_d2dCtx)) ||
        FAILED(shared->dcompDevice->CreateTargetForHwnd(hwnd, TRUE, &m_dcompTarget)) ||
        FAILED(shared->dcompDevice->CreateVisual(&m_dcompVisual)) ||
        !CreateSwapChainBuffers(pixelW, pixelH, dpiScale) ||
        FAILED(m_dcompVisual->SetContent(m_swapChain.Get())) ||
        FAILED(m_dcompTarget->SetRoot(m_dcompVisual.Get()))) {
        Destroy();
        return false;
    }
    m_shared->dcompDevice->Commit();
    return true;
}

bool DCompSurfaceHost::CreateSwapChainBuffers(int pixelW, int pixelH, float dpiScale) noexcept {
    if (pixelW < 1) pixelW = 1;
    if (pixelH < 1) pixelH = 1;
    m_pixelW = pixelW;
    m_pixelH = pixelH;
    m_dpiScale = (dpiScale > 0.25f) ? dpiScale : 1.0f;

    m_targetBitmap.Reset();
    if (m_d2dCtx) m_d2dCtx->SetTarget(nullptr);

    if (!m_swapChain) {
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = static_cast<UINT>(pixelW);
        desc.Height = static_cast<UINT>(pixelH);
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.Stereo = FALSE;
        desc.SampleDesc.Count = 1;
        desc.SampleDesc.Quality = 0;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        desc.Scaling = DXGI_SCALING_STRETCH;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
        desc.AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED;
        if (FAILED(m_shared->dxgiFactory->CreateSwapChainForComposition(
                m_shared->dxgiDevice.Get(), &desc, nullptr, &m_swapChain))) {
            return false;
        }
    } else {
        HRESULT rhr = m_swapChain->ResizeBuffers(0, static_cast<UINT>(pixelW), static_cast<UINT>(pixelH),
                                                 DXGI_FORMAT_UNKNOWN, 0);
        if (FAILED(rhr)) return false;
    }

    ComPtr<IDXGISurface> backSurface;
    if (FAILED(m_swapChain->GetBuffer(0, IID_PPV_ARGS(&backSurface)))) return false;

    D2D1_BITMAP_PROPERTIES1 props = D2D1::BitmapProperties1(
        D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
        96.0f * m_dpiScale, 96.0f * m_dpiScale);

    if (FAILED(m_d2dCtx->CreateBitmapFromDxgiSurface(backSurface.Get(), &props, &m_targetBitmap))) {
        return false;
    }
    m_d2dCtx->SetDpi(96.0f * m_dpiScale, 96.0f * m_dpiScale);
    return true;
}

bool DCompSurfaceHost::Resize(int pixelW, int pixelH, float dpiScale) noexcept {
    if (!m_swapChain || !m_shared) return false;
    if (pixelW == m_pixelW && pixelH == m_pixelH && dpiScale == m_dpiScale) return true;
    return CreateSwapChainBuffers(pixelW, pixelH, dpiScale);
}

ID2D1DeviceContext* DCompSurfaceHost::BeginDraw() noexcept {
    if (!m_d2dCtx || !m_targetBitmap) return nullptr;
    m_d2dCtx->SetTarget(m_targetBitmap.Get());
    m_d2dCtx->BeginDraw();
    return m_d2dCtx.Get();
}

EndDrawStatus DCompSurfaceHost::EndDraw() noexcept {
    if (!m_d2dCtx || !m_swapChain || !m_shared) return EndDrawStatus::Error;
    HRESULT hr = m_d2dCtx->EndDraw();
    m_d2dCtx->SetTarget(nullptr);
    if (hr == D2DERR_RECREATE_TARGET) return EndDrawStatus::DeviceLost;
    if (FAILED(hr)) return EndDrawStatus::Error;

    // Composition swap chains are VSync-composited by DWM; Present(0, 0) avoids serializing UI-thread stalls across windows
    hr = m_swapChain->Present(0, 0);
    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET || hr == D2DERR_RECREATE_TARGET) {
        return EndDrawStatus::DeviceLost;
    }
    if (FAILED(hr)) return EndDrawStatus::Error;

    if (FAILED(m_shared->dcompDevice->Commit())) {
        return EndDrawStatus::DeviceLost;
    }
    return EndDrawStatus::Ok;
}

void DCompSurfaceHost::Destroy() noexcept {
    if (m_dcompTarget) m_dcompTarget->SetRoot(nullptr);
    if (m_dcompVisual) m_dcompVisual->SetContent(nullptr);
    if (m_shared && m_shared->dcompDevice) m_shared->dcompDevice->Commit();
    m_dcompVisual.Reset();
    m_dcompTarget.Reset();
    m_targetBitmap.Reset();
    m_swapChain.Reset();
    m_d2dCtx.Reset();
    m_shared = nullptr;
    m_hwnd = nullptr;
}

void ConfigureWin11GlassAttributes(HWND hwnd, int cornerPref) noexcept {
    if (!hwnd) return;
    DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, &cornerPref, sizeof(cornerPref));
    int backdrop = 3; // DWMSBT_TRANSIENTWINDOW (Acrylic)
    DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, &backdrop, sizeof(backdrop));
    BOOL darkMode = TRUE;
    DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, &darkMode, sizeof(darkMode));
}

} // namespace tao::gfx
