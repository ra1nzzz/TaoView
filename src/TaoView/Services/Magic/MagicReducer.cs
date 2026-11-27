using System.Collections.Immutable;
using TaoView.Models;

namespace TaoView.Services.Magic;

internal sealed record MagicReduceEffects(
    bool StateChanged,
    bool HasFault,
    string? FaultDetail,
    string? BannerNotice,
    ImmutableArray<string> RefreshSourceIds,
    string? CopyText,
    Uri? OpenUrl,
    ImmutableArray<MagicActionSpec> HttpRequests = default,
    string? MediaCommand = null,
    bool OpenXLogin = false);

/// <summary>
/// Pure transactional state reducer and immutable MagicViewNode snapshot projector.
/// </summary>
internal static class MagicReducer
{
    public static MagicWidgetStateBag CreateDefaultState(MagicCompiledPlan plan, DateTimeOffset nowUtc)
    {
        var bag = new MagicWidgetStateBag();
        foreach (var (key, spec) in plan.StateSpecs)
        {
            bag.Values[key] = CreateDefaultValue(spec, nowUtc);
        }
        return bag;
    }

    public static (MagicWidgetStateBag Merged, ImmutableArray<string> ResetKeys) MigrateState(
        MagicCompiledPlan newPlan,
        MagicWidgetStateBag? oldState,
        DateTimeOffset nowUtc)
    {
        var fresh = CreateDefaultState(newPlan, nowUtc);
        if (oldState is null) return (fresh, ImmutableArray<string>.Empty);

        var resetKeys = ImmutableArray.CreateBuilder<string>();
        foreach (var (key, spec) in newPlan.StateSpecs)
        {
            if (!oldState.Values.TryGetValue(key, out var oldVal))
                continue;

            bool compatible = spec.Kind switch
            {
                MagicValueKind.String => oldVal is string,
                MagicValueKind.Number => oldVal is double or int or long,
                MagicValueKind.Boolean => oldVal is bool,
                MagicValueKind.Timer => oldVal is MagicTimerValue,
                MagicValueKind.Object => oldVal is Dictionary<string, object> od && spec.RecordFields.All(f => od.ContainsKey(f.Name)),
                MagicValueKind.List => oldVal is List<MagicListRow>,
                _ => false
            };

            if (compatible)
            {
                fresh.Values[key] = oldVal switch
                {
                    MagicTimerValue t => t.Clone(),
                    Dictionary<string, object> d => new Dictionary<string, object>(d, StringComparer.Ordinal),
                    List<MagicListRow> l => l.Take(MagicValidator.MaxListItems).Select(r => r.Clone()).ToList(),
                    _ => oldVal
                };
            }
            else
            {
                resetKeys.Add(key);
            }
        }

        return (fresh, resetKeys.ToImmutable());
    }

    public static bool AdvanceCountdownCompletions(MagicWidgetStateBag state, DateTimeOffset nowUtc)
    {
        bool anyCompleted = false;
        foreach (var val in state.Values.Values)
        {
            if (val is MagicTimerValue t && t.CheckCountdownCompletion(nowUtc))
            {
                anyCompleted = true;
            }
        }
        return anyCompleted;
    }

