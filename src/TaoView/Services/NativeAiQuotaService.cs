using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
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
/// - Strictly opt-in: zero scheduled wakeups and zero network traffic unless TopBar.ShowAiQuota, AiQuota.Enabled,
///   or WidgetCardType.NativeAiQuota is enabled.
/// - Discovers local CLI credentials (Claude Code, Codex, Copilot, OpenCode) + env vars + DPAPI CurrentUser keys.
/// - Supports 429 Retry-After cooldowns and 30-minute stale-readings TTL (pruning expired reset windows).
/// </summary>
public sealed partial class NativeAiQuotaService : INativeAiQuotaService, IDisposable
{
    private const string KeyPoll = "aiquota.poll";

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
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly RuntimeActivityState? _activityState;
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
        : this(config, null, null)
    {
    }

    internal NativeAiQuotaService(IConfigService config, RuntimeScheduler? scheduler, RuntimeActivityState? activityState)
    {
        _config = config;
        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        _activityState = activityState;

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TaoView-Desktop/2.4");

        _config.ConfigChanged += OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged += OnActivityStateChanged;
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
    private void OnActivityStateChanged(RuntimeActivitySnapshot _) => UpdateTimerState(_config.Current);

    private void UpdateTimerState(TaoViewConfig cfg)
    {
        if (_disposed) return;

        bool active = IsFeatureActive(cfg);
        var act = _activityState?.Current;
        bool suspended = act is not null && (act.IsSystemSuspended || act.IsSessionLocked);

        if (active && !suspended)
        {
            int intervalMs = Math.Clamp(cfg.AiQuota.PollIntervalSeconds, 60, 1800) * 1000;
            _scheduler.SchedulePeriodic(
                KeyPoll,
                TimeSpan.FromMilliseconds(350),
                TimeSpan.FromMilliseconds(intervalMs),
                _ => RefreshInternalAsync(force: false),
                RuntimeWorkClass.BackgroundTelemetry);
        }
        else
        {
            _scheduler.Cancel(KeyPoll);
            if (!active && _latest.IsEnabled)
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
        if (_activityState is not null) _activityState.StateChanged -= OnActivityStateChanged;
        _scheduler.Cancel(KeyPoll);
        if (_ownsScheduler) _scheduler.Dispose();
        _http.Dispose();
    }
}
