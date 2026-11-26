using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Dedicated broker for:
/// 1. User-explicit private LAN dataSources (http/https to RFC1918 10/8, 172.16/12, 192.168/16 or .local/.lan),
///    kept physically separate from MagicSourceBroker's public-HTTPS SSRF guard and MagicLoopbackBroker's 127.0.0.1 guard.
/// 2. Direct bounded HTTP/HTTPS pre-fetch of reference documentation URLs explicitly pasted in a user's Magic prompt
///    (e.g. http://192.168.x.x:3000/llms.txt, openapi.json, feed.xml) so TaoView reads them directly in <100ms
///    without ever triggering REA reverse engineering or agent tool loops.
/// </summary>
internal sealed class MagicLanBroker : IDisposable
{
    public const int MaxJsonBytes = 262_144;
    public const int MaxXmlBytes = 524_288;
    public const int MaxReferenceDocBytes = 24_576;
    private const int MaxReferenceDocChars = 3_600;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan RefFetchTimeout = TimeSpan.FromSeconds(5);

    private static readonly HashSet<int> BlockedSystemPorts = new()
    {
        135, 137, 138, 139, 445, 3389, 5985, 5986
    };

    // Stops cleanly before whitespace, quotes, brackets, or CJK characters (e.g. "http://192.168.x.x:3000/llms.txt并做一个...")
    internal static readonly Regex ExplicitUrlRegex = new(
        @"https?://[A-Za-z0-9._~:/?#\[\]@!$&'()*+,;=%-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RedactSecretRegex = new(
        @"(sk-[A-Za-z0-9_\-]{8,}|Bearer\s+[A-Za-z0-9._\-]+|eyJ[A-Za-z0-9_.\-]{16,}|gh[pousr]_[A-Za-z0-9_]{10,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _directHttp;
    private readonly SemaphoreSlim _concurrencyGate = new(3, 3);

    public MagicLanBroker()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 4
        };
        _directHttp = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = RequestTimeout
        };
        _directHttp.DefaultRequestHeaders.UserAgent.ParseAdd("TaoView-MagicLan/2.3");
    }

    public static bool IsPrivateLanIp(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;

        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork && b.Length == 4)
        {
            if (b[0] == 10) return true;                             // 10.0.0.0/8
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true;             // 192.168.0.0/16
            return false; // Explicitly excludes 169.254/16 link-local/cloud-metadata, 127/8, 0/8, CGNAT, public IPs
        }
        return false;
    }

    public static bool IsLanHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(h, out var ip))
            return IsPrivateLanIp(ip);

        return h.EndsWith(".local", StringComparison.Ordinal) ||
               h.EndsWith(".lan", StringComparison.Ordinal) ||
               h.EndsWith(".home.arpa", StringComparison.Ordinal);
    }

    public static bool IsLanUrlCandidate(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed) || parsed is null)
            return false;
        if (parsed.Scheme is not ("http" or "https"))
            return false;
        return IsLanHost(parsed.DnsSafeHost);
    }

    public static bool TryValidateLanUri(string? rawUrl, int ownLocalApiPort, out Uri uri, out string error)
    {
        uri = null!;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > 512)
        {
            error = "内网地址不能为空且长度不超过 512 字符";
            return false;
        }
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed) || parsed is null)
        {
            error = "内网 URL 格式非法";
            return false;
        }
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "内网数据源仅允许 http:// 或 https:// 协议";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "内网 URL 禁止包含用户信息";
            return false;
        }
        if (!IsLanHost(parsed.DnsSafeHost))
        {
            error = $"非合法局域网地址：{parsed.DnsSafeHost}";
            return false;
        }

        int port = parsed.Port;
        bool allowedPort = port is 80 or 443 || (port >= 1024 && port <= 65535);
        if (!allowedPort || BlockedSystemPorts.Contains(port))
        {
            error = $"禁止访问受保护的系统端口：{port}";
            return false;
        }
        if (ownLocalApiPort > 0 && port == ownLocalApiPort && IPAddress.TryParse(parsed.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip))
        {
            error = $"禁止访问 TaoView 本机 API 端口：{port}";
            return false;
        }

        uri = parsed;
        return true;
    }

    public static bool IsSameLanOrigin(Uri? candidate, Uri? sourceOrigin)
    {
        if (candidate is null || sourceOrigin is null) return false;
        return string.Equals(candidate.Scheme, sourceOrigin.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(candidate.DnsSafeHost, sourceOrigin.DnsSafeHost, StringComparison.OrdinalIgnoreCase) &&
               candidate.Port == sourceOrigin.Port &&
               IsLanHost(candidate.DnsSafeHost);
    }

    public static ImmutableArray<string> ExtractExplicitUrls(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return ImmutableArray<string>.Empty;
        var list = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ExplicitUrlRegex.Matches(text))
        {
            string url = m.Value.TrimEnd('.', ',', ';', ':', ')', ']', '>', '"', '\'');
            if (url.Length >= 10 && seen.Add(url))
            {
                list.Add(url);
                if (list.Count >= 2) break;
            }
        }
        return list.ToImmutable();
    }

    /// <summary>
    /// Directly fetches reference URL(s) explicitly mentioned in the user's Magic prompt
    /// (e.g. http://192.168.x.x:3000/llms.txt, openapi.json, or public https:// docs).
    /// Returns a compact, secret-redacted context string ready for injection into MagicSchema.BuildGenerationPrompt.
    /// </summary>
    public async Task<string?> FetchPromptReferencesAsync(
        string requirement,
        int ownLocalApiPort,
        CancellationToken ct = default)
    {
        var urls = ExtractExplicitUrls(requirement);
        if (urls.IsDefaultOrEmpty) return null;

        var sb = new StringBuilder();
        foreach (string rawUrl in urls)
        {
            Uri? targetUri = null;
            bool isPublicHttps = false;
            if (TryValidateLanUri(rawUrl, ownLocalApiPort, out var lanUri, out _))
            {
                targetUri = lanUri;
            }
            else if (MagicLoopbackBroker.TryValidateLoopbackUri(rawUrl, ownLocalApiPort, out var lbUri, out _, out _))
            {
                targetUri = lbUri;
            }
            else if (MagicValidator.TryValidatePublicHttpsUri(rawUrl, out var pubUri, out _))
            {
                targetUri = pubUri;
                isPublicHttps = true;
            }

            if (targetUri is null) continue;

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(RefFetchTimeout);

                string? content = await FetchReferenceTextAsync(targetUri, useProxy: isPublicHttps, cts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(content)) continue;

                string clean = SanitizeReferenceText(content, MaxReferenceDocChars);
                if (clean.Length == 0) continue;

                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine($"--- SOURCE URL: {targetUri.AbsoluteUri} ---");
                sb.AppendLine(clean);
            }
            catch
            {
                // Best-effort direct read: if target is momentarily unreachable, fall back gracefully without failing generation.
            }
        }

        return sb.Length > 0 ? sb.ToString().Trim() : null;
    }

    private async Task<string?> FetchReferenceTextAsync(Uri uri, bool useProxy, CancellationToken ct)
    {
        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            HttpClient client = _directHttp;
            HttpClient? proxyClient = null;
            try
            {
                if (useProxy)
                {
                    var handler = new SocketsHttpHandler
                    {
                        UseProxy = true,
                        AllowAutoRedirect = false,
                        UseCookies = false,
                        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                        ConnectTimeout = ConnectTimeout
                    };
                    proxyClient = new HttpClient(handler, disposeHandler: true) { Timeout = RefFetchTimeout };
                    proxyClient.DefaultRequestHeaders.UserAgent.ParseAdd("TaoView-MagicRef/2.3");
                    client = proxyClient;
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.Accept.ParseAdd("text/plain, text/markdown, application/json, application/xml, application/rss+xml, */*;q=0.5");

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                byte[] bytes = await ReadBoundedBytesAsync(stream, MaxReferenceDocBytes, ct).ConfigureAwait(false);
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                proxyClient?.Dispose();
            }
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    public async Task<MagicSourceDataSnapshot> FetchSourceAsync(
        MagicDataSourceSpec spec,
        MagicSourceDataSnapshot? previous,
        int ownLocalApiPort,
        CancellationToken ct = default)
    {
        if (!TryValidateLanUri(spec.Url.AbsoluteUri, ownLocalApiPort, out var uri, out var uriErr))
        {
            return BuildFailureSnapshot(spec, previous, uriErr);
        }

        // For .local/.lan hostnames, resolve and verify every returned IP is RFC1918 private (never public or metadata!)
        if (!IPAddress.TryParse(uri.DnsSafeHost, out _))
        {
            try
            {
                var ips = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
                if (ips.Length == 0 || !ips.All(IsPrivateLanIp))
                    return BuildFailureSnapshot(spec, previous, $"局域网域名解析结果未通过校验：{uri.DnsSafeHost}");
            }
            catch (Exception ex)
            {
                return BuildFailureSnapshot(spec, previous, $"局域网域名解析失败：{ex.Message}");
            }
        }

        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RequestTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (spec.Format == MagicDataSourceFormat.Rss)
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/rss+xml"));
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/atom+xml"));
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml", 0.9));
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/xml", 0.9));
            }
            else
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            }

            using var resp = await _directHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if ((int)resp.StatusCode is >= 300 and < 400)
                return BuildFailureSnapshot(spec, previous, "局域网安全策略禁止重定向");

            if (!resp.IsSuccessStatusCode)
                return BuildFailureSnapshot(spec, previous, $"HTTP {(int)resp.StatusCode}");

            await using var rawStream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            if (spec.Format == MagicDataSourceFormat.Rss)
            {
                byte[] xmlBytes = await ReadBoundedBytesAsync(rawStream, MaxXmlBytes, cts.Token).ConfigureAwait(false);
                using var ms = new MemoryStream(xmlBytes, writable: false);
                return await MagicSourceBroker.ParseRssOrAtomStreamAsync(spec, ms, previous, cts.Token, allowedSameOriginLan: uri).ConfigureAwait(false);
            }
            else
            {
                byte[] jsonBytes = await ReadBoundedBytesAsync(rawStream, MaxJsonBytes, cts.Token).ConfigureAwait(false);
                string text = Encoding.UTF8.GetString(jsonBytes);
                return MagicSourceBroker.ParseSourceResponse(spec, text, previous, allowedSameOriginLan: uri);
            }
        }
        catch (Exception ex)
        {
            return BuildFailureSnapshot(spec, previous, ex.Message);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[8192];
        int total = 0;
        while (true)
        {
            int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            int take = Math.Min(n, maxBytes - total);
            if (take > 0)
            {
                ms.Write(buf, 0, take);
                total += take;
            }
            if (total >= maxBytes) break;
        }
        return ms.ToArray();
    }

    private static string SanitizeReferenceText(string raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string redacted = RedactSecretRegex.Replace(raw, "***");
        var sb = new StringBuilder(Math.Min(redacted.Length, maxChars + 16));
        foreach (char c in redacted)
        {
            if (sb.Length >= maxChars) break;
            if (c is '\n' or '\r' or '\t' || !char.IsControl(c))
                sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static MagicSourceDataSnapshot BuildFailureSnapshot(
        MagicDataSourceSpec spec,
        MagicSourceDataSnapshot? previous,
        string error)
    {
        var fallback = MagicSourceBroker.CreateDefaultSnapshot(spec, isLoading: false);
        return new MagicSourceDataSnapshot
        {
            SourceId = spec.Id,
            Fields = previous?.Fields ?? fallback.Fields,
            Series = previous?.Series ?? ImmutableArray<double>.Empty,
            Items = previous?.Items ?? ImmutableArray<MagicFeedItemRecord>.Empty,
            IsLoading = false,
            IsStale = true,
            LastSuccessUtc = previous?.LastSuccessUtc,
            LastError = error,
            ConsecutiveFailures = (previous?.ConsecutiveFailures ?? 0) + 1
        };
    }

    public void Dispose()
    {
        _directHttp.Dispose();
        _concurrencyGate.Dispose();
    }
}
