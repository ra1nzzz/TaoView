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
internal static partial class MagicReducer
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
    ///   running timer, or non-empty non-placeholder rendered text.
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

        if (plan.ActiveWhen is not null)
        {
            var evalCtx = new MagicEvalContext(state, sources, nowUtc);
            if (TryEvalComputedValue(plan.ActiveWhen, evalCtx, out var val, out _))
                return MagicExpressionEngine.ToBool(in val);
            return false;
        }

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

        if (plan.HasTimers)
            return HasActiveRunningTimer(state);

        if (externalActiveOverride == true)
            return true;

        if (hasPublic)
        {
            bool anyPublicOnline = false;
            foreach (var s in plan.DataSources.Values)
            {
                if (s.Kind == MagicDataSourceKind.PublicHttps &&
                    sources.TryGetValue(s.Id, out var snap) &&
                    snap.LastSuccessUtc.HasValue &&
                    snap.ConsecutiveFailures == 0)
                {
                    anyPublicOnline = true;
                    break;
                }
            }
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
            for (int i = 0; i < node.Children.Length; i++)
            {
                if (HasAnyNonIdleRenderedText(node.Children[i])) return true;
            }
        }
        return false;
    }

    public static bool HasActiveRunningTimer(MagicWidgetStateBag state)
    {
        foreach (var v in state.Values.Values)
        {
            if (v is MagicTimerValue { IsRunning: true })
                return true;
        }
        return false;
    }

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
            for (int i = 0; i < listRows.Count; i++)
            {
                if (listRows[i].RowId == input.RowId.Value)
                {
                    activeRow = listRows[i];
                    break;
                }
            }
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
                    if (!TryEvalComputed(act.Value, evalCtx, out var newVal, out var err))
                        return Fault(currentState, err);
                    if (SetTargetValue(plan, working, act.Target, act.TargetField, newVal))
                        stateChanged = true;
                    break;
                }

                case MagicActionOp.Increment:
                {
                    if (!TryEvalComputedValue(act.By, evalCtx, out var byVal, out var err))
                        return Fault(currentState, err);
                    double delta = MagicExpressionEngine.ToDouble(in byVal, 1);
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
                                if (!TryEvalComputed(dyn, evalCtx, out var evaluated, out var err))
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
                        if (!TryEvalComputed(act.Value, evalCtx, out var evaluated, out var err))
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
                        if (!TryEvalComputedValue(act.Seconds, evalCtx, out var secVal, out var err))
                            return Fault(currentState, err);
                        tset.DurationSeconds = Math.Clamp((int)Math.Round(MagicExpressionEngine.ToDouble(in secVal, 1500)), 1, 86_400);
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
                    if (!TryEvalComputedValue(act.Text, evalCtx, out var copyVal, out var cErr))
                        return Fault(currentState, cErr);
                    copyText = MagicExpressionEngine.ToDisplayString(in copyVal);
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

    private static bool TryEvalComputed(MagicDynamicValue? dyn, MagicEvalContext ctx, out object? val, out string error)
    {
        val = null;
        error = string.Empty;
        if (dyn is null) return true;
        if (!dyn.IsExpression) { val = dyn.LiteralValue; return true; }
        if (dyn.Expr is null) return true;
        return MagicExpressionEngine.TryEvaluate(dyn.Expr, ctx, out val, out error);
    }

    private static bool TryEvalComputedValue(MagicDynamicValue? dyn, MagicEvalContext ctx, out MagicExprValue val, out string error)
    {
        val = MagicExprValue.Null;
        error = string.Empty;
        if (dyn is null) return true;
        if (!dyn.IsExpression) { val = MagicExprValue.FromObject(dyn.LiteralValue); return true; }
        if (dyn.Expr is null) return true;
        return MagicExpressionEngine.TryEvaluateValue(dyn.Expr, ctx, out val, out error);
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
