using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Zero-leakage, multi-route GitHub Private Repository sync engine for QuickNotes.
/// - Security redlines: NEVER sends PAT during unauthenticated /zen route probes; NEVER uses untrusted public reverse proxies.
/// - Default-first: tries native OS network environment first (4.5s timeout); on failure/timeout, races
///   3+ safe acceleration routes in parallel and locks onto the lowest-RTT winner (cached for 10 min):
///   1) local-proxy (HTTPS CONNECT via auto-detected local proxy ports 7897/7890/7891/10808/10809/1080/20171)
///   2) doh-resolve (AliDNS / DNSPod DoH bypass + direct IP ConnectCallback with strict SNI=api.github.com)
///   3) official-edge-race (Zero-DNS concurrent race across 7 official GitHub IPv4 edge nodes with strict SNI)
///   4) custom-proxy (Optional user-supplied trusted HTTPS worker/proxy)
/// </summary>
public sealed class GitHubNotesSyncService : IDisposable
{
    private const string GitHubApiHost = "api.github.com";
    private const string GitHubApiBase = "https://api.github.com";
    private const string UserAgent = "TaoView-Desktop/2.1";
    private static readonly TimeSpan RouteCacheTtl = TimeSpan.FromMinutes(10);

    private static readonly int[] LocalProxyPorts = { 7897, 7890, 7891, 10808, 10809, 1080, 20171 };

    private static readonly string[] OfficialEdgeIps =
    {
        "140.82.121.6",
        "140.82.113.6",
        "140.82.112.6",
        "20.27.177.116",
        "20.205.243.168",
        "20.200.245.245",
        "140.82.114.6"
    };

