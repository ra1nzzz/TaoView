using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services.Api;

/// <summary>
/// Loopback-only TaoView Local Host API (#235):
/// - Strictly binds 127.0.0.1 (port scan 29760..29775, or custom port in tests).
/// - 256-bit Bearer token persisted at &lt;DataDirectory&gt;\api-token with NTFS User-SID + SYSTEM ACL only.
/// - Read-only discovery file &lt;DataDirectory&gt;\api-endpoint.json (port/baseUrl/version, NEVER token).
/// - Hard security gates on every request:
///   * Any Origin header or Sec-Fetch-Site: cross-site -> 403 Forbidden.
///   * Host header must match 127.0.0.1:&lt;port&gt; or localhost:&lt;port&gt; -> 403 Forbidden.
///   * Fixed-time Bearer token check on all /api/v1/surfaces and /api/v1/magic/* endpoints -> 401 Unauthorized.
///   * Max 8 concurrent connections, 3s read/write timeout, 64 KiB body cap, 10 req/s per-widget /state rate limit.
/// </summary>
public sealed class LocalApiService : ILocalApiService, IDisposable
{
    public const int DefaultStartPort = 29760;
    public const int DefaultPortScanRange = 16; // 29760..29775
    public const int MaxConcurrentConnections = 8;
    public const int MaxHeaderBytes = 8_192;
    public const int MaxBodyBytes = 65_536;
    public const int StateRateLimitPerSec = 10;
    private const int IoTimeoutMs = 3_000;
    private const int MaxRateBucketsBeforePrune = 128;
    private const long RateBucketStaleMs = 60_000;
    private static readonly string ApiVersion = AppVersionInfo.CurrentVersion;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private sealed class RateBucket
    {
        public readonly Queue<long> Timestamps = new(StateRateLimitPerSec + 1);
        public long LastSeenMs;
    }

    private readonly IConfigService _config;
    private readonly LocalApiRoutes _routes;
    private readonly string _tokenFilePath;
    private readonly string _endpointFilePath;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _connGate = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly ConcurrentDictionary<Guid, RateBucket> _stateRateBuckets = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptLoopTask;
    private string _token = string.Empty;
    private byte[] _tokenUtf8 = Array.Empty<byte>();
    private LocalApiStatus _status;
    private bool _disposed;

    public LocalApiStatus Status => _status;
    public event Action<LocalApiStatus>? StatusChanged;

    public LocalApiService(IConfigService config, IMagicWidgetService magic)
    {
        _config = config;
        _routes = new LocalApiRoutes(config, magic, TryConsumeStateRateSlot);
        _tokenFilePath = Path.Combine(config.DataDirectory, "api-token");
        _endpointFilePath = Path.Combine(config.DataDirectory, "api-endpoint.json");

        LoadOrCreateToken();
        _status = new LocalApiStatus(
            Enabled: config.Current.LocalApi.Enabled,
            IsRunning: false,
            Port: config.Current.LocalApi.Port,
            BaseUrl: $"http://127.0.0.1:{config.Current.LocalApi.Port}",
            EndpointFilePath: _endpointFilePath,
            TokenFilePath: _tokenFilePath);

        _config.ConfigChanged += OnConfigChanged;
        ApplyConfigNow();
    }

