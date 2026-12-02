#pragma once
#include "config.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::settings {

using ConfigAppliedCallback = void (*)(void* ctx, const AppConfig& updated);
using CheckUpdatesCallback = void (*)(void* ctx);
using OpenMagicStudioCallback = void (*)(void* ctx);

class SettingsWindow {
public:
    bool ShowOrFocus(HINSTANCE hInst, HWND ownerNotify, const AppConfig& cfg,
                     ConfigAppliedCallback onApplied,
                     CheckUpdatesCallback onCheckUpdate,
                     OpenMagicStudioCallback onOpenStudio,
                     void* ctx) noexcept;
    void SyncFromConfig(const AppConfig& cfg) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    void CreateControls() noexcept;
    void SwitchTab(int tabIdx) noexcept;
    void PopulateFromConfig() noexcept;
    void CommitControlsToConfig() noexcept;
    void RefreshDiagnosticsText() noexcept;

    HINSTANCE m_hInst = nullptr;
    HWND m_hwnd = nullptr;
    HWND m_notifyHwnd = nullptr;
    AppConfig m_cfg{};
    ConfigAppliedCallback m_onApplied = nullptr;
    CheckUpdatesCallback m_onCheckUpdate = nullptr;
    OpenMagicStudioCallback m_onOpenStudio = nullptr;
    void* m_ctx = nullptr;
    int m_activeTab = 0;
    bool m_populating = false;
    float m_dpiScale = 1.0f;

    HFONT m_fontTitle = nullptr;
    HFONT m_fontBody = nullptr;
    HBRUSH m_bgBrush = nullptr;
    HBRUSH m_sideBrush = nullptr;

    HWND m_tabBtns[10]{};
    // Per-tab control groups (up to 16 HWNDs per tab for instant show/hide)
    HWND m_tabCtrls[10][16]{};
    int m_tabCtrlCounts[10]{};

    // Tab 0: General
    HWND m_chkAutoStart = nullptr;
    HWND m_chkHideTaskbar = nullptr;
    HWND m_chkPauseFullscreen = nullptr;
    HWND m_chkCleanRecycle = nullptr;
    HWND m_chkAutoUpdate = nullptr;
    HWND m_trkOpacity = nullptr;
    HWND m_lblOpacityVal = nullptr;

    // Tab 1: TopBar
    HWND m_chkTopBar = nullptr;
    HWND m_chkReserveWork = nullptr;
    HWND m_edtBrand = nullptr;
    HWND m_trkTopBarH = nullptr;
    HWND m_lblTopBarH = nullptr;

    // Tab 2: Dock
    HWND m_chkDock = nullptr;
    HWND m_chkDockAutoHide = nullptr;
    HWND m_chkDockStart = nullptr;
    HWND m_chkDockTray = nullptr;
    HWND m_chkMag = nullptr;
    HWND m_trkMag = nullptr;
    HWND m_lblMagVal = nullptr;

    // Tab 3: Widgets
    HWND m_chkWidgets = nullptr;
    HWND m_chkWidgetsLock = nullptr;
    HWND m_edtWeatherCity = nullptr;

    // Tab 4: DesktopZones
    HWND m_chkZones = nullptr;
    HWND m_chkHideDeskIcons = nullptr;

    // Tab 5: Genie
    HWND m_chkGenie = nullptr;

    // Tab 6: Wallpaper
    HWND m_chkWall = nullptr;
    HWND m_cmbPreset = nullptr;
    HWND m_edtCustomImg = nullptr;
    HWND m_trkSpeed = nullptr;
    HWND m_lblSpeedVal = nullptr;
    HWND m_trkBright = nullptr;
    HWND m_lblBrightVal = nullptr;
    HWND m_chkCursor = nullptr;

    // Tab 8: MagicWidgets & Local API
    HWND m_chkLocalApi = nullptr;
    HWND m_edtApiPort = nullptr;

    // Tab 9: About & Silent Console
    HWND m_chkSilentConsole = nullptr;
    HWND m_lblDiag = nullptr;
};

} // namespace tao::settings
