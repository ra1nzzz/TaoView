#include "local_api.h"
#include "json_value.h"
#include "tokens.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <bcrypt.h>
#include <aclapi.h>
#include <sddl.h>
#include <objbase.h>
#include <cstdio>
#include <cstring>

namespace tao::api {

namespace {

std::string GenerateTokenHex256() noexcept {
    uint8_t raw[32]{};
    BCryptGenRandom(nullptr, raw, sizeof(raw), BCRYPT_USE_SYSTEM_PREFERRED_RNG);
    static constexpr char kHex[] = "0123456789abcdef";
    std::string out(64, '0');
    for (int i = 0; i < 32; ++i) {
        out[i * 2] = kHex[(raw[i] >> 4) & 0xF];
        out[i * 2 + 1] = kHex[raw[i] & 0xF];
    }
    return out;
}

std::string TrimStr(const std::string& s) noexcept {
    size_t b = 0, e = s.size();
    while (b < e && (s[b] == ' ' || s[b] == '\t' || s[b] == '\r' || s[b] == '\n')) ++b;
    while (e > b && (s[e - 1] == ' ' || s[e - 1] == '\t' || s[e - 1] == '\r' || s[e - 1] == '\n')) --e;
    return s.substr(b, e - b);
}

void SendHttpJson(SOCKET s, int code, const char* reason, const std::string& body) noexcept {
    char hdr[512];
    int n = std::snprintf(hdr, sizeof(hdr),
        "HTTP/1.1 %d %s\r\n"
        "Content-Type: application/json; charset=utf-8\r\n"
        "Content-Length: %zu\r\n"
        "Cache-Control: no-store\r\n"
        "X-Content-Type-Options: nosniff\r\n"
        "Connection: close\r\n\r\n",
        code, reason, body.size());
    if (n > 0) {
        send(s, hdr, n, 0);
        if (!body.empty()) send(s, body.data(), static_cast<int>(body.size()), 0);
    }
}

} // namespace

bool LocalApiServer::ConstantTimeEquals(const std::string& a, const std::string& b) noexcept {
    if (a.size() != b.size()) return false;
    volatile uint8_t diff = 0;
    for (size_t i = 0; i < a.size(); ++i) {
        diff = static_cast<uint8_t>(diff | (static_cast<uint8_t>(a[i]) ^ static_cast<uint8_t>(b[i])));
    }
    return diff == 0;
}

bool LocalApiServer::IsAllowedLoopbackHost(const std::string& hostHeader, int boundPort) noexcept {
    std::string h = TrimStr(hostHeader);
    char exp1[64], exp2[64];
    std::snprintf(exp1, sizeof(exp1), "127.0.0.1:%d", boundPort);
    std::snprintf(exp2, sizeof(exp2), "localhost:%d", boundPort);
    return _stricmp(h.c_str(), exp1) == 0 || _stricmp(h.c_str(), exp2) == 0;
}

bool LocalApiServer::PersistTokenWithUserOnlyAcl(const wchar_t* tokenPath, const std::string& token) noexcept {
    if (!tokenPath || !*tokenPath || token.empty()) return false;

    // Build DACL allowing ONLY current user + SYSTEM (no Everyone/Users read!)
    SECURITY_ATTRIBUTES sa{};
    sa.nLength = sizeof(sa);
    PSECURITY_DESCRIPTOR pSd = nullptr;

    HANDLE hTok = nullptr;
    if (OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &hTok)) {
        DWORD need = 0;
        GetTokenInformation(hTok, TokenUser, nullptr, 0, &need);
        std::vector<uint8_t> buf(need);
        if (need > 0 && GetTokenInformation(hTok, TokenUser, buf.data(), need, &need)) {
            auto* tu = reinterpret_cast<TOKEN_USER*>(buf.data());
            LPWSTR sidStr = nullptr;
            if (ConvertSidToStringSidW(tu->User.Sid, &sidStr) && sidStr) {
                std::wstring sddl = std::wstring(L"D:P(A;;FA;;;SY)(A;;FA;;;") + sidStr + L")";
                ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(), SDDL_REVISION_1, &pSd, nullptr);
                LocalFree(sidStr);
            }
        }
        CloseHandle(hTok);
    }

    sa.lpSecurityDescriptor = pSd;
    HANDLE hFile = CreateFileW(tokenPath, GENERIC_WRITE, 0, pSd ? &sa : nullptr,
                               CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    bool ok = false;
    if (hFile != INVALID_HANDLE_VALUE) {
        DWORD wr = 0;
        ok = WriteFile(hFile, token.data(), static_cast<DWORD>(token.size()), &wr, nullptr) != FALSE &&
             wr == static_cast<DWORD>(token.size());
        CloseHandle(hFile);
        if (pSd) {
            // Re-apply DACL in case file already existed
            PACL pDacl = nullptr;
            BOOL daclPresent = FALSE, daclDefaulted = FALSE;
            if (GetSecurityDescriptorDacl(pSd, &daclPresent, &pDacl, &daclDefaulted) && daclPresent) {
                SetNamedSecurityInfoW(const_cast<LPWSTR>(tokenPath), SE_FILE_OBJECT,
                                      DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
                                      nullptr, nullptr, pDacl, nullptr);
            }
        }
    }
    if (pSd) LocalFree(pSd);
    return ok;
}

