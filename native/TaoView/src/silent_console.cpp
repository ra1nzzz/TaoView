#include "silent_console.h"

namespace tao::console {

SilentConsoleService* SilentConsoleService::s_instance = nullptr;

void SilentConsoleService::SetWhitelist(const std::vector<std::wstring>& list) noexcept {
    m_whitelist = list;
}

void SilentConsoleService::SetEnabled(bool enabled) noexcept {
    if (m_enabled == enabled) return;
    m_enabled = enabled;
    if (enabled) {
        s_instance = this;
        if (!m_hook) {
            m_hook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, nullptr,
                                     WinEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
    } else {
        if (m_hook) { UnhookWinEvent(m_hook); m_hook = nullptr; }
        RestoreAllSilenced();
        if (s_instance == this) s_instance = nullptr;
    }
}

void SilentConsoleService::RestoreAllSilenced() noexcept {
    for (HWND h : m_silencedHwnds) {
        if (IsWindow(h)) ShowWindow(h, SW_SHOWNOACTIVATE);
    }
    m_silencedHwnds.clear();
}

void SilentConsoleService::Shutdown() noexcept {
    SetEnabled(false);
}

void CALLBACK SilentConsoleService::WinEventProc(HWINEVENTHOOK, DWORD, HWND hwnd, LONG idObj, LONG, DWORD, DWORD) {
    if (idObj == OBJID_WINDOW && s_instance && s_instance->m_enabled && hwnd) {
        s_instance->EvaluateWindow(hwnd);
    }
}

void SilentConsoleService::EvaluateWindow(HWND hwnd) noexcept {
    if (!IsWindowVisible(hwnd)) return;
    wchar_t cls[64]{};
    GetClassNameW(hwnd, cls, _countof(cls));
    if (!IsTargetConsoleClass(cls)) return;

    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid == 0 || pid == GetCurrentProcessId()) return;

    ConsoleProcessContext ctx{};
    if (!InspectProcessTree(pid, &ctx)) return;
    if (!IsTargetConsoleProcess(ctx.processName.c_str())) return;

    auto verdict = ClassifyConsoleOrigin(
        ctx.processName.c_str(),
        ctx.parentProcessName.c_str(),
        ctx.grandparentProcessName.c_str(),
        ctx.commandLine.c_str(),
        &m_whitelist);

    if (verdict == ConsoleOriginVerdict::SilenceBackground) {
        ShowWindow(hwnd, SW_HIDE);
        m_silencedHwnds.push_back(hwnd);
    }
}

} // namespace tao::console
