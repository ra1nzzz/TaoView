using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Clean-room MIT local Coding Agent token usage aggregator (inspired by MIT `ryoppippi/ccusage` conventions).
/// Completely independent of Herdr, strictly zero-cost when the `CodingTokens` card is OFF.
/// Uses an incremental per-file cache (`%LOCALAPPDATA%\TaoView\token-usage-cache.json`) keyed by
/// `(FullPath, LastWriteUtcTicks, FileLength)` storing daily `yyyy-MM-dd` buckets so unchanged session logs
/// are never re-parsed (&lt;0.1% idle CPU, &lt;10 MB RAM).
/// Supports: Claude Code, Codex, Antigravity CLI, Gemini CLI, and OpenCode.
/// </summary>
public sealed class CodingTokenUsageService : ICodingTokenUsageService, IDisposable
{
    private sealed class CachedFileRecord
    {
        public string AgentName { get; set; } = string.Empty;
        public long LastWriteUtcTicks { get; set; }
        public long Length { get; set; }
        public Dictionary<string, long> DailyTokens { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class CacheFileRoot
    {
        public int Version { get; set; } = 2;
        public Dictionary<string, CachedFileRecord> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// High-water monthly totals for optional Herdr remote machines (strictly excluding __local__ to avoid double counting).
        /// Key format: "{machineId}|{agentDisplayName}|{yyyy-MM}" -> tokens.
        /// </summary>
        public Dictionary<string, long> RemoteAgentMonthlyTotals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record RemoteMachineTokenSnapshot(
        int RemoteMachineCount,
        Dictionary<string, (long Today, long Month)> LiveByAgent,
        Dictionary<string, long> LiveMonthlyHighWaterKeys);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IConfigService _config;
    private readonly string _cachePath;
    private readonly System.Threading.Timer _pollTimer;

    private CacheFileRoot? _cache;
    private CodingTokenUsageSnapshot _latest = new();
    private int _scanning;

    public CodingTokenUsageSnapshot Latest => _latest;
    public event Action<CodingTokenUsageSnapshot>? UsageUpdated;

    public CodingTokenUsageService(IConfigService config)
    {
        _config = config;
        _cachePath = Path.Combine(config.DataDirectory, "token-usage-cache.json");
        _pollTimer = new System.Threading.Timer(_ => PollIfEnabled(), null, Timeout.Infinite, Timeout.Infinite);
        _config.ConfigChanged += OnConfigChanged;
        UpdateTimerState(_config.Current);
    }

    public void RefreshNow()
    {
        Task.Run(ScanIncrementalCore);
    }

    private void OnConfigChanged(TaoViewConfig cfg) => UpdateTimerState(cfg);

    private void UpdateTimerState(TaoViewConfig cfg)
    {
        if (IsWidgetEnabled(cfg))
        {
            _pollTimer.Change(250, 30_000);
        }
        else
        {
            _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private static bool IsWidgetEnabled(TaoViewConfig cfg)
    {
        return cfg.Widgets.Enabled &&
               cfg.Widgets.Cards.Any(c => c.Enabled && c.Type == WidgetCardType.CodingTokens);
    }

    private void PollIfEnabled()
    {
        if (!IsWidgetEnabled(_config.Current)) return;
        ScanIncrementalCore();
    }

    private void ScanIncrementalCore()
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            _cache ??= LoadCache();

            // Emit cached snapshot immediately on first scan so UI isn't blank while scanning new files
            if (_latest.TotalTokens == 0 && (_cache.Files.Count > 0 || _cache.RemoteAgentMonthlyTotals.Count > 0))
            {
                var pre = AggregateSnapshot(_cache, remoteLive: null, isScanning: true);
                _latest = pre;
                DispatchUi(() => UsageUpdated?.Invoke(pre));
            }

            var discovered = DiscoverAgentLogFiles();
            var livePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool cacheDirty = _cache.Version < 2;
            if (_cache.Version < 2)
            {
                // Re-parse only Claude Code files on v1->v2 upgrade to apply fixed requestId/uuid dedup without touching Codex/AGY cache
                var claudeKeys = _cache.Files
                    .Where(kv => string.Equals(kv.Value.AgentName, "Claude Code", StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in claudeKeys) _cache.Files.Remove(k);
                _cache.Version = 2;
            }

            foreach (var (agentName, filePath, parserKind) in discovered)
            {
                livePaths.Add(filePath);
                long ticks;
                long length;
                try
                {
                    var fi = new FileInfo(filePath);
                    if (!fi.Exists || fi.Length == 0 || fi.Length > 256L * 1024 * 1024) continue;
                    ticks = fi.LastWriteTimeUtc.Ticks;
                    length = fi.Length;
                }
                catch
                {
                    continue;
                }

                if (_cache.Files.TryGetValue(filePath, out var existing) &&
                    existing.LastWriteUtcTicks == ticks &&
                    existing.Length == length &&
                    existing.AgentName == agentName)
                {
                    continue; // Unchanged file — 0 bytes read!
                }

                var daily = ParseFile(filePath, parserKind);
                _cache.Files[filePath] = new CachedFileRecord
                {
                    AgentName = agentName,
                    LastWriteUtcTicks = ticks,
                    Length = length,
                    DailyTokens = daily
                };
                cacheDirty = true;
            }

            // Prune deleted files from cache
            var staleKeys = _cache.Files.Keys.Where(k => !livePaths.Contains(k)).ToList();
            if (staleKeys.Count > 0)
            {
                foreach (var k in staleKeys) _cache.Files.Remove(k);
                cacheDirty = true;
            }

            // Optionally merge Herdr remote machine tokens (strictly excluding __local__ so local disk is never double-counted)
            var remoteLive = ReadOptionalHerdrRemoteTokens();
            if (remoteLive is not null)
            {
                _cache.RemoteAgentMonthlyTotals ??= new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, monthVal) in remoteLive.LiveMonthlyHighWaterKeys)
                {
                    if (monthVal <= 0) continue;
                    if (!_cache.RemoteAgentMonthlyTotals.TryGetValue(key, out long prev) || monthVal > prev)
                    {
                        _cache.RemoteAgentMonthlyTotals[key] = monthVal;
                        cacheDirty = true;
                    }
                }
            }

            if (cacheDirty)
            {
                SaveCache(_cache);
            }

            var snapshot = AggregateSnapshot(_cache, remoteLive, isScanning: false);
            _latest = snapshot;
            DispatchUi(() => UsageUpdated?.Invoke(snapshot));
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    private enum ParserKind { ClaudeJsonl, CodexJsonl, AntigravityJsonl, GenericJson }

    private static List<(string AgentName, string FilePath, ParserKind Kind)> DiscoverAgentLogFiles()
    {
        var results = new List<(string, string, ParserKind)>(128);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 1. Claude Code (~/.claude/projects, ~/.config/claude/projects, $CLAUDE_CONFIG_DIR/projects, and running WSL2 distros)
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddClaudeRoot(string dir)
        {
            if (!string.IsNullOrWhiteSpace(dir) && seenRoots.Add(dir))
                EnumerateSafe(dir, "*.jsonl", "Claude Code", ParserKind.ClaudeJsonl, results);
        }

        AddClaudeRoot(Path.Combine(home, @".claude\projects"));
        AddClaudeRoot(Path.Combine(home, @".config\claude\projects"));
        string? claudeConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(claudeConfigDir))
        {
            AddClaudeRoot(Path.Combine(claudeConfigDir, "projects"));
        }
        foreach (string wslDistro in GetRunningWslDistrosSafe())
        {
            string wslRoot = $@"\\wsl.localhost\{wslDistro}";
            AddClaudeRoot(Path.Combine(wslRoot, @"root\.claude\projects"));
            string wslHome = Path.Combine(wslRoot, "home");
            if (Directory.Exists(wslHome))
            {
                try
                {
                    foreach (string userDir in Directory.EnumerateDirectories(wslHome))
                    {
                        AddClaudeRoot(Path.Combine(userDir, @".claude\projects"));
                        AddClaudeRoot(Path.Combine(userDir, @".config\claude\projects"));
                    }
                }
                catch { }
            }
        }

        // 2. Codex (~/.codex/sessions/**/*.jsonl + optional CODEX_HOME)
        EnumerateSafe(Path.Combine(home, @".codex\sessions"), "*.jsonl", "Codex", ParserKind.CodexJsonl, results);
        string? codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(codexHome))
        {
            string extraCodex = Path.Combine(codexHome, "sessions");
            if (!extraCodex.Equals(Path.Combine(home, @".codex\sessions"), StringComparison.OrdinalIgnoreCase))
            {
                EnumerateSafe(extraCodex, "*.jsonl", "Codex", ParserKind.CodexJsonl, results);
            }
        }

        // 3. Antigravity CLI (~/.gemini/antigravity-cli/brain/*/.system_generated/logs/transcript.jsonl)
        string agyBrain = Path.Combine(home, @".gemini\antigravity-cli\brain");
        if (Directory.Exists(agyBrain))
        {
            try
            {
                foreach (string convDir in Directory.EnumerateDirectories(agyBrain))
                {
                    string transcript = Path.Combine(convDir, @".system_generated\logs\transcript.jsonl");
                    if (File.Exists(transcript))
                    {
                        results.Add(("Antigravity", transcript, ParserKind.AntigravityJsonl));
                    }
                }
            }
            catch { }
        }

        // 4. Gemini CLI (~/.gemini/tmp/**/*.json)
        EnumerateSafe(Path.Combine(home, @".gemini\tmp"), "*.json", "Gemini CLI", ParserKind.GenericJson, results);

        // 5. OpenCode (~/.local/share/opencode/**/*.json)
        EnumerateSafe(Path.Combine(home, @".local\share\opencode"), "*.json", "OpenCode", ParserKind.GenericJson, results);

        return results;
    }

    private static void EnumerateSafe(string root, string pattern, string agentName, ParserKind kind,
        List<(string, string, ParserKind)> target)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 6
            };
            foreach (string file in Directory.EnumerateFiles(root, pattern, opts))
            {
                target.Add((agentName, file, kind));
            }
        }
        catch { }
    }

    private static Dictionary<string, long> ParseFile(string path, ParserKind kind) => kind switch
    {
        ParserKind.ClaudeJsonl => ParseClaudeJsonl(path),
        ParserKind.CodexJsonl => ParseCodexJsonl(path),
        ParserKind.AntigravityJsonl => ParseAntigravityJsonl(path),
        ParserKind.GenericJson => ParseGenericJson(path),
        _ => new Dictionary<string, long>()
    };

    /// <summary>
    /// Claude Code JSONL parser: extracts message.usage.{input_tokens, cache_creation_input_tokens,
    /// cache_read_input_tokens, output_tokens}, deduplicating streaming chunks by message.id (fallback uuid)
    /// taking max cumulative token count per message.
    /// </summary>
    private static Dictionary<string, long> ParseClaudeJsonl(string path)
    {
        var daily = new Dictionary<string, long>(StringComparer.Ordinal);
        var perMsg = new Dictionary<string, (string Day, long Tokens)>(StringComparer.Ordinal);
        string fallbackDay = GetFileFallbackDay(path);

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            int anonIdx = 0;
            while ((line = sr.ReadLine()) is not null)
            {
                if (!line.Contains("\"usage\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) continue;
                    if (!msg.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) continue;

                    long tok = GetLong(usage, "input_tokens")
                             + GetLong(usage, "cache_creation_input_tokens")
                             + GetLong(usage, "cache_read_input_tokens")
                             + GetLong(usage, "output_tokens");
                    if (tok <= 0) continue;

                    string day = ExtractDay(root, "timestamp", fallbackDay);
                    string reqId = GetString(root, "requestId");
                    string msgId = GetString(msg, "id");
                    string uuid = GetString(root, "uuid");

                    // Align with ryoppippi/ccusage: only dedup streaming chunks when requestId is present;
                    // when requestId is absent, never collapse distinct turns that reuse message.id.
                    string key;
                    if (!string.IsNullOrEmpty(reqId))
                        key = !string.IsNullOrEmpty(msgId) ? $"{msgId}:{reqId}" : reqId;
                    else if (!string.IsNullOrEmpty(uuid))
                        key = uuid;
                    else
                        key = "anon-" + (anonIdx++);

                    if (!perMsg.TryGetValue(key, out var prev) || tok > prev.Tokens)
                    {
                        perMsg[key] = (day, tok);
                    }
                }
                catch { }
            }
        }
        catch { }

        foreach (var (_, (day, tok)) in perMsg)
        {
            AddDaily(daily, day, tok);
        }
        return daily;
    }

    /// <summary>
    /// Codex JSONL parser: filters type=="event_msg" &amp;&amp; payload.type=="token_count", reads monotonic
    /// payload.info.total_token_usage.total_tokens and computes delta = cur - prev attributed to event date.
    /// </summary>
    private static Dictionary<string, long> ParseCodexJsonl(string path)
    {
        var daily = new Dictionary<string, long>(StringComparer.Ordinal);
        string fallbackDay = GetFileFallbackDay(path);
        long prevTotal = 0;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (!line.Contains("token_count", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!string.Equals(GetString(root, "type"), "event_msg", StringComparison.Ordinal)) continue;
                    if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) continue;
                    if (!string.Equals(GetString(payload, "type"), "token_count", StringComparison.Ordinal)) continue;
                    if (!payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object) continue;

                    long total = 0;
                    if (info.TryGetProperty("total_token_usage", out var totalUsage) && totalUsage.ValueKind == JsonValueKind.Object)
                    {
                        total = GetLong(totalUsage, "total_tokens");
                        if (total <= 0)
                        {
                            total = GetLong(totalUsage, "input_tokens")
                                  + GetLong(totalUsage, "cached_input_tokens")
                                  + GetLong(totalUsage, "output_tokens")
                                  + GetLong(totalUsage, "reasoning_output_tokens");
                        }
                    }

                    if (total > prevTotal)
                    {
                        long delta = total - prevTotal;
                        prevTotal = total;
                        string day = ExtractDay(root, "timestamp", fallbackDay);
                        AddDaily(daily, day, delta);
                    }
                    else if (total == 0 && info.TryGetProperty("last_token_usage", out var lastUsage) && lastUsage.ValueKind == JsonValueKind.Object)
                    {
                        long delta = GetLong(lastUsage, "total_tokens");
                        if (delta <= 0)
                        {
                            delta = GetLong(lastUsage, "input_tokens") + GetLong(lastUsage, "output_tokens");
                        }
                        if (delta > 0)
                        {
                            string day = ExtractDay(root, "timestamp", fallbackDay);
                            AddDaily(daily, day, delta);
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return daily;
    }

    /// <summary>
    /// Antigravity CLI transcript.jsonl parser: filters type == "PLANNER_RESPONSE", sums
    /// input_tokens + cache_read_tokens + output_tokens attributed to created_at.
    /// </summary>
    private static Dictionary<string, long> ParseAntigravityJsonl(string path)
    {
        var daily = new Dictionary<string, long>(StringComparer.Ordinal);
        string fallbackDay = GetFileFallbackDay(path);

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (!line.Contains("PLANNER_RESPONSE", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!string.Equals(GetString(root, "type"), "PLANNER_RESPONSE", StringComparison.Ordinal)) continue;

                    long tok = ExtractUsageSum(root);
                    if (tok <= 0 && root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                        tok = ExtractUsageSum(u);
                    if (tok <= 0 && root.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object)
                        tok = ExtractUsageSum(m);

                    if (tok > 0)
                    {
                        string day = ExtractDay(root, "created_at", fallbackDay);
                        if (day == fallbackDay) day = ExtractDay(root, "timestamp", fallbackDay);
                        AddDaily(daily, day, tok);
                    }
                }
                catch { }
            }
        }
        catch { }

        return daily;
    }

    private static Dictionary<string, long> ParseGenericJson(string path)
    {
        var daily = new Dictionary<string, long>(StringComparer.Ordinal);
        string fallbackDay = GetFileFallbackDay(path);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > 16 * 1024 * 1024) return daily; // Skip giant non-session cache blobs
            using var doc = JsonDocument.Parse(fs);
            WalkGenericUsage(doc.RootElement, fallbackDay, daily, depth: 0);
        }
        catch { }
        return daily;
    }

    private static void WalkGenericUsage(JsonElement el, string fallbackDay, Dictionary<string, long> daily, int depth)
    {
        if (depth > 6) return;
        if (el.ValueKind == JsonValueKind.Object)
        {
            string day = ExtractDay(el, "timestamp", fallbackDay);
            if (day == fallbackDay) day = ExtractDay(el, "createdAt", fallbackDay);

            if (el.TryGetProperty("tokens", out var toks) && toks.ValueKind == JsonValueKind.Object)
            {
                long sum = GetLong(toks, "input") + GetLong(toks, "output") + GetLong(toks, "reasoning");
                if (toks.TryGetProperty("cache", out var c) && c.ValueKind == JsonValueKind.Object)
                    sum += GetLong(c, "read") + GetLong(c, "write");
                if (sum <= 0) sum = ExtractUsageSum(toks);
                if (sum > 0) AddDaily(daily, day, sum);
                return;
            }

            if (el.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                long sum = ExtractUsageSum(usage);
                if (sum > 0) AddDaily(daily, day, sum);
                return;
            }

            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    WalkGenericUsage(prop.Value, day, daily, depth + 1);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    WalkGenericUsage(item, fallbackDay, daily, depth + 1);
            }
        }
    }

    private static long ExtractUsageSum(JsonElement obj)
    {
        long sum = GetLong(obj, "input_tokens")
                 + GetLong(obj, "cache_read_tokens")
                 + GetLong(obj, "cache_read_input_tokens")
                 + GetLong(obj, "cache_creation_input_tokens")
                 + GetLong(obj, "output_tokens")
                 + GetLong(obj, "promptTokenCount")
                 + GetLong(obj, "candidatesTokenCount")
                 + GetLong(obj, "cachedContentTokenCount");
        if (sum > 0) return sum;
        return GetLong(obj, "total_tokens") + GetLong(obj, "totalTokenCount");
    }

    private static CodingTokenUsageSnapshot AggregateSnapshot(
        CacheFileRoot cache,
        RemoteMachineTokenSnapshot? remoteLive,
        bool isScanning)
    {
        string todayKey = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string monthPrefix = DateTime.Now.ToString("yyyy-MM-", CultureInfo.InvariantCulture);

        long todayTotal = 0;
        long monthTotal = 0;
        long allTotal = 0;
        var byAgent = new Dictionary<string, (long Today, long Month, long Total)>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in cache.Files.Values)
        {
            long fToday = 0, fMonth = 0, fAll = 0;
            foreach (var (day, tok) in rec.DailyTokens)
            {
                if (tok <= 0) continue;
                fAll += tok;
                if (day.StartsWith(monthPrefix, StringComparison.Ordinal)) fMonth += tok;
                if (day.Equals(todayKey, StringComparison.Ordinal)) fToday += tok;
            }

            if (fAll <= 0) continue;
            todayTotal += fToday;
            monthTotal += fMonth;
            allTotal += fAll;

            byAgent.TryGetValue(rec.AgentName, out var acc);
            byAgent[rec.AgentName] = (acc.Today + fToday, acc.Month + fMonth, acc.Total + fAll);
        }

        // Merge optional Herdr remote machines (strictly excluding __local__)
        var remoteMachinesSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remoteTotalByAgent = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (cache.RemoteAgentMonthlyTotals is not null)
        {
            foreach (var (key, tok) in cache.RemoteAgentMonthlyTotals)
            {
                if (tok <= 0) continue;
                var parts = key.Split('|');
                if (parts.Length < 3) continue;
                remoteMachinesSeen.Add(parts[0]);
                string agentName = parts[1];
                remoteTotalByAgent.TryGetValue(agentName, out long prev);
                remoteTotalByAgent[agentName] = prev + tok;
            }
        }

        if (remoteLive is not null)
        {
            foreach (var (agentName, (rToday, rMonth)) in remoteLive.LiveByAgent)
            {
                long rTotal = remoteTotalByAgent.TryGetValue(agentName, out long histTotal)
                    ? Math.Max(histTotal, rMonth)
                    : rMonth;
                remoteTotalByAgent.Remove(agentName);

                if (rToday <= 0 && rMonth <= 0 && rTotal <= 0) continue;
                todayTotal += rToday;
                monthTotal += rMonth;
                allTotal += rTotal;

                byAgent.TryGetValue(agentName, out var acc);
                byAgent[agentName] = (acc.Today + rToday, acc.Month + rMonth, acc.Total + rTotal);
            }
        }

        // Any remaining remote agents from prior months not currently in live snapshot
        foreach (var (agentName, rHistTotal) in remoteTotalByAgent)
        {
            if (rHistTotal <= 0) continue;
            allTotal += rHistTotal;
            byAgent.TryGetValue(agentName, out var acc);
            byAgent[agentName] = (acc.Today, acc.Month, acc.Total + rHistTotal);
        }

        int remoteCount = Math.Max(remoteLive?.RemoteMachineCount ?? 0, remoteMachinesSeen.Count);

        var breakdowns = byAgent
            .Select(kv => new AgentTokenBreakdown
            {
                AgentName = kv.Key,
                TodayTokens = kv.Value.Today,
                MonthTokens = kv.Value.Month,
                TotalTokens = kv.Value.Total,
                TotalSharePercent = allTotal > 0 ? Math.Round(kv.Value.Total * 100.0 / allTotal, 2) : 0
            })
            .OrderByDescending(b => b.TotalTokens)
            .ToList();

        return new CodingTokenUsageSnapshot
        {
            TodayTokens = todayTotal,
            MonthTokens = monthTotal,
            TotalTokens = allTotal,
            ScannedFilesCount = cache.Files.Count,
            IsScanning = isScanning,
            IncludesRemoteMachines = remoteCount > 0,
            RemoteMachineCount = remoteCount,
            ByAgent = breakdowns,
            UpdatedAt = DateTime.Now
        };
    }

    /// <summary>
    /// Optionally reads Herdr's shared.json ("cc.termbar.tokens.machines") ONLY for remote machines
    /// (machineKey != "__local__") so CodingTokens remains 100% independent of Herdr when absent,
    /// yet accurately reflects remote-machine Claude Code / Devin / Antigravity usage when Herdr is present.
    /// </summary>
    private static RemoteMachineTokenSnapshot? ReadOptionalHerdrRemoteTokens()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string sharedPath = Path.Combine(home, @".config\herdr-app\shared.json");
            if (!File.Exists(sharedPath)) return null;

            string json;
            using (var fs = new FileStream(sharedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
            {
                json = sr.ReadToEnd();
            }
            if (string.IsNullOrWhiteSpace(json)) return null;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("cc.termbar.tokens", out var tokensEl) || tokensEl.ValueKind != JsonValueKind.Object)
                return null;
            if (!tokensEl.TryGetProperty("machines", out var machinesEl) || machinesEl.ValueKind != JsonValueKind.Object)
                return null;

            string currentMonth = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var liveByAgent = new Dictionary<string, (long Today, long Month)>(StringComparer.OrdinalIgnoreCase);
            var highWaterKeys = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            int remoteCount = 0;

            foreach (var machineProp in machinesEl.EnumerateObject())
            {
                string machineKey = machineProp.Name;
                if (string.Equals(machineKey, "__local__", StringComparison.OrdinalIgnoreCase))
                    continue; // Strictly skip local to avoid double-counting local disk files!
                if (machineProp.Value.ValueKind != JsonValueKind.Object)
                    continue;

                if (!machineProp.Value.TryGetProperty("byAgent", out var byAgentEl) || byAgentEl.ValueKind != JsonValueKind.Object)
                    continue;

                bool machineHasAny = false;
                foreach (var agentProp in byAgentEl.EnumerateObject())
                {
                    if (agentProp.Value.ValueKind != JsonValueKind.Object) continue;
                    long today = GetLongFlexible(agentProp.Value, "today");
                    long month = GetLongFlexible(agentProp.Value, "month");
                    if (today <= 0 && month <= 0) continue;

                    machineHasAny = true;
                    string displayName = NormalizeAgentName(agentProp.Name);
                    liveByAgent.TryGetValue(displayName, out var acc);
                    liveByAgent[displayName] = (acc.Today + today, acc.Month + month);

                    long effectiveMonth = Math.Max(month, today);
                    if (effectiveMonth > 0)
                    {
                        highWaterKeys[$"{machineKey}|{displayName}|{currentMonth}"] = effectiveMonth;
                    }
                }

                if (machineHasAny) remoteCount++;
            }

            if (remoteCount == 0 && liveByAgent.Count == 0) return null;
            return new RemoteMachineTokenSnapshot(remoteCount, liveByAgent, highWaterKeys);
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeAgentName(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "claude" or "claude-code" or "claudecode" => "Claude Code",
        "codex" => "Codex",
        "antigravity" or "agy" => "Antigravity",
        "devin" => "Devin",
        "gemini" or "gemini-cli" => "Gemini CLI",
        "opencode" => "OpenCode",
        "cursor" => "Cursor",
        _ => raw.Trim()
    };

    private static List<string> GetRunningWslDistrosSafe()
    {
        var list = new List<string>();
        try
        {
            string wslExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
            if (!File.Exists(wslExe)) return list;

            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = wslExe,
                    Arguments = "-l --running -q",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.Unicode
                }
            };
            if (!proc.Start()) return list;
            // Drain stdout & stderr concurrently BEFORE WaitForExit to prevent pipe deadlocks
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(1200))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return list;
            }
            string output = stdoutTask.Wait(300) ? stdoutTask.Result : string.Empty;
            _ = stderrTask.Wait(200);

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string distro = raw.Replace("\0", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(distro) && !distro.Contains(' '))
                    list.Add(distro);
            }
        }
        catch { }
        return list;
    }

    private static long GetLongFlexible(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Number) return 0;
        if (v.TryGetInt64(out var l)) return l;
        if (v.TryGetDouble(out var d) && d > 0) return (long)Math.Round(d);
        return 0;
    }

    private CacheFileRoot LoadCache()
    {
        try
        {
            if (File.Exists(_cachePath))
            {
                string json = File.ReadAllText(_cachePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<CacheFileRoot>(json);
                if (loaded?.Files is not null) return loaded;
            }
        }
        catch { }
        return new CacheFileRoot();
    }

    private void SaveCache(CacheFileRoot cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            string tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cache), Utf8NoBom);
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch { }
    }

    private static string ExtractDay(JsonElement obj, string prop, string fallbackDay)
    {
        if (!obj.TryGetProperty(prop, out var v)) return fallbackDay;
        if (v.ValueKind == JsonValueKind.String)
        {
            string? s = v.GetString();
            if (!string.IsNullOrEmpty(s))
            {
                if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                    return dto.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (s.Length >= 10 && s[4] == '-' && s[7] == '-')
                    return s[..10];
            }
        }
        else if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var num) && num > 1_000_000_000)
        {
            try
            {
                var dto = num > 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(num)
                    : DateTimeOffset.FromUnixTimeSeconds(num);
                return dto.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            catch { }
        }
        return fallbackDay;
    }

    private static string GetFileFallbackDay(string path)
    {
        try { return File.GetLastWriteTime(path).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
        catch { return DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
    }

    private static void AddDaily(Dictionary<string, long> daily, string day, long tokens)
    {
        if (tokens <= 0) return;
        daily.TryGetValue(day, out long cur);
        daily[day] = cur + tokens;
    }

    private static string GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static long GetLong(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
        return 0;
    }

    private static void DispatchUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        _config.ConfigChanged -= OnConfigChanged;
        _pollTimer.Dispose();
    }
}
