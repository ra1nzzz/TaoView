#include "magic_core.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <shellapi.h>
#include <cstdio>
#include <cstring>
#include <algorithm>

namespace tao::magic {

namespace {

int64_t NowUtcUnixMs() noexcept {
    FILETIME ft{};
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER uli{};
    uli.LowPart = ft.dwLowDateTime;
    uli.HighPart = ft.dwHighDateTime;
    return static_cast<int64_t>((uli.QuadPart - 116444736000000000ULL) / 10000ULL);
}

const MagicNodeSpec* FindNodeById(const MagicNodeSpec& node, const std::string& id) noexcept {
    if (!id.empty() && node.id == id) return &node;
    for (const auto& c : node.children) {
        if (const auto* f = FindNodeById(c, id)) return f;
    }
    return nullptr;
}

std::string EvalStringProp(const MagicPropValue& prop, const MagicEvalContext& ctx) noexcept {
    if (prop.isExpr) {
        MagicValue v;
        if (EvaluateExpression(prop.literalOrExpr, ctx, &v, nullptr)) {
            return ValueToDisplayString(v);
        }
        return "";
    }
    if (prop.hasNumLiteral) return ValueToDisplayString(MagicValue::MakeNumber(prop.numLiteral));
    return prop.literalOrExpr;
}

double EvalNumberProp(const MagicPropValue& prop, const MagicEvalContext& ctx, double fallback) noexcept {
    if (prop.isExpr) {
        MagicValue v;
        if (EvaluateExpression(prop.literalOrExpr, ctx, &v, nullptr) && v.kind == MagicValKind::Number) {
            return v.nVal;
        }
        return fallback;
    }
    if (prop.hasNumLiteral) return prop.numLiteral;
    return fallback;
}

MagicRenderNode EvalNodeTree(const MagicNodeSpec& spec, const MagicEvalContext& ctx) noexcept {
    MagicRenderNode rn{};
    rn.id = spec.id;
    rn.type = spec.type;
    rn.role = spec.role;
    rn.variant = spec.variant;
    rn.align = spec.align;
    rn.icon = spec.icon;
    rn.gap = spec.gap;
    rn.size = spec.size;
    rn.grow = spec.grow;

    rn.tone = spec.toneProp.isExpr ? EvalStringProp(spec.toneProp, ctx) : spec.tone;
    if (!spec.label.literalOrExpr.empty() || spec.label.isExpr) {
        rn.text = EvalStringProp(spec.label, ctx);
    } else {
        rn.text = EvalStringProp(spec.text, ctx);
    }
    rn.centerText = EvalStringProp(spec.centerText, ctx);
    rn.subtext = EvalStringProp(spec.subtext, ctx);
    rn.value = EvalNumberProp(spec.value, ctx, 0.0);
    rn.maxVal = EvalNumberProp(spec.maxVal, ctx, 100.0);

    for (const auto& ch : spec.children) {
        rn.children.push_back(EvalNodeTree(ch, ctx));
    }
    return rn;
}

bool IsPublicIpv4Bytes(const uint8_t b[4]) noexcept {
    uint8_t a = b[0], c = b[1];
    if (a == 0) return false;                              // 0.0.0.0/8
    if (a == 10) return false;                             // 10.0.0.0/8 RFC1918
    if (a == 127) return false;                            // 127.0.0.0/8 loopback
    if (a == 100 && (c >= 64 && c <= 127)) return false;   // 100.64.0.0/10 CGNAT
    if (a == 169 && c == 254) return false;                // 169.254.0.0/16 link-local
    if (a == 172 && (c >= 16 && c <= 31)) return false;    // 172.16.0.0/12 RFC1918
    if (a == 192 && c == 168) return false;                // 192.168.0.0/16 RFC1918
    if (a == 192 && c == 0 && b[2] == 2) return false;     // TEST-NET-1
    if (a == 198 && (c == 18 || c == 19)) return false;    // benchmarking
    if (a >= 224) return false;                            // multicast / reserved
    return true;
}

std::string TrimAscii(const std::string& s) noexcept {
    size_t b = 0, e = s.size();
    while (b < e && (s[b] == ' ' || s[b] == '\t' || s[b] == '\r' || s[b] == '\n')) ++b;
    while (e > b && (s[e - 1] == ' ' || s[e - 1] == '\t' || s[e - 1] == '\r' || s[e - 1] == '\n')) --e;
    return s.substr(b, e - b);
}

bool FindExeInPath(const wchar_t* exeName, std::wstring* outPath) noexcept {
    wchar_t found[MAX_PATH]{};
    DWORD n = SearchPathW(nullptr, exeName, nullptr, MAX_PATH, found, nullptr);
    if (n > 0 && n < MAX_PATH) {
        if (outPath) *outPath = found;
        return true;
    }
    return false;
}

} // namespace

bool AdvanceCountdownCompletions(MagicStateBag* state, int64_t nowUtcUnixMs) noexcept {
    if (!state) return false;
    bool changed = false;
    for (auto& kv : state->values) {
        if (kv.second.kind != MagicValKind::Timer) continue;
        auto& t = kv.second.timerVal;
        if (t.mode == MagicTimerMode::Countdown && t.isRunning && t.GetRemainingSeconds(nowUtcUnixMs) <= 0.0) {
            t.accumulatedSeconds = t.durationSeconds;
            t.isRunning = false;
            t.startedUtcUnixMs = 0;
            changed = true;
        }
    }
    return changed;
}

bool DispatchClickByNodeId(const MagicCompiledPlan& plan, MagicStateBag* state, const std::string& nodeId, int64_t nowUtcUnixMs) noexcept {
    if (!state) return false;
    const MagicNodeSpec* node = FindNodeById(plan.root, nodeId);
    if (!node || node->onClick.empty()) return false;

    MagicEvalContext ctx{ state, nullptr, nowUtcUnixMs };
    for (const auto& act : node->onClick) {
        if (act.op == "increment") {
            double by = EvalNumberProp(act.valueOrBy, ctx, 1.0);
            auto& slot = state->values[act.target];
            if (slot.kind != MagicValKind::Number) slot = MagicValue::MakeNumber(0.0);
            slot.nVal += by;
        } else if (act.op == "set") {
            if (act.valueOrBy.isExpr) {
                MagicValue v;
                if (EvaluateExpression(act.valueOrBy.literalOrExpr, ctx, &v, nullptr)) {
                    state->values[act.target] = std::move(v);
                }
            } else if (act.valueOrBy.hasNumLiteral) {
                state->values[act.target] = MagicValue::MakeNumber(act.valueOrBy.numLiteral);
            } else {
                state->values[act.target] = MagicValue::MakeString(act.valueOrBy.literalOrExpr);
            }
        } else if (act.op == "toggle") {
            auto& slot = state->values[act.target];
            slot = MagicValue::MakeBool(!slot.IsTruthy());
        } else if (act.op == "timerToggle") {
            auto it = state->values.find(act.target);
            if (it != state->values.end() && it->second.kind == MagicValKind::Timer) {
                auto& t = it->second.timerVal;
                if (t.isRunning) {
                    t.accumulatedSeconds = t.GetElapsedSeconds(nowUtcUnixMs);
                    t.isRunning = false;
                    t.startedUtcUnixMs = 0;
                } else {
                    if (t.mode == MagicTimerMode::Countdown && t.GetRemainingSeconds(nowUtcUnixMs) <= 0.0) {
                        t.accumulatedSeconds = 0.0;
                    }
                    t.isRunning = true;
                    t.startedUtcUnixMs = nowUtcUnixMs;
                }
            }
        } else if (act.op == "timerReset") {
            auto it = state->values.find(act.target);
            if (it != state->values.end() && it->second.kind == MagicValKind::Timer) {
                auto& t = it->second.timerVal;
                t.accumulatedSeconds = 0.0;
                t.isRunning = false;
                t.startedUtcUnixMs = 0;
            }
        } else if (act.op == "openUrl") {
            if (TryValidatePublicHttpsUri(act.target)) {
                wchar_t urlW[512]{};
                if (json::Utf8ToWide(act.target.c_str(), act.target.size(), urlW, _countof(urlW))) {
                    ShellExecuteW(nullptr, L"open", urlW, nullptr, nullptr, SW_SHOWNORMAL);
                }
            }
        }
    }
    return true;
}

MagicRenderNode BuildRenderTree(const MagicCompiledPlan& plan, const MagicStateBag& state, int64_t nowUtcUnixMs) noexcept {
    MagicEvalContext ctx{ &state, nullptr, nowUtcUnixMs };
    return EvalNodeTree(plan.root, ctx);
}

bool IsPublicGlobalUnicastIp(const std::string& ipLiteral) noexcept {
    in_addr v4{};
    if (inet_pton(AF_INET, ipLiteral.c_str(), &v4) == 1) {
        const uint8_t* b = reinterpret_cast<const uint8_t*>(&v4);
        return IsPublicIpv4Bytes(b);
    }
    in6_addr v6{};
    if (inet_pton(AF_INET6, ipLiteral.c_str(), &v6) == 1) {
        const uint8_t* b = v6.s6_addr;
        // Check :: (unspecified) and ::1 (loopback)
        bool first15Zero = true;
        for (int i = 0; i < 15; ++i) if (b[i] != 0) { first15Zero = false; break; }
        if (first15Zero && (b[15] == 0 || b[15] == 1)) return false;
        // Check IPv4-mapped ::ffff:a.b.c.d
        bool isMapped = true;
        for (int i = 0; i < 10; ++i) if (b[i] != 0) { isMapped = false; break; }
        if (isMapped && b[10] == 0xFF && b[11] == 0xFF) {
            return IsPublicIpv4Bytes(b + 12);
        }
        // Check ULA fc00::/7, link-local fe80::/10, multicast ff00::/8
        if ((b[0] & 0xFEu) == 0xFCu) return false;
        if (b[0] == 0xFEu && (b[1] & 0xC0u) == 0x80u) return false;
        if (b[0] == 0xFFu) return false;
        return true;
    }
    return false;
}

bool IsRfc1918PrivateIpv4(const std::string& ipLiteral) noexcept {
    in_addr v4{};
    if (inet_pton(AF_INET, ipLiteral.c_str(), &v4) != 1) return false;
    const uint8_t* b = reinterpret_cast<const uint8_t*>(&v4);
    return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
}

bool IsLoopbackIp(const std::string& ipLiteral) noexcept {
    in_addr v4{};
    if (inet_pton(AF_INET, ipLiteral.c_str(), &v4) == 1) {
        return reinterpret_cast<const uint8_t*>(&v4)[0] == 127;
    }
    in6_addr v6{};
    if (inet_pton(AF_INET6, ipLiteral.c_str(), &v6) == 1) {
        const uint8_t* b = v6.s6_addr;
        for (int i = 0; i < 15; ++i) if (b[i] != 0) return false;
        return b[15] == 1;
    }
    return false;
}

bool ParseRssOrAtomSafe(const std::string& xml, std::vector<FeedItem>* outItems, std::string* outErr) noexcept {
    if (!outItems) return false;
    outItems->clear();
    if (xml.find("<!DOCTYPE") != std::string::npos || xml.find("<!ENTITY") != std::string::npos ||
        xml.find("<!doctype") != std::string::npos || xml.find("<!entity") != std::string::npos) {
        if (outErr) *outErr = "XXE/DOCTYPE forbidden";
        return false;
    }

    auto extractTag = [](const std::string& block, const char* openTag, const char* closeTag) -> std::string {
        size_t a = block.find(openTag);
        if (a == std::string::npos) return {};
        a += std::strlen(openTag);
        size_t b = block.find(closeTag, a);
        if (b == std::string::npos) return {};
        std::string val = TrimAscii(block.substr(a, b - a));
        if (val.rfind("<![CDATA[", 0) == 0 && val.size() >= 12 && val.substr(val.size() - 3) == "]]>") {
            val = val.substr(9, val.size() - 12);
        }
        return val;
    };

    const char* itemOpen = (xml.find("<entry") != std::string::npos) ? "<entry" : "<item";
    const char* itemClose = (xml.find("<entry") != std::string::npos) ? "</entry>" : "</item>";
    size_t pos = 0;
    while (outItems->size() < 20) {
        size_t s = xml.find(itemOpen, pos);
        if (s == std::string::npos) break;
        size_t e = xml.find(itemClose, s);
        if (e == std::string::npos) break;
        std::string block = xml.substr(s, e - s);
        FeedItem fi{};
        fi.title = extractTag(block, "<title>", "</title>");
        fi.link = extractTag(block, "<link>", "</link>");
        if (!fi.title.empty()) outItems->push_back(std::move(fi));
        pos = e + std::strlen(itemClose);
    }
    return true;
}

ProviderDecodeResult ExtractCandidateJson(MagicProvider provider, const std::string& rawOutput) noexcept {
    ProviderDecodeResult res{};
    std::string trimmed = TrimAscii(rawOutput);
    if (trimmed.empty()) { res.errorMessage = "Empty provider output"; return res; }

    // 1. agy prioritizes structured_output.manifestJson over noisy response text
    if (provider == MagicProvider::Agy) {
        json::JsonValue outer;
        if (json::JsonValue::Parse(trimmed.data(), trimmed.size(), &outer) && outer.IsObject()) {
            const auto* so = outer.Find("structured_output");
            if (so && so->IsObject()) {
                std::string mj;
                if (so->Find("manifestJson") && so->Find("manifestJson")->TryGetUtf8(&mj) && !mj.empty()) {
                    trimmed = TrimAscii(mj);
                }
            }
        }
    }

    // 2. Strip single outer ```json ... ``` fence
    if (trimmed.rfind("```", 0) == 0) {
        size_t firstNl = trimmed.find('\n');
        size_t lastFence = trimmed.rfind("```");
        if (firstNl != std::string::npos && lastFence != std::string::npos && lastFence > firstNl) {
            trimmed = TrimAscii(trimmed.substr(firstNl + 1, lastFence - firstNl - 1));
        }
    }

    // 3. Check {"unsupported":true}
    json::JsonValue parsed;
    if (json::JsonValue::Parse(trimmed.data(), trimmed.size(), &parsed) && parsed.IsObject()) {
        bool unsup = false;
        if (parsed.Find("unsupported") && parsed.Find("unsupported")->TryGetBool(&unsup) && unsup) {
            res.ok = false;
            res.isUnsupported = true;
            res.errorMessage = "Request marked unsupported by provider";
            return res;
        }
        res.ok = true;
        res.candidateJson = std::move(trimmed);
        return res;
    }

    res.errorMessage = "Could not extract valid JSON object from provider output";
    return res;
}

std::vector<DetectedCliInfo> DetectLocalAgentClis() noexcept {
    std::vector<DetectedCliInfo> list;
    struct Spec { MagicProvider p; const wchar_t* name; const wchar_t* exe; bool blocked; };
    static constexpr Spec kSpecs[] = {
        { MagicProvider::Agy, L"agy", L"agy.exe", false },
        { MagicProvider::Codex, L"codex", L"codex.exe", false },
        { MagicProvider::Claude, L"claude", L"claude.exe", false },
        { MagicProvider::Kimi, L"kimi", L"kimi.exe", false },
        { MagicProvider::OpenCode, L"opencode", L"opencode.exe", true }
    };
    for (const auto& s : kSpecs) {
        DetectedCliInfo info{};
        info.provider = s.p;
        info.name = s.name;
        if (s.blocked) {
            info.availability = MagicAvailability::ShimUnsupported;
        } else if (FindExeInPath(s.exe, &info.displayPath)) {
            info.availability = MagicAvailability::Ready;
        } else {
            info.availability = MagicAvailability::Missing;
        }
        list.push_back(std::move(info));
    }
    return list;
}

GridSlot FindBestMagicSlot(const json::JsonValue& configDoc, MagicSize size) noexcept {
    GridSlot slot{};
    MagicSizeToGridSpan(size, &slot.spanCols, &slot.spanRows);

    struct RectG { int page, c0, r0, c1, r1; };
    std::vector<RectG> occupied;
    // Default V2 right-column cards always reserve Col -19..-1, Row 0..28 on Page 0
    occupied.push_back({ 0, -19, 0, 0, 29 });

    const auto* wg = configDoc.Find("Widgets");
    const auto* cards = wg ? wg->Find("Cards") : nullptr;
    if (cards && cards->IsArray()) {
        for (const auto& c : cards->arrVal) {
            bool en = true;
            if (const auto* v = c.Find("Enabled")) v->TryGetBool(&en);
            if (!en) continue;
            int pg = 0, col = -19, row = 0, sc = 19, sr = 9;
            if (const auto* v = c.Find("PageId")) v->TryGetInt(&pg);
            if (const auto* v = c.Find("Col")) v->TryGetInt(&col);
            if (const auto* v = c.Find("Row")) v->TryGetInt(&row);
            if (const auto* v = c.Find("SpanCols")) v->TryGetInt(&sc);
            if (const auto* v = c.Find("SpanRows")) v->TryGetInt(&sr);
            occupied.push_back({ pg, col, row, col + sc, row + sr });
        }
    }

    auto overlaps = [&](int page, int col, int row) {
        int c1 = col + slot.spanCols;
        int r1 = row + slot.spanRows;
        for (const auto& o : occupied) {
            if (o.page != page) continue;
            if (col < o.c1 && c1 > o.c0 && row < o.r1 && r1 > o.r0) return true;
        }
        return false;
    };

    const int candidateCols[2] = { -19, -39 };
    for (int page = 0; page < 4; ++page) {
        for (int col : candidateCols) {
            for (int row = 0; row <= 40; row += 10) {
                if (!overlaps(page, col, row)) {
                    slot.pageId = page;
                    slot.col = col;
                    slot.row = row;
                    return slot;
                }
            }
        }
    }
    return slot;
}

MagicWidgetService::MagicWidgetService() noexcept {
    InitializeCriticalSection(&m_cs);
}

MagicWidgetService::~MagicWidgetService() noexcept {
    DeleteCriticalSection(&m_cs);
}

bool MagicWidgetService::Initialize(const wchar_t* dataDir) noexcept {
    if (!dataDir || !*dataDir) return false;
    EnterCriticalSection(&m_cs);
    m_dataDir = dataDir;
    m_widgetsDir = m_dataDir + L"\\magic-widgets";
    CreateDirectoryW(m_dataDir.c_str(), nullptr);
    CreateDirectoryW(m_widgetsDir.c_str(), nullptr);
    LoadAllBundles();
    LeaveCriticalSection(&m_cs);
    return true;
}

bool MagicWidgetService::SaveWidgetBundle(const InstalledWidgetRecord& rec) noexcept {
    if (m_widgetsDir.empty() || rec.plan.widgetId.empty()) return false;
    wchar_t idW[64]{};
    json::Utf8ToWide(rec.plan.widgetId.c_str(), rec.plan.widgetId.size(), idW, _countof(idW));
    std::wstring dir = m_widgetsDir + L"\\" + idW;
    CreateDirectoryW(dir.c_str(), nullptr);

    // Save manifest.json
    json::JsonValue manDoc;
    if (json::JsonValue::Parse(rec.plan.canonicalManifestJson.data(), rec.plan.canonicalManifestJson.size(), &manDoc)) {
        json::WriteJsonFileAtomic((dir + L"\\manifest.json").c_str(), manDoc, 2);
    }

    // Save meta.json
    json::JsonValue meta = json::JsonValue::MakeObject();
    meta.Set("WidgetId", json::JsonValue::MakeString(rec.meta.widgetId));
    meta.Set("CardId", json::JsonValue::MakeString(rec.meta.cardId));
    meta.Set("Digest", json::JsonValue::MakeString(rec.meta.digest));
    meta.Set("Title", json::JsonValue::MakeString(rec.meta.title));
    meta.Set("Size", json::JsonValue::MakeInt(static_cast<int>(rec.meta.size)));
    meta.Set("Surface", json::JsonValue::MakeInt(static_cast<int>(rec.meta.surface)));
    meta.Set("Enabled", json::JsonValue::MakeBool(rec.meta.enabled));
    meta.Set("Order", json::JsonValue::MakeInt(rec.meta.order));
    meta.Set("TrippedDigest", json::JsonValue::MakeString(rec.meta.trippedDigest));
    meta.Set("TrippedReason", json::JsonValue::MakeString(rec.meta.trippedReason));
    return json::WriteJsonFileAtomic((dir + L"\\meta.json").c_str(), meta, 2);
}

void MagicWidgetService::LoadAllBundles() noexcept {
    m_records.clear();
    if (m_widgetsDir.empty()) return;
    std::wstring pat = m_widgetsDir + L"\\*";
    WIN32_FIND_DATAW fd{};
    HANDLE h = FindFirstFileW(pat.c_str(), &fd);
    if (h == INVALID_HANDLE_VALUE) return;

    do {
        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) continue;
        if (std::wcscmp(fd.cFileName, L".") == 0 || std::wcscmp(fd.cFileName, L"..") == 0) continue;
        std::wstring dir = m_widgetsDir + L"\\" + fd.cFileName;

        json::JsonValue manDoc, metaDoc;
        bool nf1 = false, nf2 = false;
        if (!json::ReadJsonFile((dir + L"\\manifest.json").c_str(), &manDoc, &nf1) || !manDoc.IsObject()) continue;

        std::string widUtf8;
        json::WideToUtf8(fd.cFileName, &widUtf8);
        std::string rawMan = manDoc.SerializePretty(0);
        auto comp = ValidateAndCompileManifest(rawMan, widUtf8);
        if (comp.outcome != MagicOutcome::Ok) continue;

        InstalledWidgetRecord rec{};
        rec.plan = std::move(comp.plan);
        rec.state = rec.plan.defaultState;
        rec.meta.widgetId = rec.plan.widgetId;
        rec.meta.cardId = "card-magic-" + rec.plan.widgetId.substr(0, 8);
        rec.meta.digest = rec.plan.digestSha256;
        rec.meta.title = rec.plan.title;
        rec.meta.size = rec.plan.size;
        rec.meta.surface = rec.plan.surface;
        rec.meta.enabled = true;

        if (json::ReadJsonFile((dir + L"\\meta.json").c_str(), &metaDoc, &nf2) && metaDoc.IsObject()) {
            if (const auto* v = metaDoc.Find("CardId")) v->TryGetUtf8(&rec.meta.cardId);
            if (const auto* v = metaDoc.Find("Enabled")) v->TryGetBool(&rec.meta.enabled);
            if (const auto* v = metaDoc.Find("Order")) v->TryGetInt(&rec.meta.order);
            if (const auto* v = metaDoc.Find("TrippedDigest")) v->TryGetUtf8(&rec.meta.trippedDigest);
            if (const auto* v = metaDoc.Find("TrippedReason")) v->TryGetUtf8(&rec.meta.trippedReason);
        }

        // Auto-heal legacy WPF MagicWidgetRenderer cctor trips (matches v2.4.2 #167)
        if (!rec.meta.trippedDigest.empty() && rec.meta.trippedReason.find("TypeInitialization") != std::string::npos) {
            rec.meta.trippedDigest.clear();
            rec.meta.trippedReason.clear();
        }
        if (!rec.meta.trippedDigest.empty() && rec.meta.trippedDigest == rec.plan.digestSha256) {
            rec.health = MagicHealth::Tripped;
        }
        m_records.push_back(std::move(rec));
    } while (FindNextFileW(h, &fd) && m_records.size() < 32);

