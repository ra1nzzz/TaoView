using System.Collections.Immutable;
using TaoView.Models;

namespace TaoView.Services.Magic;

internal static partial class MagicReducer
{
    public static (MagicViewNode? Root, ImmutableArray<MagicIssue> Issues) ProjectViewTree(
        MagicCompiledPlan plan,
        MagicWidgetStateBag state,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        DateTimeOffset nowUtc)
    {
        if (MagicProjectionCache.TryGetCachedPlanTree(plan, state, sources, nowUtc, out var cachedRoot))
        {
            return (cachedRoot, ImmutableArray<MagicIssue>.Empty);
        }

        ImmutableArray<MagicIssue>.Builder? issues = null;
        var ctx = new MagicEvalContext(state, sources, nowUtc);
        var root = ProjectNode(plan.Root, ctx, ref issues);
        var finalIssues = issues is null ? ImmutableArray<MagicIssue>.Empty : issues.ToImmutable();

        if (finalIssues.IsEmpty && root is not null)
        {
            MagicProjectionCache.TryStorePlanTree(plan, state, sources, nowUtc, root);
        }

        return (root, finalIssues);
    }

    private static MagicViewNode ProjectNode(
        MagicNodePlan node,
        MagicEvalContext ctx,
        ref ImmutableArray<MagicIssue>.Builder? issues)
    {
        if (MagicProjectionCache.TryGetStaticNode(node, out var cachedStatic) && cachedStatic is not null)
        {
            return cachedStatic;
        }

        bool canStoreStatic = MagicProjectionCache.IsPurelyStaticNode(node);

        string text = EvalString(node.Text, ctx, node.Id, ref issues);
        string? subtext = node.Subtext is null ? null : EvalString(node.Subtext, ctx, node.Id, ref issues);
        string? unit = node.Unit is null ? null : EvalString(node.Unit, ctx, node.Id, ref issues);
        string? icon = node.Icon is null ? null : EvalString(node.Icon, ctx, node.Id, ref issues);
        if (!string.IsNullOrEmpty(icon) && !MagicIconCatalog.Supported.Contains(icon))
            icon = "Sparkles";

        MagicTone tone = ParseComputedTone(node.Tone, ctx, node.Id, ref issues);
        string? placeholder = node.Placeholder;
        double valNum = 0;
        double maxNum = 100;
        bool isChecked = false;
        var rows = ImmutableArray<MagicRowView>.Empty;
        var series = ImmutableArray<double>.Empty;
        var feedItems = ImmutableArray<MagicFeedItemView>.Empty;
        int rotateSeconds = node.RotateSeconds;

        switch (node.Kind)
        {
            case MagicNodeKind.Metric:
            {
                var rawMetricVal = EvalValue(node.Value, ctx, node.Id, ref issues);
                string formattedVal = MagicExpressionEngine.ToDisplayString(in rawMetricVal);
                valNum = MagicExpressionEngine.ToDouble(in rawMetricVal);
                placeholder = text;
                text = formattedVal;
                break;
            }

            case MagicNodeKind.ProgressBar:
            case MagicNodeKind.ProgressRing:
            {
                var v = EvalValue(node.Value, ctx, node.Id, ref issues);
                var m = EvalValue(node.Max, ctx, node.Id, ref issues);
                valNum = MagicExpressionEngine.ToDouble(in v);
                maxNum = MagicExpressionEngine.ToDouble(in m, 100);
                break;
            }

            case MagicNodeKind.Toggle:
            {
                var chk = EvalValue(node.Checked, ctx, node.Id, ref issues);
                isChecked = MagicExpressionEngine.ToBool(in chk);
                break;
            }

            case MagicNodeKind.TextInput:
                text = node.Value is null ? string.Empty : EvalString(node.Value, ctx, node.Id, ref issues);
                placeholder = node.Placeholder;
                break;

            case MagicNodeKind.Checklist:
            {
                placeholder = node.EmptyText ?? "暂无事项";
                if (!string.IsNullOrEmpty(node.ItemsStateKey) &&
                    ctx.State.Values.TryGetValue(node.ItemsStateKey, out var lo) &&
                    lo is List<MagicListRow> listRows &&
                    listRows.Count > 0)
                {
                    var rb = ImmutableArray.CreateBuilder<MagicRowView>(listRows.Count);
                    for (int i = 0; i < listRows.Count; i++)
                    {
                        var r = listRows[i];
                        string label = r.Fields is not null && r.Fields.TryGetValue("label", out var lv)
                            ? MagicExpressionEngine.ToDisplayString(lv)
                            : MagicExpressionEngine.ToDisplayString(r.ScalarValue);
                        bool done = r.Fields is not null && r.Fields.TryGetValue("done", out var dv) && MagicExpressionEngine.ToBool(dv);
                        rb.Add(new MagicRowView(r.RowId, label, null, done));
                    }
                    rows = rb.MoveToImmutable();
                }
                break;
            }

            case MagicNodeKind.List:
            {
                placeholder = node.EmptyText ?? "暂无记录";
                if (!string.IsNullOrEmpty(node.ItemsStateKey) &&
                    ctx.State.Values.TryGetValue(node.ItemsStateKey, out var lo) &&
                    lo is List<MagicListRow> listRows &&
                    listRows.Count > 0)
                {
                    var rb = ImmutableArray.CreateBuilder<MagicRowView>(listRows.Count);
                    for (int i = 0; i < listRows.Count; i++)
                    {
                        var r = listRows[i];
                        var rowCtx = ctx with { Item = r };
                        string rowText = EvalString(node.RowText, rowCtx, node.Id, ref issues);
                        string? rightText = node.RightText is null ? null : EvalString(node.RightText, rowCtx, node.Id, ref issues);
                        rb.Add(new MagicRowView(r.RowId, rowText, rightText, false));
                    }
                    rows = rb.MoveToImmutable();
                }
                break;
            }

            case MagicNodeKind.Feed:
            {
                placeholder = node.EmptyText ?? "暂无资讯";
                feedItems = BuildMergedFeedItems(
                    node.FeedSources,
                    ctx.Sources,
                    node.WithinHours,
                    ctx.NowUtc,
                    pinnedItems: node.FeedPinnable ? ctx.State.PinnedFeedItems : null,
                    maxItems: node.FeedMaxItems);
                break;
            }

            case MagicNodeKind.Sparkline:
            {
                var rawSeriesVal = EvalValue(node.SparklineValues, ctx, node.Id, ref issues);
                if (rawSeriesVal.Kind == MagicExprValueKind.Object)
                {
                    if (rawSeriesVal.ObjectValue is ImmutableArray<double> arr)
                    {
                        series = arr;
                    }
                    else if (rawSeriesVal.ObjectValue is List<MagicListRow> numRows && numRows.Count > 0)
                    {
                        int cap = Math.Min(64, numRows.Count);
                        var sb = ImmutableArray.CreateBuilder<double>(cap);
                        for (int i = 0; i < numRows.Count && sb.Count < 64; i++)
                        {
                            double d = MagicExpressionEngine.ToDouble(numRows[i].ScalarValue);
                            if (double.IsFinite(d)) sb.Add(d);
                        }
                        series = sb.ToImmutable();
                    }
                }
                break;
            }
        }

        ImmutableArray<MagicViewNode> children;
        if (node.Children.IsDefaultOrEmpty)
        {
            children = ImmutableArray<MagicViewNode>.Empty;
        }
        else
        {
            var cb = ImmutableArray.CreateBuilder<MagicViewNode>(node.Children.Length);
            for (int i = 0; i < node.Children.Length; i++)
            {
                cb.Add(ProjectNode(node.Children[i], ctx, ref issues));
            }
            children = cb.MoveToImmutable();
        }

        var view = new MagicViewNode(
            Id: node.Id,
            Kind: node.Kind,
            Gap: node.Gap,
            Padding: node.Padding,
            Columns: node.Columns,
            Align: node.Align,
            Grow: node.Grow,
            Text: text,
            Subtext: subtext,
            Unit: unit,
            Icon: icon,
            Role: node.Role,
            Tone: tone,
            ButtonVariant: node.ButtonVariant,
            MaxLines: node.MaxLines,
            Value: valNum,
            Max: maxNum,
            Size: node.Size,
            Checked: isChecked,
            Placeholder: placeholder ?? node.Placeholder,
            MaxLength: node.MaxLength,
            ClearOnSubmit: node.ClearOnSubmit,
            Rows: rows,
            Series: series,
            CanClick: !node.OnClick.IsDefaultOrEmpty,
            CanChange: !node.OnChange.IsDefaultOrEmpty,
            CanSubmit: !node.OnSubmit.IsDefaultOrEmpty,
            CanToggleRow: !node.OnToggle.IsDefaultOrEmpty,
            CanRemoveRow: !node.OnRemove.IsDefaultOrEmpty,
            Children: children,
            FeedItems: feedItems,
            RotateSeconds: rotateSeconds,
            FeedPinnable: node.FeedPinnable,
            FeedItemsPerPage: node.FeedItemsPerPage);

        if (canStoreStatic && issues is null)
        {
            MagicProjectionCache.StoreStaticNode(node, view);
        }

        return view;
    }

