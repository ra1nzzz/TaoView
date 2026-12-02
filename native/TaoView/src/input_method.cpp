#include "input_method.h"
#include <msctf.h>
#include <imm.h>
#include <wrl/client.h>
#include <cstdio>

using Microsoft::WRL::ComPtr;

namespace tao::ime {

namespace {

constexpr DWORD kTfIppFlagActive = 0x00000001u;
constexpr DWORD kTfIppFlagEnabled = 0x00000002u;
constexpr DWORD kTfIppmfForSession = 0x20000000u;
constexpr DWORD kTfIppmfDontCareCurrentLang = 0x00000004u;
constexpr WPARAM kImcGetConversionMode = 0x0001;
constexpr WPARAM kImcSetConversionMode = 0x0002;
constexpr WPARAM kImcGetOpenStatus = 0x0005;
constexpr WPARAM kImcSetOpenStatus = 0x0006;

using FnCreateInputProcessorProfiles = HRESULT(WINAPI*)(ITfInputProcessorProfiles**);

bool IsChineseLang(uint16_t langId) noexcept {
    uint16_t prim = PRIMARYLANGID(langId);
    return prim == LANG_CHINESE;
}

std::wstring BadgeFromLang(uint16_t langId, bool nativeConv) noexcept {
    uint16_t prim = PRIMARYLANGID(langId);
    if (prim == LANG_CHINESE) return nativeConv ? L"中" : L"英";
    if (prim == LANG_JAPANESE) return nativeConv ? L"あ" : L"A";
    if (prim == LANG_KOREAN) return nativeConv ? L"한" : L"A";
    if (prim == LANG_ENGLISH) return L"英";
    wchar_t code[16]{};
    if (GetLocaleInfoW(MAKELCID(langId, SORT_DEFAULT), LOCALE_SISO639LANGNAME, code, _countof(code)) > 0) {
        if (code[0] >= L'a' && code[0] <= L'z') code[0] = static_cast<wchar_t>(code[0] - 32);
        if (code[1] >= L'a' && code[1] <= L'z') code[1] = static_cast<wchar_t>(code[1] - 32);
        return code;
    }
    return L"英";
}

std::wstring FriendlyLangName(uint16_t langId) noexcept {
    wchar_t buf[128]{};
    if (GetLocaleInfoW(MAKELCID(langId, SORT_DEFAULT), LOCALE_SLOCALIZEDDISPLAYNAME, buf, _countof(buf)) > 0) {
        return buf;
    }
    wchar_t fb[32]{};
    std::swprintf(fb, _countof(fb), L"Layout 0x%04X", langId);
    return fb;
}

bool QueryImmChineseNative(HWND targetHwnd) noexcept {
    if (!targetHwnd || !IsWindow(targetHwnd)) return true;
    HMODULE hImm = LoadLibraryW(L"imm32.dll");
    if (!hImm) return true;
    using FnImmGetDefaultIMEWnd = HWND(WINAPI*)(HWND);
    auto fn = reinterpret_cast<FnImmGetDefaultIMEWnd>(GetProcAddress(hImm, "ImmGetDefaultIMEWnd"));
    HWND imeWnd = fn ? fn(targetHwnd) : nullptr;
    FreeLibrary(hImm);
    if (!imeWnd) return true;

    DWORD_PTR openStatus = 0;
    if (SendMessageTimeoutW(imeWnd, WM_IME_CONTROL, kImcGetOpenStatus, 0, SMTO_ABORTIFHUNG, 60, &openStatus)) {
        if (openStatus == 0) return false;
    }
    DWORD_PTR convMode = 0;
    if (SendMessageTimeoutW(imeWnd, WM_IME_CONTROL, kImcGetConversionMode, 0, SMTO_ABORTIFHUNG, 60, &convMode)) {
        return (convMode & IME_CMODE_NATIVE) != 0;
    }
    return true;
}

} // namespace

InputMethodSnapshot QuerySnapshot(HWND targetHwnd) noexcept {
    InputMethodSnapshot snap{};
    HWND fg = (targetHwnd && IsWindow(targetHwnd)) ? targetHwnd : GetForegroundWindow();
    DWORD tid = fg ? GetWindowThreadProcessId(fg, nullptr) : 0;
    HKL hkl = GetKeyboardLayout(tid);
    snap.activeHkl = hkl;
    uint16_t activeLang = static_cast<uint16_t>(reinterpret_cast<uintptr_t>(hkl) & 0xFFFFu);
    bool nativeConv = IsChineseLang(activeLang) ? QueryImmChineseNative(fg) : false;

    snap.isChineseMode = IsChineseLang(activeLang) && nativeConv;
    snap.activeBadge = BadgeFromLang(activeLang, nativeConv);
    snap.activeName = FriendlyLangName(activeLang);

    // 1. Enumerate TSF profiles via msctf.dll
    HMODULE hMsctf = LoadLibraryW(L"msctf.dll");
    if (hMsctf) {
        auto fnCreate = reinterpret_cast<FnCreateInputProcessorProfiles>(
            GetProcAddress(hMsctf, "TF_CreateInputProcessorProfiles"));
        if (fnCreate) {
            ComPtr<ITfInputProcessorProfiles> profiles;
            if (SUCCEEDED(fnCreate(&profiles)) && profiles) {
                ComPtr<ITfInputProcessorProfileMgr> mgr;
                if (SUCCEEDED(profiles.As(&mgr)) && mgr) {
                    TF_INPUTPROCESSORPROFILE activeProf{};
                    bool hasActiveProf = SUCCEEDED(mgr->GetActiveProfile(GUID_TFCAT_TIP_KEYBOARD, &activeProf));

                    ComPtr<IEnumTfInputProcessorProfiles> en;
                    if (SUCCEEDED(mgr->EnumProfiles(0, &en)) && en) {
                        TF_INPUTPROCESSORPROFILE p{};
                        ULONG fetched = 0;
                        while (en->Next(1, &p, &fetched) == S_OK && fetched == 1) {
                            if ((p.dwFlags & kTfIppFlagEnabled) == 0) continue;
                            InputMethodProfile item{};
                            item.profileType = p.dwProfileType;
                            item.langId = p.langid;
                            item.clsid = p.clsid;
                            item.guidProfile = p.guidProfile;
                            item.hkl = p.hkl;
                            item.isChinese = IsChineseLang(p.langid);
                            item.isActive = (p.dwFlags & kTfIppFlagActive) != 0;
                            if (hasActiveProf && p.dwProfileType == activeProf.dwProfileType &&
                                p.langid == activeProf.langid &&
                                IsEqualGUID(p.clsid, activeProf.clsid) &&
                                IsEqualGUID(p.guidProfile, activeProf.guidProfile)) {
                                item.isActive = true;
                            }

                            if (p.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR) {
                                BSTR desc = nullptr;
                                if (SUCCEEDED(profiles->GetLanguageProfileDescription(p.clsid, p.langid, p.guidProfile, &desc)) && desc) {
                                    item.displayName.assign(desc, SysStringLen(desc));
                                    SysFreeString(desc);
                                }
                            }
                            if (item.displayName.empty()) {
                                item.displayName = FriendlyLangName(p.langid);
                            }
                            item.shortBadge = BadgeFromLang(p.langid, item.isActive ? nativeConv : item.isChinese);
                            if (item.isActive) {
                                snap.activeName = item.displayName;
                                snap.activeBadge = item.shortBadge;
                            }
                            snap.profiles.push_back(std::move(item));
                            if (snap.profiles.size() >= 16) break;
                        }
                    }
                }
            }
        }
        FreeLibrary(hMsctf);
    }

    // 2. Fallback to Win32 HKL list if TSF returned nothing
    if (snap.profiles.empty()) {
        HKL list[16]{};
        int n = GetKeyboardLayoutList(16, list);
        for (int i = 0; i < n; ++i) {
            uint16_t lid = static_cast<uint16_t>(reinterpret_cast<uintptr_t>(list[i]) & 0xFFFFu);
            InputMethodProfile item{};
            item.profileType = 2;
            item.langId = lid;
            item.hkl = list[i];
            item.isChinese = IsChineseLang(lid);
            item.isActive = (list[i] == hkl);
            item.displayName = FriendlyLangName(lid);
            item.shortBadge = BadgeFromLang(lid, item.isActive ? nativeConv : item.isChinese);
            snap.profiles.push_back(std::move(item));
        }
    }

    return snap;
}

bool ActivateProfile(HWND targetHwnd, const InputMethodProfile& profile) noexcept {
    bool ok = false;
    if (profile.profileType != 0) {
        HMODULE hMsctf = LoadLibraryW(L"msctf.dll");
        if (hMsctf) {
            auto fnCreate = reinterpret_cast<FnCreateInputProcessorProfiles>(
                GetProcAddress(hMsctf, "TF_CreateInputProcessorProfiles"));
            if (fnCreate) {
                ComPtr<ITfInputProcessorProfiles> profiles;
                ComPtr<ITfInputProcessorProfileMgr> mgr;
                if (SUCCEEDED(fnCreate(&profiles)) && profiles && SUCCEEDED(profiles.As(&mgr)) && mgr) {
                    HRESULT hr = mgr->ActivateProfile(
                        profile.profileType, profile.langId, profile.clsid, profile.guidProfile,
                        profile.hkl, kTfIppmfForSession | kTfIppmfDontCareCurrentLang);
                    ok = SUCCEEDED(hr);
                }
            }
            FreeLibrary(hMsctf);
        }
    }

    if (targetHwnd && IsWindow(targetHwnd)) {
        if (profile.hkl) {
            PostMessageW(targetHwnd, WM_INPUTLANGCHANGEREQUEST, 0, reinterpret_cast<LPARAM>(profile.hkl));
            ok = true;
        }
        if (!IsIconic(targetHwnd)) {
            SetForegroundWindow(targetHwnd);
        }
    }
    return ok;
}

bool ToggleChineseEnglishMode(HWND targetHwnd) noexcept {
    HWND fg = (targetHwnd && IsWindow(targetHwnd)) ? targetHwnd : GetForegroundWindow();
    if (!fg || !IsWindow(fg)) return false;

    HMODULE hImm = LoadLibraryW(L"imm32.dll");
    if (!hImm) return false;
    using FnImmGetDefaultIMEWnd = HWND(WINAPI*)(HWND);
    auto fn = reinterpret_cast<FnImmGetDefaultIMEWnd>(GetProcAddress(hImm, "ImmGetDefaultIMEWnd"));
    HWND imeWnd = fn ? fn(fg) : nullptr;
    FreeLibrary(hImm);
    if (!imeWnd) return false;

    DWORD_PTR convMode = 0;
    SendMessageTimeoutW(imeWnd, WM_IME_CONTROL, kImcGetConversionMode, 0, SMTO_ABORTIFHUNG, 60, &convMode);
    bool currentlyNative = (convMode & IME_CMODE_NATIVE) != 0;
    DWORD_PTR nextConv = currentlyNative ? (convMode & ~static_cast<DWORD_PTR>(IME_CMODE_NATIVE))
                                         : (convMode | static_cast<DWORD_PTR>(IME_CMODE_NATIVE));
    SendMessageTimeoutW(imeWnd, WM_IME_CONTROL, kImcSetOpenStatus, currentlyNative ? 0 : 1, SMTO_ABORTIFHUNG, 60, nullptr);
    SendMessageTimeoutW(imeWnd, WM_IME_CONTROL, kImcSetConversionMode, static_cast<LPARAM>(nextConv), SMTO_ABORTIFHUNG, 60, nullptr);
    SetForegroundWindow(fg);
    return true;
}

} // namespace tao::ime
