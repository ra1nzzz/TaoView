#include "json_dom.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace tao::json {

namespace {

void* AllocBytes(size_t bytes) noexcept {
    return HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, bytes > 0 ? bytes : 1);
}

void* ReallocBytes(void* ptr, size_t bytes) noexcept {
    if (!ptr) return AllocBytes(bytes);
    return HeapReAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, ptr, bytes > 0 ? bytes : 1);
}

void FreeBytes(void* ptr) noexcept {
    if (ptr) HeapFree(GetProcessHeap(), 0, ptr);
}

char* DupStr(const char* s, size_t len) noexcept {
    char* p = static_cast<char*>(AllocBytes(len + 1));
    if (!p) return nullptr;
    if (len > 0 && s) std::memcpy(p, s, len);
    p[len] = '\0';
    return p;
}

bool KeyEquals(const char* a, size_t aLen, const char* b, size_t bLen, bool caseInsensitive) noexcept {
    if (aLen != bLen) return false;
    if (aLen == 0) return true;
    if (!caseInsensitive) return std::memcmp(a, b, aLen) == 0;
    return _strnicmp(a, b, aLen) == 0;
}

struct DynBuf {
    char* data = nullptr;
    size_t len = 0;
    size_t cap = 0;

    ~DynBuf() noexcept { FreeBytes(data); }

    bool Reserve(size_t need) noexcept {
        if (need <= cap) return true;
        size_t next = cap ? cap * 2 : 256;
        while (next < need) {
            if (next > (1ULL << 30)) return false;
            next *= 2;
        }
        char* grown = static_cast<char*>(ReallocBytes(data, next));
        if (!grown) return false;
        data = grown;
        cap = next;
        return true;
    }

    bool Append(const char* s, size_t n) noexcept {
        if (n == 0) return true;
        if (!Reserve(len + n + 1)) return false;
        std::memcpy(data + len, s, n);
        len += n;
        data[len] = '\0';
        return true;
    }

    bool AppendChar(char c) noexcept {
        if (!Reserve(len + 2)) return false;
        data[len++] = c;
        data[len] = '\0';
        return true;
    }

    bool AppendCStr(const char* s) noexcept {
        return s ? Append(s, std::strlen(s)) : true;
    }

    char* Detach(size_t* outLen) noexcept {
        if (!data) {
            data = static_cast<char*>(AllocBytes(1));
            if (!data) return nullptr;
            data[0] = '\0';
            len = 0;
        }
        if (outLen) *outLen = len;
        char* res = data;
        data = nullptr;
        len = 0;
        cap = 0;
        return res;
    }
};

bool AppendUtf8CodePoint(DynBuf& buf, uint32_t cp) noexcept {
    if (cp <= 0x7Fu) {
        return buf.AppendChar(static_cast<char>(cp));
    }
    if (cp <= 0x7FFu) {
        char seq[2] = {
            static_cast<char>(0xC0u | (cp >> 6)),
            static_cast<char>(0x80u | (cp & 0x3Fu))
        };
        return buf.Append(seq, 2);
    }
    if (cp <= 0xFFFFu) {
        char seq[3] = {
            static_cast<char>(0xE0u | (cp >> 12)),
            static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)),
            static_cast<char>(0x80u | (cp & 0x3Fu))
        };
        return buf.Append(seq, 3);
    }
    if (cp <= 0x10FFFFu) {
        char seq[4] = {
            static_cast<char>(0xF0u | (cp >> 18)),
            static_cast<char>(0x80u | ((cp >> 12) & 0x3Fu)),
            static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)),
            static_cast<char>(0x80u | (cp & 0x3Fu))
        };
        return buf.Append(seq, 4);
    }
    return false;
}

int HexDigit(char c) noexcept {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return 10 + (c - 'a');
    if (c >= 'A' && c <= 'F') return 10 + (c - 'A');
    return -1;
}

bool ParseHex4(const char* p, uint32_t* out) noexcept {
    uint32_t v = 0;
    for (int i = 0; i < 4; ++i) {
        int d = HexDigit(p[i]);
        if (d < 0) return false;
        v = (v << 4) | static_cast<uint32_t>(d);
    }
    *out = v;
    return true;
}

struct Parser {
    const char* cur = nullptr;
    const char* end = nullptr;
    int depth = 0;

