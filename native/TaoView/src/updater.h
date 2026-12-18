#pragma once
#include <cstdint>
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace tao::updater {

int CompareSemVer(const char* a, const char* b) noexcept;
bool IsTrustedDownloadUrl(const wchar_t* url) noexcept;
bool ComputeFileSha256Hex(const wchar_t* filePath, char* outHex65) noexcept;
bool ComputeBufferSha256Hex(const uint8_t* data, size_t len, char* outHex65) noexcept;

struct ReleaseInfo {
    bool found = false;
    char tagVersion[64] = {};
    wchar_t setupUrl[512] = {};
    wchar_t shaSumsUrl[512] = {};
    wchar_t htmlUrl[512] = {};
};

enum class UpdateCheckStatus {
    UpdateAvailable,
    UpToDate,
    NetworkError,
    HttpError,
    ParseError,
    NoStableRelease
};

struct UpdateCheckResult {
    UpdateCheckStatus status = UpdateCheckStatus::NetworkError;
    DWORD httpStatus = 0;
    DWORD win32Error = 0;
    ReleaseInfo release{};
    wchar_t detail[256] = {};
};

bool ParseLatestReleaseJson(const char* json, ReleaseInfo* outInfo) noexcept;
bool ParseLatestReleaseJsonDetailed(const char* json, bool* outIsNoStable, ReleaseInfo* outInfo) noexcept;
UpdateCheckResult CheckLatestUpdateDetailedWinHttp(const wchar_t* repoOwnerSlashName, const char* currentVersion) noexcept;
bool CheckLatestUpdateWinHttp(const wchar_t* repoOwnerSlashName, ReleaseInfo* outInfo) noexcept;

} // namespace tao::updater
