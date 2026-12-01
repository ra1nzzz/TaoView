#pragma once
#include <cstddef>
#include <cstdint>
#include <string>
#include <utility>
#include <vector>

namespace tao::json {

enum class Type : uint8_t {
    Null,
    Bool,
    Number,
    String,
    Array,
    Object
};

struct JsonValue {
    using ArrayVec = std::vector<JsonValue>;
    using ObjectVec = std::vector<std::pair<std::string, JsonValue>>;

    Type type = Type::Null;
    bool boolVal = false;
    double numVal = 0.0;
    bool isInt = false;
    int64_t intVal = 0;
    std::string strVal;
    ArrayVec arrVal;
    ObjectVec objVal;

    static JsonValue MakeNull() noexcept { return JsonValue{}; }
    static JsonValue MakeBool(bool v) noexcept { JsonValue j; j.type = Type::Bool; j.boolVal = v; return j; }
    static JsonValue MakeInt(int64_t v) noexcept {
        JsonValue j;
        j.type = Type::Number;
        j.isInt = true;
        j.intVal = v;
        j.numVal = static_cast<double>(v);
        return j;
    }
    static JsonValue MakeNumber(double v) noexcept {
        JsonValue j;
        j.type = Type::Number;
        j.isInt = false;
        j.numVal = v;
        return j;
    }
    static JsonValue MakeString(const char* s) {
        JsonValue j;
        j.type = Type::String;
        j.strVal = s ? s : "";
        return j;
    }
    static JsonValue MakeString(const std::string& s) {
        JsonValue j;
        j.type = Type::String;
        j.strVal = s;
        return j;
    }
    static JsonValue MakeArray() noexcept { JsonValue j; j.type = Type::Array; return j; }
    static JsonValue MakeObject() noexcept { JsonValue j; j.type = Type::Object; return j; }

    bool IsNull() const noexcept { return type == Type::Null; }
    bool IsBool() const noexcept { return type == Type::Bool; }
    bool IsNumber() const noexcept { return type == Type::Number; }
    bool IsString() const noexcept { return type == Type::String; }
    bool IsArray() const noexcept { return type == Type::Array; }
    bool IsObject() const noexcept { return type == Type::Object; }

    // Looks up key in Object (exact match first, then ASCII case-insensitive).
    JsonValue* Find(const char* key) noexcept;
    const JsonValue* Find(const char* key) const noexcept;

    // Inserts or overwrites key on Object, preserving key order. Converts Null to Object if needed.
    JsonValue& Set(const char* key, JsonValue val);
    // Gets or creates a child Object under key.
    JsonValue& EnsureObject(const char* key);

    bool TryGetBool(bool* out) const noexcept;
    bool TryGetInt(int* out) const noexcept;
    bool TryGetInt64(int64_t* out) const noexcept;
    bool TryGetDouble(double* out) const noexcept;
    bool TryGetUtf8(std::string* out) const;
    bool TryGetWide(wchar_t* outBuf, size_t cchBuf) const noexcept;

    static JsonValue FromWide(const wchar_t* ws);

    static bool Parse(const char* data, size_t len, JsonValue* out) noexcept;
    std::string SerializePretty(int indentSpaces = 2) const;
};

// Shared UTF-8 Win32 JSON file helpers (4 MiB size limit, atomic temp+MoveFileExW).
bool ReadJsonFile(const wchar_t* path, JsonValue* out, bool* outNotFound = nullptr) noexcept;
bool WriteJsonFileAtomic(const wchar_t* path, const JsonValue& doc, int indentSpaces = 2) noexcept;

bool WideToUtf8(const wchar_t* ws, std::string* out) noexcept;
bool Utf8ToWide(const char* utf8, size_t utf8Len, wchar_t* outBuf, size_t cchBuf) noexcept;

} // namespace tao::json