    internal static ImmutableArray<MagicFeedItemView> BuildMergedFeedItems(
        ImmutableArray<string> sourceIds,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        int withinHours,
        DateTimeOffset nowUtc,
        IReadOnlyList<MagicPinnedFeedItem>? pinnedItems = null,
        int maxItems = 20)
    {
        if (sourceIds.IsDefaultOrEmpty) return ImmutableArray<MagicFeedItemView>.Empty;
        int effectiveMax = Math.Clamp(maxItems, 3, 30);
        var localNowDate = nowUtc.ToLocalTime().Date;

        bool hasPinned = pinnedItems is not null && pinnedItems.Count > 0;
        if (!hasPinned && MagicProjectionCache.TryGetCachedMergedFeed(
            sourceIds, sources, withinHours, nowUtc, localNowDate, effectiveMax, out var cachedFeed))
        {
            return cachedFeed;
        }

        var builder = ImmutableArray.CreateBuilder<MagicFeedItemView>(effectiveMax);
        HashSet<string>? pinnedKeySet = null;
        HashSet<string>? pinnedTitleSet = null;

        if (hasPinned)
        {
            pinnedKeySet = new HashSet<string>(StringComparer.Ordinal);
            pinnedTitleSet = new HashSet<string>(StringComparer.Ordinal);

            var sortedPins = new MagicPinnedFeedItem[pinnedItems!.Count];
            for (int i = 0; i < sortedPins.Length; i++) sortedPins[i] = pinnedItems[i];
            Array.Sort(sortedPins, static (a, b) => b.PinnedAtUtc.CompareTo(a.PinnedAtUtc));

            for (int i = 0; i < sortedPins.Length; i++)
            {
                var pin = sortedPins[i];
                if (!ContainsOrdinal(sourceIds, pin.SourceId)) continue;
                if (!pinnedKeySet.Add(pin.ItemKey)) continue;
                string normPin = MagicProjectionCache.NormalizeTitleForDedup(pin.Title);
                if (normPin.Length > 0) pinnedTitleSet.Add(normPin);

                Uri? pinUri = !string.IsNullOrWhiteSpace(pin.Url) && Uri.TryCreate(pin.Url, UriKind.Absolute, out var pu) ? pu : null;
                builder.Add(new MagicFeedItemView(
                    SourceId: pin.SourceId,
                    ItemKey: pin.ItemKey,
                    Title: pin.Title,
                    TimeText: MagicProjectionCache.FormatFeedTime(pin.PublishedUtc, localNowDate),
                    SourceName: pin.SourceName,
                    UrlHost: pinUri?.IdnHost,
                    CanOpen: pinUri is not null,
                    IsPinned: true));
            }
        }

        var dedup = new Dictionary<string, (MagicFeedItemRecord Item, int Order)>(32, StringComparer.Ordinal);
        int order = 0;
        for (int s = 0; s < sourceIds.Length; s++)
        {
            string sid = sourceIds[s];
            if (!sources.TryGetValue(sid, out var snap) || snap.Items.IsDefaultOrEmpty) continue;
            string[] normTitles = MagicProjectionCache.GetOrBuildNormalizedTitles(snap);
            var snapItems = snap.Items;
            for (int i = 0; i < snapItems.Length; i++)
            {
                var item = snapItems[i];
                if (pinnedKeySet is not null && pinnedKeySet.Contains(item.ItemKey)) continue;
                string normTitle = normTitles[i];
                if (normTitle.Length == 0 || (pinnedTitleSet is not null && pinnedTitleSet.Contains(normTitle))) continue;

                if (dedup.TryGetValue(normTitle, out var existing))
                {
                    var exTime = existing.Item.PublishedUtc ?? DateTimeOffset.MinValue;
                    var curTime = item.PublishedUtc ?? DateTimeOffset.MinValue;
                    if (curTime > exTime || (curTime == exTime && existing.Item.ValidatedUrl is null && item.ValidatedUrl is not null))
                    {
                        dedup[normTitle] = (item, existing.Order);
                    }
                }
                else
                {
                    dedup[normTitle] = (item, order++);
                }
            }
        }

        long minValidTicks = DateTimeOffset.MinValue.UtcTicks;
        long nextExpiryTicks = DateTimeOffset.MaxValue.UtcTicks;

        int remainingSlots = Math.Max(0, effectiveMax - builder.Count);
        if (dedup.Count > 0 && remainingSlots > 0)
        {
            var sorted = new (MagicFeedItemRecord Item, int Order)[dedup.Count];
            int si = 0;
            foreach (var entry in dedup.Values) sorted[si++] = entry;

            Array.Sort(sorted, static (a, b) =>
            {
                var at = a.Item.PublishedUtc ?? DateTimeOffset.MinValue;
                var bt = b.Item.PublishedUtc ?? DateTimeOffset.MinValue;
                int cmp = bt.CompareTo(at);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });

            if (withinHours > 0)
            {
                var cutoff = nowUtc.AddHours(-withinHours);
                long windowTicks = TimeSpan.FromHours(withinHours).Ticks;

                int recentCount = 0;
                for (int i = 0; i < sorted.Length; i++)
                {
                    var pub = sorted[i].Item.PublishedUtc;
                    if (pub.HasValue)
                    {
                        long pubTicks = pub.Value.UtcTicks;
                        long expiryTicks = pubTicks <= DateTimeOffset.MaxValue.UtcTicks - windowTicks
                            ? pubTicks + windowTicks
                            : DateTimeOffset.MaxValue.UtcTicks;

                        if (pub.Value >= cutoff)
                        {
                            recentCount++;
                            if (expiryTicks < nextExpiryTicks) nextExpiryTicks = expiryTicks;
                        }
                        else
                        {
                            if (expiryTicks > minValidTicks) minValidTicks = expiryTicks;
                        }
                    }
                }

                if (recentCount >= 3)
                {
                    int added = 0;
                    for (int i = 0; i < sorted.Length && added < remainingSlots; i++)
                    {
                        var item = sorted[i].Item;
                        if (!item.PublishedUtc.HasValue || item.PublishedUtc.Value < cutoff) continue;
                        builder.Add(CreateFeedItemView(item, localNowDate));
                        added++;
                    }
                }
                else
                {
                    int take = Math.Min(Math.Min(8, remainingSlots), sorted.Length);
                    for (int i = 0; i < take; i++)
                    {
                        builder.Add(CreateFeedItemView(sorted[i].Item, localNowDate));
                    }
                }
            }
            else
            {
                int take = Math.Min(remainingSlots, sorted.Length);
                for (int i = 0; i < take; i++)
                {
                    builder.Add(CreateFeedItemView(sorted[i].Item, localNowDate));
                }
            }
        }

        var result = builder.ToImmutable();
        if (!hasPinned)
        {
            MagicProjectionCache.StoreMergedFeed(
                sourceIds, sources, withinHours, nowUtc, localNowDate, effectiveMax,
                minValidTicks, nextExpiryTicks, result);
        }
        return result;
    }

