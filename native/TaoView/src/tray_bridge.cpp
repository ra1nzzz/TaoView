#include "tray_bridge.h"
#include <dwmapi.h>
#include <tlhelp32.h>
#include <cstring>

namespace tao::dock {

namespace {

bool IsStartMenuHostHwnd(HWND hwnd) noexcept {
    if (!hwnd || !IsWindowVisible(hwnd)) return false;
    DWORD cloaked = 0;
    if (SUCCEEDED(DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked != 0) {
        return false;
    }
    wchar_t cls[64]{};
    GetClassNameW(hwnd, cls, _countof(cls));
    if (_wcsicmp(cls, L"Windows.UI.Core.CoreWindow") != 0 && _wcsicmp(cls, L"XamlExplorerHostIslandWindow") != 0) {
        return false;
    }
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!hProc) return false;
    wchar_t exe[260]{};
    DWORD sz = _countof(exe);
    bool match = false;
    if (QueryFullProcessImageNameW(hProc, 0, exe, &sz)) {
        const wchar_t* slash = std::wcsrchr(exe, L'\\');
        const wchar_t* fn = slash ? (slash + 1) : exe;
        match = (_wcsicmp(fn, L"StartMenuExperienceHost.exe") == 0 ||
                 _wcsicmp(fn, L"SearchHost.exe") == 0);
    }
    CloseHandle(hProc);
    return match;
}

HWND FindVisibleStartMenuWindow() noexcept {
    HWND found = nullptr;
    EnumWindows([](HWND hwnd, LPARAM lp) -> BOOL {
        if (IsStartMenuHostHwnd(hwnd)) {
            *reinterpret_cast<HWND*>(lp) = hwnd;
            return FALSE;
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&found));
    return found;
}

bool TryRestoreHiddenWindowForAliases(const std::vector<std::wstring>& aliases) noexcept {
    struct Ctx {
        const std::vector<std::wstring>* aliases;
        bool restored;
    } ctx{ &aliases, false };

    EnumWindows([](HWND hwnd, LPARAM lp) -> BOOL {
        auto* c = reinterpret_cast<Ctx*>(lp);
        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (pid == 0) return TRUE;
        HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        if (!hProc) return TRUE;
        wchar_t exe[260]{};
        DWORD sz = _countof(exe);
        bool ok = QueryFullProcessImageNameW(hProc, 0, exe, &sz) != FALSE;
        CloseHandle(hProc);
        if (!ok) return TRUE;

        const wchar_t* slash = std::wcsrchr(exe, L'\\');
        const wchar_t* fn = slash ? (slash + 1) : exe;
        wchar_t stem[128]{};
        std::wcsncpy(stem, fn, _countof(stem) - 1);
        wchar_t* dot = std::wcsrchr(stem, L'.');
        if (dot) *dot = L'\0';

        bool match = false;
        for (const auto& a : *c->aliases) {
            if (_wcsicmp(stem, a.c_str()) == 0) { match = true; break; }
        }
        if (!match) return TRUE;

        if (GetWindowTextLengthW(hwnd) > 0 && GetWindow(hwnd, GW_OWNER) == nullptr) {
            LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
            if ((style & WS_CAPTION) || (style & WS_SYSMENU) || (style & WS_POPUP)) {
                ShowWindow(hwnd, SW_RESTORE);
                ShowWindow(hwnd, SW_SHOW);
                SetForegroundWindow(hwnd);
                c->restored = true;
                return FALSE;
            }
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&ctx));

    return ctx.restored;
}

} // namespace

bool TrayBridge::ToggleStartMenuAboveDock(int dockTopScreenY) noexcept {
    INPUT in[2]{};
    in[0].type = INPUT_KEYBOARD; in[0].ki.wVk = VK_LWIN;
    in[1].type = INPUT_KEYBOARD; in[1].ki.wVk = VK_LWIN; in[1].ki.dwFlags = KEYEVENTF_KEYUP;
    SendInput(2, in, sizeof(INPUT));

    // Poll briefly on background thread to float Start Menu cleanly 12px above Dock
    if (dockTopScreenY > 100) {
        struct RepositionArg { int dockTopY; };
        auto* arg = new (std::nothrow) RepositionArg{ dockTopScreenY };
        if (arg) {
            HANDLE th = CreateThread(nullptr, 0, [](LPVOID p) -> DWORD {
                auto* a = static_cast<RepositionArg*>(p);
                int dockY = a->dockTopY;
                delete a;
                for (int i = 0; i < 12; ++i) {
                    Sleep(25);
                    HWND sm = FindVisibleStartMenuWindow();
                    if (sm) {
                        RECT rc{};
                        if (GetWindowRect(sm, &rc)) {
                            int h = rc.bottom - rc.top;
                            int w = rc.right - rc.left;
                            if (h > 100 && rc.bottom > dockY - 8) {
                                int newY = dockY - 12 - h;
                                if (newY < 36) newY = 36;
                                SetWindowPos(sm, HWND_TOPMOST, rc.left, newY, w, h, SWP_NOSIZE | SWP_NOACTIVATE);
                            }
                        }
                        break;
                    }
                }
                return 0;
            }, arg, 0, nullptr);
            if (th) CloseHandle(th);
            else delete arg;
        }
    }
    return true;
}

bool TrayBridge::OpenSystemTrayOverflow() noexcept {
    // Trigger Win+B -> Space to open native tray overflow cleanly without un-hiding taskbar
    HWND tray = FindWindowW(L"TopLevelWindowForOverflowXamlIsland", nullptr);
    if (tray && IsWindowVisible(tray)) {
        ShowWindow(tray, SW_HIDE);
        return true;
    }
    INPUT in[4]{};
    in[0].type = INPUT_KEYBOARD; in[0].ki.wVk = VK_LWIN;
    in[1].type = INPUT_KEYBOARD; in[1].ki.wVk = 'B';
    in[2].type = INPUT_KEYBOARD; in[2].ki.wVk = 'B'; in[2].ki.dwFlags = KEYEVENTF_KEYUP;
    in[3].type = INPUT_KEYBOARD; in[3].ki.wVk = VK_LWIN; in[3].ki.dwFlags = KEYEVENTF_KEYUP;
    SendInput(4, in, sizeof(INPUT));
    return true;
}

std::vector<SystemTrayItemInfo> TrayBridge::EnumerateTrayItems() noexcept {
    std::vector<SystemTrayItemInfo> items;
    HKEY hRoot = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Control Panel\\NotifyIconSettings", 0, KEY_READ, &hRoot) != ERROR_SUCCESS) {
        return items;
    }
    wchar_t subName[128]{};
    for (DWORD idx = 0; items.size() < 48; ++idx) {
        DWORD nameLen = _countof(subName);
        if (RegEnumKeyExW(hRoot, idx, subName, &nameLen, nullptr, nullptr, nullptr, nullptr) != ERROR_SUCCESS) break;
        HKEY hSub = nullptr;
        if (RegOpenKeyExW(hRoot, subName, 0, KEY_READ, &hSub) != ERROR_SUCCESS) continue;

        wchar_t exePath[260]{};
        DWORD exeBytes = sizeof(exePath);
        wchar_t tip[256]{};
        DWORD tipBytes = sizeof(tip);
        RegQueryValueExW(hSub, L"ExecutablePath", nullptr, nullptr, reinterpret_cast<LPBYTE>(exePath), &exeBytes);
        RegQueryValueExW(hSub, L"InitialTooltip", nullptr, nullptr, reinterpret_cast<LPBYTE>(tip), &tipBytes);
        RegCloseKey(hSub);

        if (exePath[0] || tip[0]) {
            SystemTrayItemInfo it{};
            it.id = std::wstring(L"reg:") + subName;
            it.executablePath = exePath;
            it.tooltip = tip;
            it.displayName = tip[0] ? tip : exePath;
            const wchar_t* sl = std::wcsrchr(exePath, L'\\');
            const wchar_t* fn = sl ? (sl + 1) : exePath;
            wchar_t stem[128]{};
            std::wcsncpy(stem, fn, _countof(stem) - 1);
            wchar_t* dot = std::wcsrchr(stem, L'.');
            if (dot) *dot = L'\0';
            it.processName = stem;
            items.push_back(std::move(it));
        }
    }
    RegCloseKey(hRoot);
    return items;
}

bool TrayBridge::TryWakeTrayResidentApp(const shell::PinnedAppSpec& pin) noexcept {
    auto aliases = GetEquivalentProcessNames(pin);
    if (aliases.empty()) return false;

    // Check if matching process is running
    bool running = false;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap != INVALID_HANDLE_VALUE) {
        PROCESSENTRY32W pe{};
        pe.dwSize = sizeof(pe);
        if (Process32FirstW(snap, &pe)) {
            do {
                wchar_t stem[MAX_PATH]{};
                std::wcsncpy(stem, pe.szExeFile, _countof(stem) - 1);
                wchar_t* dot = std::wcsrchr(stem, L'.');
                if (dot) *dot = L'\0';
                if (MatchesRunningProcess(pin, stem, nullptr)) {
                    running = true;
                    break;
                }
            } while (Process32NextW(snap, &pe));
        }
        CloseHandle(snap);
    }
    if (!running) return false;

    bool restored = TryRestoreHiddenWindowForAliases(aliases);
    return !ShouldFallbackLaunchWhenProcessRunning(pin, false, restored);
}

} // namespace tao::dock