    void SkipWs() noexcept {
        while (cur < end) {
            char c = *cur;
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') {
                ++cur;
            } else {
                break;
            }
        }
    }

    bool ParseStringRaw(char** outStr, size_t* outLen) noexcept {
        if (cur >= end || *cur != '"') return false;
        ++cur;
        DynBuf buf;
        while (cur < end) {
            unsigned char uc = static_cast<unsigned char>(*cur++);
            if (uc == '"') {
                *outStr = buf.Detach(outLen);
                return *outStr != nullptr;
            }
            if (uc < 0x20u) return false;
            if (uc == '\\') {
                if (cur >= end) return false;
                char esc = *cur++;
                switch (esc) {
                case '"':  if (!buf.AppendChar('"')) return false; break;
                case '\\': if (!buf.AppendChar('\\')) return false; break;
                case '/':  if (!buf.AppendChar('/')) return false; break;
                case 'b':  if (!buf.AppendChar('\b')) return false; break;
                case 'f':  if (!buf.AppendChar('\f')) return false; break;
                case 'n':  if (!buf.AppendChar('\n')) return false; break;
                case 'r':  if (!buf.AppendChar('\r')) return false; break;
                case 't':  if (!buf.AppendChar('\t')) return false; break;
                case 'u': {
                    if (end - cur < 4) return false;
                    uint32_t cp = 0;
                    if (!ParseHex4(cur, &cp)) return false;
                    cur += 4;
                    if (cp >= 0xD800u && cp <= 0xDBFFu) {
                        if (end - cur >= 6 && cur[0] == '\\' && cur[1] == 'u') {
                            uint32_t lo = 0;
                            if (ParseHex4(cur + 2, &lo) && lo >= 0xDC00u && lo <= 0xDFFFu) {
                                cur += 6;
                                cp = 0x10000u + (((cp - 0xD800u) << 10) | (lo - 0xDC00u));
                            } else {
                                cp = 0xFFFDu;
                            }
                        } else {
                            cp = 0xFFFDu;
                        }
                    } else if (cp >= 0xDC00u && cp <= 0xDFFFu) {
                        cp = 0xFFFDu;
                    }
                    if (!AppendUtf8CodePoint(buf, cp)) return false;
                    break;
                }
                default:
                    return false;
                }
            } else {
                if (!buf.AppendChar(static_cast<char>(uc))) return false;
            }
        }
        return false;
    }

    bool ParseNumber(JsonValue* out) noexcept {
        const char* start = cur;
        if (cur < end && *cur == '-') ++cur;
        if (cur >= end) return false;
        if (*cur == '0') {
            ++cur;
        } else if (*cur >= '1' && *cur <= '9') {
            while (cur < end && *cur >= '0' && *cur <= '9') ++cur;
        } else {
            return false;
        }
        if (cur < end && *cur == '.') {
            ++cur;
            if (cur >= end || *cur < '0' || *cur > '9') return false;
            while (cur < end && *cur >= '0' && *cur <= '9') ++cur;
        }
        if (cur < end && (*cur == 'e' || *cur == 'E')) {
            ++cur;
            if (cur < end && (*cur == '+' || *cur == '-')) ++cur;
            if (cur >= end || *cur < '0' || *cur > '9') return false;
            while (cur < end && *cur >= '0' && *cur <= '9') ++cur;
        }
        size_t len = static_cast<size_t>(cur - start);
        out->type = JsonType::Number;
        out->strVal = DupStr(start, len);
        out->strLen = len;
        return out->strVal != nullptr;
    }

    bool ParseValue(JsonValue* out) noexcept {
        if (depth >= 128) return false;
        SkipWs();
        if (cur >= end) return false;
        char c = *cur;
        if (c == '"') {
            out->type = JsonType::String;
            return ParseStringRaw(&out->strVal, &out->strLen);
        }
        if (c == '{') return ParseObject(out);
        if (c == '[') return ParseArray(out);
        if (c == 't') {
            if (end - cur < 4 || std::memcmp(cur, "true", 4) != 0) return false;
            cur += 4;
            out->type = JsonType::Bool;
            out->boolVal = true;
            return true;
        }
        if (c == 'f') {
            if (end - cur < 5 || std::memcmp(cur, "false", 5) != 0) return false;
            cur += 5;
            out->type = JsonType::Bool;
            out->boolVal = false;
            return true;
        }
        if (c == 'n') {
            if (end - cur < 4 || std::memcmp(cur, "null", 4) != 0) return false;
            cur += 4;
            out->type = JsonType::Null;
            return true;
        }
        if (c == '-' || (c >= '0' && c <= '9')) {
            return ParseNumber(out);
        }
        return false;
    }

    bool ParseArray(JsonValue* out) noexcept {
        ++cur; // '['
        ++depth;
        out->SetArray();
        SkipWs();
        if (cur < end && *cur == ']') {
            ++cur;
            --depth;
            return true;
        }
        while (cur < end) {
            if (out->itemCount == out->itemCap) {
                size_t nextCap = out->itemCap ? out->itemCap * 2 : 8;
                auto* grown = static_cast<JsonValue*>(ReallocBytes(out->items, nextCap * sizeof(JsonValue)));
                if (!grown) { --depth; return false; }
                out->items = grown;
                out->itemCap = nextCap;
            }
            JsonValue* slot = &out->items[out->itemCount];
            *slot = JsonValue{};
            out->itemCount++;
            if (!ParseValue(slot)) { --depth; return false; }
            SkipWs();
            if (cur >= end) { --depth; return false; }
            if (*cur == ',') {
                ++cur;
                continue;
            }
            if (*cur == ']') {
                ++cur;
                --depth;
                return true;
            }
            --depth;
            return false;
        }
        --depth;
        return false;
    }

    bool ParseObject(JsonValue* out) noexcept {
        ++cur; // '{'
        ++depth;
        out->SetObject();
        SkipWs();
        if (cur < end && *cur == '}') {
            ++cur;
            --depth;
            return true;
        }
        while (cur < end) {
            SkipWs();
            char* key = nullptr;
            size_t keyLen = 0;
            if (!ParseStringRaw(&key, &keyLen)) { --depth; return false; }
            SkipWs();
            if (cur >= end || *cur != ':') {
                FreeBytes(key);
                --depth;
                return false;
            }
            ++cur;
            JsonValue* val = static_cast<JsonValue*>(AllocBytes(sizeof(JsonValue)));
            if (!val) {
                FreeBytes(key);
                --depth;
                return false;
            }
            *val = JsonValue{};
            if (!ParseValue(val)) {
                FreeBytes(key);
                val->Reset();
                FreeBytes(val);
                --depth;
                return false;
            }
            if (out->memberCount == out->memberCap) {
                size_t nextCap = out->memberCap ? out->memberCap * 2 : 8;
                auto* grown = static_cast<JsonMember*>(ReallocBytes(out->members, nextCap * sizeof(JsonMember)));
                if (!grown) {
                    FreeBytes(key);
                    val->Reset();
                    FreeBytes(val);
                    --depth;
                    return false;
                }
                out->members = grown;
                out->memberCap = nextCap;
            }
            out->members[out->memberCount++] = JsonMember{ key, keyLen, val };
            SkipWs();
            if (cur >= end) { --depth; return false; }
            if (*cur == ',') {
                ++cur;
                continue;
            }
            if (*cur == '}') {
                ++cur;
                --depth;
                return true;
            }
            --depth;
            return false;
        }
        --depth;
        return false;
    }
};

