using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using TaoView.Models;

namespace TaoView.Services.Magic;

internal readonly record struct MagicProjectionKey(
    long PlanRevision,
    long StateVersion,
    long SourceRevision,
    long ClockBucket,
    bool IsPreview,
    MagicHealth Health,
    bool IsSourceLoading,
    bool IsSourceStale,
    bool? ExternalActiveOverride,
    MagicDockFrameStyle DockFrameStyle);

internal sealed record MagicCachedProjection(
    MagicProjectionKey Key,
    MagicViewNode? Root,
    ImmutableArray<MagicIssue> Issues,
    bool IsActiveWorking,
    MagicDockItemSpec? DockSpec);

/// <summary>
/// Per-record revisioned projection cache allowing N subscribers (e.g. 8 sessions to 1 widget record)
/// to share a single computed MagicViewNode projection when plan/state/source/clock inputs match.
/// </summary>
internal sealed class MagicRecordProjectionCache
{
    private readonly object _gate = new();
    private MagicCachedProjection? _latest;

    public bool TryGet(in MagicProjectionKey key, out MagicCachedProjection? cached)
    {
        lock (_gate)
        {
            if (_latest is not null && _latest.Key == key)
            {
                cached = _latest;
                return true;
            }
        }
        cached = null;
        return false;
    }

    public void Store(MagicCachedProjection projection)
    {
        lock (_gate)
        {
            _latest = projection;
        }
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _latest = null;
        }
    }

    public static long ComputeClockBucket(
        MagicCompiledPlan plan,
        MagicWidgetStateBag state,
        DateTimeOffset nowUtc)
    {
        if (plan.BaseTickRequirement == MagicTickRequirement.HighFreq1Hz ||
            MagicReducer.HasActiveRunningTimer(state))
        {
            return nowUtc.ToUnixTimeSeconds();
        }
        if (plan.BaseTickRequirement == MagicTickRequirement.LowFreq15s)
        {
            return nowUtc.ToUnixTimeSeconds() / 15;
        }
        return 0;
    }
}

/// <summary>
/// Plan-scoped and source-scoped projection caches:
/// - Reuses completely static MagicNodePlan subtrees with 0 B/op.
/// - Caches normalized feed titles per immutable MagicSourceDataSnapshot.
/// - Reuses merged feed results when source snapshot references and time window boundaries are invariant.
/// - Reuses whole-tree projections for unchanged scalar state + source snapshot references.
/// </summary>
internal static class MagicProjectionCache
{
    private sealed class StaticNodeState
    {
        public bool IsStatic;
        public MagicViewNode? View;
    }

    private sealed class SourceFeedTitlesCache
    {
        public required string[] NormalizedTitles { get; init; }
    }

    private sealed class MergedFeedCacheEntry
    {
        public required ImmutableArray<string> SourceIds { get; init; }
        public required MagicSourceDataSnapshot?[] SourceRefs { get; init; }
        public required int WithinHours { get; init; }
        public required int MaxItems { get; init; }
        public required DateTime LocalNowDate { get; init; }
        public required long MinValidUtcTicks { get; init; }
        public required long NextExpiryUtcTicks { get; init; }
        public required ImmutableArray<MagicFeedItemView> Result { get; init; }
    }

    private sealed class PlanTreeCacheEntry
    {
        public required KeyValuePair<string, object>[] ScalarState { get; init; }
        public required string[] SourceIds { get; init; }
        public required MagicSourceDataSnapshot?[] SourceRefs { get; init; }
        public required DateTimeOffset NowUtc { get; init; }
        public required MagicViewNode Root { get; init; }
    }

    private static readonly ConditionalWeakTable<MagicNodePlan, StaticNodeState> StaticNodeTable = new();
    private static readonly ConditionalWeakTable<MagicSourceDataSnapshot, SourceFeedTitlesCache> SourceTitlesTable = new();
    private static readonly ConditionalWeakTable<MagicCompiledPlan, PlanTreeCacheEntry> PlanTreeTable = new();

    private const int FeedCacheSlots = 8;
    private static readonly object FeedCacheLock = new();
    private static readonly MergedFeedCacheEntry?[] FeedSlots = new MergedFeedCacheEntry?[FeedCacheSlots];
    private static int _nextFeedSlot;