    FindClose(h);
}

MagicOutcome MagicWidgetService::InstallManifest(const std::string& rawManifestJson, std::string* outWidgetId, std::string* outErr) noexcept {
    EnterCriticalSection(&m_cs);
    if (m_records.size() >= 16) {
        LeaveCriticalSection(&m_cs);
        if (outErr) *outErr = "Maximum installed Magic Widgets reached";
        return MagicOutcome::LimitReached;
    }
    std::string wid = GenerateWidgetIdHex();
    auto comp = ValidateAndCompileManifest(rawManifestJson, wid);
    if (comp.outcome != MagicOutcome::Ok) {
        LeaveCriticalSection(&m_cs);
        if (outErr) *outErr = comp.errorMessage;
        return comp.outcome;
    }
    InstalledWidgetRecord rec{};
    rec.plan = std::move(comp.plan);
    rec.state = rec.plan.defaultState;
    rec.meta.widgetId = rec.plan.widgetId;
    rec.meta.cardId = "card-magic-" + rec.plan.widgetId.substr(0, 8);
    rec.meta.digest = rec.plan.digestSha256;
    rec.meta.title = rec.plan.title;
    rec.meta.size = rec.plan.size;
    rec.meta.surface = rec.plan.surface;
    rec.meta.enabled = true;
    rec.health = MagicHealth::Healthy;

    SaveWidgetBundle(rec);
    if (outWidgetId) *outWidgetId = rec.plan.widgetId;
    m_records.push_back(std::move(rec));
    LeaveCriticalSection(&m_cs);
    return MagicOutcome::Ok;
}

