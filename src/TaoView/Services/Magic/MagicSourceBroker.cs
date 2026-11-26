using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace TaoView.Services.Magic;

/// <summary>
/// SSRF-hardened HTTPS GET JSON &amp; RSS/Atom streaming broker for Magic Widgets (#205):
/// - Public HTTPS (port 443) GET only; blocks private/loopback/link-local/CGNAT/ULA/multicast/tunnel/IP-literal hosts.
/// - Direct ConnectCallback pinned to verified public global unicast IPAddress (immune to DNS rebinding).
/// - Optional proxy fallback ONLY if host is verified public via unpolluted DoH (with AllowAutoRedirect=false).
/// - At most 1 safe same-host (DnsSafeHost match) HTTPS:443 redirect, re-running full DNS/DoH validation.
/// - BoundedReadStream hard-capped at 256 KiB (JSON) / 512 KiB (XML); RSS/Atom XmlReader streams &amp; stops at 20 items.
/// - RequestTimeout = 8s, DirectAttemptTimeout = 3.5s, max 2 concurrent requests app-wide.
/// </summary>
internal sealed class MagicSourceBroker : IDisposable
{
    public const int MaxJsonDecompressedBytes = 262_144;
    public const int MaxXmlDecompressedBytes = 524_288;
    public const int MaxDecompressedBytes = MaxJsonDecompressedBytes;
    public const int MaxFeedItemsPerSource = 20;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DirectAttemptTimeout = TimeSpan.FromMilliseconds(3500);
    private const string UserAgent = "TaoView-MagicWidget/2.3";

    private readonly SemaphoreSlim _concurrencyGate = new(2, 2);

    private sealed record HttpFetchResult(
        bool Ok,
        MagicSourceDataSnapshot? Snapshot,
        bool IsRedirect,
        HttpStatusCode StatusCode,
        Uri? RedirectLocation,
        string? Error);

    public static bool IsPublicHostname(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0 || !h.Contains('.')) return false;
        if (IPAddress.TryParse(h, out _)) return false;

