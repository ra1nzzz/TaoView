using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Zero-dependency strict magic-widget-v1 validator &amp; compiler:
/// - Utf8JsonReader pre-pass: rejects comments, trailing commas, duplicate keys, >48 KiB, >40 depth.
/// - Enforces all hard quotas (<=80 nodes, depth <=8, <=24 state keys, <=100 list items, <=160 exprs, <=6 actions/trigger).
/// - Overwrites top-level id with host-assigned WidgetId, auto-generates stable internal IDs for display nodes,
///   and statically derives authoritative MagicPermissions (Capabilities + ApprovedUrls) from the full AST.
/// </summary>
internal static class MagicValidator
{
    public const int MaxManifestBytes = 49_152;
    public const int MaxRawJsonDepth = 40;
    public const int MaxNodes = 80;
    public const int MaxTreeDepth = 8;
    public const int MaxChildrenPerContainer = 16;
    public const int MaxExpressions = 160;
    public const int MaxStateKeys = 24;
    public const int MaxRecordFields = 8;
    public const int MaxListItems = 100;
    public const int MaxDataSources = 2;
    public const int MaxFieldsPerSource = 12;
    public const int MaxActionsPerTrigger = 6;
    public const int MaxStringLen = 256;

    private static readonly Regex KeyRegex = new(@"^[A-Za-z][A-Za-z0-9_]{0,23}$", RegexOptions.Compiled);
    private static readonly Regex HexColorRegex = new(@"^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedCapabilities = new(StringComparer.Ordinal)
    {
        "clock", "network", "loopback", "media", "mediaControl", "clipboardWrite", "openHttps"
    };

    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static MagicResult<MagicCompiledPlan> ValidateAndCompile(
        string rawJson,
        Guid assignedWidgetId,
        MagicSize? requiredSize = null,
        MagicSurface? requiredSurface = null,
        MagicTopBarSlot? requiredTopBarSlot = null,
        int ownLocalApiPort = 0)
    {
        var issues = ImmutableArray.CreateBuilder<MagicIssue>();

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            issues.Add(new("EMPTY_MANIFEST", "$", "清单 JSON 为空"));
            return Fail(issues);
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(rawJson);
        if (utf8.Length > MaxManifestBytes)
        {
            issues.Add(new("MANIFEST_TOO_LARGE", "$", $"清单大小超出 {MaxManifestBytes} 字节上限"));
            return Fail(issues);
        }

        // Strict Utf8JsonReader pass: reject comments, trailing commas, excessive nesting, and duplicate object keys
        if (!ValidateStrictJsonSyntax(utf8, issues))
            return Fail(issues);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaxRawJsonDepth
            });
        }
        catch (Exception ex)
        {
            issues.Add(new("JSON_PARSE_ERROR", "$", ex.Message));
            return Fail(issues);
        }

        using (doc)
        {
            var rootEl = doc.RootElement;
            if (rootEl.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new("ROOT_NOT_OBJECT", "$", "顶层必须是 JSON 对象"));
                return Fail(issues);
            }

            // Top-level whitelist check
            var allowedTop = new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaVersion", "id", "title", "subtitle", "icon",
                "sizePreset", "surface", "topBarSlot", "dockSpec",
                "hideWhenIdle", "activeWhen", "wideText",
                "accentColor", "capabilities", "state", "dataSources", "root"
            };
            foreach (var p in rootEl.EnumerateObject())
            {
                if (!allowedTop.Contains(p.Name))
                    issues.Add(new("UNKNOWN_TOP_PROPERTY", $"$.{p.Name}", $"不支持的顶层字段 '{p.Name}'"));
            }

            string schemaVer = GetString(rootEl, "schemaVersion");
            if (!string.Equals(schemaVer, "magic-widget-v1", StringComparison.Ordinal))
                issues.Add(new("INVALID_SCHEMA_VERSION", "$.schemaVersion", "schemaVersion 必须为 \"magic-widget-v1\""));

            string title = StripControlChars(GetString(rootEl, "title")).Trim();
            if (title.Length is < 1 or > 48)
                issues.Add(new("INVALID_TITLE", "$.title", "title 长度必须为 1..48 字符"));

            string? subtitle = null;
            if (rootEl.TryGetProperty("subtitle", out var subEl) && subEl.ValueKind != JsonValueKind.Null)
            {
                if (subEl.ValueKind != JsonValueKind.String)
                    issues.Add(new("INVALID_SUBTITLE", "$.subtitle", "subtitle 必须为字符串"));
                else
                {
                    subtitle = StripControlChars(subEl.GetString() ?? string.Empty).Trim();
                    if (subtitle.Length > 96) subtitle = subtitle[..96];
                    if (subtitle.Length == 0) subtitle = null;
                }
            }

            string icon = "Sparkles";
            if (rootEl.TryGetProperty("icon", out var iconEl) && iconEl.ValueKind != JsonValueKind.Null)
            {
                if (iconEl.ValueKind == JsonValueKind.String)
                {
                    string rawIcon = (iconEl.GetString() ?? string.Empty).Trim();
                    if (rawIcon.Length > 0 && MagicIconCatalog.Supported.Contains(rawIcon))
                    {
                        icon = rawIcon;
                    }
                    // #205 zero-ms normalization: unknown icon silently falls back to "Sparkles"
                }
            }

            MagicSize size = MagicSize.Wide17x8;
            if (rootEl.TryGetProperty("sizePreset", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.String)
            {
                if (!MagicSizeExtensions.TryParsePreset(sizeEl.GetString(), out size))
                    issues.Add(new("INVALID_SIZE_PRESET", "$.sizePreset", "sizePreset 仅支持 8x8 / 17x8 / 17x17 / 8x17"));
            }
            if (requiredSize.HasValue && size != requiredSize.Value)
            {
                size = requiredSize.Value;
            }

            MagicSurface surface = MagicSurface.Widget;
            if (rootEl.TryGetProperty("surface", out var surfEl) && surfEl.ValueKind == JsonValueKind.String)
            {
                string rawSurf = (surfEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                surface = rawSurf switch
                {
                    "topbar" => MagicSurface.TopBar,
                    "dock" => MagicSurface.Dock,
                    "widget" => MagicSurface.Widget,
                    _ => MagicSurface.Widget
                };
            }
            if (requiredSurface.HasValue)
            {
                surface = requiredSurface.Value;
            }

            // #303: TopBar uses a single centered slot; normalize legacy centerLeft/centerRight cleanly to Center
            MagicTopBarSlot topBarSlot = MagicTopBarSlot.Center;
            if (surface != MagicSurface.TopBar)
            {
                if (rootEl.TryGetProperty("topBarSlot", out var slotEl) && slotEl.ValueKind == JsonValueKind.String)
                {
                    string rawSlot = (slotEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                    topBarSlot = rawSlot is "centerright" or "right"
                        ? MagicTopBarSlot.CenterRight
                        : rawSlot is "centerleft" or "left"
                            ? MagicTopBarSlot.CenterLeft
                            : MagicTopBarSlot.Center;
                }
                if (requiredTopBarSlot.HasValue)
                {
                    topBarSlot = requiredTopBarSlot.Value;
                }
            }

            // #303: TopBar widgets default to hideWhenIdle = true; explicit boolean overrides
            bool hideWhenIdle = surface == MagicSurface.TopBar;
            if (rootEl.TryGetProperty("hideWhenIdle", out var hwiEl) && hwiEl.ValueKind != JsonValueKind.Null)
            {
                if (hwiEl.ValueKind == JsonValueKind.True) hideWhenIdle = true;
                else if (hwiEl.ValueKind == JsonValueKind.False) hideWhenIdle = false;
                else issues.Add(new("INVALID_HIDE_WHEN_IDLE", "$.hideWhenIdle", "hideWhenIdle 必须为布尔值"));
            }

            bool? explicitWideText = null;
            if (rootEl.TryGetProperty("wideText", out var wtEl) && wtEl.ValueKind != JsonValueKind.Null)
            {
                if (wtEl.ValueKind == JsonValueKind.True) explicitWideText = true;
                else if (wtEl.ValueKind == JsonValueKind.False) explicitWideText = false;
                else issues.Add(new("INVALID_WIDE_TEXT", "$.wideText", "wideText 必须为布尔值"));
            }

            MagicDockItemSpec? dockSpec = null;
            if (rootEl.TryGetProperty("dockSpec", out var dockEl) && dockEl.ValueKind == JsonValueKind.Object)
            {
                string rawFrame = GetString(dockEl, "frameStyle").Trim().ToLowerInvariant();
                var frameStyle = rawFrame == "raw" ? MagicDockFrameStyle.Raw : MagicDockFrameStyle.Squircle;
                string? tooltip = dockEl.TryGetProperty("tooltip", out var ttEl) && ttEl.ValueKind == JsonValueKind.String
                    ? StripControlChars(ttEl.GetString() ?? string.Empty).Trim()
                    : null;
                if (tooltip is { Length: > 48 }) tooltip = tooltip[..48];
                string? badge = dockEl.TryGetProperty("badge", out var bgEl) && bgEl.ValueKind == JsonValueKind.String
                    ? StripControlChars(bgEl.GetString() ?? string.Empty).Trim()
                    : null;
                if (badge is { Length: > 12 }) badge = badge[..12];
                dockSpec = new MagicDockItemSpec(frameStyle, null, null, string.IsNullOrEmpty(tooltip) ? title : tooltip, string.IsNullOrEmpty(badge) ? null : badge, false);
            }
            else if (surface == MagicSurface.Dock)
            {
                dockSpec = new MagicDockItemSpec(MagicDockFrameStyle.Squircle, null, null, title, null, false);
            }

            string accentColor = "#3D7FFF";
            if (rootEl.TryGetProperty("accentColor", out var accEl) && accEl.ValueKind != JsonValueKind.Null)
            {
                if (accEl.ValueKind != JsonValueKind.String || !HexColorRegex.IsMatch(accEl.GetString() ?? string.Empty))
                    issues.Add(new("INVALID_ACCENT_COLOR", "$.accentColor", "accentColor 必须为 #RRGGBB 格式"));
                else
                    accentColor = accEl.GetString()!.ToUpperInvariant();
            }

            var derivedCaps = new HashSet<string>(StringComparer.Ordinal);
            var approvedUrls = new List<Uri>();
            var approvedUrlStrings = new HashSet<string>(StringComparer.Ordinal);
            var loopbackGrants = new List<MagicLoopbackGrant>();
            var loopbackGrantKeys = new HashSet<string>(StringComparer.Ordinal);
            bool hasFastLocalSources = false;

            if (rootEl.TryGetProperty("capabilities", out var capEl) && capEl.ValueKind != JsonValueKind.Null)
            {
                if (capEl.ValueKind != JsonValueKind.Array)
                    issues.Add(new("INVALID_CAPABILITIES", "$.capabilities", "capabilities 必须为数组"));
                else
                {
                    foreach (var item in capEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || !AllowedCapabilities.Contains(item.GetString() ?? string.Empty))
                            issues.Add(new("UNKNOWN_CAPABILITY", "$.capabilities", $"未知能力声明 '{item}'"));
                        else
                            derivedCaps.Add(item.GetString()!);
                    }
                }
            }

            // Parse state specs
            var stateSpecs = ImmutableDictionary.CreateBuilder<string, MagicStateKeySpec>(StringComparer.Ordinal);
            bool hasTimers = false;
            if (rootEl.TryGetProperty("state", out var stateEl) && stateEl.ValueKind != JsonValueKind.Null)
            {
                ParseStateSection(stateEl, stateSpecs, ref hasTimers, issues);
            }
            if (hasTimers) derivedCaps.Add("clock");

            // Parse dataSources
            var dataSources = ImmutableDictionary.CreateBuilder<string, MagicDataSourceSpec>(StringComparer.Ordinal);
            if (rootEl.TryGetProperty("dataSources", out var dsEl) && dsEl.ValueKind != JsonValueKind.Null)
            {
                ParseDataSourcesSection(
                    dsEl, dataSources, derivedCaps, approvedUrls, approvedUrlStrings,
                    loopbackGrants, loopbackGrantKeys, ownLocalApiPort, ref hasFastLocalSources, issues);
            }

            // Parse node tree
            var ctx = new CompileContext(
                stateSpecs.ToImmutable(),
                dataSources.ToImmutable(),
                derivedCaps,
                approvedUrls,
                approvedUrlStrings,
                loopbackGrants,
                loopbackGrantKeys,
                ownLocalApiPort,
                maxNodesLimit: surface == MagicSurface.TopBar ? 24 : MaxNodes,
                maxDepthLimit: surface == MagicSurface.TopBar ? 4 : MaxTreeDepth,
                issues);

            MagicDynamicValue? activeWhen = null;
            if (rootEl.TryGetProperty("activeWhen", out var awEl) && awEl.ValueKind != JsonValueKind.Null)
            {
                activeWhen = CompileDynamic(awEl, "$.activeWhen", allowItem: false, allowEventText: false, allowEventChecked: false, ctx);
            }

            MagicNodePlan? rootNode = null;
            if (!rootEl.TryGetProperty("root", out var uiRootEl) || uiRootEl.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new("MISSING_ROOT", "$.root", "缺少根节点 root"));
            }
            else
            {
                rootNode = CompileNode(uiRootEl, "$.root", depth: 1, ctx);
            }

            if (issues.Count > 0 || rootNode is null)
                return Fail(issues);

            bool isWideTextTopBar = explicitWideText ?? DetectWideTextTopBar(surface, title, subtitle, rootNode, ctx.StateSpecs, rawJson);

            // Rewrite top-level JSON with host-assigned WidgetId, normalized icon, sizePreset, and surface
            string canonicalJson = BuildNormalizedManifestJson(rootEl, assignedWidgetId, size, surface, topBarSlot, icon, out string formattedJson);
            string digest = ComputeSha256Hex(canonicalJson);

            var perms = new MagicPermissions(
                derivedCaps.OrderBy(c => c, StringComparer.Ordinal).ToImmutableArray(),
                approvedUrls.ToImmutableArray(),
                loopbackGrants.ToImmutableArray());

            var plan = new MagicCompiledPlan(
                WidgetId: assignedWidgetId,
                Digest: digest,
                CanonicalManifestJson: canonicalJson,
                FormattedManifestJson: formattedJson,
                Title: title,
                Subtitle: subtitle,
                Icon: icon,
                Size: size,
                AccentColor: accentColor,
                Permissions: perms,
                StateSpecs: ctx.StateSpecs,
                DataSources: ctx.DataSources,
                Root: rootNode,
                NodesById: ctx.NodesById.ToImmutable(),
                BaseTickRequirement: ctx.TickRequirement,
                HasTimers: hasTimers,
                Surface: surface,
                TopBarSlot: topBarSlot,
                DockSpec: dockSpec,
                HasFastLocalSources: hasFastLocalSources,
                HideWhenIdle: hideWhenIdle,
                ActiveWhen: activeWhen,
                IsWideTextTopBar: isWideTextTopBar);

            return new MagicResult<MagicCompiledPlan>(MagicOutcome.Ok, plan);
        }
    }

    private sealed class CompileContext
    {
        public ImmutableDictionary<string, MagicStateKeySpec> StateSpecs { get; }
        public ImmutableDictionary<string, MagicDataSourceSpec> DataSources { get; }
        public HashSet<string> DerivedCaps { get; }
        public List<Uri> ApprovedUrls { get; }
        public HashSet<string> ApprovedUrlStrings { get; }
        public List<MagicLoopbackGrant> LoopbackGrants { get; }
        public HashSet<string> LoopbackGrantKeys { get; }
        public int OwnLocalApiPort { get; }
        public int MaxNodesLimit { get; }
        public int MaxDepthLimit { get; }
        public ImmutableArray<MagicIssue>.Builder Issues { get; }
        public ImmutableDictionary<string, MagicNodePlan>.Builder NodesById { get; } =
            ImmutableDictionary.CreateBuilder<string, MagicNodePlan>(StringComparer.Ordinal);
        public HashSet<string> ExplicitInteractiveIds { get; } = new(StringComparer.Ordinal);

        public int NodeCount { get; set; }
        public int ExprCount { get; set; }
        public int AutoIdSeq { get; set; }
        public MagicTickRequirement TickRequirement { get; set; } = MagicTickRequirement.None;

        public CompileContext(
            ImmutableDictionary<string, MagicStateKeySpec> stateSpecs,
            ImmutableDictionary<string, MagicDataSourceSpec> dataSources,
            HashSet<string> derivedCaps,
            List<Uri> approvedUrls,
            HashSet<string> approvedUrlStrings,
            List<MagicLoopbackGrant> loopbackGrants,
            HashSet<string> loopbackGrantKeys,
            int ownLocalApiPort,
            int maxNodesLimit,
            int maxDepthLimit,
            ImmutableArray<MagicIssue>.Builder issues)
        {
            StateSpecs = stateSpecs;
            DataSources = dataSources;
            DerivedCaps = derivedCaps;
            ApprovedUrls = approvedUrls;
            ApprovedUrlStrings = approvedUrlStrings;
            LoopbackGrants = loopbackGrants;
            LoopbackGrantKeys = loopbackGrantKeys;
            OwnLocalApiPort = ownLocalApiPort;
            MaxNodesLimit = maxNodesLimit;
            MaxDepthLimit = maxDepthLimit;
            Issues = issues;
        }

        public void RegisterApprovedUrl(Uri uri)
        {
            if (ApprovedUrlStrings.Add(uri.AbsoluteUri))
                ApprovedUrls.Add(uri);
        }

        public void RegisterLoopbackGrant(int port, string method, string pathPrefix)
        {
            string m = method.Trim().ToUpperInvariant();
            string p = string.IsNullOrEmpty(pathPrefix) ? "/" : pathPrefix;
            string key = $"{port}|{m}|{p}";
            if (LoopbackGrantKeys.Add(key))
                LoopbackGrants.Add(new MagicLoopbackGrant(port, m, p));
        }
    }

    private static bool ValidateStrictJsonSyntax(byte[] utf8, ImmutableArray<MagicIssue>.Builder issues)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = MaxRawJsonDepth
        });

        var objectKeyStack = new Stack<HashSet<string>>();
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        objectKeyStack.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        if (objectKeyStack.Count > 0) objectKeyStack.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                    {
                        string prop = reader.GetString() ?? string.Empty;
                        if (objectKeyStack.Count > 0 && !objectKeyStack.Peek().Add(prop))
                        {
                            issues.Add(new("DUPLICATE_KEY", $"$.{prop}", $"JSON 对象存在重复键 '{prop}'"));
                            return false;
                        }
                        break;
                    }
                }
            }
            return true;
        }
        catch (JsonException ex)
        {
            issues.Add(new("INVALID_JSON", "$", ex.Message));
            return false;
        }
    }

    private static void ParseStateSection(
        JsonElement stateEl,
        ImmutableDictionary<string, MagicStateKeySpec>.Builder stateSpecs,
        ref bool hasTimers,
        ImmutableArray<MagicIssue>.Builder issues)
    {
        if (stateEl.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new("INVALID_STATE", "$.state", "state 必须为对象"));
            return;
        }

        int count = 0;
        foreach (var prop in stateEl.EnumerateObject())
        {
            if (++count > MaxStateKeys)
            {
                issues.Add(new("STATE_KEY_LIMIT", "$.state", $"state 键数不能超过 {MaxStateKeys}"));
                break;
            }
            string ptr = $"$.state.{prop.Name}";
            if (!KeyRegex.IsMatch(prop.Name))
            {
                issues.Add(new("INVALID_STATE_KEY", ptr, $"状态键名 '{prop.Name}' 不合法（需匹配 ^[A-Za-z][A-Za-z0-9_]{{0,23}}$）"));
                continue;
            }
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new("INVALID_STATE_DECL", ptr, "状态声明必须为对象"));
                continue;
            }

            string type = GetString(prop.Value, "type").ToLowerInvariant();
            switch (type)
            {
                case "string":
                {
                    string def = prop.Value.TryGetProperty("default", out var d) && d.ValueKind == JsonValueKind.String
                        ? StripControlChars(d.GetString() ?? string.Empty)
                        : string.Empty;
                    if (def.Length > MaxStringLen) def = def[..MaxStringLen];
                    stateSpecs[prop.Name] = new MagicStateKeySpec(prop.Name, MagicValueKind.String, def);
                    break;
                }
                case "number":
                {
                    double def = prop.Value.TryGetProperty("default", out var d) && TryGetFiniteNumber(d, out var num)
                        ? Math.Clamp(num, -1e12, 1e12)
                        : 0.0;
                    stateSpecs[prop.Name] = new MagicStateKeySpec(prop.Name, MagicValueKind.Number, def);
                    break;
                }
                case "boolean":
                {
                    bool def = prop.Value.TryGetProperty("default", out var d) && d.ValueKind == JsonValueKind.True;
                    stateSpecs[prop.Name] = new MagicStateKeySpec(prop.Name, MagicValueKind.Boolean, def);
                    break;
                }
                case "object":
                {
                    if (!prop.Value.TryGetProperty("default", out var defEl) || defEl.ValueKind != JsonValueKind.Object)
                    {
                        issues.Add(new("INVALID_OBJECT_STATE", ptr, "object 状态必须包含 default 对象"));
                        break;
                    }
                    var fields = ImmutableArray.CreateBuilder<MagicStateFieldSpec>();
                    var defDict = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var f in defEl.EnumerateObject())
                    {
                        if (fields.Count >= MaxRecordFields)
                        {
                            issues.Add(new("RECORD_FIELD_LIMIT", ptr, $"object 字段不能超过 {MaxRecordFields} 个"));
                            break;
                        }
                        if (!TryReadScalar(f.Value, out var fKind, out var fVal))
                        {
                            issues.Add(new("INVALID_RECORD_FIELD", $"{ptr}.{f.Name}", "object 字段仅支持 string/number/boolean"));
                            continue;
                        }
                        fields.Add(new MagicStateFieldSpec(f.Name, fKind, fVal));
                        defDict[f.Name] = fVal;
                    }
                    if (fields.Count == 0)
                        issues.Add(new("EMPTY_OBJECT_STATE", ptr, "object 状态至少需 1 个字段"));
                    else
                        stateSpecs[prop.Name] = new MagicStateKeySpec(prop.Name, MagicValueKind.Object, defDict, RecordFields: fields.ToImmutable());
                    break;
                }
                case "list":
                {
                    ParseListState(prop.Name, prop.Value, ptr, stateSpecs, issues);
                    break;
                }
                case "timer":
                {
                    hasTimers = true;
                    string modeStr = GetString(prop.Value, "mode").ToLowerInvariant();
                    var mode = modeStr == "stopwatch" ? MagicTimerMode.Stopwatch : MagicTimerMode.Countdown;
                    int dur = 1500;
                    if (prop.Value.TryGetProperty("durationSeconds", out var ds) && TryGetFiniteNumber(ds, out var dVal))
                        dur = Math.Clamp((int)Math.Round(dVal), 1, 86_400);
                    else if (prop.Value.TryGetProperty("default", out var dd) && TryGetFiniteNumber(dd, out var defVal))
                        dur = mode == MagicTimerMode.Countdown
                            ? Math.Clamp((int)Math.Round(defVal), 1, 86_400)
                            : Math.Clamp((int)Math.Round(defVal), 0, 31_536_000);
                    bool autoStart = prop.Value.TryGetProperty("autoStart", out var asEl) && asEl.ValueKind == JsonValueKind.True;
                    stateSpecs[prop.Name] = new MagicStateKeySpec(
                        prop.Name,
                        MagicValueKind.Timer,
                        dur,
                        TimerMode: mode,
                        TimerDurationSeconds: dur,
                        TimerAutoStart: autoStart);
                    break;
                }
                default:
                    issues.Add(new("UNKNOWN_STATE_TYPE", ptr, $"不支持的状态类型 '{type}'"));
                    break;
            }
        }
    }

    private static void ParseListState(
        string key,
        JsonElement decl,
        string ptr,
        ImmutableDictionary<string, MagicStateKeySpec>.Builder stateSpecs,
        ImmutableArray<MagicIssue>.Builder issues)
    {
        MagicValueKind elemKind = MagicValueKind.String;
        var recFields = ImmutableArray<MagicStateFieldSpec>.Empty;

        if (decl.TryGetProperty("of", out var ofEl))
        {
            if (ofEl.ValueKind == JsonValueKind.String)
            {
                elemKind = (ofEl.GetString() ?? "string").ToLowerInvariant() switch
                {
                    "number" => MagicValueKind.Number,
                    "boolean" => MagicValueKind.Boolean,
                    _ => MagicValueKind.String
                };
            }
            else if (ofEl.ValueKind == JsonValueKind.Object)
            {
                elemKind = MagicValueKind.Object;
                var fb = ImmutableArray.CreateBuilder<MagicStateFieldSpec>();
                foreach (var f in ofEl.EnumerateObject())
                {
                    if (fb.Count >= MaxRecordFields)
                    {
                        issues.Add(new("LIST_RECORD_FIELD_LIMIT", ptr, $"list 记录字段不能超过 {MaxRecordFields}"));
                        break;
                    }
                    if (!TryReadScalarOrTypeName(f.Value, out var fk, out var fv))
                    {
                        issues.Add(new("INVALID_LIST_SCHEMA", $"{ptr}.of.{f.Name}", "list 记录字段必须为标量或标量类型名"));
                        continue;
                    }
                    fb.Add(new MagicStateFieldSpec(f.Name, fk, fv));
                }
                recFields = fb.ToImmutable();
            }
        }

        var defaultRows = new List<MagicListRow>();
        if (decl.TryGetProperty("default", out var defEl) && defEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var item in defEl.EnumerateArray())
            {
                if (++idx > MaxListItems)
                {
                    issues.Add(new("LIST_DEFAULT_LIMIT", ptr, $"list 默认项不能超过 {MaxListItems}"));
                    break;
                }

                if (item.ValueKind == JsonValueKind.Object)
                {
                    // Infer record schema from first default item if "of" wasn't specified
                    if (recFields.IsEmpty && elemKind != MagicValueKind.Object)
                    {
                        elemKind = MagicValueKind.Object;
                        var inferred = ImmutableArray.CreateBuilder<MagicStateFieldSpec>();
                        foreach (var f in item.EnumerateObject().Take(MaxRecordFields))
                        {
                            if (TryReadScalar(f.Value, out var fk, out var fv))
                                inferred.Add(new MagicStateFieldSpec(f.Name, fk, DefaultFor(fk)));
                        }
                        recFields = inferred.ToImmutable();
                    }

                    var rowFields = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var specField in recFields)
                    {
                        if (item.TryGetProperty(specField.Name, out var fv) && TryReadScalar(fv, out _, out var coerced))
                            rowFields[specField.Name] = CoerceScalar(coerced, specField.Kind);
                        else
                            rowFields[specField.Name] = specField.DefaultValue;
                    }
                    defaultRows.Add(new MagicListRow { RowId = Guid.NewGuid(), Fields = rowFields });
                }
                else if (TryReadScalar(item, out var sk, out var sv))
                {
                    if (!decl.TryGetProperty("of", out _)) elemKind = sk;
                    defaultRows.Add(new MagicListRow { RowId = Guid.NewGuid(), ScalarValue = CoerceScalar(sv, elemKind) });
                }
            }
        }

        stateSpecs[key] = new MagicStateKeySpec(key, MagicValueKind.List, defaultRows, elemKind, recFields);
    }

    private static void ParseDataSourcesSection(
        JsonElement dsEl,
        ImmutableDictionary<string, MagicDataSourceSpec>.Builder dataSources,
        HashSet<string> derivedCaps,
        List<Uri> approvedUrls,
        HashSet<string> approvedUrlStrings,
        List<MagicLoopbackGrant> loopbackGrants,
        HashSet<string> loopbackGrantKeys,
        int ownLocalApiPort,
        ref bool hasFastLocalSources,
        ImmutableArray<MagicIssue>.Builder issues)
    {
        if (dsEl.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new("INVALID_DATASOURCES", "$.dataSources", "dataSources 必须为数组"));
            return;
        }

        int count = 0;
        foreach (var item in dsEl.EnumerateArray())
        {
            string ptr = $"$.dataSources[{count}]";
            if (++count > MaxDataSources)
            {
                issues.Add(new("DATASOURCE_LIMIT", "$.dataSources", $"最多声明 {MaxDataSources} 个数据源"));
                break;
            }
            if (item.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new("INVALID_DATASOURCE", ptr, "数据源声明必须为对象"));
                continue;
            }

            string id = GetString(item, "id");
            if (!KeyRegex.IsMatch(id))
            {
                issues.Add(new("INVALID_DATASOURCE_ID", $"{ptr}.id", "数据源 id 不合法"));
                continue;
            }
            if (dataSources.ContainsKey(id))
            {
                issues.Add(new("DUPLICATE_DATASOURCE_ID", $"{ptr}.id", $"数据源 id '{id}' 重复"));
                continue;
            }

            string rawUrl = GetString(item, "url").Trim();

            // Case 1: Built-in Windows SMTC media provider ("builtin://smtc")
            if (rawUrl.Equals("builtin://smtc", StringComparison.OrdinalIgnoreCase))
            {
                int smtcRefresh = 2;
                if (item.TryGetProperty("refreshSeconds", out var srfEl) && TryGetFiniteNumber(srfEl, out var srfNum))
                    smtcRefresh = Math.Clamp((int)Math.Round(srfNum), 1, 60);

                var smtcFields = ImmutableArray.Create(
                    new MagicSourceFieldSpec("title", "$.title", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.String, string.Empty),
                    new MagicSourceFieldSpec("artist", "$.artist", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.String, string.Empty),
                    new MagicSourceFieldSpec("album", "$.album", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.String, string.Empty),
                    new MagicSourceFieldSpec("isPlaying", "$.isPlaying", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.Boolean, false),
                    new MagicSourceFieldSpec("positionSeconds", "$.positionSeconds", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.Number, 0.0),
                    new MagicSourceFieldSpec("durationSeconds", "$.durationSeconds", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.Number, 0.0),
                    new MagicSourceFieldSpec("sourceAppId", "$.sourceAppId", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.String, string.Empty));

                derivedCaps.Add("media");
                hasFastLocalSources = true;
                dataSources[id] = new MagicDataSourceSpec(
                    Id: id,
                    Url: new Uri("builtin://smtc"),
                    RefreshSeconds: smtcRefresh,
                    Fields: smtcFields,
                    RawSeriesPath: null,
                    SeriesSegments: ImmutableArray<MagicJsonPathSegment>.Empty,
                    Format: MagicDataSourceFormat.Json,
                    Kind: MagicDataSourceKind.BuiltinSmtc,
                    RawUrlTemplate: "builtin://smtc");
                continue;
            }

            // Case 1B: Built-in X (Twitter) Timeline provider ("builtin://x-timeline")
            if (rawUrl.Equals(MagicXTimelineBroker.BuiltinUrl, StringComparison.OrdinalIgnoreCase))
            {
                int xRefresh = 1800; // Default 30 minutes
                if (item.TryGetProperty("refreshSeconds", out var xrfEl) && TryGetFiniteNumber(xrfEl, out var xrfNum))
                    xRefresh = Math.Clamp((int)Math.Round(xrfNum), 300, 86_400);

                var xFields = ImmutableArray.Create(
                    new MagicSourceFieldSpec("loggedIn", "$.loggedIn", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.Boolean, false),
                    new MagicSourceFieldSpec("count", "$.count", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.Number, 0.0),
                    new MagicSourceFieldSpec("statusText", "$.statusText", ImmutableArray<MagicJsonPathSegment>.Empty, MagicValueKind.String, "待同步"));

                derivedCaps.Add("network");
                derivedCaps.Add("openHttps");
                dataSources[id] = new MagicDataSourceSpec(
                    Id: id,
                    Url: new Uri(MagicXTimelineBroker.BuiltinUrl),
                    RefreshSeconds: xRefresh,
                    Fields: xFields,
                    RawSeriesPath: null,
                    SeriesSegments: ImmutableArray<MagicJsonPathSegment>.Empty,
                    Format: MagicDataSourceFormat.Json,
                    Kind: MagicDataSourceKind.BuiltinXTimeline,
                    RawUrlTemplate: MagicXTimelineBroker.BuiltinUrl);
                continue;
            }

            // Case 2: Local loopback HTTP ("http://127.0.0.1:<port>/..." or "http://localhost:<port>/...")
            bool isLoopbackCandidate =
                rawUrl.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase);

            Uri uri;
            MagicDataSourceKind sourceKind;
            int refresh;
            if (isLoopbackCandidate)
            {
                if (!MagicLoopbackBroker.TryValidateLoopbackUri(rawUrl, ownLocalApiPort, out uri, out string normPathPrefix, out var lbErr))
                {
                    issues.Add(new("INVALID_LOOPBACK_URL", $"{ptr}.url", lbErr));
                    continue;
                }
                sourceKind = MagicDataSourceKind.LoopbackHttp;
                refresh = 1;
                if (item.TryGetProperty("refreshSeconds", out var lrfEl) && TryGetFiniteNumber(lrfEl, out var lrfNum))
                    refresh = Math.Clamp((int)Math.Round(lrfNum), 1, 3600);

                string grantKey = $"{uri.Port}|GET|{normPathPrefix}";
                if (loopbackGrantKeys.Add(grantKey))
                    loopbackGrants.Add(new MagicLoopbackGrant(uri.Port, "GET", normPathPrefix));
                derivedCaps.Add("loopback");
                hasFastLocalSources = true;
            }
            else if (MagicLanBroker.IsLanUrlCandidate(rawUrl))
            {
                if (!MagicLanBroker.TryValidateLanUri(rawUrl, ownLocalApiPort, out uri, out var lanErr))
                {
                    issues.Add(new("INVALID_LAN_URL", $"{ptr}.url", lanErr));
                    continue;
                }
                sourceKind = MagicDataSourceKind.LanHttp;
                refresh = 300;
                if (item.TryGetProperty("refreshSeconds", out var lanRfEl) && TryGetFiniteNumber(lanRfEl, out var lanRfNum))
                    refresh = Math.Clamp((int)Math.Round(lanRfNum), 30, 86_400);
            }
            else
            {
                if (!TryValidatePublicHttpsUri(rawUrl, out uri, out var urlErr))
                {
                    issues.Add(new("INVALID_DATASOURCE_URL", $"{ptr}.url", urlErr));
                    continue;
                }
                sourceKind = MagicDataSourceKind.PublicHttps;
                refresh = 300;
                if (item.TryGetProperty("refreshSeconds", out var rfEl) && TryGetFiniteNumber(rfEl, out var rfNum))
                    refresh = Math.Clamp((int)Math.Round(rfNum), 30, 86_400);
            }

            string rawFormat = GetString(item, "format").Trim().ToLowerInvariant();
            MagicDataSourceFormat format = rawFormat switch
            {
                "rss" or "atom" or "xml" => MagicDataSourceFormat.Rss,
                _ => MagicDataSourceFormat.Json
            };

            string? rawItemsPath = null;
            var itemsSegs = ImmutableArray<MagicJsonPathSegment>.Empty;
            if (item.TryGetProperty("itemsPath", out var ipEl) && ipEl.ValueKind == JsonValueKind.String)
            {
                rawItemsPath = ipEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(rawItemsPath))
                {
                    if (!TryParseJsonPath(rawItemsPath, out itemsSegs, out var ipErr))
                    {
                        issues.Add(new("INVALID_ITEMS_PATH", $"{ptr}.itemsPath", ipErr));
                        continue;
                    }
                }
            }

            ImmutableDictionary<string, ImmutableArray<MagicJsonPathSegment>>? itemFieldSegments = null;
            if (item.TryGetProperty("itemFields", out var ifEl) && ifEl.ValueKind == JsonValueKind.Object)
            {
                var ifBuilder = ImmutableDictionary.CreateBuilder<string, ImmutableArray<MagicJsonPathSegment>>(StringComparer.OrdinalIgnoreCase);
                foreach (var fp in ifEl.EnumerateObject())
                {
                    if (fp.Value.ValueKind != JsonValueKind.String) continue;
                    string pathStr = (fp.Value.GetString() ?? string.Empty).Trim();
                    if (pathStr.Length == 0) continue;
                    if (pathStr[0] != '$') pathStr = "$." + pathStr;
                    if (!TryParseJsonPath(pathStr, out var fSegs, out var fErr))
                    {
                        issues.Add(new("INVALID_ITEM_FIELD_PATH", $"{ptr}.itemFields.{fp.Name}", fErr));
                        continue;
                    }
                    string normKey = fp.Name.Trim().ToLowerInvariant() switch
                    {
                        "link" or "href" => "url",
                        "publishdate" or "publishedat" or "pubdate" or "date" or "updated" => "time",
                        "sitename" or "author" or "publisher" => "source",
                        var other => other
                    };
                    ifBuilder[normKey] = fSegs;
                }
                itemFieldSegments = ifBuilder.ToImmutable();
            }

            bool hasFieldsObj = item.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind == JsonValueKind.Object;
            var fieldSpecs = ImmutableArray.CreateBuilder<MagicSourceFieldSpec>();
            if (hasFieldsObj)
            {
                int fc = 0;
                foreach (var fp in fieldsEl.EnumerateObject())
                {
                    if (++fc > MaxFieldsPerSource)
                    {
                        issues.Add(new("SOURCE_FIELD_LIMIT", $"{ptr}.fields", $"单数据源最多 {MaxFieldsPerSource} 个字段"));
                        break;
                    }
                    if (!KeyRegex.IsMatch(fp.Name) || fp.Value.ValueKind != JsonValueKind.Object)
                    {
                        issues.Add(new("INVALID_SOURCE_FIELD", $"{ptr}.fields.{fp.Name}", "数据源字段定义非法"));
                        continue;
                    }
                    string rawPath = GetString(fp.Value, "path");
                    if (!TryParseJsonPath(rawPath, out var segs, out var pathErr))
                    {
                        issues.Add(new("INVALID_JSONPATH", $"{ptr}.fields.{fp.Name}.path", pathErr));
                        continue;
                    }
                    var fKind = GetString(fp.Value, "type").ToLowerInvariant() switch
                    {
                        "number" => MagicValueKind.Number,
                        "boolean" => MagicValueKind.Boolean,
                        _ => MagicValueKind.String
                    };
                    object defVal = fp.Value.TryGetProperty("default", out var dEl) && TryReadScalar(dEl, out _, out var sv)
                        ? CoerceScalar(sv, fKind)
                        : DefaultFor(fKind);
                    fieldSpecs.Add(new MagicSourceFieldSpec(fp.Name, rawPath, segs, fKind, defVal));
                }
            }

            string? rawSeriesPath = null;
            var seriesSegs = ImmutableArray<MagicJsonPathSegment>.Empty;
            if (item.TryGetProperty("seriesPath", out var spEl) && spEl.ValueKind == JsonValueKind.String)
            {
                rawSeriesPath = spEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(rawSeriesPath))
                {
                    if (!TryParseJsonPath(rawSeriesPath, out seriesSegs, out var spErr))
                    {
                        issues.Add(new("INVALID_SERIES_PATH", $"{ptr}.seriesPath", spErr));
                        continue;
                    }
                }
            }

            // Auto-infer RSS format when format/fields/itemsPath omitted on obvious feed URL
            if (format == MagicDataSourceFormat.Json && !hasFieldsObj && string.IsNullOrEmpty(rawItemsPath) && string.IsNullOrEmpty(rawSeriesPath))
            {
                string pathLower = uri.AbsolutePath.ToLowerInvariant();
                if (pathLower.EndsWith("/feed") || pathLower.EndsWith("/feed/") ||
                    pathLower.EndsWith(".xml") || pathLower.EndsWith(".rss") || pathLower.EndsWith(".atom"))
                {
                    format = MagicDataSourceFormat.Rss;
                }
            }

            // #205: allow omitting scalar fields when format == rss or itemsPath is declared
            if (!hasFieldsObj && format != MagicDataSourceFormat.Rss && string.IsNullOrEmpty(rawItemsPath) && string.IsNullOrEmpty(rawSeriesPath))
            {
                issues.Add(new("MISSING_SOURCE_FIELDS", $"{ptr}.fields", "数据源必须声明 fields 映射表、format:\"rss\" 或 itemsPath"));
                continue;
            }

            if (sourceKind is MagicDataSourceKind.PublicHttps or MagicDataSourceKind.LanHttp)
            {
                derivedCaps.Add("network");
                if (approvedUrlStrings.Add(uri.AbsoluteUri))
                    approvedUrls.Add(uri);
            }

            dataSources[id] = new MagicDataSourceSpec(
                Id: id,
                Url: uri,
                RefreshSeconds: refresh,
                Fields: fieldSpecs.ToImmutable(),
                RawSeriesPath: rawSeriesPath,
                SeriesSegments: seriesSegs,
                Format: format,
                RawItemsPath: rawItemsPath,
                ItemsSegments: itemsSegs,
                ItemFieldSegments: itemFieldSegments,
                Kind: sourceKind,
                RawUrlTemplate: rawUrl);
        }
    }

    private static MagicNodePlan? CompileNode(JsonElement el, string ptr, int depth, CompileContext ctx)
    {
        if (depth > ctx.MaxDepthLimit)
        {
            ctx.Issues.Add(new("MAX_DEPTH_EXCEEDED", ptr, $"组件树嵌套超过上限 ({ctx.MaxDepthLimit})"));
            return null;
        }
        if (++ctx.NodeCount > ctx.MaxNodesLimit)
        {
            ctx.Issues.Add(new("MAX_NODES_EXCEEDED", ptr, $"组件节点数超过上限 ({ctx.MaxNodesLimit})"));
            return null;
        }
        if (el.ValueKind != JsonValueKind.Object)
        {
            ctx.Issues.Add(new("INVALID_NODE", ptr, "节点必须为 JSON 对象"));
            return null;
        }

        string typeStr = GetString(el, "type");
        if (!TryParseNodeKind(typeStr, out var kind))
        {
            ctx.Issues.Add(new("UNKNOWN_NODE_TYPE", $"{ptr}.type", $"不支持的组件类型 '{typeStr}'"));
            return null;
        }

        // #205 normalization: list bound to source.<id>.items (or a declared dataSource id) auto-normalizes to feed!
        string? normalizedFeedSourceId = null;
        if (kind == MagicNodeKind.List && TryExtractSourceFeedBinding(el, ctx.DataSources, ctx.StateSpecs, out string boundSrcId))
        {
            kind = MagicNodeKind.Feed;
            normalizedFeedSourceId = boundSrcId;
        }

        bool isInteractive = kind is MagicNodeKind.Button or MagicNodeKind.IconButton or MagicNodeKind.Toggle
            or MagicNodeKind.TextInput or MagicNodeKind.Checklist or MagicNodeKind.List or MagicNodeKind.Feed;

        string id = GetString(el, "id").Trim();
        if (string.IsNullOrEmpty(id))
        {
            if (isInteractive)
            {
                // Auto-assign deterministic ID even if omitted to avoid pointless repair loops unless duplicated
                id = $"auto_{kind.ToString().ToLowerInvariant()}_{++ctx.AutoIdSeq}";
            }
            else
            {
                id = $"n_{++ctx.AutoIdSeq}";
            }
        }
        else if (ctx.NodesById.ContainsKey(id))
        {
            ctx.Issues.Add(new("DUPLICATE_NODE_ID", $"{ptr}.id", $"节点 id '{id}' 重复"));
            return null;
        }

        int grow = el.TryGetProperty("grow", out var growEl) && TryGetFiniteNumber(growEl, out var gVal) && gVal >= 1 ? 1 : 0;
        double gap = el.TryGetProperty("gap", out var gapEl) && TryGetFiniteNumber(gapEl, out var gapVal) ? Math.Clamp(gapVal, 0, 16) : 6;
        double padding = el.TryGetProperty("padding", out var padEl) && TryGetFiniteNumber(padEl, out var padVal) ? Math.Clamp(padVal, 0, 16) : (kind == MagicNodeKind.Card ? 8 : 0);
        int columns = el.TryGetProperty("columns", out var colEl) && TryGetFiniteNumber(colEl, out var colVal) ? Math.Clamp((int)Math.Round(colVal), 1, 4) : 2;
        var align = ParseAlign(GetString(el, "align"));
        var role = ParseTextRole(GetString(el, "role"));
        var btnVariant = ParseButtonVariant(GetString(el, "variant"));
        int maxLines = el.TryGetProperty("lines", out var linesEl) && TryGetFiniteNumber(linesEl, out var lVal) ? Math.Clamp((int)Math.Round(lVal), 1, 4) : 1;

        MagicDynamicValue? textVal = null;
        MagicDynamicValue? subtextVal = null;
        MagicDynamicValue? unitVal = null;
        MagicDynamicValue? iconVal = null;
        MagicDynamicValue? toneVal = null;
        MagicDynamicValue? valueVal = null;
        MagicDynamicValue? maxVal = null;
        MagicDynamicValue? checkedVal = null;
        MagicDynamicValue? rowTextVal = null;
        MagicDynamicValue? rightTextVal = null;
        MagicDynamicValue? sparkVal = null;
        double sizeNum = 0;
        string? placeholder = null;
        int maxLength = 120;
        bool clearOnSubmit = true;
        string? itemsKey = null;
        string? emptyText = null;
        var feedSources = ImmutableArray<string>.Empty;
        int rotateSeconds = 8;
        int withinHours = 0;
        bool feedPinnable = false;
        int feedMaxItems = 20;
        int feedItemsPerPage = 0;

        var onClick = ImmutableArray<MagicActionSpec>.Empty;
        var onChange = ImmutableArray<MagicActionSpec>.Empty;
        var onSubmit = ImmutableArray<MagicActionSpec>.Empty;
        var onToggle = ImmutableArray<MagicActionSpec>.Empty;
        var onRemove = ImmutableArray<MagicActionSpec>.Empty;
        var children = ImmutableArray<MagicNodePlan>.Empty;

        if (el.TryGetProperty("tone", out var toneEl))
            toneVal = CompileDynamic(toneEl, $"{ptr}.tone", false, false, false, ctx);

        switch (kind)
        {
            case MagicNodeKind.VStack:
            case MagicNodeKind.HStack:
            case MagicNodeKind.Grid:
            {
                if (!el.TryGetProperty("children", out var chEl) || chEl.ValueKind != JsonValueKind.Array)
                {
                    ctx.Issues.Add(new("MISSING_CHILDREN", $"{ptr}.children", $"{typeStr} 必须包含 children 数组"));
                    break;
                }
                var cb = ImmutableArray.CreateBuilder<MagicNodePlan>();
                int ci = 0;
                foreach (var child in chEl.EnumerateArray())
                {
                    if (ci >= MaxChildrenPerContainer)
                    {
                        ctx.Issues.Add(new("MAX_CHILDREN_EXCEEDED", $"{ptr}.children", $"单个容器子节点不能超过 {MaxChildrenPerContainer}"));
                        break;
                    }
                    var cn = CompileNode(child, $"{ptr}.children[{ci}]", depth + 1, ctx);
                    if (cn is not null) cb.Add(cn);
                    ci++;
                }
                if (cb.Count == 0)
                    ctx.Issues.Add(new("EMPTY_CHILDREN", $"{ptr}.children", $"{typeStr} 的 children 不能为空"));
                children = cb.ToImmutable();
                break;
            }

            case MagicNodeKind.Card:
            {
                if (el.TryGetProperty("child", out var cEl))
                {
                    var cn = CompileNode(cEl, $"{ptr}.child", depth + 1, ctx);
                    if (cn is not null) children = ImmutableArray.Create(cn);
                }
                else if (el.TryGetProperty("children", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
                {
                    var cb = ImmutableArray.CreateBuilder<MagicNodePlan>();
                    int ci = 0;
                    foreach (var child in chEl.EnumerateArray().Take(MaxChildrenPerContainer))
                    {
                        var cn = CompileNode(child, $"{ptr}.children[{ci++}]", depth + 1, ctx);
                        if (cn is not null) cb.Add(cn);
                    }
                    children = cb.ToImmutable();
                }
                else
                {
                    ctx.Issues.Add(new("MISSING_CARD_CHILD", $"{ptr}.child", "card 必须包含 child"));
                }
                break;
            }

            case MagicNodeKind.Icon:
                iconVal = CompileRequiredDynamic(el, "icon", ptr, false, false, false, ctx);
                sizeNum = el.TryGetProperty("size", out var iconSz) && TryGetFiniteNumber(iconSz, out var isv) ? Math.Clamp(isv, 10, 36) : 16;
                break;

            case MagicNodeKind.Text:
                textVal = CompileRequiredDynamic(el, "text", ptr, false, false, false, ctx);
                break;

            case MagicNodeKind.Badge:
                textVal = CompileRequiredDynamic(el, "text", ptr, false, false, false, ctx);
                if (el.TryGetProperty("icon", out var bIcon))
                    iconVal = CompileDynamic(bIcon, $"{ptr}.icon", false, false, false, ctx);
                break;

            case MagicNodeKind.Metric:
                textVal = CompileRequiredDynamic(el, "label", ptr, false, false, false, ctx);
                valueVal = CompileRequiredDynamic(el, "value", ptr, false, false, false, ctx);
                if (el.TryGetProperty("unit", out var uEl))
                    unitVal = CompileDynamic(uEl, $"{ptr}.unit", false, false, false, ctx);
                if (el.TryGetProperty("subtext", out var stEl))
                    subtextVal = CompileDynamic(stEl, $"{ptr}.subtext", false, false, false, ctx);
                break;

            case MagicNodeKind.ProgressBar:
                valueVal = CompileRequiredDynamic(el, "value", ptr, false, false, false, ctx);
                maxVal = CompileRequiredDynamic(el, "max", ptr, false, false, false, ctx);
                break;

            case MagicNodeKind.ProgressRing:
                valueVal = CompileRequiredDynamic(el, "value", ptr, false, false, false, ctx);
                maxVal = CompileRequiredDynamic(el, "max", ptr, false, false, false, ctx);
                sizeNum = el.TryGetProperty("size", out var rSz) && TryGetFiniteNumber(rSz, out var rsv) ? Math.Clamp(rsv, 36, 108) : 68;
                if (el.TryGetProperty("centerText", out var ctEl))
                    textVal = CompileDynamic(ctEl, $"{ptr}.centerText", false, false, false, ctx);
                if (el.TryGetProperty("subtext", out var rsEl))
                    subtextVal = CompileDynamic(rsEl, $"{ptr}.subtext", false, false, false, ctx);
                break;

            case MagicNodeKind.Button:
                textVal = CompileRequiredDynamic(el, "label", ptr, false, false, false, ctx);
                if (el.TryGetProperty("icon", out var btnIcon))
                    iconVal = CompileDynamic(btnIcon, $"{ptr}.icon", false, false, false, ctx);
                onClick = CompileActions(el, "onClick", ptr, allowItem: false, allowEventText: false, allowEventChecked: false, allowClipboardAndUrl: true, ctx);
                break;

            case MagicNodeKind.IconButton:
                iconVal = CompileRequiredDynamic(el, "icon", ptr, false, false, false, ctx);
                textVal = CompileRequiredDynamic(el, "label", ptr, false, false, false, ctx);
                onClick = CompileActions(el, "onClick", ptr, allowItem: false, allowEventText: false, allowEventChecked: false, allowClipboardAndUrl: true, ctx);
                break;

            case MagicNodeKind.Toggle:
                textVal = CompileRequiredDynamic(el, "label", ptr, false, false, false, ctx);
                checkedVal = CompileRequiredDynamic(el, "checked", ptr, false, false, false, ctx);
                onChange = CompileActions(el, "onChange", ptr, allowItem: false, allowEventText: false, allowEventChecked: true, allowClipboardAndUrl: false, ctx);
                break;

            case MagicNodeKind.TextInput:
                placeholder = el.TryGetProperty("placeholder", out var phEl) && phEl.ValueKind == JsonValueKind.String
                    ? StripControlChars(phEl.GetString() ?? "输入内容...")
                    : "输入内容...";
                if (el.TryGetProperty("value", out var ivEl))
                    valueVal = CompileDynamic(ivEl, $"{ptr}.value", false, false, false, ctx);
                if (el.TryGetProperty("maxLength", out var mlEl) && TryGetFiniteNumber(mlEl, out var mlv))
                    maxLength = Math.Clamp((int)Math.Round(mlv), 1, 256);
                if (el.TryGetProperty("clearOnSubmit", out var csEl) && csEl.ValueKind == JsonValueKind.False)
                    clearOnSubmit = false;
                onSubmit = CompileActions(el, "onSubmit", ptr, allowItem: false, allowEventText: true, allowEventChecked: false, allowClipboardAndUrl: false, ctx);
                break;

            case MagicNodeKind.Checklist:
                itemsKey = GetString(el, "items");
                if (!ctx.StateSpecs.TryGetValue(itemsKey, out var clSpec) || clSpec.Kind != MagicValueKind.List)
                    ctx.Issues.Add(new("INVALID_CHECKLIST_ITEMS", $"{ptr}.items", $"checklist.items '{itemsKey}' 必须指向已声明的 list 状态键"));
                emptyText = el.TryGetProperty("emptyText", out var cet) && cet.ValueKind == JsonValueKind.String
                    ? StripControlChars(cet.GetString() ?? "暂无事项")
                    : "暂无事项";
                onToggle = CompileActions(el, "onToggle", ptr, allowItem: true, allowEventText: false, allowEventChecked: true, allowClipboardAndUrl: false, ctx);
                if (el.TryGetProperty("onRemove", out _))
                    onRemove = CompileActions(el, "onRemove", ptr, allowItem: true, allowEventText: false, allowEventChecked: false, allowClipboardAndUrl: false, ctx);
                break;

            case MagicNodeKind.List:
                itemsKey = GetString(el, "items");
                if (!ctx.StateSpecs.TryGetValue(itemsKey, out var lsSpec) || lsSpec.Kind != MagicValueKind.List)
                    ctx.Issues.Add(new("INVALID_LIST_ITEMS", $"{ptr}.items", $"list.items '{itemsKey}' 必须指向已声明的 list 状态键"));
                rowTextVal = CompileRequiredDynamic(el, "rowText", ptr, allowItem: true, false, false, ctx);
                if (el.TryGetProperty("rightText", out var rtEl))
                    rightTextVal = CompileDynamic(rtEl, $"{ptr}.rightText", allowItem: true, false, false, ctx);
                emptyText = el.TryGetProperty("emptyText", out var letEl) && letEl.ValueKind == JsonValueKind.String
                    ? StripControlChars(letEl.GetString() ?? "暂无记录")
                    : "暂无记录";
                if (el.TryGetProperty("onRemove", out _))
                    onRemove = CompileActions(el, "onRemove", ptr, allowItem: true, allowEventText: false, allowEventChecked: false, allowClipboardAndUrl: false, ctx);
                break;

            case MagicNodeKind.Feed:
            {
                var srcList = ImmutableArray.CreateBuilder<string>();
                if (!string.IsNullOrEmpty(normalizedFeedSourceId))
                {
                    srcList.Add(normalizedFeedSourceId);
                }
                else if (el.TryGetProperty("sources", out var srcsEl))
                {
                    if (srcsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var sItem in srcsEl.EnumerateArray())
                        {
                            if (sItem.ValueKind != JsonValueKind.String) continue;
                            string sid = (sItem.GetString() ?? string.Empty).Trim();
                            if (sid.Length > 0 && !srcList.Contains(sid)) srcList.Add(sid);
                        }
                    }
                    else if (srcsEl.ValueKind == JsonValueKind.String)
                    {
                        string sid = (srcsEl.GetString() ?? string.Empty).Trim();
                        if (sid.Length > 0) srcList.Add(sid);
                    }
                }
                else if (el.TryGetProperty("source", out var singleSrcEl) && singleSrcEl.ValueKind == JsonValueKind.String)
                {
                    string sid = (singleSrcEl.GetString() ?? string.Empty).Trim();
                    if (sid.Length > 0) srcList.Add(sid);
                }
                else if (ctx.DataSources.Count > 0)
                {
                    // Auto-bind declared feed-capable sources (or all declared sources) when omitted
                    var feedCapable = ctx.DataSources.Values
                        .Where(s => s.Format == MagicDataSourceFormat.Rss || !string.IsNullOrEmpty(s.RawItemsPath) || s.Kind == MagicDataSourceKind.BuiltinXTimeline)
                        .Select(s => s.Id)
                        .ToList();
                    foreach (string sid in (feedCapable.Count > 0 ? feedCapable : ctx.DataSources.Keys.ToList()).Take(MaxDataSources))
                    {
                        srcList.Add(sid);
                    }
                }

                if (srcList.Count == 0)
                {
                    ctx.Issues.Add(new("MISSING_FEED_SOURCES", $"{ptr}.sources", "feed 节点必须绑定至少一个 dataSources 数据源"));
                }
                else
                {
                    foreach (string sid in srcList)
                    {
                        if (!ctx.DataSources.ContainsKey(sid))
                            ctx.Issues.Add(new("UNKNOWN_FEED_SOURCE", $"{ptr}.sources", $"未知 feed 数据源 '{sid}'"));
                    }
                }

                feedSources = srcList.ToImmutable();

                if (TryGetNumericProperty(el, out double rotVal, "rotateSeconds", "intervalSeconds", "scrollSeconds"))
                {
                    int rounded = (int)Math.Round(rotVal);
                    rotateSeconds = rounded <= 0 ? 0 : Math.Clamp(rounded, 4, 30);
                }

                if (el.TryGetProperty("withinHours", out var whEl) && TryGetFiniteNumber(whEl, out double whVal))
                {
                    withinHours = Math.Clamp((int)Math.Round(whVal), 0, 168);
                }

                if (el.TryGetProperty("pinnable", out var pinEl) && pinEl.ValueKind == JsonValueKind.True)
                {
                    feedPinnable = true;
                }

                if (TryGetNumericProperty(el, out double maxItVal, "maxItems", "limit"))
                {
                    feedMaxItems = Math.Clamp((int)Math.Round(maxItVal), 3, 30);
                }

                if (TryGetNumericProperty(el, out double ippVal, "itemsPerPage", "pageSize"))
                {
                    feedItemsPerPage = Math.Clamp((int)Math.Round(ippVal), 1, 8);
                }

                emptyText = el.TryGetProperty("emptyText", out var fetEl) && fetEl.ValueKind == JsonValueKind.String
                    ? StripControlChars(fetEl.GetString() ?? "暂无资讯")
                    : "暂无资讯";

                ctx.DerivedCaps.Add("network");
                ctx.DerivedCaps.Add("openHttps");
                break;
            }

            case MagicNodeKind.Sparkline:
                sparkVal = CompileRequiredDynamic(el, "values", ptr, false, false, false, ctx);
                sizeNum = el.TryGetProperty("height", out var shEl) && TryGetFiniteNumber(shEl, out var shv) ? Math.Clamp(shv, 24, 80) : 40;
                break;

            case MagicNodeKind.Spacer:
                sizeNum = el.TryGetProperty("size", out var spSz) && TryGetFiniteNumber(spSz, out var ssv) ? Math.Clamp(ssv, 2, 24) : 6;
                break;

            case MagicNodeKind.Divider:
                break;
        }

        var plan = new MagicNodePlan(
            Id: id,
            Kind: kind,
            Gap: gap,
            Padding: padding,
            Columns: columns,
            Align: align,
            Grow: grow,
            Text: textVal,
            Subtext: subtextVal,
            Unit: unitVal,
            Icon: iconVal,
            Role: role,
            Tone: toneVal,
            ButtonVariant: btnVariant,
            MaxLines: maxLines,
            Value: valueVal,
            Max: maxVal,
            Size: sizeNum,
            Checked: checkedVal,
            Placeholder: placeholder,
            MaxLength: maxLength,
            ClearOnSubmit: clearOnSubmit,
            ItemsStateKey: itemsKey,
            EmptyText: emptyText,
            RowText: rowTextVal,
            RightText: rightTextVal,
            SparklineValues: sparkVal,
            OnClick: onClick,
            OnChange: onChange,
            OnSubmit: onSubmit,
            OnToggle: onToggle,
            OnRemove: onRemove,
            Children: children,
            FeedSources: feedSources,
            RotateSeconds: rotateSeconds,
            WithinHours: withinHours,
            FeedPinnable: feedPinnable,
            FeedMaxItems: feedMaxItems,
            FeedItemsPerPage: feedItemsPerPage);

        ctx.NodesById[id] = plan;
        return plan;
    }

    private static MagicDynamicValue? CompileRequiredDynamic(
        JsonElement parent,
        string propName,
        string parentPtr,
        bool allowItem,
        bool allowEventText,
        bool allowEventChecked,
        CompileContext ctx)
    {
        if (!parent.TryGetProperty(propName, out var el))
        {
            ctx.Issues.Add(new("MISSING_PROPERTY", $"{parentPtr}.{propName}", $"缺少必填属性 '{propName}'"));
            return null;
        }
        return CompileDynamic(el, $"{parentPtr}.{propName}", allowItem, allowEventText, allowEventChecked, ctx);
    }

    private static MagicDynamicValue? CompileDynamic(
        JsonElement el,
        string ptr,
        bool allowItem,
        bool allowEventText,
        bool allowEventChecked,
        CompileContext ctx)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("expr", out var exprEl) && exprEl.ValueKind == JsonValueKind.String)
            {
                if (++ctx.ExprCount > MaxExpressions)
                {
                    ctx.Issues.Add(new("MAX_EXPRESSIONS_EXCEEDED", ptr, $"表达式总数超过上限 ({MaxExpressions})"));
                    return null;
                }
                string raw = exprEl.GetString() ?? string.Empty;
                if (!MagicExpressionEngine.TryCompile(raw, allowItem, allowEventText, allowEventChecked, out var compiled, out var err) || compiled is null)
                {
                    ctx.Issues.Add(new("INVALID_EXPRESSION", ptr, err));
                    return null;
                }
                if (compiled.TickRequirement > ctx.TickRequirement)
                    ctx.TickRequirement = compiled.TickRequirement;
                if (compiled.UsesClock) ctx.DerivedCaps.Add("clock");
                if (compiled.UsesNetwork) ctx.DerivedCaps.Add("network");
                return new MagicDynamicValue(true, null, compiled);
            }
            ctx.Issues.Add(new("INVALID_DYNAMIC_VALUE", ptr, "动态对象必须包含字符串字段 'expr'"));
            return null;
        }

        if (TryReadScalar(el, out _, out var scalar))
        {
            return new MagicDynamicValue(false, scalar, null);
        }

        ctx.Issues.Add(new("INVALID_VALUE", ptr, "属性值必须为字面量或 {\"expr\":\"...\"}"));
        return null;
    }

    private static ImmutableArray<MagicActionSpec> CompileActions(
        JsonElement parent,
        string propName,
        string parentPtr,
        bool allowItem,
        bool allowEventText,
        bool allowEventChecked,
        bool allowClipboardAndUrl,
        CompileContext ctx)
    {
        string ptr = $"{parentPtr}.{propName}";
        if (!parent.TryGetProperty(propName, out var arrEl) || arrEl.ValueKind != JsonValueKind.Array)
        {
            ctx.Issues.Add(new("MISSING_ACTIONS", ptr, $"交互属性 '{propName}' 必须为动作数组"));
            return ImmutableArray<MagicActionSpec>.Empty;
        }

        var list = ImmutableArray.CreateBuilder<MagicActionSpec>();
        int idx = 0;
        foreach (var actEl in arrEl.EnumerateArray())
        {
            string aPtr = $"{ptr}[{idx}]";
            if (++idx > MaxActionsPerTrigger)
            {
                ctx.Issues.Add(new("MAX_ACTIONS_EXCEEDED", ptr, $"单次触发动作不能超过 {MaxActionsPerTrigger} 个"));
                break;
            }
            if (actEl.ValueKind != JsonValueKind.Object)
            {
                ctx.Issues.Add(new("INVALID_ACTION", aPtr, "动作必须为对象"));
                continue;
            }

            string opStr = GetString(actEl, "op");
            if (!TryParseActionOp(opStr, out var op))
            {
                ctx.Issues.Add(new("UNKNOWN_ACTION_OP", $"{aPtr}.op", $"不支持的动作 '{opStr}'"));
                continue;
            }

            string rawTarget = GetString(actEl, "target");
            string? targetKey = null;
            string? targetField = null;
            if (!string.IsNullOrEmpty(rawTarget))
            {
                var parts = rawTarget.Split('.', 2);
                targetKey = parts[0];
                if (parts.Length == 2) targetField = parts[1];
            }

            switch (op)
            {
                case MagicActionOp.Set:
                {
                    if (string.IsNullOrEmpty(targetKey) || !ctx.StateSpecs.ContainsKey(targetKey))
                        ctx.Issues.Add(new("UNKNOWN_STATE_TARGET", $"{aPtr}.target", $"未知状态目标 '{rawTarget}'"));
                    var val = CompileRequiredDynamic(actEl, "value", aPtr, allowItem, allowEventText, allowEventChecked, ctx);
                    list.Add(new MagicActionSpec(op, targetKey, targetField, Value: val));
                    break;
                }
                case MagicActionOp.Increment:
                {
                    if (string.IsNullOrEmpty(targetKey) || !ctx.StateSpecs.ContainsKey(targetKey))
                        ctx.Issues.Add(new("UNKNOWN_STATE_TARGET", $"{aPtr}.target", $"未知数值状态目标 '{rawTarget}'"));
                    var by = actEl.TryGetProperty("by", out var byEl)
                        ? CompileDynamic(byEl, $"{aPtr}.by", allowItem, allowEventText, allowEventChecked, ctx)
                        : new MagicDynamicValue(false, 1.0, null);
                    list.Add(new MagicActionSpec(op, targetKey, targetField, By: by));
                    break;
                }
                case MagicActionOp.Toggle:
                {
                    if (string.IsNullOrEmpty(targetKey) || !ctx.StateSpecs.ContainsKey(targetKey))
                        ctx.Issues.Add(new("UNKNOWN_STATE_TARGET", $"{aPtr}.target", $"未知布尔状态目标 '{rawTarget}'"));
                    list.Add(new MagicActionSpec(op, targetKey, targetField));
                    break;
                }
                case MagicActionOp.CycleChoice:
                case MagicActionOp.RandomPick:
                {
                    if (string.IsNullOrEmpty(targetKey) || !ctx.StateSpecs.ContainsKey(targetKey))
                        ctx.Issues.Add(new("UNKNOWN_STATE_TARGET", $"{aPtr}.target", $"未知状态目标 '{rawTarget}'"));
                    var choices = ImmutableArray.CreateBuilder<object>();
                    if (actEl.TryGetProperty("choices", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in chEl.EnumerateArray().Take(32))
                        {
                            if (TryReadScalar(c, out _, out var sv)) choices.Add(sv);
                        }
                    }
                    if (choices.Count == 0)
                        ctx.Issues.Add(new("EMPTY_CHOICES", $"{aPtr}.choices", "choices 不能为空"));
                    list.Add(new MagicActionSpec(op, targetKey, targetField, Choices: choices.ToImmutable()));
                    break;
                }
                case MagicActionOp.AppendItem:
                {
                    if (string.IsNullOrEmpty(targetKey) || !ctx.StateSpecs.TryGetValue(targetKey, out var ls) || ls.Kind != MagicValueKind.List)
                        ctx.Issues.Add(new("INVALID_LIST_TARGET", $"{aPtr}.target", $"appendItem 目标 '{rawTarget}' 必须为 list 状态"));
                    MagicDynamicValue? val = actEl.TryGetProperty("value", out var vEl)
                        ? CompileDynamic(vEl, $"{aPtr}.value", allowItem, allowEventText, allowEventChecked, ctx)
                        : null;
                    ImmutableDictionary<string, MagicDynamicValue>? fieldMap = null;
                    if (actEl.TryGetProperty("fields", out var fEl) && fEl.ValueKind == JsonValueKind.Object)
                    {
                        var fb = ImmutableDictionary.CreateBuilder<string, MagicDynamicValue>(StringComparer.Ordinal);
                        foreach (var fp in fEl.EnumerateObject())
                        {
                            var compiledField = CompileDynamic(fp.Value, $"{aPtr}.fields.{fp.Name}", allowItem, allowEventText, allowEventChecked, ctx);
                            if (compiledField is not null) fb[fp.Name] = compiledField;
                        }
                        fieldMap = fb.ToImmutable();
                    }
                    if (val is null && (fieldMap is null || fieldMap.Count == 0))
                        ctx.Issues.Add(new("MISSING_APPEND_PAYLOAD", aPtr, "appendItem 必须提供 value 或 fields"));
                    list.Add(new MagicActionSpec(op, targetKey, Value: val, Fields: fieldMap));
                    break;
                }
                case MagicActionOp.ToggleItem:
                case MagicActionOp.RemoveItem:
                case MagicActionOp.ClearCompleted:
                {
                    if (string.IsNullOrEmpty(targetKey) || !ctx.StateSpecs.TryGetValue(targetKey, out var ls) || ls.Kind != MagicValueKind.List)
                        ctx.Issues.Add(new("INVALID_LIST_TARGET", $"{aPtr}.target", $"列表动作目标 '{rawTarget}' 必须为 list 状态"));
                    list.Add(new MagicActionSpec(op, targetKey));
                    break;
                }
                case MagicActionOp.TimerStart:
                case MagicActionOp.TimerPause:
                case MagicActionOp.TimerToggle:
                case MagicActionOp.TimerReset:
                {
                    if (string.IsNullOrEmpty(targetKey) || !ctx.StateSpecs.TryGetValue(targetKey, out var ts) || ts.Kind != MagicValueKind.Timer)
                        ctx.Issues.Add(new("INVALID_TIMER_TARGET", $"{aPtr}.target", $"计时器动作目标 '{rawTarget}' 必须为 timer 状态"));
                    ctx.DerivedCaps.Add("clock");
                    list.Add(new MagicActionSpec(op, targetKey));
                    break;
                }
                case MagicActionOp.TimerSet:
                {
                    if (string.IsNullOrEmpty(targetKey) || !ctx.StateSpecs.TryGetValue(targetKey, out var ts) || ts.Kind != MagicValueKind.Timer)
                        ctx.Issues.Add(new("INVALID_TIMER_TARGET", $"{aPtr}.target", $"timerSet 目标 '{rawTarget}' 必须为 timer 状态"));
                    var sec = CompileRequiredDynamic(actEl, "seconds", aPtr, allowItem, allowEventText, allowEventChecked, ctx);
                    ctx.DerivedCaps.Add("clock");
                    list.Add(new MagicActionSpec(op, targetKey, Seconds: sec));
                    break;
                }
                case MagicActionOp.RefreshSource:
                {
                    string srcId = GetString(actEl, "source");
                    if (string.IsNullOrEmpty(srcId) || !ctx.DataSources.ContainsKey(srcId))
                        ctx.Issues.Add(new("UNKNOWN_SOURCE", $"{aPtr}.source", $"未知数据源 '{srcId}'"));
                    ctx.DerivedCaps.Add("network");
                    list.Add(new MagicActionSpec(op, SourceId: srcId));
                    break;
                }
                case MagicActionOp.CopyText:
                {
                    if (!allowClipboardAndUrl)
                        ctx.Issues.Add(new("ACTION_NOT_ALLOWED", aPtr, "copyText 仅允许用于 button / iconButton 点击事件"));
                    var txt = CompileRequiredDynamic(actEl, "text", aPtr, allowItem, allowEventText, allowEventChecked, ctx);
                    ctx.DerivedCaps.Add("clipboardWrite");
                    list.Add(new MagicActionSpec(op, Text: txt));
                    break;
                }
                case MagicActionOp.OpenUrl:
                {
                    if (!allowClipboardAndUrl)
                        ctx.Issues.Add(new("ACTION_NOT_ALLOWED", aPtr, "openUrl 仅允许用于 button / iconButton 点击事件"));
                    string rawUrl = GetString(actEl, "url");
                    if (TryValidatePublicHttpsUri(rawUrl, out var uri, out var err) ||
                        (MagicLanBroker.IsLanUrlCandidate(rawUrl) && MagicLanBroker.TryValidateLanUri(rawUrl, ctx.OwnLocalApiPort, out uri, out err)))
                    {
                        ctx.DerivedCaps.Add("openHttps");
                        ctx.RegisterApprovedUrl(uri);
                        list.Add(new MagicActionSpec(op, OpenUrl: uri));
                    }
                    else
                    {
                        ctx.Issues.Add(new("INVALID_OPEN_URL", $"{aPtr}.url", err));
                    }
                    break;
                }
                case MagicActionOp.HttpRequest:
                {
                    if (!allowClipboardAndUrl)
                        ctx.Issues.Add(new("ACTION_NOT_ALLOWED", aPtr, "httpRequest 仅允许用于 button / iconButton 点击事件"));
                    string method = GetString(actEl, "method").Trim().ToUpperInvariant();
                    if (string.IsNullOrEmpty(method)) method = "POST";
                    if (method is not ("GET" or "POST"))
                    {
                        ctx.Issues.Add(new("INVALID_HTTP_METHOD", $"{aPtr}.method", "httpRequest 仅允许 GET 或 POST"));
                        break;
                    }
                    string rawUrl = GetString(actEl, "url").Trim();
                    if (!MagicLoopbackBroker.TryValidateLoopbackUri(rawUrl, ctx.OwnLocalApiPort, out var uri, out var pathPrefix, out var lbErr))
                    {
                        ctx.Issues.Add(new("INVALID_LOOPBACK_URL", $"{aPtr}.url", lbErr));
                        break;
                    }
                    string? bodyJson = null;
                    if (actEl.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind != JsonValueKind.Null)
                    {
                        bodyJson = bodyEl.ValueKind == JsonValueKind.String ? bodyEl.GetString() : bodyEl.GetRawText();
                        if (bodyJson is not null && Encoding.UTF8.GetByteCount(bodyJson) > MagicLoopbackBroker.MaxActionBodyBytes)
                        {
                            ctx.Issues.Add(new("HTTP_BODY_TOO_LARGE", $"{aPtr}.body", "请求体超过安全上限"));
                            break;
                        }
                    }
                    ctx.DerivedCaps.Add("loopback");
                    ctx.RegisterLoopbackGrant(uri.Port, method, pathPrefix);
                    list.Add(new MagicActionSpec(op, HttpMethod: method, HttpUrl: rawUrl, HttpBodyJson: bodyJson));
                    break;
                }
                case MagicActionOp.MediaControl:
                {
                    if (!allowClipboardAndUrl)
                        ctx.Issues.Add(new("ACTION_NOT_ALLOWED", aPtr, "mediaControl 仅允许用于 button / iconButton 点击事件"));
                    string cmd = GetString(actEl, "command").Trim();
                    string normCmd = cmd.ToLowerInvariant() switch
                    {
                        "play" => "play",
                        "pause" => "pause",
                        "stop" => "stop",
                        "next" or "skipnext" => "next",
                        "prev" or "previous" or "skipprevious" => "prev",
                        "playpause" or "toggle" => "playPause",
                        _ => string.Empty
                    };
                    if (string.IsNullOrEmpty(normCmd))
                    {
                        ctx.Issues.Add(new("INVALID_MEDIA_COMMAND", $"{aPtr}.command", "mediaControl 仅支持 playPause / play / pause / next / prev"));
                        break;
                    }
                    ctx.DerivedCaps.Add("mediaControl");
                    list.Add(new MagicActionSpec(op, MediaCommand: normCmd));
                    break;
                }
                case MagicActionOp.OpenXLogin:
                {
                    if (!allowClipboardAndUrl)
                        ctx.Issues.Add(new("ACTION_NOT_ALLOWED", aPtr, "openXLogin 仅允许用于 button / iconButton 点击事件"));
                    ctx.DerivedCaps.Add("network");
                    list.Add(new MagicActionSpec(op));
                    break;
                }
            }
        }

        return list.ToImmutable();
    }

    public static bool TryValidatePublicHttpsUri(string? raw, out Uri uri, out string error)
    {
        uri = null!;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 512)
        {
            error = "URL 不能为空且长度不超过 512 字符";
            return false;
        }
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var parsed) || parsed is null)
        {
            error = "URL 格式非法";
            return false;
        }
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "安全边界仅允许 https:// 协议";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "URL 禁止包含用户信息";
            return false;
        }
        if (!parsed.IsDefaultPort && parsed.Port != 443)
        {
            error = "安全边界仅允许默认 443 端口";
            return false;
        }
        if (!MagicSourceBroker.IsPublicHostname(parsed.DnsSafeHost))
        {
            error = $"禁止访问本机/内网或 IP 字面量地址：{parsed.DnsSafeHost}";
            return false;
        }

        uri = parsed;
        return true;
    }

    public static bool TryParseJsonPath(string? raw, out ImmutableArray<MagicJsonPathSegment> segments, out string error)
    {
        segments = ImmutableArray<MagicJsonPathSegment>.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "JSONPath 不能为空";
            return false;
        }
        string s = raw.Trim();
        if (s[0] != '$')
        {
            error = "JSONPath 必须以 '$' 开头";
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<MagicJsonPathSegment>();
        int i = 1;
        while (i < s.Length)
        {
            if (builder.Count >= 8)
            {
                error = "JSONPath 路径段数不能超过 8 段";
                return false;
            }
            if (s[i] == '.')
            {
                i++;
                int start = i;
                while (i < s.Length && s[i] != '.' && s[i] != '[') i++;
                string prop = s[start..i];
                if (prop.Length == 0 || prop.Contains('*'))
                {
                    error = $"不支持的 JSONPath 属性段：{raw}";
                    return false;
                }
                builder.Add(new MagicJsonPathSegment(prop, null));
            }
            else if (s[i] == '[')
            {
                i++;
                int end = s.IndexOf(']', i);
                if (end < 0)
                {
                    error = "JSONPath 下标缺少 ']'";
                    return false;
                }
                string idxStr = s[i..end].Trim();
                if (!int.TryParse(idxStr, out int idx) || idx < 0 || idx > 99)
                {
                    error = "JSONPath 数组下标仅支持 0..99 整数";
                    return false;
                }
                builder.Add(new MagicJsonPathSegment(null, idx));
                i = end + 1;
            }
            else
            {
                error = $"JSONPath 语法非法：{raw}";
                return false;
            }
        }

        segments = builder.ToImmutable();
        return true;
    }

    private static string BuildNormalizedManifestJson(
        JsonElement rootEl,
        Guid assignedWidgetId,
        MagicSize size,
        MagicSurface surface,
        MagicTopBarSlot topBarSlot,
        string normalizedIcon,
        out string formattedJson)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in rootEl.EnumerateObject())
        {
            if (prop.Name is "id" or "sizePreset" or "icon" or "surface" or "topBarSlot") continue;
            dict[prop.Name] = prop.Value;
        }

        var ordered = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schemaVersion"] = "magic-widget-v1",
            ["id"] = assignedWidgetId.ToString("N"),
            ["surface"] = surface.ToString().ToLowerInvariant(),
            ["sizePreset"] = size.ToPresetString(),
            ["icon"] = normalizedIcon
        };
        if (surface == MagicSurface.TopBar)
            ordered["topBarSlot"] = "center";

        foreach (var (k, v) in dict)
        {
            if (k is "schemaVersion" or "id" or "sizePreset" or "icon" or "surface" or "topBarSlot") continue;
            ordered[k] = v;
        }

        formattedJson = JsonSerializer.Serialize(ordered, PrettyOptions);
        return JsonSerializer.Serialize(ordered);
    }

    private static readonly Regex WideTextKeywordRegex = new(
        @"歌词|小说|阅读|听书|书架|章节|字幕|提词|朗读|lyric|novel|reader|caption|book|story|chapter|passage",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// #303: Automatically detects lyric / novel / long-form text TopBar widgets that are allowed to
    /// expand up to 80% of the centered TopBar width while keeping compact status widgets restrained.
    /// </summary>
    internal static bool DetectWideTextTopBar(
        MagicSurface surface,
        string title,
        string? subtitle,
        MagicNodePlan root,
        ImmutableDictionary<string, MagicStateKeySpec> stateSpecs,
        string rawJson)
    {
        if (surface != MagicSurface.TopBar) return false;

        if (rawJson.Contains("currentLyric", StringComparison.OrdinalIgnoreCase))
            return true;

        if (WideTextKeywordRegex.IsMatch(title) || (!string.IsNullOrWhiteSpace(subtitle) && WideTextKeywordRegex.IsMatch(subtitle)))
            return true;

        foreach (var key in stateSpecs.Keys)
        {
            if (WideTextKeywordRegex.IsMatch(key))
                return true;
        }

        bool hasWideKeywordInTree = false;
        bool hasGrowingDynamicText = false;
        bool hasNumericStatusWidget = false;
        int dynamicTextCount = 0;

        void Walk(MagicNodePlan node)
        {
            if (WideTextKeywordRegex.IsMatch(node.Id))
                hasWideKeywordInTree = true;
            if (node.Text is { IsExpression: false, LiteralValue: string lit } && WideTextKeywordRegex.IsMatch(lit))
                hasWideKeywordInTree = true;

            if (node.Kind == MagicNodeKind.Text && node.Text?.IsExpression == true)
            {
                dynamicTextCount++;
                if (node.Grow > 0) hasGrowingDynamicText = true;
            }
            else if (node.Kind is MagicNodeKind.Metric or MagicNodeKind.ProgressBar or MagicNodeKind.ProgressRing or MagicNodeKind.Sparkline)
            {
                hasNumericStatusWidget = true;
            }

            if (!node.Children.IsDefaultOrEmpty)
            {
                foreach (var c in node.Children) Walk(c);
            }
        }

        Walk(root);
        if (hasWideKeywordInTree) return true;
        if (hasGrowingDynamicText && !hasNumericStatusWidget && dynamicTextCount >= 1) return true;
        return false;
    }

    private static bool TryExtractSourceFeedBinding(
        JsonElement el,
        ImmutableDictionary<string, MagicDataSourceSpec> dataSources,
        ImmutableDictionary<string, MagicStateKeySpec> stateSpecs,
        out string sourceId)
    {
        sourceId = string.Empty;
        if (!el.TryGetProperty("items", out var itemsEl)) return false;

        string raw = string.Empty;
        if (itemsEl.ValueKind == JsonValueKind.String)
            raw = (itemsEl.GetString() ?? string.Empty).Trim();
        else if (itemsEl.ValueKind == JsonValueKind.Object &&
                 itemsEl.TryGetProperty("expr", out var exprEl) &&
                 exprEl.ValueKind == JsonValueKind.String)
            raw = (exprEl.GetString() ?? string.Empty).Trim();

        if (raw.Length == 0) return false;

        // Pattern 1: "source.<id>.items" or "source.<id>"
        if (raw.StartsWith("source.", StringComparison.Ordinal))
        {
            var parts = raw.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && dataSources.ContainsKey(parts[1]))
            {
                sourceId = parts[1];
                return true;
            }
        }

        // Pattern 2: direct dataSource id when not a state list key
        if (!stateSpecs.ContainsKey(raw) && dataSources.ContainsKey(raw))
        {
            sourceId = raw;
            return true;
        }

        return false;
    }

    private static bool TryGetNumericProperty(JsonElement el, out double val, params string[] names)
    {
        foreach (string n in names)
        {
            if (el.TryGetProperty(n, out var prop) && TryGetFiniteNumber(prop, out val))
                return true;
        }
        val = 0;
        return false;
    }

    private static string ComputeSha256Hex(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static MagicResult<MagicCompiledPlan> Fail(ImmutableArray<MagicIssue>.Builder issues)
    {
        var arr = issues.ToImmutable();
        string msg = arr.Length > 0 ? arr[0].Message : "清单校验失败";
        return new MagicResult<MagicCompiledPlan>(MagicOutcome.Invalid, null, msg, arr);
    }

    private static bool TryParseNodeKind(string s, out MagicNodeKind kind)
    {
        switch (s)
        {
            case "vstack": kind = MagicNodeKind.VStack; return true;
            case "hstack": kind = MagicNodeKind.HStack; return true;
            case "grid": kind = MagicNodeKind.Grid; return true;
            case "card": kind = MagicNodeKind.Card; return true;
            case "icon": kind = MagicNodeKind.Icon; return true;
            case "text": kind = MagicNodeKind.Text; return true;
            case "badge": kind = MagicNodeKind.Badge; return true;
            case "metric": kind = MagicNodeKind.Metric; return true;
            case "progressBar": kind = MagicNodeKind.ProgressBar; return true;
            case "progressRing": kind = MagicNodeKind.ProgressRing; return true;
            case "button": kind = MagicNodeKind.Button; return true;
            case "iconButton": kind = MagicNodeKind.IconButton; return true;
            case "toggle": kind = MagicNodeKind.Toggle; return true;
            case "textInput": kind = MagicNodeKind.TextInput; return true;
            case "checklist": kind = MagicNodeKind.Checklist; return true;
            case "list": kind = MagicNodeKind.List; return true;
            case "feed":
            case "ticker":
            case "feedList":
            case "feedlist":
                kind = MagicNodeKind.Feed; return true;
            case "sparkline": kind = MagicNodeKind.Sparkline; return true;
            case "spacer": kind = MagicNodeKind.Spacer; return true;
            case "divider": kind = MagicNodeKind.Divider; return true;
            default: kind = default; return false;
        }
    }

    private static bool TryParseActionOp(string s, out MagicActionOp op)
    {
        switch (s)
        {
            case "set": op = MagicActionOp.Set; return true;
            case "increment": op = MagicActionOp.Increment; return true;
            case "toggle": op = MagicActionOp.Toggle; return true;
            case "cycleChoice": op = MagicActionOp.CycleChoice; return true;
            case "randomPick": op = MagicActionOp.RandomPick; return true;
            case "appendItem": op = MagicActionOp.AppendItem; return true;
            case "toggleItem": op = MagicActionOp.ToggleItem; return true;
            case "removeItem": op = MagicActionOp.RemoveItem; return true;
            case "clearCompleted": op = MagicActionOp.ClearCompleted; return true;
            case "timerStart": op = MagicActionOp.TimerStart; return true;
            case "timerPause": op = MagicActionOp.TimerPause; return true;
            case "timerToggle": op = MagicActionOp.TimerToggle; return true;
            case "timerReset": op = MagicActionOp.TimerReset; return true;
            case "timerSet": op = MagicActionOp.TimerSet; return true;
            case "refreshSource": op = MagicActionOp.RefreshSource; return true;
            case "copyText": op = MagicActionOp.CopyText; return true;
            case "openUrl": op = MagicActionOp.OpenUrl; return true;
            case "httpRequest": op = MagicActionOp.HttpRequest; return true;
            case "mediaControl": op = MagicActionOp.MediaControl; return true;
            case "openXLogin": op = MagicActionOp.OpenXLogin; return true;
            default: op = default; return false;
        }
    }

    private static MagicAlign ParseAlign(string s) => s.ToLowerInvariant() switch
    {
        "start" => MagicAlign.Start,
        "center" => MagicAlign.Center,
        "end" => MagicAlign.End,
        "spacebetween" => MagicAlign.SpaceBetween,
        _ => MagicAlign.Stretch
    };

    private static MagicTextRole ParseTextRole(string s) => s.ToLowerInvariant() switch
    {
        "caption" => MagicTextRole.Caption,
        "heading" => MagicTextRole.Heading,
        "title" => MagicTextRole.Title,
        _ => MagicTextRole.Body
    };

    private static MagicButtonVariant ParseButtonVariant(string s) => s.ToLowerInvariant() switch
    {
        "primary" => MagicButtonVariant.Primary,
        "subtle" => MagicButtonVariant.Subtle,
        "danger" => MagicButtonVariant.Danger,
        _ => MagicButtonVariant.Glass
    };

    private static bool TryReadScalar(JsonElement el, out MagicValueKind kind, out object val)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                kind = MagicValueKind.String;
                string s = StripControlChars(el.GetString() ?? string.Empty);
                val = s.Length > MaxStringLen ? s[..MaxStringLen] : s;
                return true;
            case JsonValueKind.Number when TryGetFiniteNumber(el, out var d):
                kind = MagicValueKind.Number;
                val = Math.Clamp(d, -1e12, 1e12);
                return true;
            case JsonValueKind.True:
                kind = MagicValueKind.Boolean;
                val = true;
                return true;
            case JsonValueKind.False:
                kind = MagicValueKind.Boolean;
                val = false;
                return true;
            default:
                kind = MagicValueKind.String;
                val = string.Empty;
                return false;
        }
    }

    private static bool TryReadScalarOrTypeName(JsonElement el, out MagicValueKind kind, out object defaultVal)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString() ?? string.Empty;
            if (s == "number") { kind = MagicValueKind.Number; defaultVal = 0.0; return true; }
            if (s == "boolean") { kind = MagicValueKind.Boolean; defaultVal = false; return true; }
            if (s == "string") { kind = MagicValueKind.String; defaultVal = string.Empty; return true; }
        }
        return TryReadScalar(el, out kind, out defaultVal);
    }

    internal static object CoerceScalar(object value, MagicValueKind targetKind) => targetKind switch
    {
        MagicValueKind.Number => Math.Clamp(MagicExpressionEngine.ToDouble(value), -1e12, 1e12),
        MagicValueKind.Boolean => MagicExpressionEngine.ToBool(value),
        _ => StripControlChars(MagicExpressionEngine.ToDisplayString(value))
    };

    internal static object DefaultFor(MagicValueKind kind) => kind switch
    {
        MagicValueKind.Number => 0.0,
        MagicValueKind.Boolean => false,
        _ => string.Empty
    };

    internal static string StripControlChars(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c == '\t' || c == '\n' || !char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool TryGetFiniteNumber(JsonElement el, out double val)
    {
        val = 0;
        if (el.ValueKind != JsonValueKind.Number) return false;
        return el.TryGetDouble(out val) && double.IsFinite(val);
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
}
