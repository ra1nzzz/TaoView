#include "orbit_wave_cpu.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <dxgi.h>
#include <d3d11.h>
#include <intrin.h>
#include <wrl/client.h>
#include <cmath>
#include <cstdlib>
#include <cstring>

using Microsoft::WRL::ComPtr;

namespace tao::wallpaper {

namespace {

INIT_ONCE g_lutOnce = INIT_ONCE_STATIC_INIT;
INIT_ONCE g_csOnce = INIT_ONCE_STATIC_INIT;
CRITICAL_SECTION g_renderCs{};
float g_ignLut[64 * 64];

BOOL CALLBACK InitIgnOnceCb(PINIT_ONCE, PVOID, PVOID*) {
    for (int y = 0; y < 64; ++y) {
        for (int x = 0; x < 64; ++x) {
            float dotv = 0.06711056f * x + 0.00583715f * y;
            float frac1 = dotv - std::floor(dotv);
            float p = 52.9829189f * frac1;
            float ign = p - std::floor(p);
            g_ignLut[(y << 6) | x] = (ign - 0.5f) / 255.0f;
        }
    }
    return TRUE;
}

BOOL CALLBACK InitCsOnceCb(PINIT_ONCE, PVOID, PVOID*) {
    InitializeCriticalSection(&g_renderCs);
    return TRUE;
}

void EnsureIgnLut() noexcept {
    InitOnceExecuteOnce(&g_lutOnce, InitIgnOnceCb, nullptr, nullptr);
}

struct ScratchBuffers {
    int capW = 0;
    int capH = 0;
    int capQW = 0;
    int capQH = 0;
    float* colPx = nullptr;
    float* colPx2 = nullptr;
    float* colW1 = nullptr;
    float* colW2 = nullptr;
    float* rowPy = nullptr;
    float* rowPy2 = nullptr;
    float* qPx = nullptr;
    float* qPx2 = nullptr;
    float* qW1 = nullptr;
    float* qW2 = nullptr;
    float* qPy = nullptr;
    float* qPy2 = nullptr;
    float* qR = nullptr;
    float* qG = nullptr;
    float* qB = nullptr;
    int* qY0 = nullptr;
    int* qY1 = nullptr;
    float* qWy = nullptr;