    public static bool TryGetStaticNode(MagicNodePlan node, out MagicViewNode? view)
    {
        if (StaticNodeTable.TryGetValue(node, out var state))
        {
            view = state.View;
            return state.IsStatic;
        }

        bool isStatic = IsNodePurelyStatic(node);
        if (!isStatic)
        {
            StaticNodeTable.AddOrUpdate(node, new StaticNodeState { IsStatic = false, View = null });
            view = null;
            return false;
        }

        view = null;
        return false;
    }

    public static bool IsPurelyStaticNode(MagicNodePlan node)
    {
        if (StaticNodeTable.TryGetValue(node, out var state))
            return state.IsStatic;

        bool isStatic = IsNodePurelyStatic(node);
        if (!isStatic)
        {
            StaticNodeTable.AddOrUpdate(node, new StaticNodeState { IsStatic = false, View = null });
        }
        return isStatic;
    }

    public static void StoreStaticNode(MagicNodePlan node, MagicViewNode view)
    {
        StaticNodeTable.AddOrUpdate(node, new StaticNodeState { IsStatic = true, View = view });
    }

    private static bool IsNodePurelyStatic(MagicNodePlan node)
    {
        if (node.Kind is MagicNodeKind.Checklist or MagicNodeKind.List or MagicNodeKind.Feed)
            return false;
        if (HasExpr(node.Text) || HasExpr(node.Subtext) || HasExpr(node.Unit) ||
            HasExpr(node.Icon) || HasExpr(node.Tone) || HasExpr(node.Value) ||
            HasExpr(node.Max) || HasExpr(node.Checked) || HasExpr(node.SparklineValues))
        {
            return false;
        }
        if (!node.Children.IsDefaultOrEmpty)
        {
            for (int i = 0; i < node.Children.Length; i++)
            {
                if (!IsPurelyStaticNode(node.Children[i]))
                    return false;
            }
        }
        return true;
    }

    private static bool HasExpr(MagicDynamicValue? val) => val is { IsExpression: true };

    public static string[] GetOrBuildNormalizedTitles(MagicSourceDataSnapshot snap)
    {
        if (SourceTitlesTable.TryGetValue(snap, out var cached))
            return cached.NormalizedTitles;

        int count = snap.Items.IsDefaultOrEmpty ? 0 : snap.Items.Length;
        string[] titles = count == 0 ? Array.Empty<string>() : new string[count];
        for (int i = 0; i < count; i++)
        {
            titles[i] = NormalizeTitleForDedup(snap.Items[i].Title);
        }

        SourceTitlesTable.AddOrUpdate(snap, new SourceFeedTitlesCache { NormalizedTitles = titles });
        return titles;
    }

