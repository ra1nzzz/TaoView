#pragma once
#include "config.h"
#include "glass_surface.h"
#include "orbit_wave_cpu.h"
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <cstdint>

namespace tao::wallpaper {

class WallpaperWindow {
public:
    bool Create(HINSTANCE hInst, const AppConfig& cfg) noexcept;
    void ApplyConfig(const AppConfig& cfg) noexcept;
    void Destroy() noexcept;
    bool IsUsingCpuRenderer() const noexcept { return m_useCpu; }
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    void RenderTick() noexcept;
    bool InitGpuPipeline() noexcept;
    void ReleaseGpuPipeline() noexcept;
    void UpdatePrimaryMonitorBounds() noexcept;
    void AttachBehindDesktopIcons() noexcept;
    void HandleDeviceLostOrFallback() noexcept;
    void LoadStaticImage(const wchar_t* path) noexcept;

    HINSTANCE m_hInst = nullptr;
    HWND m_hwnd = nullptr;
    HWND m_workerW = nullptr;
    HWND m_defView = nullptr;
    bool m_attachedToWorkerW = false;
    UINT m_msgTaskbarCreated = 0;
    AppConfig m_cfg{};

    bool m_useCpu = false;
    int m_monX = 0;
    int m_monY = 0;
    int m_monW = 1920;
    int m_monH = 1080;

    // CPU renderer state
    int m_cpuW = 0;
    int m_cpuH = 0;
    uint32_t* m_cpuPixels = nullptr;

    // Static WIC decoded image
    uint32_t* m_imgPixels = nullptr;
    int m_imgW = 0;
    int m_imgH = 0;

    // GPU DXBC shader state
    Microsoft::WRL::ComPtr<ID3D11Device> m_dev;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> m_ctx;
    Microsoft::WRL::ComPtr<IDXGISwapChain1> m_swap;
    Microsoft::WRL::ComPtr<ID3D11RenderTargetView> m_rtv;
    Microsoft::WRL::ComPtr<ID3D11VertexShader> m_vs;
    Microsoft::WRL::ComPtr<ID3D11PixelShader> m_ps;
    Microsoft::WRL::ComPtr<ID3D11Buffer> m_cb;

    LARGE_INTEGER m_qpcFreq{};
    LARGE_INTEGER m_qpcStart{};
    UINT_PTR m_timerId = 1;
};

} // namespace tao::wallpaper
