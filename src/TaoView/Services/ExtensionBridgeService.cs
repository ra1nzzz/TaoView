using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaoView.Controls.Motion;
using TaoView.Models;

namespace TaoView.Services;

public interface IExtensionBridgeService
{
    string PipeName { get; }
    ExtensionStatusPillSnapshot? LatestStatusPill { get; }

    event Action<ExtensionStatusPillSnapshot?>? StatusPillChanged;
    event Action<string>? DockBounceRequested;

    ShellContextSnapshot GetCurrentContext();
    IReadOnlyDictionary<string, string> BuildColdStartEnvironment(string extensionId);
    bool IsExtensionConnected(string extensionId);
    bool TrySendIntent(string extensionId, string action, IReadOnlyDictionary<string, string>? variables = null);
    void BroadcastContextChanged();
    Task RequestExtensionShutdownAsync(string extensionId, int timeoutMs = 1200);
}

/// <summary>
/// TaoView Shell Protocol (TSP v1) host bus over Windows Named Pipe (line-delimited JSON-RPC 2.0):
/// - Kernel-enforced PipeOptions.CurrentUserOnly SID isolation + constant-time 32-byte random SessionToken.
/// - 0.00% idle CPU via async WaitForConnectionAsync + bounded pooled UTF-8 framing.
/// - Single shared UTF-8 broadcast encoding + bounded per-client writer channels.
/// - Per-extension declared permissions allowlist + graceful shutdown broadcast before upgrade/uninstall.
/// </summary>
public sealed class ExtensionBridgeService : IExtensionBridgeService, IDisposable
{
    public const int ProtocolVersion = 1;
    private const int MaxConcurrentClients = 8;
    private const int MaxMessageBytes = 64 * 1024;

