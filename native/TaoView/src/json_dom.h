#pragma once
#include <cstddef>
#include <cstdint>

namespace tao::json {

enum class JsonType {
    Null,
    Bool,
    Number,
    String,
    Array,
    Object
};

struct JsonValue;

struct JsonMember {
    char* key = nullptr;
    size_t keyLen = 0;
    JsonValue* value = nullptr;
};

struct JsonValue {
    JsonType type = JsonType::Null;
    bool boolVal = false;
    char* strVal = nullptr;
    size_t strLen = 0;
    JsonValue* items = nullptr;
    size_t itemCount = 0;
    size_t itemCap = 0;
    JsonMember* members = nullptr;
    size_t memberCount = 0;
    size_t memberCap = 0;

    JsonValue() noexcept = default;
    ~JsonValue() noexcept { Reset(); }
    JsonValue(const JsonValue&) = delete;
    JsonValue& operator=(const JsonValue&) = delete;
    JsonValue(JsonValue&& other) noexcept;
    JsonValue& operator=(JsonValue&& other) noexcept;

    void Reset() noexcept;
    void SetObject() noexcept;
    void SetArray() noexcept;

    static bool ParseUtf8(const char* data, size_t len, JsonValue* outRoot) noexcept;
    bool SerializeUtf8(char** outBuf, size_t* outLen) const noexcept;

    const JsonValue* Find(const char* key, bool caseInsensitive = true) const noexcept;
    JsonValue* FindMut(const char* key, bool caseInsensitive = true) noexcept;
    JsonValue* EnsureMember(const char* key, bool caseInsensitive = true) noexcept;
    JsonValue* EnsureObject(const char* key, bool caseInsensitive = true) noexcept;

    bool SetBool(const char* key, bool v, bool caseInsensitive = true) noexcept;
    bool SetInt64(const char* key, long long v, bool caseInsensitive = true) noexcept;
    bool SetDouble(const char* key, double v, int decimals = 2, bool caseInsensitive = true) noexcept;
    bool SetStringUtf8(const char* key, const char* s, bool caseInsensitive = true) noexcept;
    bool SetWString(const char* key, const wchar_t* ws, bool caseInsensitive = true) noexcept;
    bool SetNull(const char* key, bool caseInsensitive = true) noexcept;

    bool GetBool(bool* out) const noexcept;
    bool GetInt64(long long* out) const noexcept;
    bool GetInt(int* out) const noexcept;
    bool GetDouble(double* out) const noexcept;
    bool GetUtf8(char* out, size_t cap) const noexcept;
    bool GetWString(wchar_t* out, size_t cap) const noexcept;
};

} // namespace tao::json
