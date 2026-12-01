#pragma once
#include <cstdint>

namespace tao::wallpaper {

struct NoGpuReport {
    bool isNoGpu = false;
    bool isRdp = false;
    bool hasHardwareAdapter = false;
    bool hardwareD3d11Ok = false;
    uint32_t dedicatedVramMb = 0;
    wchar_t adapterDesc[128] = L"Unknown";
};

bool DetectNoGpuEnvironment(NoGpuReport* outReport = nullptr) noexcept;
bool IsAvx2Supported() noexcept;
void ComputeCpuSurfaceSize(int monitorW, int monitorH, int* outW, int* outH) noexcept;

// Renders one BGRA8 frame of the Tokyo-Night Orbit Wave using dual-rate 1/4 volumetric
// + sparse full-res filament + ColLUT/RowLUT trig-sum optimization (AVX2 / SSE2).
// If forceScalarOrSse2 is true, skips AVX2 so tests can verify AVX2 vs SSE2 parity.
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
    bool forceSse2 = false) noexcept;

namespace detail {
void FillVolumetricQuarterAvx2(
    float* qR, float* qG, float* qB,
    int qW, int qH,
    const float* pxArr, const float* px2Arr,
    const float* w1Arr, const float* w2Arr,
    const float* pyArr, const float* py2Arr,
    float brightness) noexcept;
} // namespace detail

} // namespace tao::wallpaper
