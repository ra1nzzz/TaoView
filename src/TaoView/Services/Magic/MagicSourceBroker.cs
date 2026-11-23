using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace TaoView.Services.Magic;

/// <summary>
/// SSRF-hardened HTTPS GET JSON broker for Magic Widgets:
/// - Public HTTPS (port 443) GET only; blocks private/loopback/link-local/CGNAT/ULA/multicast/tunnel/IP-literal hosts.
/// - Direct ConnectCallback pinned to verified public global unicast IPAddress (immune to DNS rebinding).
/// - Optional proxy fallback ONLY if host is verified public via unpolluted DoH (with AllowAutoRedirect=false).
/// - Decompressed response hard-capped at 64 KiB via BoundedReadStream; 5s timeout; max 2 concurrent requests app-wide.
/// </summary>
internal sealed class MagicSourceBroker : IDisposable
{
    public const int MaxDecompressedBytes = 65_536;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DirectAttemptTimeout = TimeSpan.FromMilliseconds(2500);
    private const string UserAgent = "TaoView-MagicWidget/2.3";

    private readonly SemaphoreSlim _concurrencyGate = new(2, 2);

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

    public async Task<MagicSourceDataSnapshot> FetchAsync(
        MagicDataSourceSpec spec,
        MagicSourceDataSnapshot? previous,
        CancellationToken ct = default)
    {
        if (!MagicValidator.TryValidatePublicHttpsUri(spec.Url.AbsoluteUri, out var uri, out var uriErr))
        {
            return BuildFailureSnapshot(spec, previous, uriErr);
        }

        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(RequestTimeout);

            string? jsonBody = null;
            string? fetchError = null;

            // 1. Resolve public IP via local DNS first
            IPAddress[] localIps = Array.Empty<IPAddress>();
            try
            {
                localIps = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, totalCts.Token).ConfigureAwait(false);
            }
            catch { }

            bool localDnsAllPublic = localIps.Length > 0 && localIps.All(IsPublicGlobalUnicast);
            if (localDnsAllPublic)
            {
                var directAttempt = await TryFetchDirectPinnedAsync(uri, localIps[0], totalCts.Token).ConfigureAwait(false);
                if (directAttempt.Ok)
                {
                    jsonBody = directAttempt.Body;
                }
                else
                {
                    fetchError = directAttempt.Error;
                }
            }
            else if (localIps.Length > 0)
            {
                // Could be SSRF private IP OR local TUN fake-ip (198.18.0.0/15); double-check via unpolluted DoH!
                bool hasHardPrivate = localIps.Any(ip => !IsPublicGlobalUnicast(ip) && !IsFakeIpBenchmarkRange(ip));
                if (hasHardPrivate)
                {
                    return BuildFailureSnapshot(spec, previous, $"安全策略拦截非公网解析结果：{uri.DnsSafeHost}");
                }
            }

            // 2. If direct failed/timed out or host used TUN fake-ip, verify true public IP via DoH (A + AAAA)
            if (jsonBody is null && !totalCts.IsCancellationRequested)
            {
                var dohIp = await ResolvePublicIpViaDohAsync(uri.DnsSafeHost, totalCts.Token).ConfigureAwait(false);
                if (dohIp is null || !IsPublicGlobalUnicast(dohIp))
                {
                    return BuildFailureSnapshot(spec, previous, fetchError ?? $"域名 {uri.DnsSafeHost} 未通过公网安全校验");
                }

                // Try pinned direct to DoH IP first; only allow system-proxy fallback when an active OS proxy is actually configured!
                var dohDirect = await TryFetchDirectPinnedAsync(uri, dohIp, totalCts.Token).ConfigureAwait(false);
                if (dohDirect.Ok)
                {
                    jsonBody = dohDirect.Body;
                }
                else if (HasActiveSystemProxy(uri))
                {
                    var proxyAttempt = await TryFetchViaSystemProxyAsync(uri, totalCts.Token).ConfigureAwait(false);
                    if (proxyAttempt.Ok) jsonBody = proxyAttempt.Body;
                    else fetchError = proxyAttempt.Error;
                }
                else
                {
                    fetchError = dohDirect.Error ?? fetchError;
                }
            }

            if (jsonBody is null)
                return BuildFailureSnapshot(spec, previous, fetchError ?? "数据源请求失败");

            return ParseSourceResponse(spec, jsonBody, previous);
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

    private static async Task<(bool Ok, string? Body, string? Error)> TryFetchDirectPinnedAsync(
        Uri uri,
        IPAddress verifiedIp,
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

        return await SendBoundedGetAsync(handler, uri, directCts.Token).ConfigureAwait(false);
    }

    private static async Task<(bool Ok, string? Body, string? Error)> TryFetchViaSystemProxyAsync(Uri uri, CancellationToken ct)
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
        return await SendBoundedGetAsync(handler, uri, ct).ConfigureAwait(false);
    }

    private static async Task<(bool Ok, string? Body, string? Error)> SendBoundedGetAsync(
        SocketsHttpHandler handler,
        Uri uri,
        CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient(handler) { Timeout = RequestTimeout };
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"HTTP {(int)resp.StatusCode}");

            await using var rawStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var bounded = new BoundedReadStream(rawStream, MaxDecompressedBytes);
            using var reader = new StreamReader(bounded, System.Text.Encoding.UTF8);
            string text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            return (true, text, null);
        }
        catch (InvalidDataException ex)
        {
            return (false, null, ex.Message);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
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

    internal static MagicSourceDataSnapshot ParseSourceResponse(
        MagicDataSourceSpec spec,
        string jsonBody,
        MagicSourceDataSnapshot? previous)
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
                        // 2D points like CoinGecko [[timestamp, price], ...] -> take last number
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

            return new MagicSourceDataSnapshot
            {
                SourceId = spec.Id,
                Fields = fields,
                Series = series,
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

    private static bool TryResolveJsonPath(JsonElement root, ImmutableArray<MagicJsonPathSegment> segments, out JsonElement result)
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
            IsLoading = false,
            IsStale = true,
            LastSuccessUtc = baseSnap.LastSuccessUtc,
            LastError = error,
            ConsecutiveFailures = baseSnap.ConsecutiveFailures + 1
        };
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _maxBytes;
        private int _totalRead;

        public BoundedReadStream(Stream inner, int maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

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