void MagicWidgetService::PruneCardFromConfig(const std::string& widgetId) noexcept {
    if (m_dataDir.empty() || widgetId.empty()) return;
    wchar_t cfgPath[MAX_PATH]{};
    std::swprintf(cfgPath, _countof(cfgPath), L"%s\\config.json", m_dataDir.c_str());
    json::JsonValue doc;
    bool nf = false;
    if (!json::ReadJsonFile(cfgPath, &doc, &nf) || !doc.IsObject()) return;
    auto* wg = doc.Find("Widgets");
    auto* cards = wg ? wg->Find("Cards") : nullptr;
    if (!cards || !cards->IsArray()) return;
    bool removed = false;
    auto& arr = cards->arrVal;
    for (auto it = arr.begin(); it != arr.end();) {
        std::string mid;
        if (it->IsObject() && it->Find("MagicWidgetId") && it->Find("MagicWidgetId")->TryGetUtf8(&mid) &&
            _stricmp(mid.c_str(), widgetId.c_str()) == 0) {
            it = arr.erase(it);
            removed = true;
        } else {
            ++it;
        }
    }
    if (removed) {
        json::WriteJsonFileAtomic(cfgPath, doc, 2);
    }
}

MagicOutcome MagicWidgetService::RemoveWidget(const std::string& widgetId) noexcept {
    EnterCriticalSection(&m_cs);
    for (auto it = m_records.begin(); it != m_records.end(); ++it) {
        if (_stricmp(it->plan.widgetId.c_str(), widgetId.c_str()) == 0) {
            wchar_t idW[64]{};
            json::Utf8ToWide(widgetId.c_str(), widgetId.size(), idW, _countof(idW));
            std::wstring dir = m_widgetsDir + L"\\" + idW;
            DeleteFileW((dir + L"\\manifest.json").c_str());
            DeleteFileW((dir + L"\\meta.json").c_str());
            DeleteFileW((dir + L"\\state.json").c_str());
            RemoveDirectoryW(dir.c_str());
            m_records.erase(it);
            PruneCardFromConfig(widgetId);
            LeaveCriticalSection(&m_cs);
            return MagicOutcome::Ok;
        }
    }
    LeaveCriticalSection(&m_cs);
    return MagicOutcome::NotFound;
}

