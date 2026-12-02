#include "magic_validator.h"
#include "json_value.h"
#include "updater.h"
#include <bcrypt.h>
#include <cstdio>
#include <cstring>
#include <cctype>
#include <unordered_set>

namespace tao::magic {

namespace {

// Strict raw JSON object duplicate-key detector (because JsonValue::Parse merges keys in-order).
bool HasDuplicateKeysInJson(const std::string& s) noexcept {
    struct Scanner {
        const std::string& s;
        size_t pos = 0;
        int depth = 0;

        void SkipWs() noexcept {
            while (pos < s.size() && (s[pos] == ' ' || s[pos] == '\t' || s[pos] == '\r' || s[pos] == '\n')) ++pos;
        }
        bool ReadStr(std::string* out) noexcept {
            if (pos >= s.size() || s[pos] != '"') return false;
            ++pos;
            out->clear();
            while (pos < s.size()) {
                char c = s[pos++];
                if (c == '"') return true;
                if (c == '\\') {
                    if (pos >= s.size()) return false;
                    out->push_back(s[pos++]);
                } else {
                    out->push_back(c);
                }
            }
            return false;
        }
        bool ScanValue(bool* dup) noexcept {
            if (++depth > 64) return false;
            SkipWs();
            if (pos >= s.size()) { --depth; return false; }
            char c = s[pos];
            if (c == '{') {
                ++pos;
                SkipWs();
                std::unordered_set<std::string> seen;
                if (pos < s.size() && s[pos] == '}') { ++pos; --depth; return true; }
                for (;;) {
                    SkipWs();
                    std::string key;
                    if (!ReadStr(&key)) { --depth; return false; }
                    if (!seen.insert(key).second) { *dup = true; --depth; return true; }
                    SkipWs();
                    if (pos >= s.size() || s[pos] != ':') { --depth; return false; }
                    ++pos;
                    if (!ScanValue(dup)) { --depth; return false; }
                    if (*dup) { --depth; return true; }
                    SkipWs();
                    if (pos < s.size() && s[pos] == ',') { ++pos; continue; }
                    if (pos < s.size() && s[pos] == '}') { ++pos; break; }
                    --depth;
                    return false;
                }
                --depth;
                return true;
            }
            if (c == '[') {
                ++pos;
                SkipWs();
                if (pos < s.size() && s[pos] == ']') { ++pos; --depth; return true; }
                for (;;) {
                    if (!ScanValue(dup)) { --depth; return false; }
                    if (*dup) { --depth; return true; }
                    SkipWs();
                    if (pos < s.size() && s[pos] == ',') { ++pos; continue; }
                    if (pos < s.size() && s[pos] == ']') { ++pos; break; }
                    --depth;
                    return false;
                }
                --depth;
                return true;
            }
            if (c == '"') {
                std::string dummy;
                bool ok = ReadStr(&dummy);
                --depth;
                return ok;
            }
            while (pos < s.size() && s[pos] != ',' && s[pos] != '}' && s[pos] != ']' &&
                   s[pos] != ' ' && s[pos] != '\t' && s[pos] != '\r' && s[pos] != '\n') {
                ++pos;
            }
            --depth;
            return true;
        }
    } sc{ s, 0, 0 };

    if (s.size() >= 3 && static_cast<unsigned char>(s[0]) == 0xEF &&
        static_cast<unsigned char>(s[1]) == 0xBB && static_cast<unsigned char>(s[2]) == 0xBF) {
        sc.pos = 3;
    }
    bool dup = false;
    sc.ScanValue(&dup);
    return dup;
}

bool IsKnownTopLevelKey(const std::string& k) noexcept {
    static constexpr const char* kAllowed[] = {
        "schemaVersion", "id", "title", "icon", "sizePreset", "surface",
        "accentColor", "capabilities", "sources", "state", "root", "refreshSeconds", "description"
    };
    for (const char* a : kAllowed) {
        if (k == a) return true;
    }
    return false;
}

std::string NormalizeIconName(const std::string& raw) noexcept {
    static constexpr const char* kKnownIcons[] = {
        "Sparkles", "timer", "clock", "flame", "check", "rotateccw", "play", "pause",
        "sun", "cloud", "heart", "star", "bell", "calendar", "cpu", "activity",
        "rss", "globe", "zap", "coffee", "music", "book", "code", "terminal", "plus", "minus"
    };
    for (const char* ic : kKnownIcons) {
        if (_stricmp(raw.c_str(), ic) == 0) return ic;
    }
    return "Sparkles";
}

bool ParseProp(const json::JsonValue* v, MagicPropValue* out) noexcept {
    if (!v || !out) return false;
    if (v->IsString()) {
        out->isExpr = false;
        out->literalOrExpr = v->strVal;
        return true;
    }
    if (v->IsNumber()) {
        out->isExpr = false;
        out->hasNumLiteral = true;
        out->numLiteral = v->numVal;
        return true;
    }
    if (v->IsObject()) {
        if (const auto* ex = v->Find("expr"); ex && ex->IsString()) {
            out->isExpr = true;
            out->literalOrExpr = ex->strVal;
            return true;
        }
    }
    return false;
}

bool CompileNode(const json::JsonValue& j, MagicNodeSpec* out, int* nodeCount, int depth, std::string* err) noexcept {
    if (!j.IsObject() || !out) { *err = "Node must be an object"; return false; }
    if (++(*nodeCount) > 80) { *err = "Manifest exceeds maximum 80 nodes"; return false; }
    if (depth > 12) { *err = "Manifest exceeds maximum nesting depth"; return false; }

    if (const auto* v = j.Find("type"); !v || !v->TryGetUtf8(&out->type)) {
        *err = "Node missing type";
        return false;
    }
    if (const auto* v = j.Find("id")) v->TryGetUtf8(&out->id);
    if (const auto* v = j.Find("role")) v->TryGetUtf8(&out->role);
    if (const auto* v = j.Find("variant")) v->TryGetUtf8(&out->variant);
    if (const auto* v = j.Find("align")) v->TryGetUtf8(&out->align);
    if (const auto* v = j.Find("icon")) v->TryGetUtf8(&out->icon);
    double d = 0.0;
    if (const auto* v = j.Find("gap"); v && v->TryGetDouble(&d)) out->gap = static_cast<float>(d);
    if (const auto* v = j.Find("size"); v && v->TryGetDouble(&d)) out->size = static_cast<float>(d);
    if (const auto* v = j.Find("grow"); v && v->TryGetDouble(&d)) out->grow = static_cast<float>(d);
    if (const auto* v = j.Find("lines")) v->TryGetInt(&out->lines);

    if (const auto* v = j.Find("tone")) {
        if (v->IsString()) out->tone = v->strVal;
        else ParseProp(v, &out->toneProp);
    }
    ParseProp(j.Find("text"), &out->text);
    ParseProp(j.Find("label"), &out->label);
    ParseProp(j.Find("centerText"), &out->centerText);
    ParseProp(j.Find("subtext"), &out->subtext);
    ParseProp(j.Find("value"), &out->value);
    ParseProp(j.Find("max"), &out->maxVal);

    if (const auto* oc = j.Find("onClick"); oc && oc->IsArray()) {
        for (const auto& act : oc->arrVal) {
            if (!act.IsObject()) continue;
            MagicActionSpec a{};
            if (const auto* v = act.Find("op")) v->TryGetUtf8(&a.op);
            if (const auto* v = act.Find("target")) v->TryGetUtf8(&a.target);
            if (const auto* vb = act.Find("by")) ParseProp(vb, &a.valueOrBy);
            else if (const auto* vv = act.Find("value")) ParseProp(vv, &a.valueOrBy);
            if (!a.op.empty()) out->onClick.push_back(std::move(a));
        }
    }

    if (const auto* ch = j.Find("children"); ch && ch->IsArray()) {
        if (ch->arrVal.size() > 16) {
            *err = "Container exceeds maximum 16 children";
            return false;
        }
        for (const auto& child : ch->arrVal) {
            MagicNodeSpec cn{};
            if (!CompileNode(child, &cn, nodeCount, depth + 1, err)) return false;
            out->children.push_back(std::move(cn));
        }
    }
    return true;
}

} // namespace

std::string GenerateWidgetIdHex() noexcept {
    uint8_t bytes[16]{};
    BCryptGenRandom(nullptr, bytes, sizeof(bytes), BCRYPT_USE_SYSTEM_PREFERRED_RNG);
    static constexpr char kHex[] = "0123456789abcdef";
    std::string out(32, '0');
    for (int i = 0; i < 16; ++i) {
        out[i * 2] = kHex[(bytes[i] >> 4) & 0xF];
        out[i * 2 + 1] = kHex[bytes[i] & 0xF];
    }
    return out;
}

bool TryValidatePublicHttpsUri(const std::string& rawUrl, std::string* outHost, std::string* outErr) noexcept {
    if (outHost) outHost->clear();
    if (outErr) outErr->clear();

    if (rawUrl.size() < 12 || _strnicmp(rawUrl.c_str(), "https://", 8) != 0) {
        if (outErr) *outErr = "Only https:// URLs are allowed";
        return false;
    }

    std::string rest = rawUrl.substr(8);
    size_t slash = rest.find_first_of("/?#");
    std::string authority = (slash == std::string::npos) ? rest : rest.substr(0, slash);
    if (authority.empty() || authority.find('@') != std::string::npos) {
        if (outErr) *outErr = "Invalid authority or embedded credentials";
        return false;
    }
    if (authority.front() == '[') {
        if (outErr) *outErr = "IPv6 literals are blocked";
        return false;
    }

    std::string host = authority;
    size_t colon = authority.find(':');
    if (colon != std::string::npos) {
        std::string portStr = authority.substr(colon + 1);
        if (portStr != "443") {
            if (outErr) *outErr = "Only port 443 is allowed";
            return false;
        }
        host = authority.substr(0, colon);
    }

    if (host.empty() || _stricmp(host.c_str(), "localhost") == 0) {
        if (outErr) *outErr = "localhost is blocked";
        return false;
    }
    if (host.size() >= 6 && _stricmp(host.c_str() + host.size() - 6, ".local") == 0) {
        if (outErr) *outErr = ".local domains are blocked";
        return false;
    }
    if (host.find('.') == std::string::npos) {
        if (outErr) *outErr = "Unqualified hostname blocked";
        return false;
    }

    // Block IPv4 literals
    bool allIp = true;
    for (char c : host) {
        if (!((c >= '0' && c <= '9') || c == '.')) { allIp = false; break; }
    }
    if (allIp) {
        if (outErr) *outErr = "IP literals are blocked";
        return false;
    }

    if (outHost) *outHost = host;
    return true;
}

MagicValidationResult ValidateAndCompileManifest(const std::string& rawJson, const std::string& assignedWidgetIdHex) noexcept {
    MagicValidationResult res{};
    if (rawJson.empty() || rawJson.size() > 128 * 1024) {
        res.errorMessage = "Manifest empty or oversized";
        return res;
    }
    if (HasDuplicateKeysInJson(rawJson)) {
        res.errorMessage = "Duplicate JSON keys are forbidden";
        return res;
    }

    json::JsonValue doc;
    if (!json::JsonValue::Parse(rawJson.data(), rawJson.size(), &doc) || !doc.IsObject()) {
        res.errorMessage = "Manifest is not a valid JSON object";
        return res;
    }

    for (const auto& kv : doc.objVal) {
        if (!IsKnownTopLevelKey(kv.first)) {
            res.errorMessage = "Unknown top-level field: " + kv.first;
            return res;
        }
    }

    std::string schemaVer;
    if (!doc.Find("schemaVersion") || !doc.Find("schemaVersion")->TryGetUtf8(&schemaVer) ||
        schemaVer != "magic-widget-v1") {
        res.errorMessage = "Unsupported schemaVersion";
        return res;
    }

    std::string title;
    if (!doc.Find("title") || !doc.Find("title")->TryGetUtf8(&title) || title.empty()) {
        res.errorMessage = "Missing title";
        return res;
    }

    MagicCompiledPlan plan{};
    plan.widgetId = assignedWidgetIdHex.empty() ? GenerateWidgetIdHex() : assignedWidgetIdHex;
    plan.title = title;

    std::string rawIcon = "Sparkles";
    if (const auto* ic = doc.Find("icon")) ic->TryGetUtf8(&rawIcon);
    plan.icon = NormalizeIconName(rawIcon);

    if (const auto* ac = doc.Find("accentColor")) ac->TryGetUtf8(&plan.accentColor);

    std::string szStr;
    if (const auto* sz = doc.Find("sizePreset"); sz && sz->TryGetUtf8(&szStr)) {
        if (szStr == "17x8" || szStr == "19x9") plan.size = MagicSize::Wide17x8;
        else if (szStr == "17x17" || szStr == "19x19") plan.size = MagicSize::Large17x17;
        else plan.size = MagicSize::Square8;
    }

    std::string surfStr;
    if (const auto* sf = doc.Find("surface"); sf && sf->TryGetUtf8(&surfStr)) {
        if (_stricmp(surfStr.c_str(), "topbar") == 0) plan.surface = MagicSurface::TopBar;
    }

    bool hasTimer = false;
    if (const auto* st = doc.Find("state"); st && st->IsObject()) {
        for (const auto& kv : st->objVal) {
            if (!kv.second.IsObject()) continue;
            std::string t;
            if (!kv.second.Find("type") || !kv.second.Find("type")->TryGetUtf8(&t)) continue;
            if (t == "timer") {
                hasTimer = true;
                MagicTimerValue tv{};
                std::string mode;
                if (kv.second.Find("mode") && kv.second.Find("mode")->TryGetUtf8(&mode) && mode == "stopwatch") {
                    tv.mode = MagicTimerMode::Stopwatch;
                }
                if (kv.second.Find("durationSeconds")) kv.second.Find("durationSeconds")->TryGetDouble(&tv.durationSeconds);
                plan.defaultState.values[kv.first] = MagicValue::MakeTimer(tv);
            } else if (t == "number") {
                double def = 0.0;
                if (kv.second.Find("default")) kv.second.Find("default")->TryGetDouble(&def);
                plan.defaultState.values[kv.first] = MagicValue::MakeNumber(def);
            } else if (t == "boolean" || t == "bool") {
                bool def = false;
                if (kv.second.Find("default")) kv.second.Find("default")->TryGetBool(&def);
                plan.defaultState.values[kv.first] = MagicValue::MakeBool(def);
            } else if (t == "string") {
                std::string def;
                if (kv.second.Find("default")) kv.second.Find("default")->TryGetUtf8(&def);
                plan.defaultState.values[kv.first] = MagicValue::MakeString(def);
            }
        }
    }

    if (const auto* caps = doc.Find("capabilities"); caps && caps->IsArray()) {
        for (const auto& c : caps->arrVal) {
            std::string cs;
            if (c.TryGetUtf8(&cs) && !cs.empty()) plan.capabilities.push_back(cs);
        }
    }
    if (hasTimer) {
        bool hasClock = false;
        for (const auto& c : plan.capabilities) if (c == "clock") hasClock = true;
        if (!hasClock) plan.capabilities.push_back("clock");
    }

    // Validate network source URLs if declared
    if (const auto* srcs = doc.Find("sources"); srcs && srcs->IsObject()) {
        for (const auto& kv : srcs->objVal) {
            if (!kv.second.IsObject()) continue;
            std::string url;
            if (kv.second.Find("url") && kv.second.Find("url")->TryGetUtf8(&url)) {
                std::string urlErr;
                if (!TryValidatePublicHttpsUri(url, nullptr, &urlErr)) {
                    res.errorMessage = "Source URL blocked: " + urlErr;
                    return res;
                }
            }
        }
    }

    const auto* rootVal = doc.Find("root");
    if (!rootVal || !rootVal->IsObject()) {
        res.errorMessage = "Missing root UI node";
        return res;
    }

    int nodeCount = 0;
    if (!CompileNode(*rootVal, &plan.root, &nodeCount, 0, &res.errorMessage)) {
        return res;
    }

    // Host unconditionally overwrites `id` with assigned GUID
    doc.Set("id", json::JsonValue::MakeString(plan.widgetId));
    doc.Set("icon", json::JsonValue::MakeString(plan.icon));
    plan.canonicalManifestJson = doc.SerializePretty(2);

    char shaHex[65]{};
    if (updater::ComputeBufferSha256Hex(
            reinterpret_cast<const uint8_t*>(plan.canonicalManifestJson.data()),
            plan.canonicalManifestJson.size(), shaHex)) {
        plan.digestSha256 = shaHex;
    }

    res.outcome = MagicOutcome::Ok;
    res.plan = std::move(plan);
    return res;
}

} // namespace tao::magic
