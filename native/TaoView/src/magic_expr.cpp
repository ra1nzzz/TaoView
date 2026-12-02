#include "magic_expr.h"
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cctype>

namespace tao::magic {

std::string FormatDurationSeconds(double seconds) noexcept {
    if (seconds < 0.0) seconds = 0.0;
    int64_t total = static_cast<int64_t>(std::floor(seconds + 0.5));
    int64_t h = total / 3600;
    int64_t m = (total % 3600) / 60;
    int64_t s = total % 60;
    char buf[48];
    if (h > 0) {
        std::snprintf(buf, sizeof(buf), "%lld:%02lld:%02lld",
                      static_cast<long long>(h), static_cast<long long>(m), static_cast<long long>(s));
    } else {
        std::snprintf(buf, sizeof(buf), "%02lld:%02lld",
                      static_cast<long long>(m), static_cast<long long>(s));
    }
    return buf;
}

std::string FormatNumberWithCommas(double val, int decimals) noexcept {
    if (decimals < 0) decimals = 0;
    if (decimals > 6) decimals = 6;
    char raw[64];
    std::snprintf(raw, sizeof(raw), "%.*f", decimals, val);
    std::string s(raw);

    bool neg = (!s.empty() && s[0] == '-');
    size_t start = neg ? 1 : 0;
    size_t dot = s.find('.', start);
    std::string intPart = (dot == std::string::npos) ? s.substr(start) : s.substr(start, dot - start);
    std::string fracPart = (dot == std::string::npos) ? "" : s.substr(dot);

    std::string withCommas;
    size_t len = intPart.size();
    for (size_t i = 0; i < len; ++i) {
        if (i > 0 && ((len - i) % 3 == 0)) withCommas.push_back(',');
        withCommas.push_back(intPart[i]);
    }
    return (neg ? "-" : "") + withCommas + fracPart;
}

std::string ValueToDisplayString(const MagicValue& v) noexcept {
    switch (v.kind) {
    case MagicValKind::Null: return "";
    case MagicValKind::Bool: return v.bVal ? "true" : "false";
    case MagicValKind::String: return v.sVal;
    case MagicValKind::Number: {
        double r = std::round(v.nVal);
        char buf[64];
        if (std::fabs(v.nVal - r) < 1e-9 && std::fabs(r) < 1e15) {
            std::snprintf(buf, sizeof(buf), "%lld", static_cast<long long>(r));
        } else {
            std::snprintf(buf, sizeof(buf), "%.2f", v.nVal);
        }
        return buf;
    }
    case MagicValKind::Timer:
        return FormatDurationSeconds(v.timerVal.durationSeconds);
    }
    return "";
}

namespace {

class ExprParser {
public:
    ExprParser(const std::string& s, const MagicEvalContext& ctx) noexcept
        : m_s(s), m_ctx(ctx) {}

    bool ParseRoot(MagicValue* out, std::string* err) noexcept {
        SkipWs();
        if (!ParseTernary(out)) {
            if (err) *err = m_err.empty() ? "Expression syntax error" : m_err;
            return false;
        }
        SkipWs();
        if (m_pos != m_s.size()) {
            if (err) *err = "Unexpected trailing characters in expression";
            return false;
        }
        return true;
    }

private:
    const std::string& m_s;
    const MagicEvalContext& m_ctx;
    size_t m_pos = 0;
    int m_depth = 0;
    std::string m_err;

    void SkipWs() noexcept {
        while (m_pos < m_s.size() && std::isspace(static_cast<unsigned char>(m_s[m_pos]))) ++m_pos;
    }

    bool Match(const char* tok) noexcept {
        SkipWs();
        size_t n = std::strlen(tok);
        if (m_pos + n <= m_s.size() && std::memcmp(m_s.data() + m_pos, tok, n) == 0) {
            m_pos += n;
            return true;
        }
        return false;
    }

