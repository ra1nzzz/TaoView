#pragma once
#include "window_identity.h"
#include <vector>

namespace tao::dock {

struct EnumeratedWindow {
    HWND hwnd = nullptr;
    DWORD pid = 0;
    std::wstring title;
    std::wstring processName;
    std::wstring executablePath;
    std::wstring appUserModelId;
    std::wstring relaunchCommand;
    std::wstring relaunchIconResource;
    std::wstring relaunchDisplayName;
    std::wstring appGroupKey;
    bool isStandaloneApp = false;
    bool isMinimized = false;
    bool isActive = false;
};

struct WindowGroup {
    std::wstring groupKey;
    std::wstring displayName;
    std::wstring processName;
    std::wstring executablePath;
    std::wstring appUserModelId;
    std::wstring relaunchCommand;
    std::wstring relaunchIconResource;
    bool isStandaloneApp = false;
    std::vector<EnumeratedWindow> windows;
};

bool IsTopLevelAppWindow(HWND hwnd) noexcept;
std::vector<EnumeratedWindow> EnumerateAppWindows() noexcept;
std::vector<WindowGroup> GroupWindows(const std::vector<EnumeratedWindow>& windows) noexcept;

} // namespace tao::dock
