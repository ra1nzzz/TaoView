#pragma once
#include "magic_core.h"
#include <atomic>
#include <string>
#include <unordered_map>
#include <deque>

namespace tao::api {

struct LocalApiStatus {
    bool enabled = false;
    bool isRunning = false;
    int port = 29760;
    std::string baseUrl;
    std::wstring endpointFilePath;
    std::wstring tokenFilePath;
};

using StateChangedCallback = void (*)(void* ctx);

class LocalApiServer {
public:
    bool Start(const wchar_t* dataDir, int preferredPort, magic::MagicWidgetService* magicSvc,
               StateChangedCallback onChanged = nullptr, void* ctx = nullptr) noexcept;
    void Stop() noexcept;

    LocalApiStatus Status() const noexcept { return m_status; }
    std::string GetToken() const noexcept;
    std::string RotateToken() noexcept;

    // Pure security gate helpers (also directly unit-testable)
    static bool ConstantTimeEquals(const std::string& a, const std::string& b) noexcept;
    static bool IsAllowedLoopbackHost(const std::string& hostHeader, int boundPort) noexcept;
    static bool PersistTokenWithUserOnlyAcl(const wchar_t* tokenPath, const std::string& token) noexcept;

private:
    static DWORD WINAPI AcceptThreadProc(LPVOID param);
    void AcceptLoop() noexcept;
    void HandleClientSocket(uintptr_t clientSock) noexcept;
    bool CheckStateRateLimit(const std::string& widgetId) noexcept;
    bool LoadOrCreateToken() noexcept;
    void WriteEndpointFile() noexcept;

    std::wstring m_dataDir;
    std::wstring m_tokenPath;
    std::wstring m_endpointPath;
    std::string m_token;
    magic::MagicWidgetService* m_magicSvc = nullptr;
    StateChangedCallback m_onChanged = nullptr;
    void* m_ctx = nullptr;

    LocalApiStatus m_status{};
    uintptr_t m_listenSock = static_cast<uintptr_t>(-1);
    HANDLE m_thread = nullptr;
    std::atomic<bool> m_stop{ false };
    std::atomic<int> m_activeConns{ 0 };
    mutable CRITICAL_SECTION m_cs{};
    bool m_csInit = false;
    bool m_wsaInit = false;
    std::unordered_map<std::string, std::deque<int64_t>> m_rateBuckets;
};

} // namespace tao::api
