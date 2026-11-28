using System.Collections.Immutable;
using TaoView.Models;

namespace TaoView.Services.Magic;

internal enum MagicValueKind { String, Number, Boolean, Object, List, Timer }
internal enum MagicTimerMode { Countdown, Stopwatch }

internal sealed record MagicStateFieldSpec(string Name, MagicValueKind Kind, object DefaultValue);

internal sealed record MagicStateKeySpec(
    string Key,
    MagicValueKind Kind,
    object DefaultValue,
    MagicValueKind? ListElementKind = null,
    ImmutableArray<MagicStateFieldSpec> RecordFields = default,
    MagicTimerMode TimerMode = MagicTimerMode.Countdown,
    int TimerDurationSeconds = 1500,
    bool TimerAutoStart = false);

internal sealed record MagicJsonPathSegment(string? PropertyName, int? ArrayIndex);

internal sealed record MagicSourceFieldSpec(
    string FieldKey,
    string RawPath,
    ImmutableArray<MagicJsonPathSegment> Segments,
    MagicValueKind Kind,
    object DefaultValue);

internal enum MagicDataSourceFormat { Json, Rss }
internal enum MagicDataSourceKind { PublicHttps, LoopbackHttp, BuiltinSmtc, LanHttp, BuiltinXTimeline }

internal sealed record MagicFeedItemRecord(
    string SourceId,
    string ItemKey,
    string Title,
    Uri? ValidatedUrl,
    DateTimeOffset? PublishedUtc,
    string? SourceName);

internal sealed record MagicDataSourceSpec(
    string Id,
    Uri Url,
    int RefreshSeconds,
    ImmutableArray<MagicSourceFieldSpec> Fields,
    string? RawSeriesPath,
    ImmutableArray<MagicJsonPathSegment> SeriesSegments,
    MagicDataSourceFormat Format = MagicDataSourceFormat.Json,
    string? RawItemsPath = null,
    ImmutableArray<MagicJsonPathSegment> ItemsSegments = default,
    ImmutableDictionary<string, ImmutableArray<MagicJsonPathSegment>>? ItemFieldSegments = null,
    MagicDataSourceKind Kind = MagicDataSourceKind.PublicHttps,
    string? RawUrlTemplate = null);

internal sealed record MagicDynamicValue(
    bool IsExpression,
    object? LiteralValue,
    MagicCompiledExpr? Expr);

internal enum MagicActionOp
{
    Set,
    Increment,
    Toggle,
    CycleChoice,
    RandomPick,
    AppendItem,
    ToggleItem,
    RemoveItem,
    ClearCompleted,
    TimerStart,
    TimerPause,
    TimerToggle,
    TimerReset,
    TimerSet,
    RefreshSource,
    CopyText,
    OpenUrl,
    HttpRequest,
    MediaControl,
    OpenXLogin
}

internal sealed record MagicActionSpec(
    MagicActionOp Op,
    string? Target = null,
    string? TargetField = null,
    MagicDynamicValue? Value = null,
    MagicDynamicValue? By = null,
    ImmutableArray<object> Choices = default,
    ImmutableDictionary<string, MagicDynamicValue>? Fields = null,
    MagicDynamicValue? Seconds = null,
    string? SourceId = null,
    MagicDynamicValue? Text = null,
    Uri? OpenUrl = null,
    string? HttpMethod = null,
    string? HttpUrl = null,
    string? HttpBodyJson = null,
    string? MediaCommand = null);