    private static readonly HashSet<string> IdlePlaceholderTexts = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "-", "--", "---", "…", "...", "未播放", "未在播放", "暂无歌词", "无歌词",
        "暂无内容", "暂无文本", "暂无", "空闲", "待机", "已暂停", "已停止", "暂停中",
        "等待中", "等待播放", "等待推送", "未连接", "未运行", "离线",
        "idle", "stopped", "paused", "offline", "none", "n/a", "no lyrics", "not playing"
    };

    private static readonly HashSet<string> InactiveStatusWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "paused", "stopped", "idle", "none", "inactive", "offline", "ended", "closed",
        "暂停", "停止", "空闲", "离线", "未播放"
    };

    /// <summary>
    /// Evaluates whether a TopBar Magic widget is currently in an active working state (#303).
    /// - Non-TopBar or HideWhenIdle==false -> always true.
    /// - External Local API /state push `active: false` -> immediately false.
    /// - Explicit manifest `activeWhen` expression -> evaluated via MagicExpressionEngine.
    /// - Smart auto-inference: SMTC playing, loopback source online + playing + non-idle text,
    ///   running timer, or non-empty non-placeholder dynamic text.
    /// </summary>
    public static bool EvaluateIsActiveWorking(
        MagicCompiledPlan plan,
        MagicWidgetStateBag state,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        MagicViewNode? projectedRoot,
        DateTimeOffset nowUtc,
        bool? externalActiveOverride = null)
    {
        if (plan.Surface != MagicSurface.TopBar || !plan.HideWhenIdle)
            return true;

        if (externalActiveOverride == false)
            return false;

        // 1. Explicit activeWhen expression in manifest takes precedence
        if (plan.ActiveWhen is not null)
        {
            var evalCtx = new MagicEvalContext(state, sources, nowUtc);
            if (TryEvalDynamic(plan.ActiveWhen, evalCtx, out var val, out _))
                return MagicExpressionEngine.ToBool(val);
            return false;
        }

        // 2. Explicit boolean active/playing state keys if declared in state
        foreach (var kv in state.Values)
        {
            if (kv.Value is bool b && (
                kv.Key.Equals("active", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("isActive", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("playing", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("isPlaying", StringComparison.OrdinalIgnoreCase)))
            {
                if (!b) return false;
            }
        }

        // 3. Builtin SMTC media source -> must be actively playing
        bool hasSmtc = false;
        bool hasLoopback = false;
        bool hasPublic = false;
        foreach (var srcSpec in plan.DataSources.Values)
        {
            if (srcSpec.Kind == MagicDataSourceKind.BuiltinSmtc) hasSmtc = true;
            else if (srcSpec.Kind == MagicDataSourceKind.LoopbackHttp) hasLoopback = true;
            else hasPublic = true;
        }

        if (hasSmtc)
        {
            bool smtcPlaying = false;
            foreach (var srcSpec in plan.DataSources.Values)
            {
                if (srcSpec.Kind != MagicDataSourceKind.BuiltinSmtc) continue;
                if (sources.TryGetValue(srcSpec.Id, out var snap) &&
                    snap.LastSuccessUtc.HasValue &&
                    snap.ConsecutiveFailures == 0 &&
                    snap.Fields.TryGetValue("isPlaying", out var playingVal) &&
                    MagicExpressionEngine.ToBool(playingVal))
                {
                    smtcPlaying = true;
                    break;
                }
            }
            if (!smtcPlaying) return false;
        }

        // 4. Loopback local app source (e.g. FomoPlay 127.0.0.1:8899) -> must be online & active/playing
        if (hasLoopback)
        {
            bool anyLoopbackOnline = false;
            foreach (var srcSpec in plan.DataSources.Values)
            {
                if (srcSpec.Kind != MagicDataSourceKind.LoopbackHttp) continue;
                if (!sources.TryGetValue(srcSpec.Id, out var snap)) continue;
                if (!snap.LastSuccessUtc.HasValue || snap.ConsecutiveFailures > 0 || snap.IsStale) continue;

                anyLoopbackOnline = true;
                foreach (var fk in snap.Fields)
                {
                    if (fk.Value is bool b && (
                        fk.Key.Equals("playing", StringComparison.OrdinalIgnoreCase) ||
                        fk.Key.Equals("isPlaying", StringComparison.OrdinalIgnoreCase) ||
                        fk.Key.Equals("is_playing", StringComparison.OrdinalIgnoreCase) ||
                        fk.Key.Equals("active", StringComparison.OrdinalIgnoreCase) ||
                        fk.Key.Equals("running", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!b) return false;
                    }
                    else if (fk.Value is string sv && (
                        fk.Key.Equals("status", StringComparison.OrdinalIgnoreCase) ||
                        fk.Key.Equals("state", StringComparison.OrdinalIgnoreCase) ||
                        fk.Key.Equals("playbackState", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (InactiveStatusWords.Contains(sv.Trim())) return false;
                    }
                }
            }
            if (!anyLoopbackOnline) return false;
            if (projectedRoot is not null && !HasAnyNonIdleRenderedText(projectedRoot)) return false;
            return true;
        }

        // 5. Local timer widgets -> active only while a timer is running
        if (plan.HasTimers)
            return HasActiveRunningTimer(state);

        // 6. Explicit external active=true push (e.g. Local API /state)
        if (externalActiveOverride == true)
            return true;

        // 7. Public HTTPS or pure state / Local API push widget -> active when rendered text has meaningful non-idle content
        if (hasPublic)
        {
            bool anyPublicOnline = plan.DataSources.Values
                .Where(s => s.Kind == MagicDataSourceKind.PublicHttps)
                .Any(s => sources.TryGetValue(s.Id, out var snap) && snap.LastSuccessUtc.HasValue && snap.ConsecutiveFailures == 0);
            if (!anyPublicOnline) return false;
        }

        return projectedRoot is null || HasAnyNonIdleRenderedText(projectedRoot);
    }

    private static bool HasAnyNonIdleRenderedText(MagicViewNode node)
    {
        if (node.Kind is MagicNodeKind.Text or MagicNodeKind.Badge or MagicNodeKind.Metric)
        {
            string trimmed = (node.Text ?? string.Empty).Trim();
            if (trimmed.Length > 0 && !IdlePlaceholderTexts.Contains(trimmed))
                return true;
        }

        if (!node.Children.IsDefaultOrEmpty)
        {
            foreach (var child in node.Children)
            {
                if (HasAnyNonIdleRenderedText(child)) return true;
            }
        }
        return false;
    }

    public static bool HasActiveRunningTimer(MagicWidgetStateBag state) =>
        state.Values.Values.Any(v => v is MagicTimerValue { IsRunning: true });

    public static (MagicWidgetStateBag NextState, MagicReduceEffects Effects) Reduce(
        MagicCompiledPlan plan,
        MagicWidgetStateBag currentState,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        MagicInput input,
        DateTimeOffset nowUtc)
    {
        if (!plan.NodesById.TryGetValue(input.NodeId, out var node))
        {
            return (currentState, new MagicReduceEffects(false, false, null, null, ImmutableArray<string>.Empty, null, null));
        }

        var actions = input.Trigger switch
        {
            MagicTrigger.Click => node.OnClick,
            MagicTrigger.Change => node.OnChange,
            MagicTrigger.Submit => node.OnSubmit,
            MagicTrigger.ToggleRow => node.OnToggle,
            MagicTrigger.RemoveRow => node.OnRemove,
            _ => ImmutableArray<MagicActionSpec>.Empty
        };

        if (actions.IsDefaultOrEmpty)
        {
            return (currentState, new MagicReduceEffects(false, false, null, null, ImmutableArray<string>.Empty, null, null));
        }

        var working = currentState.Clone();
        MagicListRow? activeRow = null;
        if (input.RowId.HasValue && !string.IsNullOrEmpty(node.ItemsStateKey) &&
            working.Values.TryGetValue(node.ItemsStateKey, out var listObj) &&
            listObj is List<MagicListRow> listRows)
        {
            activeRow = listRows.FirstOrDefault(r => r.RowId == input.RowId.Value);
        }

        bool stateChanged = false;
        string? notice = null;
        string? copyText = null;
        Uri? openUrl = null;
        string? mediaCommand = null;
        bool openXLogin = false;
        var refreshIds = ImmutableArray.CreateBuilder<string>();
        var httpRequests = ImmutableArray.CreateBuilder<MagicActionSpec>();

        string? cleanEventText = input.Text is null
            ? null
            : MagicValidator.StripControlChars(input.Text.Trim());
        if (cleanEventText is not null && cleanEventText.Length > MagicValidator.MaxStringLen)
            cleanEventText = cleanEventText[..MagicValidator.MaxStringLen];

        foreach (var act in actions)
        {
            var evalCtx = new MagicEvalContext(working, sources, nowUtc, activeRow, cleanEventText, input.Checked);

            switch (act.Op)
            {
                case MagicActionOp.Set:
                {
                    if (!TryEvalDynamic(act.Value, evalCtx, out var newVal, out var err))
                        return Fault(currentState, err);
                    if (SetTargetValue(plan, working, act.Target, act.TargetField, newVal))
                        stateChanged = true;
                    break;
                }

                case MagicActionOp.Increment:
                {
                    if (!TryEvalDynamic(act.By, evalCtx, out var byObj, out var err))
                        return Fault(currentState, err);
                    double delta = MagicExpressionEngine.ToDouble(byObj, 1);
                    if (GetTargetValue(working, act.Target, act.TargetField, out var cur))
                    {
                        double next = Math.Clamp(MagicExpressionEngine.ToDouble(cur) + delta, -1e12, 1e12);
                        if (SetTargetValue(plan, working, act.Target, act.TargetField, next))
                            stateChanged = true;
                    }
                    break;
                }

                case MagicActionOp.Toggle:
                {
                    if (GetTargetValue(working, act.Target, act.TargetField, out var cur))
                    {
                        if (SetTargetValue(plan, working, act.Target, act.TargetField, !MagicExpressionEngine.ToBool(cur)))
                            stateChanged = true;
                    }
                    break;
                }

                case MagicActionOp.CycleChoice:
                {
                    if (!act.Choices.IsDefaultOrEmpty && GetTargetValue(working, act.Target, act.TargetField, out var cur))
                    {
                        string curStr = MagicExpressionEngine.ToDisplayString(cur);
                        int idx = -1;
                        for (int i = 0; i < act.Choices.Length; i++)
                        {
                            if (string.Equals(MagicExpressionEngine.ToDisplayString(act.Choices[i]), curStr, StringComparison.Ordinal))
                            {
                                idx = i;
                                break;
                            }
                        }
                        var nextVal = act.Choices[(idx + 1) % act.Choices.Length];
                        if (SetTargetValue(plan, working, act.Target, act.TargetField, nextVal))
                            stateChanged = true;
                    }
                    break;
                }

                case MagicActionOp.RandomPick:
                {
                    if (!act.Choices.IsDefaultOrEmpty)
                    {
                        var nextVal = act.Choices[Random.Shared.Next(act.Choices.Length)];
                        if (SetTargetValue(plan, working, act.Target, act.TargetField, nextVal))
                            stateChanged = true;
                    }
                    break;
                }

                case MagicActionOp.AppendItem:
                {
                    if (string.IsNullOrEmpty(act.Target) ||
                        !plan.StateSpecs.TryGetValue(act.Target, out var spec) ||
                        !working.Values.TryGetValue(act.Target, out var lo) ||
                        lo is not List<MagicListRow> rows)
                        break;

                    if (rows.Count >= MagicValidator.MaxListItems)
                    {
                        notice = $"列表已达 {MagicValidator.MaxListItems} 项上限";
                        break;
                    }

                    if (spec.ListElementKind == MagicValueKind.Object)
                    {
                        var rowFields = new Dictionary<string, object>(StringComparer.Ordinal);
                        bool skipBlankLabel = false;
                        foreach (var fSpec in spec.RecordFields)
                        {
                            object fieldVal = fSpec.DefaultValue;
                            if (act.Fields is not null && act.Fields.TryGetValue(fSpec.Name, out var dyn))
                            {
                                if (!TryEvalDynamic(dyn, evalCtx, out var evaluated, out var err))
                                    return Fault(currentState, err);
                                fieldVal = MagicValidator.CoerceScalar(evaluated ?? fSpec.DefaultValue, fSpec.Kind);
                                if (fSpec.Name == "label" && string.IsNullOrWhiteSpace(fieldVal as string))
                                    skipBlankLabel = true;
                            }
                            rowFields[fSpec.Name] = fieldVal;
                        }
                        if (!skipBlankLabel)
                        {
                            rows.Insert(0, new MagicListRow { RowId = Guid.NewGuid(), Fields = rowFields });
                            stateChanged = true;
                        }
                    }
                    else
                    {
                        if (!TryEvalDynamic(act.Value, evalCtx, out var evaluated, out var err))
                            return Fault(currentState, err);
                        object coerced = MagicValidator.CoerceScalar(evaluated ?? string.Empty, spec.ListElementKind ?? MagicValueKind.String);
                        if (coerced is not string s || !string.IsNullOrWhiteSpace(s))
                        {
                            rows.Insert(0, new MagicListRow { RowId = Guid.NewGuid(), ScalarValue = coerced });
                            stateChanged = true;
                        }
                    }
                    break;
                }

                case MagicActionOp.ToggleItem:
                {
                    if (input.RowId.HasValue &&
                        !string.IsNullOrEmpty(act.Target) &&
                        working.Values.TryGetValue(act.Target, out var lo) &&
                        lo is List<MagicListRow> rows)
                    {
                        var targetRow = rows.FirstOrDefault(r => r.RowId == input.RowId.Value);
                        if (targetRow?.Fields is not null && targetRow.Fields.TryGetValue("done", out var doneVal))
                        {
                            targetRow.Fields["done"] = input.Checked ?? !MagicExpressionEngine.ToBool(doneVal);
                            stateChanged = true;
                        }
                    }
                    break;
                }

                case MagicActionOp.RemoveItem:
                {
                    if (input.RowId.HasValue &&
                        !string.IsNullOrEmpty(act.Target) &&
                        working.Values.TryGetValue(act.Target, out var lo) &&
                        lo is List<MagicListRow> rows)
                    {
                        if (rows.RemoveAll(r => r.RowId == input.RowId.Value) > 0)
                            stateChanged = true;
                    }
                    break;
                }

                case MagicActionOp.ClearCompleted:
                {
                    if (!string.IsNullOrEmpty(act.Target) &&
                        working.Values.TryGetValue(act.Target, out var lo) &&
                        lo is List<MagicListRow> rows)
                    {
                        if (rows.RemoveAll(r => r.Fields is not null && r.Fields.TryGetValue("done", out var d) && MagicExpressionEngine.ToBool(d)) > 0)
                            stateChanged = true;
                    }
                    break;
                }

                case MagicActionOp.TimerStart:
                    if (GetTimer(working, act.Target) is { } ts)
                    {
                        StartTimer(ts, nowUtc);
                        stateChanged = true;
                    }
                    break;

                case MagicActionOp.TimerPause:
                    if (GetTimer(working, act.Target) is { } tp)
                    {
                        PauseTimer(tp, nowUtc);
                        stateChanged = true;
                    }
                    break;

                case MagicActionOp.TimerToggle:
                    if (GetTimer(working, act.Target) is { } tt)
                    {
                        if (tt.IsRunning) PauseTimer(tt, nowUtc);
                        else StartTimer(tt, nowUtc);
                        stateChanged = true;
                    }
                    break;

                case MagicActionOp.TimerReset:
                    if (GetTimer(working, act.Target) is { } tr)
                    {
                        tr.AccumulatedSeconds = 0;
                        tr.IsRunning = false;
                        tr.StartedUtcUnixMs = null;
                        stateChanged = true;
                    }
                    break;

                case MagicActionOp.TimerSet:
                    if (GetTimer(working, act.Target) is { } tset)
                    {
                        if (!TryEvalDynamic(act.Seconds, evalCtx, out var secVal, out var err))
                            return Fault(currentState, err);
                        tset.DurationSeconds = Math.Clamp((int)Math.Round(MagicExpressionEngine.ToDouble(secVal, 1500)), 1, 86_400);
                        tset.AccumulatedSeconds = 0;
                        tset.IsRunning = false;
                        tset.StartedUtcUnixMs = null;
                        stateChanged = true;
                    }
                    break;

                case MagicActionOp.RefreshSource:
                    if (!string.IsNullOrEmpty(act.SourceId))
                        refreshIds.Add(act.SourceId);
                    break;

                case MagicActionOp.CopyText:
                    if (!TryEvalDynamic(act.Text, evalCtx, out var copyObj, out var cErr))
                        return Fault(currentState, cErr);
                    copyText = MagicExpressionEngine.ToDisplayString(copyObj);
                    break;

                case MagicActionOp.OpenUrl:
                    if (act.OpenUrl is not null)
                        openUrl = act.OpenUrl;
                    break;

                case MagicActionOp.HttpRequest:
                    if (!string.IsNullOrWhiteSpace(act.HttpUrl))
                        httpRequests.Add(act);
                    break;

                case MagicActionOp.MediaControl:
                    if (!string.IsNullOrWhiteSpace(act.MediaCommand))
                        mediaCommand = act.MediaCommand;
                    break;

                case MagicActionOp.OpenXLogin:
                    openXLogin = true;
                    break;
            }
        }

        return (working, new MagicReduceEffects(
            stateChanged,
            false,
            null,
            notice,
            refreshIds.ToImmutable(),
            copyText,
            openUrl,
            httpRequests.ToImmutable(),
            mediaCommand,
            openXLogin));
    }

    public static (MagicViewNode? Root, ImmutableArray<MagicIssue> Issues) ProjectViewTree(
        MagicCompiledPlan plan,
        MagicWidgetStateBag state,
        IReadOnlyDictionary<string, MagicSourceDataSnapshot> sources,
        DateTimeOffset nowUtc)
    {
        var issues = ImmutableArray.CreateBuilder<MagicIssue>();
        var ctx = new MagicEvalContext(state, sources, nowUtc);
        var root = ProjectNode(plan.Root, ctx, issues);
        return (root, issues.ToImmutable());
    }

    private static MagicViewNode ProjectNode(
        MagicNodePlan node,
        MagicEvalContext ctx,
        ImmutableArray<MagicIssue>.Builder issues)
    {
        string text = EvalString(node.Text, ctx, node.Id, issues);
        string? subtext = node.Subtext is null ? null : EvalString(node.Subtext, ctx, node.Id, issues);
        string? unit = node.Unit is null ? null : EvalString(node.Unit, ctx, node.Id, issues);
        string? icon = node.Icon is null ? null : EvalString(node.Icon, ctx, node.Id, issues);
        if (!string.IsNullOrEmpty(icon) && !MagicIconCatalog.Supported.Contains(icon))
            icon = "Sparkles";

        MagicTone tone = ParseDynamicTone(node.Tone, ctx, node.Id, issues);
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
                    object? rawMetricVal = EvalObject(node.Value, ctx, node.Id, issues);
                    string formattedVal = MagicExpressionEngine.ToDisplayString(rawMetricVal);
                    valNum = MagicExpressionEngine.ToDouble(rawMetricVal);
                    placeholder = text; // Label
                    text = formattedVal; // Primary value text
                    break;
                }

            case MagicNodeKind.ProgressBar:
            case MagicNodeKind.ProgressRing:
                valNum = MagicExpressionEngine.ToDouble(EvalObject(node.Value, ctx, node.Id, issues));
                maxNum = MagicExpressionEngine.ToDouble(EvalObject(node.Max, ctx, node.Id, issues), 100);
                break;

            case MagicNodeKind.Toggle:
                isChecked = MagicExpressionEngine.ToBool(EvalObject(node.Checked, ctx, node.Id, issues));
                break;

            case MagicNodeKind.TextInput:
                text = node.Value is null ? string.Empty : EvalString(node.Value, ctx, node.Id, issues);
                placeholder = node.Placeholder;
                break;

            case MagicNodeKind.Checklist:
            {
                placeholder = node.EmptyText ?? "暂无事项";
                if (!string.IsNullOrEmpty(node.ItemsStateKey) &&
                    ctx.State.Values.TryGetValue(node.ItemsStateKey, out var lo) &&
                    lo is List<MagicListRow> listRows)
                {
                    var rb = ImmutableArray.CreateBuilder<MagicRowView>(listRows.Count);
                    foreach (var r in listRows)
                    {
                        string label = r.Fields is not null && r.Fields.TryGetValue("label", out var lv)
                            ? MagicExpressionEngine.ToDisplayString(lv)
                            : MagicExpressionEngine.ToDisplayString(r.ScalarValue);
                        bool done = r.Fields is not null && r.Fields.TryGetValue("done", out var dv) && MagicExpressionEngine.ToBool(dv);
                        rb.Add(new MagicRowView(r.RowId, label, null, done));
                    }
                    rows = rb.ToImmutable();
                }
                break;
            }

            case MagicNodeKind.List:
            {
                placeholder = node.EmptyText ?? "暂无记录";
                if (!string.IsNullOrEmpty(node.ItemsStateKey) &&
                    ctx.State.Values.TryGetValue(node.ItemsStateKey, out var lo) &&
                    lo is List<MagicListRow> listRows)
                {
                    var rb = ImmutableArray.CreateBuilder<MagicRowView>(listRows.Count);
                    foreach (var r in listRows)
                    {
                        var rowCtx = ctx with { Item = r };
                        string rowText = EvalString(node.RowText, rowCtx, node.Id, issues);
                        string? rightText = node.RightText is null ? null : EvalString(node.RightText, rowCtx, node.Id, issues);
                        rb.Add(new MagicRowView(r.RowId, rowText, rightText, false));
                    }
                    rows = rb.ToImmutable();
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
                var rawSeries = EvalObject(node.SparklineValues, ctx, node.Id, issues);
                if (rawSeries is ImmutableArray<double> arr)
                {
                    series = arr;
                }
                else if (rawSeries is List<MagicListRow> numRows)
                {
                    series = numRows
                        .Select(r => MagicExpressionEngine.ToDouble(r.ScalarValue))
                        .Where(double.IsFinite)
                        .Take(64)
                        .ToImmutableArray();
                }
                break;
            }
        }

        var childrenBuilder = node.Children.IsDefaultOrEmpty
            ? ImmutableArray<MagicViewNode>.Empty
            : node.Children.Select(c => ProjectNode(c, ctx, issues)).ToImmutableArray();

        return new MagicViewNode(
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
            Children: childrenBuilder,
            FeedItems: feedItems,
            RotateSeconds: rotateSeconds,
            FeedPinnable: node.FeedPinnable,
            FeedItemsPerPage: node.FeedItemsPerPage);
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
        var builder = ImmutableArray.CreateBuilder<MagicFeedItemView>(effectiveMax);
        var pinnedKeySet = new HashSet<string>(StringComparer.Ordinal);
        var pinnedTitleSet = new HashSet<string>(StringComparer.Ordinal);

        // 1. Pinned items ALWAYS stay preserved (never evicted by rolling refreshes!)
        if (pinnedItems is not null && pinnedItems.Count > 0)
        {
            foreach (var pin in pinnedItems.OrderByDescending(p => p.PinnedAtUtc))
            {
                if (!sourceIds.Contains(pin.SourceId, StringComparer.Ordinal)) continue;
                if (!pinnedKeySet.Add(pin.ItemKey)) continue;
                string normPin = NormalizeTitleForDedup(pin.Title);
                if (normPin.Length > 0) pinnedTitleSet.Add(normPin);

                Uri? pinUri = !string.IsNullOrWhiteSpace(pin.Url) && Uri.TryCreate(pin.Url, UriKind.Absolute, out var pu) ? pu : null;
                builder.Add(new MagicFeedItemView(
                    SourceId: pin.SourceId,
                    ItemKey: pin.ItemKey,
                    Title: pin.Title,
                    TimeText: FormatFeedTime(pin.PublishedUtc, localNowDate),
                    SourceName: pin.SourceName,
                    UrlHost: pinUri?.IdnHost,
                    CanOpen: pinUri is not null,
                    IsPinned: true));
            }
        }

        var dedup = new Dictionary<string, (MagicFeedItemRecord Item, int Order)>(StringComparer.Ordinal);
        int order = 0;
        foreach (string sid in sourceIds)
        {
            if (!sources.TryGetValue(sid, out var snap) || snap.Items.IsDefaultOrEmpty) continue;
            foreach (var item in snap.Items)
            {
                if (pinnedKeySet.Contains(item.ItemKey)) continue;
                string normTitle = NormalizeTitleForDedup(item.Title);
                if (normTitle.Length == 0 || pinnedTitleSet.Contains(normTitle)) continue;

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

        int remainingSlots = Math.Max(0, effectiveMax - builder.Count);
        if (dedup.Count > 0 && remainingSlots > 0)
        {
            var sorted = dedup.Values
                .OrderByDescending(x => x.Item.PublishedUtc ?? DateTimeOffset.MinValue)
                .ThenBy(x => x.Order)
                .Select(x => x.Item)
                .ToList();

            List<MagicFeedItemRecord> selected;
            if (withinHours > 0)
            {
                var cutoff = nowUtc.AddHours(-withinHours);
                var recent = sorted.Where(i => i.PublishedUtc.HasValue && i.PublishedUtc.Value >= cutoff).ToList();
                // #205 non-empty fallback: if <3 items within window (e.g. dawn/weekend/no timestamp), keep latest 8
                selected = recent.Count >= 3
                    ? recent.Take(remainingSlots).ToList()
                    : sorted.Take(Math.Min(8, remainingSlots)).ToList();
            }
            else
            {
                selected = sorted.Take(remainingSlots).ToList();
            }

            foreach (var item in selected)
            {
                string? timeText = FormatFeedTime(item.PublishedUtc, localNowDate);
                builder.Add(new MagicFeedItemView(
                    SourceId: item.SourceId,
                    ItemKey: item.ItemKey,
                    Title: item.Title,
                    TimeText: timeText,
                    SourceName: item.SourceName,
                    UrlHost: item.ValidatedUrl?.IdnHost,
                    CanOpen: item.ValidatedUrl is not null,
                    IsPinned: false));
            }
        }

        return builder.ToImmutable();
    }

    private static string NormalizeTitleForDedup(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var sb = new System.Text.StringBuilder(title.Length);
        foreach (char c in title)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string? FormatFeedTime(DateTimeOffset? publishedUtc, DateTime localNowDate)
    {
        if (!publishedUtc.HasValue) return null;
        var local = publishedUtc.Value.ToLocalTime();
        return local.Date == localNowDate
            ? local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : local.ToString("MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static object? EvalObject(MagicDynamicValue? dyn, MagicEvalContext ctx, string nodeId, ImmutableArray<MagicIssue>.Builder issues)
    {
        if (dyn is null) return null;
        if (!dyn.IsExpression) return dyn.LiteralValue;
        if (dyn.Expr is null) return null;
        if (MagicExpressionEngine.TryEvaluate(dyn.Expr, ctx, out var res, out var err))
            return res;
        issues.Add(new MagicIssue("EVAL_ERROR", nodeId, err));
        return null;
    }

    private static string EvalString(MagicDynamicValue? dyn, MagicEvalContext ctx, string nodeId, ImmutableArray<MagicIssue>.Builder issues)
        => MagicExpressionEngine.ToDisplayString(EvalObject(dyn, ctx, nodeId, issues));

    private static MagicTone ParseDynamicTone(MagicDynamicValue? dyn, MagicEvalContext ctx, string nodeId, ImmutableArray<MagicIssue>.Builder issues)
    {
        if (dyn is null) return MagicTone.Primary;
        string s = EvalString(dyn, ctx, nodeId, issues).ToLowerInvariant();
        return s switch
        {
            "muted" => MagicTone.Muted,
            "accent" => MagicTone.Accent,
            "success" => MagicTone.Success,
            "warning" => MagicTone.Warning,
            "danger" => MagicTone.Danger,
            _ => MagicTone.Primary
        };
    }

    private static bool TryEvalDynamic(MagicDynamicValue? dyn, MagicEvalContext ctx, out object? val, out string error)
    {
        val = null;
        error = string.Empty;
        if (dyn is null) return true;
        if (!dyn.IsExpression) { val = dyn.LiteralValue; return true; }
        if (dyn.Expr is null) return true;
        return MagicExpressionEngine.TryEvaluate(dyn.Expr, ctx, out val, out error);
    }

    private static (MagicWidgetStateBag, MagicReduceEffects) Fault(MagicWidgetStateBag original, string detail) =>
        (original, new MagicReduceEffects(false, true, detail, null, ImmutableArray<string>.Empty, null, null));

    private static MagicTimerValue? GetTimer(MagicWidgetStateBag state, string? key) =>
        !string.IsNullOrEmpty(key) && state.Values.TryGetValue(key, out var v) ? v as MagicTimerValue : null;

    private static void StartTimer(MagicTimerValue timer, DateTimeOffset nowUtc)
    {
        if (timer.IsRunning) return;
        if (timer.Mode == MagicTimerMode.Countdown && timer.GetRemainingSeconds(nowUtc) <= 0.001)
        {
            timer.AccumulatedSeconds = 0;
        }
        timer.IsRunning = true;
        timer.StartedUtcUnixMs = nowUtc.ToUnixTimeMilliseconds();
    }

    private static void PauseTimer(MagicTimerValue timer, DateTimeOffset nowUtc)
    {
        if (!timer.IsRunning) return;
        timer.AccumulatedSeconds = timer.GetElapsedSeconds(nowUtc);
        timer.IsRunning = false;
        timer.StartedUtcUnixMs = null;
    }

    private static bool GetTargetValue(MagicWidgetStateBag state, string? key, string? field, out object? val)
    {
        val = null;
        if (string.IsNullOrEmpty(key) || !state.Values.TryGetValue(key, out var rootVal)) return false;
        if (string.IsNullOrEmpty(field)) { val = rootVal; return true; }
        if (rootVal is Dictionary<string, object> obj && obj.TryGetValue(field, out var fv))
        {
            val = fv;
            return true;
        }
        return false;
    }

    private static bool SetTargetValue(MagicCompiledPlan plan, MagicWidgetStateBag state, string? key, string? field, object? rawVal)
    {
        if (string.IsNullOrEmpty(key) || !plan.StateSpecs.TryGetValue(key, out var spec)) return false;
        if (string.IsNullOrEmpty(field))
        {
            if (spec.Kind is MagicValueKind.String or MagicValueKind.Number or MagicValueKind.Boolean)
            {
                state.Values[key] = MagicValidator.CoerceScalar(rawVal ?? spec.DefaultValue, spec.Kind);
                return true;
            }
            return false;
        }

        if (spec.Kind == MagicValueKind.Object &&
            state.Values.TryGetValue(key, out var rootObj) &&
            rootObj is Dictionary<string, object> dict)
        {
            var fSpec = spec.RecordFields.FirstOrDefault(f => f.Name == field);
            if (fSpec is null) return false;
            dict[field] = MagicValidator.CoerceScalar(rawVal ?? fSpec.DefaultValue, fSpec.Kind);
            return true;
        }
        return false;
    }

    private static object CreateDefaultValue(MagicStateKeySpec spec, DateTimeOffset nowUtc) => spec.Kind switch
    {
        MagicValueKind.Object => new Dictionary<string, object>((Dictionary<string, object>)spec.DefaultValue, StringComparer.Ordinal),
        MagicValueKind.List => ((List<MagicListRow>)spec.DefaultValue).Select(r => r.Clone()).ToList(),
        MagicValueKind.Timer => new MagicTimerValue
        {
            Mode = spec.TimerMode,
            DurationSeconds = spec.TimerDurationSeconds,
            AccumulatedSeconds = spec.TimerMode == MagicTimerMode.Stopwatch ? spec.TimerDurationSeconds : 0,
            IsRunning = spec.TimerAutoStart,
            StartedUtcUnixMs = spec.TimerAutoStart ? nowUtc.ToUnixTimeMilliseconds() : null
        },
        _ => spec.DefaultValue
    };
}
