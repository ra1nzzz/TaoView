#pragma once
#include "magic_core.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::magic {

using MagicInstalledCallback = void (*)(void* ctx);

class MagicStudioWindow {
public:
    bool ShowOrFocus(HINSTANCE hInst, MagicWidgetService* svc, MagicInstalledCallback onChanged, void* ctx) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    void CreateControls() noexcept;
    void RefreshInstalledList() noexcept;
    void LoadBuiltinTemplate(int idx) noexcept;
    void InstallCurrentManifest() noexcept;

    HINSTANCE m_hInst = nullptr;
    HWND m_hwnd = nullptr;
    MagicWidgetService* m_svc = nullptr;
    MagicInstalledCallback m_onChanged = nullptr;
    void* m_ctx = nullptr;
    float m_dpiScale = 1.0f;

    HFONT m_fontTitle = nullptr;
    HFONT m_fontBody = nullptr;
    HFONT m_fontMono = nullptr;
    HBRUSH m_bgBrush = nullptr;

    HWND m_lstInstalled = nullptr;
    HWND m_cmbTemplate = nullptr;
    HWND m_edtManifest = nullptr;
    HWND m_lblStatus = nullptr;
    std::vector<std::string> m_displayedIds;
};

} // namespace tao::magic
