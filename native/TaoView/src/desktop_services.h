#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>
#include <vector>

namespace tao::services {

// === Live Open-Meteo Weather Service ===
struct WeatherSnapshot {
    bool valid = false;
    std::wstring city = L"本地";
    std::wstring condition = L"多云";
    double tempC = 22.0;
    double highC = 26.0;
    double lowC = 17.0;
    int humidityPct = 55;
    int weatherCode = 2;
};

const wchar_t* WmoCodeToChinese(int code) noexcept;
bool FetchWeatherOpenMeteo(const wchar_t* cityQuery, WeatherSnapshot* out) noexcept;

// === Local QuickNotes + GitHub Sync Service ===
struct QuickNoteEntry {
    std::string id;
    std::string title;
    std::string content;
    std::string createdAtUtc;
    std::string updatedAtUtc;
};

struct NotesSyncConfig {
    bool enabled = false;
    std::string repository;
    std::string branch = "main";
    std::string filePath = "taoview-notes.json";
    std::string encryptedTokenBase64;
    std::string preferredRoute = "auto";
    std::string customProxyBaseUrl;
};

bool LoadLocalNotes(const wchar_t* dataDir, std::vector<QuickNoteEntry>* outNotes) noexcept;
bool SaveLocalNotes(const wchar_t* dataDir, const std::vector<QuickNoteEntry>& notes) noexcept;

// Exact 1:1 security & format parity with v2.4.x GitHubNotesSyncService:
bool TryNormalizeCustomBaseUrl(const std::string& rawUrl, std::string* outNormalized) noexcept;
std::string BuildRouteSettingsKey(const NotesSyncConfig& cfg) noexcept;
std::string SerializeNotesEnvelope(const std::vector<QuickNoteEntry>& notes) noexcept;
bool TryDeserializeNotesEnvelope(const std::string& jsonText, std::vector<QuickNoteEntry>* outNotes) noexcept;
bool SyncNotesWithGitHub(const NotesSyncConfig& cfg, std::vector<QuickNoteEntry>* inOutNotes, std::string* outStatus) noexcept;

// === Herdr Quota / Agents + Local Coding Tokens Service ===
struct HerdrProviderQuota {
    std::wstring provider;
    int usedPercent = 0;
    std::wstring resetLabel;
};

struct HerdrAgentInfo {
    std::wstring name;
    std::wstring status; // L"working" | L"idle"
    double tokensPerSec = 0.0;
};

struct HerdrSnapshot {
    bool installed = false;
    std::vector<HerdrProviderQuota> quotas;
    std::vector<HerdrAgentInfo> agents;
    double totalTokensPerSec = 0.0;
};

struct CodingTokensSnapshot {
    uint64_t todayTokens = 0;
    uint64_t monthTokens = 0;
    uint64_t totalTokens = 0;
    int activeSources = 0;
};

HerdrSnapshot ProbeHerdrStatus() noexcept;
CodingTokensSnapshot CollectLocalCodingTokens() noexcept;

} // namespace tao::services
