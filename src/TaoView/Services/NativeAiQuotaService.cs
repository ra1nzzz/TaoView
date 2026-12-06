using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

public interface INativeAiQuotaService
{
    IReadOnlyList<NativeAiProviderDescriptor> SupportedProviders { get; }
    NativeAiQuotaSnapshot Latest { get; }
    bool IsActive { get; }
    event Action<NativeAiQuotaSnapshot>? QuotaUpdated;

    void RefreshNow(bool force = true);
    NativeAiAuthProbe ProbeProviderAuth(string providerId);
    Task<(bool Succeeded, string Summary)> TestProviderConnectionAsync(string providerId, CancellationToken ct = default);
    bool SaveProviderApiKey(string providerId, string? plaintextKey);
    bool ClearProviderApiKey(string providerId);
    bool HasProviderApiKey(string providerId);
    void OpenProviderDashboard(string providerId);
}

/// <summary>
/// Clean-room MIT native + local AI subscription quota aggregator (inspired by `alztrk/opentaskbar`, zero Herdr dependency).
/// - Strictly opt-in: timer remains Timeout.Infinite (0% CPU, 0 network) unless TopBar.ShowAiQuota, AiQuota.Enabled,
///   or WidgetCardType.NativeAiQuota is enabled.
/// - Discovers local CLI credentials (Claude Code, Codex, Copilot, OpenCode) + env vars + DPAPI CurrentUser keys.
/// - Supports 429 Retry-After cooldowns and 30-minute stale-readings TTL (pruning expired reset windows).
/// </summary>
public sealed class NativeAiQuotaService : INativeAiQuotaService, IDisposable
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("TaoView.AiQuotaSecret.v1");
    private static readonly TimeSpan StaleReadingsTtl = TimeSpan.FromMinutes(30);

    private static readonly IReadOnlyList<NativeAiProviderDescriptor> ProviderCatalog = new List<NativeAiProviderDescriptor>
    {
        new("claude", "Claude Code", "Claude", "https://claude.ai/settings/usage", "claude auth login", "ANTHROPIC_API_KEY", true, false),
        new("codex", "Codex", "Codex", "https://chatgpt.com/codex/settings/usage", "codex login", "CODEX_API_KEY", true, false),
        new("copilot", "GitHub Copilot", "Copilot", "https://github.com/settings/copilot", "gh auth login", "GITHUB_TOKEN", true, false),
        new("opencode", "OpenCode Go", "OpenCode", "https://opencode.ai/go", "opencode auth login", "OPENCODE_API_KEY", true, false),
        new("cursor", "Cursor", "Cursor", "https://cursor.com/dashboard?tab=usage", "配置 Cursor Key", "CURSOR_API_KEY", false, false),
        new("deepseek", "DeepSeek", "DeepSeek", "https://platform.deepseek.com/usage", "配置 DeepSeek Key", "DEEPSEEK_API_KEY", false, true),
        new("kimi", "Kimi (Moonshot)", "Kimi", "https://platform.moonshot.cn/console/account", "配置 Moonshot Key", "MOONSHOT_API_KEY", false, true),
        new("openrouter", "OpenRouter", "OpenRouter", "https://openrouter.ai/settings/credits", "配置 OpenRouter Key", "OPENROUTER_API_KEY", false, true)
    };

    private sealed record ResolvedCredential(
        string Token,
        NativeAiAuthSource Source,
        string? ExtraAccountId,
        string? MaskedAccount,
        string? PlanHint);

    private readonly IConfigService _config;
    private readonly HttpClient _http;
    private readonly System.Threading.Timer _pollTimer;
    private readonly ConcurrentDictionary<string, NativeAiProviderQuota> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.OrdinalIgnoreCase);

    private NativeAiQuotaSnapshot _latest = new(false, false, "Remaining", Array.Empty<NativeAiProviderQuota>(), null, DateTime.Now);
    private int _refreshing;
    private bool _disposed;

    public IReadOnlyList<NativeAiProviderDescriptor> SupportedProviders => ProviderCatalog;
    public NativeAiQuotaSnapshot Latest => _latest;
    public bool IsActive => IsFeatureActive(_config.Current);
    public event Action<NativeAiQuotaSnapshot>? QuotaUpdated;

    public NativeAiQuotaService(IConfigService config)
    {
        _config = config;
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TaoView-Desktop/2.4");

        _pollTimer = new System.Threading.Timer(_ => _ = RefreshInternalAsync(force: false), null, Timeout.Infinite, Timeout.Infinite);
        _config.ConfigChanged += OnConfigChanged;
        UpdateTimerState(_config.Current);
    }

    public static bool IsFeatureActive(TaoViewConfig cfg)
    {
        if (cfg.AiQuota?.Enabled == true || cfg.TopBar.ShowAiQuota)
            return true;
        return cfg.Widgets.Enabled &&
               cfg.Widgets.Cards.Any(c => c.Enabled && c.Type == WidgetCardType.NativeAiQuota);
    }

    private void OnConfigChanged(TaoViewConfig cfg) => UpdateTimerState(cfg);

    private void UpdateTimerState(TaoViewConfig cfg)
    {
        if (_disposed) return;
        if (IsFeatureActive(cfg))
        {
            int intervalMs = Math.Clamp(cfg.AiQuota.PollIntervalSeconds, 60, 1800) * 1000;
            _pollTimer.Change(350, intervalMs);
        }
        else
        {
            _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_latest.IsEnabled)
            {
                _latest = new NativeAiQuotaSnapshot(false, false, cfg.AiQuota.DisplayMode, Array.Empty<NativeAiProviderQuota>(), null, DateTime.Now);
                DispatchUi(() => QuotaUpdated?.Invoke(_latest));
            }
        }
    }

    public void RefreshNow(bool force = true)
    {
        if (_disposed) return;
        _ = Task.Run(() => RefreshInternalAsync(force));
    }

    public bool HasProviderApiKey(string providerId)
    {
        string? norm = NormalizeProviderId(providerId);
        if (norm is null) return false;
        var dict = _config.Current.AiQuota.EncryptedApiKeysBase64;
        return dict.TryGetValue(norm, out string? enc) && !string.IsNullOrWhiteSpace(enc);
    }

    public bool SaveProviderApiKey(string providerId, string? plaintextKey)
    {
        string? norm = NormalizeProviderId(providerId);
        if (norm is null) return false;
        string trimmed = (plaintextKey ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return ClearProviderApiKey(norm);

        string enc = EncryptSecretBase64(trimmed);
        if (string.IsNullOrEmpty(enc)) return false;

        _config.Update(c =>
        {
            c.AiQuota ??= new AiQuotaSettings();
            c.AiQuota.EncryptedApiKeysBase64[norm] = enc;
        });
        _cooldownUntil.TryRemove(norm, out _);
        if (IsActive) RefreshNow(force: true);
        return true;
    }

    public bool ClearProviderApiKey(string providerId)
    {
        string? norm = NormalizeProviderId(providerId);
        if (norm is null) return false;
        _config.Update(c =>
        {
            c.AiQuota?.EncryptedApiKeysBase64.Remove(norm);
        });
        _cache.TryRemove(norm, out _);
        if (IsActive) RefreshNow(force: true);
        return true;
    }

    public void OpenProviderDashboard(string providerId)
    {
        var desc = GetDescriptor(providerId);
        if (desc is null || !desc.DashboardUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(desc.DashboardUrl) { UseShellExecute = true }); }
        catch { }
    }

    public NativeAiAuthProbe ProbeProviderAuth(string providerId)
    {
        var desc = GetDescriptor(providerId);
        if (desc is null)
            return new NativeAiAuthProbe(providerId, NativeAiAuthSource.None, false, false, "", "");

        var cred = ResolveCredential(desc.Id);
        bool cliInstalled = desc.SupportsLocalCli && IsCliPresent(desc.Id);
        return new NativeAiAuthProbe(
            ProviderId: desc.Id,
            Source: cred?.Source ?? NativeAiAuthSource.None,
            CliInstalled: cliInstalled,
            HasCredential: cred is not null,
            EnvVarHint: desc.EnvVarHint,
            SignInHint: desc.SignInHint,
            MaskedAccount: cred?.MaskedAccount,
            PlanHint: cred?.PlanHint);
    }

    public async Task<(bool Succeeded, string Summary)> TestProviderConnectionAsync(string providerId, CancellationToken ct = default)
    {
        var desc = GetDescriptor(providerId);
        if (desc is null) return (false, "未知提供商");

        var fetched = await FetchProviderAsync(desc, ct).ConfigureAwait(false);
        var nowUtc = DateTimeOffset.UtcNow;
        var merged = MergeProviderSnapshot(_cache.TryGetValue(desc.Id, out var prev) ? prev : null, fetched, nowUtc);
        _cache[desc.Id] = merged;
        PublishCurrentSnapshot(isRefreshing: false);

        if (!merged.HasCredential)
            return (false, $"未检测到凭证（请运行 `{desc.SignInHint}` 或保存 API Key）");
        if (!string.IsNullOrWhiteSpace(merged.ErrorMessage))
            return (false, merged.ErrorMessage!);
        if (!merged.HasReadings)
            return (false, "连接成功但未返回可用额度字段");

        if (!string.IsNullOrWhiteSpace(merged.BalanceText))
            return (true, $"已连接 · 余额 {merged.BalanceText}");

        var w0 = merged.Windows[0];
        return (true, $"已连接 · {w0.Label} 剩余 {w0.RemainingPercent:0}%");
    }

    private async Task RefreshInternalAsync(bool force)
    {
        if (_disposed) return;
        var cfg = _config.Current;
        if (!IsFeatureActive(cfg)) return;

        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            var enabledIds = (cfg.AiQuota.EnabledProviders ?? new List<string>())
                .Select(NormalizeProviderId)
                .Where(id => id is not null)
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (enabledIds.Count == 0)
            {
                PublishCurrentSnapshot(isRefreshing: false);
                return;
            }

            PublishCurrentSnapshot(isRefreshing: true);
            var nowUtc = DateTimeOffset.UtcNow;

            var tasks = enabledIds.Select(async id =>
            {
                var desc = GetDescriptor(id);
                if (desc is null) return;

                if (!force && _cooldownUntil.TryGetValue(id, out var until) && until > nowUtc)
                    return;

                var fetched = await FetchProviderAsync(desc, CancellationToken.None).ConfigureAwait(false);
                if (fetched.RetryAfterSeconds is int retrySecs && retrySecs > 0)
                    _cooldownUntil[id] = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(retrySecs, 60, 1800));

                _cache.TryGetValue(id, out var prev);
                _cache[id] = MergeProviderSnapshot(prev, fetched, DateTimeOffset.UtcNow);
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            PublishCurrentSnapshot(isRefreshing: false);
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    private void PublishCurrentSnapshot(bool isRefreshing)
    {
        var cfg = _config.Current;
        bool active = IsFeatureActive(cfg);
        var enabledIds = (cfg.AiQuota.EnabledProviders ?? new List<string>())
            .Select(NormalizeProviderId)
            .Where(id => id is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var list = new List<NativeAiProviderQuota>(enabledIds.Count);
        foreach (string id in enabledIds)
        {
            if (_cache.TryGetValue(id, out var cached))
            {
                list.Add(cached);
            }
            else
            {
                var desc = GetDescriptor(id)!;
                var probe = ProbeProviderAuth(id);
                list.Add(new NativeAiProviderQuota
                {
                    ProviderId = desc.Id,
                    DisplayName = desc.Name,
                    ShortName = desc.ShortName,
                    DashboardUrl = desc.DashboardUrl,
                    SignInHint = desc.SignInHint,
                    AuthSource = probe.Source,
                    HasCredential = probe.HasCredential,
                    CliInstalled = probe.CliInstalled,
                    MaskedAccount = probe.MaskedAccount,
                    PlanLabel = probe.PlanHint
                });
            }
        }

        string pinned = NormalizeProviderId(cfg.AiQuota.PinnedTopBarProviderId) ?? string.Empty;
        var primary = (!string.IsNullOrEmpty(pinned) ? list.FirstOrDefault(p => p.ProviderId == pinned) : null)
                      ?? list.FirstOrDefault(p => p.HasReadings)
                      ?? list.FirstOrDefault(p => p.HasCredential)
                      ?? list.FirstOrDefault();

        _latest = new NativeAiQuotaSnapshot(
            IsEnabled: active,
            IsRefreshing: isRefreshing,
            DisplayMode: cfg.AiQuota.DisplayMode,
            Providers: list,
            PrimaryProvider: primary,
            Timestamp: DateTime.Now);

        DispatchUi(() => QuotaUpdated?.Invoke(_latest));
    }

    private async Task<NativeAiProviderQuota> FetchProviderAsync(NativeAiProviderDescriptor desc, CancellationToken ct)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var cred = ResolveCredential(desc.Id);
        bool cliInstalled = desc.SupportsLocalCli && IsCliPresent(desc.Id);

        if (cred is null)
        {
            return new NativeAiProviderQuota
            {
                ProviderId = desc.Id,
                DisplayName = desc.Name,
                ShortName = desc.ShortName,
                DashboardUrl = desc.DashboardUrl,
                SignInHint = desc.SignInHint,
                AuthSource = NativeAiAuthSource.None,
                HasCredential = false,
                CliInstalled = cliInstalled,
                ErrorCode = "sign_in",
                ErrorMessage = $"未登录（{desc.SignInHint}）",
                UpdatedAtUtc = nowUtc
            };
        }

        try
        {
            return desc.Id switch
            {
                "claude" => await FetchClaudeAsync(desc, cred, cliInstalled, nowUtc, ct).ConfigureAwait(false),
                "codex" => await FetchCodexAsync(desc, cred, cliInstalled, nowUtc, ct).ConfigureAwait(false),
                "copilot" => await FetchCopilotAsync(desc, cred, cliInstalled, nowUtc, ct).ConfigureAwait(false),
                "opencode" => await FetchOpenCodeAsync(desc, cred, cliInstalled, nowUtc, ct).ConfigureAwait(false),
                "cursor" => await FetchCursorAsync(desc, cred, cliInstalled, nowUtc, ct).ConfigureAwait(false),
                "deepseek" => await FetchDeepSeekAsync(desc, cred, cliInstalled, nowUtc, ct).ConfigureAwait(false),
                "kimi" => await FetchKimiAsync(desc, cred, cliInstalled, nowUtc, ct).ConfigureAwait(false),
                "openrouter" => await FetchOpenRouterAsync(desc, cred, cliInstalled, nowUtc, ct).ConfigureAwait(false),
                _ => BuildErrorQuota(desc, cred, cliInstalled, nowUtc, "unknown", "未知提供商")
            };
        }
        catch (Exception ex)
        {
            return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, "network", $"网络请求失败：{ex.Message}");
        }
    }

    private async Task<(int StatusCode, string Body, int? RetryAfter)> SendHttpAsync(
        HttpMethod method,
        string url,
        string bearerToken,
        IReadOnlyDictionary<string, string>? extraHeaders,
        string? jsonBody,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (extraHeaders is not null)
        {
            foreach (var kv in extraHeaders)
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        int? retryAfter = null;
        if (resp.Headers.RetryAfter?.Delta is TimeSpan delta)
            retryAfter = (int)Math.Ceiling(delta.TotalSeconds);
        return ((int)resp.StatusCode, body, retryAfter);
    }

    private async Task<NativeAiProviderQuota> FetchClaudeAsync(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var (code, body, retry) = await SendHttpAsync(
            HttpMethod.Get,
            "https://api.anthropic.com/api/oauth/usage",
            cred.Token,
            new Dictionary<string, string> { ["anthropic-beta"] = "oauth-2025-04-20" },
            null,
            ct).ConfigureAwait(false);

        if (code is 401 or 403)
            return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429)
            return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200)
            return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"Claude 接口返回 HTTP {code}");

        var windows = ParseClaudeUsageJson(body);
        return BuildSuccessQuota(desc, cred, cliInstalled, nowUtc, cred.PlanHint, null, null, windows);
    }

    private async Task<NativeAiProviderQuota> FetchCodexAsync(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, CancellationToken ct)
    {
        Dictionary<string, string>? hdrs = !string.IsNullOrWhiteSpace(cred.ExtraAccountId)
            ? new Dictionary<string, string> { ["ChatGPT-Account-Id"] = cred.ExtraAccountId! }
            : null;
        var (code, body, retry) = await SendHttpAsync(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage", cred.Token, hdrs, null, ct).ConfigureAwait(false);

        if (code is 401 or 403) return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429) return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200) return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"Codex 接口返回 HTTP {code}");

        var (plan, windows) = ParseCodexUsageJson(body, nowUtc);
        return BuildSuccessQuota(desc, cred, cliInstalled, nowUtc, plan ?? cred.PlanHint, null, null, windows);
    }

    private async Task<NativeAiProviderQuota> FetchCopilotAsync(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var (code, body, retry) = await SendHttpAsync(
            HttpMethod.Get,
            "https://api.github.com/copilot_internal/user",
            cred.Token,
            new Dictionary<string, string> { ["Accept"] = "application/vnd.github+json" },
            null,
            ct).ConfigureAwait(false);

        if (code is 401 or 403) return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429) return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200) return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"Copilot 接口返回 HTTP {code}");

        var (plan, windows) = ParseCopilotUsageJson(body);
        return BuildSuccessQuota(desc, cred, cliInstalled, nowUtc, plan ?? cred.PlanHint, null, null, windows);
    }

    private async Task<NativeAiProviderQuota> FetchOpenCodeAsync(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var (code, body, retry) = await SendHttpAsync(HttpMethod.Get, "https://opencode.ai/zen/go/v1/usage", cred.Token, null, null, ct).ConfigureAwait(false);
        if (code is 401 or 403) return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429) return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200) return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"OpenCode 接口返回 HTTP {code}");

        var (plan, windows) = ParseOpenCodeUsageJson(body, nowUtc);
        return BuildSuccessQuota(desc, cred, cliInstalled, nowUtc, plan ?? cred.PlanHint, null, null, windows);
    }

    private async Task<NativeAiProviderQuota> FetchCursorAsync(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var (code, body, retry) = await SendHttpAsync(
            HttpMethod.Post,
            "https://api2.cursor.sh/aiserver.v1.DashboardService/GetCurrentPeriodUsage",
            cred.Token,
            new Dictionary<string, string> { ["Connect-Protocol-Version"] = "1" },
            "{}",
            ct).ConfigureAwait(false);

        if (code is 401 or 403) return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429) return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200) return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"Cursor 接口返回 HTTP {code}");

        var (plan, windows) = ParseCursorUsageJson(body);
        return BuildSuccessQuota(desc, cred, cliInstalled, nowUtc, plan ?? cred.PlanHint, null, null, windows);
    }

    private async Task<NativeAiProviderQuota> FetchDeepSeekAsync(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var (code, body, retry) = await SendHttpAsync(HttpMethod.Get, "https://api.deepseek.com/user/balance", cred.Token, null, null, ct).ConfigureAwait(false);
        if (code is 401 or 403) return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429) return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200) return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"DeepSeek 接口返回 HTTP {code}");

        var (balanceText, details) = ParseDeepSeekBalanceJson(body);
        return BuildSuccessQuota(desc, cred, cliInstalled, nowUtc, null, balanceText, null, Array.Empty<NativeAiQuotaWindow>(), details);
    }

    private async Task<NativeAiProviderQuota> FetchKimiAsync(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var (code, body, retry) = await SendHttpAsync(HttpMethod.Get, "https://api.moonshot.ai/v1/users/me/balance", cred.Token, null, null, ct).ConfigureAwait(false);
        if (code is 401 or 403)
        {
            var cn = await SendHttpAsync(HttpMethod.Get, "https://api.moonshot.cn/v1/users/me/balance", cred.Token, null, null, ct).ConfigureAwait(false);
            if (cn.StatusCode == 200)
                (code, body, retry) = cn;
        }
        if (code is 401 or 403) return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429) return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200) return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"Kimi 接口返回 HTTP {code}");

        var (balanceText, details) = ParseKimiBalanceJson(body);
        return BuildSuccessQuota(desc, cred, cliInstalled, nowUtc, null, balanceText, null, Array.Empty<NativeAiQuotaWindow>(), details);
    }

    private async Task<NativeAiProviderQuota> FetchOpenRouterAsync(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var (code, body, retry) = await SendHttpAsync(HttpMethod.Get, "https://openrouter.ai/api/v1/credits", cred.Token, null, null, ct).ConfigureAwait(false);
        if (code is 401 or 403) return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429) return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200) return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"OpenRouter 接口返回 HTTP {code}");

        var (balanceText, ratio, details) = ParseOpenRouterCreditsJson(body);
        return BuildSuccessQuota(desc, cred, cliInstalled, nowUtc, null, balanceText, ratio, Array.Empty<NativeAiQuotaWindow>(), details);
    }

    private static NativeAiProviderQuota BuildSuccessQuota(
        NativeAiProviderDescriptor desc,
        ResolvedCredential cred,
        bool cliInstalled,
        DateTimeOffset nowUtc,
        string? planLabel,
        string? balanceText,
        double? creditRatio,
        IReadOnlyList<NativeAiQuotaWindow> windows,
        IReadOnlyList<(string Label, string Value)>? details = null) => new()
        {
            ProviderId = desc.Id,
            DisplayName = desc.Name,
            ShortName = desc.ShortName,
            DashboardUrl = desc.DashboardUrl,
            SignInHint = desc.SignInHint,
            AuthSource = cred.Source,
            HasCredential = true,
            CliInstalled = cliInstalled,
            PlanLabel = planLabel,
            MaskedAccount = cred.MaskedAccount,
            BalanceText = balanceText,
            CreditRatio = creditRatio,
            Windows = windows,
            BalanceDetails = details ?? Array.Empty<(string, string)>(),
            UpdatedAtUtc = nowUtc,
            DataAtUtc = nowUtc,
            IsStale = false
        };

    private static NativeAiProviderQuota BuildAuthExpiredQuota(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc) => new()
    {
        ProviderId = desc.Id,
        DisplayName = desc.Name,
        ShortName = desc.ShortName,
        DashboardUrl = desc.DashboardUrl,
        SignInHint = desc.SignInHint,
        AuthSource = cred.Source,
        HasCredential = false,
        CliInstalled = cliInstalled,
        MaskedAccount = cred.MaskedAccount,
        ErrorCode = "sign_in",
        ErrorMessage = $"凭证已过期或无效（请重新执行 `{desc.SignInHint}`）",
        UpdatedAtUtc = nowUtc
    };

    private static NativeAiProviderQuota BuildRateLimitedQuota(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, int? retryAfter) => new()
    {
        ProviderId = desc.Id,
        DisplayName = desc.Name,
        ShortName = desc.ShortName,
        DashboardUrl = desc.DashboardUrl,
        SignInHint = desc.SignInHint,
        AuthSource = cred.Source,
        HasCredential = true,
        CliInstalled = cliInstalled,
        MaskedAccount = cred.MaskedAccount,
        ErrorCode = "rate_limited",
        ErrorMessage = retryAfter.HasValue ? $"请求受限，{retryAfter.Value}s 后重试" : "请求受限，稍后自动重试",
        RetryAfterSeconds = retryAfter ?? 300,
        UpdatedAtUtc = nowUtc
    };

    private static NativeAiProviderQuota BuildErrorQuota(NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc, string code, string msg) => new()
    {
        ProviderId = desc.Id,
        DisplayName = desc.Name,
        ShortName = desc.ShortName,
        DashboardUrl = desc.DashboardUrl,
        SignInHint = desc.SignInHint,
        AuthSource = cred.Source,
        HasCredential = true,
        CliInstalled = cliInstalled,
        MaskedAccount = cred.MaskedAccount,
        ErrorCode = code,
        ErrorMessage = msg,
        UpdatedAtUtc = nowUtc
    };

    // ==================== Local Credential Discovery & DPAPI ====================

    private ResolvedCredential? ResolveCredential(string providerId)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        switch (providerId)
        {
            case "claude":
            {
                string? env = ReadEnvFirst("ANTHROPIC_API_KEY");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                foreach (string path in EnumerateCandidatePaths(home, @".claude\.credentials.json"))
                {
                    if (TryReadClaudeCredentials(path, nowMs, out var cred))
                        return cred;
                }
                string? dp = ReadDpapiKey("claude");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            case "codex":
            {
                string? env = ReadEnvFirst("CODEX_API_KEY");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                foreach (string path in EnumerateCandidatePaths(home, @".codex\auth.json", @".local\share\codex\auth.json"))
                {
                    if (TryReadCodexCredentials(path, out var cred))
                        return cred;
                }
                string? dp = ReadDpapiKey("codex");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            case "copilot":
            {
                string? env = ReadEnvFirst("GITHUB_TOKEN", "GH_TOKEN");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                var copilotPaths = EnumerateCandidatePaths(home, @".config\github-copilot\apps.json")
                    .Concat(new[] { Path.Combine(local, @"github-copilot\apps.json") });
                foreach (string path in copilotPaths)
                {
                    if (TryReadCopilotAppsJson(path, out var cred))
                        return cred;
                }
                string? dp = ReadDpapiKey("copilot");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            case "opencode":
            {
                string? env = ReadEnvFirst("OPENCODE_GO_API_KEY", "OPENCODE_API_KEY", "OPENCODE_ZEN_API_KEY");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                var ocPaths = EnumerateCandidatePaths(home, @".opencode\auth.json", @".local\share\opencode\auth.json")
                    .Concat(new[] { Path.Combine(local, @"opencode\auth.json") });
                foreach (string path in ocPaths)
                {
                    if (TryReadOpenCodeAuth(path, out var cred))
                        return cred;
                }
                string? dp = ReadDpapiKey("opencode");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            case "cursor":
            {
                string? env = ReadEnvFirst("CURSOR_API_KEY");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                string? dp = ReadDpapiKey("cursor");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            case "deepseek":
            {
                string? env = ReadEnvFirst("DEEPSEEK_API_KEY");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                string? dp = ReadDpapiKey("deepseek");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            case "kimi":
            {
                string? env = ReadEnvFirst("MOONSHOT_API_KEY");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                string? dp = ReadDpapiKey("kimi");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            case "openrouter":
            {
                string? env = ReadEnvFirst("OPENROUTER_API_KEY");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                string? dp = ReadDpapiKey("openrouter");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            default:
                return null;
        }
    }

    private string? ReadDpapiKey(string providerId)
    {
        var dict = _config.Current.AiQuota.EncryptedApiKeysBase64;
        if (!dict.TryGetValue(providerId, out string? enc) || string.IsNullOrWhiteSpace(enc))
            return null;
        return DecryptSecretBase64(enc);
    }

    private static string? ReadEnvFirst(params string[] names)
    {
        foreach (string n in names)
        {
            string? val = Environment.GetEnvironmentVariable(n)?.Trim();
            if (!string.IsNullOrWhiteSpace(val)) return val;
        }
        return null;
    }

    private static IEnumerable<string> EnumerateCandidatePaths(string winHome, params string[] relativePaths)
    {
        foreach (string rel in relativePaths)
            yield return Path.Combine(winHome, rel);
    }

    private static bool IsCliPresent(string providerId)
    {
        string cmd = providerId switch
        {
            "claude" => "claude",
            "codex" => "codex",
            "copilot" => "gh",
            "opencode" => "opencode",
            _ => string.Empty
        };
        if (string.IsNullOrEmpty(cmd)) return false;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;

        foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (string ext in new[] { ".exe", ".cmd", ".bat", "" })
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, cmd + ext))) return true;
                }
                catch { }
            }
        }
        return false;
    }

    private static bool TryReadClaudeCredentials(string path, long nowMs, out ResolvedCredential? cred)
    {
        cred = null;
        try
        {
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var auth = doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) && oauth.ValueKind == JsonValueKind.Object
                ? oauth
                : doc.RootElement;

            if (auth.TryGetProperty("expiresAt", out var expEl) && expEl.TryGetInt64(out long expMs) && expMs > 0 && expMs <= nowMs)
                return false;

            string token = GetStr(auth, "accessToken", "access_token") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(token)) return false;

            string? email = GetStr(auth, "email") ?? GetStr(doc.RootElement, "email");
            string? plan = FormatPlanLabel(GetStr(auth, "subscriptionType"));
            cred = new ResolvedCredential(token, NativeAiAuthSource.CliFile, null, MaskEmail(email), plan);
            return true;
        }
        catch { return false; }
    }

    private static bool TryReadCodexCredentials(string path, out ResolvedCredential? cred)
    {
        cred = null;
        try
        {
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var tokens = doc.RootElement.TryGetProperty("tokens", out var tObj) && tObj.ValueKind == JsonValueKind.Object
                ? tObj
                : doc.RootElement;

            string token = GetStr(tokens, "access_token", "api_key") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(token)) return false;

            string? accountId = GetStr(tokens, "account_id");
            string? email = GetStr(tokens, "email");
            string? plan = GetStr(tokens, "plan_type", "chatgpt_plan_type");

            string? idToken = GetStr(tokens, "id_token");
            if (!string.IsNullOrWhiteSpace(idToken) && TryDecodeJwtPayload(idToken, out var claims))
            {
                email ??= GetStr(claims, "email");
                if (string.IsNullOrWhiteSpace(plan) &&
                    claims.TryGetProperty("https://api.openai.com/auth", out var authClaim) &&
                    authClaim.ValueKind == JsonValueKind.Object)
                {
                    plan = GetStr(authClaim, "chatgpt_plan_type");
                }
            }

            cred = new ResolvedCredential(token, NativeAiAuthSource.CliFile, accountId, MaskEmail(email), FormatPlanLabel(plan));
            return true;
        }
        catch { return false; }
    }

    private static bool TryReadCopilotAppsJson(string path, out ResolvedCredential? cred)
    {
        cred = null;
        try
        {
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                string? token = GetStr(prop.Value, "oauth_token");
                if (string.IsNullOrWhiteSpace(token)) continue;
                string? user = GetStr(prop.Value, "user", "login");
                string? plan = FormatPlanLabel(GetStr(prop.Value, "plan", "copilot_plan"));
                cred = new ResolvedCredential(token, NativeAiAuthSource.CliFile, null, user is not null ? $"@{user}" : null, plan);
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    private static bool TryReadOpenCodeAuth(string path, out ResolvedCredential? cred)
    {
        cred = null;
        try
        {
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            string? token = GetStr(doc.RootElement, "token", "access_token");
            if (string.IsNullOrWhiteSpace(token)) return false;
            cred = new ResolvedCredential(token, NativeAiAuthSource.CliFile, null, null, null);
            return true;
        }
        catch { return false; }
    }

    private static bool TryDecodeJwtPayload(string jwt, out JsonElement payload)
    {
        payload = default;
        try
        {
            string[] parts = jwt.Split('.');
            if (parts.Length < 2) return false;
            string s = parts[1].Replace('-', '+').Replace('_', '/');
            int pad = (4 - (s.Length % 4)) % 4;
            if (pad > 0) s = s.PadRight(s.Length + pad, '=');
            byte[] bytes = Convert.FromBase64String(s);
            using var doc = JsonDocument.Parse(bytes);
            payload = doc.RootElement.Clone();
            return payload.ValueKind == JsonValueKind.Object;
        }
        catch { return false; }
    }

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

    internal static string EncryptSecretBase64(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            byte[] protectedBytes = ProtectedData.Protect(bytes, DpapiEntropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    internal static string? DecryptSecretBase64(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        try
        {
            byte[] protectedBytes = Convert.FromBase64String(base64.Trim());
            byte[] clearBytes = ProtectedData.Unprotect(protectedBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
            try
            {
                string val = Encoding.UTF8.GetString(clearBytes).Trim();
                return string.IsNullOrEmpty(val) ? null : val;
            }
            finally
            {
                Array.Clear(clearBytes);
            }
        }
        catch { return null; }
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

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        _pollTimer.Dispose();
        _http.Dispose();
    }
}
