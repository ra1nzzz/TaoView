using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace TaoView.Services.Magic;

/// <summary>
/// Allocation-free 0/1/2/3-argument function evaluator for MagicExpressionEngine.
/// </summary>
internal static class MagicExpressionFunctions
{
    private static readonly string[] ZhWeekdays = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    public static MagicExprValue Evaluate(
        MagicExprFunctionId functionId,
        string functionName,
        in MagicExprValue arg0,
        in MagicExprValue arg1,
        in MagicExprValue arg2,
        int argCount,
        MagicEvalContext ctx,
        ref int steps,
        out string error)
    {
        error = string.Empty;

        switch (functionId)
        {
            case MagicExprFunctionId.Now:
                return MagicExprValue.FromNumber(ctx.NowUtc.ToUnixTimeSeconds());

            case MagicExprFunctionId.FormatTime:
            {
                string pattern = MagicExpressionEngine.ToDisplayString(in arg0);
                DateTimeOffset dt = argCount == 2
                    ? ctx.NowUtc.ToOffset(TimeSpan.FromHours(Math.Clamp(MagicExpressionEngine.ToDouble(in arg1), -12, 14)))
                    : ctx.NowUtc.ToLocalTime();
                return MagicExprValue.FromString(FormatSafeTime(dt, pattern));
            }

            case MagicExprFunctionId.FormatDuration:
            {
                long totalSec = (long)Math.Floor(Math.Max(0, MagicExpressionEngine.ToDouble(in arg0)));
                long hours = totalSec / 3600;
                long mins = (totalSec % 3600) / 60;
                long secs = totalSec % 60;
                string formatted = hours > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{mins:00}:{secs:00}")
                    : string.Create(CultureInfo.InvariantCulture, $"{mins:00}:{secs:00}");
                return MagicExprValue.FromString(formatted);
            }

            case MagicExprFunctionId.DaysUntil:
            {
                string s = MagicExpressionEngine.ToDisplayString(in arg0);
                if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var target))
                    return MagicExprValue.FromNumber(0.0);
                var today = DateOnly.FromDateTime(ctx.NowUtc.ToLocalTime().DateTime);
                return MagicExprValue.FromNumber(target.DayNumber - today.DayNumber);
            }

            case MagicExprFunctionId.DaysSince:
            {
                string s = MagicExpressionEngine.ToDisplayString(in arg0);
                if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                    return MagicExprValue.FromNumber(0.0);
                var today = DateOnly.FromDateTime(ctx.NowUtc.ToLocalTime().DateTime);
                return MagicExprValue.FromNumber(today.DayNumber - start.DayNumber);
            }

            case MagicExprFunctionId.Elapsed:
                return MagicExprValue.FromNumber(
                    arg0.Kind == MagicExprValueKind.Object && arg0.ObjectValue is MagicTimerValue te
                        ? Math.Floor(te.GetElapsedSeconds(ctx.NowUtc))
                        : 0.0);

            case MagicExprFunctionId.Remaining:
                return MagicExprValue.FromNumber(
                    arg0.Kind == MagicExprValueKind.Object && arg0.ObjectValue is MagicTimerValue tr
                        ? Math.Ceiling(tr.GetRemainingSeconds(ctx.NowUtc))
                        : 0.0);

            case MagicExprFunctionId.Duration:
                return MagicExprValue.FromNumber(
                    arg0.Kind == MagicExprValueKind.Object && arg0.ObjectValue is MagicTimerValue td && td.Mode == MagicTimerMode.Countdown
                        ? (double)td.DurationSeconds
                        : 0.0);

            case MagicExprFunctionId.IsRunning:
                return MagicExprValue.FromBool(
                    arg0.Kind == MagicExprValueKind.Object && arg0.ObjectValue is MagicTimerValue ti && ti.IsRunning);

            case MagicExprFunctionId.FormatNumber:
            {
                double val = MagicExpressionEngine.ToDouble(in arg0);
                int dec = argCount == 2 ? Math.Clamp((int)Math.Round(MagicExpressionEngine.ToDouble(in arg1)), 0, 6) : 0;
                return MagicExprValue.FromString(val.ToString(GetNumberFormat(dec), CultureInfo.InvariantCulture));
            }

            case MagicExprFunctionId.Fixed:
            {
                double val = MagicExpressionEngine.ToDouble(in arg0);
                int dec = argCount == 2 ? Math.Clamp((int)Math.Round(MagicExpressionEngine.ToDouble(in arg1)), 0, 6) : 2;
                return MagicExprValue.FromString(val.ToString(GetFixedFormat(dec), CultureInfo.InvariantCulture));
            }

            case MagicExprFunctionId.Clamp:
            {
                double v = MagicExpressionEngine.ToDouble(in arg0);
                double lo = MagicExpressionEngine.ToDouble(in arg1);
                double hi = MagicExpressionEngine.ToDouble(in arg2);
                if (lo > hi) (lo, hi) = (hi, lo);
                return MagicExprValue.FromNumber(Math.Clamp(v, lo, hi));
            }

