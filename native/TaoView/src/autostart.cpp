#include "autostart.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdio>

namespace tao {

namespace {
constexpr const wchar_t* kRunSubkey = L"Software\\Microsoft\\Windows\\CurrentVersion\\Run";
constexpr const wchar_t* kValueName = L"TaoView";
} // namespace

bool IsAutoStartEnabled() noexcept {
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, kRunSubkey, 0, KEY_QUERY_VALUE, &hKey) != ERROR_SUCCESS) {
        return false;
    }
    DWORD type = 0;
    DWORD cb = 0;
    LONG rc = RegQueryValueExW(hKey, kValueName, nullptr, &type, nullptr, &cb);
    RegCloseKey(hKey);
    return (rc == ERROR_SUCCESS) && (type == REG_SZ || type == REG_EXPAND_SZ) && (cb > sizeof(wchar_t));
}

bool SetAutoStartEnabled(bool enabled) noexcept {
    HKEY hKey = nullptr;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, kRunSubkey, 0, nullptr, 0, KEY_SET_VALUE | KEY_QUERY_VALUE,
                        nullptr, &hKey, nullptr) != ERROR_SUCCESS) {
        return false;
    }
    LONG rc = ERROR_SUCCESS;
    if (enabled) {
        wchar_t exePath[MAX_PATH]{};
        DWORD len = GetModuleFileNameW(nullptr, exePath, MAX_PATH);
        if (len == 0 || len >= MAX_PATH - 4) {
            RegCloseKey(hKey);
            return false;
        }
        wchar_t quoted[MAX_PATH + 4];
        int qlen = std::swprintf(quoted, MAX_PATH + 4, L"\"%s\"", exePath);
        if (qlen <= 0) {
            RegCloseKey(hKey);
            return false;
        }
        rc = RegSetValueExW(hKey, kValueName, 0, REG_SZ,
                            reinterpret_cast<const BYTE*>(quoted),
                            static_cast<DWORD>((qlen + 1) * sizeof(wchar_t)));
    } else {
        rc = RegDeleteValueW(hKey, kValueName);
        if (rc == ERROR_FILE_NOT_FOUND) rc = ERROR_SUCCESS;
    }
    RegCloseKey(hKey);
    return rc == ERROR_SUCCESS;
}

} // namespace tao