    private static readonly HashSet<string> TrustedPublicGitHubHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    private readonly ConcurrentDictionary<string, (IPAddress Ip, string Source, DateTime CachedAtUtc)> _dohHostCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private sealed class ResolvedRoute
    {
        public string RouteId { get; init; } = GitHubRouteIds.Default;
        public string DisplayName { get; init; } = "本机默认网络";
        public string Description { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public string? DirectIp { get; init; }
        public int? LocalProxyPort { get; init; }
        public string? CustomBaseUrl { get; init; }
        public int LatencyMs { get; init; }
    }

    private sealed class RemoteNotesEnvelope
    {
        public int SchemaVersion { get; set; } = 1;
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
        public List<QuickNoteEntry> Notes { get; set; } = new();
    }

    private readonly object _cacheLock = new();
    private ResolvedRoute? _cachedFallbackRoute;
    private string _cachedRouteSettingsKey = string.Empty;
    private DateTime _cachedFallbackAtUtc = DateTime.MinValue;

    public static string GetRouteDisplayName(string? routeId) => (routeId ?? string.Empty).ToLowerInvariant() switch
    {
        GitHubRouteIds.Auto => "自动（默认优先）",
        GitHubRouteIds.Default => "本机默认网络",
        GitHubRouteIds.LocalProxy => "本地代理加速",
        GitHubRouteIds.DohResolve => "DoH 直连",
        GitHubRouteIds.OfficialEdgeRace => "官方边缘竞速",
        GitHubRouteIds.CustomProxy => "自定义反代",
        _ => "本机默认网络"
    };

    public void InvalidateRouteCache()
    {
        lock (_cacheLock)
        {
            _cachedFallbackRoute = null;
            _cachedRouteSettingsKey = string.Empty;
            _cachedFallbackAtUtc = DateTime.MinValue;
        }
        _dohHostCache.Clear();
    }

    internal static string BuildRouteSettingsKey(QuickNotesSyncSettings settings)
    {
        string pref = string.IsNullOrWhiteSpace(settings.PreferredRoute)
            ? GitHubRouteIds.Auto
            : settings.PreferredRoute.Trim().ToLowerInvariant();
        string custom = TryNormalizeCustomBaseUrl(settings.CustomProxyBaseUrl, out var norm) ? norm : string.Empty;
        return $"{pref}|{custom}";
    }

    private static bool IsRouteAuthorizedForSettings(ResolvedRoute route, QuickNotesSyncSettings settings)
    {
        if (route.RouteId != GitHubRouteIds.CustomProxy) return true;
        return TryNormalizeCustomBaseUrl(settings.CustomProxyBaseUrl, out var curCustom) &&
               !string.IsNullOrEmpty(route.CustomBaseUrl) &&
               string.Equals(route.CustomBaseUrl, curCustom, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Concurrently probes Route 0 (default) + all safe acceleration channels using unauthenticated GET /zen.
    /// PAT is NEVER transmitted during probing.
    /// </summary>
    public async Task<IReadOnlyList<GitHubRouteProbeResult>> ProbeAllRoutesAsync(
        QuickNotesSyncSettings settings,
        CancellationToken ct = default)
    {
        var tasks = new List<Task<(GitHubRouteProbeResult Result, ResolvedRoute? Resolved)>>
        {
            ProbeDefaultRouteAsync(ct),
            ProbeLocalProxyRouteAsync(ct),
            ProbeDohResolveRouteAsync(ct),
            ProbeOfficialEdgeRaceRouteAsync(ct)
        };

        if (TryNormalizeCustomBaseUrl(settings.CustomProxyBaseUrl, out string customBase))
        {
            tasks.Add(ProbeCustomProxyRouteAsync(customBase, ct));
        }

        var completed = await Task.WhenAll(tasks).ConfigureAwait(false);

        // Select winning route according to preference
        string pref = string.IsNullOrWhiteSpace(settings.PreferredRoute)
            ? GitHubRouteIds.Auto
            : settings.PreferredRoute.Trim().ToLowerInvariant();

        string? selectedId = null;
        if (pref == GitHubRouteIds.Auto)
        {
            var defaultProbe = completed.FirstOrDefault(x => x.Result.RouteId == GitHubRouteIds.Default);
            if (defaultProbe.Result is { Available: true })
            {
                selectedId = GitHubRouteIds.Default;
            }
            else
            {
                var fastestFallback = completed
                    .Where(x => x.Result.Available && x.Resolved is not null)
                    .OrderBy(x => x.Result.LatencyMs)
                    .FirstOrDefault();
                if (fastestFallback.Resolved is not null)
                {
                    selectedId = fastestFallback.Result.RouteId;
                    CacheFallbackRoute(fastestFallback.Resolved, settings);
                }
            }
        }
        else
        {
            var explicitProbe = completed.FirstOrDefault(x => x.Result.RouteId == pref && x.Result.Available);
            if (explicitProbe.Result is { Available: true })
            {
                selectedId = explicitProbe.Result.RouteId;
                if (explicitProbe.Resolved is not null && pref != GitHubRouteIds.Default)
                {
                    CacheFallbackRoute(explicitProbe.Resolved, settings);
                }
            }
        }

        return completed
            .Select(x => new GitHubRouteProbeResult
            {
                RouteId = x.Result.RouteId,
                DisplayName = x.Result.DisplayName,
                Description = x.Result.Description,
                Available = x.Result.Available,
                LatencyMs = x.Result.LatencyMs,
                Detail = x.Result.Detail,
                IsSelected = selectedId is not null && x.Result.RouteId == selectedId
            })
            .ToList();
    }

    public async Task<(NotesSyncResult Result, IReadOnlyList<GitHubRouteProbeResult> Probes)> TestConnectionAsync(
        QuickNotesSyncSettings settings,
        string plaintextToken,
        CancellationToken ct = default)
    {
        var probes = await ProbeAllRoutesAsync(settings, ct).ConfigureAwait(false);

        if (!TryParseRepo(settings.Repository, out string owner, out string repo))
        {
            return (new NotesSyncResult
            {
                Succeeded = false,
                Message = "仓库格式无效，请输入 owner/repo（例如 yourname/taoview-notes）"
            }, probes);
        }

        if (string.IsNullOrWhiteSpace(plaintextToken))
        {
            var best = probes.FirstOrDefault(p => p.IsSelected) ?? probes.FirstOrDefault(p => p.Available);
            return (new NotesSyncResult
            {
                Succeeded = false,
                RouteId = best?.RouteId ?? string.Empty,
                RouteDisplayName = best?.DisplayName ?? string.Empty,
                LatencyMs = best?.LatencyMs ?? 0,
                Message = best is not null
                    ? $"网络测速完成（可用通道：{best.DisplayName} {best.LatencyMs}ms），请填写 GitHub 密钥后再测试仓库权限"
                    : "所有通道均不可达，请检查网络连接或自定义加速地址"
            }, probes);
        }

        var (route, resolveError) = await ResolveActiveRouteAsync(settings, ct).ConfigureAwait(false);
        if (route is null)
        {
            return (new NotesSyncResult
            {
                Succeeded = false,
                Message = resolveError ?? "无法连接 GitHub API，请检查网络或配置本地代理/自定义加速"
            }, probes);
        }

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = CreateClientForRoute(route, TimeSpan.FromSeconds(10));
            using var req = CreateAuthedRequest(HttpMethod.Get, BuildApiUri(route, $"/repos/{owner}/{repo}"), plaintextToken);
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();

            if (resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                bool isPrivate = false;
                string defaultBranch = settings.Branch;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("private", out var privEl) && privEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        isPrivate = privEl.GetBoolean();
                    if (doc.RootElement.TryGetProperty("default_branch", out var brEl) && brEl.ValueKind == JsonValueKind.String)
                        defaultBranch = brEl.GetString() ?? defaultBranch;
                }
                catch { }

                if (!isPrivate)
                {
                    return (new NotesSyncResult
                    {
                        Succeeded = false,
                        RouteId = route.RouteId,
                        RouteDisplayName = route.DisplayName,
                        LatencyMs = (int)sw.ElapsedMilliseconds,
                        Message = $"仅支持私有仓库：{owner}/{repo} 当前为公开仓库，请改为 Private"
                    }, probes);
                }

                return (new NotesSyncResult
                {
                    Succeeded = true,
                    RouteId = route.RouteId,
                    RouteDisplayName = route.DisplayName,
                    LatencyMs = (int)sw.ElapsedMilliseconds,
                    Message = $"连接成功：{owner}/{repo}（私有，分支 {defaultBranch}）· {route.DisplayName} ({sw.ElapsedMilliseconds}ms)"
                }, probes);
            }

            return (new NotesSyncResult
            {
                Succeeded = false,
                RouteId = route.RouteId,
                RouteDisplayName = route.DisplayName,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Message = FormatGitHubHttpError(resp.StatusCode, owner, repo)
            }, probes);
        }
        catch (Exception ex)
        {
            sw.Stop();
            InvalidateRouteCache();
            return (new NotesSyncResult
            {
                Succeeded = false,
                RouteId = route.RouteId,
                RouteDisplayName = route.DisplayName,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Message = $"连接失败（{route.DisplayName}）：{ex.Message}"
            }, probes);
        }
    }

    /// <summary>
    /// Pulls remote JSON from GitHub Contents API, performs lossless bidirectional merge by Id + UpdatedAtUtc
    /// (preserving tombstones), and pushes back only if remote differs. Handles 404 (new file) and 409 (SHA race).
    /// </summary>
    public async Task<(NotesSyncResult Result, List<QuickNoteEntry>? MergedNotes)> SyncNotesAsync(
        QuickNotesSyncSettings settings,
        string plaintextToken,
        IReadOnlyList<QuickNoteEntry> localNotes,
        CancellationToken ct = default)
    {
        if (!TryParseRepo(settings.Repository, out string owner, out string repo))
        {
            return (new NotesSyncResult { Succeeded = false, Message = "仓库格式无效，请输入 owner/repo" }, null);
        }

        if (string.IsNullOrWhiteSpace(plaintextToken))
        {
            return (new NotesSyncResult { Succeeded = false, Message = "尚未配置 GitHub 密钥（PAT）" }, null);
        }

        string branch = string.IsNullOrWhiteSpace(settings.Branch) ? "main" : settings.Branch.Trim();
        string filePath = NormalizeFilePath(settings.FilePath);

        // Try active route (default-first in auto mode, falling back to fastest safe acceleration route)
        var (route, resolveError) = await ResolveActiveRouteAsync(settings, ct).ConfigureAwait(false);
        if (route is null)
        {
            return (new NotesSyncResult
            {
                Succeeded = false,
                Message = resolveError ?? "所有 GitHub 同步通道均不可用，请检查网络"
            }, null);
        }

        var attempt = await SyncOverRouteAsync(route, settings, owner, repo, branch, filePath, plaintextToken, localNotes, ct).ConfigureAwait(false);

        // If default route failed in auto mode due to transport error, invalidate & fall back to fastest accelerated route!
        if (!attempt.Result.Succeeded &&
            attempt.WasTransportError &&
            string.Equals(settings.PreferredRoute, GitHubRouteIds.Auto, StringComparison.OrdinalIgnoreCase) &&
            route.RouteId == GitHubRouteIds.Default)
        {
            InvalidateRouteCache();
            var fallback = await RaceFastestFallbackRouteAsync(settings, ct).ConfigureAwait(false);
            if (fallback is not null)
            {
                CacheFallbackRoute(fallback, settings);
                attempt = await SyncOverRouteAsync(fallback, settings, owner, repo, branch, filePath, plaintextToken, localNotes, ct).ConfigureAwait(false);
            }
        }
        else if (!attempt.Result.Succeeded && attempt.WasTransportError)
        {
            InvalidateRouteCache();
        }

        return (attempt.Result, attempt.MergedNotes);
    }

    // ==================== Public Unauthenticated Accelerated Transport (Extensions / Catalog / Assets) ====================

    public async Task<(bool Ok, HttpStatusCode StatusCode, string Body, string RouteId, string RouteDisplayName, string? Error)> GetPublicApiJsonAsync(
        QuickNotesSyncSettings settings,
        string apiPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiPath) || !apiPath.StartsWith('/'))
            return (false, HttpStatusCode.BadRequest, string.Empty, string.Empty, string.Empty, "无效的 GitHub API 路径");

