#include "dpapi_helper.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <wincrypt.h>
#include <cstring>
#include <vector>

namespace tao::sec {

namespace {

constexpr char kAppEntropy[] = "TaoView.QuickNotes.GitHubSync.v1";

} // namespace

std::string Base64Encode(const uint8_t* data, size_t len) noexcept {
    if (!data || len == 0) return {};
    DWORD outLen = 0;
    if (!CryptBinaryToStringA(data, static_cast<DWORD>(len), CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, nullptr, &outLen) ||
        outLen == 0) {
        return {};
    }
    std::string out(outLen, '\0');
    if (!CryptBinaryToStringA(data, static_cast<DWORD>(len), CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, out.data(), &outLen)) {
        return {};
    }
    while (!out.empty() && out.back() == '\0') out.pop_back();
    return out;
}

bool Base64Decode(const std::string& b64, std::string* outBytes) noexcept {
    if (!outBytes) return false;
    outBytes->clear();
    if (b64.empty()) return true;
    DWORD outLen = 0;
    if (!CryptStringToBinaryA(b64.c_str(), static_cast<DWORD>(b64.size()), CRYPT_STRING_BASE64, nullptr, &outLen, nullptr, nullptr)) {
        return false;
    }
    outBytes->resize(outLen);
    if (outLen > 0 &&
        !CryptStringToBinaryA(b64.c_str(), static_cast<DWORD>(b64.size()), CRYPT_STRING_BASE64,
                              reinterpret_cast<BYTE*>(outBytes->data()), &outLen, nullptr, nullptr)) {
        outBytes->clear();
        return false;
    }
    outBytes->resize(outLen);
    return true;
}

std::string ProtectToBase64(const std::string& plaintextUtf8) noexcept {
    if (plaintextUtf8.empty()) return {};
    DATA_BLOB inBlob{ static_cast<DWORD>(plaintextUtf8.size()),
                      reinterpret_cast<BYTE*>(const_cast<char*>(plaintextUtf8.data())) };
    DATA_BLOB entBlob{ static_cast<DWORD>(sizeof(kAppEntropy) - 1),
                       reinterpret_cast<BYTE*>(const_cast<char*>(kAppEntropy)) };
    DATA_BLOB outBlob{};
    if (!CryptProtectData(&inBlob, L"TaoViewToken", &entBlob, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN, &outBlob)) {
        return {};
    }
    std::string b64;
    if (outBlob.pbData && outBlob.cbData > 0) {
        b64 = Base64Encode(outBlob.pbData, outBlob.cbData);
    }
    if (outBlob.pbData) LocalFree(outBlob.pbData);
    return b64;
}

std::string UnprotectFromBase64(const std::string& protectedBase64) noexcept {
    if (protectedBase64.empty()) return {};
    std::string cipher;
    if (!Base64Decode(protectedBase64, &cipher) || cipher.empty()) return {};

    DATA_BLOB inBlob{ static_cast<DWORD>(cipher.size()), reinterpret_cast<BYTE*>(cipher.data()) };
    DATA_BLOB entBlob{ static_cast<DWORD>(sizeof(kAppEntropy) - 1),
                       reinterpret_cast<BYTE*>(const_cast<char*>(kAppEntropy)) };
    DATA_BLOB outBlob{};
    if (!CryptUnprotectData(&inBlob, nullptr, &entBlob, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN, &outBlob)) {
        return {};
    }
    std::string plain;
    if (outBlob.pbData && outBlob.cbData > 0) {
        plain.assign(reinterpret_cast<const char*>(outBlob.pbData), outBlob.cbData);
    }
    if (outBlob.pbData) {
        SecureZeroMemory(outBlob.pbData, outBlob.cbData);
        LocalFree(outBlob.pbData);
    }
    return plain;
}

} // namespace tao::sec