int MagicWidgetService::SelfHealOrphanDesktopCards(const wchar_t* configDir) noexcept {
    if (!configDir || !*configDir) return 0;
    EnterCriticalSection(&m_cs);
    wchar_t cfgPath[MAX_PATH]{};
    std::swprintf(cfgPath, _countof(cfgPath), L"%s\\config.json", configDir);
    json::JsonValue doc;
    bool nf = false;
    if (!json::ReadJsonFile(cfgPath, &doc, &nf) || !doc.IsObject()) {
        doc = json::JsonValue::MakeObject();
    }
    auto& wg = doc.EnsureObject("Widgets");
    if (!wg.Find("Cards") || !wg.Find("Cards")->IsArray()) {
        wg.Set("Cards", json::JsonValue::MakeArray());
    }
    auto* cards = wg.Find("Cards");

    int healed = 0;
    for (const auto& rec : m_records) {
        if (rec.meta.surface != MagicSurface::Widget || !rec.meta.enabled) continue;
        bool exists = false;
        for (auto& c : cards->arrVal) {
            std::string mid;
            if (c.Find("MagicWidgetId") && c.Find("MagicWidgetId")->TryGetUtf8(&mid) &&
                _stricmp(mid.c_str(), rec.plan.widgetId.c_str()) == 0) {
                exists = true;
                int sc = 0, sr = 0;
                if (c.Find("SpanCols")) c.Find("SpanCols")->TryGetInt(&sc);
                if (c.Find("SpanRows")) c.Find("SpanRows")->TryGetInt(&sr);
                if (sc <= 0 || sr <= 0) {
                    MagicSizeToGridSpan(rec.plan.size, &sc, &sr);
                    c.Set("SpanCols", json::JsonValue::MakeInt(sc));
                    c.Set("SpanRows", json::JsonValue::MakeInt(sr));
                    c.Set("Width", json::JsonValue::MakeNumber(sc * 16.0));
                    c.Set("Height", json::JsonValue::MakeNumber(sr * 16.0));
                    ++healed;
                }
                break;
            }
        }
        if (!exists) {
            GridSlot slot = FindBestMagicSlot(doc, rec.plan.size);
            json::JsonValue card = json::JsonValue::MakeObject();
            card.Set("Id", json::JsonValue::MakeString(rec.meta.cardId));
            card.Set("Type", json::JsonValue::MakeString("MagicWidget"));
            card.Set("Enabled", json::JsonValue::MakeBool(true));
            card.Set("PageId", json::JsonValue::MakeInt(slot.pageId));
            card.Set("Col", json::JsonValue::MakeInt(slot.col));
            card.Set("Row", json::JsonValue::MakeInt(slot.row));
            card.Set("SpanCols", json::JsonValue::MakeInt(slot.spanCols));
            card.Set("SpanRows", json::JsonValue::MakeInt(slot.spanRows));
            card.Set("Width", json::JsonValue::MakeNumber(slot.spanCols * 16.0));
            card.Set("Height", json::JsonValue::MakeNumber(slot.spanRows * 16.0));
            card.Set("Opacity", json::JsonValue::MakeNumber(0.80));
            card.Set("MagicWidgetId", json::JsonValue::MakeString(rec.plan.widgetId));
            cards->arrVal.push_back(std::move(card));
            ++healed;
        }
    }

    if (healed > 0) {
        json::WriteJsonFileAtomic(cfgPath, doc, 2);
    }
    LeaveCriticalSection(&m_cs);
    return healed;
}