    bool ParseTernary(MagicValue* out) noexcept {
        if (++m_depth > 48) { m_err = "Expression depth exceeded"; return false; }
        MagicValue cond;
        if (!ParseOr(&cond)) { --m_depth; return false; }
        if (Match("?")) {
            MagicValue tVal, fVal;
            if (!ParseTernary(&tVal)) { --m_depth; return false; }
            if (!Match(":")) { m_err = "Expected ':' in ternary"; --m_depth; return false; }
            if (!ParseTernary(&fVal)) { --m_depth; return false; }
            *out = cond.IsTruthy() ? std::move(tVal) : std::move(fVal);
        } else {
            *out = std::move(cond);
        }
        --m_depth;
        return true;
    }

    bool ParseOr(MagicValue* out) noexcept {
        if (!ParseAnd(out)) return false;
        while (Match("||")) {
            MagicValue rhs;
            if (!ParseAnd(&rhs)) return false;
            *out = MagicValue::MakeBool(out->IsTruthy() || rhs.IsTruthy());
        }
        return true;
    }

    bool ParseAnd(MagicValue* out) noexcept {
        if (!ParseEq(out)) return false;
        while (Match("&&")) {
            MagicValue rhs;
            if (!ParseEq(&rhs)) return false;
            *out = MagicValue::MakeBool(out->IsTruthy() && rhs.IsTruthy());
        }
        return true;
    }

    static bool ValuesEqual(const MagicValue& a, const MagicValue& b) noexcept {
        if (a.kind == MagicValKind::Number && b.kind == MagicValKind::Number) {
            return std::fabs(a.nVal - b.nVal) < 1e-9;
        }
        if (a.kind == MagicValKind::Bool && b.kind == MagicValKind::Bool) {
            return a.bVal == b.bVal;
        }
        if (a.kind == MagicValKind::Null && b.kind == MagicValKind::Null) return true;
        return ValueToDisplayString(a) == ValueToDisplayString(b);
    }

    bool ParseEq(MagicValue* out) noexcept {
        if (!ParseRel(out)) return false;
        for (;;) {
            if (Match("==")) {
                MagicValue rhs;
                if (!ParseRel(&rhs)) return false;
                *out = MagicValue::MakeBool(ValuesEqual(*out, rhs));
            } else if (Match("!=")) {
                MagicValue rhs;
                if (!ParseRel(&rhs)) return false;
                *out = MagicValue::MakeBool(!ValuesEqual(*out, rhs));
            } else {
                break;
            }
        }
        return true;
    }

    bool ParseRel(MagicValue* out) noexcept {
        if (!ParseAdd(out)) return false;
        for (;;) {
            int op = 0;
            if (Match("<=")) op = 1;
            else if (Match(">=")) op = 2;
            else if (Match("<")) op = 3;
            else if (Match(">")) op = 4;
            else break;
            MagicValue rhs;
            if (!ParseAdd(&rhs)) return false;
            double a = (out->kind == MagicValKind::Number) ? out->nVal : 0.0;
            double b = (rhs.kind == MagicValKind::Number) ? rhs.nVal : 0.0;
            bool r = (op == 1) ? (a <= b) : (op == 2) ? (a >= b) : (op == 3) ? (a < b) : (a > b);
            *out = MagicValue::MakeBool(r);
        }
        return true;
    }

    bool ParseAdd(MagicValue* out) noexcept {
        if (!ParseMul(out)) return false;
        for (;;) {
            if (Match("+")) {
                MagicValue rhs;
                if (!ParseMul(&rhs)) return false;
                if (out->kind == MagicValKind::String || rhs.kind == MagicValKind::String) {
                    *out = MagicValue::MakeString(ValueToDisplayString(*out) + ValueToDisplayString(rhs));
                } else {
                    *out = MagicValue::MakeNumber(out->nVal + rhs.nVal);
                }
            } else if (Match("-")) {
                MagicValue rhs;
                if (!ParseMul(&rhs)) return false;
                *out = MagicValue::MakeNumber(out->nVal - rhs.nVal);
            } else {
                break;
            }
        }
        return true;
    }