bool LocalApiServer::LoadOrCreateToken() noexcept {
    HANDLE h = CreateFileW(m_tokenPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        char buf[128]{};
        DWORD rd = 0;
        if (ReadFile(h, buf, sizeof(buf) - 1, &rd, nullptr) && rd >= 32) {
            m_token = TrimStr(std::string(buf, rd));
        }
        CloseHandle(h);
    }
    if (m_token.size() < 32) {
        m_token = GenerateTokenHex256();
        PersistTokenWithUserOnlyAcl(m_tokenPath.c_str(), m_token);
    }
    return !m_token.empty();
}

void LocalApiServer::WriteEndpointFile() noexcept {
    json::JsonValue ep = json::JsonValue::MakeObject();
    ep.Set("port", json::JsonValue::MakeInt(m_status.port));
    ep.Set("baseUrl", json::JsonValue::MakeString(m_status.baseUrl));
    ep.Set("version", json::JsonValue::MakeString(tokens::kVersionA));
    json::WriteJsonFileAtomic(m_endpointPath.c_str(), ep, 2);
}

std::string LocalApiServer::GetToken() const noexcept {
    if (m_csInit) EnterCriticalSection(&m_cs);
    std::string copy = m_token;
    if (m_csInit) LeaveCriticalSection(&m_cs);
    return copy;
}

std::string LocalApiServer::RotateToken() noexcept {
    if (m_csInit) EnterCriticalSection(&m_cs);
    m_token = GenerateTokenHex256();
    PersistTokenWithUserOnlyAcl(m_tokenPath.c_str(), m_token);
    std::string copy = m_token;
    if (m_csInit) LeaveCriticalSection(&m_cs);
    return copy;
}

bool LocalApiServer::CheckStateRateLimit(const std::string& widgetId) noexcept {
    int64_t now = static_cast<int64_t>(GetTickCount64());
    EnterCriticalSection(&m_cs);
    auto& q = m_rateBuckets[widgetId];
    while (!q.empty() && (now - q.front()) > 1000) q.pop_front();
    bool allowed = (q.size() < 10);
    if (allowed) q.push_back(now);
    LeaveCriticalSection(&m_cs);
    return allowed;
}