InstalledWidgetRecord* MagicWidgetService::FindById(const std::string& widgetId) noexcept {
    for (auto& r : m_records) {
        if (_stricmp(r.plan.widgetId.c_str(), widgetId.c_str()) == 0) return &r;
    }
    return nullptr;
}

const InstalledWidgetRecord* MagicWidgetService::FindById(const std::string& widgetId) const noexcept {
    for (const auto& r : m_records) {
        if (_stricmp(r.plan.widgetId.c_str(), widgetId.c_str()) == 0) return &r;
    }
    return nullptr;
}

void MagicWidgetService::ReportRenderFault(const std::string& widgetId, const std::string& reason, int64_t nowMs) noexcept {
    EnterCriticalSection(&m_cs);
    auto* r = FindById(widgetId);
    if (!r) { LeaveCriticalSection(&m_cs); return; }
    if (r->firstFaultTickMs == 0 || (nowMs - r->firstFaultTickMs) > 60000) {
        r->firstFaultTickMs = nowMs;
        r->faultCountInWindow = 1;
    } else {
        ++r->faultCountInWindow;
    }
    if (r->faultCountInWindow >= 3) {
        r->health = MagicHealth::Tripped;
        r->meta.trippedDigest = r->plan.digestSha256;
        r->meta.trippedReason = reason;
        SaveWidgetBundle(*r);
    } else {
        r->health = MagicHealth::Degraded;
    }
    LeaveCriticalSection(&m_cs);
}