    bool ParseMul(MagicValue* out) noexcept {
        if (!ParseUnary(out)) return false;
        for (;;) {
            if (Match("*")) {
                MagicValue rhs;
                if (!ParseUnary(&rhs)) return false;
                *out = MagicValue::MakeNumber(out->nVal * rhs.nVal);
            } else if (Match("/")) {
                MagicValue rhs;
                if (!ParseUnary(&rhs)) return false;
                if (std::fabs(rhs.nVal) < 1e-12) {
                    m_err = "Division by 0";
                    return false;
                }
                *out = MagicValue::MakeNumber(out->nVal / rhs.nVal);
            } else if (Match("%")) {
                MagicValue rhs;
                if (!ParseUnary(&rhs)) return false;
                if (std::fabs(rhs.nVal) < 1e-12) {
                    m_err = "Modulo by 0";
                    return false;
                }
                *out = MagicValue::MakeNumber(std::fmod(out->nVal, rhs.nVal));
            } else {
                break;
            }
        }
        return true;
    }

    bool ParseUnary(MagicValue* out) noexcept {
        SkipWs();
        if (Match("!")) {
            MagicValue v;
            if (!ParseUnary(&v)) return false;
            *out = MagicValue::MakeBool(!v.IsTruthy());
            return true;
        }
        if (Match("-")) {
            MagicValue v;
            if (!ParseUnary(&v)) return false;
            *out = MagicValue::MakeNumber(-v.nVal);
            return true;
        }
        return ParsePrimary(out);
    }

    bool ParseStringLiteral(MagicValue* out) noexcept {
        char quote = m_s[m_pos++];
        std::string res;
        while (m_pos < m_s.size()) {
            char c = m_s[m_pos++];
            if (c == quote) {
                *out = MagicValue::MakeString(std::move(res));
                return true;
            }
            if (c == '\\' && m_pos < m_s.size()) {
                char esc = m_s[m_pos++];
                if (esc == 'n') res.push_back('\n');
                else if (esc == 't') res.push_back('\t');
                else res.push_back(esc);
            } else {
                res.push_back(c);
            }
        }
        m_err = "Unterminated string literal";
        return false;
    }

    bool EvalCall(const std::string& fn, const std::vector<MagicValue>& args, MagicValue* out) noexcept {
        if (fn == "remaining" && args.size() == 1 && args[0].kind == MagicValKind::Timer) {
            *out = MagicValue::MakeNumber(args[0].timerVal.GetRemainingSeconds(m_ctx.nowUtcUnixMs));
            return true;
        }
        if (fn == "elapsed" && args.size() == 1 && args[0].kind == MagicValKind::Timer) {
            *out = MagicValue::MakeNumber(args[0].timerVal.GetElapsedSeconds(m_ctx.nowUtcUnixMs));
            return true;
        }
        if (fn == "duration" && args.size() == 1 && args[0].kind == MagicValKind::Timer) {
            *out = MagicValue::MakeNumber(args[0].timerVal.durationSeconds);
            return true;
        }
        if (fn == "isRunning" && args.size() == 1 && args[0].kind == MagicValKind::Timer) {
            *out = MagicValue::MakeBool(args[0].timerVal.isRunning);
            return true;
        }
        if (fn == "formatDuration" && args.size() == 1) {
            *out = MagicValue::MakeString(FormatDurationSeconds(args[0].nVal));
            return true;
        }
        if (fn == "formatNumber" && (args.size() == 1 || args.size() == 2)) {
            int dec = args.size() == 2 ? static_cast<int>(args[1].nVal) : 0;
            *out = MagicValue::MakeString(FormatNumberWithCommas(args[0].nVal, dec));
            return true;
        }
        if (fn == "round" && args.size() == 1) { *out = MagicValue::MakeNumber(std::round(args[0].nVal)); return true; }
        if (fn == "floor" && args.size() == 1) { *out = MagicValue::MakeNumber(std::floor(args[0].nVal)); return true; }
        if (fn == "ceil" && args.size() == 1) { *out = MagicValue::MakeNumber(std::ceil(args[0].nVal)); return true; }
        if (fn == "abs" && args.size() == 1) { *out = MagicValue::MakeNumber(std::fabs(args[0].nVal)); return true; }
        if (fn == "min" && args.size() == 2) { *out = MagicValue::MakeNumber(args[0].nVal < args[1].nVal ? args[0].nVal : args[1].nVal); return true; }
        if (fn == "max" && args.size() == 2) { *out = MagicValue::MakeNumber(args[0].nVal > args[1].nVal ? args[0].nVal : args[1].nVal); return true; }
        if (fn == "clamp" && args.size() == 3) {
            double v = args[0].nVal;
            if (v < args[1].nVal) v = args[1].nVal;
            if (v > args[2].nVal) v = args[2].nVal;
            *out = MagicValue::MakeNumber(v);
            return true;
        }
        if (fn == "len" && args.size() == 1) {
            *out = MagicValue::MakeNumber(static_cast<double>(ValueToDisplayString(args[0]).size()));
            return true;
        }
        if (fn == "coalesce" && args.size() >= 2) {
            for (const auto& a : args) {
                if (a.kind != MagicValKind::Null && !(a.kind == MagicValKind::String && a.sVal.empty())) {
                    *out = a;
                    return true;
                }
            }
            *out = args.back();
            return true;
        }
        m_err = "Unknown or invalid function call: " + fn;
        return false;
    }

