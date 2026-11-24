using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace TaoView.Services.Magic;

internal enum MagicExprTokenKind
{
    End, Number, String, Identifier,
    LParen, RParen, Comma, Dot, Question, Colon,
    Plus, Minus, Star, Slash, Percent, Bang,
    EqEq, BangEq, Lt, LtEq, Gt, GtEq, AndAnd, OrOr
}

internal readonly record struct MagicExprToken(MagicExprTokenKind Kind, string Text, double NumberValue = 0);

internal abstract record MagicExprNode;
internal sealed record LiteralExpr(object Value) : MagicExprNode;
internal sealed record PathExpr(ImmutableArray<string> Segments) : MagicExprNode;
internal sealed record UnaryExpr(MagicExprTokenKind Op, MagicExprNode Operand) : MagicExprNode;
internal sealed record BinaryExpr(MagicExprTokenKind Op, MagicExprNode Left, MagicExprNode Right) : MagicExprNode;
internal sealed record TernaryExpr(MagicExprNode Condition, MagicExprNode WhenTrue, MagicExprNode WhenFalse) : MagicExprNode;
internal sealed record CallExpr(string Name, ImmutableArray<MagicExprNode> Args) : MagicExprNode;

internal sealed record MagicCompiledExpr(
    string Raw,
    MagicExprNode Root,
    MagicTickRequirement TickRequirement,
    bool UsesClock,
    bool UsesNetwork);

internal sealed record MagicEvalContext(
    MagicWidgetStateBag State,
    IReadOnlyDictionary<string, MagicSourceDataSnapshot> Sources,
    DateTimeOffset NowUtc,
    MagicListRow? Item = null,
    string? EventText = null,
    bool? EventChecked = null);

/// <summary>
/// Deterministic, zero-reflection, bounded AST expression compiler and evaluator:
/// - Max source length: 256 chars, max AST nodes: 64, max depth: 16, max eval steps: 128.
/// - Safe string + scalar concatenation (capped at 256 chars), safe div-by-zero error return.
/// - All 16 deterministic pure functions (time, timer, numbers, string/list helpers).
/// </summary>
internal static class MagicExpressionEngine
{
    public const int MaxExpressionLength = 256;
    public const int MaxAstNodes = 64;
    public const int MaxAstDepth = 16;
    public const int MaxEvalSteps = 128;
    public const int MaxStringResultLength = 256;

    private static readonly string[] ZhWeekdays = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    private static readonly Dictionary<string, (int MinArgs, int MaxArgs)> AllowedFunctions = new(StringComparer.Ordinal)
    {
        ["now"] = (0, 0),
        ["formatTime"] = (1, 2),
        ["formatDuration"] = (1, 1),
        ["daysUntil"] = (1, 1),
        ["daysSince"] = (1, 1),
        ["elapsed"] = (1, 1),
        ["remaining"] = (1, 1),
        ["duration"] = (1, 1),
        ["isRunning"] = (1, 1),
        ["formatNumber"] = (1, 2),
        ["fixed"] = (1, 2),
        ["clamp"] = (3, 3),
        ["round"] = (1, 1),
        ["abs"] = (1, 1),
        ["min"] = (2, 2),
        ["max"] = (2, 2),
        ["length"] = (1, 1),
        ["string"] = (1, 1),
        ["countWhere"] = (3, 3),
        ["currentLyric"] = (2, 2)
    };

    public static bool TryCompile(
        string raw,
        bool allowItem,
        bool allowEventText,
        bool allowEventChecked,
        out MagicCompiledExpr? compiled,
        out string error)
    {
        compiled = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "表达式不能为空";
            return false;
        }
        if (raw.Length > MaxExpressionLength)
        {
            error = $"表达式超过 {MaxExpressionLength} 字符上限";
            return false;
        }

        if (!TryTokenize(raw, out var tokens, out error))
            return false;

        var parser = new Parser(tokens, allowItem, allowEventText, allowEventChecked);
        if (!parser.TryParse(out var root, out error) || root is null)
            return false;

