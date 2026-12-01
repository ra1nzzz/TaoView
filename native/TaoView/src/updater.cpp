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

int ComparePrerelease(const char* a, const char* b) noexcept {
    const char* pa = a;
    const char* pb = b;
    while (*pa || *pb) {
        const char* da = std::strchr(pa, '.');
        const char* db = std::strchr(pb, '.');
        size_t la = da ? static_cast<size_t>(da - pa) : std::strlen(pa);
        size_t lb = db ? static_cast<size_t>(db - pb) : std::strlen(pb);
        if (la == 0 && lb == 0) break;
        if (la == 0) return -1;
        if (lb == 0) return 1;

        auto isNumeric = [](const char* s, size_t n) noexcept {
            for (size_t i = 0; i < n; ++i) {
                if (!std::isdigit(static_cast<unsigned char>(s[i]))) return false;
            }
            return n > 0;
        };
        bool na = isNumeric(pa, la);
        bool nb = isNumeric(pb, lb);
        if (na && nb) {
            unsigned long long va = std::strtoull(pa, nullptr, 10);
            unsigned long long vb = std::strtoull(pb, nullptr, 10);
            if (va != vb) return va < vb ? -1 : 1;
        } else if (na != nb) {
            return na ? -1 : 1; // SemVer: numeric identifiers always have lower precedence than non-numeric
        } else {
            size_t m = la < lb ? la : lb;
            int cmp = std::strncmp(pa, pb, m);
            if (cmp != 0) return cmp < 0 ? -1 : 1;
            if (la != lb) return la < lb ? -1 : 1;
        }
        pa = da ? (da + 1) : (pa + la);
        pb = db ? (db + 1) : (pb + lb);
    }
    return 0;
}

const char* SkipWs(const char* p) noexcept {
    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') ++p;
    return p;
}

// Skips strings safely when locating a top-level boolean field before "assets"
bool FindBoolFieldTop(const char* json, const char* key, bool* outVal) noexcept {
    const char* assetsPos = std::strstr(json, "\"assets\"");
    size_t limitLen = assetsPos ? static_cast<size_t>(assetsPos - json) : std::strlen(json);
    char pat[64];
    std::snprintf(pat, sizeof(pat), "\"%s\"", key);
    const char* hit = std::strstr(json, pat);
    if (!hit || static_cast<size_t>(hit - json) >= limitLen) return false;
    const char* p = SkipWs(hit + std::strlen(pat));
    if (*p != ':') return false;
    p = SkipWs(p + 1);
    if (std::strncmp(p, "true", 4) == 0) { *outVal = true; return true; }
    if (std::strncmp(p, "false", 5) == 0) { *outVal = false; return true; }
    return false;
}

bool TryExtractJsonStringAfter(const char* haystack, const char* key, char* outBuf, size_t maxOut, const char** outEnd = nullptr) noexcept {
    char pat[64];
    std::snprintf(pat, sizeof(pat), "\"%s\"", key);
    const char* cursor = haystack;
    while (const char* p = std::strstr(cursor, pat)) {
        const char* afterKey = SkipWs(p + std::strlen(pat));
        if (*afterKey != ':') {
            cursor = p + std::strlen(pat);
            continue;
        }
        const char* v = SkipWs(afterKey + 1);
        if (*v != '"') {
            cursor = afterKey + 1;
            continue;
        }
        ++v;
        size_t n = 0;
        while (*v && *v != '"' && n + 1 < maxOut) {
            if (*v == '\\' && v[1]) {
                ++v;
                switch (*v) {
                case 'n': outBuf[n++] = '\n'; break;
                case 'r': outBuf[n++] = '\r'; break;
                case 't': outBuf[n++] = '\t'; break;
                default: outBuf[n++] = *v; break;
                }
                ++v;
            } else {
                outBuf[n++] = *v++;
            }
        }
        outBuf[n] = '\0';
        if (outEnd) *outEnd = (*v == '"') ? (v + 1) : v;
        return true;
    }
    return false;
}

bool StartsWithNoCaseW(const wchar_t* s, const wchar_t* prefix) noexcept {
    size_t n = std::wcslen(prefix);
    return _wcsnicmp(s, prefix, n) == 0;
}

bool EndsWithNoCaseA(const char* s, const char* suffix) noexcept {
    size_t ls = std::strlen(s);
    size_t lsf = std::strlen(suffix);
    if (ls < lsf) return false;
    return _stricmp(s + (ls - lsf), suffix) == 0;
}