    private sealed class ConnectedClient : IDisposable
    {
        public required NamedPipeServerStream Pipe { get; init; }
        public required ExtensionClientWriter Writer { get; init; }
        public string? ExtensionId { get; set; }
        public HashSet<string> GrantedPermissions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public TaskCompletionSource<bool> DisconnectedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            DisconnectedTcs.TrySetResult(true);
            Writer.Dispose();
            try { Pipe.Dispose(); } catch { }
        }
    }

    private readonly IConfigService _config;
    private readonly Func<bool> _isFullscreenProvider;
    private readonly Func<string, IReadOnlyList<string>?> _extensionPermissionsResolver;
    private readonly Action _desktopRefreshAction;
    private readonly string _sessionToken;
    private readonly byte[] _sessionTokenUtf8;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, ConnectedClient> _clients = new();
    private readonly SemaphoreSlim _connectionSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly object _contextCacheLock = new();
    private readonly Task _acceptLoopTask;

    private ShellContextSnapshot? _cachedContext;
    private byte[]? _cachedContextFrame;
    private ExtensionStatusPillSnapshot? _latestStatusPill;
    private bool _disposed;

    public string PipeName { get; }
    public ExtensionStatusPillSnapshot? LatestStatusPill => _latestStatusPill;

    public event Action<ExtensionStatusPillSnapshot?>? StatusPillChanged;
    public event Action<string>? DockBounceRequested;

    public ExtensionBridgeService(
        IConfigService config,
        Func<bool> isFullscreenProvider,
        Func<string, IReadOnlyList<string>?> extensionPermissionsResolver,
        Action desktopRefreshAction,
        string? customPipeName = null)
    {
        _config = config;
        _isFullscreenProvider = isFullscreenProvider;
        _extensionPermissionsResolver = extensionPermissionsResolver;
        _desktopRefreshAction = desktopRefreshAction;
        PipeName = string.IsNullOrWhiteSpace(customPipeName)
            ? $"TaoView.ShellBridge.{Environment.ProcessId}"
            : customPipeName.Trim();

        Span<byte> tokenBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(tokenBytes);
        _sessionToken = Convert.ToHexString(tokenBytes).ToLowerInvariant();
        _sessionTokenUtf8 = Encoding.UTF8.GetBytes(_sessionToken);

        _acceptLoopTask = Task.Run(AcceptLoopAsync);
    }

    public ShellContextSnapshot GetCurrentContext()
    {
        var cfg = _config.Current;
        string theme = ThemeManager.NormalizeThemeKey(cfg.General.Theme);
        string iconStyle = TaoView.Native.IconCompositor.EffectiveStyle;
        if (string.IsNullOrWhiteSpace(iconStyle))
            iconStyle = IconRenderStyles.Normalize(cfg.General.IconStyle);
        double opacity = Math.Clamp(cfg.General.GlassOpacity, 0.25, 0.95);
        return new ShellContextSnapshot(
            ProtocolVersion: ProtocolVersion,
            AppVersion: AppVersionInfo.CurrentVersion,
            Theme: theme,
            AccentColor: "#3D7FFF",
            GlassOpacity: opacity,
            IconStyle: iconStyle,
            ReduceMotion: !TaoMotion.IsClientAreaAnimationEnabled,
            IsFullscreen: _isFullscreenProvider());
    }

    internal byte[] GetOrEncodeContextNotificationFrame()
    {
        var ctx = GetCurrentContext();
        lock (_contextCacheLock)
        {
            if (_cachedContext is not null && _cachedContextFrame is not null && _cachedContext.Equals(ctx))
                return _cachedContextFrame;

            byte[] frame = ExtensionBridgeCodec.SerializeContextChangedLine(ctx);
            _cachedContext = ctx;
            _cachedContextFrame = frame;
            return frame;
        }
    }

    public IReadOnlyDictionary<string, string> BuildColdStartEnvironment(string extensionId)
    {
        var ctx = GetCurrentContext();
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TAOVIEW_PROTOCOL_VERSION"] = ProtocolVersion.ToString(),
            ["TAOVIEW_PIPE"] = PipeName,
            ["TAOVIEW_TOKEN"] = _sessionToken,
            ["TAOVIEW_EXTENSION_ID"] = extensionId ?? string.Empty,
            ["TAOVIEW_THEME"] = ctx.Theme,
            ["TAOVIEW_ACCENT"] = ctx.AccentColor,
            ["TAOVIEW_GLASS_OPACITY"] = ctx.GlassOpacity.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
            ["TAOVIEW_ICON_STYLE"] = ctx.IconStyle,
            ["TAOVIEW_REDUCE_MOTION"] = ctx.ReduceMotion ? "1" : "0",
            ["TAOVIEW_APP_VERSION"] = ctx.AppVersion
        };
    }

    public bool IsExtensionConnected(string extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId)) return false;
        foreach (var client in _clients.Values)
        {
            if (string.Equals(client.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) &&
                client.Pipe.IsConnected)
            {
                return true;
            }
        }
        return false;
    }

    public bool TrySendIntent(string extensionId, string action, IReadOnlyDictionary<string, string>? variables = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(extensionId)) return false;

        byte[]? frame = null;
        bool sentAny = false;
        foreach (var client in _clients.Values)
        {
            if (!string.Equals(client.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) ||
                !client.Pipe.IsConnected)
            {
                continue;
            }

            frame ??= ExtensionBridgeCodec.SerializeIntentLine(action, variables);
            if (client.Writer.TryEnqueueReliable(frame))
                sentAny = true;
        }

        return sentAny;
    }

    public void BroadcastContextChanged()
    {
        if (_disposed || _clients.IsEmpty) return;

        byte[]? sharedFrame = null;
        foreach (var client in _clients.Values)
        {
            if (!string.IsNullOrWhiteSpace(client.ExtensionId) && client.Pipe.IsConnected)
            {
                sharedFrame ??= GetOrEncodeContextNotificationFrame();
                client.Writer.EnqueueContext(sharedFrame);
            }
        }
    }

    public async Task RequestExtensionShutdownAsync(string extensionId, int timeoutMs = 1200)
    {
        if (_disposed || string.IsNullOrWhiteSpace(extensionId)) return;

        List<ConnectedClient>? targets = null;
        foreach (var client in _clients.Values)
        {
            if (string.Equals(client.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) &&
                client.Pipe.IsConnected)
            {
                targets ??= new List<ConnectedClient>(2);
                targets.Add(client);
            }
        }
        if (targets is null || targets.Count == 0) return;

        byte[] shutdownFrame = ExtensionBridgeCodec.GetShutdownNotificationLine();
        foreach (var client in targets)
        {
            await client.Writer.SendShutdownAsync(shutdownFrame, _cts.Token).ConfigureAwait(false);
        }

        var waits = new Task[targets.Count];
        for (int i = 0; i < targets.Count; i++)
            waits[i] = targets[i].DisconnectedTcs.Task;

        try
        {
            await Task.WhenAll(waits)
                .WaitAsync(TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 100, 5000)))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Bounded shutdown deadline reached
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            bool slotAcquired = false;
            try
            {
                await _connectionSlots.WaitAsync(_cts.Token).ConfigureAwait(false);
                slotAcquired = true;

                pipe = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    MaxConcurrentClients,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

                var clientId = Guid.NewGuid();
                var client = new ConnectedClient
                {
                    Pipe = pipe,
                    Writer = new ExtensionClientWriter(pipe, _cts.Token)
                };
                _clients[clientId] = client;
                pipe = null; // owned by client

                _ = HandleClientAsync(clientId, client);
            }
            catch (OperationCanceledException)
            {
                if (pipe is not null) try { pipe.Dispose(); } catch { }
                if (slotAcquired) try { _connectionSlots.Release(); } catch { }
                break;
            }
            catch
            {
                if (pipe is not null) try { pipe.Dispose(); } catch { }
                if (slotAcquired) try { _connectionSlots.Release(); } catch { }
                try
                {
                    using var backoff = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
                    await backoff.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientAsync(Guid clientId, ConnectedClient client)
    {
        try
        {
            using var frameReader = new ExtensionPipeFrameReader(client.Pipe, MaxMessageBytes);
            while (!_cts.IsCancellationRequested && client.Pipe.IsConnected)
            {
                var frame = await frameReader.ReadNextFrameAsync(_cts.Token).ConfigureAwait(false);
                if (frame.Status == ExtensionFrameStatus.EndOfStream)
                    break;

                if (frame.Status == ExtensionFrameStatus.MessageTooLarge)
                {
                    await SendErrorAsync(client, null, -32600, "Message exceeds 64 KB limit").ConfigureAwait(false);
                    break;
                }

                if (!await ProcessJsonRpcFrameAsync(client, frame.Payload).ConfigureAwait(false))
                    break;
            }
        }
        catch { }
        finally
        {
            _clients.TryRemove(clientId, out _);
            client.Dispose();
            try { _connectionSlots.Release(); } catch { }
        }
    }

    private async Task<bool> ProcessJsonRpcFrameAsync(ConnectedClient client, ReadOnlyMemory<byte> utf8Frame)
    {
        JsonElement? idEl = null;
        try
        {
            using var doc = JsonDocument.Parse(utf8Frame);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return await SendErrorAsync(client, null, -32600, "Invalid Request").ConfigureAwait(false);
            }

            if (root.TryGetProperty("id"u8, out var rawId) &&
                rawId.ValueKind != JsonValueKind.Undefined &&
                rawId.ValueKind != JsonValueKind.Null)
            {
                idEl = rawId.Clone();
            }

            if (!root.TryGetProperty("method"u8, out var mEl) || mEl.ValueKind != JsonValueKind.String)
            {
                return await SendErrorAsync(client, idEl, -32600, "Missing method").ConfigureAwait(false);
            }

            root.TryGetProperty("params"u8, out var paramsEl);

            if (mEl.ValueEquals("handshake"u8))
            {
                return await HandleHandshakeAsync(client, idEl, paramsEl).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(client.ExtensionId))
            {
                return await SendErrorAsync(client, idEl, -32001, "Unauthorized: handshake required").ConfigureAwait(false);
            }

            if (mEl.ValueEquals("shell.getContext"u8))
            {
                if (idEl.HasValue)
                {
                    byte[] payload = ExtensionBridgeCodec.SerializeContextResultLine(idEl.Value, GetCurrentContext());
                    return await client.Writer.EnqueueResponseAsync(payload, _cts.Token).ConfigureAwait(false);
                }
                return true;
            }

            if (mEl.ValueEquals("shell.notifyDesktopRefresh"u8))
            {
                if (!client.GrantedPermissions.Contains(ExtensionPermissions.DesktopRefresh))
                {
                    return await SendErrorAsync(client, idEl, -32003, "Forbidden: missing desktop.refresh permission").ConfigureAwait(false);
                }
                _desktopRefreshAction();
                return await SendOkResultAsync(client, idEl).ConfigureAwait(false);
            }

            if (mEl.ValueEquals("shell.dock.bounce"u8))
            {
                if (!client.GrantedPermissions.Contains(ExtensionPermissions.DockBadge))
                {
                    return await SendErrorAsync(client, idEl, -32003, "Forbidden: missing shell.dock.badge permission").ConfigureAwait(false);
                }
                DockBounceRequested?.Invoke(client.ExtensionId!);
                return await SendOkResultAsync(client, idEl).ConfigureAwait(false);
            }

            if (mEl.ValueEquals("shell.topbar.setStatus"u8))
            {
                if (!client.GrantedPermissions.Contains(ExtensionPermissions.TopBarStatus))
                {
                    return await SendErrorAsync(client, idEl, -32003, "Forbidden: missing shell.topbar.status permission").ConfigureAwait(false);
                }
                HandleSetTopBarStatus(client.ExtensionId!, paramsEl);
                return await SendOkResultAsync(client, idEl).ConfigureAwait(false);
            }

            string method = mEl.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(method))
            {
                return await SendErrorAsync(client, idEl, -32600, "Missing method").ConfigureAwait(false);
            }
            return await SendErrorAsync(client, idEl, -32601, $"Method not found: {method}").ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return await SendErrorAsync(client, idEl, -32700, "Parse error").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return await SendErrorAsync(client, idEl, -32603, ex.Message).ConfigureAwait(false);
        }
    }

    private async Task<bool> HandleHandshakeAsync(ConnectedClient client, JsonElement? idEl, JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object)
        {
            return await SendErrorAsync(client, idEl, -32602, "Invalid handshake params").ConfigureAwait(false);
        }

        string extId = paramsEl.TryGetProperty("extensionId"u8, out var eEl) ? (eEl.GetString() ?? string.Empty).Trim() : string.Empty;
        string token = paramsEl.TryGetProperty("token"u8, out var tEl) ? (tEl.GetString() ?? string.Empty).Trim() : string.Empty;
        if (!ExtensionManagerService.IsValidExtensionId(extId) || !ConstantTimeEqualsToken(token))
        {
            return await SendErrorAsync(client, idEl, -32001, "Invalid extensionId or session token").ConfigureAwait(false);
        }

        var declared = _extensionPermissionsResolver(extId);
        if (declared is null)
        {
            return await SendErrorAsync(client, idEl, -32001, "Extension is not installed or not enabled").ConfigureAwait(false);
        }

        client.ExtensionId = extId;
        client.GrantedPermissions.Clear();
        client.GrantedPermissions.Add(ExtensionPermissions.ShellContextRead);
        foreach (string perm in declared)
        {
            if (ExtensionPermissions.IsKnown(perm))
                client.GrantedPermissions.Add(perm.Trim().ToLowerInvariant());
        }

        if (idEl.HasValue)
        {
            string[] sortedPerms = client.GrantedPermissions.ToArray();
            Array.Sort(sortedPerms, StringComparer.Ordinal);
            byte[] payload = ExtensionBridgeCodec.SerializeHandshakeResultLine(
                idEl.Value, ProtocolVersion, GetCurrentContext(), sortedPerms);
            return await client.Writer.EnqueueResponseAsync(payload, _cts.Token).ConfigureAwait(false);
        }
        return true;
    }

    private void HandleSetTopBarStatus(string extensionId, JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object) return;
        string rawText = paramsEl.TryGetProperty("text"u8, out var txtEl) ? (txtEl.GetString() ?? string.Empty).Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            _latestStatusPill = null;
            StatusPillChanged?.Invoke(null);
            return;
        }

        string text = rawText.Length > 48 ? rawText[..48] : rawText;
        double? progress = null;
        if (paramsEl.TryGetProperty("progress"u8, out var progEl) && progEl.TryGetDouble(out double p))
            progress = Math.Clamp(p, 0.0, 100.0);

        string sevRaw = paramsEl.TryGetProperty("severity"u8, out var sevEl) ? (sevEl.GetString() ?? "info").Trim().ToLowerInvariant() : "info";
        string severity = sevRaw is "warn" or "error" ? sevRaw : "info";

        int ttlMs = 6000;
        if (paramsEl.TryGetProperty("ttlMs"u8, out var ttlEl) && ttlEl.TryGetInt32(out int t))
            ttlMs = Math.Clamp(t, 1000, 30000);

        var pill = new ExtensionStatusPillSnapshot(extensionId, text, progress, severity, DateTimeOffset.UtcNow.AddMilliseconds(ttlMs));
        _latestStatusPill = pill;
        StatusPillChanged?.Invoke(pill);
    }

    private bool ConstantTimeEqualsToken(string provided)
    {
        if (provided.Length != _sessionTokenUtf8.Length) return false;
        Span<byte> buf = stackalloc byte[64];
        if (!Encoding.UTF8.TryGetBytes(provided, buf, out int written) || written != _sessionTokenUtf8.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(buf[..written], _sessionTokenUtf8);
    }

    private ValueTask<bool> SendOkResultAsync(ConnectedClient client, JsonElement? idEl)
    {
        if (!idEl.HasValue) return ValueTask.FromResult(true);
        byte[] payload = ExtensionBridgeCodec.SerializeOkResultLine(idEl.Value);
        return client.Writer.EnqueueResponseAsync(payload, _cts.Token);
    }

    private ValueTask<bool> SendErrorAsync(ConnectedClient client, JsonElement? idEl, int code, string message)
    {
        byte[] payload = ExtensionBridgeCodec.SerializeErrorLine(idEl, code, message);
        return client.Writer.EnqueueResponseAsync(payload, _cts.Token);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        foreach (var client in _clients.Values)
            client.Dispose();
        _clients.Clear();
        _cts.Dispose();
        _connectionSlots.Dispose();
    }
}
