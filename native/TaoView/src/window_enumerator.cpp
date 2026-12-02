#include "window_enumerator.h"
#include <dwmapi.h>
#include <cstring>

namespace tao::dock {

namespace {

bool IsWindowCloaked(HWND hwnd) noexcept {
    DWORD cloaked = 0;
    if (SUCCEEDED(DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked)))) {
        return cloaked != 0;
    }
    return false;
}

std::wstring FileStemFromPath(const wchar_t* path) noexcept {
    if (!path || !*path) return {};
    const wchar_t* slash = std::wcsrchr(path, L'\\');
    const wchar_t* base = slash ? (slash + 1) : path;
    const wchar_t* dot = std::wcsrchr(base, L'.');
    if (dot && dot > base) return std::wstring(base, static_cast<size_t>(dot - base));
    return base;
}

} // namespace

bool IsTopLevelAppWindow(HWND hwnd) noexcept {
    if (!hwnd || !IsWindowVisible(hwnd)) return false;
    if (IsWindowCloaked(hwnd)) return false;

    LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    if (ex & WS_EX_TOOLWINDOW) return false;
    if (GetWindow(hwnd, GW_OWNER) != nullptr && !(ex & WS_EX_APPWINDOW)) return false;

    int len = GetWindowTextLengthW(hwnd);
    if (len <= 0) return false;

    wchar_t cls[64]{};
    GetClassNameW(hwnd, cls, _countof(cls));
    if (_wcsicmp(cls, L"Progman") == 0 ||
        _wcsicmp(cls, L"WorkerW") == 0 ||
        _wcsicmp(cls, L"Shell_TrayWnd") == 0 ||
        _wcsicmp(cls, L"Shell_SecondaryTrayWnd") == 0 ||
        _wcsicmp(cls, L"Windows.UI.Core.CoreWindow") == 0 ||
        _wcsnicmp(cls, L"TaoView", 7) == 0) {
        return false;
    }

    if (!IsIconic(hwnd)) {
        RECT rc{};
        if (GetWindowRect(hwnd, &rc)) {
            if ((rc.right - rc.left) < 40 || (rc.bottom - rc.top) < 40) return false;
        }
    }
    return true;
}

std::vector<EnumeratedWindow> EnumerateAppWindows() noexcept {
    struct Ctx {
        HWND fg;
        std::vector<EnumeratedWindow> out;
    } ctx{ GetForegroundWindow(), {} };

    auto cb = [](HWND hwnd, LPARAM lp) -> BOOL {
        auto* c = reinterpret_cast<Ctx*>(lp);
        if (c->out.size() >= 64) return FALSE;
        if (!IsTopLevelAppWindow(hwnd)) return TRUE;

        EnumeratedWindow w{};
        w.hwnd = hwnd;
        w.isMinimized = IsIconic(hwnd) != FALSE;
        w.isActive = (hwnd == c->fg);

        wchar_t titleBuf[256]{};
        GetWindowTextW(hwnd, titleBuf, _countof(titleBuf));
        w.title = titleBuf;

        GetWindowThreadProcessId(hwnd, &w.pid);
        wchar_t exe[260]{};
        HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, w.pid);
        if (hProc) {
            DWORD sz = _countof(exe);
            if (QueryFullProcessImageNameW(hProc, 0, exe, &sz)) {
                w.executablePath = exe;
            }
            CloseHandle(hProc);
        }
        w.processName = FileStemFromPath(w.executablePath.c_str());

        auto id = shell::ReadWindowIdentity(hwnd, w.processName.c_str(), w.executablePath.c_str());
        w.appUserModelId = std::move(id.appUserModelId);
        w.relaunchCommand = std::move(id.relaunchCommand);
        w.relaunchIconResource = std::move(id.relaunchIconResource);
        w.relaunchDisplayName = std::move(id.relaunchDisplayName);
        w.isStandaloneApp = id.isStandaloneApp;
        w.appGroupKey = std::move(id.appGroupKey);

        c->out.push_back(std::move(w));
        return TRUE;
    };

    EnumWindows(cb, reinterpret_cast<LPARAM>(&ctx));
    return ctx.out;
}

std::vector<WindowGroup> GroupWindows(const std::vector<EnumeratedWindow>& windows) noexcept {
    std::vector<WindowGroup> groups;
    for (const auto& w : windows) {
        WindowGroup* found = nullptr;
        for (auto& g : groups) {
            if (_wcsicmp(g.groupKey.c_str(), w.appGroupKey.c_str()) == 0) {
                found = &g;
                break;
            }
        }
        if (!found) {
            WindowGroup g{};
            g.groupKey = w.appGroupKey;
            g.displayName = !w.relaunchDisplayName.empty() ? w.relaunchDisplayName
                          : (!w.processName.empty() ? w.processName : w.title);
            g.processName = w.processName;
            g.executablePath = w.executablePath;
            g.appUserModelId = w.appUserModelId;
            g.relaunchCommand = w.relaunchCommand;
            g.relaunchIconResource = w.relaunchIconResource;
            g.isStandaloneApp = w.isStandaloneApp;
            groups.push_back(std::move(g));
            found = &groups.back();
        }
        found->windows.push_back(w);
    }
    return groups;
}

} // namespace tao::dock