        return await ExecutePublicRequestWithRouteFallbackAsync(
            settings,
            async (route, token) =>
            {
                string url = BuildApiUri(route, apiPath);
                using var client = CreateMultiHostClientForRoute(route, TimeSpan.FromSeconds(12));
                using var resp = await SendPublicWithValidatedRedirectsAsync(
                    client,
                    url,
                    acceptHeader: "application/vnd.github+json",
                    route.CustomBaseUrl,
                    HttpCompletionOption.ResponseContentRead,
                    token).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                return (resp.IsSuccessStatusCode, resp.StatusCode, body,
                    resp.IsSuccessStatusCode ? null : $"GitHub API 返回 HTTP {(int)resp.StatusCode}");
            },
            ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, HttpStatusCode StatusCode, string Body, string RouteId, string RouteDisplayName, string? Error)> GetPublicTextAssetAsync(
        QuickNotesSyncSettings settings,
        string downloadUrl,
        string? apiAssetPath,
        int maxBytes = 2 * 1024 * 1024,
        CancellationToken ct = default)
    {
        TryNormalizeCustomBaseUrl(settings.CustomProxyBaseUrl, out string normCustom);
        if (!IsTrustedPublicGitHubUrl(downloadUrl, normCustom))
            return (false, HttpStatusCode.BadRequest, string.Empty, string.Empty, string.Empty, "下载地址未通过安全域校验");

        return await ExecutePublicRequestWithRouteFallbackAsync(
            settings,
            async (route, token) =>
            {
                bool preferApiAsset = !string.IsNullOrWhiteSpace(apiAssetPath) &&
                    (route.RouteId == GitHubRouteIds.CustomProxy || route.RouteId == GitHubRouteIds.OfficialEdgeRace);
                string targetUrl = preferApiAsset ? BuildApiUri(route, apiAssetPath!) : downloadUrl;
                string accept = preferApiAsset ? "application/octet-stream" : "*/*";

                using var client = CreateMultiHostClientForRoute(route, TimeSpan.FromSeconds(20));
                using var resp = await SendPublicWithValidatedRedirectsAsync(
                    client,
                    targetUrl,
                    acceptHeader: accept,
                    route.CustomBaseUrl,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                {
                    return (false, resp.StatusCode, string.Empty, $"下载文本资产失败 (HTTP {(int)resp.StatusCode})");
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var ms = new MemoryStream();
                byte[] buffer = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    if (ms.Length + read > maxBytes)
                        return (false, HttpStatusCode.RequestEntityTooLarge, string.Empty, "资产体积超出安全上限");
                    ms.Write(buffer, 0, read);
                }

                string text = Encoding.UTF8.GetString(ms.ToArray());
                return (true, resp.StatusCode, text, null);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string RouteId, string RouteDisplayName, string? Error)> DownloadPublicAssetToFileAsync(
        QuickNotesSyncSettings settings,
        string downloadUrl,
        string? apiAssetPath,
        string destinationPath,
        long expectedTotalBytes = 0,
        IProgress<(long ReceivedBytes, long TotalBytes)>? progress = null,
        CancellationToken ct = default)
    {
        TryNormalizeCustomBaseUrl(settings.CustomProxyBaseUrl, out string normCustom);
        if (!IsTrustedPublicGitHubUrl(downloadUrl, normCustom))
            return (false, string.Empty, string.Empty, "下载地址未通过安全域校验");

        var (ok, _, _, routeId, routeDisplay, err) = await ExecutePublicRequestWithRouteFallbackAsync(
            settings,
            async (route, token) =>
            {
                bool preferApiAsset = !string.IsNullOrWhiteSpace(apiAssetPath) &&
                    (route.RouteId == GitHubRouteIds.CustomProxy || route.RouteId == GitHubRouteIds.OfficialEdgeRace);
                string targetUrl = preferApiAsset ? BuildApiUri(route, apiAssetPath!) : downloadUrl;
                string accept = preferApiAsset ? "application/octet-stream" : "*/*";

                using var client = CreateMultiHostClientForRoute(route, TimeSpan.FromMinutes(5));
                using var resp = await SendPublicWithValidatedRedirectsAsync(
                    client,
                    targetUrl,
                    acceptHeader: accept,
                    route.CustomBaseUrl,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                {
                    return (false, resp.StatusCode, string.Empty, $"下载失败 (HTTP {(int)resp.StatusCode})");
                }

                long total = resp.Content.Headers.ContentLength ?? expectedTotalBytes;
                long received = 0;
                var sw = Stopwatch.StartNew();
                long lastReportMs = 0;

                string? parentDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrWhiteSpace(parentDir)) Directory.CreateDirectory(parentDir);

                await using (var src = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    byte[] buffer = new byte[65536];
                    int read;
                    while ((read = await src.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        received += read;
                        long nowMs = sw.ElapsedMilliseconds;
                        if (progress is not null && nowMs - lastReportMs >= 100)
                        {
                            lastReportMs = nowMs;
                            progress.Report((received, total));
                        }
                    }
                }
                progress?.Report((received, total > 0 ? total : received));
                return (true, resp.StatusCode, string.Empty, null);
            },
            ct).ConfigureAwait(false);

        return (ok, routeId, routeDisplay, err);
    }

    private async Task<(bool Ok, HttpStatusCode StatusCode, string Body, string RouteId, string RouteDisplayName, string? Error)> ExecutePublicRequestWithRouteFallbackAsync(
        QuickNotesSyncSettings settings,
        Func<ResolvedRoute, CancellationToken, Task<(bool Ok, HttpStatusCode StatusCode, string Body, string? Error)>> executor,
        CancellationToken ct)
    {
        var (route, resolveError) = await ResolveActiveRouteAsync(settings, ct).ConfigureAwait(false);
        if (route is null)
        {
            return (false, HttpStatusCode.ServiceUnavailable, string.Empty, string.Empty, string.Empty,
                resolveError ?? "无法连接 GitHub，请检查网络或加速通道设置");
        }

        async Task<(bool Ok, HttpStatusCode Code, string Body, string? Err, bool TransportErr)> RunOnce(ResolvedRoute r)
        {
            try
            {
                var (ok, code, body, err) = await executor(r, ct).ConfigureAwait(false);
                return (ok, code, body, err, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or SocketException or IOException)
            {
                return (false, HttpStatusCode.ServiceUnavailable, string.Empty, $"网络异常（{r.DisplayName}）：{ShortError(ex)}", true);
            }
        }

        var attempt = await RunOnce(route).ConfigureAwait(false);
        if (!attempt.Ok &&
            attempt.TransportErr &&
            string.Equals(settings.PreferredRoute, GitHubRouteIds.Auto, StringComparison.OrdinalIgnoreCase) &&
            route.RouteId == GitHubRouteIds.Default)
        {
            InvalidateRouteCache();
            var fallback = await RaceFastestFallbackRouteAsync(settings, ct).ConfigureAwait(false);
            if (fallback is not null)
            {
                CacheFallbackRoute(fallback, settings);
                route = fallback;
                attempt = await RunOnce(fallback).ConfigureAwait(false);
            }
        }
        else if (!attempt.Ok && attempt.TransportErr)
        {
            InvalidateRouteCache();
        }

        return (attempt.Ok, attempt.Code, attempt.Body, route.RouteId, route.DisplayName, attempt.Err);
    }

    private static async Task<HttpResponseMessage> SendPublicWithValidatedRedirectsAsync(
        HttpClient client,
        string initialUrl,
        string acceptHeader,
        string? normalizedCustomBaseUrl,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        string currentUrl = initialUrl;
        for (int hop = 0; hop < 6; hop++)
        {
            if (!IsTrustedPublicGitHubUrl(currentUrl, normalizedCustomBaseUrl))
                throw new HttpRequestException($"Blocked untrusted redirect target: {currentUrl}");

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            if (!string.IsNullOrWhiteSpace(acceptHeader))
                req.Headers.Accept.ParseAdd(acceptHeader);

            var resp = await client.SendAsync(req, completionOption, ct).ConfigureAwait(false);
            int status = (int)resp.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                Uri? loc = resp.Headers.Location;
                resp.Dispose();
                if (loc is null)
                    throw new HttpRequestException("Redirect missing Location header");

                Uri resolved = loc.IsAbsoluteUri ? loc : new Uri(new Uri(currentUrl), loc);
                currentUrl = resolved.ToString();
                continue;
            }

            return resp;
        }

        throw new HttpRequestException("Too many redirects while downloading GitHub asset");
    }

    private async Task<(NotesSyncResult Result, List<QuickNoteEntry>? MergedNotes, bool WasTransportError)> SyncOverRouteAsync(
        ResolvedRoute route,
        QuickNotesSyncSettings settings,
        string owner,
        string repo,
        string branch,
        string filePath,
        string token,
        IReadOnlyList<QuickNoteEntry> localNotes,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!IsRouteAuthorizedForSettings(route, settings))
        {
            InvalidateRouteCache();
            return (new NotesSyncResult
            {
                Succeeded = false,
                RouteId = route.RouteId,
                RouteDisplayName = route.DisplayName,
                Message = "加速地址配置已变更，请重试同步"
            }, null, false);
        }

        try
        {
            using var client = CreateClientForRoute(route, TimeSpan.FromSeconds(12));

            // 0. Fail-closed private repository verification (never upload personal notes to a public repo!)
            string repoUrl = BuildApiUri(route, $"/repos/{owner}/{repo}");
            using (var repoReq = CreateAuthedRequest(HttpMethod.Get, repoUrl, token))
            using (var repoResp = await client.SendAsync(repoReq, ct).ConfigureAwait(false))
            {
                if (!repoResp.IsSuccessStatusCode)
                {
                    sw.Stop();
                    return (new NotesSyncResult
                    {
                        Succeeded = false,
                        RouteId = route.RouteId,
                        RouteDisplayName = route.DisplayName,
                        LatencyMs = (int)sw.ElapsedMilliseconds,
                        Message = FormatGitHubHttpError(repoResp.StatusCode, owner, repo)
                    }, null, false);
                }

                string repoBody = await repoResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                bool confirmedPrivate = false;
                try
                {
                    using var repoDoc = JsonDocument.Parse(repoBody);
                    if (repoDoc.RootElement.TryGetProperty("private", out var privEl) && privEl.ValueKind == JsonValueKind.True)
                        confirmedPrivate = true;
                }
                catch { }

                if (!confirmedPrivate)
                {
                    sw.Stop();
                    return (new NotesSyncResult
                    {
                        Succeeded = false,
                        RouteId = route.RouteId,
                        RouteDisplayName = route.DisplayName,
                        LatencyMs = (int)sw.ElapsedMilliseconds,
                        Message = $"已拦截同步：{owner}/{repo} 非私有仓库"
                    }, null, false);
                }
            }

            for (int retry = 0; retry < 2; retry++)
            {
                // 1. Pull remote file (if exists)
                string encodedPath = EncodeGitHubPath(filePath);
                string getUrl = BuildApiUri(route, $"/repos/{owner}/{repo}/contents/{encodedPath}?ref={Uri.EscapeDataString(branch)}");
                using var getReq = CreateAuthedRequest(HttpMethod.Get, getUrl, token);
                using var getResp = await client.SendAsync(getReq, ct).ConfigureAwait(false);

                string? remoteSha = null;
                List<QuickNoteEntry> remoteNotes = new();
                string? remoteCanonicalJson = null;

                if (getResp.StatusCode == HttpStatusCode.OK)
                {
                    string body = await getResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("sha", out var shaEl) && shaEl.ValueKind == JsonValueKind.String)
                        remoteSha = shaEl.GetString();

                    string encoding = doc.RootElement.TryGetProperty("encoding", out var encEl) && encEl.ValueKind == JsonValueKind.String
                        ? encEl.GetString() ?? string.Empty
                        : string.Empty;

                    if (!string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase) ||
                        !doc.RootElement.TryGetProperty("content", out var contentEl) ||
                        contentEl.ValueKind != JsonValueKind.String)
                    {
                        sw.Stop();
                        return (new NotesSyncResult
                        {
                            Succeeded = false,
                            RouteId = route.RouteId,
                            RouteDisplayName = route.DisplayName,
                            LatencyMs = (int)sw.ElapsedMilliseconds,
                            Message = "远端便签编码异常，已中止同步以防覆盖"
                        }, null, false);
                    }

                    string rawB64 = (contentEl.GetString() ?? string.Empty).Replace("\n", "").Replace("\r", "");
                    if (rawB64.Length == 0)
                    {
                        sw.Stop();
                        return (new NotesSyncResult
                        {
                            Succeeded = false,
                            RouteId = route.RouteId,
                            RouteDisplayName = route.DisplayName,
                            LatencyMs = (int)sw.ElapsedMilliseconds,
                            Message = "远端便签内容为空，已中止同步以防覆盖"
                        }, null, false);
                    }

                    string decodedJson;
                    try
                    {
                        decodedJson = Encoding.UTF8.GetString(Convert.FromBase64String(rawB64));
                    }
                    catch
                    {
                        sw.Stop();
                        return (new NotesSyncResult
                        {
                            Succeeded = false,
                            RouteId = route.RouteId,
                            RouteDisplayName = route.DisplayName,
                            LatencyMs = (int)sw.ElapsedMilliseconds,
                            Message = "远端便签解码失败，已中止同步以防覆盖"
                        }, null, false);
                    }

                    if (!TryDeserializeNotesEnvelope(decodedJson, out var parsedRemote))
                    {
                        sw.Stop();
                        return (new NotesSyncResult
                        {
                            Succeeded = false,
                            RouteId = route.RouteId,
                            RouteDisplayName = route.DisplayName,
                            LatencyMs = (int)sw.ElapsedMilliseconds,
                            Message = "远端便签 JSON 格式异常，已中止同步以防覆盖"
                        }, null, false);
                    }

                    remoteCanonicalJson = decodedJson;
                    remoteNotes = parsedRemote;
                }
                else if (getResp.StatusCode == HttpStatusCode.NotFound)
                {
                    // File or branch doesn't exist yet — we will create it on PUT
                    remoteSha = null;
                }
                else
                {
                    sw.Stop();
                    return (new NotesSyncResult
                    {
                        Succeeded = false,
                        RouteId = route.RouteId,
                        RouteDisplayName = route.DisplayName,
                        LatencyMs = (int)sw.ElapsedMilliseconds,
                        Message = FormatGitHubHttpError(getResp.StatusCode, owner, repo)
                    }, null, false);
                }

                // 2. Lossless bidirectional merge by Id + UpdatedAtUtc
                var merged = MergeNotes(localNotes, remoteNotes);
                int activeCount = merged.Count(n => !n.IsDeleted);

                string payloadJson = SerializeNotesEnvelope(merged);

                // Skip PUT if remote already has identical content
                if (remoteSha is not null &&
                    remoteCanonicalJson is not null &&
                    AreNoteListsEquivalent(merged, remoteNotes))
                {
                    sw.Stop();
                    foreach (var n in merged) n.RemoteSha = remoteSha;
                    return (new NotesSyncResult
                    {
                        Succeeded = true,
                        RouteId = route.RouteId,
                        RouteDisplayName = route.DisplayName,
                        LatencyMs = (int)sw.ElapsedMilliseconds,
                        MergedNotesCount = activeCount,
                        Message = $"已是最新（{activeCount} 条便签）· {route.DisplayName} ({sw.ElapsedMilliseconds}ms)"
                    }, merged, false);
                }

                // 3. Push merged JSON via GitHub Contents API PUT
                var putBody = new Dictionary<string, object?>
                {
                    ["message"] = $"Sync TaoView QuickNotes ({DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z)",
                    ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson)),
                    ["branch"] = branch
                };
                if (!string.IsNullOrEmpty(remoteSha))
                {
                    putBody["sha"] = remoteSha;
                }

                string putUrl = BuildApiUri(route, $"/repos/{owner}/{repo}/contents/{encodedPath}");
                using var putReq = CreateAuthedRequest(HttpMethod.Put, putUrl, token);
                putReq.Content = new StringContent(JsonSerializer.Serialize(putBody), Encoding.UTF8, "application/json");
                using var putResp = await client.SendAsync(putReq, ct).ConfigureAwait(false);

                if (putResp.IsSuccessStatusCode)
                {
                    string putRespBody = await putResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    string? newSha = remoteSha;
                    try
                    {
                        using var doc = JsonDocument.Parse(putRespBody);
                        if (doc.RootElement.TryGetProperty("content", out var cEl) &&
                            cEl.TryGetProperty("sha", out var sEl) &&
                            sEl.ValueKind == JsonValueKind.String)
                        {
                            newSha = sEl.GetString();
                        }
                    }
                    catch { }

                    foreach (var n in merged) n.RemoteSha = newSha;
                    sw.Stop();
                    return (new NotesSyncResult
                    {
                        Succeeded = true,
                        RouteId = route.RouteId,
                        RouteDisplayName = route.DisplayName,
                        LatencyMs = (int)sw.ElapsedMilliseconds,
                        MergedNotesCount = activeCount,
                        Message = $"同步成功（{activeCount} 条便签）· {route.DisplayName} ({sw.ElapsedMilliseconds}ms)"
                    }, merged, false);
                }

                if (putResp.StatusCode == HttpStatusCode.Conflict && retry == 0)
                {
                    // Remote changed concurrently — retry loop to re-pull and re-merge cleanly
                    continue;
                }

                sw.Stop();
                return (new NotesSyncResult
                {
                    Succeeded = false,
                    RouteId = route.RouteId,
                    RouteDisplayName = route.DisplayName,
                    LatencyMs = (int)sw.ElapsedMilliseconds,
                    Message = FormatGitHubHttpError(putResp.StatusCode, owner, repo)
                }, null, false);
            }

            sw.Stop();
            return (new NotesSyncResult
            {
                Succeeded = false,
                RouteId = route.RouteId,
                RouteDisplayName = route.DisplayName,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Message = "远端发生并发写入冲突，请稍后重试"
            }, null, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or SocketException or IOException)
        {
            sw.Stop();
            return (new NotesSyncResult
            {
                Succeeded = false,
                RouteId = route.RouteId,
                RouteDisplayName = route.DisplayName,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Message = $"网络异常（{route.DisplayName}）：{ex.Message}"
            }, null, true);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (new NotesSyncResult
            {
                Succeeded = false,
                RouteId = route.RouteId,
                RouteDisplayName = route.DisplayName,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Message = $"同步失败：{ex.Message}"
            }, null, false);
        }
    }

