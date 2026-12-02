#pragma once
#include "console_classifier.h"
#include <vector>

namespace tao::console {

class SilentConsoleService {
public:
    void SetEnabled(bool enabled) noexcept;
    void SetWhitelist(const std::vector<std::wstring>& list) noexcept;
    void RestoreAllSilenced() noexcept;
    int SilencedCount() const noexcept { return static_cast<int>(m_silencedHwnds.size()); }
    void Shutdown() noexcept;

private:
    static void CALLBACK WinEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD);
    void EvaluateWindow(HWND hwnd) noexcept;

    bool m_enabled = false;
    HWINEVENTHOOK m_hook = nullptr;
    std::vector<std::wstring> m_whitelist;
    std::vector<HWND> m_silencedHwnds;
    static SilentConsoleService* s_instance;
};

} // namespace tao::console
