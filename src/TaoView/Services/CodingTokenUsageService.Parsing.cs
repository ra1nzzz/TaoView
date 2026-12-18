using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TaoView.Services;

public sealed partial class CodingTokenUsageService
{
    private enum ParserKind { ClaudeJsonl, CodexJsonl, AntigravityJsonl, GenericJson }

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
            if (fs.Length > 16 * 1024 * 1024) return daily;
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

    private static long GetLongFlexible(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Number) return 0;
        if (v.TryGetInt64(out var l)) return l;
        if (v.TryGetDouble(out var d) && d > 0) return (long)Math.Round(d);
        return 0;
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
}