    bool Ensure(int w, int h, int qw, int qh) noexcept {
        if (w > capW) {
            capW = w;
            _aligned_free(colPx); _aligned_free(colPx2);
            _aligned_free(colW1); _aligned_free(colW2);
            colPx  = static_cast<float*>(_aligned_malloc(sizeof(float) * w, 32));
            colPx2 = static_cast<float*>(_aligned_malloc(sizeof(float) * w, 32));
            colW1  = static_cast<float*>(_aligned_malloc(sizeof(float) * w, 32));
            colW2  = static_cast<float*>(_aligned_malloc(sizeof(float) * w, 32));
        }
        if (h > capH) {
            capH = h;
            _aligned_free(rowPy); _aligned_free(rowPy2);
            _aligned_free(qY0); _aligned_free(qY1); _aligned_free(qWy);
            rowPy  = static_cast<float*>(_aligned_malloc(sizeof(float) * h, 32));
            rowPy2 = static_cast<float*>(_aligned_malloc(sizeof(float) * h, 32));
            qY0 = static_cast<int*>(_aligned_malloc(sizeof(int) * h, 32));
            qY1 = static_cast<int*>(_aligned_malloc(sizeof(int) * h, 32));
            qWy = static_cast<float*>(_aligned_malloc(sizeof(float) * h, 32));
        }
        if (qw > capQW || qh > capQH) {
            if (qw > capQW) {
                capQW = qw;
                _aligned_free(qPx); _aligned_free(qPx2);
                _aligned_free(qW1); _aligned_free(qW2);
                qPx  = static_cast<float*>(_aligned_malloc(sizeof(float) * qw, 32));
                qPx2 = static_cast<float*>(_aligned_malloc(sizeof(float) * qw, 32));
                qW1  = static_cast<float*>(_aligned_malloc(sizeof(float) * qw, 32));
                qW2  = static_cast<float*>(_aligned_malloc(sizeof(float) * qw, 32));
            }
            if (qh > capQH) {
                capQH = qh;
                _aligned_free(qPy); _aligned_free(qPy2);
                qPy  = static_cast<float*>(_aligned_malloc(sizeof(float) * qh, 32));
                qPy2 = static_cast<float*>(_aligned_malloc(sizeof(float) * qh, 32));
            }
            _aligned_free(qR); _aligned_free(qG); _aligned_free(qB);
            size_t qn = static_cast<size_t>(capQW) * static_cast<size_t>(capQH);
            qR = static_cast<float*>(_aligned_malloc(sizeof(float) * qn, 32));
            qG = static_cast<float*>(_aligned_malloc(sizeof(float) * qn, 32));
            qB = static_cast<float*>(_aligned_malloc(sizeof(float) * qn, 32));
        }
        return colPx && colPx2 && colW1 && colW2 &&
               rowPy && rowPy2 && qY0 && qY1 && qWy &&
               qPx && qPx2 && qW1 && qW2 && qPy && qPy2 && qR && qG && qB;
    }
};

ScratchBuffers g_scratch;

void FillVolumetricQuarterScalar(
    float* qR, float* qG, float* qB,
    int qW, int qH,
    const float* px2Arr, const float* w1Arr, const float* w2Arr,
    const float* pyArr, const float* py2Arr,
    float brightness) noexcept {
    for (int y = 0; y < qH; ++y) {
        float py = pyArr[y];
        float py2 = py2Arr[y];
        float* rowR = qR + y * qW;
        float* rowG = qG + y * qW;
        float* rowB = qB + y * qW;
        for (int x = 0; x < qW; ++x) {
            float d1 = std::fabs(py - w1Arr[x] + 0.06f);
            float d2 = std::fabs(py - w2Arr[x] - 0.08f);
            float h1 = std::exp(-d1 * 3.6f);
            float h2 = std::exp(-d2 * 3.1f);
            float rad = std::exp(-(px2Arr[x] + py2) * 0.52f);
            float vg = 0.65f + 0.35f * rad;
            rowR[x] = (0.0196f * vg + 0.2588f * 0.42f * h1 + 0.4902f * 0.38f * h2) * brightness;
            rowG[x] = (0.0275f * vg + 0.3490f * 0.42f * h1 + 0.2039f * 0.38f * h2) * brightness;
            rowB[x] = (0.0706f * vg + 0.9412f * 0.42f * h1 + 1.0000f * 0.38f * h2) * brightness;
        }
    }
}

struct CompositeRowCtx {
    uint32_t* bgraOut;
    int width;
    int height;
    int qW;
    int qH;
    const ScratchBuffers* sb;
    float brightness;
    bool interactive;
    float mx;
    float my;
    LONG nextY;
};

VOID CALLBACK CompositeWorker(PTP_CALLBACK_INSTANCE, PVOID param, PTP_WORK) {
    auto* ctx = static_cast<CompositeRowCtx*>(param);
    const int w = ctx->width;
    const int h = ctx->height;
    const int qW = ctx->qW;
    const float inv4 = 0.25f;
    const ScratchBuffers* sb = ctx->sb;
    const float br = ctx->brightness;

    while (true) {
        LONG yStart = InterlockedAdd(&ctx->nextY, 16) - 16;
        if (yStart >= h) break;
        LONG yEnd = yStart + 16;
        if (yEnd > h) yEnd = h;

        for (LONG y = yStart; y < yEnd; ++y) {
            const float py = sb->rowPy[y];
            const int y0 = sb->qY0[y];
            const int y1 = sb->qY1[y];
            const float wy = sb->qWy[y];
            const float owy = 1.0f - wy;

            const float* qR0 = sb->qR + y0 * qW;
            const float* qR1 = sb->qR + y1 * qW;
            const float* qG0 = sb->qG + y0 * qW;
            const float* qG1 = sb->qG + y1 * qW;
            const float* qB0 = sb->qB + y0 * qW;
            const float* qB1 = sb->qB + y1 * qW;

            uint32_t* dst = ctx->bgraOut + y * w;
            const float* ignRow = g_ignLut + ((y & 63) << 6);

            for (int x = 0; x < w; ++x) {
                float fx = x * inv4;
                int x0 = static_cast<int>(fx);
                if (x0 >= qW - 1) x0 = qW - 1;
                int x1 = (x0 + 1 < qW) ? (x0 + 1) : x0;
                float wx = fx - x0;
                float owx = 1.0f - wx;

                float r = (qR0[x0] * owx + qR0[x1] * wx) * owy + (qR1[x0] * owx + qR1[x1] * wx) * wy;
                float g = (qG0[x0] * owx + qG0[x1] * wx) * owy + (qG1[x0] * owx + qG1[x1] * wx) * wy;
                float b = (qB0[x0] * owx + qB0[x1] * wx) * owy + (qB1[x0] * owx + qB1[x1] * wx) * wy;

                // Sparse analytic filament pass (only evaluates expensive expf near wave ridges)
                float d1 = std::fabs(py - sb->colW1[x] + 0.06f);
                float d2 = std::fabs(py - sb->colW2[x] - 0.08f);
                if (d1 < 0.34f || d2 < 0.36f) {
                    float fil1 = (d1 < 0.34f) ? std::exp(-d1 * 18.0f) : 0.0f;
                    float fil2 = (d2 < 0.36f) ? std::exp(-d2 * 15.5f) : 0.0f;
                    float cyan = fil1 * fil2 * 0.70f;
                    r += (0.2588f * 0.65f * fil1 + 0.4902f * 0.52f * fil2 + 0.1569f * cyan) * br;
                    g += (0.3490f * 0.65f * fil1 + 0.2039f * 0.52f * fil2 + 0.7098f * cyan) * br;
                    b += (0.9412f * 0.65f * fil1 + 1.0000f * 0.52f * fil2 + 0.9608f * cyan) * br;
                }

                float dith = ignRow[x & 63];
                auto toByte = [](float c) noexcept -> uint32_t {
                    if (c <= 0.0f) return 0u;
                    if (c >= 1.0f) return 255u;
                    return static_cast<uint32_t>(c * 255.0f + 0.5f);
                };
                uint32_t cr = toByte(r + dith);
                uint32_t cg = toByte(g + dith);
                uint32_t cb = toByte(b + dith);
                dst[x] = 0xFF000000u | (cr << 16) | (cg << 8) | cb;
            }
        }
    }
}

} // namespace

bool IsAvx2Supported() noexcept {
    int info[4]{};
    __cpuidex(info, 0, 0);
    if (info[0] < 7) return false;
    __cpuidex(info, 1, 0);
    bool osxsave = (info[2] & (1 << 27)) != 0;
    bool avx = (info[2] & (1 << 28)) != 0;
    if (!osxsave || !avx) return false;
    uint64_t xcr0 = _xgetbv(0);
    if ((xcr0 & 0x6) != 0x6) return false;
    __cpuidex(info, 7, 0);
    return (info[1] & (1 << 5)) != 0;
}

bool DetectNoGpuEnvironment(NoGpuReport* outReport) noexcept {
    NoGpuReport rep{};
    rep.isRdp = GetSystemMetrics(SM_REMOTESESSION) != 0;

    ComPtr<IDXGIFactory1> factory;
    if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) {
        for (UINT idx = 0;; ++idx) {
            ComPtr<IDXGIAdapter1> adapter;
            if (factory->EnumAdapters1(idx, &adapter) == DXGI_ERROR_NOT_FOUND) break;
            DXGI_ADAPTER_DESC1 desc{};
            if (FAILED(adapter->GetDesc1(&desc))) continue;
            bool isSoftware = (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0 ||
                              (desc.VendorId == 0x1414 && desc.DeviceId == 0x008C);
            if (!isSoftware && desc.DedicatedVideoMemory > 0) {
                rep.hasHardwareAdapter = true;
                uint32_t mb = static_cast<uint32_t>(desc.DedicatedVideoMemory / (1024ULL * 1024ULL));
                if (mb > rep.dedicatedVramMb) {
                    rep.dedicatedVramMb = mb;
                    std::wcsncpy(rep.adapterDesc, desc.Description, _countof(rep.adapterDesc) - 1);
                    rep.adapterDesc[_countof(rep.adapterDesc) - 1] = L'\0';
                }
            }
        }
    }

    if (!rep.isRdp && rep.hasHardwareAdapter) {
        D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
        ComPtr<ID3D11Device> dev;
        ComPtr<ID3D11DeviceContext> ctx;
        HRESULT hr = D3D11CreateDevice(
            nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            &fl, 1, D3D11_SDK_VERSION, &dev, nullptr, &ctx);
        rep.hardwareD3d11Ok = SUCCEEDED(hr);
    }

    rep.isNoGpu = rep.isRdp || !rep.hasHardwareAdapter || !rep.hardwareD3d11Ok;
    if (outReport) *outReport = rep;
    return rep.isNoGpu;
}

void ComputeCpuSurfaceSize(int monitorW, int monitorH, int* outW, int* outH) noexcept {
    if (monitorW <= 0) monitorW = 1920;
    if (monitorH <= 0) monitorH = 1080;
    double scaleX = 1920.0 / monitorW;
    double scaleY = 1080.0 / monitorH;
    double s = (scaleX < scaleY) ? scaleX : scaleY;
    if (s > 1.0) s = 1.0;
    int w = static_cast<int>(monitorW * s + 0.5);
    int h = static_cast<int>(monitorH * s + 0.5);
    if (w < 64) w = 64;
    if (h < 64) h = 64;
    if (outW) *outW = w;
    if (outH) *outH = h;
}

void RenderOrbitWaveCpuFrame(
    uint32_t* bgraOut,
    int width,
    int height,
    float timeSec,
    float speed,
    float brightness,
    float mouseX,
    float mouseY,
    bool cursorInteractive,
    bool forceSse2) noexcept {
    if (!bgraOut || width <= 0 || height <= 0) return;
    EnsureIgnLut();
    InitOnceExecuteOnce(&g_csOnce, InitCsOnceCb, nullptr, nullptr);
    EnterCriticalSection(&g_renderCs);

    if (brightness < 0.35f) brightness = 0.35f;
    if (brightness > 1.45f) brightness = 1.45f;

    const int qW = (width + 3) / 4;
    const int qH = (height + 3) / 4;
    if (!g_scratch.Ensure(width, height, qW, qH)) {
        LeaveCriticalSection(&g_renderCs);
        return;
    }

    const float aspect = static_cast<float>(width) / static_cast<float>(height);
    const float t = timeSec * speed;
    const float invW = 2.0f / static_cast<float>(width);
    const float invH = 2.0f / static_cast<float>(height);

    // Precompute Column LUT (only 1D trig calls - ZERO 2D trig!)
    for (int x = 0; x < width; ++x) {
        float px = ((x + 0.5f) * invW - 1.0f) * aspect;
        if (cursorInteractive) {
            float mx = (mouseX * 2.0f - 1.0f) * aspect;
            float dx = px - mx;
            px += dx * (-0.03f * std::exp(-dx * dx * 2.5f));
        }
        g_scratch.colPx[x] = px;
        g_scratch.colPx2[x] = px * px;
        g_scratch.colW1[x] = std::sin(px * 2.25f + t * 0.72f) * 0.24f + std::cos(px * 4.10f - t * 0.45f) * 0.09f;
        g_scratch.colW2[x] = std::cos(px * 1.85f - t * 0.58f) * 0.28f - std::sin(px * 3.30f + t * 0.37f) * 0.10f;
    }
    for (int qx = 0; qx < qW; ++qx) {
        int sx = qx * 4;
        if (sx >= width) sx = width - 1;
        g_scratch.qPx[qx]  = g_scratch.colPx[sx];
        g_scratch.qPx2[qx] = g_scratch.colPx2[sx];
        g_scratch.qW1[qx]  = g_scratch.colW1[sx];
        g_scratch.qW2[qx]  = g_scratch.colW2[sx];
    }

    // Precompute Row LUT
    for (int y = 0; y < height; ++y) {
        float py = ((y + 0.5f) * invH - 1.0f);
        g_scratch.rowPy[y] = py;
        g_scratch.rowPy2[y] = py * py;
        float fy = y * 0.25f;
        int y0 = static_cast<int>(fy);
        if (y0 >= qH - 1) y0 = qH - 1;
        int y1 = (y0 + 1 < qH) ? (y0 + 1) : y0;
        g_scratch.qY0[y] = y0;
        g_scratch.qY1[y] = y1;
        g_scratch.qWy[y] = fy - y0;
    }
    for (int qy = 0; qy < qH; ++qy) {
        int sy = qy * 4;
        if (sy >= height) sy = height - 1;
        g_scratch.qPy[qy] = g_scratch.rowPy[sy];
        g_scratch.qPy2[qy] = g_scratch.rowPy2[sy];
    }

    if (!forceSse2 && IsAvx2Supported()) {
        detail::FillVolumetricQuarterAvx2(
            g_scratch.qR, g_scratch.qG, g_scratch.qB,
            qW, qH,
            g_scratch.qPx, g_scratch.qPx2, g_scratch.qW1, g_scratch.qW2,
            g_scratch.qPy, g_scratch.qPy2, brightness);
    } else {
        FillVolumetricQuarterScalar(
            g_scratch.qR, g_scratch.qG, g_scratch.qB,
            qW, qH,
            g_scratch.qPx2, g_scratch.qW1, g_scratch.qW2,
            g_scratch.qPy, g_scratch.qPy2, brightness);
    }

    static CompositeRowCtx s_ctx{};
    static PTP_WORK s_work = nullptr;
    s_ctx.bgraOut = bgraOut;
    s_ctx.width = width;
    s_ctx.height = height;
    s_ctx.qW = qW;
    s_ctx.qH = qH;
    s_ctx.sb = &g_scratch;
    s_ctx.brightness = brightness;
    s_ctx.interactive = cursorInteractive;
    s_ctx.mx = mouseX;
    s_ctx.my = mouseY;
    s_ctx.nextY = 0;

    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    int threads = static_cast<int>(si.dwNumberOfProcessors);
    if (threads > 8) threads = 8;
    if (height >= 256 && threads > 1) {
        if (!s_work) {
            s_work = CreateThreadpoolWork(CompositeWorker, &s_ctx, nullptr);
        }
        if (s_work) {
            for (int i = 0; i < threads; ++i) SubmitThreadpoolWork(s_work);
            WaitForThreadpoolWorkCallbacks(s_work, FALSE);
            LeaveCriticalSection(&g_renderCs);
            return;
        }
    }
    CompositeWorker(nullptr, &s_ctx, nullptr);
    LeaveCriticalSection(&g_renderCs);
}

} // namespace tao::wallpaper
