using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Physically separate loopback-only HTTP broker (#235) so MagicSourceBroker's public HTTPS SSRF guard stays 100% untouched:
/// - Allows ONLY http://127.0.0.1:&lt;port&gt;/... (or localhost) with port in 1024..65535.
/// - Explicitly blocks dangerous Windows system ports and TaoView's own LocalApi port.
/// - Enforces statically compiled (Port, Method, PathPrefix) grant allowlist on every request.
/// - SocketsHttpHandler with UseProxy=false, AllowAutoRedirect=false (0 redirects), ConnectTimeout=300ms.
/// - Supports URI-escaped {{source.&lt;id&gt;.&lt;field&gt;}} / {{state.&lt;key&gt;}} URL templates and caches unchanged resolved URLs.
/// - Offline local app (connection refused / fast connect timeout) returns calm standby snapshot without tripping circuit breaker.
/// </summary>
internal sealed class MagicLoopbackBroker : IDisposable
{
    public const int MaxResponseBytes = 262_144; // 256 KiB
    public const int MaxActionBodyBytes = 16_384; // 16 KiB
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);

    private static readonly HashSet<int> BlockedSystemPorts = new()
    {
        135, 137, 138, 139, 445, 3389, 5985, 5986
    };

    private static readonly Regex TemplateTokenRegex = new(
        @"\{\{\s*(source|state)\.([A-Za-z][A-Za-z0-9_]*)(?:\.([A-Za-z][A-Za-z0-9_]*))?\s*\}\}",
        RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly Func<int> _getOwnLocalApiPort;
    private readonly SemaphoreSlim _concurrencyGate = new(4, 4);

    public MagicLoopbackBroker(Func<int>? getOwnLocalApiPort = null)
    {
        _getOwnLocalApiPort = getOwnLocalApiPort ?? (() => 0);
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 4
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = RequestTimeout
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TaoView-MagicLoopback/2.3");
    }

    public static bool TryValidateLoopbackUri(
        string? rawTemplateOrUrl,
        int ownLocalApiPort,
        out Uri uri,
        out string normalizedPathPrefix,
        out string error)
    {
        uri = null!;
        normalizedPathPrefix = "/";
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawTemplateOrUrl) || rawTemplateOrUrl.Length > 512)
        {
            error = "本机地址不能为空且长度不超过 512 字符";
            return false;
        }

        // Replace template placeholders with safe dummy tokens for URI structural validation
        string probeUrl = TemplateTokenRegex.Replace(rawTemplateOrUrl.Trim(), "placeholder");
        if (!Uri.TryCreate(probeUrl, UriKind.Absolute, out var parsed) || parsed is null)
        {
            error = "本机 URL 格式非法";
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            error = "本机回环仅允许 http://127.0.0.1 协议";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "本机 URL 禁止包含用户信息";
            return false;
        }

        string host = parsed.DnsSafeHost.Trim().ToLowerInvariant();
        if (host != "127.0.0.1" && host != "localhost")
        {
            error = $"回环安全策略禁止访问非本机地址：{host}";
            return false;
        }

        int port = parsed.Port;
        if (port < 1024 || port > 65535)
        {
            error = $"本机端口必须在 1024..65535 范围内（当前 {port}）";
            return false;
        }

        if (BlockedSystemPorts.Contains(port))
        {
            error = $"禁止访问受保护的系统端口：{port}";
            return false;
        }

        if (ownLocalApiPort > 0 && port == ownLocalApiPort)
        {
            error = $"安全策略禁止小组件自调用 TaoView 本机 API 端口 ({ownLocalApiPort})";
            return false;
        }

        // Canonicalize to literal 127.0.0.1 so DNS resolution is bypassed completely
        var ub = new UriBuilder(parsed) { Host = "127.0.0.1" };
        uri = ub.Uri;
        normalizedPathPrefix = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        return true;
    }

    public static bool IsAuthorizedByGrants(
        Uri targetUri,
        string method,
        ImmutableArray<MagicLoopbackGrant> grants)
    {
        if (grants.IsDefaultOrEmpty) return false;
        string m = method.Trim().ToUpperInvariant();
        string path = string.IsNullOrEmpty(targetUri.AbsolutePath) ? "/" : targetUri.AbsolutePath;

        foreach (var grant in grants)
        {
            if (grant.Port != targetUri.Port) continue;
            if (!string.Equals(grant.Method, m, StringComparison.OrdinalIgnoreCase)) continue;
            if (path.StartsWith(grant.PathPrefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool TryResolveTemplateUrl(
        string rawTemplate,
        MagicWidgetStateBag state,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        out string resolvedUrl,
        out bool missingRequiredValue)
    {
        resolvedUrl = rawTemplate;
        missingRequiredValue = false;

        if (!rawTemplate.Contains("{{", StringComparison.Ordinal))
            return true;

        bool missing = false;
        string replaced = TemplateTokenRegex.Replace(rawTemplate, match =>
        {
            string scope = match.Groups[1].Value;
            string key = match.Groups[2].Value;
            string subKey = match.Groups[3].Value;

            object? val = null;
            if (scope == "source" && !string.IsNullOrEmpty(subKey) &&
                sources.TryGetValue(key, out var srcSnap) &&
                srcSnap.Fields.TryGetValue(subKey, out var fv))
            {
                val = fv;
            }
            else if (scope == "state" && state.Values.TryGetValue(key, out var sv))
            {
                val = sv;
            }

            string display = MagicExpressionEngine.ToDisplayString(val).Trim();
            if (string.IsNullOrEmpty(display))
            {
                missing = true;
                return string.Empty;
            }
            return Uri.EscapeDataString(display);
        });

        missingRequiredValue = missing;
        resolvedUrl = replaced;
        return !missing;
    }

    public async Task<MagicSourceDataSnapshot> FetchSourceAsync(
        MagicDataSourceSpec spec,
        ImmutableArray<MagicLoopbackGrant> grants,
        MagicWidgetStateBag state,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> allSources,
        MagicSourceDataSnapshot? previous,
        CancellationToken ct = default)
    {
        string rawUrl = spec.RawUrlTemplate ?? spec.Url.AbsoluteUri;
        if (!TryResolveTemplateUrl(rawUrl, state, allSources, out string resolvedUrlStr, out bool missingVar))
        {
            if (missingVar)
                return BuildStandbySnapshot(spec, previous, "等待关联字段…");
        }

        // Cache hit for parameterized loopback endpoints (e.g. /api/lyric?id={{source.st.songId}}):
        // if resolved URL matches last successful fetch, skip redundant HTTP hit until dependency changes!
        if (rawUrl.Contains("{{", StringComparison.Ordinal) &&
            previous is { LastSuccessUtc: not null } &&
            string.Equals(previous.LastResolvedUrl, resolvedUrlStr, StringComparison.Ordinal))
        {
            return previous;
        }

        int ownPort = _getOwnLocalApiPort();
        if (!TryValidateLoopbackUri(resolvedUrlStr, ownPort, out var uri, out _, out var uriErr))
            return BuildStandbySnapshot(spec, previous, uriErr);

        if (!IsAuthorizedByGrants(uri, "GET", grants))
            return BuildStandbySnapshot(spec, previous, "未授权的本机端口或路径");

        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.ParseAdd("application/json, text/plain, */*");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode is >= 300 and < 400)
                return BuildStandbySnapshot(spec, previous, "回环安全策略禁止重定向");

            if (!resp.IsSuccessStatusCode)
                return BuildStandbySnapshot(spec, previous, $"本机服务返回 {(int)resp.StatusCode}");

            byte[] payloadBytes = await ReadBoundedBytesAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false);
            string text = Encoding.UTF8.GetString(payloadBytes);

            var fields = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var f in spec.Fields)
                fields[f.FieldKey] = f.DefaultValue;

            var series = ImmutableArray<double>.Empty;
            if (TryParseJsonFields(text, spec, fields, out var parsedSeries))
            {
                series = parsedSeries;
            }
            else if (spec.Fields.Length == 1 && spec.Fields[0].Kind == MagicValueKind.String)
            {
                // Allow raw text/LRC responses when a single string field is declared
                fields[spec.Fields[0].FieldKey] = TrimRawText(text);
            }

            return new MagicSourceDataSnapshot
            {
                SourceId = spec.Id,
                Fields = fields,
                Series = series,
                Items = ImmutableArray<MagicFeedItemRecord>.Empty,
                IsLoading = false,
                IsStale = false,
                LastSuccessUtc = DateTimeOffset.UtcNow,
                LastError = null,
                ConsecutiveFailures = 0,
                LastResolvedUrl = resolvedUrlStr
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            // Calm standby state when target local app is simply not running (never trips circuit breaker!)
            return BuildStandbySnapshot(spec, previous, "本地应用未运行");
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    public async Task<(bool Ok, string? Error)> ExecuteActionAsync(
        MagicActionSpec action,
        ImmutableArray<MagicLoopbackGrant> grants,
        MagicWidgetStateBag state,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> allSources,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(action.HttpUrl))
            return (false, "缺少本机请求地址");

        string method = string.IsNullOrWhiteSpace(action.HttpMethod) ? "POST" : action.HttpMethod.Trim().ToUpperInvariant();
        if (method is not ("GET" or "POST"))
            return (false, "仅允许 GET 或 POST 本机请求");

        if (!TryResolveTemplateUrl(action.HttpUrl, state, allSources, out string resolvedUrl, out _))
            return (false, "本机请求参数不完整");

        int ownPort = _getOwnLocalApiPort();
        if (!TryValidateLoopbackUri(resolvedUrl, ownPort, out var uri, out _, out var uriErr))
            return (false, uriErr);

        if (!IsAuthorizedByGrants(uri, method, grants))
            return (false, "该本机请求不在已批准权限范围内");

        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), uri);
            if (method == "POST" && !string.IsNullOrEmpty(action.HttpBodyJson))
            {
                byte[] bodyBytes = Encoding.UTF8.GetBytes(action.HttpBodyJson);
                if (bodyBytes.Length > MaxActionBodyBytes)
                    return (false, "请求体超出安全上限");
                req.Content = new ByteArrayContent(bodyBytes);
                req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode is >= 300 and < 400)
                return (false, "禁止重定向");

            return resp.IsSuccessStatusCode ? (true, null) : (false, $"HTTP {(int)resp.StatusCode}");
        }
        catch
        {
            return (false, "本地应用未响应");
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private static bool TryParseJsonFields(
        string text,
        MagicDataSourceSpec spec,
        Dictionary<string, object> fields,
        out ImmutableArray<double> series)
    {
        series = ImmutableArray<double>.Empty;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            var root = doc.RootElement;

            foreach (var f in spec.Fields)
            {
                if (MagicSourceBroker.TryResolveJsonPath(root, f.Segments, out var el))
                {
                    if (f.Kind == MagicValueKind.String && el.ValueKind == JsonValueKind.String)
                    {
                        // Preserve full LRC lyric strings up to 64 KiB so currentLyric(lrc, pos) can search the whole song!
                        string rawStr = el.GetString() ?? string.Empty;
                        fields[f.FieldKey] = TrimRawText(rawStr);
                    }
                    else
                    {
                        fields[f.FieldKey] = CoerceJsonElement(el, f.Kind, f.DefaultValue);
                    }
                }
            }

            if (!spec.SeriesSegments.IsDefaultOrEmpty &&
                MagicSourceBroker.TryResolveJsonPath(root, spec.SeriesSegments, out var sEl) &&
                sEl.ValueKind == JsonValueKind.Array)
            {
                var sb = ImmutableArray.CreateBuilder<double>();
                foreach (var item in sEl.EnumerateArray().Take(64))
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var d) && double.IsFinite(d))
                        sb.Add(d);
                }
                series = sb.ToImmutable();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static object CoerceJsonElement(JsonElement el, MagicValueKind kind, object fallback) => el.ValueKind switch
    {
        JsonValueKind.String => MagicValidator.CoerceScalar(el.GetString() ?? string.Empty, kind),
        JsonValueKind.Number when el.TryGetDouble(out var d) && double.IsFinite(d) => MagicValidator.CoerceScalar(d, kind),
        JsonValueKind.True => MagicValidator.CoerceScalar(true, kind),
        JsonValueKind.False => MagicValidator.CoerceScalar(false, kind),
        _ => fallback
    };

    private static string TrimRawText(string s)
    {
        const int maxLyricBytes = 65_536;
        if (s.Length > maxLyricBytes) s = s[..maxLyricBytes];
        // Strip dangerous control chars EXCEPT \n and \r (needed for multi-line LRC timestamps!)
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is '\n' or '\r' || !char.IsControl(c))
            {
                // Strip Bidi override characters
                if (c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069')
                    continue;
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(4096);
        byte[] buf = new byte[4096];
        int total = 0;
        while (total < maxBytes)
        {
            int toRead = Math.Min(buf.Length, maxBytes - total);
            int n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
            total += n;
        }
        return ms.ToArray();
    }

    private static MagicSourceDataSnapshot BuildStandbySnapshot(
        MagicDataSourceSpec spec,
        MagicSourceDataSnapshot? previous,
        string reason)
    {
        var defaults = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var f in spec.Fields) defaults[f.FieldKey] = f.DefaultValue;

        return new MagicSourceDataSnapshot
        {
            SourceId = spec.Id,
            Fields = defaults,
            Series = ImmutableArray<double>.Empty,
            Items = ImmutableArray<MagicFeedItemRecord>.Empty,
            IsLoading = false,
            IsStale = false,
            LastSuccessUtc = previous?.LastSuccessUtc,
            LastError = reason,
            ConsecutiveFailures = 0,
            LastResolvedUrl = null
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _concurrencyGate.Dispose();
    }
}