    public string GetTokenForCopy()
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(_token))
                LoadOrCreateToken();
            return _token;
        }
    }

    public string RotateToken()
    {
        string fresh;
        lock (_lock)
        {
            fresh = GenerateTokenHex();
            PersistTokenWithUserAcl(_tokenFilePath, fresh);
            _token = fresh;
            _tokenUtf8 = Encoding.UTF8.GetBytes(fresh);
        }
        NotifyStatusChanged();
        return fresh;
    }

    public void ApplyConfigNow()
    {
        if (_disposed) return;

        bool enabled = _config.Current.LocalApi.Enabled;
        int preferredPort = _config.Current.LocalApi.Port;
        if (preferredPort < 1024 || preferredPort > 65535) preferredPort = DefaultStartPort;

        lock (_lock)
        {
            if (!enabled)
            {
                StopListenerLocked();
                _status = new LocalApiStatus(
                    Enabled: false,
                    IsRunning: false,
                    Port: preferredPort,
                    BaseUrl: $"http://127.0.0.1:{preferredPort}",
                    EndpointFilePath: _endpointFilePath,
                    TokenFilePath: _tokenFilePath);
                TryDeleteEndpointFileSafe();
            }
            else
            {
                if (_listener is not null && _status.IsRunning &&
                    _status.Port >= preferredPort && _status.Port < preferredPort + DefaultPortScanRange)
                {
                    return;
                }

                StopListenerLocked();
                StartListenerLocked(preferredPort);
            }
        }

        NotifyStatusChanged();
    }

    private void OnConfigChanged(TaoViewConfig _) => ApplyConfigNow();

    private void StartListenerLocked(int startPort)
    {
        int maxPort = Math.Min(65535, startPort + DefaultPortScanRange - 1);
        Exception? lastEx = null;

        for (int port = startPort; port <= maxPort; port++)
        {
            TcpListener? candidate = null;
            try
            {
                candidate = new TcpListener(IPAddress.Loopback, port);
                candidate.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
                candidate.Start(16);

                _listener = candidate;
                _acceptCts = new CancellationTokenSource();
                var ct = _acceptCts.Token;
                _acceptLoopTask = Task.Run(() => AcceptLoopAsync(candidate, port, ct), ct);

                string baseUrl = $"http://127.0.0.1:{port}";
                _status = new LocalApiStatus(
                    Enabled: true,
                    IsRunning: true,
                    Port: port,
                    BaseUrl: baseUrl,
                    EndpointFilePath: _endpointFilePath,
                    TokenFilePath: _tokenFilePath);

                WriteEndpointFileSafe(port, baseUrl);
                return;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                try { candidate?.Stop(); } catch { }
            }
        }

        _status = new LocalApiStatus(
            Enabled: true,
            IsRunning: false,
            Port: startPort,
            BaseUrl: $"http://127.0.0.1:{startPort}",
            EndpointFilePath: _endpointFilePath,
            TokenFilePath: _tokenFilePath,
            LastError: lastEx?.Message ?? "无可用本机端口");
    }

    private void StopListenerLocked()
    {
        try { _acceptCts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _acceptCts?.Dispose(); } catch { }
        _listener = null;
        _acceptCts = null;
        _acceptLoopTask = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, int boundPort, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    using var backoff = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
                    await backoff.WaitForNextTickAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                continue;
            }

            if (!_connGate.Wait(0))
            {
                try
                {
                    using (client)
                    {
                        var s = client.GetStream();
                        await LocalHttpResponseWriter.WritePrebuiltAsync(
                            s, LocalHttpResponseWriter.Response503Busy, ct).ConfigureAwait(false);
                    }
                }
                catch { }
                continue;
            }

            _ = HandleClientWithReleaseAsync(client, boundPort, ct);
        }
    }

    private async Task HandleClientWithReleaseAsync(TcpClient client, int boundPort, CancellationToken ct)
    {
        try
        {
            await HandleClientAsync(client, boundPort, ct).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            try { _connGate.Release(); } catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, int boundPort, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = IoTimeoutMs;
            client.SendTimeout = IoTimeoutMs;

            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(IoTimeoutMs);
            var reqToken = reqCts.Token;

            using var stream = client.GetStream();
            using var req = await LocalHttpParser.ReadHttpRequestAsync(
                stream, MaxHeaderBytes, MaxBodyBytes, reqToken).ConfigureAwait(false);

            if (req is null)
            {
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response400BadRequest, reqToken).ConfigureAwait(false);
                return;
            }
            if (req.PayloadTooLarge)
            {
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response413PayloadTooLarge, reqToken).ConfigureAwait(false);
                return;
            }

            // Hard Security Gate 1: Reject ANY Origin header or cross-site Sec-Fetch-Site
            if (req.HasOrigin)
            {
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response403Origin, reqToken).ConfigureAwait(false);
                return;
            }
            if (req.HasCrossSiteFetch)
            {
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response403CrossSite, reqToken).ConfigureAwait(false);
                return;
            }

            // Hard Security Gate 2: Validate Host header against DNS rebinding
            if (!LocalHttpParser.IsAllowedLoopbackHost(req.HostUtf8, boundPort))
            {
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response403Host, reqToken).ConfigureAwait(false);
                return;
            }

            // Public loopback health probe (0 B/op cached response)
            if (req.Method == LocalHttpMethod.Get &&
                LocalHttpParser.AsciiEqualsIgnoreCase(req.PathUtf8, "/api/v1/health"u8))
            {
                byte[] health = LocalHttpResponseWriter.GetCachedHealthResponse(boundPort, ApiVersion);
                await LocalHttpResponseWriter.WritePrebuiltAsync(stream, health, reqToken).ConfigureAwait(false);
                return;
            }

            // Hard Security Gate 3: Constant-time Bearer token authentication for all other endpoints
            if (!IsAuthorized(req.AuthorizationUtf8))
            {
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response401Unauthorized, reqToken).ConfigureAwait(false);
                return;
            }

            await _routes.DispatchAuthorizedAsync(stream, req, reqToken).ConfigureAwait(false);
        }
    }

    private bool TryConsumeStateRateSlot(Guid widgetId)
    {
        long nowMs = Environment.TickCount64;
        if (_stateRateBuckets.Count > MaxRateBucketsBeforePrune)
        {
            PruneStaleRateBuckets(nowMs);
        }

        var bucket = _stateRateBuckets.GetOrAdd(widgetId, _ => new RateBucket());
        lock (bucket)
        {
            bucket.LastSeenMs = nowMs;
            while (bucket.Timestamps.Count > 0 && nowMs - bucket.Timestamps.Peek() >= 1000)
                bucket.Timestamps.Dequeue();
            if (bucket.Timestamps.Count >= StateRateLimitPerSec)
                return false;
            bucket.Timestamps.Enqueue(nowMs);
            return true;
        }
    }

    private void PruneStaleRateBuckets(long nowMs)
    {
        foreach (var kv in _stateRateBuckets)
        {
            if (nowMs - Volatile.Read(ref kv.Value.LastSeenMs) > RateBucketStaleMs)
            {
                _stateRateBuckets.TryRemove(kv.Key, out _);
            }
        }
    }

    private bool IsAuthorized(ReadOnlySpan<byte> authorizationUtf8)
    {
        byte[] expectedBytes;
        lock (_lock) expectedBytes = _tokenUtf8;
        return LocalHttpParser.IsAuthorizedBearer(authorizationUtf8, expectedBytes);
    }

    internal static bool IsAllowedLoopbackHost(string? hostHeader, int boundPort) =>
        LocalHttpParser.IsAllowedLoopbackHost(hostHeader, boundPort);

    private static int FindHeaderTerminator(byte[] buffer, int length) =>
        LocalHttpParser.FindHeaderTerminator(buffer, length);

    private void LoadOrCreateToken()
    {
        try
        {
            if (File.Exists(_tokenFilePath))
            {
                string existing = File.ReadAllText(_tokenFilePath, Encoding.UTF8).Trim();
                if (existing.Length >= 32)
                {
                    _token = existing;
                    _tokenUtf8 = Encoding.UTF8.GetBytes(existing);
                    EnsureTokenFileUserAcl(_tokenFilePath);
                    return;
                }
            }
        }
        catch { }

        string fresh = GenerateTokenHex();
        PersistTokenWithUserAcl(_tokenFilePath, fresh);
        _token = fresh;
        _tokenUtf8 = Encoding.UTF8.GetBytes(fresh);
    }

    private static string GenerateTokenHex()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal static void PersistTokenWithUserAcl(string path, string token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, token, Utf8NoBom);
        EnsureTokenFileUserAcl(tmp);
        File.Move(tmp, path, overwrite: true);
        EnsureTokenFileUserAcl(path);
    }

    internal static void EnsureTokenFileUserAcl(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                sec.AddAccessRule(new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
            }

            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));

            fi.SetAccessControl(sec);
        }
        catch { }
    }

    private void WriteEndpointFileSafe(int port, string baseUrl)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_endpointFilePath)!);
            // NEVER include token in api-endpoint.json!
            string json = JsonSerializer.Serialize(
                new LocalApiEndpointFileDto(port, baseUrl, ApiVersion),
                LocalApiJsonContext.Indented.LocalApiEndpointFileDto);
            string tmp = _endpointFilePath + ".tmp";
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, _endpointFilePath, overwrite: true);
        }
        catch { }
    }

    private void TryDeleteEndpointFileSafe()
    {
        try
        {
            if (File.Exists(_endpointFilePath))
                File.Delete(_endpointFilePath);
        }
        catch { }
    }

    private void NotifyStatusChanged()
    {
        var snap = _status;
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) StatusChanged?.Invoke(snap);
        else d.BeginInvoke(() => StatusChanged?.Invoke(snap));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        lock (_lock)
        {
            StopListenerLocked();
        }
        TryDeleteEndpointFileSafe();
        _connGate.Dispose();
    }
}
