#include "json_value.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cerrno>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace tao::json {

namespace {

constexpr int kMaxDepth = 64;
constexpr LONGLONG kMaxJsonBytes = 4LL * 1024LL * 1024LL;

bool EqualsAsciiIgnoreCase(const char* a, const char* b) noexcept {
    while (*a && *b) {
        char ca = *a;
        char cb = *b;
        if (ca >= 'A' && ca <= 'Z') ca = static_cast<char>(ca + ('a' - 'A'));
        if (cb >= 'A' && cb <= 'Z') cb = static_cast<char>(cb + ('a' - 'A'));
        if (ca != cb) return false;
        ++a;
        ++b;
    }
    return *a == '\0' && *b == '\0';
}

bool HexVal(char ch, uint32_t* out) noexcept {
    if (ch >= '0' && ch <= '9') { *out = static_cast<uint32_t>(ch - '0'); return true; }
    if (ch >= 'a' && ch <= 'f') { *out = static_cast<uint32_t>(ch - 'a' + 10); return true; }
    if (ch >= 'A' && ch <= 'F') { *out = static_cast<uint32_t>(ch - 'A' + 10); return true; }
    return false;
}

bool ParseHex4(const char* p, uint32_t* out) noexcept {
    uint32_t d0 = 0, d1 = 0, d2 = 0, d3 = 0;
    if (!HexVal(p[0], &d0) || !HexVal(p[1], &d1) || !HexVal(p[2], &d2) || !HexVal(p[3], &d3)) {
        return false;
    }
    *out = (d0 << 12) | (d1 << 8) | (d2 << 4) | d3;
    return true;
}

void AppendUtf8Codepoint(std::string& dst, uint32_t cp) {
    if (cp <= 0x7F) {
        dst.push_back(static_cast<char>(cp));
    } else if (cp <= 0x7FF) {
        dst.push_back(static_cast<char>(0xC0 | (cp >> 6)));
        dst.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
    } else if (cp <= 0xFFFF) {
        dst.push_back(static_cast<char>(0xE0 | (cp >> 12)));
        dst.push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F)));
        dst.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
    } else if (cp <= 0x10FFFF) {
        dst.push_back(static_cast<char>(0xF0 | (cp >> 18)));
        dst.push_back(static_cast<char>(0x80 | ((cp >> 12) & 0x3F)));
        dst.push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F)));
        dst.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
    }
}

struct Parser {
    const char* cur;
    const char* end;

    void SkipWs() noexcept {
        while (cur < end && (*cur == ' ' || *cur == '\t' || *cur == '\r' || *cur == '\n')) {
            ++cur;
        }
    }

    bool ParseValue(JsonValue* out, int depth) noexcept {
        if (depth > kMaxDepth) return false;
        SkipWs();
        if (cur >= end) return false;
        char ch = *cur;
        if (ch == 'n') return ParseLiteral("null", JsonValue::MakeNull(), out);
        if (ch == 't') return ParseLiteral("true", JsonValue::MakeBool(true), out);
        if (ch == 'f') return ParseLiteral("false", JsonValue::MakeBool(false), out);
        if (ch == '"') {
            std::string s;
            if (!ParseString(&s)) return false;
            out->type = Type::String;
            out->strVal = std::move(s);
            return true;
        }
        if (ch == '{') return ParseObject(out, depth);
        if (ch == '[') return ParseArray(out, depth);
        if (ch == '-' || (ch >= '0' && ch <= '9')) return ParseNumber(out);
        return false;
    }

    bool ParseLiteral(const char* lit, JsonValue val, JsonValue* out) noexcept {
        size_t n = std::strlen(lit);
        if (static_cast<size_t>(end - cur) < n || std::strncmp(cur, lit, n) != 0) return false;
        cur += n;
        *out = std::move(val);
        return true;
    }

    bool ParseString(std::string* out) noexcept {
        if (cur >= end || *cur != '"') return false;
        ++cur;
        out->clear();
        while (cur < end) {
            unsigned char c = static_cast<unsigned char>(*cur++);
            if (c == '"') return true;
            if (c < 0x20) return false; // unescaped control char invalid per RFC 8259
            if (c != '\\') {
                out->push_back(static_cast<char>(c));
                continue;
            }
            if (cur >= end) return false;
            char esc = *cur++;
            switch (esc) {
            case '"': out->push_back('"'); break;
            case '\\': out->push_back('\\'); break;
            case '/': out->push_back('/'); break;
            case 'b': out->push_back('\b'); break;
            case 'f': out->push_back('\f'); break;
            case 'n': out->push_back('\n'); break;
            case 'r': out->push_back('\r'); break;
            case 't': out->push_back('\t'); break;
            case 'u': {
                if (end - cur < 4) return false;
                uint32_t cp = 0;
                if (!ParseHex4(cur, &cp)) return false;
                cur += 4;
                if (cp >= 0xD800 && cp <= 0xDBFF) {
                    if (end - cur < 6 || cur[0] != '\\' || cur[1] != 'u') return false;
                    uint32_t low = 0;
                    if (!ParseHex4(cur + 2, &low) || low < 0xDC00 || low > 0xDFFF) return false;
                    cur += 6;
                    cp = 0x10000u + (((cp - 0xD800u) << 10) | (low - 0xDC00u));
                } else if (cp >= 0xDC00 && cp <= 0xDFFF) {
                    return false;
                }
                AppendUtf8Codepoint(*out, cp);
                break;
            }
            default:
                return false;
            }
        }
        return false;
    }

