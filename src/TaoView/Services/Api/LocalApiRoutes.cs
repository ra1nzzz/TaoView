using System.Buffers.Text;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services.Api;

/// <summary>
/// Route handlers and revision-cached serialization for LocalApiService endpoints.
/// </summary>
internal sealed class LocalApiRoutes
{
    private readonly IConfigService _config;
    private readonly IMagicWidgetService _magic;
    private readonly Func<Guid, bool> _tryConsumeStateRateSlot;
    private readonly object _cacheLock = new();

    private ImmutableArray<MagicEntry> _cachedItemsSource;
    private byte[]? _cachedItemsResponse;

    private ImmutableArray<MagicEntry> _cachedSurfacesSource;
    private bool _cachedWidgetEnabled;
    private bool _cachedTopBarEnabled;
    private bool _cachedDockEnabled;
    private byte[]? _cachedSurfacesResponse;

    public LocalApiRoutes(
        IConfigService config,
        IMagicWidgetService magic,
        Func<Guid, bool> tryConsumeStateRateSlot)
    {
        _config = config;
        _magic = magic;
        _tryConsumeStateRateSlot = tryConsumeStateRateSlot;
    }

    private enum ResolvedRouteKind : byte
    {
        NotFound = 0,
        GetSurfaces = 1,
        GetMagicItems = 2,
        CreateMagicItem = 3,
        DeleteMagicItem = 4,
        ToggleMagicItem = 5,
        PushMagicState = 6
    }

    private static ResolvedRouteKind ResolveRoute(ParsedLocalHttpRequest req, out Guid widgetId)
    {
        widgetId = Guid.Empty;
        ReadOnlySpan<byte> path = req.PathUtf8;

        if (req.Method == LocalHttpMethod.Get &&
            LocalHttpParser.AsciiEqualsIgnoreCase(path, "/api/v1/surfaces"u8))
        {
            return ResolvedRouteKind.GetSurfaces;
        }

        if (req.Method == LocalHttpMethod.Get &&
            LocalHttpParser.AsciiEqualsIgnoreCase(path, "/api/v1/magic/items"u8))
        {
            return ResolvedRouteKind.GetMagicItems;
        }

        if (req.Method == LocalHttpMethod.Post &&
            LocalHttpParser.AsciiEqualsIgnoreCase(path, "/api/v1/magic/items"u8))
        {
            return ResolvedRouteKind.CreateMagicItem;
        }

        ReadOnlySpan<byte> itemsPrefix = "/api/v1/magic/items/"u8;
        if (LocalHttpParser.AsciiStartsWithIgnoreCase(path, itemsPrefix) &&
            TryParseItemRoute(path[itemsPrefix.Length..], out widgetId, out ItemSubRoute subRoute))
        {
            if (subRoute == ItemSubRoute.Root && req.Method == LocalHttpMethod.Delete)
                return ResolvedRouteKind.DeleteMagicItem;
            if (subRoute == ItemSubRoute.Toggle && req.Method == LocalHttpMethod.Post)
                return ResolvedRouteKind.ToggleMagicItem;
            if (subRoute == ItemSubRoute.State && req.Method == LocalHttpMethod.Post)
                return ResolvedRouteKind.PushMagicState;
        }

        return ResolvedRouteKind.NotFound;
    }