            case MagicExprFunctionId.Round:
                return MagicExprValue.FromNumber(Math.Round(MagicExpressionEngine.ToDouble(in arg0), MidpointRounding.AwayFromZero));

            case MagicExprFunctionId.Abs:
                return MagicExprValue.FromNumber(Math.Abs(MagicExpressionEngine.ToDouble(in arg0)));

            case MagicExprFunctionId.Min:
                return MagicExprValue.FromNumber(Math.Min(MagicExpressionEngine.ToDouble(in arg0), MagicExpressionEngine.ToDouble(in arg1)));

            case MagicExprFunctionId.Max:
                return MagicExprValue.FromNumber(Math.Max(MagicExpressionEngine.ToDouble(in arg0), MagicExpressionEngine.ToDouble(in arg1)));

            case MagicExprFunctionId.Length:
                if (arg0.Kind == MagicExprValueKind.String)
                    return MagicExprValue.FromNumber(arg0.StringValue?.Length ?? 0);
                if (arg0.Kind == MagicExprValueKind.Object)
                {
                    return MagicExprValue.FromNumber(arg0.ObjectValue switch
                    {
                        List<MagicListRow> list => list.Count,
                        ImmutableArray<double> arr => arr.Length,
                        _ => 0.0
                    });
                }
                return MagicExprValue.FromNumber(0.0);

            case MagicExprFunctionId.String:
                return MagicExprValue.FromString(MagicExpressionEngine.ToDisplayString(in arg0));

            case MagicExprFunctionId.CountWhere:
            {
                if (arg0.Kind != MagicExprValueKind.Object || arg0.ObjectValue is not List<MagicListRow> list)
                    return MagicExprValue.FromNumber(0.0);
                string field = MagicExpressionEngine.ToDisplayString(in arg1);
                int count = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    if (++steps > MagicExpressionEngine.MaxEvalSteps)
                    {
                        error = $"表达式求值步数超过上限 ({MagicExpressionEngine.MaxEvalSteps})";
                        return MagicExprValue.Null;
                    }
                    var row = list[i];
                    if (row.Fields is not null && row.Fields.TryGetValue(field, out var fv))
                    {
                        var fvVal = MagicExprValue.FromObject(fv);
                        if (MagicExpressionEngine.ValuesEqual(in fvVal, in arg2))
                            count++;
                    }
                }
                return MagicExprValue.FromNumber(count);
            }

            case MagicExprFunctionId.CurrentLyric:
            {
                string lrcRaw = arg0.Kind == MagicExprValueKind.String
                    ? (arg0.StringValue ?? string.Empty)
                    : MagicExpressionEngine.ToDisplayString(in arg0);
                double posSec = Math.Max(0, MagicExpressionEngine.ToDouble(in arg1));
                return MagicExprValue.FromString(MagicLyricTimeline.Evaluate(lrcRaw, posSec));
            }

            default:
                error = $"不支持的函数：{functionName}";
                return MagicExprValue.Null;
        }
    }

    private static string GetNumberFormat(int dec) => dec switch
    {
        0 => "N0",
        1 => "N1",
        2 => "N2",
        3 => "N3",
        4 => "N4",
        5 => "N5",
        _ => "N6"
    };

    private static string GetFixedFormat(int dec) => dec switch
    {
        0 => "F0",
        1 => "F1",
        2 => "F2",
        3 => "F3",
        4 => "F4",
        5 => "F5",
        _ => "F6"
    };

    private static string FormatSafeTime(DateTimeOffset dt, string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return dt.ToString("HH:mm", CultureInfo.InvariantCulture);
        ReadOnlySpan<char> p = pattern.Length > 32 ? pattern.AsSpan(0, 32) : pattern.AsSpan();
        string weekday = ZhWeekdays[(int)dt.DayOfWeek];

        var sb = new StringBuilder(p.Length + 8);
        for (int i = 0; i < p.Length;)
        {
            if (MatchAt(p, i, "yyyy")) { sb.Append(dt.Year.ToString("0000", CultureInfo.InvariantCulture)); i += 4; }
            else if (MatchAt(p, i, "ddd")) { sb.Append(weekday); i += 3; }
            else if (MatchAt(p, i, "MM")) { sb.Append(dt.Month.ToString("00", CultureInfo.InvariantCulture)); i += 2; }
            else if (MatchAt(p, i, "dd")) { sb.Append(dt.Day.ToString("00", CultureInfo.InvariantCulture)); i += 2; }
            else if (MatchAt(p, i, "HH")) { sb.Append(dt.Hour.ToString("00", CultureInfo.InvariantCulture)); i += 2; }
            else if (MatchAt(p, i, "mm")) { sb.Append(dt.Minute.ToString("00", CultureInfo.InvariantCulture)); i += 2; }
            else if (MatchAt(p, i, "ss")) { sb.Append(dt.Second.ToString("00", CultureInfo.InvariantCulture)); i += 2; }
            else { sb.Append(p[i]); i++; }
        }
        return sb.ToString();
    }

    private static bool MatchAt(ReadOnlySpan<char> s, int index, ReadOnlySpan<char> token) =>
        index + token.Length <= s.Length && s.Slice(index, token.Length).SequenceEqual(token);
}
