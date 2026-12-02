#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>

namespace tao::shell {

struct WindowAppIdentity {
    std::wstring appUserModelId;
    std::wstring relaunchCommand;
    std::wstring relaunchIconResource;
    std::wstring relaunchDisplayName;
    bool isStandaloneApp = false;
    std::wstring appGroupKey;
};

struct PinnedAppSpec {
    std::wstring id;
    std::wstring name;
    std::wstring executablePath;
    std::wstring arguments;
    std::wstring iconPath;
    std::wstring appUserModelId;
    int kind = 0; // 0=App,1=ThisPC,2=RecycleBin,3=Settings,4=Folder,5=StartMenu,6=WindowsSettings,7=TrayDrawer
};

struct WindowIdentityProbe {
    HWND hwnd = nullptr;
    std::wstring processName;
    std::wstring executablePath;
    std::wstring title;
    std::wstring appUserModelId;
    std::wstring relaunchCommand;
    bool isStandaloneApp = false;
    std::wstring appGroupKey;
};

WindowAppIdentity ReadWindowIdentity(HWND hwnd, const wchar_t* processName, const wchar_t* executablePath) noexcept;

WindowAppIdentity ClassifyIdentity(
    const wchar_t* processName,
    const wchar_t* executablePath,
    const wchar_t* aumid,
    const wchar_t* relaunchCommand,
    const wchar_t* relaunchIconResource,
    const wchar_t* relaunchDisplayName) noexcept;

bool IsDefaultBrowserAumid(const wchar_t* aumid) noexcept;
std::wstring ExtractChromiumAppId(const wchar_t* argsOrCommand) noexcept;
bool TrySplitCommandLine(const wchar_t* commandLine, std::wstring* outExePath, std::wstring* outArgs) noexcept;
bool IsPinnedAppMatch(const PinnedAppSpec& pin, const WindowIdentityProbe& win) noexcept;

} // namespace tao::shell
