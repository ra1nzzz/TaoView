#pragma once
#include "config.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::api {
class LocalApiServer;
}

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
                     void* ctx,
                     api::LocalApiServer* localApi = nullptr) noexcept;
    void SetLocalApi(api::LocalApiServer* localApi) noexcept { m_localApi = localApi; }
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
    void RefreshLocalApiUi() noexcept;
    void RefreshCardCheckboxes() noexcept;

    HINSTANCE m_hInst = nullptr;
    HWND m_hwnd = nullptr;
    HWND m_notifyHwnd = nullptr;
    AppConfig m_cfg{};
    ConfigAppliedCallback m_onApplied = nullptr;
    CheckUpdatesCallback m_onCheckUpdate = nullptr;
    OpenMagicStudioCallback m_onOpenStudio = nullptr;
    api::LocalApiServer* m_localApi = nullptr;
    void* m_ctx = nullptr;
    int m_activeTab = 0;
    bool m_populating = false;
    float m_dpiScale = 1.0f;

    HFONT m_fontTitle = nullptr;
    HFONT m_fontBody = nullptr;
    HBRUSH m_bgBrush = nullptr;
    HBRUSH m_sideBrush = nullptr;

    HWND m_tabBtns[10]{};
    // Per-tab control groups (up to 32 HWNDs per tab for full 1:1 parity)
    HWND m_tabCtrls[10][32]{};
    int m_tabCtrlCounts[10]{};

    // Tab 0: General
    HWND m_chkAutoStart = nullptr;
    HWND m_chkHideTaskbar = nullptr;
    HWND m_chkPauseFullscreen = nullptr;
    HWND m_chkCleanRecycle = nullptr;
    HWND m_chkAutoUpdate = nullptr;
    HWND m_trkOpacity = nullptr;
    HWND m_lblOpacityVal = nullptr;

    // Tab 1: TopBar (full 11 component toggles + height/brand)
    HWND m_chkTopBar = nullptr;
    HWND m_chkReserveWork = nullptr;
    HWND m_edtBrand = nullptr;
    HWND m_trkTopBarH = nullptr;
    HWND m_lblTopBarH = nullptr;
    HWND m_chkTbActiveWin = nullptr;
    HWND m_chkTbClock = nullptr;
    HWND m_chkTb24Hour = nullptr;
    HWND m_chkTbSeconds = nullptr;
    HWND m_chkTbStats = nullptr;
    HWND m_chkTbNetwork = nullptr;
    HWND m_chkTbBluetooth = nullptr;
    HWND m_chkTbVolume = nullptr;
    HWND m_chkTbIme = nullptr;
    HWND m_chkTbQuickPanel = nullptr;
    HWND m_chkTbNotifications = nullptr;

    // Tab 2: Dock
    HWND m_chkDock = nullptr;
    HWND m_chkDockAutoHide = nullptr;
    HWND m_chkDockStart = nullptr;
    HWND m_chkDockTray = nullptr;
    HWND m_chkDockRunningDot = nullptr;
    HWND m_chkDockSysShortcuts = nullptr;
    HWND m_chkMag = nullptr;
    HWND m_trkMag = nullptr;
    HWND m_lblMagVal = nullptr;
    HWND m_trkDockIconSize = nullptr;
    HWND m_lblDockIconSize = nullptr;
    HWND m_trkDockBottomMargin = nullptr;
    HWND m_lblDockBottomMargin = nullptr;

    // Tab 3: Widgets (global + all 11 built-in cards)
    HWND m_chkWidgets = nullptr;
    HWND m_chkWidgetsLock = nullptr;
    HWND m_edtWeatherCity = nullptr;
    HWND m_chkCards[kBuiltInCardCount]{};

    // Tab 4: DesktopZones
    HWND m_chkZones = nullptr;
    HWND m_chkHideDeskIcons = nullptr;
    HWND m_chkZonesLocked = nullptr;
    HWND m_trkZoneIconSize = nullptr;
    HWND m_lblZoneIconSize = nullptr;

    // Tab 5: Genie
    HWND m_chkGenie = nullptr;
    HWND m_trkGenieMinMs = nullptr;
    HWND m_lblGenieMinMs = nullptr;
    HWND m_trkGenieRestoreMs = nullptr;
    HWND m_lblGenieRestoreMs = nullptr;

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
    HWND m_lblApiStatus = nullptr;

    // Tab 9: About & Silent Console
    HWND m_chkSilentConsole = nullptr;
    HWND m_lblDiag = nullptr;
};

} // namespace tao::settings