    private async Task<(ResolvedRoute? Route, string? Error)> ResolveActiveRouteAsync(
        QuickNotesSyncSettings settings,
        CancellationToken ct)
    {
        string pref = string.IsNullOrWhiteSpace(settings.PreferredRoute)
            ? GitHubRouteIds.Auto
            : settings.PreferredRoute.Trim().ToLowerInvariant();

        if (pref == GitHubRouteIds.Default)
        {
            var (res, resolved) = await ProbeDefaultRouteAsync(ct).ConfigureAwait(false);
            return resolved is not null
                ? (resolved, null)
                : (null, $"本机默认网络不可达：{res.Detail}");
        }

        if (pref == GitHubRouteIds.LocalProxy)
        {
            var (res, resolved) = await ProbeLocalProxyRouteAsync(ct).ConfigureAwait(false);
            return resolved is not null ? (resolved, null) : (null, $"本地代理端口不可用：{res.Detail}");
        }

        if (pref == GitHubRouteIds.DohResolve)
        {
            var (res, resolved) = await ProbeDohResolveRouteAsync(ct).ConfigureAwait(false);
            return resolved is not null ? (resolved, null) : (null, $"DoH 抗污染直连不可用：{res.Detail}");
        }

        if (pref == GitHubRouteIds.OfficialEdgeRace)
        {
            var (res, resolved) = await ProbeOfficialEdgeRaceRouteAsync(ct).ConfigureAwait(false);
            return resolved is not null ? (resolved, null) : (null, $"GitHub 官方边缘竞速不可用：{res.Detail}");
        }

        if (pref == GitHubRouteIds.CustomProxy)
        {
            if (!TryNormalizeCustomBaseUrl(settings.CustomProxyBaseUrl, out string customBase))
                return (null, "请先填写有效的 HTTPS 自定义加速地址（例如 https://gh-api.example.com）");

            var (res, resolved) = await ProbeCustomProxyRouteAsync(customBase, ct).ConfigureAwait(false);
            return resolved is not null ? (resolved, null) : (null, $"自定义反代不可用：{res.Detail}");
        }

        // Auto mode: ALWAYS try native OS default environment first (4.5s timeout)!
        var defaultProbe = await ProbeDefaultRouteAsync(ct).ConfigureAwait(false);
        if (defaultProbe.Resolved is not null)
        {
            return (defaultProbe.Resolved, null);
        }

        // Native default failed/timed out -> check 10-min cached fastest acceleration route (bound to current settings!)
        var cached = GetCachedFallbackRoute(settings);
        if (cached is not null)
        {
            return (cached, null);
        }

        // Race all safe acceleration channels in parallel and pick lowest RTT
        var winner = await RaceFastestFallbackRouteAsync(settings, ct).ConfigureAwait(false);
        if (winner is not null)
        {
            CacheFallbackRoute(winner, settings);
            return (winner, null);
        }

        return (null, "本机默认网络与全部安全加速通道均不可达，请检查网络连接");
    }