    bool ParsePrimary(MagicValue* out) noexcept {
        SkipWs();
        if (m_pos >= m_s.size()) { m_err = "Unexpected end of expression"; return false; }

        char c = m_s[m_pos];
        if (c == '(') {
            ++m_pos;
            if (!ParseTernary(out)) return false;
            if (!Match(")")) { m_err = "Expected ')'"; return false; }
            return true;
        }
        if (c == '"' || c == '\'') {
            return ParseStringLiteral(out);
        }
        if ((c >= '0' && c <= '9') || c == '.') {
            char* endp = nullptr;
            double v = std::strtod(m_s.c_str() + m_pos, &endp);
            if (!endp || endp == m_s.c_str() + m_pos) { m_err = "Invalid number"; return false; }
            m_pos = static_cast<size_t>(endp - m_s.c_str());
            *out = MagicValue::MakeNumber(v);
            return true;
        }
        if (std::isalpha(static_cast<unsigned char>(c)) || c == '_') {
            size_t start = m_pos;
            while (m_pos < m_s.size() && (std::isalnum(static_cast<unsigned char>(m_s[m_pos])) || m_s[m_pos] == '_' || m_s[m_pos] == '.')) {
                ++m_pos;
            }
            std::string ident = m_s.substr(start, m_pos - start);
            SkipWs();
            if (m_pos < m_s.size() && m_s[m_pos] == '(') {
                ++m_pos;
                std::vector<MagicValue> args;
                SkipWs();
                if (m_pos < m_s.size() && m_s[m_pos] != ')') {
                    for (;;) {
                        MagicValue a;
                        if (!ParseTernary(&a)) return false;
                        args.push_back(std::move(a));
                        if (!Match(",")) break;
                    }
                }
                if (!Match(")")) { m_err = "Expected ')' after call"; return false; }
                return EvalCall(ident, args, out);
            }

            if (ident == "true") { *out = MagicValue::MakeBool(true); return true; }
            if (ident == "false") { *out = MagicValue::MakeBool(false); return true; }
            if (ident == "null") { *out = MagicValue::MakeNull(); return true; }

            if (ident.rfind("state.", 0) == 0 && m_ctx.state) {
                std::string key = ident.substr(6);
                auto it = m_ctx.state->values.find(key);
                *out = (it != m_ctx.state->values.end()) ? it->second : MagicValue::MakeNull();
                return true;
            }
            if (ident.rfind("source.", 0) == 0 && m_ctx.sources) {
                std::string key = ident.substr(7);
                auto it = m_ctx.sources->find(key);
                *out = (it != m_ctx.sources->end()) ? it->second : MagicValue::MakeNull();
                return true;
            }

            m_err = "Unknown identifier: " + ident;
            return false;
        }

        m_err = "Unexpected token in expression";
        return false;
    }
};

} // namespace

bool EvaluateExpression(const std::string& expr, const MagicEvalContext& ctx, MagicValue* outVal, std::string* outErr) noexcept {
    if (!outVal) return false;
    ExprParser parser(expr, ctx);
    return parser.ParseRoot(outVal, outErr);
}

} // namespace tao::magic
