#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>
#include <vector>

namespace tao::desktop {

enum class DesktopItemCategory : uint8_t {
    App = 0,
    Document = 1,
    Folder = 2,
    Media = 3,
    Other = 4
};

enum class DesktopSortMode : uint8_t {
    Default = 0,
    Name = 1,
    ModifiedDesc = 2,
    Category = 3
};

struct DesktopFileItem {
    std::wstring fullPath;
    std::wstring displayName;
    std::wstring extension;
    DesktopItemCategory category = DesktopItemCategory::Other;
    bool isDirectory = false;
    bool isCommonDesktop = false;
    uint64_t modifiedTime = 0;
};

DesktopItemCategory ClassifyExtension(const wchar_t* ext, bool isDirectory) noexcept;
std::vector<DesktopFileItem> EnumerateDesktopItems(DesktopSortMode sortMode = DesktopSortMode::Default) noexcept;
bool OpenDesktopItem(const wchar_t* fullPath) noexcept;
bool RevealDesktopItemInExplorer(const wchar_t* fullPath) noexcept;
bool RenameDesktopItem(const wchar_t* fullPath, const wchar_t* newFileName) noexcept;
bool DeleteDesktopItemToRecycleBin(const wchar_t* fullPath) noexcept;
bool ShowDesktopItemProperties(HWND owner, const wchar_t* fullPath) noexcept;

} // namespace tao::desktop
