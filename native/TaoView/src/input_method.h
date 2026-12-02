#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>
#include <vector>

namespace tao::ime {

struct InputMethodProfile {
    uint32_t profileType = 0; // 1 = TSF TIP, 2 = KeyboardLayout
    uint16_t langId = 0;
    GUID clsid{};
    GUID guidProfile{};
    HKL hkl = nullptr;
    std::wstring displayName;
    std::wstring shortBadge; // e.g. L"中", L"英", L"拼", L"JP"
    bool isActive = false;
    bool isChinese = false;
};

struct InputMethodSnapshot {
    std::wstring activeBadge = L"英";
    std::wstring activeName = L"English";
    bool isChineseMode = false;
    HKL activeHkl = nullptr;
    std::vector<InputMethodProfile> profiles;
};

InputMethodSnapshot QuerySnapshot(HWND targetHwnd) noexcept;
bool ActivateProfile(HWND targetHwnd, const InputMethodProfile& profile) noexcept;
bool ToggleChineseEnglishMode(HWND targetHwnd) noexcept;

} // namespace tao::ime
