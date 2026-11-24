using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace TaoView.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MagicProvider { Auto, Agy, Codex, Claude, Gemini, OpenCode, Kimi }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MagicSize { Square8, Wide17x8, Square17, Tall8x17 }

public enum MagicAvailability
{
    Missing,
    Probing,
    Ready,
    NeedsAuth,
    ShimUnsupported,
    ProbeFailed,
    DisabledByUser
}

public enum MagicPhase
{
    Discovering,
    Starting,
    Generating,
    Extracting,
    Validating,
    Repairing,
    FallingBack,
    PreviewReady,
    Failed,
    Cancelled
}

public enum MagicHealth { Healthy, Degraded, Tripped }
public enum MagicTrigger { Click, Change, Submit, ToggleRow, RemoveRow, OpenFeedItem }
public enum MagicEdit { Hide, Show, Delete, ResetState, Retry, Resize, RefreshSources }

public enum MagicOutcome
{
    Ok,
    Busy,
    Cancelled,
    Unavailable,
    Invalid,
    UnsupportedRequest,
    TimedOut,
    LimitReached,
    StorageFailure,
    NotFound
}

public enum MagicNodeKind
{
    VStack, HStack, Grid, Card,
    Icon, Text, Badge, Metric,
    ProgressBar, ProgressRing,
    Button, IconButton, Toggle, TextInput,
    Checklist, List, Feed, Sparkline,
    Spacer, Divider
}

public enum MagicAlign { Start, Center, End, Stretch, SpaceBetween }
public enum MagicTextRole { Caption, Body, Heading, Title }
public enum MagicTone { Primary, Muted, Accent, Success, Warning, Danger }
public enum MagicButtonVariant { Glass, Primary, Subtle, Danger }

public static class MagicIconCatalog
{
    public static readonly ImmutableHashSet<string> Supported = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "Sparkles", "arrowupright", "calendar", "check", "chevrondown", "chevronleft",
        "chevronright", "chevronup", "cloud", "cloudrain", "cloudsun", "cpu",
        "externallink", "eye", "eyeoff", "folder", "gauge", "image", "key", "keyboard",
        "layers", "layoutgrid", "mappin", "menu", "monitor", "pause", "penline", "play",
        "plus", "power", "refreshcw", "search", "slidershorizontal", "snowflake", "sun",
        "trash2", "volume1", "volume2", "volumex", "windowsstart", "x",
        // New v2.3 everyday DIY vector icons
        "clock", "timer", "flame", "droplet", "heart", "star", "bell",
        "trendingup", "trendingdown", "coins", "copy", "rotateccw", "listtodo",
        // News / feed icons (#205)
        "rss", "globe", "newspaper");
}

public static class MagicSizeExtensions
{
    public static (int SpanCols, int SpanRows) ToGridSpan(this MagicSize size) => size switch
    {
        MagicSize.Square8 => (8, 8),
        MagicSize.Wide17x8 => (17, 8),
        MagicSize.Square17 => (17, 17),
        MagicSize.Tall8x17 => (8, 17),
        _ => (17, 8)
    };

    public static string ToPresetString(this MagicSize size) => size switch
    {
        MagicSize.Square8 => "8x8",
        MagicSize.Wide17x8 => "17x8",
        MagicSize.Square17 => "17x17",
        MagicSize.Tall8x17 => "8x17",
        _ => "17x8"
    };

    public static string ToDisplayLabel(this MagicSize size) => size switch
    {
        MagicSize.Square8 => "8×8 方卡",
        MagicSize.Wide17x8 => "17×8 宽卡",
        MagicSize.Square17 => "17×17 大卡",
        MagicSize.Tall8x17 => "8×17 竖卡",
        _ => "17×8 宽卡"
    };