    public static string NormalizeTitleForDedup(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        int len = title.Length;
        if (len <= 256)
        {
            Span<char> buf = stackalloc char[256];
            int w = 0;
            for (int i = 0; i < len; i++)
            {
                char c = title[i];
                if (char.IsLetterOrDigit(c))
                    buf[w++] = char.ToLowerInvariant(c);
            }
            return w == 0 ? string.Empty : new string(buf[..w]);
        }

        var sb = new System.Text.StringBuilder(len);
        for (int i = 0; i < len; i++)
        {
            char c = title[i];
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static bool TryGetCachedMergedFeed(
        ImmutableArray<string> sourceIds,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        int withinHours,
        DateTimeOffset nowUtc,
        DateTime localNowDate,
        int maxItems,
        out ImmutableArray<MagicFeedItemView> result)
    {
        long nowTicks = nowUtc.UtcTicks;
        var slots = FeedSlots;
        for (int i = 0; i < slots.Length; i++)
        {
            var entry = Volatile.Read(ref slots[i]);
            if (entry is null) continue;
            if (entry.WithinHours != withinHours ||
                entry.MaxItems != maxItems ||
                entry.LocalNowDate != localNowDate ||
                entry.SourceIds.Length != sourceIds.Length)
            {
                continue;
            }
            if (withinHours > 0 && (nowTicks < entry.MinValidUtcTicks || nowTicks >= entry.NextExpiryUtcTicks))
                continue;

            bool match = true;
            for (int s = 0; s < sourceIds.Length; s++)
            {
                if (!string.Equals(entry.SourceIds[s], sourceIds[s], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
                sources.TryGetValue(sourceIds[s], out var curSnap);
                if (!ReferenceEquals(entry.SourceRefs[s], curSnap))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                result = entry.Result;
                return true;
            }
        }

        result = default;
        return false;
    }

    public static void StoreMergedFeed(
        ImmutableArray<string> sourceIds,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        int withinHours,
        DateTimeOffset nowUtc,
        DateTime localNowDate,
        int maxItems,
        long minValidUtcTicks,
        long nextExpiryUtcTicks,
        ImmutableArray<MagicFeedItemView> result)
    {
        var refs = new MagicSourceDataSnapshot?[sourceIds.Length];
        for (int i = 0; i < sourceIds.Length; i++)
        {
            sources.TryGetValue(sourceIds[i], out refs[i]);
        }

        var entry = new MergedFeedCacheEntry
        {
            SourceIds = sourceIds,
            SourceRefs = refs,
            WithinHours = withinHours,
            MaxItems = maxItems,
            LocalNowDate = localNowDate,
            MinValidUtcTicks = minValidUtcTicks,
            NextExpiryUtcTicks = nextExpiryUtcTicks,
            Result = result
        };

        lock (FeedCacheLock)
        {
            int idx = _nextFeedSlot;
            _nextFeedSlot = (idx + 1) % FeedCacheSlots;
            Volatile.Write(ref FeedSlots[idx], entry);
        }
    }

    public static bool TryGetCachedPlanTree(
        MagicCompiledPlan plan,
        MagicWidgetStateBag state,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        DateTimeOffset nowUtc,
        out MagicViewNode? root)
    {
        if (state.PinnedFeedItems.Count == 0 &&
            PlanTreeTable.TryGetValue(plan, out var entry) &&
            entry.NowUtc == nowUtc &&
            entry.ScalarState.Length == state.Values.Count)
        {
            bool stateMatch = true;
            var expectedState = entry.ScalarState;
            for (int i = 0; i < expectedState.Length; i++)
            {
                var kv = expectedState[i];
                if (!state.Values.TryGetValue(kv.Key, out var curVal) || !ScalarEquals(kv.Value, curVal))
                {
                    stateMatch = false;
                    break;
                }
            }

            if (stateMatch)
            {
                bool srcMatch = true;
                var srcIds = entry.SourceIds;
                var srcRefs = entry.SourceRefs;
                for (int i = 0; i < srcIds.Length; i++)
                {
                    sources.TryGetValue(srcIds[i], out var curSnap);
                    if (!ReferenceEquals(srcRefs[i], curSnap))
                    {
                        srcMatch = false;
                        break;
                    }
                }

                if (srcMatch)
                {
                    root = entry.Root;
                    return true;
                }
            }
        }

        root = null;
        return false;
    }

    public static void TryStorePlanTree(
        MagicCompiledPlan plan,
        MagicWidgetStateBag state,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        DateTimeOffset nowUtc,
        MagicViewNode root)
    {
        if (state.PinnedFeedItems.Count > 0 || state.Values.Count > 32)
            return;

        var scalarState = new KeyValuePair<string, object>[state.Values.Count];
        int idx = 0;
        foreach (var kv in state.Values)
        {
            if (kv.Value is not (string or double or bool or int or long))
                return; // Mutable object/list/timer — never cache at plan level
            scalarState[idx++] = kv;
        }

        int srcCount = plan.DataSources.Count;
        string[] srcIds = srcCount == 0 ? Array.Empty<string>() : new string[srcCount];
        MagicSourceDataSnapshot?[] srcRefs = srcCount == 0 ? Array.Empty<MagicSourceDataSnapshot?>() : new MagicSourceDataSnapshot?[srcCount];
        int si = 0;
        foreach (string sid in plan.DataSources.Keys)
        {
            srcIds[si] = sid;
            sources.TryGetValue(sid, out srcRefs[si]);
            si++;
        }

        PlanTreeTable.AddOrUpdate(plan, new PlanTreeCacheEntry
        {
            ScalarState = scalarState,
            SourceIds = srcIds,
            SourceRefs = srcRefs,
            NowUtc = nowUtc,
            Root = root
        });
    }

    private static bool ScalarEquals(object a, object b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is double da && b is double db) return da.Equals(db);
        if (a is bool ba && b is bool bb) return ba == bb;
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.Ordinal);
        if (a is int ia && b is int ib) return ia == ib;
        if (a is long la && b is long lb) return la == lb;
        return false;
    }

    public static string? FormatFeedTime(DateTimeOffset? publishedUtc, DateTime localNowDate)
    {
        if (!publishedUtc.HasValue) return null;
        var local = publishedUtc.Value.ToLocalTime();
        return local.Date == localNowDate
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("MM-dd", CultureInfo.InvariantCulture);
    }
}