    bool ParseNumber(JsonValue* out) noexcept {
        const char* start = cur;
        if (*cur == '-') ++cur;
        if (cur >= end) return false;
        if (*cur == '0') {
            ++cur;
            if (cur < end && *cur >= '0' && *cur <= '9') return false; // leading zero forbidden
        } else if (*cur >= '1' && *cur <= '9') {
            while (cur < end && *cur >= '0' && *cur <= '9') ++cur;
        } else {
            return false;
        }
        bool isFloat = false;
        if (cur < end && *cur == '.') {
            isFloat = true;
            ++cur;
            if (cur >= end || *cur < '0' || *cur > '9') return false;
            while (cur < end && *cur >= '0' && *cur <= '9') ++cur;
        }
        if (cur < end && (*cur == 'e' || *cur == 'E')) {
            isFloat = true;
            ++cur;
            if (cur < end && (*cur == '+' || *cur == '-')) ++cur;
            if (cur >= end || *cur < '0' || *cur > '9') return false;
            while (cur < end && *cur >= '0' && *cur <= '9') ++cur;
        }
        std::string numStr(start, static_cast<size_t>(cur - start));
        if (!isFloat) {
            char* ep = nullptr;
            long long iv = std::strtoll(numStr.c_str(), &ep, 10);
            if (ep == numStr.c_str() + numStr.size() && errno != ERANGE) {
                *out = JsonValue::MakeInt(static_cast<int64_t>(iv));
                return true;
            }
        }
        char* ep = nullptr;
        double dv = std::strtod(numStr.c_str(), &ep);
        if (ep != numStr.c_str() + numStr.size() || !std::isfinite(dv)) return false;
        *out = JsonValue::MakeNumber(dv);
        return true;
    }

    bool ParseArray(JsonValue* out, int depth) noexcept {
        ++cur; // '['
        *out = JsonValue::MakeArray();
        SkipWs();
        if (cur < end && *cur == ']') { ++cur; return true; }
        while (cur < end) {
            JsonValue elem;
            if (!ParseValue(&elem, depth + 1)) return false;
            out->arrVal.push_back(std::move(elem));
            SkipWs();
            if (cur >= end) return false;
            if (*cur == ']') { ++cur; return true; }
            if (*cur != ',') return false;
            ++cur;
        }
        return false;
    }

    bool ParseObject(JsonValue* out, int depth) noexcept {
        ++cur; // '{'
        *out = JsonValue::MakeObject();
        SkipWs();
        if (cur < end && *cur == '}') { ++cur; return true; }
        while (cur < end) {
            SkipWs();
            std::string key;
            if (!ParseString(&key)) return false;
            SkipWs();
            if (cur >= end || *cur != ':') return false;
            ++cur;
            JsonValue val;
            if (!ParseValue(&val, depth + 1)) return false;
            out->Set(key.c_str(), std::move(val));
            SkipWs();
            if (cur >= end) return false;
            if (*cur == '}') { ++cur; return true; }
            if (*cur != ',') return false;
            ++cur;
        }
        return false;
    }
};

void AppendEscapedString(std::string& dst, const std::string& s) {
    dst.push_back('"');
    for (unsigned char c : s) {
        switch (c) {
        case '"': dst.append("\\\""); break;
        case '\\': dst.append("\\\\"); break;
        case '\b': dst.append("\\b"); break;
        case '\f': dst.append("\\f"); break;
        case '\n': dst.append("\\n"); break;
        case '\r': dst.append("\\r"); break;
        case '\t': dst.append("\\t"); break;
        default:
            if (c < 0x20) {
                char buf[8];
                std::snprintf(buf, sizeof(buf), "\\u%04x", c);
                dst.append(buf);
            } else {
                dst.push_back(static_cast<char>(c));
            }
            break;
        }
    }
    dst.push_back('"');
}

