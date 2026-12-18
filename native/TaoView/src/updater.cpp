#include "updater.h"
#include "json_dom.h"
#include "tokens.h"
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

bool StartsWithNoCaseW(const wchar_t* s, const wchar_t* prefix) noexcept {
    size_t n = std::wcslen(prefix);
    return _wcsnicmp(s, prefix, n) == 0;
}

bool EndsWithNoCaseW(const wchar_t* s, const wchar_t* suffix) noexcept {
    size_t ls = std::wcslen(s);
    size_t lsf = std::wcslen(suffix);
    if (ls < lsf) return false;
    return _wcsicmp(s + (ls - lsf), suffix) == 0;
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

bool ParseLatestReleaseJsonDetailed(const char* jsonText, bool* outIsNoStable, ReleaseInfo* outInfo) noexcept {
    if (outIsNoStable) *outIsNoStable = false;
    if (!jsonText || !outInfo) return false;
    *outInfo = ReleaseInfo{};

    tao::json::JsonValue root;
    if (!tao::json::JsonValue::ParseUtf8(jsonText, std::strlen(jsonText), &root) ||
        root.type != tao::json::JsonType::Object) {
        return false;
    }

    bool isDraft = false;
    bool isPre = false;
    if (const auto* d = root.Find("draft", true)) d->GetBool(&isDraft);
    if (const auto* p = root.Find("prerelease", true)) p->GetBool(&isPre);
    if (isDraft || isPre) {
        if (outIsNoStable) *outIsNoStable = true;
        return false;
    }

    const auto* tagEl = root.Find("tag_name", true);
    if (!tagEl || !tagEl->GetUtf8(outInfo->tagVersion, sizeof(outInfo->tagVersion)) || !outInfo->tagVersion[0]) {
        return false;
    }

    if (const auto* htmlEl = root.Find("html_url", true)) {
        wchar_t whtml[512]{};
        if (htmlEl->GetWString(whtml, _countof(whtml)) && IsTrustedDownloadUrl(whtml)) {
            std::wcsncpy(outInfo->htmlUrl, whtml, _countof(outInfo->htmlUrl) - 1);
            outInfo->htmlUrl[_countof(outInfo->htmlUrl) - 1] = L'\0';
        }
    }

    const auto* assetsEl = root.Find("assets", true);
    if (assetsEl && assetsEl->type == tao::json::JsonType::Array) {
        for (size_t i = 0; i < assetsEl->itemCount; ++i) {
            const auto& asset = assetsEl->items[i];
            if (asset.type != tao::json::JsonType::Object) continue;
            const auto* urlEl = asset.Find("browser_download_url", true);
            if (!urlEl) continue;
            wchar_t wurl[512]{};
            if (!urlEl->GetWString(wurl, _countof(wurl)) || !IsTrustedDownloadUrl(wurl)) continue;

            if (std::wcsstr(wurl, L"Setup") && EndsWithNoCaseW(wurl, L".exe")) {
                std::wcsncpy(outInfo->setupUrl, wurl, _countof(outInfo->setupUrl) - 1);
                outInfo->setupUrl[_countof(outInfo->setupUrl) - 1] = L'\0';
                outInfo->found = true;
            } else if (EndsWithNoCaseW(wurl, L"SHA256SUMS") || EndsWithNoCaseW(wurl, L"SHA256SUMS.txt")) {
                std::wcsncpy(outInfo->shaSumsUrl, wurl, _countof(outInfo->shaSumsUrl) - 1);
                outInfo->shaSumsUrl[_countof(outInfo->shaSumsUrl) - 1] = L'\0';
            }
        }
    }
    if (!outInfo->found && outIsNoStable) {
        *outIsNoStable = true;
    }
    return outInfo->found;
}

bool ParseLatestReleaseJson(const char* jsonText, ReleaseInfo* outInfo) noexcept {
    return ParseLatestReleaseJsonDetailed(jsonText, nullptr, outInfo);
}

UpdateCheckResult CheckLatestUpdateDetailedWinHttp(const wchar_t* repoOwnerSlashName, const char* currentVersion) noexcept {
    UpdateCheckResult res{};
    if (!IsSafeOwnerSlashRepo(repoOwnerSlashName)) {
        res.status = UpdateCheckStatus::ParseError;
        std::wcsncpy(res.detail, L"更新仓库配置无效。", _countof(res.detail) - 1);
        return res;
    }

    wchar_t userAgent[96];
    std::swprintf(userAgent, _countof(userAgent), L"TaoView/%s", tao::tokens::kVersionW);
    HINTERNET hSession = WinHttpOpen(userAgent, WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                                     WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSession) {
        res.status = UpdateCheckStatus::NetworkError;
        res.win32Error = GetLastError();
        std::swprintf(res.detail, _countof(res.detail), L"初始化网络会话失败 (错误 %lu)。", res.win32Error);
        return res;
    }
    WinHttpSetTimeouts(hSession, 3000, 5000, 5000, 10000);

    HINTERNET hConn = WinHttpConnect(hSession, L"api.github.com", INTERNET_DEFAULT_HTTPS_PORT, 0);
    if (!hConn) {
        res.status = UpdateCheckStatus::NetworkError;
        res.win32Error = GetLastError();
        std::swprintf(res.detail, _countof(res.detail), L"连接 GitHub API 失败 (错误 %lu)。", res.win32Error);
        WinHttpCloseHandle(hSession);
        return res;
    }

    wchar_t path[256];
    std::swprintf(path, _countof(path), L"/repos/%s/releases/latest", repoOwnerSlashName);
    HINTERNET hReq = WinHttpOpenRequest(hConn, L"GET", path, nullptr, WINHTTP_NO_REFERER,
                                        WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
    if (!hReq) {
        res.status = UpdateCheckStatus::NetworkError;
        res.win32Error = GetLastError();
        std::swprintf(res.detail, _countof(res.detail), L"创建更新请求失败 (错误 %lu)。", res.win32Error);
        WinHttpCloseHandle(hConn);
        WinHttpCloseHandle(hSession);
        return res;
    }

    DWORD redirPolicy = WINHTTP_OPTION_REDIRECT_POLICY_DISALLOW_HTTPS_TO_HTTP;
    WinHttpSetOption(hReq, WINHTTP_OPTION_REDIRECT_POLICY, &redirPolicy, sizeof(redirPolicy));
    WinHttpAddRequestHeaders(hReq, L"Accept: application/vnd.github+json\r\n", static_cast<DWORD>(-1L), WINHTTP_ADDREQ_FLAG_ADD);

    if (!WinHttpSendRequest(hReq, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) ||
        !WinHttpReceiveResponse(hReq, nullptr)) {
        res.status = UpdateCheckStatus::NetworkError;
        res.win32Error = GetLastError();
        std::swprintf(res.detail, _countof(res.detail), L"无法访问更新服务器，请检查网络连接或代理设置 (错误 %lu)。", res.win32Error);
        WinHttpCloseHandle(hReq);
        WinHttpCloseHandle(hConn);
        WinHttpCloseHandle(hSession);
        return res;
    }

    DWORD statusCode = 0;
    DWORD statusSize = sizeof(statusCode);
    if (!WinHttpQueryHeaders(hReq, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                             WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &statusSize, WINHTTP_NO_HEADER_INDEX)) {
        res.status = UpdateCheckStatus::NetworkError;
        res.win32Error = GetLastError();
        std::swprintf(res.detail, _countof(res.detail), L"读取响应状态失败 (错误 %lu)。", res.win32Error);
        WinHttpCloseHandle(hReq);
        WinHttpCloseHandle(hConn);
        WinHttpCloseHandle(hSession);
        return res;
    }

    res.httpStatus = statusCode;
    if (statusCode == 404) {
        res.status = UpdateCheckStatus::NoStableRelease;
        std::wcsncpy(res.detail, L"当前仓库暂无可用的正式发布版本。", _countof(res.detail) - 1);
        WinHttpCloseHandle(hReq);
        WinHttpCloseHandle(hConn);
        WinHttpCloseHandle(hSession);
        return res;
    }
    if (statusCode != 200) {
        res.status = UpdateCheckStatus::HttpError;
        std::swprintf(res.detail, _countof(res.detail), L"更新服务器返回异常状态 HTTP %lu。", statusCode);
        WinHttpCloseHandle(hReq);
        WinHttpCloseHandle(hConn);
        WinHttpCloseHandle(hSession);
        return res;
    }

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

    WinHttpCloseHandle(hReq);
    WinHttpCloseHandle(hConn);
    WinHttpCloseHandle(hSession);

    if (!body || total == 0) {
        if (body) HeapFree(GetProcessHeap(), 0, body);
        res.status = UpdateCheckStatus::ParseError;
        std::wcsncpy(res.detail, L"更新响应内容为空。", _countof(res.detail) - 1);
        return res;
    }

    body[total] = '\0';
    bool noStable = false;
    bool parsed = ParseLatestReleaseJsonDetailed(body, &noStable, &res.release);
    HeapFree(GetProcessHeap(), 0, body);

    if (!parsed) {
        res.status = noStable ? UpdateCheckStatus::NoStableRelease : UpdateCheckStatus::ParseError;
        std::wcsncpy(res.detail,
                     noStable ? L"暂未发现可用的正式版本。" : L"解析更新元数据失败。",
                     _countof(res.detail) - 1);
        return res;
    }

    const char* cur = (currentVersion && *currentVersion) ? currentVersion : tao::tokens::kVersionA;
    if (CompareSemVer(res.release.tagVersion, cur) > 0) {
        res.status = UpdateCheckStatus::UpdateAvailable;
        std::swprintf(res.detail, _countof(res.detail), L"发现新版本 %S（当前 v%S）。", res.release.tagVersion, cur);
    } else {
        res.status = UpdateCheckStatus::UpToDate;
        std::swprintf(res.detail, _countof(res.detail), L"当前已是最新原生版 v%S。", cur);
    }
    return res;
}

bool CheckLatestUpdateWinHttp(const wchar_t* repoOwnerSlashName, ReleaseInfo* outInfo) noexcept {
    if (!outInfo) return false;
    *outInfo = ReleaseInfo{};
    UpdateCheckResult res = CheckLatestUpdateDetailedWinHttp(repoOwnerSlashName, tao::tokens::kVersionA);
    if (res.status == UpdateCheckStatus::UpdateAvailable || res.status == UpdateCheckStatus::UpToDate) {
        *outInfo = res.release;
        return true;
    }
    return false;
}

} // namespace tao::updater
