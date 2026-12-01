#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <vector>

namespace tao {

// Parses hotkey chord strings like "Ctrl+Alt+S", "Win+Shift+F1", "Alt+Left".
bool ParseHotkeyChord(const wchar_t* chord, UINT* outMods, UINT* outVk) noexcept;

class GlobalHotkeyManager {
public:
    bool Register(HWND hwnd, int id, const wchar_t* chord) noexcept;
    void Unregister(HWND hwnd, int id) noexcept;
    void UnregisterAll(HWND hwnd) noexcept;

private:
    std::vector<int> m_registeredIds;
};

} // namespace tao