void SerializeRec(std::string& dst, const JsonValue& val, int indentSpaces, int level) {
    auto appendIndent = [&](int lvl) {
        if (indentSpaces > 0) {
            dst.append(static_cast<size_t>(lvl * indentSpaces), ' ');
        }
    };

    switch (val.type) {
    case Type::Null:
        dst.append("null");
        break;
    case Type::Bool:
        dst.append(val.boolVal ? "true" : "false");
        break;
    case Type::Number: {
        char buf[64];
        if (val.isInt) {
            std::snprintf(buf, sizeof(buf), "%lld", static_cast<long long>(val.intVal));
        } else if (std::isfinite(val.numVal)) {
            std::snprintf(buf, sizeof(buf), "%.15g", val.numVal);
        } else {
            std::snprintf(buf, sizeof(buf), "0");
        }
        dst.append(buf);
        break;
    }
    case Type::String:
        AppendEscapedString(dst, val.strVal);
        break;
    case Type::Array:
        if (val.arrVal.empty()) {
            dst.append("[]");
            break;
        }
        dst.push_back('[');
        if (indentSpaces > 0) dst.push_back('\n');
        for (size_t i = 0; i < val.arrVal.size(); ++i) {
            appendIndent(level + 1);
            SerializeRec(dst, val.arrVal[i], indentSpaces, level + 1);
            if (i + 1 < val.arrVal.size()) dst.push_back(',');
            if (indentSpaces > 0) dst.push_back('\n');
        }
        appendIndent(level);
        dst.push_back(']');
        break;
    case Type::Object:
        if (val.objVal.empty()) {
            dst.append("{}");
            break;
        }
        dst.push_back('{');
        if (indentSpaces > 0) dst.push_back('\n');
        for (size_t i = 0; i < val.objVal.size(); ++i) {
            appendIndent(level + 1);
            AppendEscapedString(dst, val.objVal[i].first);
            dst.append(indentSpaces > 0 ? ": " : ":");
            SerializeRec(dst, val.objVal[i].second, indentSpaces, level + 1);
            if (i + 1 < val.objVal.size()) dst.push_back(',');
            if (indentSpaces > 0) dst.push_back('\n');
        }
        appendIndent(level);
        dst.push_back('}');
        break;
    }
}

} // namespace

JsonValue* JsonValue::Find(const char* key) noexcept {
    if (type != Type::Object || !key) return nullptr;
    for (auto& kv : objVal) {
        if (kv.first == key) return &kv.second;
    }
    for (auto& kv : objVal) {
        if (EqualsAsciiIgnoreCase(kv.first.c_str(), key)) return &kv.second;
    }
    return nullptr;
}

const JsonValue* JsonValue::Find(const char* key) const noexcept {
    if (type != Type::Object || !key) return nullptr;
    for (const auto& kv : objVal) {
        if (kv.first == key) return &kv.second;
    }
    for (const auto& kv : objVal) {
        if (EqualsAsciiIgnoreCase(kv.first.c_str(), key)) return &kv.second;
    }
    return nullptr;
}

JsonValue& JsonValue::Set(const char* key, JsonValue val) {
    if (type != Type::Object) {
        *this = MakeObject();
    }
    if (!key) key = "";
    for (auto& kv : objVal) {
        if (kv.first == key) {
            kv.second = std::move(val);
            return kv.second;
        }
    }
    for (auto& kv : objVal) {
        if (EqualsAsciiIgnoreCase(kv.first.c_str(), key)) {
            kv.second = std::move(val);
            return kv.second;
        }
    }
    objVal.emplace_back(std::string(key), std::move(val));
    return objVal.back().second;
}

JsonValue& JsonValue::EnsureObject(const char* key) {
    if (type != Type::Object) {
        *this = MakeObject();
    }
    JsonValue* existing = Find(key);
    if (existing) {
        if (existing->type != Type::Object) *existing = MakeObject();
        return *existing;
    }
    return Set(key, MakeObject());
}

bool JsonValue::TryGetBool(bool* out) const noexcept {
    if (!out || type != Type::Bool) return false;
    *out = boolVal;
    return true;
}

bool JsonValue::TryGetInt(int* out) const noexcept {
    if (!out || type != Type::Number) return false;
    *out = isInt ? static_cast<int>(intVal) : static_cast<int>(std::llround(numVal));
    return true;
}

bool JsonValue::TryGetInt64(int64_t* out) const noexcept {
    if (!out || type != Type::Number) return false;
    *out = isInt ? intVal : static_cast<int64_t>(std::llround(numVal));
    return true;
}

bool JsonValue::TryGetDouble(double* out) const noexcept {
    if (!out || type != Type::Number) return false;
    *out = numVal;
    return std::isfinite(numVal);
}

