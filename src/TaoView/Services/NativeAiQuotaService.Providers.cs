using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

public sealed partial class NativeAiQuotaService
{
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

        if (code is 401 or 403) return BuildAuthExpiredQuota(desc, cred, cliInstalled, nowUtc);
        if (code == 429) return BuildRateLimitedQuota(desc, cred, cliInstalled, nowUtc, retry);
        if (code != 200) return BuildErrorQuota(desc, cred, cliInstalled, nowUtc, $"http_{code}", $"Claude 接口返回 HTTP {code}");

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
            if (cn.StatusCode == 200) (code, body, retry) = cn;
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
        NativeAiProviderDescriptor desc, ResolvedCredential cred, bool cliInstalled, DateTimeOffset nowUtc,
        string? planLabel, string? balanceText, double? creditRatio,
        IReadOnlyList<NativeAiQuotaWindow> windows, IReadOnlyList<(string Label, string Value)>? details = null) => new()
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

    // ==================== Local Credential Discovery ====================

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
                    if (TryReadClaudeCredentials(path, nowMs, out var cred)) return cred;
                string? dp = ReadDpapiKey("claude");
                return dp is not null ? new(dp, NativeAiAuthSource.Dpapi, null, null, null) : null;
            }
            case "codex":
            {
                string? env = ReadEnvFirst("CODEX_API_KEY");
                if (env is not null) return new(env, NativeAiAuthSource.Env, null, null, null);
                foreach (string path in EnumerateCandidatePaths(home, @".codex\auth.json", @".local\share\codex\auth.json"))
                    if (TryReadCodexCredentials(path, out var cred)) return cred;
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
                    if (TryReadCopilotAppsJson(path, out var cred)) return cred;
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
                    if (TryReadOpenCodeAuth(path, out var cred)) return cred;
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
                try { if (File.Exists(Path.Combine(dir, cmd + ext))) return true; }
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
}