bool MagicWidgetService::RetryTrippedWidget(const std::string& widgetId) noexcept {
    EnterCriticalSection(&m_cs);
    auto* r = FindById(widgetId);
    if (!r) { LeaveCriticalSection(&m_cs); return false; }
    r->health = MagicHealth::Healthy;
    r->faultCountInWindow = 0;
    r->firstFaultTickMs = 0;
    r->meta.trippedDigest.clear();
    r->meta.trippedReason.clear();
    SaveWidgetBundle(*r);
    LeaveCriticalSection(&m_cs);
    return true;
}

bool MagicWidgetService::RetryIfTripped(const std::string& widgetId) noexcept {
    EnterCriticalSection(&m_cs);
    auto* r = FindById(widgetId);
    if (!r || r->health != MagicHealth::Tripped) { LeaveCriticalSection(&m_cs); return false; }
    r->health = MagicHealth::Healthy;
    r->faultCountInWindow = 0;
    r->firstFaultTickMs = 0;
    r->meta.trippedDigest.clear();
    r->meta.trippedReason.clear();
    SaveWidgetBundle(*r);
    LeaveCriticalSection(&m_cs);
    return true;
}

bool MagicWidgetService::DispatchWidgetClick(const std::string& widgetId, const std::string& nodeId, int64_t nowUtcUnixMs) noexcept {
    EnterCriticalSection(&m_cs);
    auto* r = FindById(widgetId);
    bool ok = false;
    if (r && r->health != MagicHealth::Tripped) {
        ok = DispatchClickByNodeId(r->plan, &r->state, nodeId, nowUtcUnixMs);
    }
    LeaveCriticalSection(&m_cs);
    return ok;
}