        compiled = new MagicCompiledExpr(
            raw,
            root,
            parser.TickRequirement,
            parser.UsesClock,
            parser.UsesNetwork);
        return true;
    }

    public static bool TryEvaluate(
        MagicCompiledExpr expr,
        MagicEvalContext ctx,
        out object? result,
        out string error)
    {
        int steps = 0;
        try
        {
            result = EvalNode(expr.Root, ctx, ref steps, out error);
            return string.IsNullOrEmpty(error);
        }
        catch (Exception ex)
        {
            result = null;
            error = ex.Message;
            return false;
        }
    }

    public static string ToDisplayString(object? value) => value switch
    {
        null => string.Empty,
        string s => s.Length > MaxStringResultLength ? s[..MaxStringResultLength] : s,
        bool b => b ? "true" : "false",
        double d => FormatCompactNumber(d),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        _ => string.Empty
    };

    public static double ToDouble(object? value, double fallback = 0) => value switch
    {
        double d when double.IsFinite(d) => d,
        int i => i,
        long l => l,
        bool b => b ? 1 : 0,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) => parsed,
        _ => fallback
    };

    public static bool ToBool(object? value) => value switch
    {
        bool b => b,
        double d => Math.Abs(d) > 1e-9,
        int i => i != 0,
        long l => l != 0,
        string s => !string.IsNullOrEmpty(s) && !s.Equals("false", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static string FormatCompactNumber(double d)
    {
        if (!double.IsFinite(d)) return "0";
        if (Math.Abs(d - Math.Round(d)) < 1e-9 && Math.Abs(d) < 1e15)
            return ((long)Math.Round(d)).ToString(CultureInfo.InvariantCulture);
        return Math.Round(d, 6).ToString("G12", CultureInfo.InvariantCulture);
    }

    private static object? EvalNode(MagicExprNode node, MagicEvalContext ctx, ref int steps, out string error)
    {
        error = string.Empty;
        if (++steps > MaxEvalSteps)
        {
            error = $"表达式求值步数超过上限 ({MaxEvalSteps})";
            return null;
        }

        switch (node)
        {
            case LiteralExpr lit:
                return lit.Value;

            case PathExpr path:
                return ResolvePath(path.Segments, ctx, out error);

            case UnaryExpr un:
            {
                var v = EvalNode(un.Operand, ctx, ref steps, out error);
                if (!string.IsNullOrEmpty(error)) return null;
                return un.Op switch
                {
                    MagicExprTokenKind.Bang => !ToBool(v),
                    MagicExprTokenKind.Minus => -ToDouble(v),
                    _ => v
                };
            }

            case TernaryExpr tern:
            {
                var cond = EvalNode(tern.Condition, ctx, ref steps, out error);
                if (!string.IsNullOrEmpty(error)) return null;
                return ToBool(cond)
                    ? EvalNode(tern.WhenTrue, ctx, ref steps, out error)
                    : EvalNode(tern.WhenFalse, ctx, ref steps, out error);
            }

            case BinaryExpr bin:
                return EvalBinary(bin, ctx, ref steps, out error);

            case CallExpr call:
                return EvalCall(call, ctx, ref steps, out error);

            default:
                error = "不支持的表达式节点";
                return null;
        }
    }

    private static object? EvalBinary(BinaryExpr bin, MagicEvalContext ctx, ref int steps, out string error)
    {
        // Short-circuit boolean/fallback operators (JS-style operand value semantics so `title || "未播放"` returns title!)
        if (bin.Op == MagicExprTokenKind.AndAnd)
        {
            var left = EvalNode(bin.Left, ctx, ref steps, out error);
            if (!string.IsNullOrEmpty(error)) return null;
            if (!ToBool(left)) return left;
            var right = EvalNode(bin.Right, ctx, ref steps, out error);
            return string.IsNullOrEmpty(error) ? right : null;
        }
        if (bin.Op == MagicExprTokenKind.OrOr)
        {
            var left = EvalNode(bin.Left, ctx, ref steps, out error);
            if (!string.IsNullOrEmpty(error)) return null;
            if (ToBool(left)) return left;
            var right = EvalNode(bin.Right, ctx, ref steps, out error);
            return string.IsNullOrEmpty(error) ? right : null;
        }

        var l = EvalNode(bin.Left, ctx, ref steps, out error);
        if (!string.IsNullOrEmpty(error)) return null;
        var r = EvalNode(bin.Right, ctx, ref steps, out error);
        if (!string.IsNullOrEmpty(error)) return null;

        switch (bin.Op)
        {
            case MagicExprTokenKind.Plus:
                if (l is string || r is string)
                {
                    string combined = ToDisplayString(l) + ToDisplayString(r);
                    return combined.Length > MaxStringResultLength ? combined[..MaxStringResultLength] : combined;
                }
                return ClampFinite(ToDouble(l) + ToDouble(r));

            case MagicExprTokenKind.Minus:
                return ClampFinite(ToDouble(l) - ToDouble(r));

            case MagicExprTokenKind.Star:
                return ClampFinite(ToDouble(l) * ToDouble(r));

            case MagicExprTokenKind.Slash:
            {
                double denom = ToDouble(r);
                if (Math.Abs(denom) < 1e-12)
                {
                    error = "除数不能为 0";
                    return null;
                }
                return ClampFinite(ToDouble(l) / denom);
            }

            case MagicExprTokenKind.Percent:
            {
                double denom = ToDouble(r);
                if (Math.Abs(denom) < 1e-12)
                {
                    error = "取模除数不能为 0";
                    return null;
                }
                return ClampFinite(ToDouble(l) % denom);
            }

            case MagicExprTokenKind.EqEq:
                return ValuesEqual(l, r);

            case MagicExprTokenKind.BangEq:
                return !ValuesEqual(l, r);

            case MagicExprTokenKind.Lt:
                return ToDouble(l) < ToDouble(r);

            case MagicExprTokenKind.LtEq:
                return ToDouble(l) <= ToDouble(r);

            case MagicExprTokenKind.Gt:
                return ToDouble(l) > ToDouble(r);

            case MagicExprTokenKind.GtEq:
                return ToDouble(l) >= ToDouble(r);

            default:
                error = "未知二元运算符";
                return null;
        }
    }

    private static bool ValuesEqual(object? a, object? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (a is bool ba && b is bool bb) return ba == bb;
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.Ordinal);
        if (IsNumeric(a) && IsNumeric(b)) return Math.Abs(ToDouble(a) - ToDouble(b)) < 1e-9;
        return string.Equals(ToDisplayString(a), ToDisplayString(b), StringComparison.Ordinal);
    }

    private static bool IsNumeric(object? v) => v is double or int or long;

    private static double ClampFinite(double d) =>
        double.IsFinite(d) ? Math.Clamp(d, -1e12, 1e12) : 0;

    private static object? ResolvePath(ImmutableArray<string> segs, MagicEvalContext ctx, out string error)
    {
        error = string.Empty;
        if (segs.Length == 0) return null;

        string root = segs[0];
        if (root == "state")
        {
            if (segs.Length < 2) return null;
            if (!ctx.State.Values.TryGetValue(segs[1], out var val)) return null;
            if (segs.Length == 2) return val;
            if (val is Dictionary<string, object> obj && obj.TryGetValue(segs[2], out var fieldVal))
                return fieldVal;
            return null;
        }

        if (root == "source")
        {
            if (segs.Length < 3) return null;
            if (!ctx.Sources.TryGetValue(segs[1], out var src)) return null;
            string field = segs[2];
            if (field is "series" or "__series") return src.Series;
            return src.Fields.TryGetValue(field, out var fv) ? fv : null;
        }

        if (root == "item")
        {
            if (ctx.Item is null) return null;
            if (segs.Length == 1) return ctx.Item.ScalarValue ?? string.Empty;
            if (ctx.Item.Fields is not null && ctx.Item.Fields.TryGetValue(segs[1], out var iv))
                return iv;
            return null;
        }

        if (root == "event" && segs.Length == 2)
        {
            if (segs[1] == "text") return ctx.EventText ?? string.Empty;
            if (segs[1] == "checked") return ctx.EventChecked ?? false;
        }

        return null;
    }

    private static object? EvalCall(CallExpr call, MagicEvalContext ctx, ref int steps, out string error)
    {
        error = string.Empty;
        var args = new object?[call.Args.Length];
        for (int i = 0; i < call.Args.Length; i++)
        {
            args[i] = EvalNode(call.Args[i], ctx, ref steps, out error);
            if (!string.IsNullOrEmpty(error)) return null;
        }

        switch (call.Name)
        {
            case "now":
                return (double)ctx.NowUtc.ToUnixTimeSeconds();

            case "formatTime":
            {
                string pattern = ToDisplayString(args[0]);
                DateTimeOffset dt = args.Length == 2
                    ? ctx.NowUtc.ToOffset(TimeSpan.FromHours(Math.Clamp(ToDouble(args[1]), -12, 14)))
                    : ctx.NowUtc.ToLocalTime();
                return FormatSafeTime(dt, pattern);
            }

            case "formatDuration":
            {
                long totalSec = (long)Math.Floor(Math.Max(0, ToDouble(args[0])));
                long hours = totalSec / 3600;
                long mins = (totalSec % 3600) / 60;
                long secs = totalSec % 60;
                return hours > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{mins:00}:{secs:00}")
                    : string.Create(CultureInfo.InvariantCulture, $"{mins:00}:{secs:00}");
            }

            case "daysUntil":
            {
                string s = ToDisplayString(args[0]);
                if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var target))
                    return 0.0;
                var today = DateOnly.FromDateTime(ctx.NowUtc.ToLocalTime().DateTime);
                return (double)(target.DayNumber - today.DayNumber);
            }

            case "daysSince":
            {
                string s = ToDisplayString(args[0]);
                if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                    return 0.0;
                var today = DateOnly.FromDateTime(ctx.NowUtc.ToLocalTime().DateTime);
                return (double)(today.DayNumber - start.DayNumber);
            }

            case "elapsed":
                return args[0] is MagicTimerValue te ? Math.Floor(te.GetElapsedSeconds(ctx.NowUtc)) : 0.0;

            case "remaining":
                return args[0] is MagicTimerValue tr ? Math.Ceiling(tr.GetRemainingSeconds(ctx.NowUtc)) : 0.0;

            case "duration":
                return args[0] is MagicTimerValue td && td.Mode == MagicTimerMode.Countdown ? (double)td.DurationSeconds : 0.0;

            case "isRunning":
                return args[0] is MagicTimerValue ti && ti.IsRunning;

            case "formatNumber":
            {
                double val = ToDouble(args[0]);
                int dec = args.Length == 2 ? Math.Clamp((int)Math.Round(ToDouble(args[1])), 0, 6) : 0;
                return val.ToString($"N{dec}", CultureInfo.InvariantCulture);
            }

            case "fixed":
            {
                double val = ToDouble(args[0]);
                int dec = args.Length == 2 ? Math.Clamp((int)Math.Round(ToDouble(args[1])), 0, 6) : 2;
                return val.ToString($"F{dec}", CultureInfo.InvariantCulture);
            }

            case "clamp":
            {
                double v = ToDouble(args[0]);
                double lo = ToDouble(args[1]);
                double hi = ToDouble(args[2]);
                if (lo > hi) (lo, hi) = (hi, lo);
                return Math.Clamp(v, lo, hi);
            }

            case "round":
                return Math.Round(ToDouble(args[0]), MidpointRounding.AwayFromZero);

            case "abs":
                return Math.Abs(ToDouble(args[0]));

            case "min":
                return Math.Min(ToDouble(args[0]), ToDouble(args[1]));

            case "max":
                return Math.Max(ToDouble(args[0]), ToDouble(args[1]));

            case "length":
                return args[0] switch
                {
                    string s => (double)s.Length,
                    List<MagicListRow> list => (double)list.Count,
                    ImmutableArray<double> arr => (double)arr.Length,
                    _ => 0.0
                };

            case "string":
                return ToDisplayString(args[0]);

            case "countWhere":
            {
                if (args[0] is not List<MagicListRow> list) return 0.0;
                string field = ToDisplayString(args[1]);
                object? expected = args[2];
                int count = 0;
                foreach (var row in list)
                {
                    if (++steps > MaxEvalSteps)
                    {
                        error = $"表达式求值步数超过上限 ({MaxEvalSteps})";
                        return null;
                    }
                    if (row.Fields is not null && row.Fields.TryGetValue(field, out var fv) && ValuesEqual(fv, expected))
                        count++;
                }
                return (double)count;
            }

            case "currentLyric":
            {
                string lrcRaw = args[0] as string ?? ToDisplayString(args[0]);
                double posSec = Math.Max(0, ToDouble(args[1]));
                return EvalCurrentLyric(lrcRaw, posSec);
            }

            default:
                error = $"不支持的函数：{call.Name}";
                return null;
        }
    }

    /// <summary>
    /// Parses standard LRC lyric text ([mm:ss.xx] / [mm:ss.xxx] / [mm:ss], including multi-timestamp lines)
    /// and returns the active lyric line at positionSec via binary search.
    /// </summary>
    internal static string EvalCurrentLyric(string? lrcText, double positionSec)
    {
        if (string.IsNullOrWhiteSpace(lrcText)) return string.Empty;

        var entries = new List<(double TimeSec, string Text)>(64);
        int i = 0;
        int len = lrcText.Length;

        while (i < len)
        {
            int lineEnd = lrcText.IndexOf('\n', i);
            if (lineEnd < 0) lineEnd = len;
            ReadOnlySpan<char> line = lrcText.AsSpan(i, lineEnd - i).Trim();
            i = lineEnd + 1;

            if (line.Length < 4 || line[0] != '[') continue;

            // Collect one or more leading [mm:ss(.xx)] tags on this line
            var lineTimes = new List<double>(2);
            int pos = 0;
            while (pos < line.Length && line[pos] == '[')
            {
                int close = line[pos..].IndexOf(']');
                if (close <= 1) break;
                ReadOnlySpan<char> tag = line.Slice(pos + 1, close - 1);
                if (TryParseLrcTimestamp(tag, out double sec))
                {
                    lineTimes.Add(sec);
                    pos += close + 1;
                }
                else
                {
                    // Metadata tag like [ti:...], [ar:...], [offset:...]
                    lineTimes.Clear();
                    break;
                }
            }

            if (lineTimes.Count == 0) continue;

            string lyricLine = line[pos..].Trim().ToString();
            if (lyricLine.Length == 0) continue;
            if (lyricLine.Length > 128) lyricLine = lyricLine[..128];

            foreach (double t in lineTimes)
                entries.Add((t, lyricLine));
        }

        if (entries.Count == 0) return string.Empty;

        entries.Sort((a, b) => a.TimeSec.CompareTo(b.TimeSec));

        // Binary search for greatest timestamp <= positionSec + 0.05s tolerance
        double target = positionSec + 0.05;
        int lo = 0, hi = entries.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (entries[mid].TimeSec <= target)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return ans >= 0 ? entries[ans].Text : entries[0].Text;
    }

    private static bool TryParseLrcTimestamp(ReadOnlySpan<char> tag, out double seconds)
    {
        seconds = 0;
        int colon = tag.IndexOf(':');
        if (colon <= 0 || colon >= tag.Length - 1) return false;

        if (!int.TryParse(tag[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out int mins) || mins < 0 || mins > 999)
            return false;

        ReadOnlySpan<char> secPart = tag[(colon + 1)..];
        int dot = secPart.IndexOf('.');
        if (dot < 0)
        {
            if (!int.TryParse(secPart, NumberStyles.None, CultureInfo.InvariantCulture, out int secs) || secs < 0 || secs >= 60)
                return false;
            seconds = mins * 60.0 + secs;
            return true;
        }

        if (!int.TryParse(secPart[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int wholeSec) || wholeSec < 0 || wholeSec >= 60)
            return false;

        ReadOnlySpan<char> fracSpan = secPart[(dot + 1)..];
        if (fracSpan.Length == 0 || fracSpan.Length > 4) return false;
        if (!int.TryParse(fracSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int fracVal))
            return false;

        double divisor = fracSpan.Length switch
        {
            1 => 10.0,
            2 => 100.0,
            3 => 1000.0,
            _ => 10000.0
        };
        seconds = mins * 60.0 + wholeSec + (fracVal / divisor);
        return true;
    }

    private static string FormatSafeTime(DateTimeOffset dt, string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return dt.ToString("HH:mm", CultureInfo.InvariantCulture);
        string p = pattern.Length > 32 ? pattern[..32] : pattern;
        string weekday = ZhWeekdays[(int)dt.DayOfWeek];

        // Deterministic token replacement supporting HH, mm, ss, yyyy, MM, dd, ddd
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

    private static bool MatchAt(string s, int index, string token) =>
        index + token.Length <= s.Length && string.CompareOrdinal(s, index, token, 0, token.Length) == 0;

    private static bool TryTokenize(string raw, out List<MagicExprToken> tokens, out string error)
    {
        tokens = new List<MagicExprToken>(32);
        error = string.Empty;
        int i = 0;
        while (i < raw.Length)
        {
            char c = raw[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (char.IsDigit(c) || (c == '.' && i + 1 < raw.Length && char.IsDigit(raw[i + 1])))
            {
                int start = i;
                bool hasDot = false;
                while (i < raw.Length && (char.IsDigit(raw[i]) || (!hasDot && raw[i] == '.')))
                {
                    if (raw[i] == '.') hasDot = true;
                    i++;
                }
                string numText = raw[start..i];
                if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) || !double.IsFinite(num))
                {
                    error = $"非法数字字面量：{numText}";
                    return false;
                }
                tokens.Add(new MagicExprToken(MagicExprTokenKind.Number, numText, num));
                continue;
            }

            if (c == '"' || c == '\'')
            {
                char quote = c;
                i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < raw.Length)
                {
                    char ch = raw[i++];
                    if (ch == '\\' && i < raw.Length)
                    {
                        char esc = raw[i++];
                        sb.Append(esc switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            '"' => '"',
                            '\'' => '\'',
                            '\\' => '\\',
                            _ => esc
                        });
                        continue;
                    }
                    if (ch == quote) { closed = true; break; }
                    sb.Append(ch);
                }
                if (!closed)
                {
                    error = "字符串字面量未闭合";
                    return false;
                }
                tokens.Add(new MagicExprToken(MagicExprTokenKind.String, sb.ToString()));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < raw.Length && (char.IsLetterOrDigit(raw[i]) || raw[i] == '_')) i++;
                tokens.Add(new MagicExprToken(MagicExprTokenKind.Identifier, raw[start..i]));
                continue;
            }

            string two = i + 1 < raw.Length ? raw.Substring(i, 2) : string.Empty;
            switch (two)
            {
                case "==": tokens.Add(new(MagicExprTokenKind.EqEq, "==")); i += 2; continue;
                case "!=": tokens.Add(new(MagicExprTokenKind.BangEq, "!=")); i += 2; continue;
                case "<=": tokens.Add(new(MagicExprTokenKind.LtEq, "<=")); i += 2; continue;
                case ">=": tokens.Add(new(MagicExprTokenKind.GtEq, ">=")); i += 2; continue;
                case "&&": tokens.Add(new(MagicExprTokenKind.AndAnd, "&&")); i += 2; continue;
                case "||": tokens.Add(new(MagicExprTokenKind.OrOr, "||")); i += 2; continue;
            }

            switch (c)
            {
                case '(': tokens.Add(new(MagicExprTokenKind.LParen, "(")); i++; continue;
                case ')': tokens.Add(new(MagicExprTokenKind.RParen, ")")); i++; continue;
                case ',': tokens.Add(new(MagicExprTokenKind.Comma, ",")); i++; continue;
                case '.': tokens.Add(new(MagicExprTokenKind.Dot, ".")); i++; continue;
                case '?': tokens.Add(new(MagicExprTokenKind.Question, "?")); i++; continue;
                case ':': tokens.Add(new(MagicExprTokenKind.Colon, ":")); i++; continue;
                case '+': tokens.Add(new(MagicExprTokenKind.Plus, "+")); i++; continue;
                case '-': tokens.Add(new(MagicExprTokenKind.Minus, "-")); i++; continue;
                case '*': tokens.Add(new(MagicExprTokenKind.Star, "*")); i++; continue;
                case '/': tokens.Add(new(MagicExprTokenKind.Slash, "/")); i++; continue;
                case '%': tokens.Add(new(MagicExprTokenKind.Percent, "%")); i++; continue;
                case '!': tokens.Add(new(MagicExprTokenKind.Bang, "!")); i++; continue;
                case '<': tokens.Add(new(MagicExprTokenKind.Lt, "<")); i++; continue;
                case '>': tokens.Add(new(MagicExprTokenKind.Gt, ">")); i++; continue;
                default:
                    error = $"表达式包含不支持的字符 '{c}'";
                    return false;
            }
        }

        tokens.Add(new MagicExprToken(MagicExprTokenKind.End, string.Empty));
        return true;
    }

    private sealed class Parser
    {
        private readonly List<MagicExprToken> _tokens;
        private readonly bool _allowItem;
        private readonly bool _allowEventText;
        private readonly bool _allowEventChecked;
        private int _pos;
        private int _nodeCount;
        private string _error = string.Empty;

        public MagicTickRequirement TickRequirement { get; private set; } = MagicTickRequirement.None;
        public bool UsesClock { get; private set; }
        public bool UsesNetwork { get; private set; }

        public Parser(List<MagicExprToken> tokens, bool allowItem, bool allowEventText, bool allowEventChecked)
        {
            _tokens = tokens;
            _allowItem = allowItem;
            _allowEventText = allowEventText;
            _allowEventChecked = allowEventChecked;
        }

        public bool TryParse(out MagicExprNode? root, out string error)
        {
            root = ParseTernary(0);
            if (!string.IsNullOrEmpty(_error))
            {
                error = _error;
                return false;
            }
            if (Current.Kind != MagicExprTokenKind.End)
            {
                error = $"意外的表达式符号：{Current.Text}";
                return false;
            }
            error = string.Empty;
            return root is not null;
        }

        private MagicExprToken Current => _pos < _tokens.Count ? _tokens[_pos] : _tokens[^1];

        private bool Fail(string msg)
        {
            if (string.IsNullOrEmpty(_error)) _error = msg;
            return false;
        }

        private bool CheckDepth(int depth)
        {
            if (depth > MaxAstDepth) return Fail($"表达式嵌套超过上限 ({MaxAstDepth})");
            return true;
        }

        private bool CountNode()
        {
            if (++_nodeCount > MaxAstNodes) return Fail($"表达式节点超过上限 ({MaxAstNodes})");
            return true;
        }

        private void UpgradeTick(MagicTickRequirement req)
        {
            if (req > TickRequirement) TickRequirement = req;
        }

        private MagicExprNode? ParseTernary(int depth)
        {
            if (!CheckDepth(depth)) return null;
            var cond = ParseOr(depth);
            if (cond is null) return null;
            if (Current.Kind == MagicExprTokenKind.Question)
            {
                if (!CountNode()) return null;
                _pos++;
                var whenTrue = ParseTernary(depth + 1);
                if (whenTrue is null) return null;
                if (Current.Kind != MagicExprTokenKind.Colon) { Fail("三元表达式缺少 ':'"); return null; }
                _pos++;
                var whenFalse = ParseTernary(depth + 1);
                if (whenFalse is null) return null;
                return new TernaryExpr(cond, whenTrue, whenFalse);
            }
            return cond;
        }

        private MagicExprNode? ParseOr(int depth)
        {
            var left = ParseAnd(depth);
            while (left is not null && Current.Kind == MagicExprTokenKind.OrOr)
            {
                if (!CountNode()) return null;
                _pos++;
                var right = ParseAnd(depth);
                if (right is null) return null;
                left = new BinaryExpr(MagicExprTokenKind.OrOr, left, right);
            }
            return left;
        }

        private MagicExprNode? ParseAnd(int depth)
        {
            var left = ParseEquality(depth);
            while (left is not null && Current.Kind == MagicExprTokenKind.AndAnd)
            {
                if (!CountNode()) return null;
                _pos++;
                var right = ParseEquality(depth);
                if (right is null) return null;
                left = new BinaryExpr(MagicExprTokenKind.AndAnd, left, right);
            }
            return left;
        }

        private MagicExprNode? ParseEquality(int depth)
        {
            var left = ParseComparison(depth);
            while (left is not null && Current.Kind is MagicExprTokenKind.EqEq or MagicExprTokenKind.BangEq)
            {
                if (!CountNode()) return null;
                var op = Current.Kind;
                _pos++;
                var right = ParseComparison(depth);
                if (right is null) return null;
                left = new BinaryExpr(op, left, right);
            }
            return left;
        }

        private MagicExprNode? ParseComparison(int depth)
        {
            var left = ParseAdditive(depth);
            while (left is not null && Current.Kind is MagicExprTokenKind.Lt or MagicExprTokenKind.LtEq or MagicExprTokenKind.Gt or MagicExprTokenKind.GtEq)
            {
                if (!CountNode()) return null;
                var op = Current.Kind;
                _pos++;
                var right = ParseAdditive(depth);
                if (right is null) return null;
                left = new BinaryExpr(op, left, right);
            }
            return left;
        }

        private MagicExprNode? ParseAdditive(int depth)
        {
            var left = ParseMultiplicative(depth);
            while (left is not null && Current.Kind is MagicExprTokenKind.Plus or MagicExprTokenKind.Minus)
            {
                if (!CountNode()) return null;
                var op = Current.Kind;
                _pos++;
                var right = ParseMultiplicative(depth);
                if (right is null) return null;
                left = new BinaryExpr(op, left, right);
            }
            return left;
        }

        private MagicExprNode? ParseMultiplicative(int depth)
        {
            var left = ParseUnary(depth);
            while (left is not null && Current.Kind is MagicExprTokenKind.Star or MagicExprTokenKind.Slash or MagicExprTokenKind.Percent)
            {
                if (!CountNode()) return null;
                var op = Current.Kind;
                _pos++;
                var right = ParseUnary(depth);
                if (right is null) return null;
                left = new BinaryExpr(op, left, right);
            }
            return left;
        }

        private MagicExprNode? ParseUnary(int depth)
        {
            if (Current.Kind is MagicExprTokenKind.Bang or MagicExprTokenKind.Minus)
            {
                if (!CheckDepth(depth + 1) || !CountNode()) return null;
                var op = Current.Kind;
                _pos++;
                var operand = ParseUnary(depth + 1);
                return operand is null ? null : new UnaryExpr(op, operand);
            }
            return ParsePrimary(depth);
        }

        private MagicExprNode? ParsePrimary(int depth)
        {
            if (!CheckDepth(depth)) return null;
            var tok = Current;

            if (tok.Kind == MagicExprTokenKind.Number)
            {
                if (!CountNode()) return null;
                _pos++;
                return new LiteralExpr(tok.NumberValue);
            }
            if (tok.Kind == MagicExprTokenKind.String)
            {
                if (!CountNode()) return null;
                _pos++;
                return new LiteralExpr(tok.Text);
            }
            if (tok.Kind == MagicExprTokenKind.LParen)
            {
                _pos++;
                var inner = ParseTernary(depth + 1);
                if (inner is null) return null;
                if (Current.Kind != MagicExprTokenKind.RParen) { Fail("括号未闭合"); return null; }
                _pos++;
                return inner;
            }
            if (tok.Kind == MagicExprTokenKind.Identifier)
            {
                _pos++;
                if (tok.Text == "true") { if (!CountNode()) return null; return new LiteralExpr(true); }
                if (tok.Text == "false") { if (!CountNode()) return null; return new LiteralExpr(false); }

                // Function call
                if (Current.Kind == MagicExprTokenKind.LParen)
                {
                    if (!CountNode()) return null;
                    return ParseCall(tok.Text, depth + 1);
                }

                // Dotted path
                if (!CountNode()) return null;
                var segs = ImmutableArray.CreateBuilder<string>();
                segs.Add(tok.Text);
                while (Current.Kind == MagicExprTokenKind.Dot)
                {
                    _pos++;
                    if (Current.Kind != MagicExprTokenKind.Identifier)
                    {
                        Fail("点号后缺少属性名");
                        return null;
                    }
                    segs.Add(Current.Text);
                    _pos++;
                }

                var pathArr = segs.ToImmutable();
                if (!ValidatePath(pathArr)) return null;
                return new PathExpr(pathArr);
            }

            Fail($"意外的表达式输入：{tok.Text}");
            return null;
        }

        private MagicExprNode? ParseCall(string name, int depth)
        {
            if (!AllowedFunctions.TryGetValue(name, out var arity))
            {
                Fail($"不支持的函数：{name}");
                return null;
            }

            _pos++; // consume '('
            var args = ImmutableArray.CreateBuilder<MagicExprNode>();
            if (Current.Kind != MagicExprTokenKind.RParen)
            {
                while (true)
                {
                    var arg = ParseTernary(depth + 1);
                    if (arg is null) return null;
                    args.Add(arg);
                    if (Current.Kind == MagicExprTokenKind.Comma)
                    {
                        _pos++;
                        continue;
                    }
                    break;
                }
            }

            if (Current.Kind != MagicExprTokenKind.RParen)
            {
                Fail($"函数 {name} 缺少右括号");
                return null;
            }
            _pos++; // consume ')'

            if (args.Count < arity.MinArgs || args.Count > arity.MaxArgs)
            {
                Fail($"函数 {name} 参数个数应为 {arity.MinArgs}..{arity.MaxArgs}");
                return null;
            }

            // Static tick & clock capability detection
            if (name == "now")
            {
                UsesClock = true;
                UpgradeTick(MagicTickRequirement.HighFreq1Hz);
            }
            else if (name == "formatTime")
            {
                UsesClock = true;
                bool hasSeconds = args.Count > 0 && args[0] is LiteralExpr { Value: string pat } && pat.Contains("ss", StringComparison.Ordinal);
                UpgradeTick(hasSeconds ? MagicTickRequirement.HighFreq1Hz : MagicTickRequirement.LowFreq15s);
            }
            else if (name is "daysUntil" or "daysSince")
            {
                UsesClock = true;
                UpgradeTick(MagicTickRequirement.LowFreq15s);
            }
            else if (name is "elapsed" or "remaining" or "duration" or "isRunning")
            {
                UsesClock = true;
            }

            return new CallExpr(name, args.ToImmutable());
        }

        private bool ValidatePath(ImmutableArray<string> segs)
        {
            string root = segs[0];
            if (root == "state")
            {
                if (segs.Length is < 2 or > 3)
                    return Fail("state 路径仅支持 state.<key> 或 state.<key>.<field>");
                return true;
            }
            if (root == "source")
            {
                if (segs.Length != 3)
                    return Fail("source 路径仅支持 source.<id>.<field>");
                UsesNetwork = true;
                return true;
            }
            if (root == "item")
            {
                if (!_allowItem)
                    return Fail("当前上下文不允许访问 item");
                if (segs.Length > 2)
                    return Fail("item 路径最多 2 层");
                return true;
            }
            if (root == "event")
            {
                if (segs.Length != 2)
                    return Fail("event 路径仅支持 event.text 或 event.checked");
                if (segs[1] == "text" && _allowEventText) return true;
                if (segs[1] == "checked" && _allowEventChecked) return true;
                return Fail($"当前事件上下文不允许访问 event.{segs[1]}");
            }

            return Fail($"不允许访问未知根标识符 '{root}'（仅允许 state / source / item / event）");
        }
    }
}
