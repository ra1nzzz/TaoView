#include "wallpaper_window.h"
#include "tokens.h"
#include "orbit_wave_vs_bc.h"
#include "orbit_wave_ps_bc.h"
#include <wincodec.h>
#include <cstring>
#include <cstdlib>

using Microsoft::WRL::ComPtr;

namespace tao::wallpaper {

namespace {

struct OrbitCBuffer {
    float params[4]; // x=time, y=speed, z=brightness, w=aspect
    float mouse[4];  // x=mx, y=my, z=interactive, w=0
};

BOOL CALLBACK FindWorkerWEnum(HWND topHwnd, LPARAM lparam) {
    HWND shellView = FindWindowExW(topHwnd, nullptr, L"SHELLDLL_DefView", nullptr);
    if (shellView) {
        HWND* outWorkerW = reinterpret_cast<HWND*>(lparam);
        *outWorkerW = FindWindowExW(nullptr, topHwnd, L"WorkerW", nullptr);
        return FALSE;
    }
    return TRUE;
}

} // namespace

void WallpaperWindow::UpdatePrimaryMonitorBounds() noexcept {
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    if (GetMonitorInfoW(mon, &mi)) {
        m_monX = mi.rcMonitor.left;
        m_monY = mi.rcMonitor.top;
        m_monW = mi.rcMonitor.right - mi.rcMonitor.left;
        m_monH = mi.rcMonitor.bottom - mi.rcMonitor.top;
    }
}

void WallpaperWindow::AttachBehindDesktopIcons() noexcept {
    if (!m_hwnd) return;
    HWND progman = FindWindowW(L"Progman", L"Program Manager");
    if (!progman) progman = FindWindowW(L"Progman", nullptr);

    HWND targetParent = nullptr;
    HWND defViewForZ = nullptr;
    bool raisedDesktop = false;

    if (progman) {
        DWORD_PTR res = 0;
        // Win11 24H2/25H2 Build 26100/26200+ Raised Desktop signature
        SendMessageTimeoutW(progman, 0x052C, 0xD, 0x1, SMTO_NORMAL, 500, &res);
        HWND progmanDefView = FindWindowExW(progman, nullptr, L"SHELLDLL_DefView", nullptr);
        HWND progmanWorker = FindWindowExW(progman, nullptr, L"WorkerW", nullptr);
        if (progmanDefView && progmanWorker) {
            targetParent = progman;
            defViewForZ = progmanDefView;
            raisedDesktop = true;
        } else {
            SendMessageTimeoutW(progman, 0x052C, 0, 0, SMTO_NORMAL, 500, &res);
            HWND classicWorker = nullptr;
            EnumWindows(FindWorkerWEnum, reinterpret_cast<LPARAM>(&classicWorker));
            if (classicWorker) {
                targetParent = classicWorker;
            } else if (progmanDefView) {
                targetParent = progman;
                defViewForZ = progmanDefView;
                raisedDesktop = true;
            }
        }
    }

    if (targetParent && IsWindow(targetParent)) {
        m_workerW = targetParent;
        m_defView = defViewForZ;
        m_attachedToWorkerW = true;

        LONG_PTR style = GetWindowLongPtrW(m_hwnd, GWL_STYLE);
        style &= ~static_cast<LONG_PTR>(WS_POPUP);
        style |= static_cast<LONG_PTR>(WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS);
        SetWindowLongPtrW(m_hwnd, GWL_STYLE, style);

        if (raisedDesktop) {
            LONG_PTR ex = GetWindowLongPtrW(m_hwnd, GWL_EXSTYLE);
            ex |= static_cast<LONG_PTR>(WS_EX_LAYERED | WS_EX_TRANSPARENT);
            SetWindowLongPtrW(m_hwnd, GWL_EXSTYLE, ex);
            SetLayeredWindowAttributes(m_hwnd, 0, 255, LWA_ALPHA);
        }

        SetParent(m_hwnd, targetParent);

        // Translate primary monitor screen coordinates to parent client space (fixes negative secondary monitor coords)
        POINT topLeft{ m_monX, m_monY };
        ScreenToClient(targetParent, &topLeft);
        HWND insertAfter = (defViewForZ && IsWindow(defViewForZ)) ? defViewForZ : HWND_TOP;
        SetWindowPos(m_hwnd, insertAfter, topLeft.x, topLeft.y, m_monW, m_monH,
                     SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
    } else {
        m_workerW = nullptr;
        m_defView = nullptr;
        m_attachedToWorkerW = false;
        SetParent(m_hwnd, nullptr);
        LONG_PTR style = GetWindowLongPtrW(m_hwnd, GWL_STYLE);
        style &= ~static_cast<LONG_PTR>(WS_CHILD);
        style |= static_cast<LONG_PTR>(WS_POPUP | WS_VISIBLE);
        SetWindowLongPtrW(m_hwnd, GWL_STYLE, style);
        SetWindowPos(m_hwnd, HWND_BOTTOM, m_monX, m_monY, m_monW, m_monH,
                     SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
    }
}

void WallpaperWindow::ReleaseGpuPipeline() noexcept {
    m_cb.Reset();
    m_ps.Reset();
    m_vs.Reset();
    m_rtv.Reset();
    m_swap.Reset();
    m_ctx.Reset();
    m_dev.Reset();
}

bool WallpaperWindow::InitGpuPipeline() noexcept {
    ReleaseGpuPipeline();
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
                                 &fl, 1, D3D11_SDK_VERSION, &m_dev, nullptr, &m_ctx))) {
        return false;
    }
    ComPtr<IDXGIDevice> dxgiDev;
    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIFactory2> factory;
    if (FAILED(m_dev.As(&dxgiDev)) || FAILED(dxgiDev->GetAdapter(&adapter)) ||
        FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) {
        ReleaseGpuPipeline();
        return false;
    }
    DXGI_SWAP_CHAIN_DESC1 sc{};
    sc.Width = static_cast<UINT>(m_monW);
    sc.Height = static_cast<UINT>(m_monH);
    sc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    sc.SampleDesc.Count = 1;
    sc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sc.BufferCount = 2;
    sc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    if (FAILED(factory->CreateSwapChainForHwnd(m_dev.Get(), m_hwnd, &sc, nullptr, nullptr, &m_swap))) {
        ReleaseGpuPipeline();
        return false;
    }
    ComPtr<ID3D11Texture2D> back;
    if (FAILED(m_swap->GetBuffer(0, IID_PPV_ARGS(&back))) ||
        FAILED(m_dev->CreateRenderTargetView(back.Get(), nullptr, &m_rtv)) ||
        FAILED(m_dev->CreateVertexShader(g_orbitWaveVS, sizeof(g_orbitWaveVS), nullptr, &m_vs)) ||
        FAILED(m_dev->CreatePixelShader(g_orbitWavePS, sizeof(g_orbitWavePS), nullptr, &m_ps))) {
        ReleaseGpuPipeline();
        return false;
    }
    D3D11_BUFFER_DESC bd{};
    bd.ByteWidth = sizeof(OrbitCBuffer);
    bd.Usage = D3D11_USAGE_DEFAULT;
    bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    if (FAILED(m_dev->CreateBuffer(&bd, nullptr, &m_cb))) {
        ReleaseGpuPipeline();
        return false;
    }
    return true;
}