bool LocalApiServer::Start(const wchar_t* dataDir, int preferredPort, magic::MagicWidgetService* magicSvc,
                           StateChangedCallback onChanged, void* ctx) noexcept {
    Stop();
    if (!dataDir || !*dataDir) return false;

    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return false;
    m_wsaInit = true;

    if (!m_csInit) {
        InitializeCriticalSection(&m_cs);
        m_csInit = true;
    }

    m_dataDir = dataDir;
    CreateDirectoryW(m_dataDir.c_str(), nullptr);
    m_tokenPath = m_dataDir + L"\\api-token";
    m_endpointPath = m_dataDir + L"\\api-endpoint.json";
    m_magicSvc = magicSvc;
    m_onChanged = onChanged;
    m_ctx = ctx;

    LoadOrCreateToken();

    if (preferredPort < 1024 || preferredPort > 65500) preferredPort = 29760;
    SOCKET boundSock = INVALID_SOCKET;
    int boundPort = 0;

    for (int p = preferredPort; p < preferredPort + 16; ++p) {
        SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        if (s == INVALID_SOCKET) continue;
        BOOL excl = TRUE;
        setsockopt(s, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, reinterpret_cast<const char*>(&excl), sizeof(excl));

        sockaddr_in addr{};
        addr.sin_family = AF_INET;
        addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        addr.sin_port = htons(static_cast<u_short>(p));
        if (bind(s, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) == 0 && listen(s, 8) == 0) {
            boundSock = s;
            boundPort = p;
            break;
        }
        closesocket(s);
    }

    if (boundSock == INVALID_SOCKET) return false;

    m_listenSock = static_cast<uintptr_t>(boundSock);
    m_stop.store(false);
    char baseBuf[64];
    std::snprintf(baseBuf, sizeof(baseBuf), "http://127.0.0.1:%d", boundPort);
    m_status.enabled = true;
    m_status.isRunning = true;
    m_status.port = boundPort;
    m_status.baseUrl = baseBuf;
    m_status.endpointFilePath = m_endpointPath;
    m_status.tokenFilePath = m_tokenPath;

    WriteEndpointFile();
    m_thread = CreateThread(nullptr, 0, AcceptThreadProc, this, 0, nullptr);
    return m_thread != nullptr;
}

void LocalApiServer::Stop() noexcept {
    m_stop.store(true);
    if (m_listenSock != static_cast<uintptr_t>(-1)) {
        closesocket(static_cast<SOCKET>(m_listenSock));
        m_listenSock = static_cast<uintptr_t>(-1);
    }
    if (m_thread) {
        WaitForSingleObject(m_thread, 2000);
        CloseHandle(m_thread);
        m_thread = nullptr;
    }
    if (!m_endpointPath.empty()) {
        DeleteFileW(m_endpointPath.c_str());
    }
    m_status.isRunning = false;
    if (m_csInit) {
        DeleteCriticalSection(&m_cs);
        m_csInit = false;
    }
    if (m_wsaInit) {
        WSACleanup();
        m_wsaInit = false;
    }
}

DWORD WINAPI LocalApiServer::AcceptThreadProc(LPVOID param) {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    auto* self = static_cast<LocalApiServer*>(param);
    if (self) self->AcceptLoop();
    CoUninitialize();
    return 0;
}

void LocalApiServer::AcceptLoop() noexcept {
    while (!m_stop.load()) {
        SOCKET srv = static_cast<SOCKET>(m_listenSock);
        if (srv == INVALID_SOCKET) break;
        sockaddr_in cli{};
        int cliLen = sizeof(cli);
        SOCKET c = accept(srv, reinterpret_cast<sockaddr*>(&cli), &cliLen);
        if (c == INVALID_SOCKET) {
            if (m_stop.load()) break;
            Sleep(10);
            continue;
        }
        HandleClientSocket(static_cast<uintptr_t>(c));
        closesocket(c);
    }
}

