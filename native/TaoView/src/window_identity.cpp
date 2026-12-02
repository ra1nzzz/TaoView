#include "window_identity.h"
#include <shellapi.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <propsys.h>
#include <propkey.h>
#include <shlwapi.h>
#include <wrl/client.h>
#include <cwctype>
#include <cstring>

using Microsoft::WRL::ComPtr;

namespace tao::shell {

namespace {

std::wstring TrimWide(const wchar_t* s) noexcept {
    if (!s) return {};
    const wchar_t* b = s;
    while (*b && std::iswspace(*b)) ++b;
    const wchar_t* e = b + std::wcslen(b);
    while (e > b && std::iswspace(*(e - 1))) --e;
    return std::wstring(b, static_cast<size_t>(e - b));
}

bool EqualsIgnoreCase(const std::wstring& a, const wchar_t* b) noexcept {
    return b && _wcsicmp(a.c_str(), b) == 0;
}

bool StartsWithIgnoreCase(const std::wstring& s, const wchar_t* prefix) noexcept {
    if (!prefix) return false;
    size_t n = std::wcslen(prefix);
    return s.size() >= n && _wcsnicmp(s.c_str(), prefix, n) == 0;
}

bool EndsWithIgnoreCase(const std::wstring& s, const wchar_t* suffix) noexcept {
    if (!suffix) return false;
    size_t n = std::wcslen(suffix);
    return s.size() >= n && _wcsicmp(s.c_str() + (s.size() - n), suffix) == 0;
}

bool ContainsIgnoreCase(const std::wstring& hay, const wchar_t* needle) noexcept {
    if (!needle || !*needle) return false;
    size_t nLen = std::wcslen(needle);
    if (hay.size() < nLen) return false;
    for (size_t i = 0; i + nLen <= hay.size(); ++i) {
        if (_wcsnicmp(hay.c_str() + i, needle, nLen) == 0) return true;
    }
    return false;
}

std::wstring GetFileNamePart(const std::wstring& path) noexcept {
    if (path.empty()) return {};
    size_t pos = path.find_last_of(L"\\/");
    return (pos == std::wstring::npos) ? path : path.substr(pos + 1);
}

std::wstring GetFileStemPart(const std::wstring& path) noexcept {
    std::wstring fn = GetFileNamePart(path);
    size_t dot = fn.find_last_of(L'.');
    return (dot == std::wstring::npos) ? fn : fn.substr(0, dot);
}

bool IsChromiumBrowserProcess(const std::wstring& proc) noexcept {
    static constexpr const wchar_t* kBrowsers[] = {
        L"msedge", L"msedge_proxy", L"chrome", L"chrome_proxy",
        L"brave", L"vivaldi", L"opera", L"arc", L"chromium"
    };
    for (const wchar_t* b : kBrowsers) {
        if (EqualsIgnoreCase(proc, b)) return true;
    }
    return EndsWithIgnoreCase(proc, L"_proxy");
}

std::wstring ReadPropString(IPropertyStore* store, const PROPERTYKEY& key) noexcept {
    if (!store) return {};
    PROPVARIANT pv{};
    PropVariantInit(&pv);
    std::wstring result;
    if (SUCCEEDED(store->GetValue(key, &pv))) {
        if (pv.vt == VT_LPWSTR && pv.pwszVal) {
            result = pv.pwszVal;
        } else if (pv.vt == VT_BSTR && pv.bstrVal) {
            result = pv.bstrVal;
        }
    }
    PropVariantClear(&pv);
    return result;
}

std::wstring ResolveIndirect(const std::wstring& raw) noexcept {
    if (raw.empty() || raw[0] != L'@') return raw;
    wchar_t out[260]{};
    if (SUCCEEDED(SHLoadIndirectString(raw.c_str(), out, _countof(out), nullptr)) && out[0]) {
        return out;
    }
    return raw;
}

} // namespace

bool IsDefaultBrowserAumid(const wchar_t* aumid) noexcept {
    std::wstring s = TrimWide(aumid);
    if (s.empty()) return false;

    static constexpr const wchar_t* kDefaults[] = {
        L"MSEdge", L"MSEdgeBeta", L"MSEdgeDev", L"MSEdgeCanary",
        L"Chrome", L"ChromeBeta", L"ChromeDev", L"ChromeCanary",
        L"Brave", L"BraveBeta", L"BraveNightly",
        L"Vivaldi", L"OperaStable", L"OperaGXStable"
    };
    for (const wchar_t* d : kDefaults) {
        if (EqualsIgnoreCase(s, d)) return true;
    }

    if (s.find(L'!') != std::wstring::npos || ContainsIgnoreCase(s, L"_crx_")) {
        return false;
    }

    static constexpr const wchar_t* kPrefixes[] = {
        L"MSEdge.", L"MSEdgeBeta.", L"MSEdgeDev.", L"MSEdgeCanary.",
        L"Chrome.", L"Brave."
    };
    for (const wchar_t* p : kPrefixes) {
        if (StartsWithIgnoreCase(s, p)) return true;
    }
    return false;
}

std::wstring ExtractChromiumAppId(const wchar_t* argsOrCommand) noexcept {
    if (!argsOrCommand || !*argsOrCommand) return {};
    std::wstring s(argsOrCommand);
    const wchar_t* needle = L"--app-id=";
    size_t nLen = 9;
    for (size_t i = 0; i + nLen <= s.size(); ++i) {
        if (_wcsnicmp(s.c_str() + i, needle, nLen) == 0) {
            size_t pos = i + nLen;
            if (pos >= s.size()) return {};
            if (s[pos] == L'"') {
                size_t close = s.find(L'"', pos + 1);
                if (close != std::wstring::npos && close > pos + 1) {
                    return s.substr(pos + 1, close - pos - 1);
                }
            } else {
                size_t end = pos;
                while (end < s.size() && !std::iswspace(s[end])) ++end;
                if (end > pos) return s.substr(pos, end - pos);
            }
            break;
        }
    }
    return {};
}

bool TrySplitCommandLine(const wchar_t* commandLine, std::wstring* outExePath, std::wstring* outArgs) noexcept {
    if (outExePath) outExePath->clear();
    if (outArgs) outArgs->clear();
    std::wstring s = TrimWide(commandLine);
    if (s.empty()) return false;

    if (s[0] == L'"') {
        size_t close = s.find(L'"', 1);
        if (close == std::wstring::npos || close <= 1) return false;
        std::wstring exe = TrimWide(s.substr(1, close - 1).c_str());
        if (exe.empty()) return false;
        if (outExePath) *outExePath = exe;
        if (outArgs && close + 1 < s.size()) {
            *outArgs = TrimWide(s.substr(close + 1).c_str());
        }
        return true;
    }

    size_t sp = s.find(L' ');
    if (sp == std::wstring::npos) {
        if (outExePath) *outExePath = s;
        return true;
    }
    if (outExePath) *outExePath = s.substr(0, sp);
    if (outArgs) *outArgs = TrimWide(s.substr(sp + 1).c_str());
    return true;
}

WindowAppIdentity ClassifyIdentity(
    const wchar_t* processName,
    const wchar_t* executablePath,
    const wchar_t* aumid,
    const wchar_t* relaunchCommand,
    const wchar_t* relaunchIconResource,
    const wchar_t* relaunchDisplayName) noexcept {

    WindowAppIdentity out{};
    std::wstring proc = TrimWide(processName);
    std::wstring exe = TrimWide(executablePath);
    out.appUserModelId = TrimWide(aumid);
    out.relaunchCommand = TrimWide(relaunchCommand);
    out.relaunchIconResource = TrimWide(relaunchIconResource);
    out.relaunchDisplayName = TrimWide(relaunchDisplayName);

    std::wstring appId = ExtractChromiumAppId(out.relaunchCommand.c_str());
    bool hasAppFlag = !appId.empty() || ContainsIgnoreCase(out.relaunchCommand, L"--app=");
    bool isBrowser = IsChromiumBrowserProcess(proc);

    if (isBrowser) {
        if (hasAppFlag) {
            out.isStandaloneApp = true;
        } else if (!out.appUserModelId.empty()) {
            out.isStandaloneApp = !IsDefaultBrowserAumid(out.appUserModelId.c_str());
        }
    } else if (!out.appUserModelId.empty() &&
               (out.appUserModelId.find(L'!') != std::wstring::npos ||
                ContainsIgnoreCase(out.appUserModelId, L"_crx_"))) {
        out.isStandaloneApp = true;
    }

    if (out.isStandaloneApp) {
        if (!out.appUserModelId.empty()) {
            out.appGroupKey = L"aumid:" + out.appUserModelId;
        } else if (!appId.empty()) {
            out.appGroupKey = L"appid:" + appId;
        } else if (!out.relaunchCommand.empty()) {
            out.appGroupKey = L"cmd:" + out.relaunchCommand;
        } else {
            out.appGroupKey = L"proc:" + proc;
        }
    } else {
        std::wstring file = !exe.empty() ? GetFileNamePart(exe) : proc;
        out.appGroupKey = L"exe:" + file;
    }

    return out;
}

WindowAppIdentity ReadWindowIdentity(HWND hwnd, const wchar_t* processName, const wchar_t* executablePath) noexcept {
    std::wstring aumid, cmd, icon, disp;
    if (hwnd && IsWindow(hwnd)) {
        ComPtr<IPropertyStore> store;
        if (SUCCEEDED(SHGetPropertyStoreForWindow(hwnd, IID_PPV_ARGS(&store))) && store) {
            aumid = ReadPropString(store.Get(), PKEY_AppUserModel_ID);
            cmd = ReadPropString(store.Get(), PKEY_AppUserModel_RelaunchCommand);
            icon = ReadPropString(store.Get(), PKEY_AppUserModel_RelaunchIconResource);
            disp = ResolveIndirect(ReadPropString(store.Get(), PKEY_AppUserModel_RelaunchDisplayNameResource));
        }
    }
    return ClassifyIdentity(processName, executablePath, aumid.c_str(), cmd.c_str(), icon.c_str(), disp.c_str());
}

bool IsPinnedAppMatch(const PinnedAppSpec& pin, const WindowIdentityProbe& win) noexcept {
    if (pin.kind != 0) return false;

    std::wstring pinAumid = TrimWide(pin.appUserModelId.c_str());
    if (pinAumid.empty() && StartsWithIgnoreCase(pin.executablePath, L"shell:AppsFolder\\")) {
        pinAumid = pin.executablePath.substr(17);
    }

    std::wstring pinAppId = ExtractChromiumAppId(pin.arguments.c_str());
    if (pinAppId.empty()) pinAppId = ExtractChromiumAppId(pin.executablePath.c_str());
    bool pinIsStandalone = !pinAumid.empty() || !pinAppId.empty() || ContainsIgnoreCase(pin.arguments, L"--app=");

    if (pinIsStandalone) {
        if (!pinAumid.empty() && !win.appUserModelId.empty() &&
            _wcsicmp(pinAumid.c_str(), win.appUserModelId.c_str()) == 0) {
            return true;
        }
        std::wstring winAppId = ExtractChromiumAppId(win.relaunchCommand.c_str());
        if (!pinAppId.empty() && !winAppId.empty() &&
            _wcsicmp(pinAppId.c_str(), winAppId.c_str()) == 0) {
            return true;
        }
        return false;
    }

    // Never collapse a standalone PWA/MSIX app into a generic browser pin!
    if (win.isStandaloneApp) {
        return false;
    }

    if (!pin.executablePath.empty() && !win.executablePath.empty()) {
        if (_wcsicmp(pin.executablePath.c_str(), win.executablePath.c_str()) == 0) {
            return true;
        }
        std::wstring pinStem = GetFileStemPart(pin.executablePath);
        std::wstring winStem = GetFileStemPart(win.executablePath);
        if (!pinStem.empty() && _wcsicmp(pinStem.c_str(), winStem.c_str()) == 0) {
            return true;
        }
    }
    return false;
}

} // namespace tao::shell
