#pragma once
#include <cstdint>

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
};

bool ParseLatestReleaseJson(const char* json, ReleaseInfo* outInfo) noexcept;
bool CheckLatestUpdateWinHttp(const wchar_t* repoOwnerSlashName, ReleaseInfo* outInfo) noexcept;

} // namespace tao::updater