    private async Task<ResolvedRoute?> RaceFastestFallbackRouteAsync(
        QuickNotesSyncSettings settings,
        CancellationToken ct)
    {
        var tasks = new List<Task<(GitHubRouteProbeResult Result, ResolvedRoute? Resolved)>>
        {
            ProbeLocalProxyRouteAsync(ct),
            ProbeDohResolveRouteAsync(ct),
            ProbeOfficialEdgeRaceRouteAsync(ct)
        };

        if (TryNormalizeCustomBaseUrl(settings.CustomProxyBaseUrl, out string customBase))
        {
            tasks.Add(ProbeCustomProxyRouteAsync(customBase, ct));
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results
            .Where(x => x.Result.Available && x.Resolved is not null)
            .OrderBy(x => x.Result.LatencyMs)
            .Select(x => x.Resolved)
            .FirstOrDefault();
    }

    private async Task<(GitHubRouteProbeResult Result, ResolvedRoute? Resolved)> ProbeDefaultRouteAsync(CancellationToken ct)
    {
        var route = new ResolvedRoute
        {
            RouteId = GitHubRouteIds.Default,
            DisplayName = "本机默认网络",
            Description = "遵循系统代理 / TUN / 默认 DNS 直连 api.github.com"
        };

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = CreateClientForRoute(route, TimeSpan.FromMilliseconds(4500));
            using var req = CreateProbeRequest($"{GitHubApiBase}/zen");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();

            if (resp.IsSuccessStatusCode)
            {
                int rtt = (int)sw.ElapsedMilliseconds;
                var resolved = new ResolvedRoute
                {
                    RouteId = route.RouteId,
                    DisplayName = route.DisplayName,
                    Description = route.Description,
                    Detail = $"HTTP {(int)resp.StatusCode} ({rtt}ms)",
                    LatencyMs = rtt
                };
                return (new GitHubRouteProbeResult
                {
                    RouteId = route.RouteId,
                    DisplayName = route.DisplayName,
                    Description = route.Description,
                    Available = true,
                    LatencyMs = rtt,
                    Detail = "本机默认环境直通"
                }, resolved);
            }

            return (new GitHubRouteProbeResult
            {
                RouteId = route.RouteId,
                DisplayName = route.DisplayName,
                Description = route.Description,
                Available = false,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Detail = $"HTTP {(int)resp.StatusCode}"
            }, null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (new GitHubRouteProbeResult
            {
                RouteId = route.RouteId,
                DisplayName = route.DisplayName,
                Description = route.Description,
                Available = false,
                LatencyMs = -1,
                Detail = ShortError(ex)
            }, null);
        }
    }

    private async Task<(GitHubRouteProbeResult Result, ResolvedRoute? Resolved)> ProbeLocalProxyRouteAsync(CancellationToken ct)
    {
        const string routeId = GitHubRouteIds.LocalProxy;
        const string displayName = "本地代理端口加速";
        const string desc = "自动探测本机 7897/7890/10808 等代理端口，经 HTTPS CONNECT 端到端直达 GitHub";

        // Fast concurrent TCP listen probe (250ms per port)
        var openPortTasks = LocalProxyPorts.Select(async port =>
        {
            try
            {
                using var tcp = new TcpClient();
                using var portCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                portCts.CancelAfter(250);
                await tcp.ConnectAsync(IPAddress.Loopback, port, portCts.Token).ConfigureAwait(false);
                return port;
            }
            catch
            {
                return -1;
            }
        });

        int[] openPorts = (await Task.WhenAll(openPortTasks).ConfigureAwait(false)).Where(p => p > 0).ToArray();
        if (openPorts.Length == 0)
        {
            return (new GitHubRouteProbeResult
            {
                RouteId = routeId,
                DisplayName = displayName,
                Description = desc,
                Available = false,
                LatencyMs = -1,
                Detail = "未检测到本机活跃代理端口"
            }, null);
        }

        // Race /zen through each open local proxy port
        var probeTasks = openPorts.Select(async port =>
        {
            var candidate = new ResolvedRoute
            {
                RouteId = routeId,
                DisplayName = displayName,
                Description = desc,
                LocalProxyPort = port
            };
            var sw = Stopwatch.StartNew();
            try
            {
                using var client = CreateClientForRoute(candidate, TimeSpan.FromSeconds(5));
                using var req = CreateProbeRequest($"{GitHubApiBase}/zen");
                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                sw.Stop();
                if (resp.IsSuccessStatusCode)
                {
                    int rtt = (int)sw.ElapsedMilliseconds;
                    return (Ok: true, Port: port, Rtt: rtt, Detail: $"命中 127.0.0.1:{port}");
                }
            }
            catch { }
            return (Ok: false, Port: port, Rtt: int.MaxValue, Detail: string.Empty);
        });

        var winner = (await Task.WhenAll(probeTasks).ConfigureAwait(false))
            .Where(x => x.Ok)
            .OrderBy(x => x.Rtt)
            .FirstOrDefault();

        if (!winner.Ok)
        {
            return (new GitHubRouteProbeResult
            {
                RouteId = routeId,
                DisplayName = displayName,
                Description = desc,
                Available = false,
                LatencyMs = -1,
                Detail = $"端口 {string.Join("/", openPorts)} 未响应 HTTPS 代理"
            }, null);
        }

        var resolved = new ResolvedRoute
        {
            RouteId = routeId,
            DisplayName = displayName,
            Description = desc,
            LocalProxyPort = winner.Port,
            LatencyMs = winner.Rtt,
            Detail = winner.Detail
        };

        return (new GitHubRouteProbeResult
        {
            RouteId = routeId,
            DisplayName = displayName,
            Description = desc,
            Available = true,
            LatencyMs = winner.Rtt,
            Detail = winner.Detail
        }, resolved);
    }

    private async Task<(GitHubRouteProbeResult Result, ResolvedRoute? Resolved)> ProbeDohResolveRouteAsync(CancellationToken ct)
    {
        const string routeId = GitHubRouteIds.DohResolve;
        const string displayName = "DoH 抗污染直连";
        const string desc = "通过 AliDNS / DNSPod DoH 解析官方 IP，直连并严格校验 api.github.com 证书";

        var sw = Stopwatch.StartNew();
        try
        {
            var (ip, dohSource) = await ResolveViaDomesticDohAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(ip))
            {
                return (new GitHubRouteProbeResult
                {
                    RouteId = routeId,
                    DisplayName = displayName,
                    Description = desc,
                    Available = false,
                    LatencyMs = -1,
                    Detail = "DoH 解析失败"
                }, null);
            }

            var candidate = new ResolvedRoute
            {
                RouteId = routeId,
                DisplayName = displayName,
                Description = desc,
                DirectIp = ip
            };

            using var client = CreateClientForRoute(candidate, TimeSpan.FromSeconds(5));
            using var req = CreateProbeRequest($"{GitHubApiBase}/zen");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();

            if (resp.IsSuccessStatusCode)
            {
                int rtt = (int)sw.ElapsedMilliseconds;
                string detail = $"{dohSource} → {ip}";
                return (new GitHubRouteProbeResult
                {
                    RouteId = routeId,
                    DisplayName = displayName,
                    Description = desc,
                    Available = true,
                    LatencyMs = rtt,
                    Detail = detail
                }, new ResolvedRoute
                {
                    RouteId = routeId,
                    DisplayName = displayName,
                    Description = desc,
                    DirectIp = ip,
                    LatencyMs = rtt,
                    Detail = detail
                });
            }

            return (new GitHubRouteProbeResult
            {
                RouteId = routeId,
                DisplayName = displayName,
                Description = desc,
                Available = false,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Detail = $"HTTP {(int)resp.StatusCode} ({ip})"
            }, null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (new GitHubRouteProbeResult
            {
                RouteId = routeId,
                DisplayName = displayName,
                Description = desc,
                Available = false,
                LatencyMs = -1,
                Detail = ShortError(ex)
            }, null);
        }
    }

    private async Task<(GitHubRouteProbeResult Result, ResolvedRoute? Resolved)> ProbeOfficialEdgeRaceRouteAsync(CancellationToken ct)
    {
        const string routeId = GitHubRouteIds.OfficialEdgeRace;
        const string displayName = "GitHub 官方边缘竞速";
        const string desc = "零 DNS 依赖，并发竞速 7 个 GitHub 官方边缘 IPv4 节点并严格校验证书";

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        raceCts.CancelAfter(TimeSpan.FromSeconds(6));

        var remaining = OfficialEdgeIps.Select(ip => ProbeSingleEdgeIpAsync(ip, raceCts.Token)).ToList();

        while (remaining.Count > 0)
        {
            var finished = await Task.WhenAny(remaining).ConfigureAwait(false);
            remaining.Remove(finished);

            var outcome = await finished.ConfigureAwait(false);
            if (outcome.Ok)
            {
                raceCts.Cancel(); // Cancel slower edge probes immediately
                string detail = $"最优节点 {outcome.Ip}";
                var resolved = new ResolvedRoute
                {
                    RouteId = routeId,
                    DisplayName = displayName,
                    Description = desc,
                    DirectIp = outcome.Ip,
                    LatencyMs = outcome.Rtt,
                    Detail = detail
                };
                return (new GitHubRouteProbeResult
                {
                    RouteId = routeId,
                    DisplayName = displayName,
                    Description = desc,
                    Available = true,
                    LatencyMs = outcome.Rtt,
                    Detail = detail
                }, resolved);
            }
        }

        return (new GitHubRouteProbeResult
        {
            RouteId = routeId,
            DisplayName = displayName,
            Description = desc,
            Available = false,
            LatencyMs = -1,
            Detail = "全部官方边缘节点均超时"
        }, null);
    }

    private async Task<(bool Ok, string Ip, int Rtt)> ProbeSingleEdgeIpAsync(string ip, CancellationToken ct)
    {
        var candidate = new ResolvedRoute
        {
            RouteId = GitHubRouteIds.OfficialEdgeRace,
            DirectIp = ip
        };
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = CreateClientForRoute(candidate, TimeSpan.FromSeconds(5));
            using var req = CreateProbeRequest($"{GitHubApiBase}/zen");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            if (resp.IsSuccessStatusCode)
            {
                return (true, ip, (int)sw.ElapsedMilliseconds);
            }
        }
        catch { }
        return (false, ip, -1);
    }

