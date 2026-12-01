#pragma once
#include "config.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::settings {

using ConfigAppliedCallback = void (*)(void* ctx, const AppConfig& updated);
using CheckUpdatesCallback = void (*)(void* ctx);

class SettingsWindow {
public:
    bool ShowOrFocus(HINSTANCE hInst, HWND ownerNotify, const AppConfig& cfg,
                     ConfigAppliedCallback onApplied, CheckUpdatesCallback onCheckUpdate,
                     void* ctx) noexcept;
    void SyncFromConfig(const AppConfig& cfg) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    void CreateControls() noexcept;
    void PopulateFromConfig() noexcept;
    void CommitControlsToConfig() noexcept;

    HINSTANCE m_hInst = nullptr;
    HWND m_hwnd = nullptr;
    HWND m_notifyHwnd = nullptr;
    AppConfig m_cfg{};
    ConfigAppliedCallback m_onApplied = nullptr;
    CheckUpdatesCallback m_onCheckUpdate = nullptr;
    void* m_ctx = nullptr;
    float m_dpiScale = 1.0f;
    bool m_populating = false;

    HFONT m_fontTitle = nullptr;
    HFONT m_fontBody = nullptr;
    HBRUSH m_bgBrush = nullptr;
    HBRUSH m_cardBrush = nullptr;

    HWND m_chkDock = nullptr;
    HWND m_chkAutoHide = nullptr;
    HWND m_chkHideTaskbar = nullptr;
    HWND m_chkMag = nullptr;
    HWND m_trkMag = nullptr;
    HWND m_lblMagVal = nullptr;
    HWND m_chkTopBar = nullptr;
    HWND m_chkWidgets = nullptr;
    HWND m_chkWall = nullptr;
    HWND m_cmbPreset = nullptr;
    HWND m_edtCustomImg = nullptr;
    HWND m_btnBrowseImg = nullptr;
    HWND m_trkSpeed = nullptr;
    HWND m_lblSpeedVal = nullptr;
    HWND m_trkBright = nullptr;
    HWND m_lblBrightVal = nullptr;
    HWND m_chkCursor = nullptr;
    HWND m_btnCheckUpdate = nullptr;
    HWND m_btnClose = nullptr;
};

} // namespace tao::settings