        if (h == "localhost" ||
            h.EndsWith(".localhost", StringComparison.Ordinal) ||
            h.EndsWith(".local", StringComparison.Ordinal) ||
            h.EndsWith(".lan", StringComparison.Ordinal) ||
            h.EndsWith(".internal", StringComparison.Ordinal) ||
            h.EndsWith(".home.arpa", StringComparison.Ordinal))
        {
            return false;
        }
        return true;
    }

    public static bool IsPublicGlobalUnicast(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address)) return false;

        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork && b.Length == 4)
        {
            byte b0 = b[0], b1 = b[1], b2 = b[2];
            if (b0 == 0) return false;                                     // 0.0.0.0/8
            if (b0 == 10) return false;                                    // 10.0.0.0/8
            if (b0 == 100 && b1 >= 64 && b1 <= 127) return false;          // 100.64.0.0/10 (CGNAT)
            if (b0 == 127) return false;                                   // 127.0.0.0/8
            if (b0 == 169 && b1 == 254) return false;                      // 169.254.0.0/16 (Link-local)
            if (b0 == 172 && b1 >= 16 && b1 <= 31) return false;           // 172.16.0.0/12
            if (b0 == 192 && b1 == 0 && b2 == 0) return false;             // 192.0.0.0/24
            if (b0 == 192 && b1 == 0 && b2 == 2) return false;             // 192.0.2.0/24 (TEST-NET-1)
            if (b0 == 192 && b1 == 168) return false;                      // 192.168.0.0/16
            if (b0 == 198 && (b1 == 18 || b1 == 19)) return false;         // 198.18.0.0/15 (Benchmark/FakeIP)
            if (b0 == 198 && b1 == 51 && b2 == 100) return false;          // 198.51.100.0/24
            if (b0 == 203 && b1 == 0 && b2 == 113) return false;           // 203.0.113.0/24
            if (b0 >= 224) return false;                                   // 224.0.0.0/4 multicast + 240/4 reserved
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && b.Length == 16)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any)) return false;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
            if ((b[0] & 0xFE) == 0xFC) return false;                       // fc00::/7 (ULA)
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false; // 2001:db8::/32
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false; // 2001::/32 Teredo
            if (b[0] == 0x20 && b[1] == 0x02) return false;                // 2002::/16 6to4
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B) return false; // 64:ff9b::/96 NAT64
            if (b[0] == 0xFF) return false;                                // ff00::/8 multicast
            return true;
        }

        return false;
    }

    internal static bool TryValidateSameHostRedirect(
        Uri currentUri,
        HttpStatusCode statusCode,
        Uri? locationHeader,
        out Uri nextUri,
        out string error)
    {
        nextUri = null!;
        error = string.Empty;

        int code = (int)statusCode;
        if (code is not (301 or 302 or 303 or 307 or 308))
        {
            error = $"HTTP {code}";
            return false;
        }

        if (locationHeader is null)
        {
            error = "重定向缺少 Location 头";
            return false;
        }

        Uri resolved;
        try
        {
            resolved = locationHeader.IsAbsoluteUri
                ? locationHeader
                : new Uri(currentUri, locationHeader);
        }
        catch
        {
            error = "重定向目标地址非法";
            return false;
        }

        if (!MagicValidator.TryValidatePublicHttpsUri(resolved.AbsoluteUri, out var validated, out var uriErr))
        {
            error = $"安全策略拦截重定向：{uriErr}";
            return false;
        }

        if (!string.Equals(validated.DnsSafeHost, currentUri.DnsSafeHost, StringComparison.OrdinalIgnoreCase))
        {
            error = $"安全策略拦截跨域名重定向：{currentUri.DnsSafeHost} -> {validated.DnsSafeHost}";
            return false;
        }

        nextUri = validated;
        return true;
    }

    public async Task<MagicSourceDataSnapshot> FetchAsync(
        MagicDataSourceSpec spec,
        MagicSourceDataSnapshot? previous,
        CancellationToken ct = default)
    {
        if (!MagicValidator.TryValidatePublicHttpsUri(spec.Url.AbsoluteUri, out var initialUri, out var uriErr))
        {
            return BuildFailureSnapshot(spec, previous, uriErr);
        }

        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(RequestTimeout);

            Uri currentUri = initialUri;
            for (int hop = 0; hop <= 1; hop++)
            {
                var hopRes = await FetchSingleHopAsync(spec, currentUri, previous, totalCts.Token).ConfigureAwait(false);
                if (hopRes.Ok && hopRes.Snapshot is not null)
                    return hopRes.Snapshot;

                if (hopRes.IsRedirect)
                {
                    if (!TryValidateSameHostRedirect(currentUri, hopRes.StatusCode, hopRes.RedirectLocation, out var nextUri, out var redirErr))
                        return BuildFailureSnapshot(spec, previous, redirErr);

                    if (hop >= 1)
                        return BuildFailureSnapshot(spec, previous, "安全策略拦截多跳重定向");

                    currentUri = nextUri;
                    continue;
                }

                return BuildFailureSnapshot(spec, previous, hopRes.Error ?? "数据源请求失败");
            }

            return BuildFailureSnapshot(spec, previous, "数据源请求失败");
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

    private static async Task<HttpFetchResult> FetchSingleHopAsync(
        MagicDataSourceSpec spec,
        Uri uri,
        MagicSourceDataSnapshot? previous,
        CancellationToken ct)
    {
        string? fetchError = null;

        // 1. Resolve public IP via local DNS first
        IPAddress[] localIps = Array.Empty<IPAddress>();
        try
        {
            localIps = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
        }
        catch { }

        bool localDnsAllPublic = localIps.Length > 0 && localIps.All(IsPublicGlobalUnicast);
        if (localDnsAllPublic)
        {
            var directAttempt = await TryFetchDirectPinnedAsync(spec, uri, localIps[0], previous, ct).ConfigureAwait(false);
            if (directAttempt.Ok || directAttempt.IsRedirect)
                return directAttempt;

            fetchError = directAttempt.Error;
        }
        else if (localIps.Length > 0)
        {
            // Could be SSRF private IP OR local TUN fake-ip (198.18.0.0/15); double-check via unpolluted DoH!
            bool hasHardPrivate = localIps.Any(ip => !IsPublicGlobalUnicast(ip) && !IsFakeIpBenchmarkRange(ip));
            if (hasHardPrivate)
            {
                return new HttpFetchResult(false, null, false, default, null, $"安全策略拦截非公网解析结果：{uri.DnsSafeHost}");
            }
        }

        // 2. If direct failed/timed out or host used TUN fake-ip, verify true public IP via DoH (A + AAAA)
        if (!ct.IsCancellationRequested)
        {
            var dohIp = await ResolvePublicIpViaDohAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
            if (dohIp is null || !IsPublicGlobalUnicast(dohIp))
            {
                return new HttpFetchResult(false, null, false, default, null, fetchError ?? $"域名 {uri.DnsSafeHost} 未通过公网安全校验");
            }

            // Try pinned direct to DoH IP first; only allow system-proxy fallback when an active OS proxy is actually configured!
            var dohDirect = await TryFetchDirectPinnedAsync(spec, uri, dohIp, previous, ct).ConfigureAwait(false);
            if (dohDirect.Ok || dohDirect.IsRedirect)
                return dohDirect;

            if (HasActiveSystemProxy(uri))
            {
                return await TryFetchViaSystemProxyAsync(spec, uri, previous, ct).ConfigureAwait(false);
            }

            fetchError = dohDirect.Error ?? fetchError;
        }

        return new HttpFetchResult(false, null, false, default, null, fetchError ?? "数据源请求失败");
    }

    private static async Task<HttpFetchResult> TryFetchDirectPinnedAsync(
        MagicDataSourceSpec spec,
        Uri uri,
        IPAddress verifiedIp,
        MagicSourceDataSnapshot? previous,
        CancellationToken ct)
    {
        using var directCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        directCts.CancelAfter(DirectAttemptTimeout);

        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            MaxResponseHeadersLength = 8,
            ConnectTimeout = DirectAttemptTimeout,
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(verifiedIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(verifiedIp, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };

        return await SendBoundedGetAsync(handler, spec, uri, previous, directCts.Token).ConfigureAwait(false);
    }

    private static async Task<HttpFetchResult> TryFetchViaSystemProxyAsync(
        MagicDataSourceSpec spec,
        Uri uri,
        MagicSourceDataSnapshot? previous,
        CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            MaxResponseHeadersLength = 8,
            ConnectTimeout = DirectAttemptTimeout
        };
        return await SendBoundedGetAsync(handler, spec, uri, previous, ct).ConfigureAwait(false);
    }

    private static async Task<HttpFetchResult> SendBoundedGetAsync(
        SocketsHttpHandler handler,
        MagicDataSourceSpec spec,
        Uri uri,
        MagicSourceDataSnapshot? previous,
        CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient(handler) { Timeout = RequestTimeout };
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd(UserAgent);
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

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308)
            {
                return new HttpFetchResult(false, null, true, resp.StatusCode, resp.Headers.Location, $"HTTP {code}");
            }

            if (!resp.IsSuccessStatusCode)
                return new HttpFetchResult(false, null, false, resp.StatusCode, null, $"HTTP {code}");

            await using var rawStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            if (spec.Format == MagicDataSourceFormat.Rss)
            {
                using var bounded = new BoundedReadStream(rawStream, MaxXmlDecompressedBytes);
                var snap = await ParseRssOrAtomStreamAsync(spec, bounded, previous, ct).ConfigureAwait(false);
                return new HttpFetchResult(true, snap, false, resp.StatusCode, null, null);
            }
            else
            {
                using var bounded = new BoundedReadStream(rawStream, MaxJsonDecompressedBytes);
                using var reader = new StreamReader(bounded, Encoding.UTF8);
                string text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                var snap = ParseSourceResponse(spec, text, previous);
                return new HttpFetchResult(true, snap, false, resp.StatusCode, null, null);
            }
        }
        catch (InvalidDataException ex)
        {
            return new HttpFetchResult(false, null, false, default, null, ex.Message);
        }
        catch (Exception ex)
        {
            return new HttpFetchResult(false, null, false, default, null, ex.Message);
        }
    }

    internal static bool HasActiveSystemProxy(Uri targetUri, IWebProxy? proxyOverride = null)
    {
        try
        {
            var proxy = proxyOverride ?? HttpClient.DefaultProxy;
            if (proxy is null || proxy.IsBypassed(targetUri)) return false;
            var proxyUri = proxy.GetProxy(targetUri);
            if (proxyUri is null) return false;
            if (Uri.Equals(proxyUri, targetUri)) return false;
            return !string.Equals(
                proxyUri.GetLeftPart(UriPartial.Authority),
                targetUri.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<IPAddress?> ResolvePublicIpViaDohAsync(string host, CancellationToken ct)
    {
        (string AUrl, string AaaaUrl)[] providers =
        {
            ($"https://dns.alidns.com/resolve?name={Uri.EscapeDataString(host)}&type=A",
             $"https://dns.alidns.com/resolve?name={Uri.EscapeDataString(host)}&type=AAAA"),
            ($"https://doh.pub/dns-query?name={Uri.EscapeDataString(host)}&type=A",
             $"https://doh.pub/dns-query?name={Uri.EscapeDataString(host)}&type=AAAA")
        };

        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromMilliseconds(1500) };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };

        foreach (var (aUrl, aaaaUrl) in providers)
        {
            try
            {
                var aTask = QueryDohRecordsAsync(client, aUrl, expectedType: 1, ct);
                var aaaaTask = QueryDohRecordsAsync(client, aaaaUrl, expectedType: 28, ct);
                await Task.WhenAll(aTask, aaaaTask).ConfigureAwait(false);

                var (aOk, aIps) = aTask.Result;
                var (_, aaaaIps) = aaaaTask.Result;

                // Reject immediately if ANY A or AAAA record points to a non-public IP (prevents dual-stack IPv6 SSRF!)
                if (aIps.Any(ip => !IsPublicGlobalUnicast(ip)) || aaaaIps.Any(ip => !IsPublicGlobalUnicast(ip)))
                    return null;

                if (aOk && aIps.Count > 0)
                    return aIps[0];
                if (aaaaIps.Count > 0)
                    return aaaaIps[0];
            }
            catch { }
        }
        return null;
    }

    private static async Task<(bool Ok, List<IPAddress> Addresses)> QueryDohRecordsAsync(
        HttpClient client,
        string url,
        int expectedType,
        CancellationToken ct)
    {
        var list = new List<IPAddress>();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, list);

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
                return (true, list);

            foreach (var ans in answers.EnumerateArray())
            {
                int type = ans.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : 0;
                if (type != expectedType) continue;
                string? data = ans.TryGetProperty("data", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(data) && IPAddress.TryParse(data, out var ip))
                {
                    list.Add(ip);
                }
            }
            return (true, list);
        }
        catch
        {
            return (false, list);
        }
    }

    private static bool IsFakeIpBenchmarkRange(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 198 && (b[1] == 18 || b[1] == 19);
    }

    internal static Task<MagicSourceDataSnapshot> ParseRssOrAtomStreamAsync(
        MagicDataSourceSpec spec,
        Stream xmlStream,
        MagicSourceDataSnapshot? previous,
        CancellationToken ct = default,
        Uri? allowedSameOriginLan = null)
    {
        return Task.Run(() => ParseRssOrAtomXml(spec, xmlStream, previous, allowedSameOriginLan), ct);
    }

    /// <summary>
    /// Streaming RSS 2.0 / Atom 1.0 XML parser with XXE prohibition (DtdProcessing.Prohibit, XmlResolver=null)
    /// that stops reading immediately after collecting MaxFeedItemsPerSource (20) items.
    /// </summary>
    internal static MagicSourceDataSnapshot ParseRssOrAtomXml(
        MagicDataSourceSpec spec,
        Stream xmlStream,
        MagicSourceDataSnapshot? previous,
        Uri? allowedSameOriginLan = null)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024,
                MaxCharactersInDocument = MaxXmlDecompressedBytes,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true
            };

            using var reader = XmlReader.Create(xmlStream, settings);
            var items = ImmutableArray.CreateBuilder<MagicFeedItemRecord>();
            var usedKeys = new HashSet<string>(StringComparer.Ordinal);
            string? channelTitle = null;

            bool hasNode = reader.Read();
            while (hasNode)
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    string local = reader.LocalName;
                    if (channelTitle is null &&
                        local.Equals("title", StringComparison.OrdinalIgnoreCase) &&
                        reader.Depth <= 2)
                    {
                        string rawCh = reader.ReadElementContentAsString();
                        string cleanCh = SanitizeFeedText(rawCh, 48);
                        if (cleanCh.Length > 0) channelTitle = cleanCh;
                        hasNode = !reader.EOF;
                        continue;
                    }

                    bool isRssItem = local.Equals("item", StringComparison.OrdinalIgnoreCase);
                    bool isAtomEntry = local.Equals("entry", StringComparison.OrdinalIgnoreCase);
                    if (isRssItem || isAtomEntry)
                    {
                        using var sub = reader.ReadSubtree();
                        var parsed = isRssItem
                            ? ReadRssItemSubtree(sub, spec.Id, channelTitle, usedKeys, allowedSameOriginLan)
                            : ReadAtomEntrySubtree(sub, spec.Id, channelTitle, usedKeys, allowedSameOriginLan);

                        if (parsed is not null)
                        {
                            items.Add(parsed);
                            if (items.Count >= MaxFeedItemsPerSource)
                                break;
                        }
                    }
                }
                hasNode = reader.Read();
            }

            var fields = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var f in spec.Fields) fields[f.FieldKey] = f.DefaultValue;

            return new MagicSourceDataSnapshot
            {
                SourceId = spec.Id,
                Fields = fields,
                Series = ImmutableArray<double>.Empty,
                Items = items.ToImmutable(),
                IsLoading = false,
                IsStale = false,
                LastSuccessUtc = DateTimeOffset.UtcNow,
                LastError = null,
                ConsecutiveFailures = 0
            };
        }
        catch (Exception ex)
        {
            return BuildFailureSnapshot(spec, previous, $"RSS/Atom 解析失败：{ex.Message}");
        }
    }

    private static MagicFeedItemRecord? ReadRssItemSubtree(
        XmlReader sub,
        string sourceId,
        string? channelTitle,
        HashSet<string> usedKeys,
        Uri? allowedSameOriginLan = null)
    {
        string? rawTitle = null;
        string? rawLink = null;
        string? rawDate = null;
        string? rawSource = null;

        sub.Read(); // Move onto <item>
        bool hasNode = sub.Read();
        while (hasNode)
        {
            if (sub.NodeType == XmlNodeType.Element)
            {
                string name = sub.LocalName;
                if (rawTitle is null && name.Equals("title", StringComparison.OrdinalIgnoreCase))
                {
                    rawTitle = sub.ReadElementContentAsString();
                    hasNode = !sub.EOF;
                    continue;
                }
                if (rawLink is null && name.Equals("link", StringComparison.OrdinalIgnoreCase))
                {
                    rawLink = sub.ReadElementContentAsString();
                    hasNode = !sub.EOF;
                    continue;
                }
                if (rawDate is null && (name.Equals("pubDate", StringComparison.OrdinalIgnoreCase) || name.Equals("date", StringComparison.OrdinalIgnoreCase)))
                {
                    rawDate = sub.ReadElementContentAsString();
                    hasNode = !sub.EOF;
                    continue;
                }
                if (rawSource is null && name.Equals("source", StringComparison.OrdinalIgnoreCase))
                {
                    rawSource = sub.ReadElementContentAsString();
                    hasNode = !sub.EOF;
                    continue;
                }
            }
            hasNode = sub.Read();
        }

        return BuildFeedItemRecord(sourceId, rawTitle, rawLink, rawDate, rawSource ?? channelTitle, usedKeys, allowedSameOriginLan);
    }

    private static MagicFeedItemRecord? ReadAtomEntrySubtree(
        XmlReader sub,
        string sourceId,
        string? feedTitle,
        HashSet<string> usedKeys,
        Uri? allowedSameOriginLan = null)
    {
        string? rawTitle = null;
        string? preferredLink = null;
        string? fallbackLink = null;
        string? rawPublished = null;
        string? rawUpdated = null;
        string? rawAuthor = null;

        sub.Read(); // Move onto <entry>
        bool hasNode = sub.Read();
        while (hasNode)
        {
            if (sub.NodeType == XmlNodeType.Element)
            {
                string name = sub.LocalName;
                if (rawTitle is null && name.Equals("title", StringComparison.OrdinalIgnoreCase))
                {
                    rawTitle = sub.ReadElementContentAsString();
                    hasNode = !sub.EOF;
                    continue;
                }
                if (name.Equals("link", StringComparison.OrdinalIgnoreCase))
                {
                    string? href = sub.GetAttribute("href");
                    string? rel = sub.GetAttribute("rel");
                    bool consumedElement = false;
                    if (string.IsNullOrWhiteSpace(href) && !sub.IsEmptyElement)
                    {
                        href = sub.ReadElementContentAsString();
                        consumedElement = true;
                    }

                    if (!string.IsNullOrWhiteSpace(href))
                    {
                        if (string.IsNullOrWhiteSpace(rel) || rel.Equals("alternate", StringComparison.OrdinalIgnoreCase))
                            preferredLink ??= href;
                        else
                            fallbackLink ??= href;
                    }

                    if (consumedElement)
                    {
                        hasNode = !sub.EOF;
                        continue;
                    }
                }
                else if (rawPublished is null && name.Equals("published", StringComparison.OrdinalIgnoreCase))
                {
                    rawPublished = sub.ReadElementContentAsString();
                    hasNode = !sub.EOF;
                    continue;
                }
                else if (rawUpdated is null && name.Equals("updated", StringComparison.OrdinalIgnoreCase))
                {
                    rawUpdated = sub.ReadElementContentAsString();
                    hasNode = !sub.EOF;
                    continue;
                }
                else if (rawAuthor is null && name.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    rawAuthor = sub.ReadElementContentAsString();
                    hasNode = !sub.EOF;
                    continue;
                }
            }
            hasNode = sub.Read();
        }

        return BuildFeedItemRecord(
            sourceId,
            rawTitle,
            preferredLink ?? fallbackLink,
            rawPublished ?? rawUpdated,
            rawAuthor ?? feedTitle,
            usedKeys,
            allowedSameOriginLan);
    }

    internal static MagicSourceDataSnapshot ParseSourceResponse(
        MagicDataSourceSpec spec,
        string jsonBody,
        MagicSourceDataSnapshot? previous,
        Uri? allowedSameOriginLan = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBody, new JsonDocumentOptions { MaxDepth = 16 });
            var fields = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var f in spec.Fields)
            {
                if (TryResolveJsonPath(doc.RootElement, f.Segments, out var el))
                    fields[f.FieldKey] = ExtractCoercedValue(el, f.Kind, f.DefaultValue);
                else
                    fields[f.FieldKey] = f.DefaultValue;
            }

            var series = ImmutableArray<double>.Empty;
            if (!spec.SeriesSegments.IsDefaultOrEmpty &&
                TryResolveJsonPath(doc.RootElement, spec.SeriesSegments, out var seriesEl) &&
                seriesEl.ValueKind == JsonValueKind.Array)
            {
                var rawNums = new List<double>();
                foreach (var item in seriesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var n) && double.IsFinite(n))
                    {
                        rawNums.Add(n);
                    }
                    else if (item.ValueKind == JsonValueKind.Array)
                    {
                        double? last = null;
                        foreach (var sub in item.EnumerateArray())
                        {
                            if (sub.ValueKind == JsonValueKind.Number && sub.TryGetDouble(out var sn) && double.IsFinite(sn))
                                last = sn;
                        }
                        if (last.HasValue) rawNums.Add(last.Value);
                    }
                }
                series = DownsampleSeries(rawNums, 64);
            }

            var items = ImmutableArray<MagicFeedItemRecord>.Empty;
            if (!string.IsNullOrEmpty(spec.RawItemsPath))
            {
                var segs = spec.ItemsSegments.IsDefault ? ImmutableArray<MagicJsonPathSegment>.Empty : spec.ItemsSegments;
                if (TryResolveJsonPath(doc.RootElement, segs, out var arrEl) && arrEl.ValueKind == JsonValueKind.Array)
                {
                    items = ParseJsonFeedItems(spec, arrEl, allowedSameOriginLan);
                }
            }

            return new MagicSourceDataSnapshot
            {
                SourceId = spec.Id,
                Fields = fields,
                Series = series,
                Items = items,
                IsLoading = false,
                IsStale = false,
                LastSuccessUtc = DateTimeOffset.UtcNow,
                LastError = null,
                ConsecutiveFailures = 0
            };
        }
        catch (Exception ex)
        {
            return BuildFailureSnapshot(spec, previous, $"JSON 解析失败：{ex.Message}");
        }
    }

    private static ImmutableArray<MagicFeedItemRecord> ParseJsonFeedItems(
        MagicDataSourceSpec spec,
        JsonElement arrEl,
        Uri? allowedSameOriginLan = null)
    {
        var list = ImmutableArray.CreateBuilder<MagicFeedItemRecord>();
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        var map = spec.ItemFieldSegments;

        foreach (var el in arrEl.EnumerateArray())
        {
            if (list.Count >= MaxFeedItemsPerSource) break;
            if (el.ValueKind != JsonValueKind.Object) continue;

            string? rawTitle = ExtractItemFieldString(el, map, "title", "title", "name", "headline");
            string? rawUrl = ExtractItemFieldString(el, map, "url", "url", "link", "mobileUrl", "href");
            string? rawSource = ExtractItemFieldString(el, map, "source", "source", "siteName", "author");
            DateTimeOffset? pubUtc = ExtractItemFieldTimestamp(el, map, "time", "publishDate", "publishedAt", "createdAt", "pubDate", "updatedAt", "time");

            var rec = BuildFeedItemRecord(spec.Id, rawTitle, rawUrl, pubUtc, rawSource, usedKeys, allowedSameOriginLan);
            if (rec is not null) list.Add(rec);
        }

        return list.ToImmutable();
    }

    private static string? ExtractItemFieldString(
        JsonElement itemEl,
        ImmutableDictionary<string, ImmutableArray<MagicJsonPathSegment>>? map,
        string key,
        params string[] fallbackProps)
    {
        if (map is not null && map.TryGetValue(key, out var segs) && TryResolveJsonPath(itemEl, segs, out var resolved))
        {
            return JsonElementToText(resolved);
        }
        foreach (string prop in fallbackProps)
        {
            if (itemEl.TryGetProperty(prop, out var pEl))
            {
                string? s = JsonElementToText(pEl);
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        return null;
    }

    private static DateTimeOffset? ExtractItemFieldTimestamp(
        JsonElement itemEl,
        ImmutableDictionary<string, ImmutableArray<MagicJsonPathSegment>>? map,
        string key,
        params string[] fallbackProps)
    {
        if (map is not null && map.TryGetValue(key, out var segs) && TryResolveJsonPath(itemEl, segs, out var resolved))
        {
            if (TryParseJsonTimestamp(resolved, out var dt)) return dt;
        }
        foreach (string prop in fallbackProps)
        {
            if (itemEl.TryGetProperty(prop, out var pEl) && TryParseJsonTimestamp(pEl, out var dt))
                return dt;
        }
        return null;
    }

    private static bool TryParseJsonTimestamp(JsonElement el, out DateTimeOffset utc)
    {
        utc = default;
        if (el.ValueKind == JsonValueKind.String)
            return TryParseFeedTimestamp(el.GetString(), out utc);
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long num))
        {
            try
            {
                if (num > 1_000_000_000_000L) // epoch ms
                {
                    utc = DateTimeOffset.FromUnixTimeMilliseconds(num);
                    return true;
                }
                if (num > 1_000_000_000L) // epoch sec
                {
                    utc = DateTimeOffset.FromUnixTimeSeconds(num);
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static string? JsonElementToText(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetRawText(),
        _ => null
    };

    private static MagicFeedItemRecord? BuildFeedItemRecord(
        string sourceId,
        string? rawTitle,
        string? rawUrl,
        string? rawTime,
        string? rawSource,
        HashSet<string> usedKeys,
        Uri? allowedSameOriginLan = null)
    {
        DateTimeOffset? pubUtc = TryParseFeedTimestamp(rawTime, out var parsedDt) ? parsedDt : null;
        return BuildFeedItemRecord(sourceId, rawTitle, rawUrl, pubUtc, rawSource, usedKeys, allowedSameOriginLan);
    }

    private static MagicFeedItemRecord? BuildFeedItemRecord(
        string sourceId,
        string? rawTitle,
        string? rawUrl,
        DateTimeOffset? publishedUtc,
        string? rawSource,
        HashSet<string> usedKeys,
        Uri? allowedSameOriginLan = null)
    {
        string title = SanitizeFeedText(rawTitle, maxLen: 140);
        if (title.Length == 0) return null;

        Uri? validatedUrl = null;
        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            string trimmed = rawUrl.Trim();
            if (MagicValidator.TryValidatePublicHttpsUri(trimmed, out var okUri, out _))
            {
                validatedUrl = okUri;
            }
            else if (allowedSameOriginLan is not null &&
                     MagicLanBroker.TryValidateLanUri(trimmed, 0, out var lanUri, out _) &&
                     MagicLanBroker.IsSameLanOrigin(lanUri, allowedSameOriginLan))
            {
                validatedUrl = lanUri;
            }
        }

        string? cleanSource = SanitizeFeedText(rawSource, maxLen: 32);
        if (cleanSource.Length == 0) cleanSource = null;

        string keyBase = ComputeShortKey($"{sourceId}|{title}|{validatedUrl?.AbsoluteUri ?? string.Empty}");
        string key = keyBase;
        int suffix = 1;
        while (!usedKeys.Add(key))
        {
            key = $"{keyBase}_{suffix++}";
        }

        return new MagicFeedItemRecord(
            SourceId: sourceId,
            ItemKey: key,
            Title: title,
            ValidatedUrl: validatedUrl,
            PublishedUtc: publishedUtc,
            SourceName: cleanSource);
    }

    internal static string SanitizeFeedText(string? raw, int maxLen = 140)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string decoded = WebUtility.HtmlDecode(raw);
        string stripped = StripHtmlTagsLinear(decoded);
        decoded = WebUtility.HtmlDecode(stripped);

        var sb = new StringBuilder(Math.Min(decoded.Length, maxLen + 8));
        bool prevSpace = true;
        foreach (char c in decoded)
        {
            if (IsBidiOrDangerousControl(c)) continue;

            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }

            if (char.IsControl(c)) continue;

            sb.Append(c);
            prevSpace = false;
            if (sb.Length >= maxLen) break;
        }

        return sb.ToString().Trim();
    }

    private static string StripHtmlTagsLinear(string input)
    {
        if (input.IndexOf('<') < 0) return input;
        var sb = new StringBuilder(input.Length);
        int i = 0;
        while (i < input.Length)
        {
            if (input[i] == '<' && i + 1 < input.Length && (char.IsLetter(input[i + 1]) || input[i + 1] == '/' || input[i + 1] == '!'))
            {
                int close = input.IndexOf('>', i + 1);
                if (close > i)
                {
                    sb.Append(' ');
                    i = close + 1;
                    continue;
                }
            }
            sb.Append(input[i++]);
        }
        return sb.ToString();
    }

    private static bool IsBidiOrDangerousControl(char c) =>
        (c >= '\u202A' && c <= '\u202E') ||
        (c >= '\u2066' && c <= '\u2069') ||
        c is '\u200E' or '\u200F' or '\u061C' or '\uFEFF';

    internal static bool TryParseFeedTimestamp(string? raw, out DateTimeOffset utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();

        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            utc = parsed.ToUniversalTime();
            return true;
        }

        // Normalize common timezone abbreviations (GMT/UTC/PDT/PST/EDT/EST/CST)
        string[] tzAbbrs = { " GMT", " UTC", " PDT", " PST", " EDT", " EST", " CST" };
        string[] tzOffsets = { " +0000", " +0000", " -0700", " -0800", " -0400", " -0500", " +0800" };
        for (int i = 0; i < tzAbbrs.Length; i++)
        {
            if (s.EndsWith(tzAbbrs[i], StringComparison.OrdinalIgnoreCase))
            {
                string replaced = s[..^tzAbbrs[i].Length] + tzOffsets[i];
                if (DateTimeOffset.TryParse(replaced, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out parsed))
                {
                    utc = parsed.ToUniversalTime();
                    return true;
                }
            }
        }

        return false;
    }

    private static string ComputeShortKey(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    private static ImmutableArray<double> DownsampleSeries(List<double> raw, int maxPoints)
    {
        if (raw.Count <= maxPoints) return raw.ToImmutableArray();
        var builder = ImmutableArray.CreateBuilder<double>(maxPoints);
        double step = (raw.Count - 1) / (double)(maxPoints - 1);
        for (int i = 0; i < maxPoints; i++)
        {
            int idx = Math.Clamp((int)Math.Round(i * step), 0, raw.Count - 1);
            builder.Add(raw[idx]);
        }
        return builder.ToImmutable();
    }

    internal static bool TryResolveJsonPath(JsonElement root, ImmutableArray<MagicJsonPathSegment> segments, out JsonElement result)
    {
        result = root;
        foreach (var seg in segments)
        {
            if (seg.PropertyName is not null)
            {
                if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(seg.PropertyName, out result))
                    return false;
            }
            else if (seg.ArrayIndex is int idx)
            {
                if (result.ValueKind != JsonValueKind.Array || idx < 0 || idx >= result.GetArrayLength())
                    return false;
                result = result[idx];
            }
        }
        return true;
    }

    private static object ExtractCoercedValue(JsonElement el, MagicValueKind kind, object fallback)
    {
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetDouble(out var d) && double.IsFinite(d) => MagicValidator.CoerceScalar(d, kind),
            JsonValueKind.String => MagicValidator.CoerceScalar(el.GetString() ?? string.Empty, kind),
            JsonValueKind.True => MagicValidator.CoerceScalar(true, kind),
            JsonValueKind.False => MagicValidator.CoerceScalar(false, kind),
            _ => fallback
        };
    }

    public static MagicSourceDataSnapshot CreateDefaultSnapshot(MagicDataSourceSpec spec, bool isLoading)
    {
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var f in spec.Fields) fields[f.FieldKey] = f.DefaultValue;
        return new MagicSourceDataSnapshot
        {
            SourceId = spec.Id,
            Fields = fields,
            Series = ImmutableArray<double>.Empty,
            Items = ImmutableArray<MagicFeedItemRecord>.Empty,
            IsLoading = isLoading,
            IsStale = false
        };
    }

    private static MagicSourceDataSnapshot BuildFailureSnapshot(
        MagicDataSourceSpec spec,
        MagicSourceDataSnapshot? previous,
        string error)
    {
        var baseSnap = previous ?? CreateDefaultSnapshot(spec, isLoading: false);
        return new MagicSourceDataSnapshot
        {
            SourceId = spec.Id,
            Fields = baseSnap.Fields,
            Series = baseSnap.Series,
            Items = baseSnap.Items,
            IsLoading = false,
            IsStale = true,
            LastSuccessUtc = baseSnap.LastSuccessUtc,
            LastError = error,
            ConsecutiveFailures = baseSnap.ConsecutiveFailures + 1
        };
    }

    internal sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _maxBytes;
        private int _totalRead;

        public BoundedReadStream(Stream inner, int maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public int TotalBytesRead => _totalRead;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _totalRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            Track(n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Track(n);
            return n;
        }

        private void Track(int n)
        {
            if (n <= 0) return;
            _totalRead += n;
            if (_totalRead > _maxBytes)
                throw new InvalidDataException($"响应体超过 {_maxBytes} 字节安全上限");
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
    }
}
