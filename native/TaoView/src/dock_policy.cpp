#include "dock_policy.h"
#include <shellapi.h>
#include <cstdio>
#include <cwctype>
#include <cstring>

namespace tao::dock {

namespace {

bool EqualsICase(const std::wstring& a, const wchar_t* b) noexcept {
    return b && _wcsicmp(a.c_str(), b) == 0;
}

bool StartsWithICase(const std::wstring& s, const wchar_t* pre) noexcept {
    if (!pre) return false;
    size_t n = std::wcslen(pre);
    return s.size() >= n && _wcsnicmp(s.c_str(), pre, n) == 0;
}

bool ContainsICase(const std::wstring& hay, const std::wstring& needle) noexcept {
    if (needle.empty() || hay.size() < needle.size()) return false;
    for (size_t i = 0; i + needle.size() <= hay.size(); ++i) {
        if (_wcsnicmp(hay.c_str() + i, needle.c_str(), needle.size()) == 0) return true;
    }
    return false;
}

std::wstring FileStem(const std::wstring& path) noexcept {
    if (path.empty()) return {};
    size_t slash = path.find_last_of(L"\\/");
    std::wstring fn = (slash == std::wstring::npos) ? path : path.substr(slash + 1);
    size_t dot = fn.find_last_of(L'.');
    return (dot == std::wstring::npos) ? fn : fn.substr(0, dot);
}

std::wstring ExtractSquirrelProcessStart(const std::wstring& args) noexcept {
    const wchar_t* needle = L"--processStart";
    size_t nLen = 14;
    for (size_t i = 0; i + nLen <= args.size(); ++i) {
        if (_wcsnicmp(args.c_str() + i, needle, nLen) == 0) {
            size_t p = i + nLen;
            while (p < args.size() && (args[p] == L'=' || std::iswspace(args[p]))) ++p;
            if (p >= args.size()) return {};
            if (args[p] == L'"') {
                size_t close = args.find(L'"', p + 1);
                if (close != std::wstring::npos && close > p + 1) {
                    return FileStem(args.substr(p + 1, close - p - 1));
                }
            } else {
                size_t end = p;
                while (end < args.size() && !std::iswspace(args[end])) ++end;
                if (end > p) return FileStem(args.substr(p, end - p));
            }
        }
    }
    return {};
}

bool InList(const std::wstring& s, const wchar_t* const* list, size_t count) noexcept {
    for (size_t i = 0; i < count; ++i) {
        if (EqualsICase(s, list[i])) return true;
    }
    return false;
}

} // namespace

std::wstring GetPrimaryExecutableName(const shell::PinnedAppSpec& pin) noexcept {
    if (!pin.arguments.empty()) {
        std::wstring sq = ExtractSquirrelProcessStart(pin.arguments);
        if (!sq.empty()) return sq;
    }
    if (pin.executablePath.empty()) return {};
    if (StartsWithICase(pin.executablePath, L"shell:") || StartsWithICase(pin.executablePath, L"ms-")) {
        return {};
    }
    return FileStem(pin.executablePath);
}

bool IsMultiWindowOrShellApp(const shell::PinnedAppSpec& pin) noexcept {
    if (pin.kind != 0) return true;
    if (pin.executablePath.empty()) return true;
    if (StartsWithICase(pin.executablePath, L"shell:") || StartsWithICase(pin.executablePath, L"ms-")) {
        return true;
    }
    if (!pin.appUserModelId.empty() || !shell::ExtractChromiumAppId(pin.arguments.c_str()).empty()) {
        return false;
    }
    static constexpr const wchar_t* kMulti[] = {
        L"explorer", L"msedge", L"chrome", L"firefox", L"brave", L"vivaldi", L"opera", L"arc", L"chromium",
        L"wt", L"windowsterminal", L"cmd", L"powershell", L"pwsh", L"conhost",
        L"notepad", L"notepad++", L"code", L"cursor", L"windsurf", L"devenv",
        L"mstsc", L"msrdc", L"msrdcw", L"winword", L"excel", L"powerpnt", L"onenote",
        L"applicationframehost", L"rundll32", L"svchost"
    };
    std::wstring exe = GetPrimaryExecutableName(pin);
    return exe.empty() || InList(exe, kMulti, _countof(kMulti));
}

std::vector<std::wstring> GetEquivalentProcessNames(const shell::PinnedAppSpec& pin) noexcept {
    std::wstring exe = GetPrimaryExecutableName(pin);
    if (exe.empty()) return {};
    if (EqualsICase(exe, L"weixin") || EqualsICase(exe, L"wechat")) return { L"weixin", L"wechat" };
    if (EqualsICase(exe, L"dingtalk") || EqualsICase(exe, L"dingtalklauncher")) return { L"dingtalk", L"dingtalklauncher" };
    if (EqualsICase(exe, L"qq") || EqualsICase(exe, L"qqsclauncher")) return { L"qq", L"qqsclauncher" };
    if (EqualsICase(exe, L"feishu") || EqualsICase(exe, L"lark")) return { L"feishu", L"lark" };
    if (EqualsICase(exe, L"clash-verge") || EqualsICase(exe, L"clash verge")) return { L"clash-verge", L"clash verge" };
    return { exe };
}

bool IsTrayResidentSingleInstanceApp(const shell::PinnedAppSpec& pin) noexcept {
    static constexpr const wchar_t* kTrayApps[] = {
        L"weixin", L"wechat", L"wechatappex", L"qq", L"qqsclauncher", L"tim",
        L"feishu", L"lark", L"dingtalk", L"dingtalklauncher",
        L"telegram", L"discord", L"slack", L"teams", L"ms-teams",
        L"cloudmusic", L"qqmusic", L"kugou", L"kuwo", L"spotify", L"fomoplay",
        L"clash-verge", L"clash verge", L"clash", L"mihomo", L"v2rayn", L"flclash", L"nekoray",
        L"steam", L"epicgameslauncher", L"battlenet",
        L"todesk", L"sunloginclient", L"rustdesk",
        L"snipaste", L"pixpin", L"everything", L"utools", L"listary",
        L"obs64", L"obs32", L"potplayermini64", L"potplayer",
        L"herdr-app", L"taoview", L"notion", L"obsidian", L"typora", L"foxmail", L"thunderbird"
    };
    for (const auto& alias : GetEquivalentProcessNames(pin)) {
        if (InList(alias, kTrayApps, _countof(kTrayApps))) return true;
    }
    return false;
}

std::vector<std::wstring> BuildLocalizedHints(const shell::PinnedAppSpec& pin) noexcept {
    std::vector<std::wstring> hints;
    auto add = [&](const std::wstring& s) {
        if (s.size() < 2) return;
        for (const auto& h : hints) {
            if (_wcsicmp(h.c_str(), s.c_str()) == 0) return;
        }
        hints.push_back(s);
    };
    add(pin.name);
    std::wstring exe = GetPrimaryExecutableName(pin);
    add(exe);
    if (EqualsICase(exe, L"weixin") || EqualsICase(exe, L"wechat")) { add(L"微信"); add(L"Weixin"); add(L"WeChat"); }
    else if (EqualsICase(exe, L"feishu") || EqualsICase(exe, L"lark")) { add(L"飞书"); add(L"Feishu"); add(L"Lark"); }
    else if (EqualsICase(exe, L"dingtalk") || EqualsICase(exe, L"dingtalklauncher")) { add(L"钉钉"); add(L"DingTalk"); }
    else if (EqualsICase(exe, L"qq") || EqualsICase(exe, L"qqsclauncher")) { add(L"QQ"); }
    else if (EqualsICase(exe, L"cloudmusic")) { add(L"网易云音乐"); add(L"NetEase"); }
    else if (EqualsICase(exe, L"clash-verge") || EqualsICase(exe, L"clash verge")) { add(L"Clash Verge"); add(L"Clash"); }
    return hints;
}

bool MatchesRunningProcess(const shell::PinnedAppSpec& pin, const wchar_t* procName, const wchar_t* procExePath) noexcept {
    if (!procName || !*procName) return false;
    if (IsMultiWindowOrShellApp(pin)) return false;
    if (!pin.executablePath.empty() && procExePath && *procExePath &&
        _wcsicmp(pin.executablePath.c_str(), procExePath) == 0) {
        return true;
    }
    for (const auto& alias : GetEquivalentProcessNames(pin)) {
        if (_wcsicmp(alias.c_str(), procName) == 0) return true;
    }
    return false;
}

bool MatchesRealTrayItem(
    const shell::PinnedAppSpec& pin,
    const std::vector<std::wstring>& aliasProcNames,
    const std::vector<std::wstring>& localizedHints,
    const SystemTrayItemInfo& trayItem) noexcept {

    if (trayItem.id.empty() || StartsWithICase(trayItem.id, L"reg:")) return false;
    if (!pin.executablePath.empty() && !trayItem.executablePath.empty() &&
        _wcsicmp(pin.executablePath.c_str(), trayItem.executablePath.c_str()) == 0) {
        return true;
    }
    if (!trayItem.processName.empty()) {
        for (const auto& a : aliasProcNames) {
            if (_wcsicmp(trayItem.processName.c_str(), a.c_str()) == 0) return true;
        }
    }
    for (const auto& h : localizedHints) {
        if (h.size() < 2) continue;
        if (ContainsICase(trayItem.tooltip, h) || ContainsICase(trayItem.displayName, h)) return true;
    }
    return false;
}

bool ShouldFallbackLaunchWhenProcessRunning(
    const shell::PinnedAppSpec& pin,
    bool trayIconInvoked,
    bool hiddenWindowRestored) noexcept {

    if (trayIconInvoked || hiddenWindowRestored) return false;
    if (IsMultiWindowOrShellApp(pin)) return true;
    if (IsTrayResidentSingleInstanceApp(pin)) return false;
    return true;
}

DockWindowGroupAction ChooseMultiWindowAction(
    const std::vector<EnumeratedWindow>& groupWindows,
    HWND currentForegroundHwnd) noexcept {

    if (groupWindows.empty()) return {};
    if (groupWindows.size() == 1) {
        const auto& s = groupWindows[0];
        if (s.isMinimized) return { DockWindowGroupActionKind::Restore, s.hwnd };
        if (s.hwnd == currentForegroundHwnd || s.isActive) return { DockWindowGroupActionKind::Minimize, s.hwnd };
        return { DockWindowGroupActionKind::Activate, s.hwnd };
    }

    int activeIdx = -1;
    for (size_t i = 0; i < groupWindows.size(); ++i) {
        if (groupWindows[i].hwnd == currentForegroundHwnd || groupWindows[i].isActive) {
            activeIdx = static_cast<int>(i);
            break;
        }
    }
    if (activeIdx >= 0) {
        const auto& next = groupWindows[(static_cast<size_t>(activeIdx) + 1) % groupWindows.size()];
        return { next.isMinimized ? DockWindowGroupActionKind::Restore : DockWindowGroupActionKind::Activate, next.hwnd };
    }
    for (const auto& w : groupWindows) {
        if (!w.isMinimized) return { DockWindowGroupActionKind::Activate, w.hwnd };
    }
    return { DockWindowGroupActionKind::Restore, groupWindows[0].hwnd };
}

RecycleBinInfo QueryRecycleBin() noexcept {
    SHQUERYRBINFO info{};
    info.cbSize = sizeof(info);
    HRESULT hr = SHQueryRecycleBinW(nullptr, &info);
    if (SUCCEEDED(hr)) {
        return {
            true,
            info.i64NumItems > 0 ? info.i64NumItems : 0,
            info.i64Size > 0 ? info.i64Size : 0
        };
    }
    return {};
}

std::wstring FormatByteSize(int64_t bytes) noexcept {
    int64_t b = bytes > 0 ? bytes : 0;
    wchar_t buf[64]{};
    if (b < 1024LL) {
        std::swprintf(buf, _countof(buf), L"%lld B", static_cast<long long>(b));
    } else if (b < 1024LL * 1024LL) {
        std::swprintf(buf, _countof(buf), L"%.1f KB", static_cast<double>(b) / 1024.0);
    } else if (b < 1024LL * 1024LL * 1024LL) {
        std::swprintf(buf, _countof(buf), L"%.1f MB", static_cast<double>(b) / (1024.0 * 1024.0));
    } else {
        std::swprintf(buf, _countof(buf), L"%.2f GB", static_cast<double>(b) / (1024.0 * 1024.0 * 1024.0));
    }
    return buf;
}

std::wstring BuildEmptyRecycleBinConfirmMessage(const RecycleBinInfo& info) noexcept {
    if (info.available && info.itemCount > 0) {
        wchar_t buf[256]{};
        std::wstring sz = FormatByteSize(info.totalBytes);
        std::swprintf(buf, _countof(buf),
                      L"确定要永久清空回收站中的 %lld 个项目（共 %s）吗？\n\n此操作不可撤销。",
                      static_cast<long long>(info.itemCount), sz.c_str());
        return buf;
    }
    return L"确定要永久清空回收站吗？\n\n此操作不可撤销。";
}

bool EmptyRecycleBinNow(bool showProgressUi, bool playSound) noexcept {
    DWORD flags = SHERB_NOCONFIRMATION;
    if (!showProgressUi) flags |= SHERB_NOPROGRESSUI;
    if (!playSound) flags |= SHERB_NOSOUND;
    return SUCCEEDED(SHEmptyRecycleBinW(nullptr, nullptr, flags));
}

} // namespace tao::dock