bool AppendEscapedString(DynBuf& buf, const char* s, size_t len) noexcept {
    if (!buf.AppendChar('"')) return false;
    for (size_t i = 0; i < len; ++i) {
        unsigned char c = static_cast<unsigned char>(s[i]);
        switch (c) {
        case '"':  if (!buf.AppendCStr("\\\"")) return false; break;
        case '\\': if (!buf.AppendCStr("\\\\")) return false; break;
        case '\b': if (!buf.AppendCStr("\\b")) return false; break;
        case '\f': if (!buf.AppendCStr("\\f")) return false; break;
        case '\n': if (!buf.AppendCStr("\\n")) return false; break;
        case '\r': if (!buf.AppendCStr("\\r")) return false; break;
        case '\t': if (!buf.AppendCStr("\\t")) return false; break;
        default:
            if (c < 0x20u) {
                char hex[7];
                std::snprintf(hex, sizeof(hex), "\\u%04x", static_cast<unsigned>(c));
                if (!buf.Append(hex, 6)) return false;
            } else {
                if (!buf.AppendChar(static_cast<char>(c))) return false;
            }
            break;
        }
    }
    return buf.AppendChar('"');
}

bool AppendIndent(DynBuf& buf, int indent) noexcept {
    for (int i = 0; i < indent * 2; ++i) {
        if (!buf.AppendChar(' ')) return false;
    }
    return true;
}