    private static MagicFeedItemView CreateFeedItemView(MagicFeedItemRecord item, DateTime localNowDate) =>
        new(
            SourceId: item.SourceId,
            ItemKey: item.ItemKey,
            Title: item.Title,
            TimeText: MagicProjectionCache.FormatFeedTime(item.PublishedUtc, localNowDate),
            SourceName: item.SourceName,
            UrlHost: item.ValidatedUrl?.IdnHost,
            CanOpen: item.ValidatedUrl is not null,
            IsPinned: false);

    private static bool ContainsOrdinal(ImmutableArray<string> arr, string value)
    {
        for (int i = 0; i < arr.Length; i++)
        {
            if (string.Equals(arr[i], value, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static MagicExprValue EvalValue(
        MagicDynamicValue? dyn,
        MagicEvalContext ctx,
        string nodeId,
        ref ImmutableArray<MagicIssue>.Builder? issues)
    {
        if (dyn is null) return MagicExprValue.Null;
        if (!dyn.IsExpression) return MagicExprValue.FromObject(dyn.LiteralValue);
        if (dyn.Expr is null) return MagicExprValue.Null;
        if (MagicExpressionEngine.TryEvaluateValue(dyn.Expr, ctx, out var res, out var err))
            return res;
        issues ??= ImmutableArray.CreateBuilder<MagicIssue>(2);
        issues.Add(new MagicIssue("EVAL_ERROR", nodeId, err));
        return MagicExprValue.Null;
    }

    private static string EvalString(
        MagicDynamicValue? dyn,
        MagicEvalContext ctx,
        string nodeId,
        ref ImmutableArray<MagicIssue>.Builder? issues)
    {
        if (dyn is null) return string.Empty;
        if (!dyn.IsExpression)
        {
            return dyn.LiteralValue is string ls
                ? (ls.Length > MagicExpressionEngine.MaxStringResultLength ? ls[..MagicExpressionEngine.MaxStringResultLength] : ls)
                : MagicExpressionEngine.ToDisplayString(dyn.LiteralValue);
        }
        var val = EvalValue(dyn, ctx, nodeId, ref issues);
        return MagicExpressionEngine.ToDisplayString(in val);
    }

    private static MagicTone ParseComputedTone(
        MagicDynamicValue? dyn,
        MagicEvalContext ctx,
        string nodeId,
        ref ImmutableArray<MagicIssue>.Builder? issues)
    {
        if (dyn is null) return MagicTone.Primary;
        string s = EvalString(dyn, ctx, nodeId, ref issues);
        if (s.Length == 0) return MagicTone.Primary;
        if (s.Equals("muted", StringComparison.OrdinalIgnoreCase)) return MagicTone.Muted;
        if (s.Equals("accent", StringComparison.OrdinalIgnoreCase)) return MagicTone.Accent;
        if (s.Equals("success", StringComparison.OrdinalIgnoreCase)) return MagicTone.Success;
        if (s.Equals("warning", StringComparison.OrdinalIgnoreCase)) return MagicTone.Warning;
        if (s.Equals("danger", StringComparison.OrdinalIgnoreCase)) return MagicTone.Danger;
        return MagicTone.Primary;
    }
}