void LocalApiServer::HandleClientSocket(uintptr_t clientSock) noexcept {
    SOCKET s = static_cast<SOCKET>(clientSock);
    DWORD timeoutMs = 3000;
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&timeoutMs), sizeof(timeoutMs));
    setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char*>(&timeoutMs), sizeof(timeoutMs));

    std::string raw;
    raw.reserve(4096);
    char buf[2048];
    size_t headerEnd = std::string::npos;
    size_t contentLen = 0;

    while (raw.size() < 73728) {
        int got = recv(s, buf, sizeof(buf), 0);
        if (got <= 0) break;
        raw.append(buf, static_cast<size_t>(got));
        if (headerEnd == std::string::npos) {
            headerEnd = raw.find("\r\n\r\n");
            if (headerEnd != std::string::npos) {
                if (headerEnd > 8192) {
                    SendHttpJson(s, 431, "Request Header Fields Too Large", "{\"error\":\"headers_too_large\"}");
                    return;
                }
                std::string hdrs = raw.substr(0, headerEnd);
                size_t scan = 0;
                while (scan < hdrs.size()) {
                    size_t nl = hdrs.find("\r\n", scan);
                    std::string ln = (nl == std::string::npos) ? hdrs.substr(scan) : hdrs.substr(scan, nl - scan);
                    scan = (nl == std::string::npos) ? hdrs.size() : nl + 2;
                    size_t col = ln.find(':');
                    if (col == std::string::npos) continue;
                    std::string hk = TrimStr(ln.substr(0, col));
                    if (_stricmp(hk.c_str(), "Content-Length") == 0) {
                        std::string hv = TrimStr(ln.substr(col + 1));
                        if (!hv.empty() && hv[0] == '-') {
                            SendHttpJson(s, 400, "Bad Request", "{\"error\":\"invalid_content_length\"}");
                            return;
                        }
                        contentLen = static_cast<size_t>(std::strtoull(hv.c_str(), nullptr, 10));
                        if (contentLen > 65536) {
                            SendHttpJson(s, 413, "Payload Too Large", "{\"error\":\"body_too_large\"}");
                            return;
                        }
                    }
                }
            }
        }
        if (headerEnd != std::string::npos && raw.size() >= headerEnd + 4 + contentLen) break;
    }

    if (headerEnd == std::string::npos) return;

    std::string headerPart = raw.substr(0, headerEnd);
    std::string body = raw.substr(headerEnd + 4, contentLen);

    size_t lineEnd = headerPart.find("\r\n");
    std::string reqLine = (lineEnd == std::string::npos) ? headerPart : headerPart.substr(0, lineEnd);
    size_t sp1 = reqLine.find(' ');
    size_t sp2 = (sp1 == std::string::npos) ? std::string::npos : reqLine.find(' ', sp1 + 1);
    if (sp1 == std::string::npos || sp2 == std::string::npos) {
        SendHttpJson(s, 400, "Bad Request", "{\"error\":\"malformed_request\"}");
        return;
    }
    std::string method = reqLine.substr(0, sp1);
    std::string path = reqLine.substr(sp1 + 1, sp2 - sp1 - 1);

    // Parse headers
    std::string hostHdr, authHdr, originHdr, fetchSiteHdr;
    size_t pos = (lineEnd == std::string::npos) ? headerPart.size() : lineEnd + 2;
    while (pos < headerPart.size()) {
        size_t nl = headerPart.find("\r\n", pos);
        std::string line = (nl == std::string::npos) ? headerPart.substr(pos) : headerPart.substr(pos, nl - pos);
        pos = (nl == std::string::npos) ? headerPart.size() : nl + 2;
        size_t col = line.find(':');
        if (col == std::string::npos) continue;
        std::string k = TrimStr(line.substr(0, col));
        std::string v = TrimStr(line.substr(col + 1));
        if (_stricmp(k.c_str(), "Host") == 0) hostHdr = v;
        else if (_stricmp(k.c_str(), "Authorization") == 0) authHdr = v;
        else if (_stricmp(k.c_str(), "Origin") == 0) originHdr = v;
        else if (_stricmp(k.c_str(), "Sec-Fetch-Site") == 0) fetchSiteHdr = v;
    }

    // Security Gate 1: Block browser cross-origin & DNS-rebinding Host headers
    if (!originHdr.empty() || _stricmp(fetchSiteHdr.c_str(), "cross-site") == 0) {
        SendHttpJson(s, 403, "Forbidden", "{\"error\":\"origin_forbidden\"}");
        return;
    }
    if (!IsAllowedLoopbackHost(hostHdr, m_status.port)) {
        SendHttpJson(s, 403, "Forbidden", "{\"error\":\"invalid_host\"}");
        return;
    }

    // Unauthenticated health probe
    if (method == "GET" && path == "/health") {
        json::JsonValue o = json::JsonValue::MakeObject();
        o.Set("ok", json::JsonValue::MakeBool(true));
        o.Set("version", json::JsonValue::MakeString(tokens::kVersionA));
        o.Set("port", json::JsonValue::MakeInt(m_status.port));
        SendHttpJson(s, 200, "OK", o.SerializePretty(0));
        return;
    }

    // Security Gate 2: Constant-time Bearer token on all /api/v1/* endpoints
    std::string expectedAuth;
    EnterCriticalSection(&m_cs);
    expectedAuth = "Bearer " + m_token;
    LeaveCriticalSection(&m_cs);
    if (!ConstantTimeEquals(authHdr, expectedAuth)) {
        SendHttpJson(s, 401, "Unauthorized", "{\"error\":\"unauthorized\"}");
        return;
    }

    if (method == "GET" && path == "/api/v1/surfaces") {
        json::JsonValue o = json::JsonValue::MakeObject();
        o.Set("version", json::JsonValue::MakeString(tokens::kVersionA));
        json::JsonValue arr = json::JsonValue::MakeArray();
        arr.arrVal.push_back(json::JsonValue::MakeString("widget"));
        arr.arrVal.push_back(json::JsonValue::MakeString("topbar"));
        o.Set("surfaces", std::move(arr));
        SendHttpJson(s, 200, "OK", o.SerializePretty(0));
        return;
    }

    if (method == "GET" && path == "/api/v1/magic/widgets") {
        json::JsonValue o = json::JsonValue::MakeObject();
        json::JsonValue arr = json::JsonValue::MakeArray();
        if (m_magicSvc) {
            auto summaries = m_magicSvc->SnapshotSummaries();
            for (const auto& rec : summaries) {
                json::JsonValue w = json::JsonValue::MakeObject();
                w.Set("id", json::JsonValue::MakeString(rec.id));
                w.Set("title", json::JsonValue::MakeString(rec.title));
                w.Set("enabled", json::JsonValue::MakeBool(rec.enabled));
                w.Set("health", json::JsonValue::MakeInt(static_cast<int>(rec.health)));
                arr.arrVal.push_back(std::move(w));
            }
        }
        o.Set("widgets", std::move(arr));
        SendHttpJson(s, 200, "OK", o.SerializePretty(0));
        return;
    }

    // POST /api/v1/magic/widgets/<id>/state
    const std::string prefix = "/api/v1/magic/widgets/";
    if (method == "POST" && path.rfind(prefix, 0) == 0) {
        std::string tail = path.substr(prefix.size());
        size_t sl = tail.find('/');
        if (sl != std::string::npos) {
            std::string wid = tail.substr(0, sl);
            std::string action = tail.substr(sl + 1);
            if (action == "state") {
                if (!CheckStateRateLimit(wid)) {
                    SendHttpJson(s, 429, "Too Many Requests", "{\"error\":\"rate_limited\"}");
                    return;
                }
                json::JsonValue patch;
                if (!json::JsonValue::Parse(body.data(), body.size(), &patch) || !patch.IsObject()) {
                    SendHttpJson(s, 400, "Bad Request", "{\"error\":\"invalid_json\"}");
                    return;
                }
                if (m_magicSvc && m_magicSvc->PatchWidgetState(wid, patch)) {
                    if (m_onChanged) m_onChanged(m_ctx);
                    SendHttpJson(s, 200, "OK", "{\"ok\":true}");
                } else {
                    SendHttpJson(s, 404, "Not Found", "{\"error\":\"widget_not_found\"}");
                }
                return;
            }
            if (action == "action") {
                json::JsonValue actBody;
                std::string nodeId;
                if (!json::JsonValue::Parse(body.data(), body.size(), &actBody) || !actBody.IsObject() ||
                    !actBody.Find("nodeId") || !actBody.Find("nodeId")->TryGetUtf8(&nodeId) || nodeId.empty()) {
                    SendHttpJson(s, 400, "Bad Request", "{\"error\":\"missing_nodeId\"}");
                    return;
                }
                FILETIME ft{};
                GetSystemTimeAsFileTime(&ft);
                ULARGE_INTEGER uli{};
                uli.LowPart = ft.dwLowDateTime;
                uli.HighPart = ft.dwHighDateTime;
                int64_t nowMs = static_cast<int64_t>((uli.QuadPart - 116444736000000000ULL) / 10000ULL);
                if (m_magicSvc && m_magicSvc->DispatchWidgetClick(wid, nodeId, nowMs)) {
                    if (m_onChanged) m_onChanged(m_ctx);
                    SendHttpJson(s, 200, "OK", "{\"ok\":true}");
                } else {
                    SendHttpJson(s, 404, "Not Found", "{\"error\":\"widget_or_node_not_found\"}");
                }
                return;
            }
        }
    }

    SendHttpJson(s, 404, "Not Found", "{\"error\":\"not_found\"}");
}

} // namespace tao::api