bool SerializeValue(const JsonValue& val, DynBuf& buf, int indent) noexcept {
    switch (val.type) {
    case JsonType::Null:
        return buf.AppendCStr("null");
    case JsonType::Bool:
        return buf.AppendCStr(val.boolVal ? "true" : "false");
    case JsonType::Number:
        return buf.Append(val.strVal ? val.strVal : "0", val.strVal ? val.strLen : 1);
    case JsonType::String:
        return AppendEscapedString(buf, val.strVal ? val.strVal : "", val.strLen);
    case JsonType::Array: {
        if (val.itemCount == 0) return buf.AppendCStr("[]");
        if (!buf.AppendCStr("[\n")) return false;
        for (size_t i = 0; i < val.itemCount; ++i) {
            if (!AppendIndent(buf, indent + 1)) return false;
            if (!SerializeValue(val.items[i], buf, indent + 1)) return false;
            if (i + 1 < val.itemCount) {
                if (!buf.AppendChar(',')) return false;
            }
            if (!buf.AppendChar('\n')) return false;
        }
        if (!AppendIndent(buf, indent)) return false;
        return buf.AppendChar(']');
    }
    case JsonType::Object: {
        if (val.memberCount == 0) return buf.AppendCStr("{}");
        if (!buf.AppendCStr("{\n")) return false;
        for (size_t i = 0; i < val.memberCount; ++i) {
            const auto& m = val.members[i];
            if (!AppendIndent(buf, indent + 1)) return false;
            if (!AppendEscapedString(buf, m.key ? m.key : "", m.keyLen)) return false;
            if (!buf.AppendCStr(": ")) return false;
            if (!m.value || !SerializeValue(*m.value, buf, indent + 1)) return false;
            if (i + 1 < val.memberCount) {
                if (!buf.AppendChar(',')) return false;
            }
            if (!buf.AppendChar('\n')) return false;
        }
        if (!AppendIndent(buf, indent)) return false;
        return buf.AppendChar('}');
    }
    }
    return false;
}

} // namespace

JsonValue::JsonValue(JsonValue&& other) noexcept
    : type(other.type),
      boolVal(other.boolVal),
      strVal(other.strVal),
      strLen(other.strLen),
      items(other.items),
      itemCount(other.itemCount),
      itemCap(other.itemCap),
      members(other.members),
      memberCount(other.memberCount),
      memberCap(other.memberCap) {
    other.type = JsonType::Null;
    other.boolVal = false;
    other.strVal = nullptr;
    other.strLen = 0;
    other.items = nullptr;
    other.itemCount = 0;
    other.itemCap = 0;
    other.members = nullptr;
    other.memberCount = 0;
    other.memberCap = 0;
}

JsonValue& JsonValue::operator=(JsonValue&& other) noexcept {
    if (this == &other) return *this;
    Reset();
    type = other.type;
    boolVal = other.boolVal;
    strVal = other.strVal;
    strLen = other.strLen;
    items = other.items;
    itemCount = other.itemCount;
    itemCap = other.itemCap;
    members = other.members;
    memberCount = other.memberCount;
    memberCap = other.memberCap;
    other.type = JsonType::Null;
    other.boolVal = false;
    other.strVal = nullptr;
    other.strLen = 0;
    other.items = nullptr;
    other.itemCount = 0;
    other.itemCap = 0;
    other.members = nullptr;
    other.memberCount = 0;
    other.memberCap = 0;
    return *this;
}

void JsonValue::Reset() noexcept {
    FreeBytes(strVal);
    strVal = nullptr;
    strLen = 0;
    if (items) {
        for (size_t i = 0; i < itemCount; ++i) {
            items[i].Reset();
        }
        FreeBytes(items);
        items = nullptr;
        itemCount = 0;
        itemCap = 0;
    }
    if (members) {
        for (size_t i = 0; i < memberCount; ++i) {
            FreeBytes(members[i].key);
            if (members[i].value) {
                members[i].value->Reset();
                FreeBytes(members[i].value);
            }
        }
        FreeBytes(members);
        members = nullptr;
        memberCount = 0;
        memberCap = 0;
    }
    type = JsonType::Null;
    boolVal = false;
}

