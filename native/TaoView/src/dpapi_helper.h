#pragma once
#include <string>

namespace tao::sec {

// Pure native DPAPI CurrentUser encryption using identical entropy to v2.4 ("TaoView.QuickNotes.GitHubSync.v1")
// so tokens encrypted by C# v2.4.x decrypt losslessly in native C++20 v3 and vice versa.
std::string ProtectToBase64(const std::string& plaintextUtf8) noexcept;
std::string UnprotectFromBase64(const std::string& protectedBase64) noexcept;

std::string Base64Encode(const uint8_t* data, size_t len) noexcept;
bool Base64Decode(const std::string& b64, std::string* outBytes) noexcept;

} // namespace tao::sec
