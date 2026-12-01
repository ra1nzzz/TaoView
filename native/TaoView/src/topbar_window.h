#pragma once
#include "config.h"
#include "glass_surface.h"
#include <dwrite.h>
#include <wrl/client.h>

namespace tao::topbar {

class TopBarWindow {
public:
    bool Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, const AppConfig& cfg) noexcept;
    void ApplyConfig(const AppConfig& cfg) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    static void CALLBACK ForeEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD);

    void ScheduleNextMinuteTick() noexcept;
    void UpdateForegroundTitle() noexcept;
    void SampleTelemetry() noexcept;
    void Render() noexcept;

    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    AppConfig m_cfg{};
    HWND m_hwnd = nullptr;
    HWINEVENTHOOK m_hook = nullptr;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_font;

    int m_winW = 1920;
    int m_winH = 32;
    float m_dpiScale = 1.0f;
    wchar_t m_activeTitle[128] = L"TaoView Desktop";
    int m_cpuPct = 0;
    int m_ramPct = 0;
    ULONGLONG m_prevIdle = 0;
    ULONGLONG m_prevKernel = 0;
    ULONGLONG m_prevUser = 0;

    static TopBarWindow* s_instance;
};

} // namespace tao::topbar