void WallpaperWindow::HandleDeviceLostOrFallback() noexcept {
    ReleaseGpuPipeline();
    NoGpuReport rep{};
    m_useCpu = DetectNoGpuEnvironment(&rep);
    if (!m_useCpu && !InitGpuPipeline()) {
        m_useCpu = true;
    }
    if (m_useCpu && !m_cpuPixels) {
        ComputeCpuSurfaceSize(m_monW, m_monH, &m_cpuW, &m_cpuH);
        m_cpuPixels = static_cast<uint32_t*>(_aligned_malloc(static_cast<size_t>(m_cpuW) * m_cpuH * 4, 32));
    }
}

void WallpaperWindow::LoadStaticImage(const wchar_t* path) noexcept {
    std::free(m_imgPixels);
    m_imgPixels = nullptr;
    m_imgW = m_imgH = 0;
    if (!path || !*path) return;

    ComPtr<IWICImagingFactory> wic;
    if (FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic)))) return;
    ComPtr<IWICBitmapDecoder> dec;
    if (FAILED(wic->CreateDecoderFromFilename(path, nullptr, GENERIC_READ, WICDecodeMetadataCacheOnLoad, &dec))) return;
    ComPtr<IWICBitmapFrameDecode> frame;
    if (FAILED(dec->GetFrame(0, &frame))) return;
    ComPtr<IWICFormatConverter> conv;
    if (FAILED(wic->CreateFormatConverter(&conv))) return;
    if (FAILED(conv->Initialize(frame.Get(), GUID_WICPixelFormat32bppBGRA,
                                WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom))) return;
    UINT w = 0, h = 0;
    conv->GetSize(&w, &h);
    if (w == 0 || h == 0 || w > 7680 || h > 4320) return;
    m_imgPixels = static_cast<uint32_t*>(std::malloc(static_cast<size_t>(w) * h * 4));
    if (!m_imgPixels) return;
    if (FAILED(conv->CopyPixels(nullptr, w * 4, w * h * 4, reinterpret_cast<BYTE*>(m_imgPixels)))) {
        std::free(m_imgPixels);
        m_imgPixels = nullptr;
        return;
    }
    m_imgW = static_cast<int>(w);
    m_imgH = static_cast<int>(h);
}