void JsonValue::SetObject() noexcept {
    Reset();
    type = JsonType::Object;
}

void JsonValue::SetArray() noexcept {
    Reset();
    type = JsonType::Array;
}

bool JsonValue::ParseUtf8(const char* data, size_t len, JsonValue* outRoot) noexcept {
    if (!data || !outRoot) return false;
    outRoot->Reset();
    // Skip UTF-8 BOM if present
    if (len >= 3 && static_cast<unsigned char>(data[0]) == 0xEF &&
        static_cast<unsigned char>(data[1]) == 0xBB &&
        static_cast<unsigned char>(data[2]) == 0xBF) {
        data += 3;
        len -= 3;
    }
    Parser p{ data, data + len, 0 };
    if (!p.ParseValue(outRoot)) {
        outRoot->Reset();
        return false;
    }
    p.SkipWs();
    if (p.cur != p.end) {
        outRoot->Reset();
        return false;
    }
    return true;
}

bool JsonValue::SerializeUtf8(char** outBuf, size_t* outLen) const noexcept {
    if (!outBuf) return false;
    *outBuf = nullptr;
    if (outLen) *outLen = 0;
    DynBuf buf;
    if (!SerializeValue(*this, buf, 0) || !buf.AppendChar('\n')) return false;
    *outBuf = buf.Detach(outLen);
    return *outBuf != nullptr;
}

const JsonValue* JsonValue::Find(const char* key, bool caseInsensitive) const noexcept {
    if (type != JsonType::Object || !key) return nullptr;
    size_t kLen = std::strlen(key);
    for (size_t i = 0; i < memberCount; ++i) {
        if (KeyEquals(members[i].key, members[i].keyLen, key, kLen, caseInsensitive)) {
            return members[i].value;
        }
    }
    return nullptr;
}

JsonValue* JsonValue::FindMut(const char* key, bool caseInsensitive) noexcept {
    if (type != JsonType::Object || !key) return nullptr;
    size_t kLen = std::strlen(key);
    for (size_t i = 0; i < memberCount; ++i) {
        if (KeyEquals(members[i].key, members[i].keyLen, key, kLen, caseInsensitive)) {
            return members[i].value;
        }
    }
    return nullptr;
}

JsonValue* JsonValue::EnsureMember(const char* key, bool caseInsensitive) noexcept {
    if (!key) return nullptr;
    if (type != JsonType::Object) SetObject();
    if (JsonValue* existing = FindMut(key, caseInsensitive)) return existing;
    if (memberCount == memberCap) {
        size_t nextCap = memberCap ? memberCap * 2 : 8;
        auto* grown = static_cast<JsonMember*>(ReallocBytes(members, nextCap * sizeof(JsonMember)));
        if (!grown) return nullptr;
        members = grown;
        memberCap = nextCap;
    }
    size_t kLen = std::strlen(key);
    char* kCopy = DupStr(key, kLen);
    JsonValue* val = static_cast<JsonValue*>(AllocBytes(sizeof(JsonValue)));
    if (!kCopy || !val) {
        FreeBytes(kCopy);
        FreeBytes(val);
        return nullptr;
    }
    *val = JsonValue{};
    members[memberCount++] = JsonMember{ kCopy, kLen, val };
    return val;
}

JsonValue* JsonValue::EnsureObject(const char* key, bool caseInsensitive) noexcept {
    JsonValue* m = EnsureMember(key, caseInsensitive);
    if (!m) return nullptr;
    if (m->type != JsonType::Object) m->SetObject();
    return m;
}

bool JsonValue::SetBool(const char* key, bool v, bool caseInsensitive) noexcept {
    JsonValue* m = EnsureMember(key, caseInsensitive);
    if (!m) return false;
    m->Reset();
    m->type = JsonType::Bool;
    m->boolVal = v;
    return true;
}