bool MagicWidgetService::PatchWidgetState(const std::string& widgetId, const json::JsonValue& patchObj) noexcept {
    if (!patchObj.IsObject()) return false;
    EnterCriticalSection(&m_cs);
    auto* r = FindById(widgetId);
    if (!r) { LeaveCriticalSection(&m_cs); return false; }
    for (const auto& kv : patchObj.objVal) {
        if (kv.second.IsNumber()) r->state.values[kv.first] = MagicValue::MakeNumber(kv.second.numVal);
        else if (kv.second.IsBool()) r->state.values[kv.first] = MagicValue::MakeBool(kv.second.boolVal);
        else if (kv.second.IsString()) r->state.values[kv.first] = MagicValue::MakeString(kv.second.strVal);
    }
    LeaveCriticalSection(&m_cs);
    return true;
}

std::vector<WidgetApiSummary> MagicWidgetService::SnapshotSummaries() const noexcept {
    std::vector<WidgetApiSummary> out;
    EnterCriticalSection(&m_cs);
    out.reserve(m_records.size());
    for (const auto& rec : m_records) {
        out.push_back(WidgetApiSummary{ rec.plan.widgetId, rec.plan.title, rec.meta.enabled, rec.health });
    }
    LeaveCriticalSection(&m_cs);
    return out;
}