bool WallpaperWindow::Create(HINSTANCE hInst, const AppConfig& cfg) noexcept {
    m_hInst = hInst;
    m_cfg = cfg;
    QueryPerformanceFrequency(&m_qpcFreq);
    QueryPerformanceCounter(&m_qpcStart);
    m_msgTaskbarCreated = RegisterWindowMessageW(L"TaskbarCreated");

    UpdatePrimaryMonitorBounds();

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeWallpaper";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    RegisterClassExW(&wc);

    m_hwnd = CreateWindowExW(
        WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT,
        wc.lpszClassName, L"TaoView Wallpaper",
        WS_POPUP,
        m_monX, m_monY, m_monW, m_monH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    AttachBehindDesktopIcons();

    NoGpuReport rep{};
    m_useCpu = DetectNoGpuEnvironment(&rep);
    if (!m_useCpu && !InitGpuPipeline()) {
        m_useCpu = true;
    }

    if (m_useCpu) {
        ComputeCpuSurfaceSize(m_monW, m_monH, &m_cpuW, &m_cpuH);
        m_cpuPixels = static_cast<uint32_t*>(_aligned_malloc(static_cast<size_t>(m_cpuW) * m_cpuH * 4, 32));
    }

    ApplyConfig(cfg);
    return true;
}

void WallpaperWindow::ApplyConfig(const AppConfig& cfg) noexcept {
    m_cfg = cfg;
    if (!m_hwnd) return;
    if (!cfg.wallpaperEnabled) {
        KillTimer(m_hwnd, m_timerId);
        ShowWindow(m_hwnd, SW_HIDE);
        return;
    }
    if (_wcsicmp(cfg.wallpaperPreset, L"custom") == 0 && cfg.customImagePath[0]) {
        LoadStaticImage(cfg.customImagePath);
    }
    ShowWindow(m_hwnd, SW_SHOWNOACTIVATE);
    RenderTick();

    int fps = cfg.wallpaperFpsLimit;
    if (fps < 15) fps = 15;
    if (fps > 120) fps = 120;
    UINT intervalMs = static_cast<UINT>(1000 / fps);
    if (_wcsicmp(cfg.wallpaperPreset, L"custom") == 0 || _wcsicmp(cfg.wallpaperPreset, L"solid") == 0) {
        KillTimer(m_hwnd, m_timerId); // 0% idle CPU on static/solid wallpapers
    } else {
        SetTimer(m_hwnd, m_timerId, intervalMs, nullptr);
    }
}

void WallpaperWindow::RenderTick() noexcept {
    if (!m_hwnd || !m_cfg.wallpaperEnabled) return;

    if (_wcsicmp(m_cfg.wallpaperPreset, L"solid") == 0) {
        HDC hdc = GetDC(m_hwnd);
        if (hdc) {
            RECT rc{ 0, 0, m_monW, m_monH };
            HBRUSH br = CreateSolidBrush(RGB(5, 7, 18)); // tokens::kVoidArgb
            FillRect(hdc, &rc, br);
            DeleteObject(br);
            ReleaseDC(m_hwnd, hdc);
        }
        return;
    }

    if (_wcsicmp(m_cfg.wallpaperPreset, L"custom") == 0 && m_imgPixels && m_imgW > 0 && m_imgH > 0) {
        HDC hdc = GetDC(m_hwnd);
        if (hdc) {
            BITMAPINFO bmi{};
            bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = m_imgW;
            bmi.bmiHeader.biHeight = -m_imgH; // top-down
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = BI_RGB;
            SetStretchBltMode(hdc, HALFTONE);
            StretchDIBits(hdc, 0, 0, m_monW, m_monH, 0, 0, m_imgW, m_imgH,
                          m_imgPixels, &bmi, DIB_RGB_COLORS, SRCCOPY);
            ReleaseDC(m_hwnd, hdc);
        }
        return;
    }

    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    float timeSec = static_cast<float>(static_cast<double>(now.QuadPart - m_qpcStart.QuadPart) /
                                       static_cast<double>(m_qpcFreq.QuadPart));

    float mx = 0.5f, my = 0.5f;
    if (m_cfg.wallpaperCursorInteractive) {
        POINT pt{};
        if (GetCursorPos(&pt)) {
            mx = static_cast<float>(pt.x - m_monX) / static_cast<float>(m_monW);
            my = static_cast<float>(pt.y - m_monY) / static_cast<float>(m_monH);
        }
    }

    if (!m_useCpu && m_swap && m_ctx && m_rtv && m_vs && m_ps && m_cb) {
        OrbitCBuffer cbData{};
        cbData.params[0] = timeSec;
        cbData.params[1] = m_cfg.wallpaperSpeed;
        cbData.params[2] = m_cfg.wallpaperBrightness;
        cbData.params[3] = static_cast<float>(m_monW) / static_cast<float>(m_monH);
        cbData.mouse[0] = mx;
        cbData.mouse[1] = my;
        cbData.mouse[2] = m_cfg.wallpaperCursorInteractive ? 1.0f : 0.0f;
        m_ctx->UpdateSubresource(m_cb.Get(), 0, nullptr, &cbData, 0, 0);

        D3D11_VIEWPORT vp{ 0.0f, 0.0f, static_cast<float>(m_monW), static_cast<float>(m_monH), 0.0f, 1.0f };
        m_ctx->RSSetViewports(1, &vp);
        ID3D11RenderTargetView* rtvs[] = { m_rtv.Get() };
        m_ctx->OMSetRenderTargets(1, rtvs, nullptr);
        m_ctx->IASetInputLayout(nullptr);
        m_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        m_ctx->VSSetShader(m_vs.Get(), nullptr, 0);
        m_ctx->PSSetShader(m_ps.Get(), nullptr, 0);
        ID3D11Buffer* cbs[] = { m_cb.Get() };
        m_ctx->PSSetConstantBuffers(0, 1, cbs);
        m_ctx->Draw(3, 0);
        HRESULT hr = m_swap->Present(1, 0);
        if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) {
            HandleDeviceLostOrFallback();
        }
        return;
    }

    if (m_cpuPixels && m_cpuW > 0 && m_cpuH > 0) {
        RenderOrbitWaveCpuFrame(
            m_cpuPixels, m_cpuW, m_cpuH, timeSec,
            m_cfg.wallpaperSpeed, m_cfg.wallpaperBrightness,
            mx, my, m_cfg.wallpaperCursorInteractive);

        HDC hdc = GetDC(m_hwnd);
        if (hdc) {
            BITMAPINFO bmi{};
            bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = m_cpuW;
            bmi.bmiHeader.biHeight = -m_cpuH;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = BI_RGB;
            if (m_cpuW == m_monW && m_cpuH == m_monH) {
                SetDIBitsToDevice(hdc, 0, 0, m_cpuW, m_cpuH, 0, 0, 0, m_cpuH,
                                  m_cpuPixels, &bmi, DIB_RGB_COLORS);
            } else {
                SetStretchBltMode(hdc, COLORONCOLOR);
                StretchDIBits(hdc, 0, 0, m_monW, m_monH, 0, 0, m_cpuW, m_cpuH,
                              m_cpuPixels, &bmi, DIB_RGB_COLORS, SRCCOPY);
            }
            ReleaseDC(m_hwnd, hdc);
        }
    }
}

