#pragma once
#include "dock_policy.h"
#include <vector>

namespace tao::dock {

class TrayBridge {
public:
    // Toggles Windows 11 Start Menu and repositions it cleanly above Dock (zero Shell_TrayWnd flash).
    static bool ToggleStartMenuAboveDock(int dockTopScreenY) noexcept;

    // Opens Windows 11 native tray overflow flyout (Win+B + Space/Enter) or enumerates tray items.
    static bool OpenSystemTrayOverflow() noexcept;

    // Enumerates background tray items from Windows NotifyIconSettings + live tray processes.
    static std::vector<SystemTrayItemInfo> EnumerateTrayItems() noexcept;

    // Attempts to wake a running tray-resident app (Weixin/QQ/Feishu/DingTalk/Clash) via hidden window restore or tray click.
    static bool TryWakeTrayResidentApp(const shell::PinnedAppSpec& pin) noexcept;
};

} // namespace tao::dock
