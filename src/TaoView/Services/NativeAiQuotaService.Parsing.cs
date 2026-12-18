using System.Globalization;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

public sealed partial class NativeAiQuotaService
{
    // ==================== Pure Static Helpers (Unit-Tested) ====================

    internal static string? NormalizeProviderId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "claude" or "aiusage_claude" => "claude",
            "codex" or "aiusage_codex" => "codex",
            "copilot" or "aiusage_copilot" => "copilot",
            "opencode" or "aiusage_opencode" => "opencode",
            "cursor" or "aiusage_cursor" => "cursor",
            "deepseek" or "aiusage_deepseek" => "deepseek",
            "kimi" or "aiusage_kimi" => "kimi",
            "openrouter" or "aiusage_openrouter" => "openrouter",
            _ => null
        };
    }

    private static NativeAiProviderDescriptor? GetDescriptor(string? providerId)
    {
        string? norm = NormalizeProviderId(providerId);
        return norm is null ? null : ProviderCatalog.FirstOrDefault(p => p.Id == norm);
    }

    internal static string? MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        string trimmed = email.Trim();
        int at = trimmed.LastIndexOf('@');
        if (at <= 0 || at >= trimmed.Length - 1)
            return $"{trimmed[0]}***";
        return $"{trimmed[0]}***{trimmed[at..]}";
    }

    internal static string FormatResetCountdown(DateTimeOffset? resetsAtUtc, DateTimeOffset nowUtc)
    {
        if (!resetsAtUtc.HasValue) return "—";
        var rem = resetsAtUtc.Value - nowUtc;
        if (rem <= TimeSpan.Zero) return "即将重置";
        if (rem.TotalDays >= 1.0)
        {
            int d = (int)rem.TotalDays;
            int h = rem.Hours;
            return h > 0 ? $"{d}d {h}h" : $"{d}d";
        }
        if (rem.TotalHours >= 1.0)
        {
            int h = (int)rem.TotalHours;
            int m = rem.Minutes;
            return m > 0 ? $"{h}h {m}m" : $"{h}h";
        }
        return $"{Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes))}m";
    }

    internal static NativeAiProviderQuota MergeProviderSnapshot(
        NativeAiProviderQuota? previous,
        NativeAiProviderQuota next,
        DateTimeOffset nowUtc)
    {
        if (next.HasReadings) return next;
        if (previous is null || !next.HasCredential || !previous.DataAtUtc.HasValue) return next;
        if (nowUtc - previous.DataAtUtc.Value >= StaleReadingsTtl) return next;

        var validWindows = previous.Windows
            .Where(w => !w.ResetsAtUtc.HasValue || w.ResetsAtUtc.Value > nowUtc)
            .ToList();
        if (validWindows.Count == 0 && string.IsNullOrWhiteSpace(previous.BalanceText) && !previous.CreditRatio.HasValue)
            return next;

        return next with
        {
            Windows = validWindows,
            BalanceText = previous.BalanceText,
            CreditRatio = previous.CreditRatio,
            BalanceDetails = previous.BalanceDetails,
            PlanLabel = next.PlanLabel ?? previous.PlanLabel,
            DataAtUtc = previous.DataAtUtc,
            IsStale = true
        };
    }

    internal static IReadOnlyList<NativeAiQuotaWindow> ParseClaudeUsageJson(string json)
    {
        var list = new List<NativeAiQuotaWindow>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            foreach (var (key, label) in new[] { ("five_hour", "5h"), ("seven_day", "7d") })
            {
                if (!root.TryGetProperty(key, out var obj) || obj.ValueKind != JsonValueKind.Object) continue;
                double? pct = ParsePercent01To100(obj, "utilization", "used_percent", "percent");
                if (!pct.HasValue) continue;
                DateTimeOffset? resetAt = ParseIsoDate(GetStr(obj, "resets_at", "reset_at"));
                list.Add(new NativeAiQuotaWindow(label, pct.Value, resetAt));
            }
        }
        catch { }
        return list;
    }

    internal static (string? Plan, IReadOnlyList<NativeAiQuotaWindow> Windows) ParseCodexUsageJson(string json, DateTimeOffset nowUtc)
    {
        var list = new List<NativeAiQuotaWindow>();
        string? plan = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            plan = FormatPlanLabel(GetStr(root, "plan_type", "plan"));
            if (root.TryGetProperty("rate_limit", out var rl) && rl.ValueKind == JsonValueKind.Object)
            {
                foreach (var (key, label) in new[] { ("primary_window", "5h"), ("secondary_window", "7d") })
                {
                    if (!rl.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object) continue;
                    double? pct = ParsePercent01To100(w, "used_percent", "utilization");
                    if (!pct.HasValue) continue;
                    DateTimeOffset? resetAt = ParseUnixTimestampOrRelative(w, nowUtc, "reset_at", "resets_at", "resetTime");
                    list.Add(new NativeAiQuotaWindow(label, pct.Value, resetAt));
                }
            }
        }
        catch { }
        return (plan, list);
    }

    internal static (string? Plan, IReadOnlyList<NativeAiQuotaWindow> Windows) ParseCopilotUsageJson(string json)
    {
        var list = new List<NativeAiQuotaWindow>();
        string? plan = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            plan = FormatPlanLabel(GetStr(root, "copilot_plan"));
            if (root.TryGetProperty("quota_snapshots", out var q) &&
                q.TryGetProperty("premium_interactions", out var prem) &&
                TryGetDouble(prem, "percent_remaining", out double rem))
            {
                double used = Math.Clamp(100.0 - rem, 0.0, 100.0);
                DateTimeOffset? resetAt = ParseIsoDate(GetStr(root, "quota_reset_date_utc", "quota_reset_date"));
                list.Add(new NativeAiQuotaWindow("月度", used, resetAt));
            }
        }
        catch { }
        return (plan, list);
    }

    internal static (string? Plan, IReadOnlyList<NativeAiQuotaWindow> Windows) ParseOpenCodeUsageJson(string json, DateTimeOffset nowUtc)
    {
        var list = new List<NativeAiQuotaWindow>();
        string? plan = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            plan = FormatPlanLabel(GetStr(root, "plan", "plan_type", "tier"));
            var groups = new[]
            {
                (Keys: new[] { "rolling5h", "rollingUsage", "five_hour" }, Label: "5h"),
                (Keys: new[] { "weekly", "weeklyUsage", "seven_day" }, Label: "7d"),
                (Keys: new[] { "monthly", "monthlyUsage", "thirty_day" }, Label: "30d")
            };
            foreach (var g in groups)
            {
                foreach (string k in g.Keys)
                {
                    if (!root.TryGetProperty(k, out var w) || w.ValueKind != JsonValueKind.Object) continue;
                    double? pct = ParsePercent01To100(w, "usagePercent", "used_percent", "utilization", "percent");
                    if (!pct.HasValue) continue;
                    DateTimeOffset? resetAt = ParseUnixTimestampOrRelative(w, nowUtc, "resetsAt", "reset_at", "resetTime");
                    list.Add(new NativeAiQuotaWindow(g.Label, pct.Value, resetAt));
                    break;
                }
            }
        }
        catch { }
        return (plan, list);
    }

    internal static (string? Plan, IReadOnlyList<NativeAiQuotaWindow> Windows) ParseCursorUsageJson(string json)
    {
        var list = new List<NativeAiQuotaWindow>();
        string? plan = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            plan = FormatPlanLabel(GetStr(root, "membershipType", "plan"));
            if (root.TryGetProperty("individualUsage", out var ind) && ind.ValueKind == JsonValueKind.Object &&
                ind.TryGetProperty("plan", out var pObj) && pObj.ValueKind == JsonValueKind.Object)
            {
                double? pct = ParsePercent01To100(pObj, "totalPercentUsed", "apiPercentUsed", "usedPercent");
                if (!pct.HasValue && TryGetDouble(pObj, "used", out double usedVal) && TryGetDouble(pObj, "limit", out double limitVal) && limitVal > 0)
                    pct = Math.Clamp(usedVal / limitVal * 100.0, 0.0, 100.0);
                if (pct.HasValue)
                {
                    DateTimeOffset? resetAt = ParseIsoDate(GetStr(root, "billingCycleEnd"));
                    list.Add(new NativeAiQuotaWindow("月度", pct.Value, resetAt));
                }
            }
        }
        catch { }
        return (plan, list);
    }

    internal static (string? BalanceText, IReadOnlyList<(string Label, string Value)> Details) ParseDeepSeekBalanceJson(string json)
    {
        var details = new List<(string, string)>();
        string? primary = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("balance_infos", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var info in arr.EnumerateArray())
                {
                    if (!TryGetDouble(info, "total_balance", out double bal)) continue;
                    string cur = GetStr(info, "currency") ?? "USD";
                    string formatted = cur.Equals("USD", StringComparison.OrdinalIgnoreCase) ? $"${bal:F2}" : $"{bal:F2} {cur}";
                    primary ??= formatted;
                    details.Add((cur, formatted));
                }
            }
        }
        catch { }
        return (primary, details);
    }

    internal static (string? BalanceText, IReadOnlyList<(string Label, string Value)> Details) ParseKimiBalanceJson(string json)
    {
        var details = new List<(string, string)>();
        string? primary = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                TryGetDouble(data, "available_balance", out double avail))
            {
                primary = $"¥{avail:F2}";
                if (TryGetDouble(data, "cash_balance", out double cash))
                    details.Add(("现金", $"¥{cash:F2}"));
                if (TryGetDouble(data, "voucher_balance", out double voucher))
                    details.Add(("代金券", $"¥{voucher:F2}"));
            }
        }
        catch { }
        return (primary, details);
    }

    internal static (string? BalanceText, double? CreditRatio, IReadOnlyList<(string Label, string Value)> Details) ParseOpenRouterCreditsJson(string json)
    {
        var details = new List<(string, string)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                TryGetDouble(data, "total_credits", out double total) &&
                TryGetDouble(data, "total_usage", out double used))
            {
                double rem = Math.Max(0.0, total - used);
                double? ratio = total > 0 ? Math.Clamp(rem / total, 0.0, 1.0) : null;
                details.Add(("总额度", $"${total:F2}"));
                details.Add(("已消耗", $"${used:F2}"));
                return ($"${rem:F2}", ratio, details);
            }
        }
        catch { }
        return (null, null, details);
    }

    private static double? ParsePercent01To100(JsonElement obj, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (TryGetDouble(obj, k, out double n) && double.IsFinite(n))
            {
                double pct = n <= 1.0 ? n * 100.0 : n;
                return Math.Clamp(pct, 0.0, 100.0);
            }
        }
        return null;
    }

    private static DateTimeOffset? ParseUnixTimestampOrRelative(JsonElement obj, DateTimeOffset nowUtc, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (TryGetDouble(obj, k, out double n) && n > 0)
            {
                long ms = n > 1e12 ? (long)n : (long)(n * 1000.0);
                return DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
            string? str = GetStr(obj, k);
            if (DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                return dt;
        }
        if (TryGetDouble(obj, "reset_after_seconds", out double sec) || TryGetDouble(obj, "resetInSec", out sec))
        {
            if (sec > 0) return nowUtc.AddSeconds(sec);
        }
        return null;
    }

    private static DateTimeOffset? ParseIsoDate(string? raw) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;

    private static bool TryGetDouble(JsonElement obj, string key, out double value)
    {
        value = 0;
        if (!obj.TryGetProperty(key, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number) return el.TryGetDouble(out value);
        if (el.ValueKind == JsonValueKind.String)
            return double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        return false;
    }

    private static string? GetStr(JsonElement obj, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (obj.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String)
            {
                string? s = el.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return null;
    }

    private static string? FormatPlanLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith("default_claude_", StringComparison.OrdinalIgnoreCase))
            s = s["default_claude_".Length..].Replace('_', ' ');
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s);
    }
}