bool MagicWidgetService::TryBuildRenderSnapshot(const std::string& widgetId, int64_t nowUtcUnixMs,
                                                MagicRenderNode* outTree, std::string* outAccentHex,
                                                MagicHealth* outHealth) const noexcept {
    EnterCriticalSection(&m_cs);
    const auto* r = FindById(widgetId);
    if (!r) {
        LeaveCriticalSection(&m_cs);
        return false;
    }
    if (outHealth) *outHealth = r->health;
    if (outAccentHex) *outAccentHex = r->plan.accentColor;
    if (outTree && r->health != MagicHealth::Tripped) {
        *outTree = BuildRenderTree(r->plan, r->state, nowUtcUnixMs);
    }
    LeaveCriticalSection(&m_cs);
    return true;
}

bool MagicWidgetService::TickCountdowns(int64_t nowUtcUnixMs) noexcept {
    bool any = false;
    EnterCriticalSection(&m_cs);
    for (auto& r : m_records) {
        if (AdvanceCountdownCompletions(&r.state, nowUtcUnixMs)) any = true;
        for (const auto& kv : r.state.values) {
            if (kv.second.kind == MagicValKind::Timer && kv.second.timerVal.isRunning) {
                any = true;
            }
        }
    }
    LeaveCriticalSection(&m_cs);
    return any;
}

} // namespace tao::magic