    public async Task DispatchAuthorizedAsync(
        Stream stream,
        ParsedLocalHttpRequest req,
        CancellationToken ct)
    {
        switch (ResolveRoute(req, out Guid widgetId))
        {
            case ResolvedRouteKind.GetSurfaces:
            {
                byte[] response = GetOrBuildSurfacesResponse();
                await LocalHttpResponseWriter.WritePrebuiltAsync(stream, response, ct).ConfigureAwait(false);
                return;
            }
            case ResolvedRouteKind.GetMagicItems:
            {
                byte[] response = GetOrBuildMagicItemsResponse(_magic.Installed);
                await LocalHttpResponseWriter.WritePrebuiltAsync(stream, response, ct).ConfigureAwait(false);
                return;
            }
            case ResolvedRouteKind.CreateMagicItem:
                await HandleCreateMagicItemAsync(stream, req.BodyUtf8, ct).ConfigureAwait(false);
                return;
            case ResolvedRouteKind.DeleteMagicItem:
                await HandleDeleteItemAsync(stream, widgetId, ct).ConfigureAwait(false);
                return;
            case ResolvedRouteKind.ToggleMagicItem:
                await HandleToggleItemAsync(stream, widgetId, req.BodyUtf8, ct).ConfigureAwait(false);
                return;
            case ResolvedRouteKind.PushMagicState:
                if (!_tryConsumeStateRateSlot(widgetId))
                {
                    await LocalHttpResponseWriter.WritePrebuiltAsync(
                        stream, LocalHttpResponseWriter.Response429RateLimit, ct).ConfigureAwait(false);
                    return;
                }
                await HandlePushStateAsync(stream, widgetId, req.BodyUtf8, ct).ConfigureAwait(false);
                return;
            default:
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response404NotFound, ct).ConfigureAwait(false);
                return;
        }
    }

    internal byte[] GetOrBuildSurfacesResponse()
    {
        var cfg = _config.Current;
        bool wEn = cfg.Widgets.Enabled;
        bool tEn = cfg.TopBar.Enabled;
        bool dEn = cfg.Dock.Enabled;
        var installed = _magic.Installed;

        lock (_cacheLock)
        {
            if (_cachedSurfacesResponse is not null &&
                _cachedSurfacesSource == installed &&
                _cachedWidgetEnabled == wEn &&
                _cachedTopBarEnabled == tEn &&
                _cachedDockEnabled == dEn)
            {
                return _cachedSurfacesResponse;
            }
        }

        int widgetActive = 0, topBarActive = 0, dockActive = 0;
        for (int i = 0; i < installed.Length; i++)
        {
            var e = installed[i];
            if (!e.Enabled) continue;
            if (e.Surface == MagicSurface.Widget) widgetActive++;
            else if (e.Surface == MagicSurface.TopBar) topBarActive++;
            else if (e.Surface == MagicSurface.Dock) dockActive++;
        }

        var dto = new LocalApiSurfacesResponseDto(
            Widget: new LocalApiSurfaceStatDto(wEn, widgetActive, MagicWidgetService.MaxEnabledWidgets),
            Topbar: new LocalApiSurfaceStatDto(tEn, topBarActive, MagicWidgetService.MaxEnabledTopBarItems),
            Dock: new LocalApiSurfaceStatDto(dEn, dockActive, MagicWidgetService.MaxEnabledDockItems));

        byte[] encoded = LocalHttpResponseWriter.BuildFramedJsonResponse(
            200, dto, LocalApiJsonContext.Relaxed.LocalApiSurfacesResponseDto);

        lock (_cacheLock)
        {
            _cachedSurfacesSource = installed;
            _cachedWidgetEnabled = wEn;
            _cachedTopBarEnabled = tEn;
            _cachedDockEnabled = dEn;
            _cachedSurfacesResponse = encoded;
        }
        return encoded;
    }

    internal byte[] GetOrBuildMagicItemsResponse(ImmutableArray<MagicEntry> installed)
    {
        lock (_cacheLock)
        {
            if (_cachedItemsResponse is not null && _cachedItemsSource == installed)
                return _cachedItemsResponse;
        }

        var items = new List<LocalApiMagicItemDto>(installed.Length);
        for (int i = 0; i < installed.Length; i++)
        {
            var e = installed[i];
            items.Add(new LocalApiMagicItemDto(
                WidgetId: e.WidgetId.ToString("N"),
                Title: e.Title,
                Subtitle: e.Subtitle,
                Surface: SurfaceLower(e.Surface),
                TopBarSlot: e.TopBarSlot.ToString(),
                Order: e.Order,
                Size: e.Size.ToPresetString(),
                Icon: e.Icon,
                AccentColor: e.AccentColor,
                Enabled: e.Enabled,
                Health: HealthLower(e.Health),
                UpdatedUtc: e.UpdatedUtc));
        }

        byte[] encoded = LocalHttpResponseWriter.BuildFramedJsonResponse(
            200,
            new LocalApiMagicItemsResponseDto(items),
            LocalApiJsonContext.Relaxed.LocalApiMagicItemsResponseDto);

        lock (_cacheLock)
        {
            _cachedItemsSource = installed;
            _cachedItemsResponse = encoded;
        }
        return encoded;
    }

    private async Task HandleDeleteItemAsync(Stream stream, Guid widgetId, CancellationToken ct)
    {
        var delRes = await _magic.ChangeAsync(new MagicChangeRequest(widgetId, MagicEdit.Delete), ct).ConfigureAwait(false);
        int code = delRes.Outcome == MagicOutcome.Ok ? 200 : delRes.Outcome == MagicOutcome.NotFound ? 404 : 400;
        var dto = new LocalApiOutcomeDto(delRes.Outcome == MagicOutcome.Ok, delRes.Outcome.ToString(), delRes.ErrorMessage);
        await LocalHttpResponseWriter.WriteJsonAsync(
            stream, code, dto, LocalApiJsonContext.Relaxed.LocalApiOutcomeDto, ct).ConfigureAwait(false);
    }

    private async Task HandleToggleItemAsync(Stream stream, Guid widgetId, ReadOnlyMemory<byte> bodyUtf8, CancellationToken ct)
    {
        MagicEntry? existing = null;
        var installed = _magic.Installed;
        for (int i = 0; i < installed.Length; i++)
        {
            if (installed[i].WidgetId == widgetId)
            {
                existing = installed[i];
                break;
            }
        }
        if (existing is null)
        {
            await LocalHttpResponseWriter.WritePrebuiltAsync(
                stream, LocalHttpResponseWriter.Response404NotFound, ct).ConfigureAwait(false);
            return;
        }

        bool targetEnabled = !existing.Enabled;
        if (!bodyUtf8.IsEmpty && !IsWhitespaceOnly(bodyUtf8.Span))
        {
            try
            {
                using var doc = JsonDocument.Parse(bodyUtf8);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("enabled"u8, out var enEl) &&
                    (enEl.ValueKind == JsonValueKind.True || enEl.ValueKind == JsonValueKind.False))
                {
                    targetEnabled = enEl.GetBoolean();
                }
            }
            catch { }
        }

        var togRes = await _magic.ChangeAsync(
            new MagicChangeRequest(widgetId, targetEnabled ? MagicEdit.Show : MagicEdit.Hide),
            ct).ConfigureAwait(false);
        int code = togRes.Outcome == MagicOutcome.Ok ? 200 : togRes.Outcome == MagicOutcome.LimitReached ? 409 : 400;
        var dto = new LocalApiToggleOutcomeDto(
            togRes.Outcome == MagicOutcome.Ok,
            togRes.Value?.Enabled ?? targetEnabled,
            togRes.ErrorMessage);
        await LocalHttpResponseWriter.WriteJsonAsync(
            stream, code, dto, LocalApiJsonContext.Relaxed.LocalApiToggleOutcomeDto, ct).ConfigureAwait(false);
    }

    private async Task HandleCreateMagicItemAsync(Stream stream, ReadOnlyMemory<byte> bodyUtf8, CancellationToken ct)
    {
        if (bodyUtf8.IsEmpty || IsWhitespaceOnly(bodyUtf8.Span))
        {
            await LocalHttpResponseWriter.WritePrebuiltAsync(
                stream, LocalHttpResponseWriter.Response400EmptyBody, ct).ConfigureAwait(false);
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
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response400BodyMustBeObject, ct).ConfigureAwait(false);
                return;
            }

            if (root.TryGetProperty("manifest"u8, out var manEl))
            {
                manifestJson = manEl.ValueKind == JsonValueKind.String ? manEl.GetString() : manEl.GetRawText();
            }
            else if (root.TryGetProperty("schemaVersion"u8, out _))
            {
                manifestJson = Encoding.UTF8.GetString(bodyUtf8.Span);
            }

            if (root.TryGetProperty("surface"u8, out var surfEl) && surfEl.ValueKind == JsonValueKind.String &&
                Enum.TryParse<MagicSurface>(surfEl.GetString(), ignoreCase: true, out var parsedSurf))
            {
                surface = parsedSurf;
            }
            if (root.TryGetProperty("topBarSlot"u8, out var slotEl) && slotEl.ValueKind == JsonValueKind.String &&
                Enum.TryParse<MagicTopBarSlot>(slotEl.GetString(), ignoreCase: true, out var parsedSlot))
            {
                topBarSlot = parsedSlot;
            }
            if (root.TryGetProperty("localAssetPath"u8, out var assetEl) && assetEl.ValueKind == JsonValueKind.String)
                localAssetPath = assetEl.GetString();
            if (root.TryGetProperty("dockFrameStyle"u8, out var dfEl) && dfEl.ValueKind == JsonValueKind.String &&
                Enum.TryParse<MagicDockFrameStyle>(dfEl.GetString(), ignoreCase: true, out var parsedFrame))
            {
                frameStyle = parsedFrame;
            }
            if (root.TryGetProperty("commit"u8, out var cEl) && cEl.ValueKind == JsonValueKind.True)
                requestCommit = true;
        }
        catch (Exception ex)
        {
            await LocalHttpResponseWriter.WriteJsonAsync(
                stream, 400, new LocalApiErrorDetailDto("invalid_json", ex.Message),
                LocalApiJsonContext.Relaxed.LocalApiErrorDetailDto, ct).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            await LocalHttpResponseWriter.WritePrebuiltAsync(
                stream, LocalHttpResponseWriter.Response400MissingManifest, ct).ConfigureAwait(false);
            return;
        }

        var draftRes = await _magic.StageManifestDraftAsync(manifestJson, surface, topBarSlot, localAssetPath, frameStyle, ct).ConfigureAwait(false);
        if (draftRes.Outcome != MagicOutcome.Ok || draftRes.Value is null)
        {
            await LocalHttpResponseWriter.WriteJsonAsync(
                stream, 400,
                new LocalApiDraftErrorDto(false, draftRes.Outcome.ToString(), draftRes.ErrorMessage, draftRes.Issues),
                LocalApiJsonContext.Relaxed.LocalApiDraftErrorDto, ct).ConfigureAwait(false);
            return;
        }

        var draft = draftRes.Value;
        bool hasSensitivePermissions =
            (!draft.Permissions.LoopbackGrants.IsDefaultOrEmpty && draft.Permissions.LoopbackGrants.Length > 0) ||
            HasSensitiveCapability(draft.Permissions.Capabilities);

        if (hasSensitivePermissions || !requestCommit)
        {
            string[] approvedUrls = new string[draft.Permissions.ApprovedUrls.Length];
            for (int i = 0; i < approvedUrls.Length; i++)
                approvedUrls[i] = draft.Permissions.ApprovedUrls[i].AbsoluteUri;

            var dto = new LocalApiPendingApprovalDto(
                Ok: true,
                Status: "pending_approval",
                RequiresConfirmation: hasSensitivePermissions,
                Ticket: draft.Ticket.ToString("N"),
                WidgetId: draft.WidgetId.ToString("N"),
                Title: draft.Title,
                Surface: SurfaceLower(draft.Surface),
                Permissions: new LocalApiPermissionsDto(
                    draft.Permissions.Capabilities,
                    approvedUrls,
                    draft.Permissions.LoopbackGrants.IsDefault ? Array.Empty<MagicLoopbackGrant>() : draft.Permissions.LoopbackGrants.ToArray()));

            await LocalHttpResponseWriter.WriteJsonAsync(
                stream, 202, dto, LocalApiJsonContext.Relaxed.LocalApiPendingApprovalDto, ct).ConfigureAwait(false);
            return;
        }

        var commitRes = await _magic.CommitAsync(
            new MagicCommitRequest(draft.Ticket, EnableWidgetsIfDisabled: true, ApproveLoopbackGrants: false), ct).ConfigureAwait(false);
        if (commitRes.Outcome != MagicOutcome.Ok || commitRes.Value is null)
        {
            int code = commitRes.Outcome == MagicOutcome.LimitReached ? 409 : 400;
            await LocalHttpResponseWriter.WriteJsonAsync(
                stream, code,
                new LocalApiOutcomeDto(false, commitRes.Outcome.ToString(), commitRes.ErrorMessage),
                LocalApiJsonContext.Relaxed.LocalApiOutcomeDto, ct).ConfigureAwait(false);
            return;
        }

        await LocalHttpResponseWriter.WriteJsonAsync(
            stream, 201,
            new LocalApiInstalledDto(true, "installed", commitRes.Value.WidgetId.ToString("N"), commitRes.Value.Title),
            LocalApiJsonContext.Relaxed.LocalApiInstalledDto, ct).ConfigureAwait(false);
    }

    private async Task HandlePushStateAsync(Stream stream, Guid widgetId, ReadOnlyMemory<byte> bodyUtf8, CancellationToken ct)
    {
        if (bodyUtf8.IsEmpty || IsWhitespaceOnly(bodyUtf8.Span))
        {
            await LocalHttpResponseWriter.WritePrebuiltAsync(
                stream, LocalHttpResponseWriter.Response400EmptyBody, ct).ConfigureAwait(false);
            return;
        }

        var updates = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!LocalHttpParser.TryParseStateUpdatesUtf8(bodyUtf8.Span, updates, out bool persist, out bool notObject, out string? errorDetail))
        {
            if (notObject)
            {
                await LocalHttpResponseWriter.WritePrebuiltAsync(
                    stream, LocalHttpResponseWriter.Response400BodyMustBeObject, ct).ConfigureAwait(false);
                return;
            }
            await LocalHttpResponseWriter.WriteJsonAsync(
                stream, 400, new LocalApiErrorDetailDto("invalid_json", errorDetail ?? "invalid json"),
                LocalApiJsonContext.Relaxed.LocalApiErrorDetailDto, ct).ConfigureAwait(false);
            return;
        }

        if (updates.Count == 0)
        {
            await LocalHttpResponseWriter.WritePrebuiltAsync(
                stream, LocalHttpResponseWriter.Response400NoScalarUpdates, ct).ConfigureAwait(false);
            return;
        }

        var res = _magic.PushExternalState(widgetId, updates, persist);
        int code = res.Outcome == MagicOutcome.Ok ? 200 : res.Outcome == MagicOutcome.NotFound ? 404 : 400;
        await LocalHttpResponseWriter.WriteJsonAsync(
            stream, code,
            new LocalApiOutcomeDto(res.Outcome == MagicOutcome.Ok, res.Outcome.ToString(), res.ErrorMessage),
            LocalApiJsonContext.Relaxed.LocalApiOutcomeDto, ct).ConfigureAwait(false);
    }

    private enum ItemSubRoute : byte
    {
        Root = 0,
        Toggle = 1,
        State = 2
    }

    private static bool TryParseItemRoute(ReadOnlySpan<byte> rest, out Guid widgetId, out ItemSubRoute subRoute)
    {
        widgetId = Guid.Empty;
        subRoute = ItemSubRoute.Root;

        while (rest.Length > 0 && rest[^1] == (byte)'/')
            rest = rest[..^1];
        if (rest.IsEmpty) return false;

        int slash = rest.IndexOf((byte)'/');
        ReadOnlySpan<byte> idSpan = slash >= 0 ? rest[..slash] : rest;
        if (!TryParseGuidUtf8(idSpan, out widgetId))
            return false;

        if (slash < 0)
        {
            subRoute = ItemSubRoute.Root;
            return true;
        }

        ReadOnlySpan<byte> tail = rest[(slash + 1)..];
        if (tail.IndexOf((byte)'/') >= 0) return false;

        if (LocalHttpParser.AsciiEqualsIgnoreCase(tail, "toggle"u8))
        {
            subRoute = ItemSubRoute.Toggle;
            return true;
        }
        if (LocalHttpParser.AsciiEqualsIgnoreCase(tail, "state"u8))
        {
            subRoute = ItemSubRoute.State;
            return true;
        }
        return false;
    }

    private static bool TryParseGuidUtf8(ReadOnlySpan<byte> span, out Guid guid)
    {
        if (Utf8Parser.TryParse(span, out guid, out int consumed, 'N') && consumed == span.Length)
            return true;
        if (Utf8Parser.TryParse(span, out guid, out consumed, 'D') && consumed == span.Length)
            return true;
        return false;
    }

    private static bool HasSensitiveCapability(ImmutableArray<string> caps)
    {
        if (caps.IsDefaultOrEmpty) return false;
        for (int i = 0; i < caps.Length; i++)
        {
            string c = caps[i];
            if (c.Equals("network", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("loopback", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("openHttps", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("clipboardWrite", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("mediaControl", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            byte b = span[i];
            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
                return false;
        }
        return true;
    }

    private static string SurfaceLower(MagicSurface s) => s switch
    {
        MagicSurface.Widget => "widget",
        MagicSurface.TopBar => "topbar",
        MagicSurface.Dock => "dock",
        _ => s.ToString().ToLowerInvariant()
    };

    private static string HealthLower(MagicHealth h) => h switch
    {
        MagicHealth.Healthy => "healthy",
        MagicHealth.Degraded => "degraded",
        MagicHealth.Tripped => "tripped",
        _ => h.ToString().ToLowerInvariant()
    };
}