void WallpaperWindow::Destroy() noexcept {
    if (m_hwnd) {
        KillTimer(m_hwnd, m_timerId);
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
    _aligned_free(m_cpuPixels);
    m_cpuPixels = nullptr;
    std::free(m_imgPixels);
    m_imgPixels = nullptr;
    ReleaseGpuPipeline();
}

LRESULT CALLBACK WallpaperWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<WallpaperWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    if (self->m_msgTaskbarCreated != 0 && msg == self->m_msgTaskbarCreated) {
        self->UpdatePrimaryMonitorBounds();
        self->AttachBehindDesktopIcons();
        self->RenderTick();
        return 0;
    }
    if (msg == WM_DISPLAYCHANGE) {
        self->UpdatePrimaryMonitorBounds();
        self->AttachBehindDesktopIcons();
        if (self->m_useCpu) {
            ComputeCpuSurfaceSize(self->m_monW, self->m_monH, &self->m_cpuW, &self->m_cpuH);
            _aligned_free(self->m_cpuPixels);
            self->m_cpuPixels = static_cast<uint32_t*>(
                _aligned_malloc(static_cast<size_t>(self->m_cpuW) * self->m_cpuH * 4, 32));
        } else if (self->m_swap) {
            self->HandleDeviceLostOrFallback();
        }
        self->RenderTick();
        return 0;
    }
    if (msg == WM_TIMER && wp == self->m_timerId) {
        self->RenderTick();
        return 0;
    }
    if (msg == WM_ERASEBKGND) return 1;
    if (msg == WM_PAINT) {
        PAINTSTRUCT ps{};
        BeginPaint(hwnd, &ps);
        EndPaint(hwnd, &ps);
        if (_wcsicmp(self->m_cfg.wallpaperPreset, L"custom") == 0 ||
            _wcsicmp(self->m_cfg.wallpaperPreset, L"solid") == 0) {
            self->RenderTick();
        }
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::wallpaper