    private async Task<(GitHubRouteProbeResult Result, ResolvedRoute? Resolved)> ProbeCustomProxyRouteAsync(
        string customBaseUrl,
        CancellationToken ct)
    {
        const string routeId = GitHubRouteIds.CustomProxy;
        const string displayName = "自定义可信反代";
        const string desc = "走用户自建的可信 HTTPS 反代（如自部署 Cloudflare Worker）";

        var candidate = new ResolvedRoute
        {
            RouteId = routeId,
            DisplayName = displayName,
            Description = desc,
            CustomBaseUrl = customBaseUrl
        };

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = CreateClientForRoute(candidate, TimeSpan.FromSeconds(6));
            using var req = CreateProbeRequest($"{customBaseUrl}/zen");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();

            if (resp.IsSuccessStatusCode)
            {
                int rtt = (int)sw.ElapsedMilliseconds;
                return (new GitHubRouteProbeResult
                {
                    RouteId = routeId,
                    DisplayName = displayName,
                    Description = desc,
                    Available = true,
                    LatencyMs = rtt,
                    Detail = new Uri(customBaseUrl).Host
                }, new ResolvedRoute
                {
                    RouteId = routeId,
                    DisplayName = displayName,
                    Description = desc,
                    CustomBaseUrl = customBaseUrl,
                    LatencyMs = rtt,
                    Detail = new Uri(customBaseUrl).Host
                });
            }

            return (new GitHubRouteProbeResult
            {
                RouteId = routeId,
                DisplayName = displayName,
                Description = desc,
                Available = false,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                Detail = $"HTTP {(int)resp.StatusCode}"
            }, null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (new GitHubRouteProbeResult
            {
                RouteId = routeId,
                DisplayName = displayName,
                Description = desc,
                Available = false,
                LatencyMs = -1,
                Detail = ShortError(ex)
            }, null);
        }
    }