internal sealed record MagicNodePlan(
    string Id,
    MagicNodeKind Kind,
    double Gap = 6,
    double Padding = 0,
    int Columns = 1,
    MagicAlign Align = MagicAlign.Stretch,
    int Grow = 0,
    MagicDynamicValue? Text = null,
    MagicDynamicValue? Subtext = null,
    MagicDynamicValue? Unit = null,
    MagicDynamicValue? Icon = null,
    MagicTextRole Role = MagicTextRole.Body,
    MagicDynamicValue? Tone = null,
    MagicButtonVariant ButtonVariant = MagicButtonVariant.Glass,
    int MaxLines = 1,
    MagicDynamicValue? Value = null,
    MagicDynamicValue? Max = null,
    double Size = 0,
    MagicDynamicValue? Checked = null,
    string? Placeholder = null,
    int MaxLength = 120,
    bool ClearOnSubmit = true,
    string? ItemsStateKey = null,
    string? EmptyText = null,
    MagicDynamicValue? RowText = null,
    MagicDynamicValue? RightText = null,
    MagicDynamicValue? SparklineValues = null,
    ImmutableArray<MagicActionSpec> OnClick = default,
    ImmutableArray<MagicActionSpec> OnChange = default,
    ImmutableArray<MagicActionSpec> OnSubmit = default,
    ImmutableArray<MagicActionSpec> OnToggle = default,
    ImmutableArray<MagicActionSpec> OnRemove = default,
    ImmutableArray<MagicNodePlan> Children = default,
    ImmutableArray<string> FeedSources = default,
    int RotateSeconds = 8,
    int WithinHours = 0,
    bool FeedPinnable = false,
    int FeedMaxItems = 20,
    int FeedItemsPerPage = 0);

internal enum MagicTickRequirement { None, LowFreq15s, HighFreq1Hz }

internal sealed record MagicCompiledPlan(
    Guid WidgetId,
    string Digest,
    string CanonicalManifestJson,
    string FormattedManifestJson,
    string Title,
    string? Subtitle,
    string Icon,
    MagicSize Size,
    string AccentColor,
    MagicPermissions Permissions,
    ImmutableDictionary<string, MagicStateKeySpec> StateSpecs,
    ImmutableDictionary<string, MagicDataSourceSpec> DataSources,
    MagicNodePlan Root,
    ImmutableDictionary<string, MagicNodePlan> NodesById,
    MagicTickRequirement BaseTickRequirement,
    bool HasTimers,
    MagicSurface Surface = MagicSurface.Widget,
    MagicTopBarSlot TopBarSlot = MagicTopBarSlot.Center,
    MagicDockItemSpec? DockSpec = null,
    bool HasFastLocalSources = false,
    bool HideWhenIdle = false,
    MagicDynamicValue? ActiveWhen = null,
    bool IsWideTextTopBar = false);

internal sealed class MagicTimerValue
{
    public MagicTimerMode Mode { get; set; } = MagicTimerMode.Countdown;
    public int DurationSeconds { get; set; } = 1500;
    public double AccumulatedSeconds { get; set; }
    public bool IsRunning { get; set; }
    public long? StartedUtcUnixMs { get; set; }

    public MagicTimerValue Clone() => new()
    {
        Mode = Mode,
        DurationSeconds = DurationSeconds,
        AccumulatedSeconds = AccumulatedSeconds,
        IsRunning = IsRunning,
        StartedUtcUnixMs = StartedUtcUnixMs
    };

    public double GetElapsedSeconds(DateTimeOffset nowUtc)
    {
        double total = AccumulatedSeconds;
        if (IsRunning && StartedUtcUnixMs.HasValue)
        {
            double delta = (nowUtc.ToUnixTimeMilliseconds() - StartedUtcUnixMs.Value) / 1000.0;
            if (delta > 0) total += delta;
        }
        if (Mode == MagicTimerMode.Countdown)
        {
            return Math.Clamp(total, 0, Math.Max(0, DurationSeconds));
        }
        return Math.Clamp(total, 0, 31_536_000);
    }

    public double GetRemainingSeconds(DateTimeOffset nowUtc)
    {
        if (Mode != MagicTimerMode.Countdown) return 0;
        return Math.Clamp(DurationSeconds - GetElapsedSeconds(nowUtc), 0, Math.Max(0, DurationSeconds));
    }

    public bool CheckCountdownCompletion(DateTimeOffset nowUtc)
    {
        if (Mode != MagicTimerMode.Countdown || !IsRunning) return false;
        if (GetRemainingSeconds(nowUtc) <= 0.001)
        {
            AccumulatedSeconds = DurationSeconds;
            IsRunning = false;
            StartedUtcUnixMs = null;
            return true;
        }
        return false;
    }
}

internal sealed class MagicListRow
{
    public Guid RowId { get; set; } = Guid.NewGuid();
    public object? ScalarValue { get; set; }
    public Dictionary<string, object>? Fields { get; set; }

    public MagicListRow Clone() => new()
    {
        RowId = RowId,
        ScalarValue = ScalarValue,
        Fields = Fields is null ? null : new Dictionary<string, object>(Fields, StringComparer.Ordinal)
    };
}

