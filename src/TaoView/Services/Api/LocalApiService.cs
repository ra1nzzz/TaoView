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
    private static readonly string ApiVersion = AppVersionInfo.CurrentVersion;

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IConfigService _config;
    private readonly IMagicWidgetService _magic;
    private readonly string _tokenFilePath;
    private readonly string _endpointFilePath;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _connGate = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly ConcurrentDictionary<Guid, Queue<long>> _stateRateBuckets = new();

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
        _magic = magic;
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
                await Task.Delay(50, ct).ConfigureAwait(false);
                continue;
            }

            if (!_connGate.Wait(0))
            {
                try
                {
                    using (client)
                    {
                        var s = client.GetStream();
                        await WriteHttpResponseAsync(s, 503, "Service Unavailable",
                            """{"error":"server_busy"}""", ct).ConfigureAwait(false);
                    }
                }
                catch { }
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleClientAsync(client, boundPort, ct).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    _connGate.Release();
                }
            }, ct);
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

            using var stream = client.GetStream();
            var req = await ReadHttpRequestAsync(stream, reqCts.Token).ConfigureAwait(false);
            if (req is null)
            {
                await WriteHttpResponseAsync(stream, 400, "Bad Request", """{"error":"bad_request"}""", reqCts.Token).ConfigureAwait(false);
                return;
            }
            if (req.PayloadTooLarge)
            {
                await WriteHttpResponseAsync(stream, 413, "Payload Too Large", """{"error":"payload_too_large"}""", reqCts.Token).ConfigureAwait(false);
                return;
            }

            // Hard Security Gate 1: Reject ANY Origin header or cross-site Sec-Fetch-Site
            if (req.Headers.ContainsKey("origin"))
            {
                await WriteHttpResponseAsync(stream, 403, "Forbidden", """{"error":"forbidden_origin"}""", reqCts.Token).ConfigureAwait(false);
                return;
            }
            if (req.Headers.TryGetValue("sec-fetch-site", out var sfs) &&
                sfs.Contains("cross-site", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpResponseAsync(stream, 403, "Forbidden", """{"error":"forbidden_cross_site"}""", reqCts.Token).ConfigureAwait(false);
                return;
            }

            // Hard Security Gate 2: Validate Host header against DNS rebinding
            if (!req.Headers.TryGetValue("host", out var host) || !IsAllowedLoopbackHost(host, boundPort))
            {
                await WriteHttpResponseAsync(stream, 403, "Forbidden", """{"error":"forbidden_host"}""", reqCts.Token).ConfigureAwait(false);
                return;
            }

            string path = req.Path;
            string method = req.Method;

            // Public loopback health probe (Origin/Sec-Fetch-Site/Host already validated)
            if (method == "GET" && path.Equals("/api/v1/health", StringComparison.OrdinalIgnoreCase))
            {
                string body = JsonSerializer.Serialize(new { ok = true, version = ApiVersion, port = boundPort }, JsonOptions);
                await WriteHttpResponseAsync(stream, 200, "OK", body, reqCts.Token).ConfigureAwait(false);
                return;
            }

            // Hard Security Gate 3: Constant-time Bearer token authentication for all other endpoints
            if (!IsAuthorized(req.Headers))
            {
                await WriteHttpResponseAsync(stream, 401, "Unauthorized", """{"error":"unauthorized"}""", reqCts.Token).ConfigureAwait(false);
                return;
            }

            // Route dispatch
            if (method == "GET" && path.Equals("/api/v1/surfaces", StringComparison.OrdinalIgnoreCase))
            {
                var installed = _magic.Installed;
                var payload = new
                {
                    widget = new { enabled = _config.Current.Widgets.Enabled, activeCount = installed.Count(x => x.Surface == MagicSurface.Widget && x.Enabled), maxEnabled = MagicWidgetService.MaxEnabledWidgets },
                    topbar = new { enabled = _config.Current.TopBar.Enabled, activeCount = installed.Count(x => x.Surface == MagicSurface.TopBar && x.Enabled), maxEnabled = MagicWidgetService.MaxEnabledTopBarItems },
                    dock = new { enabled = _config.Current.Dock.Enabled, activeCount = installed.Count(x => x.Surface == MagicSurface.Dock && x.Enabled), maxEnabled = MagicWidgetService.MaxEnabledDockItems }
                };
                await WriteHttpResponseAsync(stream, 200, "OK", JsonSerializer.Serialize(payload, JsonOptions), reqCts.Token).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/api/v1/magic/items", StringComparison.OrdinalIgnoreCase))
            {
                var items = _magic.Installed.Select(e => new
                {
                    widgetId = e.WidgetId.ToString("N"),
                    title = e.Title,
                    subtitle = e.Subtitle,
                    surface = e.Surface.ToString().ToLowerInvariant(),
                    topBarSlot = e.TopBarSlot.ToString(),
                    order = e.Order,
                    size = e.Size.ToPresetString(),
                    icon = e.Icon,
                    accentColor = e.AccentColor,
                    enabled = e.Enabled,
                    health = e.Health.ToString().ToLowerInvariant(),
                    updatedUtc = e.UpdatedUtc
                }).ToList();
                await WriteHttpResponseAsync(stream, 200, "OK", JsonSerializer.Serialize(new { items }, JsonOptions), reqCts.Token).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/api/v1/magic/items", StringComparison.OrdinalIgnoreCase))
            {
                await HandleCreateMagicItemAsync(stream, req.BodyUtf8, reqCts.Token).ConfigureAwait(false);
                return;
            }

            // Routes with /api/v1/magic/items/{id}[/toggle|/state]
            const string itemsPrefix = "/api/v1/magic/items/";
            if (path.StartsWith(itemsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string rest = path[itemsPrefix.Length..].TrimEnd('/');
                var segs = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segs.Length >= 1 && Guid.TryParse(segs[0], out Guid widgetId))
                {
                    if (segs.Length == 1 && method == "DELETE")
                    {
                        var delRes = await _magic.ChangeAsync(new MagicChangeRequest(widgetId, MagicEdit.Delete), reqCts.Token).ConfigureAwait(false);
                        int code = delRes.Outcome == MagicOutcome.Ok ? 200 : delRes.Outcome == MagicOutcome.NotFound ? 404 : 400;
                        await WriteHttpResponseAsync(stream, code, StatusText(code),
                            JsonSerializer.Serialize(new { ok = delRes.Outcome == MagicOutcome.Ok, outcome = delRes.Outcome.ToString(), error = delRes.ErrorMessage }, JsonOptions),
                            reqCts.Token).ConfigureAwait(false);
                        return;
                    }

                    if (segs.Length == 2 && segs[1].Equals("toggle", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        var existing = _magic.Installed.FirstOrDefault(x => x.WidgetId == widgetId);
                        if (existing is null)
                        {
                            await WriteHttpResponseAsync(stream, 404, "Not Found", """{"error":"not_found"}""", reqCts.Token).ConfigureAwait(false);
                            return;
                        }

                        bool targetEnabled = !existing.Enabled;
                        if (!string.IsNullOrWhiteSpace(req.BodyUtf8))
                        {
                            try
                            {
                                using var doc = JsonDocument.Parse(req.BodyUtf8);
                                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                                    doc.RootElement.TryGetProperty("enabled", out var enEl) &&
                                    (enEl.ValueKind == JsonValueKind.True || enEl.ValueKind == JsonValueKind.False))
                                {
                                    targetEnabled = enEl.GetBoolean();
                                }
                            }
                            catch { }
                        }

                        var togRes = await _magic.ChangeAsync(
                            new MagicChangeRequest(widgetId, targetEnabled ? MagicEdit.Show : MagicEdit.Hide),
                            reqCts.Token).ConfigureAwait(false);
                        int code = togRes.Outcome == MagicOutcome.Ok ? 200 : togRes.Outcome == MagicOutcome.LimitReached ? 409 : 400;
                        await WriteHttpResponseAsync(stream, code, StatusText(code),
                            JsonSerializer.Serialize(new { ok = togRes.Outcome == MagicOutcome.Ok, enabled = togRes.Value?.Enabled ?? targetEnabled, error = togRes.ErrorMessage }, JsonOptions),
                            reqCts.Token).ConfigureAwait(false);
                        return;
                    }

                    if (segs.Length == 2 && segs[1].Equals("state", StringComparison.OrdinalIgnoreCase) && method == "POST")
                    {
                        if (!TryConsumeStateRateSlot(widgetId))
                        {
                            await WriteHttpResponseAsync(stream, 429, "Too Many Requests", """{"error":"rate_limit_exceeded"}""", reqCts.Token).ConfigureAwait(false);
                            return;
                        }
                        await HandlePushStateAsync(stream, widgetId, req.BodyUtf8, reqCts.Token).ConfigureAwait(false);
                        return;
                    }
                }
            }

            await WriteHttpResponseAsync(stream, 404, "Not Found", """{"error":"not_found"}""", reqCts.Token).ConfigureAwait(false);
        }
    }

    private async Task HandleCreateMagicItemAsync(NetworkStream stream, string bodyUtf8, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(bodyUtf8))
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", """{"error":"empty_body"}""", ct).ConfigureAwait(false);
            return;
        }

        string? manifestJson = null;
        MagicSurface? surface = null;
        MagicTopBarSlot? topBarSlot = null;
        string? localAssetPath = null;
        MagicDockFrameStyle frameStyle = MagicDockFrameStyle.Squircle;
        bool requestCommit = false;

        try
        {
            using var doc = JsonDocument.Parse(bodyUtf8);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteHttpResponseAsync(stream, 400, "Bad Request", """{"error":"body_must_be_object"}""", ct).ConfigureAwait(false);
                return;
            }

            if (root.TryGetProperty("manifest", out var manEl))
            {
                manifestJson = manEl.ValueKind == JsonValueKind.String ? manEl.GetString() : manEl.GetRawText();
            }
            else if (root.TryGetProperty("schemaVersion", out _))
            {
                manifestJson = bodyUtf8;
            }

            if (root.TryGetProperty("surface", out var surfEl) && surfEl.ValueKind == JsonValueKind.String)
            {
                if (Enum.TryParse<MagicSurface>(surfEl.GetString(), ignoreCase: true, out var parsedSurf))
                    surface = parsedSurf;
            }
            if (root.TryGetProperty("topBarSlot", out var slotEl) && slotEl.ValueKind == JsonValueKind.String)
            {
                if (Enum.TryParse<MagicTopBarSlot>(slotEl.GetString(), ignoreCase: true, out var parsedSlot))
                    topBarSlot = parsedSlot;
            }
            if (root.TryGetProperty("localAssetPath", out var assetEl) && assetEl.ValueKind == JsonValueKind.String)
                localAssetPath = assetEl.GetString();
            if (root.TryGetProperty("dockFrameStyle", out var dfEl) && dfEl.ValueKind == JsonValueKind.String &&
                Enum.TryParse<MagicDockFrameStyle>(dfEl.GetString(), ignoreCase: true, out var parsedFrame))
                frameStyle = parsedFrame;
            if (root.TryGetProperty("commit", out var cEl) && cEl.ValueKind == JsonValueKind.True)
                requestCommit = true;
        }
        catch (Exception ex)
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request",
                JsonSerializer.Serialize(new { error = "invalid_json", detail = ex.Message }, JsonOptions), ct).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", """{"error":"missing_manifest"}""", ct).ConfigureAwait(false);
            return;
        }

        var draftRes = await _magic.StageManifestDraftAsync(manifestJson, surface, topBarSlot, localAssetPath, frameStyle, ct).ConfigureAwait(false);
        if (draftRes.Outcome != MagicOutcome.Ok || draftRes.Value is null)
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request",
                JsonSerializer.Serialize(new { ok = false, outcome = draftRes.Outcome.ToString(), error = draftRes.ErrorMessage, issues = draftRes.Issues }, JsonOptions),
                ct).ConfigureAwait(false);
            return;
        }

        var draft = draftRes.Value;
        bool hasSensitivePermissions =
            (!draft.Permissions.LoopbackGrants.IsDefaultOrEmpty && draft.Permissions.LoopbackGrants.Length > 0) ||
            draft.Permissions.Capabilities.Any(c =>
                c.Equals("network", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("loopback", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("openHttps", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("clipboardWrite", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("mediaControl", StringComparison.OrdinalIgnoreCase));

        // Security rule (#235): items declaring permissions ONLY create pending draft, NEVER silently install!
        if (hasSensitivePermissions || !requestCommit)
        {
            string body = JsonSerializer.Serialize(new
            {
                ok = true,
                status = "pending_approval",
                requiresConfirmation = hasSensitivePermissions,
                ticket = draft.Ticket.ToString("N"),
                widgetId = draft.WidgetId.ToString("N"),
                title = draft.Title,
                surface = draft.Surface.ToString().ToLowerInvariant(),
                permissions = new
                {
                    capabilities = draft.Permissions.Capabilities,
                    approvedUrls = draft.Permissions.ApprovedUrls.Select(u => u.AbsoluteUri).ToArray(),
                    loopbackGrants = draft.Permissions.LoopbackGrants.IsDefault ? Array.Empty<MagicLoopbackGrant>() : draft.Permissions.LoopbackGrants.ToArray()
                }
            }, JsonOptions);
            await WriteHttpResponseAsync(stream, 202, "Accepted", body, ct).ConfigureAwait(false);
            return;
        }

        var commitRes = await _magic.CommitAsync(new MagicCommitRequest(draft.Ticket, EnableWidgetsIfDisabled: true, ApproveLoopbackGrants: false), ct).ConfigureAwait(false);
        if (commitRes.Outcome != MagicOutcome.Ok || commitRes.Value is null)
        {
            int code = commitRes.Outcome == MagicOutcome.LimitReached ? 409 : 400;
            await WriteHttpResponseAsync(stream, code, StatusText(code),
                JsonSerializer.Serialize(new { ok = false, outcome = commitRes.Outcome.ToString(), error = commitRes.ErrorMessage }, JsonOptions),
                ct).ConfigureAwait(false);
            return;
        }

        await WriteHttpResponseAsync(stream, 201, "Created",
            JsonSerializer.Serialize(new { ok = true, status = "installed", widgetId = commitRes.Value.WidgetId.ToString("N"), title = commitRes.Value.Title }, JsonOptions),
            ct).ConfigureAwait(false);
    }

    private async Task HandlePushStateAsync(NetworkStream stream, Guid widgetId, string bodyUtf8, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(bodyUtf8))
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", """{"error":"empty_body"}""", ct).ConfigureAwait(false);
            return;
        }

        var updates = new Dictionary<string, object?>(StringComparer.Ordinal);
        bool persist = false;
        try
        {
            using var doc = JsonDocument.Parse(bodyUtf8);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                await WriteHttpResponseAsync(stream, 400, "Bad Request", """{"error":"body_must_be_object"}""", ct).ConfigureAwait(false);
                return;
            }

            if (doc.RootElement.TryGetProperty("persist", out var pEl) && pEl.ValueKind == JsonValueKind.True)
                persist = true;

            bool hasValuesWrapper = doc.RootElement.TryGetProperty("values", out var vEl) && vEl.ValueKind == JsonValueKind.Object;
            JsonElement sourceObj = hasValuesWrapper ? vEl : doc.RootElement;

            foreach (var prop in sourceObj.EnumerateObject())
            {
                if (!hasValuesWrapper && prop.Name == "persist") continue;
                switch (prop.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        updates[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        break;
                    case JsonValueKind.Number when prop.Value.TryGetDouble(out double d) && double.IsFinite(d):
                        updates[prop.Name] = d;
                        break;
                    case JsonValueKind.True:
                        updates[prop.Name] = true;
                        break;
                    case JsonValueKind.False:
                        updates[prop.Name] = false;
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request",
                JsonSerializer.Serialize(new { error = "invalid_json", detail = ex.Message }, JsonOptions), ct).ConfigureAwait(false);
            return;
        }

        if (updates.Count == 0)
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", """{"error":"no_scalar_updates"}""", ct).ConfigureAwait(false);
            return;
        }

        var res = _magic.PushExternalState(widgetId, updates, persist);
        int code = res.Outcome == MagicOutcome.Ok ? 200 : res.Outcome == MagicOutcome.NotFound ? 404 : 400;
        await WriteHttpResponseAsync(stream, code, StatusText(code),
            JsonSerializer.Serialize(new { ok = res.Outcome == MagicOutcome.Ok, outcome = res.Outcome.ToString(), error = res.ErrorMessage }, JsonOptions),
            ct).ConfigureAwait(false);
    }

    private bool TryConsumeStateRateSlot(Guid widgetId)
    {
        long nowMs = Environment.TickCount64;
        var bucket = _stateRateBuckets.GetOrAdd(widgetId, _ => new Queue<long>());
        lock (bucket)
        {
            while (bucket.Count > 0 && nowMs - bucket.Peek() >= 1000)
                bucket.Dequeue();
            if (bucket.Count >= StateRateLimitPerSec)
                return false;
            bucket.Enqueue(nowMs);
            return true;
        }
    }

    private bool IsAuthorized(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("authorization", out var auth)) return false;
        const string prefix = "Bearer ";
        if (!auth.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        string provided = auth[prefix.Length..].Trim();
        byte[] providedBytes = Encoding.UTF8.GetBytes(provided);

        byte[] expectedBytes;
        lock (_lock) expectedBytes = _tokenUtf8;

        if (expectedBytes.Length == 0 || providedBytes.Length != expectedBytes.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    internal static bool IsAllowedLoopbackHost(string? hostHeader, int boundPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader)) return false;
        string h = hostHeader.Trim();
        return h.Equals($"127.0.0.1:{boundPort}", StringComparison.OrdinalIgnoreCase) ||
               h.Equals($"localhost:{boundPort}", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record RawHttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        string BodyUtf8,
        bool PayloadTooLarge);

    private static async Task<RawHttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var ms = new MemoryStream(1024);
        byte[] buf = new byte[1024];
        int headerEnd = -1;

        while (ms.Length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, MaxHeaderBytes - (int)ms.Length)), ct).ConfigureAwait(false);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
            headerEnd = FindHeaderTerminator(ms.GetBuffer(), (int)ms.Length);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        string headerBlock = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
        var lines = headerBlock.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return null;

        var reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (reqParts.Length < 2) return null;

        string method = reqParts[0].ToUpperInvariant();
        string rawTarget = reqParts[1];
        int qIdx = rawTarget.IndexOf('?');
        string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string name = lines[i][..colon].Trim().ToLowerInvariant();
            string val = lines[i][(colon + 1)..].Trim();
            headers[name] = val;
        }

        int contentLength = 0;
        if (headers.TryGetValue("content-length", out var clStr))
        {
            if (!int.TryParse(clStr, out contentLength) || contentLength < 0)
                return null;
            if (contentLength > MaxBodyBytes)
                return new RawHttpRequest(method, path, headers, string.Empty, PayloadTooLarge: true);
        }

        int bodyStart = headerEnd + 4;
        int alreadyHave = (int)ms.Length - bodyStart;
        string bodyUtf8 = string.Empty;

        if (contentLength > 0)
        {
            byte[] bodyBytes = new byte[contentLength];
            int copied = Math.Min(alreadyHave, contentLength);
            if (copied > 0)
                Buffer.BlockCopy(ms.GetBuffer(), bodyStart, bodyBytes, 0, copied);

            while (copied < contentLength)
            {
                int n = await stream.ReadAsync(bodyBytes.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
                if (n <= 0) break;
                copied += n;
            }
            bodyUtf8 = Encoding.UTF8.GetString(bodyBytes, 0, copied);
        }

        return new RawHttpRequest(method, path, headers, bodyUtf8, PayloadTooLarge: false);
    }

    private static int FindHeaderTerminator(byte[] buffer, int length)
    {
        for (int i = 0; i <= length - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string jsonBody,
        CancellationToken ct)
    {
        byte[] bodyBytes = Utf8NoBom.GetBytes(jsonBody);
        string header =
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string StatusText(int code) => code switch
    {
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        413 => "Payload Too Large",
        429 => "Too Many Requests",
        503 => "Service Unavailable",
        _ => "Error"
    };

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
            string json = JsonSerializer.Serialize(new
            {
                port,
                baseUrl,
                version = ApiVersion
            }, new JsonSerializerOptions { WriteIndented = true });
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