    private Task<(string? Ip, string Source)> ResolveViaDomesticDohAsync(CancellationToken ct)
        => ResolveHostViaDomesticDohAsync(GitHubApiHost, ct);

    private async Task<(string? Ip, string Source)> ResolveHostViaDomesticDohAsync(string host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            return (null, string.Empty);

        if (_dohHostCache.TryGetValue(host, out var cached) &&
            DateTime.UtcNow - cached.CachedAtUtc < RouteCacheTtl)
        {
            return (cached.Ip.ToString(), cached.Source);
        }

        (string Name, string Url)[] dohEndpoints =
        {
            ("AliDNS", $"https://dns.alidns.com/resolve?name={Uri.EscapeDataString(host)}&type=A"),
            ("DNSPod", $"https://doh.pub/dns-query?name={Uri.EscapeDataString(host)}&type=A")
        };

        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };

        foreach (var (name, url) in dohEndpoints)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var ans in answers.EnumerateArray())
                {
                    int type = ans.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : 0;
                    if (type != 1) continue; // IPv4 A record
                    string? data = ans.TryGetProperty("data", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(data) && IPAddress.TryParse(data, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
                    {
                        _dohHostCache[host] = (parsed, name, DateTime.UtcNow);
                        return (parsed.ToString(), name);
                    }
                }
            }
            catch { }
        }

        return (null, string.Empty);
    }

    private HttpClient CreateMultiHostClientForRoute(ResolvedRoute route, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        if (route.RouteId == GitHubRouteIds.LocalProxy && route.LocalProxyPort is int port)
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy($"http://127.0.0.1:{port}");
        }
        else if (!string.IsNullOrEmpty(route.DirectIp))
        {
            var apiIp = IPAddress.Parse(route.DirectIp);
            handler.UseProxy = false;
            handler.ConnectCallback = async (context, token) =>
            {
                string host = context.DnsEndPoint.Host;
                IPAddress? targetIp = string.Equals(host, GitHubApiHost, StringComparison.OrdinalIgnoreCase) ? apiIp : null;
                if (targetIp is null)
                {
                    var (dohIp, _) = await ResolveHostViaDomesticDohAsync(host, token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(dohIp) && IPAddress.TryParse(dohIp, out var parsed))
                        targetIp = parsed;
                }

                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    if (targetIp is not null)
                        await socket.ConnectAsync(targetIp, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                    else
                        await socket.ConnectAsync(host, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        else
        {
            handler.UseProxy = true;
        }

        return new HttpClient(handler) { Timeout = timeout };
    }

    private static HttpClient CreateClientForRoute(ResolvedRoute route, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        if (route.RouteId == GitHubRouteIds.LocalProxy && route.LocalProxyPort is int port)
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy($"http://127.0.0.1:{port}");
        }
        else if (!string.IsNullOrEmpty(route.DirectIp))
        {
            // Direct IP connect with strict TLS SNI = api.github.com (enforced automatically by HttpClient from request URI)
            var targetIp = IPAddress.Parse(route.DirectIp);
            handler.UseProxy = false;
            handler.ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(targetIp, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        else if (route.RouteId == GitHubRouteIds.CustomProxy)
        {
            handler.UseProxy = true;
        }
        else
        {
            handler.UseProxy = true;
        }

        return new HttpClient(handler) { Timeout = timeout };
    }

    private static HttpRequestMessage CreateProbeRequest(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        return req;
    }

    private static HttpRequestMessage CreateAuthedRequest(HttpMethod method, string url, string token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        return req;
    }

    private static string BuildApiUri(ResolvedRoute route, string apiPath)
    {
        string baseUrl = route.RouteId == GitHubRouteIds.CustomProxy && !string.IsNullOrEmpty(route.CustomBaseUrl)
            ? route.CustomBaseUrl.TrimEnd('/')
            : GitHubApiBase;
        return baseUrl + apiPath;
    }

    private void CacheFallbackRoute(ResolvedRoute route, QuickNotesSyncSettings settings)
    {
        lock (_cacheLock)
        {
            _cachedFallbackRoute = route;
            _cachedRouteSettingsKey = BuildRouteSettingsKey(settings);
            _cachedFallbackAtUtc = DateTime.UtcNow;
        }
    }

    private ResolvedRoute? GetCachedFallbackRoute(QuickNotesSyncSettings settings)
    {
        string currentKey = BuildRouteSettingsKey(settings);
        lock (_cacheLock)
        {
            if (_cachedFallbackRoute is not null &&
                DateTime.UtcNow - _cachedFallbackAtUtc < RouteCacheTtl &&
                string.Equals(_cachedRouteSettingsKey, currentKey, StringComparison.OrdinalIgnoreCase) &&
                IsRouteAuthorizedForSettings(_cachedFallbackRoute, settings))
            {
                return _cachedFallbackRoute;
            }
            return null;
        }
    }

    public static bool TryParseRepo(string? input, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string s = input.Trim();
        if (s.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["https://github.com/".Length..];
        else if (s.StartsWith("http://github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["http://github.com/".Length..];

        s = s.Trim('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];

        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return false;

        owner = parts[0].Trim();
        repo = parts[1].Trim();
        return owner.Length > 0 && repo.Length > 0 &&
               !owner.Contains(' ') && !repo.Contains(' ');
    }

    internal static bool IsTrustedPublicGitHubUrl(string? url, string? normalizedCustomBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (TrustedPublicGitHubHosts.Contains(uri.DnsSafeHost)) return true;

        if (!string.IsNullOrWhiteSpace(normalizedCustomBaseUrl) &&
            TryNormalizeCustomBaseUrl(normalizedCustomBaseUrl, out string norm) &&
            Uri.TryCreate(norm, UriKind.Absolute, out var customUri) &&
            string.Equals(uri.DnsSafeHost, customUri.DnsSafeHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    internal static bool TryNormalizeCustomBaseUrl(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (!Magic.MagicSourceBroker.IsPublicHostname(uri.DnsSafeHost)) return false;
        normalized = uri.ToString().TrimEnd('/');
        return true;
    }

    private static string NormalizeFilePath(string? raw)
    {
        string p = string.IsNullOrWhiteSpace(raw) ? "taoview-notes.json" : raw.Trim().Replace('\\', '/').TrimStart('/');
        return string.IsNullOrWhiteSpace(p) ? "taoview-notes.json" : p;
    }

    private static string EncodeGitHubPath(string path) =>
        string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    internal static bool TryDeserializeNotesEnvelope(string json, out List<QuickNoteEntry> notes)
    {
        notes = new List<QuickNoteEntry>();
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (!TryGetPropertyIgnoreCase(doc.RootElement, "notes", out var notesEl) || notesEl.ValueKind != JsonValueKind.Array)
                    return false;
                var env = JsonSerializer.Deserialize<RemoteNotesEnvelope>(json, JsonOptions);
                if (env?.Notes is null) return false;
                notes = env.Notes;
                return true;
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var rawList = JsonSerializer.Deserialize<List<QuickNoteEntry>>(json, JsonOptions);
                if (rawList is null) return false;
                notes = rawList;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.TryGetProperty(propertyName, out value))
            return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    internal static string SerializeNotesEnvelope(List<QuickNoteEntry> notes)
    {
        var envelope = new RemoteNotesEnvelope
        {
            SchemaVersion = 1,
            UpdatedAtUtc = DateTime.UtcNow,
            Notes = notes
                .OrderByDescending(n => n.UpdatedAtUtc)
                .Select(n => new QuickNoteEntry
                {
                    Id = n.Id,
                    Title = n.Title,
                    Content = n.Content,
                    CreatedAtUtc = n.CreatedAtUtc,
                    UpdatedAtUtc = n.UpdatedAtUtc,
                    IsDeleted = n.IsDeleted
                })
                .ToList()
        };
        return JsonSerializer.Serialize(envelope, JsonOptions);
    }

    public static List<QuickNoteEntry> MergeNotes(
        IReadOnlyList<QuickNoteEntry> localNotes,
        IReadOnlyList<QuickNoteEntry> remoteNotes)
    {
        var map = new Dictionary<string, QuickNoteEntry>(StringComparer.OrdinalIgnoreCase);

        void MergeOne(QuickNoteEntry item)
        {
            if (string.IsNullOrWhiteSpace(item.Id)) return;
            if (!map.TryGetValue(item.Id, out var existing))
            {
                map[item.Id] = CloneNote(item);
                return;
            }

            bool takeIncoming = item.UpdatedAtUtc > existing.UpdatedAtUtc ||
                (item.UpdatedAtUtc == existing.UpdatedAtUtc &&
                 ((item.IsDeleted && !existing.IsDeleted) ||
                  (item.IsDeleted == existing.IsDeleted && item.Content.Length > existing.Content.Length)));

            if (takeIncoming)
            {
                var merged = CloneNote(item);
                // Preserve local version snapshots when remote payload does not carry version history
                if (merged.Versions.Count == 0 && existing.Versions.Count > 0)
                {
                    merged.Versions = existing.Versions.Select(CloneVersion).ToList();
                    merged.CurrentVersionNumber = Math.Max(merged.CurrentVersionNumber, existing.CurrentVersionNumber);
                }
                map[item.Id] = merged;
            }
            else if (existing.Versions.Count == 0 && item.Versions.Count > 0)
            {
                existing.Versions = item.Versions.Select(CloneVersion).ToList();
                existing.CurrentVersionNumber = Math.Max(existing.CurrentVersionNumber, item.CurrentVersionNumber);
            }
        }

        foreach (var n in localNotes) MergeOne(n);
        foreach (var n in remoteNotes) MergeOne(n);

        DateTime tombstoneCutoff = DateTime.UtcNow.AddDays(-30);
        return map.Values
            .Where(n => !(n.IsDeleted && n.UpdatedAtUtc < tombstoneCutoff))
            .OrderByDescending(n => n.UpdatedAtUtc)
            .ToList();
    }

    private static bool AreNoteListsEquivalent(List<QuickNoteEntry> a, List<QuickNoteEntry> b)
    {
        static Dictionary<string, QuickNoteEntry> IndexById(List<QuickNoteEntry> list)
        {
            var map = new Dictionary<string, QuickNoteEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in list)
            {
                if (string.IsNullOrWhiteSpace(n.Id)) continue;
                map[n.Id] = n;
            }
            return map;
        }

        var mapA = IndexById(a);
        var mapB = IndexById(b);
        if (mapA.Count != mapB.Count) return false;

        foreach (var (id, na) in mapA)
        {
            if (!mapB.TryGetValue(id, out var nb)) return false;
            if (na.IsDeleted != nb.IsDeleted ||
                na.Content != nb.Content ||
                na.Title != nb.Title ||
                Math.Abs((na.UpdatedAtUtc - nb.UpdatedAtUtc).TotalSeconds) > 1)
            {
                return false;
            }
        }
        return true;
    }

    private static QuickNoteEntry CloneNote(QuickNoteEntry n) => new()
    {
        Id = n.Id,
        Title = n.Title,
        Content = n.Content,
        CreatedAtUtc = n.CreatedAtUtc,
        UpdatedAtUtc = n.UpdatedAtUtc,
        IsDeleted = n.IsDeleted,
        RemoteSha = n.RemoteSha,
        CurrentVersionNumber = n.CurrentVersionNumber > 0 ? n.CurrentVersionNumber : 1,
        Versions = n.Versions?.Select(CloneVersion).ToList() ?? new List<QuickNoteVersion>()
    };

    private static QuickNoteVersion CloneVersion(QuickNoteVersion v) => new()
    {
        VersionId = v.VersionId,
        VersionNumber = v.VersionNumber,
        Title = v.Title,
        Content = v.Content,
        CreatedAtUtc = v.CreatedAtUtc,
        Source = v.Source,
        Summary = v.Summary
    };

    private static string FormatGitHubHttpError(HttpStatusCode code, string owner, string repo) => code switch
    {
        HttpStatusCode.Unauthorized => "密钥无效或已过期 (401)，请重新生成 Fine-grained PAT",
        HttpStatusCode.Forbidden => $"密钥缺少写入权限 (403)，请确保为 {owner}/{repo} 勾选 Contents: Read and write",
        HttpStatusCode.NotFound => $"未找到仓库或分支 (404)：请确认 {owner}/{repo} 已创建且密钥已授权访问该私有仓库",
        HttpStatusCode.UnprocessableEntity => "分支或路径参数无效 (422)，请检查分支名称（默认 main）",
        _ => $"GitHub API 返回错误 ({(int)code})"
    };

    private static string ShortError(Exception ex)
    {
        if (ex is TaskCanceledException) return "连接超时";
        string msg = ex.InnerException?.Message ?? ex.Message;
        return msg.Length > 48 ? msg[..48] + "…" : msg;
    }

    public void Dispose()
    {
        InvalidateRouteCache();
    }
}
