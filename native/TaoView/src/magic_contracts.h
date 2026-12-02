#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdint>
#include <string>
#include <vector>
#include <unordered_map>

namespace tao::magic {

enum class MagicSize : uint8_t {
    Square8 = 0,   // 9x9 @ 16u (144x144)
    Wide17x8 = 1,  // 19x9 @ 16u (304x144)
    Large17x17 = 2 // 19x19 @ 16u (304x304)
};

inline void MagicSizeToGridSpan(MagicSize sz, int* outCols, int* outRows) noexcept {
    switch (sz) {
    case MagicSize::Square8:    *outCols = 9;  *outRows = 9;  break;
    case MagicSize::Wide17x8:   *outCols = 19; *outRows = 9;  break;
    case MagicSize::Large17x17: *outCols = 19; *outRows = 19; break;
    }
}

enum class MagicSurface : uint8_t {
    Widget = 0,
    TopBar = 1
};

enum class MagicHealth : uint8_t {
    Healthy = 0,
    Degraded = 1,
    Tripped = 2
};

enum class MagicOutcome : uint8_t {
    Ok = 0,
    Invalid = 1,
    NotFound = 2,
    Unavailable = 3,
    LimitReached = 4,
    Faulted = 5
};

enum class MagicProvider : uint8_t {
    Auto = 0,
    Agy = 1,
    Codex = 2,
    Claude = 3,
    Kimi = 4,
    OpenCode = 5
};

enum class MagicAvailability : uint8_t {
    Missing = 0,
    Ready = 1,
    ShimUnsupported = 2
};

enum class MagicTimerMode : uint8_t {
    Countdown = 0,
    Stopwatch = 1
};

struct MagicTimerValue {
    MagicTimerMode mode = MagicTimerMode::Countdown;
    double durationSeconds = 1500.0;
    double accumulatedSeconds = 0.0;
    bool isRunning = false;
    int64_t startedUtcUnixMs = 0;

    double GetElapsedSeconds(int64_t nowUtcUnixMs) const noexcept {
        double total = accumulatedSeconds;
        if (isRunning && startedUtcUnixMs > 0 && nowUtcUnixMs > startedUtcUnixMs) {
            total += static_cast<double>(nowUtcUnixMs - startedUtcUnixMs) / 1000.0;
        }
        if (total < 0.0) total = 0.0;
        return total;
    }

    double GetRemainingSeconds(int64_t nowUtcUnixMs) const noexcept {
        if (mode != MagicTimerMode::Countdown) return 0.0;
        double rem = durationSeconds - GetElapsedSeconds(nowUtcUnixMs);
        return rem > 0.0 ? rem : 0.0;
    }
};

enum class MagicValKind : uint8_t {
    Null = 0,
    Bool = 1,
    Number = 2,
    String = 3,
    Timer = 4
};

struct MagicValue {
    MagicValKind kind = MagicValKind::Null;
    bool bVal = false;
    double nVal = 0.0;
    std::string sVal;
    MagicTimerValue timerVal{};

    static MagicValue MakeNull() noexcept { return {}; }
    static MagicValue MakeBool(bool v) noexcept { MagicValue m; m.kind = MagicValKind::Bool; m.bVal = v; return m; }
    static MagicValue MakeNumber(double v) noexcept { MagicValue m; m.kind = MagicValKind::Number; m.nVal = v; return m; }
    static MagicValue MakeString(std::string s) noexcept { MagicValue m; m.kind = MagicValKind::String; m.sVal = std::move(s); return m; }
    static MagicValue MakeTimer(const MagicTimerValue& t) noexcept { MagicValue m; m.kind = MagicValKind::Timer; m.timerVal = t; return m; }

    bool IsTruthy() const noexcept {
        switch (kind) {
        case MagicValKind::Bool: return bVal;
        case MagicValKind::Number: return nVal != 0.0;
        case MagicValKind::String: return !sVal.empty();
        case MagicValKind::Timer: return timerVal.isRunning;
        default: return false;
        }
    }
};

struct MagicStateBag {
    std::unordered_map<std::string, MagicValue> values;
};

struct MagicPropValue {
    bool isExpr = false;
    std::string literalOrExpr;
    double numLiteral = 0.0;
    bool hasNumLiteral = false;
};

struct MagicActionSpec {
    std::string op;     // "set" | "increment" | "toggle" | "timerToggle" | "timerReset" | "openUrl"
    std::string target; // state key or url
    MagicPropValue valueOrBy;
};

struct MagicNodeSpec {
    std::string id;
    std::string type;    // vstack, hstack, text, badge, icon, button, iconButton, progressRing, progressBar, sparkline, feed, spacer, divider
    std::string role;    // heading, body, caption, metric
    std::string tone;    // primary, muted, accent, success, warning, danger (can be expr via toneProp)
    std::string variant; // primary, subtle, glass
    std::string align;   // start, center, end, stretch, spaceBetween
    std::string icon;
    float gap = 4.0f;
    float size = 0.0f;
    float grow = 0.0f;
    int lines = 1;

    MagicPropValue text;
    MagicPropValue label;
    MagicPropValue centerText;
    MagicPropValue subtext;
    MagicPropValue value;
    MagicPropValue maxVal;
    MagicPropValue toneProp;

    std::vector<MagicActionSpec> onClick;
    std::vector<MagicNodeSpec> children;
};

struct MagicCompiledPlan {
    std::string widgetId; // 32-char lowercase hex GUID
    std::string title;
    std::string icon = "Sparkles";
    std::string accentColor = "#3D7FFF";
    MagicSize size = MagicSize::Square8;
    MagicSurface surface = MagicSurface::Widget;
    std::vector<std::string> capabilities;
    MagicStateBag defaultState;
    MagicNodeSpec root;
    std::string digestSha256;
    std::string canonicalManifestJson;
};

struct MagicWidgetMeta {
    std::string widgetId;
    std::string cardId;
    std::string digest;
    std::string title;
    MagicSize size = MagicSize::Square8;
    MagicSurface surface = MagicSurface::Widget;
    bool enabled = true;
    int order = 0;
    std::string trippedDigest;
    std::string trippedReason;
};

struct MagicRenderNode {
    std::string id;
    std::string type;
    std::string role;
    std::string tone;
    std::string variant;
    std::string align;
    std::string icon;
    std::string text;
    std::string centerText;
    std::string subtext;
    double value = 0.0;
    double maxVal = 100.0;
    float gap = 4.0f;
    float size = 0.0f;
    float grow = 0.0f;
    std::vector<MagicRenderNode> children;
};

} // namespace tao::magic
