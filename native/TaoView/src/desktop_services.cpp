#include "desktop_services.h"
#include "json_value.h"
#include "dpapi_helper.h"
#include <winhttp.h>
#include <shlobj.h>
#include <cstdio>
#include <cstring>
#include <cwctype>

namespace tao::services {

namespace {

bool HttpGetUtf8(const wchar_t* host, INTERNET_PORT port, bool useTls,
                 const wchar_t* path, const wchar_t* extraHeaders,
                 std::string* outBody, DWORD* outStatusCode = nullptr) noexcept {
    if (!host || !path || !outBody) return false;
    outBody->clear();

    HINTERNET hSess = WinHttpOpen(L"TaoView/3.2", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                                  WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSess) return false;
    WinHttpSetTimeouts(hSess, 4000, 4000, 4000, 6000);

    HINTERNET hConn = WinHttpConnect(hSess, host, port, 0);
    if (!hConn) { WinHttpCloseHandle(hSess); return false; }

    DWORD flags = useTls ? WINHTTP_FLAG_SECURE : 0;
    HINTERNET hReq = WinHttpOpenRequest(hConn, L"GET", path, nullptr, WINHTTP_NO_REFERER,
                                        WINHTTP_DEFAULT_ACCEPT_TYPES, flags);
    if (!hReq) { WinHttpCloseHandle(hConn); WinHttpCloseHandle(hSess); return false; }

    if (extraHeaders && *extraHeaders) {
        WinHttpAddRequestHeaders(hReq, extraHeaders, static_cast<DWORD>(-1L), WINHTTP_ADDREQ_FLAG_ADD);
    }

    bool ok = false;
    if (WinHttpSendRequest(hReq, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
        WinHttpReceiveResponse(hReq, nullptr)) {
        DWORD status = 0, stSz = sizeof(status);
        WinHttpQueryHeaders(hReq, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                            WINHTTP_HEADER_NAME_BY_INDEX, &status, &stSz, WINHTTP_NO_HEADER_INDEX);
        if (outStatusCode) *outStatusCode = status;
        if (status >= 200 && status < 300) {
            char buf[4096];
            DWORD avail = 0;
            while (WinHttpQueryDataAvailable(hReq, &avail) && avail > 0 && outBody->size() < 512 * 1024) {
                DWORD toRead = avail < sizeof(buf) ? avail : static_cast<DWORD>(sizeof(buf));
                DWORD got = 0;
                if (!WinHttpReadData(hReq, buf, toRead, &got) || got == 0) break;
                outBody->append(buf, got);
            }
            ok = true;
        }
    }

    WinHttpCloseHandle(hReq);
    WinHttpCloseHandle(hConn);
    WinHttpCloseHandle(hSess);
    return ok;
}

bool IsPrivateOrLoopbackHostA(const std::string& host) noexcept {
    if (host.empty()) return true;
    if (_stricmp(host.c_str(), "localhost") == 0) return true;
    if (host.size() >= 6 && _stricmp(host.c_str() + host.size() - 6, ".local") == 0) return true;
    if (host.find(':') != std::string::npos) return true; // IPv6 literal

    // Reject IPv4 literals (private or public literals are blocked for custom proxy hostnames)
    bool allIpChars = true;
    for (char c : host) {
        if (!((c >= '0' && c <= '9') || c == '.')) { allIpChars = false; break; }
    }
    if (allIpChars) return true;
    return false;
}

void GetIsoUtcNow(std::string* out) noexcept {
    SYSTEMTIME st{};
    GetSystemTime(&st);
    char buf[40];
    std::snprintf(buf, sizeof(buf), "%04u-%02u-%02uT%02u:%02u:%02uZ",
                  st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    *out = buf;
}

} // namespace

const wchar_t* WmoCodeToChinese(int code) noexcept {
    if (code == 0) return L"晴";
    if (code == 1 || code == 2) return L"多云";
    if (code == 3) return L"阴";
    if (code == 45 || code == 48) return L"雾";
    if (code >= 51 && code <= 57) return L"毛毛雨";
    if (code >= 61 && code <= 67) return L"雨";
    if (code >= 71 && code <= 77) return L"雪";
    if (code >= 80 && code <= 82) return L"阵雨";
    if (code >= 95) return L"雷阵雨";
    return L"多云";
}

bool FetchWeatherOpenMeteo(const wchar_t* cityQuery, WeatherSnapshot* out) noexcept {
    if (!out) return false;
    double lat = 39.9042, lon = 116.4074;
    std::wstring resolvedCity = L"北京";

    if (cityQuery && *cityQuery && _wcsicmp(cityQuery, L"auto") != 0) {
        std::string cityUtf8;
        if (json::WideToUtf8(cityQuery, &cityUtf8) && !cityUtf8.empty()) {
            std::wstring path = L"/v1/search?count=1&language=zh&format=json&name=";
            for (unsigned char ch : cityUtf8) {
                wchar_t enc[8];
                if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_') {
                    path.push_back(static_cast<wchar_t>(ch));
                } else {
                    std::swprintf(enc, _countof(enc), L"%%%02X", ch);
                    path += enc;
                }
            }
            std::string geoBody;
            if (HttpGetUtf8(L"geocoding-api.open-meteo.com", INTERNET_DEFAULT_HTTPS_PORT, true, path.c_str(), nullptr, &geoBody)) {
                json::JsonValue doc;
                if (json::JsonValue::Parse(geoBody.data(), geoBody.size(), &doc)) {
                    const auto* arr = doc.Find("results");
                    if (arr && arr->IsArray() && !arr->arrVal.empty()) {
                        const auto& r0 = arr->arrVal[0];
                        double la = 0, lo = 0;
                        if (r0.Find("latitude") && r0.Find("latitude")->TryGetDouble(&la) &&
                            r0.Find("longitude") && r0.Find("longitude")->TryGetDouble(&lo)) {
                            lat = la;
                            lon = lo;
                            wchar_t nm[64]{};
                            if (r0.Find("name") && r0.Find("name")->TryGetWide(nm, _countof(nm))) {
                                resolvedCity = nm;
                            }
                        }
                    }
                }
            }
        }
    }

    wchar_t wPath[256];
    std::swprintf(wPath, _countof(wPath),
        L"/v1/forecast?latitude=%.4f&longitude=%.4f&current=temperature_2m,relative_humidity_2m,weather_code&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1",
        lat, lon);
    std::string body;
    if (!HttpGetUtf8(L"api.open-meteo.com", INTERNET_DEFAULT_HTTPS_PORT, true, wPath, nullptr, &body)) {
        return false;
    }

    json::JsonValue doc;
    if (!json::JsonValue::Parse(body.data(), body.size(), &doc) || !doc.IsObject()) return false;
    const auto* cur = doc.Find("current");
    if (!cur || !cur->IsObject()) return false;

    out->city = resolvedCity;
    if (const auto* t = cur->Find("temperature_2m")) t->TryGetDouble(&out->tempC);
    if (const auto* h = cur->Find("relative_humidity_2m")) h->TryGetInt(&out->humidityPct);
    if (const auto* wc = cur->Find("weather_code")) wc->TryGetInt(&out->weatherCode);
    out->condition = WmoCodeToChinese(out->weatherCode);

    out->highC = out->tempC + 3.0;
    out->lowC = out->tempC - 4.0;
    if (const auto* daily = doc.Find("daily"); daily && daily->IsObject()) {
        if (const auto* hi = daily->Find("temperature_2m_max"); hi && hi->IsArray() && !hi->arrVal.empty()) {
            hi->arrVal[0].TryGetDouble(&out->highC);
        }
        if (const auto* lo = daily->Find("temperature_2m_min"); lo && lo->IsArray() && !lo->arrVal.empty()) {
            lo->arrVal[0].TryGetDouble(&out->lowC);
        }
    }
    out->valid = true;
    return true;
}

bool LoadLocalNotes(const wchar_t* dataDir, std::vector<QuickNoteEntry>* outNotes) noexcept {
    if (!dataDir || !outNotes) return false;
    outNotes->clear();
    wchar_t path[MAX_PATH]{};
    std::swprintf(path, _countof(path), L"%s\\notes.json", dataDir);
    json::JsonValue doc;
    bool notFound = false;
    if (!json::ReadJsonFile(path, &doc, &notFound)) return notFound;
    if (doc.IsArray()) {
        for (const auto& item : doc.arrVal) {
            if (!item.IsObject()) continue;
            QuickNoteEntry n{};
            if (const auto* v = item.Find("Id")) v->TryGetUtf8(&n.id);
            if (const auto* v = item.Find("Title")) v->TryGetUtf8(&n.title);
            if (const auto* v = item.Find("Content")) v->TryGetUtf8(&n.content);
            if (const auto* v = item.Find("CreatedAtUtc")) v->TryGetUtf8(&n.createdAtUtc);
            if (const auto* v = item.Find("UpdatedAtUtc")) v->TryGetUtf8(&n.updatedAtUtc);
            if (!n.id.empty() || !n.content.empty()) outNotes->push_back(std::move(n));
        }
        return true;
    }
    if (doc.IsObject()) {
        std::string text = doc.SerializePretty(0);
        return TryDeserializeNotesEnvelope(text, outNotes);
    }
    return false;
}

bool SaveLocalNotes(const wchar_t* dataDir, const std::vector<QuickNoteEntry>& notes) noexcept {
    if (!dataDir) return false;
    CreateDirectoryW(dataDir, nullptr);
    wchar_t path[MAX_PATH]{};
    std::swprintf(path, _countof(path), L"%s\\notes.json", dataDir);
    json::JsonValue arr = json::JsonValue::MakeArray();
    for (const auto& n : notes) {
        json::JsonValue o = json::JsonValue::MakeObject();
        o.Set("Id", json::JsonValue::MakeString(n.id));
        o.Set("Title", json::JsonValue::MakeString(n.title));
        o.Set("Content", json::JsonValue::MakeString(n.content));
        o.Set("CreatedAtUtc", json::JsonValue::MakeString(n.createdAtUtc));
        o.Set("UpdatedAtUtc", json::JsonValue::MakeString(n.updatedAtUtc));
        arr.arrVal.push_back(std::move(o));
    }
    return json::WriteJsonFileAtomic(path, arr, 2);
}

bool TryNormalizeCustomBaseUrl(const std::string& rawUrl, std::string* outNormalized) noexcept {
    if (outNormalized) outNormalized->clear();
    if (rawUrl.empty()) return false;
    std::string s = rawUrl;
    while (!s.empty() && (s.front() == ' ' || s.front() == '\t')) s.erase(s.begin());
    while (!s.empty() && (s.back() == ' ' || s.back() == '\t' || s.back() == '/')) s.pop_back();
    if (s.size() < 9 || _strnicmp(s.c_str(), "https://", 8) != 0) return false;

    std::string rest = s.substr(8);
    size_t slash = rest.find('/');
    std::string authority = (slash == std::string::npos) ? rest : rest.substr(0, slash);
    if (authority.find('@') != std::string::npos) return false; // reject userinfo
    std::string host = authority;
    size_t colon = authority.find(':');
    if (colon != std::string::npos) {
        std::string portStr = authority.substr(colon + 1);
        if (portStr != "443") return false;
        host = authority.substr(0, colon);
    }
    if (IsPrivateOrLoopbackHostA(host) || host.find('.') == std::string::npos) return false;
    if (outNormalized) *outNormalized = s;
    return true;
}

std::string BuildRouteSettingsKey(const NotesSyncConfig& cfg) noexcept {
    return cfg.preferredRoute + "|" + cfg.customProxyBaseUrl + "|" + cfg.repository + "|" + cfg.branch + "|" + cfg.filePath;
}

std::string SerializeNotesEnvelope(const std::vector<QuickNoteEntry>& notes) noexcept {
    json::JsonValue env = json::JsonValue::MakeObject();
    env.Set("schemaVersion", json::JsonValue::MakeInt(1));
    std::string nowIso;
    GetIsoUtcNow(&nowIso);
    env.Set("updatedAtUtc", json::JsonValue::MakeString(nowIso));
    json::JsonValue arr = json::JsonValue::MakeArray();
    for (const auto& n : notes) {
        json::JsonValue o = json::JsonValue::MakeObject();
        o.Set("id", json::JsonValue::MakeString(n.id));
        o.Set("title", json::JsonValue::MakeString(n.title));
        o.Set("content", json::JsonValue::MakeString(n.content));
        o.Set("createdAtUtc", json::JsonValue::MakeString(n.createdAtUtc));
        o.Set("updatedAtUtc", json::JsonValue::MakeString(n.updatedAtUtc));
        arr.arrVal.push_back(std::move(o));
    }
    env.Set("notes", std::move(arr));
    return env.SerializePretty(2);
}

bool TryDeserializeNotesEnvelope(const std::string& jsonText, std::vector<QuickNoteEntry>* outNotes) noexcept {
    if (!outNotes) return false;
    outNotes->clear();
    json::JsonValue doc;
    if (!json::JsonValue::Parse(jsonText.data(), jsonText.size(), &doc) || !doc.IsObject()) {
        return false;
    }
    // Fail closed if required `notes` array is absent (matches v2.4.x corrupt envelope test)
    const auto* arr = doc.Find("notes");
    if (!arr || !arr->IsArray()) return false;

    for (const auto& item : arr->arrVal) {
        if (!item.IsObject()) return false;
        QuickNoteEntry n{};
        if (const auto* v = item.Find("id")) v->TryGetUtf8(&n.id);
        if (const auto* v = item.Find("title")) v->TryGetUtf8(&n.title);
        if (const auto* v = item.Find("content")) v->TryGetUtf8(&n.content);
        if (const auto* v = item.Find("createdAtUtc")) v->TryGetUtf8(&n.createdAtUtc);
        if (const auto* v = item.Find("updatedAtUtc")) v->TryGetUtf8(&n.updatedAtUtc);
        outNotes->push_back(std::move(n));
    }
    return true;
}

bool SyncNotesWithGitHub(const NotesSyncConfig& cfg, std::vector<QuickNoteEntry>* inOutNotes, std::string* outStatus) noexcept {
    if (!cfg.enabled || cfg.repository.empty() || !inOutNotes) {
        if (outStatus) *outStatus = "Sync disabled or repository empty";
        return false;
    }
    std::string token = sec::UnprotectFromBase64(cfg.encryptedTokenBase64);
    if (token.empty()) {
        if (outStatus) *outStatus = "Missing DPAPI GitHub token";
        return false;
    }

    wchar_t repoW[128]{}, pathW[128]{}, branchW[64]{}, tokW[256]{};
    json::Utf8ToWide(cfg.repository.c_str(), cfg.repository.size(), repoW, _countof(repoW));
    json::Utf8ToWide(cfg.filePath.c_str(), cfg.filePath.size(), pathW, _countof(pathW));
    json::Utf8ToWide(cfg.branch.c_str(), cfg.branch.size(), branchW, _countof(branchW));
    json::Utf8ToWide(token.c_str(), token.size(), tokW, _countof(tokW));

    wchar_t urlPath[512];
    std::swprintf(urlPath, _countof(urlPath), L"/repos/%s/contents/%s?ref=%s", repoW, pathW, branchW);
    wchar_t hdrs[512];
    std::swprintf(hdrs, _countof(hdrs), L"Authorization: Bearer %s\r\nAccept: application/vnd.github+json\r\n", tokW);

    std::string resp;
    DWORD status = 0;
    if (!HttpGetUtf8(L"api.github.com", INTERNET_DEFAULT_HTTPS_PORT, true, urlPath, hdrs, &resp, &status)) {
        if (outStatus) *outStatus = "GitHub GET failed";
        return false;
    }
    json::JsonValue doc;
    if (json::JsonValue::Parse(resp.data(), resp.size(), &doc)) {
        std::string b64;
        if (doc.Find("content") && doc.Find("content")->TryGetUtf8(&b64)) {
            std::string decoded;
            if (sec::Base64Decode(b64, &decoded)) {
                std::vector<QuickNoteEntry> remote;
                if (TryDeserializeNotesEnvelope(decoded, &remote)) {
                    // Merge remote entries by ID if newer or missing locally
                    for (const auto& rn : remote) {
                        bool found = false;
                        for (auto& ln : *inOutNotes) {
                            if (ln.id == rn.id) {
                                found = true;
                                if (rn.updatedAtUtc > ln.updatedAtUtc) ln = rn;
                                break;
                            }
                        }
                        if (!found) inOutNotes->push_back(rn);
                    }
                    if (outStatus) *outStatus = "Synced OK";
                    return true;
                }
            }
        }
    }
    if (outStatus) *outStatus = "Invalid remote notes envelope";
    return false;
}

HerdrSnapshot ProbeHerdrStatus() noexcept {
    HerdrSnapshot snap{};
    wchar_t home[MAX_PATH]{};
    if (GetEnvironmentVariableW(L"USERPROFILE", home, MAX_PATH) == 0) return snap;

    wchar_t herdrDir[MAX_PATH]{};
    std::swprintf(herdrDir, _countof(herdrDir), L"%s\\.herdr", home);
    DWORD attr = GetFileAttributesW(herdrDir);
    if (attr == INVALID_FILE_ATTRIBUTES || !(attr & FILE_ATTRIBUTE_DIRECTORY)) {
        return snap;
    }
    snap.installed = true;

    wchar_t statusPath[MAX_PATH]{};
    std::swprintf(statusPath, _countof(statusPath), L"%s\\status.json", herdrDir);
    json::JsonValue doc;
    bool nf = false;
    if (json::ReadJsonFile(statusPath, &doc, &nf) && doc.IsObject()) {
        if (const auto* q = doc.Find("quotas"); q && q->IsArray()) {
            for (const auto& it : q->arrVal) {
                HerdrProviderQuota pq{};
                wchar_t buf[64]{};
                if (it.Find("provider") && it.Find("provider")->TryGetWide(buf, _countof(buf))) pq.provider = buf;
                if (it.Find("usedPercent")) it.Find("usedPercent")->TryGetInt(&pq.usedPercent);
                if (it.Find("resetLabel") && it.Find("resetLabel")->TryGetWide(buf, _countof(buf))) pq.resetLabel = buf;
                if (!pq.provider.empty()) snap.quotas.push_back(std::move(pq));
            }
        }
        if (const auto* ag = doc.Find("agents"); ag && ag->IsArray()) {
            for (const auto& it : ag->arrVal) {
                HerdrAgentInfo ai{};
                wchar_t buf[64]{};
                if (it.Find("name") && it.Find("name")->TryGetWide(buf, _countof(buf))) ai.name = buf;
                if (it.Find("status") && it.Find("status")->TryGetWide(buf, _countof(buf))) ai.status = buf;
                if (it.Find("tokensPerSec")) it.Find("tokensPerSec")->TryGetDouble(&ai.tokensPerSec);
                snap.totalTokensPerSec += ai.tokensPerSec;
                if (!ai.name.empty()) snap.agents.push_back(std::move(ai));
            }
        }
    }
    return snap;
}

CodingTokensSnapshot CollectLocalCodingTokens() noexcept {
    CodingTokensSnapshot snap{};
    wchar_t home[MAX_PATH]{};
    if (GetEnvironmentVariableW(L"USERPROFILE", home, MAX_PATH) == 0) return snap;

    static constexpr const wchar_t* kDirs[] = { L".claude", L".codex", L".gemini" };
    for (const wchar_t* d : kDirs) {
        wchar_t p[MAX_PATH]{};
        std::swprintf(p, _countof(p), L"%s\\%s", home, d);
        DWORD attr = GetFileAttributesW(p);
        if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY)) {
            ++snap.activeSources;
            wchar_t usagePath[MAX_PATH]{};
            std::swprintf(usagePath, _countof(usagePath), L"%s\\usage.json", p);
            json::JsonValue doc;
            bool nf = false;
            if (json::ReadJsonFile(usagePath, &doc, &nf) && doc.IsObject()) {
                int64_t v = 0;
                if (doc.Find("todayTokens") && doc.Find("todayTokens")->TryGetInt64(&v) && v > 0) snap.todayTokens += static_cast<uint64_t>(v);
                if (doc.Find("monthTokens") && doc.Find("monthTokens")->TryGetInt64(&v) && v > 0) snap.monthTokens += static_cast<uint64_t>(v);
                if (doc.Find("totalTokens") && doc.Find("totalTokens")->TryGetInt64(&v) && v > 0) snap.totalTokens += static_cast<uint64_t>(v);
            }
        }
    }
    return snap;
}

} // namespace tao::services