internal sealed record MagicPinnedFeedItem(
    string SourceId,
    string ItemKey,
    string Title,
    string? Url,
    DateTimeOffset? PublishedUtc,
    string? SourceName,
    DateTimeOffset PinnedAtUtc);

internal sealed class MagicWidgetStateBag
{
    public Dictionary<string, object> Values { get; } = new(StringComparer.Ordinal);
    public List<MagicPinnedFeedItem> PinnedFeedItems { get; } = new();

    public MagicWidgetStateBag Clone()
    {
        var copy = new MagicWidgetStateBag();
        foreach (var (k, v) in Values)
        {
            copy.Values[k] = v switch
            {
                MagicTimerValue t => t.Clone(),
                Dictionary<string, object> obj => new Dictionary<string, object>(obj, StringComparer.Ordinal),
                List<MagicListRow> list => list.Select(r => r.Clone()).ToList(),
                _ => v
            };
        }
        copy.PinnedFeedItems.AddRange(PinnedFeedItems);
        return copy;
    }
}

internal sealed class MagicSourceDataSnapshot
{
    public string SourceId { get; init; } = string.Empty;
    public Dictionary<string, object> Fields { get; init; } = new(StringComparer.Ordinal);
    public ImmutableArray<double> Series { get; init; } = ImmutableArray<double>.Empty;
    public ImmutableArray<MagicFeedItemRecord> Items { get; init; } = ImmutableArray<MagicFeedItemRecord>.Empty;
    public bool IsLoading { get; init; }
    public bool IsStale { get; init; }
    public DateTimeOffset? LastSuccessUtc { get; init; }
    public string? LastError { get; init; }
    public int ConsecutiveFailures { get; init; }
    public string? LastResolvedUrl { get; init; }
}

internal sealed class MagicWidgetMeta
{
    public int MetaVersion { get; set; } = 2;
    public string WidgetId { get; set; } = string.Empty;
    public string CardId { get; set; } = string.Empty;
    public long Revision { get; set; } = 1;
    public string Digest { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public string Icon { get; set; } = "Sparkles";
    public string AccentColor { get; set; } = "#3D7FFF";
    public MagicSize Size { get; set; } = MagicSize.Wide17x8;
    public MagicSurface Surface { get; set; } = MagicSurface.Widget;
    public bool Enabled { get; set; } = true;
    public MagicTopBarSlot TopBarSlot { get; set; } = MagicTopBarSlot.Center;
    public int Order { get; set; } = 0;
    public string? DockAssetFile { get; set; }
    public MagicDockFrameStyle DockFrameStyle { get; set; } = MagicDockFrameStyle.Squircle;
    public bool DockIsAnimatedGif { get; set; }
    public string? DockTooltip { get; set; }
    public string? DockBadge { get; set; }
    public MagicProvider Provider { get; set; } = MagicProvider.Auto;
    public string? ProviderVersion { get; set; }
    public string? LastRequirement { get; set; }
    public string? TrippedDigest { get; set; }
    public string? TrippedReason { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed record MagicProcessSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string TempRootDirectory,
    string? StdinUtf8 = null,
    int TimeoutMs = 38_000,
    int MaxStdoutBytes = 393_216,
    int MaxStderrBytes = 16_384,
    IReadOnlyList<string>? AbortOnStderrTokens = null);

internal sealed record MagicProcessResult(
    bool Started,
    bool TimedOut,
    bool Cancelled,
    bool OutputLimitExceeded,
    int? ExitCode,
    string Stdout,
    string Stderr,
    long ElapsedMs,
    string? StartError = null,
    bool AbortedByStderrToken = false,
    string? MatchedAbortToken = null);

internal interface IMagicProcessRunner
{
    Task<MagicProcessResult> RunAsync(MagicProcessSpec spec, CancellationToken ct = default);
}

internal sealed record MagicCliExecutable(
    MagicProvider Provider,
    string DisplayName,
    string ExecutablePath,
    string? UnwrappedNodeExe,
    string? UnwrappedNodeEntryScript,
    Uri InstallUri,
    bool IsNativeExe,
    bool IsSupportedShim,
    bool IsWslWrapped = false,
    string? WslLinuxPath = null);