bool JsonValue::TryGetUtf8(std::string* out) const {
    if (!out || type != Type::String) return false;
    *out = strVal;
    return true;
}

bool JsonValue::TryGetWide(wchar_t* outBuf, size_t cchBuf) const noexcept {
    if (!outBuf || cchBuf == 0 || type != Type::String) return false;
    return Utf8ToWide(strVal.c_str(), strVal.size(), outBuf, cchBuf);
}

JsonValue JsonValue::FromWide(const wchar_t* ws) {
    std::string u8;
    if (ws && *ws && WideToUtf8(ws, &u8)) {
        return MakeString(u8);
    }
    return MakeString("");
}

bool JsonValue::Parse(const char* data, size_t len, JsonValue* out) noexcept {
    if (!data || !out || len == 0) return false;
    // Strip UTF-8 BOM if present
    if (len >= 3 &&
        static_cast<unsigned char>(data[0]) == 0xEF &&
        static_cast<unsigned char>(data[1]) == 0xBB &&
        static_cast<unsigned char>(data[2]) == 0xBF) {
        data += 3;
        len -= 3;
    }
    Parser p{ data, data + len };
    JsonValue root;
    if (!p.ParseValue(&root, 0)) return false;
    p.SkipWs();
    if (p.cur != p.end) return false;
    *out = std::move(root);
    return true;
}

std::string JsonValue::SerializePretty(int indentSpaces) const {
    std::string dst;
    dst.reserve(256);
    SerializeRec(dst, *this, indentSpaces, 0);
    if (indentSpaces > 0) dst.push_back('\n');
    return dst;
}

bool WideToUtf8(const wchar_t* ws, std::string* out) noexcept {
    if (!out) return false;
    out->clear();
    if (!ws || !*ws) return true;
    int req = WideCharToMultiByte(CP_UTF8, 0, ws, -1, nullptr, 0, nullptr, nullptr);
    if (req <= 1) return req == 1;
    out->resize(static_cast<size_t>(req - 1));
    int written = WideCharToMultiByte(CP_UTF8, 0, ws, -1, out->data(), req, nullptr, nullptr);
    return written > 0;
}

bool Utf8ToWide(const char* utf8, size_t utf8Len, wchar_t* outBuf, size_t cchBuf) noexcept {
    if (!outBuf || cchBuf == 0) return false;
    if (!utf8 || utf8Len == 0) {
        outBuf[0] = L'\0';
        return true;
    }
    int n = MultiByteToWideChar(CP_UTF8, 0, utf8, static_cast<int>(utf8Len),
                                outBuf, static_cast<int>(cchBuf - 1));
    if (n <= 0) {
        outBuf[0] = L'\0';
        return false;
    }
    outBuf[n] = L'\0';
    return true;
}

bool ReadJsonFile(const wchar_t* path, JsonValue* out, bool* outNotFound) noexcept {
    if (outNotFound) *outNotFound = false;
    if (!path || !out) return false;
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        if (outNotFound && (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)) {
            *outNotFound = true;
        }
        return false;
    }
    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart <= 0 || sz.QuadPart >= kMaxJsonBytes) {
        CloseHandle(h);
        return false;
    }
    size_t bytes = static_cast<size_t>(sz.QuadPart);
    std::string raw(bytes, '\0');
    DWORD total = 0;
    while (total < bytes) {
        DWORD chunk = 0;
        if (!ReadFile(h, raw.data() + total, static_cast<DWORD>(bytes - total), &chunk, nullptr) || chunk == 0) {
            break;
        }
        total += chunk;
    }
    CloseHandle(h);
    if (total != bytes) return false;
    return JsonValue::Parse(raw.data(), raw.size(), out);
}

bool WriteJsonFileAtomic(const wchar_t* path, const JsonValue& doc, int indentSpaces) noexcept {
    if (!path) return false;
    std::string text = doc.SerializePretty(indentSpaces);
    if (text.empty()) return false;

    wchar_t tmpPath[MAX_PATH];
    std::swprintf(tmpPath, MAX_PATH, L"%s.tmp", path);
    HANDLE h = CreateFileW(tmpPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD written = 0;
    BOOL ok = WriteFile(h, text.data(), static_cast<DWORD>(text.size()), &written, nullptr);
    if (ok) FlushFileBuffers(h);
    CloseHandle(h);
    if (!ok || written != text.size()) {
        DeleteFileW(tmpPath);
        return false;
    }
    if (!MoveFileExW(tmpPath, path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
        DeleteFileW(tmpPath);
        return false;
    }
    return true;
}

} // namespace tao::json