bool IsSafeOwnerSlashRepo(const wchar_t* s) noexcept {
    if (!s || !*s) return false;
    int slashes = 0;
    for (const wchar_t* p = s; *p; ++p) {
        if (*p == L'/') { ++slashes; continue; }
        bool ok = (*p >= L'a' && *p <= L'z') || (*p >= L'A' && *p <= L'Z') ||
                  (*p >= L'0' && *p <= L'9') || *p == L'-' || *p == L'_' || *p == L'.';
        if (!ok) return false;
    }
    return slashes == 1;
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
    return ComparePrerelease(va.pre, vb.pre);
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
    bool isDraft = false;
    bool isPre = false;
    if (FindBoolFieldTop(json, "draft", &isDraft) && isDraft) return false;
    if (FindBoolFieldTop(json, "prerelease", &isPre) && isPre) return false;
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
            if (std::strstr(urlUtf8, "Setup") && EndsWithNoCaseA(urlUtf8, ".exe")) {
                std::wcsncpy(outInfo->setupUrl, wurl, _countof(outInfo->setupUrl) - 1);
                outInfo->setupUrl[_countof(outInfo->setupUrl) - 1] = L'\0';
                outInfo->found = true;
            } else if (EndsWithNoCaseA(urlUtf8, "SHA256SUMS") || EndsWithNoCaseA(urlUtf8, "SHA256SUMS.txt")) {
                std::wcsncpy(outInfo->shaSumsUrl, wurl, _countof(outInfo->shaSumsUrl) - 1);
                outInfo->shaSumsUrl[_countof(outInfo->shaSumsUrl) - 1] = L'\0';
            }
        }
        p = endPtr;
    }
    return outInfo->found;
}

bool CheckLatestUpdateWinHttp(const wchar_t* repoOwnerSlashName, ReleaseInfo* outInfo) noexcept {
    if (!IsSafeOwnerSlashRepo(repoOwnerSlashName) || !outInfo) return false;
    *outInfo = ReleaseInfo{};
    HINTERNET hSession = WinHttpOpen(L"TaoView/3.0", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                                     WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSession) return false;
    WinHttpSetTimeouts(hSession, 3000, 5000, 5000, 10000);

    HINTERNET hConn = WinHttpConnect(hSession, L"api.github.com", INTERNET_DEFAULT_HTTPS_PORT, 0);
    if (!hConn) { WinHttpCloseHandle(hSession); return false; }

    wchar_t path[256];
    std::swprintf(path, _countof(path), L"/repos/%s/releases/latest", repoOwnerSlashName);
    HINTERNET hReq = WinHttpOpenRequest(hConn, L"GET", path, nullptr, WINHTTP_NO_REFERER,
                                        WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
    bool ok = false;
    if (hReq) {
        DWORD redirPolicy = WINHTTP_OPTION_REDIRECT_POLICY_DISALLOW_HTTPS_TO_HTTP;
        WinHttpSetOption(hReq, WINHTTP_OPTION_REDIRECT_POLICY, &redirPolicy, sizeof(redirPolicy));
        WinHttpAddRequestHeaders(hReq, L"Accept: application/vnd.github+json\r\n", static_cast<DWORD>(-1L), WINHTTP_ADDREQ_FLAG_ADD);
        if (WinHttpSendRequest(hReq, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
            WinHttpReceiveResponse(hReq, nullptr)) {
            DWORD statusCode = 0;
            DWORD statusSize = sizeof(statusCode);
            if (WinHttpQueryHeaders(hReq, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                                    WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &statusSize, WINHTTP_NO_HEADER_INDEX) &&
                statusCode == 200) {
                constexpr size_t kMaxResp = 2ULL * 1024ULL * 1024ULL;
                size_t cap = 65536;
                size_t total = 0;
                char* body = static_cast<char*>(HeapAlloc(GetProcessHeap(), 0, cap));
                DWORD avail = 0;
                while (body && WinHttpQueryDataAvailable(hReq, &avail) && avail > 0) {
                    if (total + avail + 1 > cap) {
                        size_t nextCap = cap * 2;
                        while (nextCap < total + avail + 1) nextCap *= 2;
                        if (nextCap > kMaxResp) nextCap = kMaxResp;
                        if (nextCap <= total + 1) break;
                        char* grown = static_cast<char*>(HeapReAlloc(GetProcessHeap(), 0, body, nextCap));
                        if (!grown) break;
                        body = grown;
                        cap = nextCap;
                    }
                    DWORD room = static_cast<DWORD>(cap - 1 - total);
                    DWORD chunk = (avail < room) ? avail : room;
                    if (chunk == 0) break;
                    DWORD got = 0;
                    if (!WinHttpReadData(hReq, body + total, chunk, &got) || got == 0) break;
                    total += got;
                }
                if (body && total > 0) {
                    body[total] = '\0';
                    ok = ParseLatestReleaseJson(body, outInfo);
                }
                if (body) HeapFree(GetProcessHeap(), 0, body);
            }
        }
        WinHttpCloseHandle(hReq);
    }
    WinHttpCloseHandle(hConn);
    WinHttpCloseHandle(hSession);
    return ok;
}

} // namespace tao::updater
