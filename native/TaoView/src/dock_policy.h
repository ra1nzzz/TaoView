#pragma once
#include "window_enumerator.h"
#include <string>
#include <vector>

namespace tao::dock {

enum class DockWindowGroupActionKind {
    None,
    Activate,
    Restore,
    Minimize
};

struct DockWindowGroupAction {
    DockWindowGroupActionKind kind = DockWindowGroupActionKind::None;
    HWND targetHwnd = nullptr;
};

struct SystemTrayItemInfo {
    std::wstring id;
    std::wstring displayName;
    std::wstring tooltip;
    std::wstring processName;
    std::wstring executablePath;
    HWND ownerHwnd = nullptr;
    UINT callbackMsg = 0;
    UINT uID = 0;
    RECT boundsPx{};
};

std::wstring GetPrimaryExecutableName(const shell::PinnedAppSpec& pin) noexcept;
bool IsMultiWindowOrShellApp(const shell::PinnedAppSpec& pin) noexcept;
bool IsTrayResidentSingleInstanceApp(const shell::PinnedAppSpec& pin) noexcept;
std::vector<std::wstring> GetEquivalentProcessNames(const shell::PinnedAppSpec& pin) noexcept;
std::vector<std::wstring> BuildLocalizedHints(const shell::PinnedAppSpec& pin) noexcept;
bool MatchesRunningProcess(const shell::PinnedAppSpec& pin, const wchar_t* procName, const wchar_t* procExePath) noexcept;
bool MatchesRealTrayItem(
    const shell::PinnedAppSpec& pin,
    const std::vector<std::wstring>& aliasProcNames,
    const std::vector<std::wstring>& localizedHints,
    const SystemTrayItemInfo& trayItem) noexcept;
bool ShouldFallbackLaunchWhenProcessRunning(
    const shell::PinnedAppSpec& pin,
    bool trayIconInvoked,
    bool hiddenWindowRestored) noexcept;
DockWindowGroupAction ChooseMultiWindowAction(
    const std::vector<EnumeratedWindow>& groupWindows,
    HWND currentForegroundHwnd) noexcept;

// v2.4.7 Recycle Bin query / confirmation message / empty helpers
struct RecycleBinInfo {
    bool available = false;
    int64_t itemCount = 0;
    int64_t totalBytes = 0;
};

RecycleBinInfo QueryRecycleBin() noexcept;
std::wstring FormatByteSize(int64_t bytes) noexcept;
std::wstring BuildEmptyRecycleBinConfirmMessage(const RecycleBinInfo& info) noexcept;
bool EmptyRecycleBinNow(bool showProgressUi = false, bool playSound = true) noexcept;

} // namespace tao::dock
