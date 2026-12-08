using System.Collections.Concurrent;
using System.IO;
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
/// - 0.00% idle CPU via async WaitForConnectionAsync / ReadLineAsync.
/// - Per-extension declared permissions allowlist + graceful shutdown broadcast before upgrade/uninstall.
/// </summary>
public sealed class ExtensionBridgeService : IExtensionBridgeService, IDisposable
{
    public const int ProtocolVersion = 1;
    private const int MaxConcurrentClients = 8;
    private const int MaxMessageBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed class ConnectedClient : IDisposable
    {
        public required NamedPipeServerStream Pipe { get; init; }
        public required SemaphoreSlim WriteLock { get; init; }
        public string? ExtensionId { get; set; }
        public HashSet<string> GrantedPermissions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public TaskCompletionSource<bool> DisconnectedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            DisconnectedTcs.TrySetResult(true);
            try { Pipe.Dispose(); } catch { }
            WriteLock.Dispose();
        }
    }

    private readonly IConfigService _config;
    private readonly Func<bool> _isFullscreenProvider;
    private readonly Func<string, IReadOnlyList<string>?> _extensionPermissionsResolver;
    private readonly Action _desktopRefreshAction;
    private readonly string _sessionToken;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, ConnectedClient> _clients = new();
    private readonly SemaphoreSlim _connectionSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly Task _acceptLoopTask;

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
        return _clients.Values.Any(c =>
            string.Equals(c.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) &&
            c.Pipe.IsConnected);
    }

    public bool TrySendIntent(string extensionId, string action, IReadOnlyDictionary<string, string>? variables = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(extensionId)) return false;
        var targets = _clients.Values
            .Where(c => string.Equals(c.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) && c.Pipe.IsConnected)
            .ToList();
        if (targets.Count == 0) return false;

        string json = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "event.intent",
            @params = new
            {
                action = string.IsNullOrWhiteSpace(action) ? ExtensionActions.Open : action,
                variables = variables ?? new Dictionary<string, string>()
            }
        }, JsonOptions);

        foreach (var client in targets)
            _ = SendNotificationAsync(client, json);
        return true;
    }

    public void BroadcastContextChanged()
    {
        if (_disposed || _clients.IsEmpty) return;
        var ctx = GetCurrentContext();
        string json = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "event.contextChanged",
            @params = ctx
        }, JsonOptions);

        foreach (var client in _clients.Values)
        {
            if (!string.IsNullOrWhiteSpace(client.ExtensionId) && client.Pipe.IsConnected)
                _ = SendNotificationAsync(client, json);
        }
    }

    public async Task RequestExtensionShutdownAsync(string extensionId, int timeoutMs = 1200)
    {
        if (_disposed || string.IsNullOrWhiteSpace(extensionId)) return;
        var targets = _clients.Values
            .Where(c => string.Equals(c.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) && c.Pipe.IsConnected)
            .ToList();
        if (targets.Count == 0) return;

        string json = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "event.lifecycle.shutdown",
            @params = new { reason = "host-lifecycle" }
        }, JsonOptions);

        foreach (var client in targets)
            await SendNotificationAsync(client, json).ConfigureAwait(false);

        var waits = targets.Select(t => t.DisconnectedTcs.Task).ToArray();
        await Task.WhenAny(Task.WhenAll(waits), Task.Delay(Math.Clamp(timeoutMs, 100, 5000))).ConfigureAwait(false);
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
                    WriteLock = new SemaphoreSlim(1, 1)
                };
                _clients[clientId] = client;
                pipe = null; // owned by client

                _ = Task.Run(() => HandleClientAsync(clientId, client));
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
                try { await Task.Delay(150, _cts.Token).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task HandleClientAsync(Guid clientId, ConnectedClient client)
    {
        try
        {
            using var reader = new StreamReader(client.Pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            while (!_cts.IsCancellationRequested && client.Pipe.IsConnected)
            {
                string? line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (Encoding.UTF8.GetByteCount(line) > MaxMessageBytes)
                {
                    await SendErrorAsync(client, null, -32600, "Message exceeds 64 KB limit").ConfigureAwait(false);
                    break;
                }

                await ProcessJsonRpcLineAsync(client, line).ConfigureAwait(false);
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

    private async Task ProcessJsonRpcLineAsync(ConnectedClient client, string line)
    {
        JsonElement? idEl = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await SendErrorAsync(client, null, -32600, "Invalid Request").ConfigureAwait(false);
                return;
            }

            if (root.TryGetProperty("id", out var rawId) && rawId.ValueKind != JsonValueKind.Undefined && rawId.ValueKind != JsonValueKind.Null)
                idEl = rawId.Clone();

            string method = root.TryGetProperty("method", out var mEl) ? (mEl.GetString() ?? string.Empty) : string.Empty;
            if (string.IsNullOrWhiteSpace(method))
            {
                await SendErrorAsync(client, idEl, -32600, "Missing method").ConfigureAwait(false);
                return;
            }

            root.TryGetProperty("params", out var paramsEl);

            if (string.Equals(method, "handshake", StringComparison.Ordinal))
            {
                await HandleHandshakeAsync(client, idEl, paramsEl).ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(client.ExtensionId))
            {
                await SendErrorAsync(client, idEl, -32001, "Unauthorized: handshake required").ConfigureAwait(false);
                return;
            }

            switch (method)
            {
                case "shell.getContext":
                    await SendResultAsync(client, idEl, GetCurrentContext()).ConfigureAwait(false);
                    break;

                case "shell.notifyDesktopRefresh":
                    if (!client.GrantedPermissions.Contains(ExtensionPermissions.DesktopRefresh))
                    {
                        await SendErrorAsync(client, idEl, -32003, "Forbidden: missing desktop.refresh permission").ConfigureAwait(false);
                        return;
                    }
                    _desktopRefreshAction();
                    await SendResultAsync(client, idEl, new { ok = true }).ConfigureAwait(false);
                    break;

                case "shell.dock.bounce":
                    if (!client.GrantedPermissions.Contains(ExtensionPermissions.DockBadge))
                    {
                        await SendErrorAsync(client, idEl, -32003, "Forbidden: missing shell.dock.badge permission").ConfigureAwait(false);
                        return;
                    }
                    DockBounceRequested?.Invoke(client.ExtensionId!);
                    await SendResultAsync(client, idEl, new { ok = true }).ConfigureAwait(false);
                    break;

                case "shell.topbar.setStatus":
                    if (!client.GrantedPermissions.Contains(ExtensionPermissions.TopBarStatus))
                    {
                        await SendErrorAsync(client, idEl, -32003, "Forbidden: missing shell.topbar.status permission").ConfigureAwait(false);
                        return;
                    }
                    HandleSetTopBarStatus(client.ExtensionId!, paramsEl);
                    await SendResultAsync(client, idEl, new { ok = true }).ConfigureAwait(false);
                    break;

                default:
                    await SendErrorAsync(client, idEl, -32601, $"Method not found: {method}").ConfigureAwait(false);
                    break;
            }
        }
        catch (JsonException)
        {
            await SendErrorAsync(client, idEl, -32700, "Parse error").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendErrorAsync(client, idEl, -32603, ex.Message).ConfigureAwait(false);
        }
    }

    private async Task HandleHandshakeAsync(ConnectedClient client, JsonElement? idEl, JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object)
        {
            await SendErrorAsync(client, idEl, -32602, "Invalid handshake params").ConfigureAwait(false);
            return;
        }

        string extId = paramsEl.TryGetProperty("extensionId", out var eEl) ? (eEl.GetString() ?? string.Empty).Trim() : string.Empty;
        string token = paramsEl.TryGetProperty("token", out var tEl) ? (tEl.GetString() ?? string.Empty).Trim() : string.Empty;
        if (!ExtensionManagerService.IsValidExtensionId(extId) || !ConstantTimeEquals(token, _sessionToken))
        {
            await SendErrorAsync(client, idEl, -32001, "Invalid extensionId or session token").ConfigureAwait(false);
            return;
        }

        var declared = _extensionPermissionsResolver(extId);
        if (declared is null)
        {
            await SendErrorAsync(client, idEl, -32001, "Extension is not installed or not enabled").ConfigureAwait(false);
            return;
        }

        client.ExtensionId = extId;
        client.GrantedPermissions.Clear();
        client.GrantedPermissions.Add(ExtensionPermissions.ShellContextRead);
        foreach (string perm in declared)
        {
            if (ExtensionPermissions.IsKnown(perm))
                client.GrantedPermissions.Add(perm.Trim().ToLowerInvariant());
        }

        await SendResultAsync(client, idEl, new
        {
            protocolVersion = ProtocolVersion,
            context = GetCurrentContext(),
            grantedPermissions = client.GrantedPermissions.OrderBy(p => p, StringComparer.Ordinal).ToArray()
        }).ConfigureAwait(false);
    }

    private void HandleSetTopBarStatus(string extensionId, JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object) return;
        string rawText = paramsEl.TryGetProperty("text", out var txtEl) ? (txtEl.GetString() ?? string.Empty).Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            _latestStatusPill = null;
            StatusPillChanged?.Invoke(null);
            return;
        }

        string text = rawText.Length > 48 ? rawText[..48] : rawText;
        double? progress = null;
        if (paramsEl.TryGetProperty("progress", out var progEl) && progEl.TryGetDouble(out double p))
            progress = Math.Clamp(p, 0.0, 100.0);

        string sevRaw = paramsEl.TryGetProperty("severity", out var sevEl) ? (sevEl.GetString() ?? "info").Trim().ToLowerInvariant() : "info";
        string severity = sevRaw is "warn" or "error" ? sevRaw : "info";

        int ttlMs = 6000;
        if (paramsEl.TryGetProperty("ttlMs", out var ttlEl) && ttlEl.TryGetInt32(out int t))
            ttlMs = Math.Clamp(t, 1000, 30000);

        var pill = new ExtensionStatusPillSnapshot(extensionId, text, progress, severity, DateTimeOffset.UtcNow.AddMilliseconds(ttlMs));
        _latestStatusPill = pill;
        StatusPillChanged?.Invoke(pill);
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static Task SendResultAsync(ConnectedClient client, JsonElement? idEl, object result)
    {
        if (!idEl.HasValue) return Task.CompletedTask;
        string json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idEl.Value, result }, JsonOptions);
        return SendNotificationAsync(client, json);
    }

    private static Task SendErrorAsync(ConnectedClient client, JsonElement? idEl, int code, string message)
    {
        object payload = idEl.HasValue
            ? new { jsonrpc = "2.0", id = idEl.Value, error = new { code, message } }
            : new { jsonrpc = "2.0", error = new { code, message } };
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        return SendNotificationAsync(client, json);
    }

    private static async Task SendNotificationAsync(ConnectedClient client, string jsonLine)
    {
        if (!client.Pipe.IsConnected) return;
        byte[] bytes = Encoding.UTF8.GetBytes(jsonLine + "\n");
        await client.WriteLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (client.Pipe.IsConnected)
            {
                await client.Pipe.WriteAsync(bytes).ConfigureAwait(false);
                await client.Pipe.FlushAsync().ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            client.WriteLock.Release();
        }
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