bool JsonValue::SetInt64(const char* key, long long v, bool caseInsensitive) noexcept {
    JsonValue* m = EnsureMember(key, caseInsensitive);
    if (!m) return false;
    char buf[32];
    int n = std::snprintf(buf, sizeof(buf), "%lld", v);
    if (n <= 0) return false;
    m->Reset();
    m->type = JsonType::Number;
    m->strVal = DupStr(buf, static_cast<size_t>(n));
    m->strLen = static_cast<size_t>(n);
    return m->strVal != nullptr;
}

bool JsonValue::SetDouble(const char* key, double v, int decimals, bool caseInsensitive) noexcept {
    if (!std::isfinite(v)) return false;
    JsonValue* m = EnsureMember(key, caseInsensitive);
    if (!m) return false;
    char fmt[16];
    std::snprintf(fmt, sizeof(fmt), "%%.%df", decimals);
    char buf[64];
    int n = std::snprintf(buf, sizeof(buf), fmt, v);
    if (n <= 0) return false;
    m->Reset();
    m->type = JsonType::Number;
    m->strVal = DupStr(buf, static_cast<size_t>(n));
    m->strLen = static_cast<size_t>(n);
    return m->strVal != nullptr;
}

bool JsonValue::SetStringUtf8(const char* key, const char* s, bool caseInsensitive) noexcept {
    JsonValue* m = EnsureMember(key, caseInsensitive);
    if (!m) return false;
    size_t len = s ? std::strlen(s) : 0;
    m->Reset();
    m->type = JsonType::String;
    m->strVal = DupStr(s ? s : "", len);
    m->strLen = len;
    return m->strVal != nullptr;
}

bool JsonValue::SetWString(const char* key, const wchar_t* ws, bool caseInsensitive) noexcept {
    if (!ws || !*ws) return SetStringUtf8(key, "", caseInsensitive);
    int needed = WideCharToMultiByte(CP_UTF8, 0, ws, -1, nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return false;
    char* utf8 = static_cast<char*>(AllocBytes(static_cast<size_t>(needed)));
    if (!utf8) return false;
    WideCharToMultiByte(CP_UTF8, 0, ws, -1, utf8, needed, nullptr, nullptr);
    bool ok = SetStringUtf8(key, utf8, caseInsensitive);
    FreeBytes(utf8);
    return ok;
}

bool JsonValue::SetNull(const char* key, bool caseInsensitive) noexcept {
    JsonValue* m = EnsureMember(key, caseInsensitive);
    if (!m) return false;
    m->Reset();
    m->type = JsonType::Null;
    return true;
}

bool JsonValue::GetBool(bool* out) const noexcept {
    if (!out || type != JsonType::Bool) return false;
    *out = boolVal;
    return true;
}

bool JsonValue::GetInt64(long long* out) const noexcept {
    if (!out || type != JsonType::Number || !strVal) return false;
    char* endp = nullptr;
    long long v = _strtoi64(strVal, &endp, 10);
    if (endp == strVal) return false;
    *out = v;
    return true;
}

bool JsonValue::GetInt(int* out) const noexcept {
    long long v = 0;
    if (!GetInt64(&v)) return false;
    *out = static_cast<int>(v);
    return true;
}

bool JsonValue::GetDouble(double* out) const noexcept {
    if (!out || type != JsonType::Number || !strVal) return false;
    char* endp = nullptr;
    double v = std::strtod(strVal, &endp);
    if (endp == strVal) return false;
    *out = v;
    return true;
}

bool JsonValue::GetUtf8(char* out, size_t cap) const noexcept {
    if (!out || cap == 0 || type != JsonType::String || !strVal) return false;
    size_t copyLen = strLen < (cap - 1) ? strLen : (cap - 1);
    if (copyLen > 0) std::memcpy(out, strVal, copyLen);
    out[copyLen] = '\0';
    return true;
}

bool JsonValue::GetWString(wchar_t* out, size_t cap) const noexcept {
    if (!out || cap == 0 || type != JsonType::String) return false;
    if (!strVal || strLen == 0) {
        out[0] = L'\0';
        return true;
    }
    int n = MultiByteToWideChar(CP_UTF8, 0, strVal, static_cast<int>(strLen), out, static_cast<int>(cap - 1));
    if (n <= 0) {
        out[0] = L'\0';
        return false;
    }
    out[n] = L'\0';
    return true;
}

} // namespace tao::json
