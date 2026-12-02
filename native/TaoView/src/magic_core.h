#pragma once
#include "magic_contracts.h"
#include "magic_expr.h"
#include "magic_validator.h"
#include "json_value.h"
#include <string>
#include <vector>

namespace tao::magic {

// === MagicReducer ===
bool AdvanceCountdownCompletions(MagicStateBag* state, int64_t nowUtcUnixMs) noexcept;
bool DispatchClickByNodeId(const MagicCompiledPlan& plan, MagicStateBag* state, const std::string& nodeId, int64_t nowUtcUnixMs) noexcept;
MagicRenderNode BuildRenderTree(const MagicCompiledPlan& plan, const MagicStateBag& state, int64_t nowUtcUnixMs) noexcept;

// === MagicSourceBroker SSRF IP Guard & Feed Parsing ===
bool IsPublicGlobalUnicastIp(const std::string& ipLiteral) noexcept;
bool IsRfc1918PrivateIpv4(const std::string& ipLiteral) noexcept;
bool IsLoopbackIp(const std::string& ipLiteral) noexcept;

struct FeedItem {
    std::string title;
    std::string link;
};
// XXE-safe minimal RSS 2.0 / Atom parser (rejects <!DOCTYPE / <!ENTITY)
bool ParseRssOrAtomSafe(const std::string& xml, std::vector<FeedItem>* outItems, std::string* outErr = nullptr) noexcept;

// === MagicProviderAdapters & AgentCliService ===
struct ProviderDecodeResult {
    bool ok = false;
    bool isUnsupported = false;
    std::string candidateJson;
    std::string errorMessage;
};

ProviderDecodeResult ExtractCandidateJson(MagicProvider provider, const std::string& rawOutput) noexcept;

struct DetectedCliInfo {
    MagicProvider provider = MagicProvider::Auto;
    std::wstring name;
    MagicAvailability availability = MagicAvailability::Missing;
    std::wstring displayPath;
};

std::vector<DetectedCliInfo> DetectLocalAgentClis() noexcept;

// === MagicPlacement ===
struct GridSlot {
    int pageId = 0;
    int col = -19;
    int row = 30;
    int spanCols = 9;
    int spanRows = 9;
};

// Finds non-overlapping micro-grid slot avoiding default right-column cards (Row 0..28 at Col -19..-1)
GridSlot FindBestMagicSlot(const json::JsonValue& configDoc, MagicSize size) noexcept;

// === MagicStore + MagicWidgetService (Circuit Breaker + v2.4.2 Orphan DesktopCardConfig Self-Heal) ===
struct InstalledWidgetRecord {
    MagicCompiledPlan plan{};
    MagicWidgetMeta meta{};
    MagicStateBag state{};
    MagicHealth health = MagicHealth::Healthy;
    int faultCountInWindow = 0;
    int64_t firstFaultTickMs = 0;
};

struct WidgetApiSummary {
    std::string id;
    std::string title;
    bool enabled = true;
    MagicHealth health = MagicHealth::Healthy;
};

class MagicWidgetService {
public:
    MagicWidgetService() noexcept;
    ~MagicWidgetService() noexcept;
    MagicWidgetService(const MagicWidgetService&) = delete;
    MagicWidgetService& operator=(const MagicWidgetService&) = delete;

    bool Initialize(const wchar_t* dataDir) noexcept;

    MagicOutcome InstallManifest(const std::string& rawManifestJson, std::string* outWidgetId, std::string* outErr = nullptr) noexcept;
    MagicOutcome RemoveWidget(const std::string& widgetId) noexcept;

    // v2.4.2 Orphan DesktopCardConfig self-heal: ensures every enabled MagicWidget has a valid card entry in config.json
    int SelfHealOrphanDesktopCards(const wchar_t* configDir) noexcept;

    // Circuit breaker: 3 render faults within 60s -> Tripped; Retry resets to Healthy
    void ReportRenderFault(const std::string& widgetId, const std::string& reason, int64_t nowMs) noexcept;
    bool RetryTrippedWidget(const std::string& widgetId) noexcept;
    bool RetryIfTripped(const std::string& widgetId) noexcept;

    bool DispatchWidgetClick(const std::string& widgetId, const std::string& nodeId, int64_t nowUtcUnixMs) noexcept;
    bool PatchWidgetState(const std::string& widgetId, const json::JsonValue& patchObj) noexcept;

    std::vector<WidgetApiSummary> SnapshotSummaries() const noexcept;
    bool TryBuildRenderSnapshot(const std::string& widgetId, int64_t nowUtcUnixMs,
                                MagicRenderNode* outTree, std::string* outAccentHex, MagicHealth* outHealth) const noexcept;

    const std::vector<InstalledWidgetRecord>& Records() const noexcept { return m_records; }
    InstalledWidgetRecord* FindById(const std::string& widgetId) noexcept;
    const InstalledWidgetRecord* FindById(const std::string& widgetId) const noexcept;
    bool TickCountdowns(int64_t nowUtcUnixMs) noexcept;

private:
    bool SaveWidgetBundle(const InstalledWidgetRecord& rec) noexcept;
    void LoadAllBundles() noexcept;
    void PruneCardFromConfig(const std::string& widgetId) noexcept;

    mutable CRITICAL_SECTION m_cs{};
    std::wstring m_dataDir;
    std::wstring m_widgetsDir;
    std::vector<InstalledWidgetRecord> m_records;
};

} // namespace tao::magic