    public static bool TryParsePreset(string? preset, out MagicSize size)
    {
        switch ((preset ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "8x8": size = MagicSize.Square8; return true;
            case "17x8": size = MagicSize.Wide17x8; return true;
            case "17x17": size = MagicSize.Square17; return true;
            case "8x17": size = MagicSize.Tall8x17; return true;
            default: size = MagicSize.Wide17x8; return false;
        }
    }
}

public sealed record MagicStudioLaunchRequest(Guid? EditWidgetId = null, string? InitialPrompt = null);

public sealed record MagicIssue(string Code, string Pointer, string Message);

public sealed record MagicResult<T>(
    MagicOutcome Outcome,
    T? Value,
    string? ErrorMessage = null,
    ImmutableArray<MagicIssue> Issues = default) where T : class;

public sealed record AgentCliInfo(
    MagicProvider Provider,
    string DisplayName,
    MagicAvailability Availability,
    string? Version,
    string? DisplayPath,
    Uri InstallUri,
    string StatusText);

public sealed record MagicAttempt(
    MagicProvider Provider,
    string? Version,
    int AttemptNumber,
    bool IsRepair,
    string OutcomeCode,
    int? ExitCode,
    long ElapsedMs,
    string Summary);

public sealed record MagicGenerateRequest(
    Guid RequestId,
    MagicProvider Provider,
    MagicSize? RequestedSize,
    string Requirement,
    Guid? ReplaceWidgetId = null);

public sealed record MagicGenerationProgress(
    Guid RequestId,
    long Sequence,
    MagicProvider? ActiveProvider,
    int AttemptNumber,
    MagicPhase Phase,
    bool IsRepair,
    long ElapsedMs,
    string StatusMessage);

public sealed record MagicPermissions(
    ImmutableArray<string> Capabilities,
    ImmutableArray<Uri> ApprovedUrls);

public sealed record MagicDraft(
    Guid Ticket,
    Guid WidgetId,
    string Digest,
    MagicSize Size,
    string Title,
    string Icon,
    string AccentColor,
    MagicPermissions Permissions,
    MagicProvider GeneratedBy,
    string? ProviderVersion,
    DateTimeOffset ExpiresUtc,
    ImmutableArray<string> ResetStateKeys);

public sealed record MagicGenerationResult(
    MagicOutcome Outcome,
    MagicDraft? Draft,
    string? UserMessage,
    ImmutableArray<MagicAttempt> Attempts,
    ImmutableArray<MagicIssue> Issues);

public sealed record MagicCommitRequest(
    Guid Ticket,
    bool EnableWidgetsIfDisabled = true);

public sealed record MagicChangeRequest(
    Guid WidgetId,
    MagicEdit Edit,
    MagicSize? NewSize = null);

public sealed record MagicEntry(
    Guid WidgetId,
    string CardId,
    long Revision,
    string Title,
    string? Subtitle,
    string Icon,
    string AccentColor,
    MagicSize Size,
    bool Enabled,
    MagicHealth Health,
    bool HasDataSources,
    MagicProvider Provider,
    DateTimeOffset UpdatedUtc);

public sealed record MagicInspection(
    MagicEntry Entry,
    string Digest,
    string FormattedManifestJson,
    MagicPermissions Permissions,
    string? LastRequirement,
    ImmutableArray<MagicIssue> RecentIssues);

public sealed record MagicRowView(
    Guid? RowId,
    string Text,
    string? RightText,
    bool Checked);

public sealed record MagicFeedItemView(
    string SourceId,
    string ItemKey,
    string Title,
    string? TimeText,
    string? SourceName,
    string? UrlHost,
    bool CanOpen);

public sealed record MagicViewNode(
    string Id,
    MagicNodeKind Kind,
    double Gap = 6,
    double Padding = 0,
    int Columns = 1,
    MagicAlign Align = MagicAlign.Stretch,
    int Grow = 0,
    string Text = "",
    string? Subtext = null,
    string? Unit = null,
    string? Icon = null,
    MagicTextRole Role = MagicTextRole.Body,
    MagicTone Tone = MagicTone.Primary,
    MagicButtonVariant ButtonVariant = MagicButtonVariant.Glass,
    int MaxLines = 1,
    double Value = 0,
    double Max = 100,
    double Size = 0,
    bool Checked = false,
    string? Placeholder = null,
    int MaxLength = 120,
    bool ClearOnSubmit = true,
    ImmutableArray<MagicRowView> Rows = default,
    ImmutableArray<double> Series = default,
    bool CanClick = false,
    bool CanChange = false,
    bool CanSubmit = false,
    bool CanToggleRow = false,
    bool CanRemoveRow = false,
    string? ActionHint = null,
    ImmutableArray<MagicViewNode> Children = default,
    ImmutableArray<MagicFeedItemView> FeedItems = default,
    int RotateSeconds = 8);

public sealed record MagicSnapshot(
    Guid WidgetId,
    long Revision,
    long Sequence,
    MagicHealth Health,
    string Title,
    string Icon,
    string AccentColor,
    bool IsSourceLoading,
    bool IsSourceStale,
    string? BannerNotice,
    MagicViewNode? Root,
    ImmutableArray<MagicIssue> Issues,
    MagicSize Size = MagicSize.Wide17x8);

public sealed record MagicInput(
    long Revision,
    long SnapshotSequence,
    string NodeId,
    MagicTrigger Trigger,
    string? Text = null,
    bool? Checked = null,
    Guid? RowId = null,
    string? SourceId = null,
    string? ItemKey = null);

public sealed record MagicActivity(bool Visible, bool PausedByFullscreen);
