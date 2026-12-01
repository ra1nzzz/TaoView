#include "updater.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <winhttp.h>
#include <bcrypt.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cctype>

namespace tao::updater {

namespace {

struct ParsedSemVer {
    int major = 0;
    int minor = 0;
    int patch = 0;
    bool hasPre = false;
    char pre[64] = {};
};

ParsedSemVer ParseSemVerStr(const char* s) noexcept {
    ParsedSemVer v{};
    if (!s) return v;
    if (*s == 'v' || *s == 'V') ++s;
    char* p = nullptr;
    v.major = static_cast<int>(std::strtol(s, &p, 10));
    if (p && *p == '.') {
        v.minor = static_cast<int>(std::strtol(p + 1, &p, 10));
        if (p && *p == '.') {
            v.patch = static_cast<int>(std::strtol(p + 1, &p, 10));
        }
    }
    if (p && *p == '-') {
        v.hasPre = true;
        ++p;
        size_t i = 0;
        while (*p && *p != '+' && i + 1 < sizeof(v.pre)) {
            v.pre[i++] = *p++;
        }
        v.pre[i] = '\0';
    }
    return v;
}

bool TryExtractJsonStringAfter(const char* haystack, const char* key, char* outBuf, size_t maxOut, const char** outEnd = nullptr) noexcept {
    char pat[64];
    std::snprintf(pat, sizeof(pat), "\"%s\"", key);
    const char* p = std::strstr(haystack, pat);
    if (!p) return false;
    p += std::strlen(pat);
    while (*p == ' ' || *p == '\t' || *p == ':') ++p;
    if (*p != '"') return false;
    ++p;
    size_t n = 0;
    while (*p && *p != '"' && n + 1 < maxOut) {
        if (*p == '\\' && p[1]) ++p;
        outBuf[n++] = *p++;
    }
    outBuf[n] = '\0';
    if (outEnd) *outEnd = p;
    return true;
}

bool StartsWithNoCaseW(const wchar_t* s, const wchar_t* prefix) noexcept {
    size_t n = std::wcslen(prefix);
    return _wcsnicmp(s, prefix, n) == 0;
}

} // namespace

int CompareSemVer(const char* a, const char* b) noexcept {
    ParsedSemVer va = ParseSemVerStr(a);
    ParsedSemVer vb = ParseSemVerStr(b);
    if (va.major != vb.major) return va.major < vb.major ? -1 : 1;
    if (va.minor != vb.minor) return va.minor < vb.minor ? -1 : 1;
    if (va.patch != vb.patch) return va.patch < vb.patch ? -1 : 1;
    if (va.hasPre != vb.hasPre) return va.hasPre ? -1 : 1;
    if (!va.hasPre) return 0;
    int cmp = std::strcmp(va.pre, vb.pre);
    return cmp < 0 ? -1 : (cmp > 0 ? 1 : 0);
}

bool IsTrustedDownloadUrl(const wchar_t* url) noexcept {
    if (!url || !StartsWithNoCaseW(url, L"https://")) return false;
    const wchar_t* host = url + 8;
    const wchar_t* slash = std::wcschr(host, L'/');
    size_t hostLen = slash ? static_cast<size_t>(slash - host) : std::wcslen(host);
    if (hostLen == 0 || hostLen >= 128) return false;
    wchar_t h[128];
    std::wcsncpy(h, host, hostLen);
    h[hostLen] = L'\0';
    if (std::wcschr(h, L':') || std::wcschr(h, L'@')) return false;

    static constexpr const wchar_t* kAllowed[] = {
        L"github.com",
        L"objects.githubusercontent.com",
        L"release-assets.githubusercontent.com",
        L"github-releases.githubusercontent.com"
    };
    for (const wchar_t* ok : kAllowed) {
        if (_wcsicmp(h, ok) == 0) return true;
    }
    return false;
}

bool ComputeBufferSha256Hex(const uint8_t* data, size_t len, char* outHex65) noexcept {
    if (!outHex65) return false;
    BCRYPT_ALG_HANDLE hAlg = nullptr;
    BCRYPT_HASH_HANDLE hHash = nullptr;
    if (BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) return false;
    if (BCryptCreateHash(hAlg, &hHash, nullptr, 0, nullptr, 0, 0) != 0) {
        BCryptCloseAlgorithmProvider(hAlg, 0);
        return false;
    }
    if (len > 0 && data) {
        BCryptHashData(hHash, const_cast<PUCHAR>(data), static_cast<ULONG>(len), 0);
    }
    uint8_t digest[32]{};
    LONG st = BCryptFinishHash(hHash, digest, sizeof(digest), 0);
    BCryptDestroyHash(hHash);
    BCryptCloseAlgorithmProvider(hAlg, 0);
    if (st != 0) return false;

    static constexpr char kHex[] = "0123456789abcdef";
    for (int i = 0; i < 32; ++i) {
        outHex65[i * 2]     = kHex[(digest[i] >> 4) & 0xF];
        outHex65[i * 2 + 1] = kHex[digest[i] & 0xF];
    }
    outHex65[64] = '\0';
    return true;
}

bool ComputeFileSha256Hex(const wchar_t* filePath, char* outHex65) noexcept {
    HANDLE h = CreateFileW(filePath, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    BCRYPT_ALG_HANDLE hAlg = nullptr;
    BCRYPT_HASH_HANDLE hHash = nullptr;
    bool ok = false;
    if (BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) == 0 &&
        BCryptCreateHash(hAlg, &hHash, nullptr, 0, nullptr, 0, 0) == 0) {
        uint8_t buf[16384];
        DWORD readBytes = 0;
        while (ReadFile(h, buf, sizeof(buf), &readBytes, nullptr) && readBytes > 0) {
            BCryptHashData(hHash, buf, readBytes, 0);
        }
        uint8_t digest[32]{};
        if (BCryptFinishHash(hHash, digest, sizeof(digest), 0) == 0) {
            static constexpr char kHex[] = "0123456789abcdef";
            for (int i = 0; i < 32; ++i) {
                outHex65[i * 2]     = kHex[(digest[i] >> 4) & 0xF];
                outHex65[i * 2 + 1] = kHex[digest[i] & 0xF];
            }
            outHex65[64] = '\0';
            ok = true;
        }
    }
    if (hHash) BCryptDestroyHash(hHash);
    if (hAlg) BCryptCloseAlgorithmProvider(hAlg, 0);
    CloseHandle(h);
    return ok;
}

bool ParseLatestReleaseJson(const char* json, ReleaseInfo* outInfo) noexcept {
    if (!json || !outInfo) return false;
    *outInfo = ReleaseInfo{};
    if (std::strstr(json, "\"draft\":true") || std::strstr(json, "\"draft\": true")) return false;
    if (!TryExtractJsonStringAfter(json, "tag_name", outInfo->tagVersion, sizeof(outInfo->tagVersion))) {
        return false;
    }

    const char* p = json;
    char urlUtf8[512];
    const char* endPtr = nullptr;
    while (TryExtractJsonStringAfter(p, "browser_download_url", urlUtf8, sizeof(urlUtf8), &endPtr)) {
        wchar_t wurl[512];
        MultiByteToWideChar(CP_UTF8, 0, urlUtf8, -1, wurl, _countof(wurl));
        if (IsTrustedDownloadUrl(wurl)) {
            if (std::strstr(urlUtf8, "Setup") && std::strstr(urlUtf8, ".exe")) {
                std::wcsncpy(outInfo->setupUrl, wurl, _countof(outInfo->setupUrl) - 1);
                outInfo->found = true;
            } else if (std::strstr(urlUtf8, "SHA256SUMS")) {
                std::wcsncpy(outInfo->shaSumsUrl, wurl, _countof(outInfo->shaSumsUrl) - 1);
            }
        }
        p = endPtr;
    }
    return outInfo->found;
}

bool CheckLatestUpdateWinHttp(const wchar_t* repoOwnerSlashName, ReleaseInfo* outInfo) noexcept {
    if (!repoOwnerSlashName || !outInfo) return false;
    *outInfo = ReleaseInfo{};
    HINTERNET hSession = WinHttpOpen(L"TaoView/3.0", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                                     WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSession) return false;
    HINTERNET hConn = WinHttpConnect(hSession, L"api.github.com", INTERNET_DEFAULT_HTTPS_PORT, 0);
    if (!hConn) { WinHttpCloseHandle(hSession); return false; }

    wchar_t path[256];
    std::swprintf(path, _countof(path), L"/repos/%s/releases/latest", repoOwnerSlashName);
    HINTERNET hReq = WinHttpOpenRequest(hConn, L"GET", path, nullptr, WINHTTP_NO_REFERER,
                                        WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
    bool ok = false;
    if (hReq) {
        WinHttpAddRequestHeaders(hReq, L"Accept: application/vnd.github+json\r\n", static_cast<DWORD>(-1L), WINHTTP_ADDREQ_FLAG_ADD);
        if (WinHttpSendRequest(hReq, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
            WinHttpReceiveResponse(hReq, nullptr)) {
            static char body[65536];
            size_t total = 0;
            DWORD avail = 0;
            while (WinHttpQueryDataAvailable(hReq, &avail) && avail > 0 && total + 1 < sizeof(body)) {
                DWORD chunk = (avail < sizeof(body) - 1 - total) ? avail : static_cast<DWORD>(sizeof(body) - 1 - total);
                DWORD got = 0;
                if (!WinHttpReadData(hReq, body + total, chunk, &got) || got == 0) break;
                total += got;
            }
            body[total] = '\0';
            ok = ParseLatestReleaseJson(body, outInfo);
        }
        WinHttpCloseHandle(hReq);
    }
    WinHttpCloseHandle(hConn);
    WinHttpCloseHandle(hSession);
    return ok;
}

} // namespace tao::updater
