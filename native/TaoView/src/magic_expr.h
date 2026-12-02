#pragma once
#include "magic_contracts.h"
#include <string>

namespace tao::magic {

struct MagicEvalContext {
    const MagicStateBag* state = nullptr;
    const std::unordered_map<std::string, MagicValue>* sources = nullptr;
    int64_t nowUtcUnixMs = 0;
};

// Pure exception-free expression evaluator matching v2.4 MagicExpressionEngine.
// Supports literals, state.*, source.*, arithmetic (+,-,*,/,%), comparisons, &&/||/!, ternary ?:,
// and built-ins: remaining, elapsed, duration, isRunning, formatDuration, formatNumber, round, floor, ceil, abs, min, max, clamp, len, upper, lower, coalesce.
bool EvaluateExpression(const std::string& expr, const MagicEvalContext& ctx, MagicValue* outVal, std::string* outErr) noexcept;

std::string ValueToDisplayString(const MagicValue& v) noexcept;
std::string FormatDurationSeconds(double seconds) noexcept;
std::string FormatNumberWithCommas(double val, int decimals) noexcept;

} // namespace tao::magic
