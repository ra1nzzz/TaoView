#include "hotkey_manager.h"
#include <cwctype>
#include <cstring>

namespace tao {

namespace {

bool EqualsIgnoreCaseW(const wchar_t* a, size_t lenA, const wchar_t* b) noexcept {
    size_t lenB = std::wcslen(b);
    if (lenA != lenB) return false;
    for (size_t i = 0; i < lenA; ++i) {
        if (std::towlower(a[i]) != std::towlower(b[i])) return false;
    }
    return true;
}

UINT ParseKeyToken(const wchar_t* tok, size_t len) noexcept {
    if (len == 1) {
        wchar_t ch = static_cast<wchar_t>(std::towupper(tok[0]));
        if (ch >= L'A' && ch <= L'Z') return static_cast<UINT>(ch);
        if (ch >= L'0' && ch <= L'9') return static_cast<UINT>(ch);
        return 0;
    }
    if ((tok[0] == L'F' || tok[0] == L'f') && (len == 2 || len == 3)) {
        int fn = 0;
        for (size_t i = 1; i < len; ++i) {
            if (tok[i] < L'0' || tok[i] > L'9') { fn = 0; break; }
            fn = fn * 10 + (tok[i] - L'0');
        }
        if (fn >= 1 && fn <= 12) return static_cast<UINT>(VK_F1 + (fn - 1));
    }
    if (EqualsIgnoreCaseW(tok, len, L"Space")) return VK_SPACE;
    if (EqualsIgnoreCaseW(tok, len, L"Tab")) return VK_TAB;
    if (EqualsIgnoreCaseW(tok, len, L"Enter") || EqualsIgnoreCaseW(tok, len, L"Return")) return VK_RETURN;
    if (EqualsIgnoreCaseW(tok, len, L"Esc") || EqualsIgnoreCaseW(tok, len, L"Escape")) return VK_ESCAPE;
    if (EqualsIgnoreCaseW(tok, len, L"Left")) return VK_LEFT;
    if (EqualsIgnoreCaseW(tok, len, L"Right")) return VK_RIGHT;
    if (EqualsIgnoreCaseW(tok, len, L"Up")) return VK_UP;
    if (EqualsIgnoreCaseW(tok, len, L"Down")) return VK_DOWN;
    if (EqualsIgnoreCaseW(tok, len, L"PageUp") || EqualsIgnoreCaseW(tok, len, L"PgUp")) return VK_PRIOR;
    if (EqualsIgnoreCaseW(tok, len, L"PageDown") || EqualsIgnoreCaseW(tok, len, L"PgDn")) return VK_NEXT;
    if (EqualsIgnoreCaseW(tok, len, L"Home")) return VK_HOME;
    if (EqualsIgnoreCaseW(tok, len, L"End")) return VK_END;
    if (EqualsIgnoreCaseW(tok, len, L"Insert")) return VK_INSERT;
    if (EqualsIgnoreCaseW(tok, len, L"Delete") || EqualsIgnoreCaseW(tok, len, L"Del")) return VK_DELETE;
    return 0;
}

} // namespace

bool ParseHotkeyChord(const wchar_t* chord, UINT* outMods, UINT* outVk) noexcept {
    if (outMods) *outMods = 0;
    if (outVk) *outVk = 0;
    if (!chord || !*chord) return false;

    UINT mods = 0;
    UINT vk = 0;

    const wchar_t* p = chord;
    while (*p) {
        while (*p == L'+' || *p == L' ' || *p == L'\t') ++p;
        if (!*p) break;
        const wchar_t* segStart = p;
        while (*p && *p != L'+') ++p;
        const wchar_t* segEnd = p;
        while (segEnd > segStart && (*(segEnd - 1) == L' ' || *(segEnd - 1) == L'\t')) --segEnd;
        size_t len = static_cast<size_t>(segEnd - segStart);
        if (len == 0) continue;

        if (EqualsIgnoreCaseW(segStart, len, L"Ctrl") || EqualsIgnoreCaseW(segStart, len, L"Control")) {
            mods |= MOD_CONTROL;
        } else if (EqualsIgnoreCaseW(segStart, len, L"Alt")) {
            mods |= MOD_ALT;
        } else if (EqualsIgnoreCaseW(segStart, len, L"Shift")) {
            mods |= MOD_SHIFT;
        } else if (EqualsIgnoreCaseW(segStart, len, L"Win") ||
                   EqualsIgnoreCaseW(segStart, len, L"Windows") ||
                   EqualsIgnoreCaseW(segStart, len, L"Super")) {
            mods |= MOD_WIN;
        } else {
            if (vk != 0) return false; // multiple main keys invalid
            vk = ParseKeyToken(segStart, len);
            if (vk == 0) return false;
        }
    }

    if (vk == 0) return false;
    bool isFn = (vk >= VK_F1 && vk <= VK_F12);
    if (mods == 0 && !isFn) return false;

    if (outMods) *outMods = mods | MOD_NOREPEAT;
    if (outVk) *outVk = vk;
    return true;
}

bool GlobalHotkeyManager::Register(HWND hwnd, int id, const wchar_t* chord) noexcept {
    if (!hwnd) return false;
    UINT mods = 0, vk = 0;
    if (!ParseHotkeyChord(chord, &mods, &vk)) return false;

    Unregister(hwnd, id);
    if (!RegisterHotKey(hwnd, id, mods, vk)) return false;
    m_registeredIds.push_back(id);
    return true;
}

void GlobalHotkeyManager::Unregister(HWND hwnd, int id) noexcept {
    if (hwnd) UnregisterHotKey(hwnd, id);
    for (size_t i = 0; i < m_registeredIds.size(); ++i) {
        if (m_registeredIds[i] == id) {
            m_registeredIds.erase(m_registeredIds.begin() + static_cast<ptrdiff_t>(i));
            break;
        }
    }
}

void GlobalHotkeyManager::UnregisterAll(HWND hwnd) noexcept {
    if (hwnd) {
        for (int id : m_registeredIds) {
            UnregisterHotKey(hwnd, id);
        }
    }
    m_registeredIds.clear();
}

} // namespace tao
