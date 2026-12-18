using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;

namespace TaoView.Services.Magic;

internal enum MagicExprTokenKind : byte
{
    End, Number, String, Identifier,
    LParen, RParen, Comma, Dot, Question, Colon,
    Plus, Minus, Star, Slash, Percent, Bang,
    EqEq, BangEq, Lt, LtEq, Gt, GtEq, AndAnd, OrOr
}

internal enum MagicExprFunctionId : byte
{
    Unknown = 0, Now, FormatTime, FormatDuration, DaysUntil, DaysSince,
    Elapsed, Remaining, Duration, IsRunning, FormatNumber, Fixed,
    Clamp, Round, Abs, Min, Max, Length, String, CountWhere, CurrentLyric
}

internal enum MagicPathKind : byte
{
    Unknown = 0, StateKey, StateField, SourceSeries, SourceField, ItemScalar, ItemField, EventText, EventChecked
}

internal enum MagicExprValueKind : byte { Null = 0, Number = 1, Boolean = 2, String = 3, Object = 4 }

internal readonly struct MagicExprValue
{
    private static readonly object BoxedTrue = true;
    private static readonly object BoxedFalse = false;

    public MagicExprValueKind Kind { get; }
    public double NumberValue { get; }
    public bool BoolValue { get; }
    public string? StringValue { get; }
    public object? ObjectValue { get; }

    private MagicExprValue(MagicExprValueKind kind, double num, bool b, string? s, object? obj)
    {
        Kind = kind; NumberValue = num; BoolValue = b; StringValue = s; ObjectValue = obj;
    }

    public static readonly MagicExprValue Null = default;
    public static readonly MagicExprValue True = new(MagicExprValueKind.Boolean, 1, true, null, null);
    public static readonly MagicExprValue False = new(MagicExprValueKind.Boolean, 0, false, null, null);

    public static MagicExprValue FromNumber(double d) => new(MagicExprValueKind.Number, d, false, null, null);
    public static MagicExprValue FromBool(bool b) => b ? True : False;
    public static MagicExprValue FromString(string s) => new(MagicExprValueKind.String, 0, false, s, null);

    public static MagicExprValue FromObject(object? obj) => obj switch
    {
        null => Null,
        double d => FromNumber(d),
        bool b => FromBool(b),
        string s => FromString(s),
        int i => FromNumber(i),
        long l => FromNumber(l),
        _ => new MagicExprValue(MagicExprValueKind.Object, 0, false, null, obj)
    };

    public object? ToBoxedObject() => Kind switch
    {
        MagicExprValueKind.Null => null,
        MagicExprValueKind.Number => NumberValue,
        MagicExprValueKind.Boolean => BoolValue ? BoxedTrue : BoxedFalse,
        MagicExprValueKind.String => StringValue,
        MagicExprValueKind.Object => ObjectValue,
        _ => null
    };
}

internal readonly record struct MagicExprToken(MagicExprTokenKind Kind, string Text, double NumberValue = 0);

internal abstract record MagicExprNode;

internal sealed record LiteralExpr : MagicExprNode
{
    public object Value { get; }
    internal MagicExprValue TypedValue { get; }
    public LiteralExpr(object value) { Value = value; TypedValue = MagicExprValue.FromObject(value); }
}

internal sealed record PathExpr : MagicExprNode
{
    public ImmutableArray<string> Segments { get; }
    internal MagicPathKind PathKind { get; }
    internal string Seg1 { get; }
    internal string Seg2 { get; }

    public PathExpr(ImmutableArray<string> segments)
    {
        Segments = segments;
        Seg1 = segments.Length > 1 ? segments[1] : string.Empty;
        Seg2 = segments.Length > 2 ? segments[2] : string.Empty;
        PathKind = ResolveKind(segments);
    }

    private static MagicPathKind ResolveKind(ImmutableArray<string> segs)
    {
        if (segs.Length == 0) return MagicPathKind.Unknown;
        string root = segs[0];
        if (root == "state")
            return segs.Length == 2 ? MagicPathKind.StateKey : (segs.Length == 3 ? MagicPathKind.StateField : MagicPathKind.Unknown);
        if (root == "source" && segs.Length == 3)
            return segs[2] is "series" or "__series" ? MagicPathKind.SourceSeries : MagicPathKind.SourceField;
        if (root == "item")
            return segs.Length == 1 ? MagicPathKind.ItemScalar : (segs.Length == 2 ? MagicPathKind.ItemField : MagicPathKind.Unknown);
        if (root == "event" && segs.Length == 2)
            return segs[1] == "text" ? MagicPathKind.EventText : (segs[1] == "checked" ? MagicPathKind.EventChecked : MagicPathKind.Unknown);
        return MagicPathKind.Unknown;
    }
}

internal sealed record UnaryExpr(MagicExprTokenKind Op, MagicExprNode Operand) : MagicExprNode;
internal sealed record BinaryExpr(MagicExprTokenKind Op, MagicExprNode Left, MagicExprNode Right) : MagicExprNode;
internal sealed record TernaryExpr(MagicExprNode Condition, MagicExprNode WhenTrue, MagicExprNode WhenFalse) : MagicExprNode;

internal sealed record CallExpr : MagicExprNode
{
    public string Name { get; }
    public ImmutableArray<MagicExprNode> Args { get; }
    internal MagicExprFunctionId FunctionId { get; }

    public CallExpr(string name, ImmutableArray<MagicExprNode> args, MagicExprFunctionId functionId = MagicExprFunctionId.Unknown)
    {
        Name = name;
        Args = args;
        FunctionId = functionId != MagicExprFunctionId.Unknown ? functionId : MagicExpressionParser.ResolveFunctionId(name);
    }
}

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
/// - Bounded compiled AST cache keyed by (raw, permission flags).
/// - Stack-allocated MagicExprValue fast paths eliminating intermediate double/bool boxing and argument arrays.
/// - Cached LRC lyric timeline via MagicLyricTimeline.
/// </summary>
internal static class MagicExpressionEngine
{
    public const int MaxExpressionLength = 256;
    public const int MaxAstNodes = 64;
    public const int MaxAstDepth = 16;
    public const int MaxEvalSteps = 128;
    public const int MaxStringResultLength = 256;

    private const int MaxCompiledCacheEntries = 512;

    private readonly record struct CompileCacheKey(
        string Raw,
        bool AllowItem,
        bool AllowEventText,
        bool AllowEventChecked);

    private static readonly ConcurrentDictionary<CompileCacheKey, MagicCompiledExpr> CompileCache = new();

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

        var cacheKey = new CompileCacheKey(raw, allowItem, allowEventText, allowEventChecked);
        if (CompileCache.TryGetValue(cacheKey, out var cached))
        {
            compiled = cached;
            return true;
        }

        if (!MagicExpressionParser.TryParseExpression(raw, allowItem, allowEventText, allowEventChecked, out compiled, out error) || compiled is null)
            return false;

        if (CompileCache.Count >= MaxCompiledCacheEntries)
        {
            CompileCache.Clear();
        }
        CompileCache.TryAdd(cacheKey, compiled);
        return true;
    }

    public static bool TryEvaluate(
        MagicCompiledExpr expr,
        MagicEvalContext ctx,
        out object? result,
        out string error)
    {
        if (TryEvaluateValue(expr, ctx, out var val, out error))
        {
            result = val.ToBoxedObject();
            return true;
        }
        result = null;
        return false;
    }

    internal static bool TryEvaluateValue(
        MagicCompiledExpr expr,
        MagicEvalContext ctx,
        out MagicExprValue result,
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
            result = MagicExprValue.Null;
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

    internal static string ToDisplayString(in MagicExprValue value) => value.Kind switch
    {
        MagicExprValueKind.Null => string.Empty,
        MagicExprValueKind.String => value.StringValue is null
            ? string.Empty
            : (value.StringValue.Length > MaxStringResultLength ? value.StringValue[..MaxStringResultLength] : value.StringValue),
        MagicExprValueKind.Boolean => value.BoolValue ? "true" : "false",
        MagicExprValueKind.Number => FormatCompactNumber(value.NumberValue),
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

    internal static double ToDouble(in MagicExprValue value, double fallback = 0) => value.Kind switch
    {
        MagicExprValueKind.Number => double.IsFinite(value.NumberValue) ? value.NumberValue : fallback,
        MagicExprValueKind.Boolean => value.BoolValue ? 1 : 0,
        MagicExprValueKind.String => value.StringValue is not null &&
            double.TryParse(value.StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed) ? parsed : fallback,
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

    internal static bool ToBool(in MagicExprValue value) => value.Kind switch
    {
        MagicExprValueKind.Boolean => value.BoolValue,
        MagicExprValueKind.Number => Math.Abs(value.NumberValue) > 1e-9,
        MagicExprValueKind.String => !string.IsNullOrEmpty(value.StringValue) &&
            !value.StringValue.Equals("false", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    internal static string EvalCurrentLyric(string? lrcText, double positionSec) =>
        MagicLyricTimeline.Evaluate(lrcText, positionSec);

    private static string FormatCompactNumber(double d)
    {
        if (!double.IsFinite(d)) return "0";
        if (Math.Abs(d - Math.Round(d)) < 1e-9 && Math.Abs(d) < 1e15)
            return ((long)Math.Round(d)).ToString(CultureInfo.InvariantCulture);
        return Math.Round(d, 6).ToString("G12", CultureInfo.InvariantCulture);
    }

    private static MagicExprValue EvalNode(MagicExprNode node, MagicEvalContext ctx, ref int steps, out string error)
    {
        error = string.Empty;
        if (++steps > MaxEvalSteps)
        {
            error = $"表达式求值步数超过上限 ({MaxEvalSteps})";
            return MagicExprValue.Null;
        }

        switch (node)
        {
            case LiteralExpr lit:
                return lit.TypedValue;

            case PathExpr path:
                return ResolvePath(path, ctx);

            case UnaryExpr un:
            {
                var v = EvalNode(un.Operand, ctx, ref steps, out error);
                if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;
                return un.Op switch
                {
                    MagicExprTokenKind.Bang => MagicExprValue.FromBool(!ToBool(in v)),
                    MagicExprTokenKind.Minus => MagicExprValue.FromNumber(-ToDouble(in v)),
                    _ => v
                };
            }

            case TernaryExpr tern:
            {
                var cond = EvalNode(tern.Condition, ctx, ref steps, out error);
                if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;
                return ToBool(in cond)
                    ? EvalNode(tern.WhenTrue, ctx, ref steps, out error)
                    : EvalNode(tern.WhenFalse, ctx, ref steps, out error);
            }

            case BinaryExpr bin:
                return EvalBinary(bin, ctx, ref steps, out error);

            case CallExpr call:
                return EvalCall(call, ctx, ref steps, out error);

            default:
                error = "不支持的表达式节点";
                return MagicExprValue.Null;
        }
    }

    private static MagicExprValue EvalBinary(BinaryExpr bin, MagicEvalContext ctx, ref int steps, out string error)
    {
        // Short-circuit boolean/fallback operators (JS-style operand value semantics so `title || "未播放"` returns title)
        if (bin.Op == MagicExprTokenKind.AndAnd)
        {
            var left = EvalNode(bin.Left, ctx, ref steps, out error);
            if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;
            if (!ToBool(in left)) return left;
            var right = EvalNode(bin.Right, ctx, ref steps, out error);
            return string.IsNullOrEmpty(error) ? right : MagicExprValue.Null;
        }
        if (bin.Op == MagicExprTokenKind.OrOr)
        {
            var left = EvalNode(bin.Left, ctx, ref steps, out error);
            if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;
            if (ToBool(in left)) return left;
            var right = EvalNode(bin.Right, ctx, ref steps, out error);
            return string.IsNullOrEmpty(error) ? right : MagicExprValue.Null;
        }

        var l = EvalNode(bin.Left, ctx, ref steps, out error);
        if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;
        var r = EvalNode(bin.Right, ctx, ref steps, out error);
        if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;

        switch (bin.Op)
        {
            case MagicExprTokenKind.Plus:
                if (l.Kind == MagicExprValueKind.String || r.Kind == MagicExprValueKind.String)
                {
                    string combined = ToDisplayString(in l) + ToDisplayString(in r);
                    return MagicExprValue.FromString(
                        combined.Length > MaxStringResultLength ? combined[..MaxStringResultLength] : combined);
                }
                return MagicExprValue.FromNumber(ClampFinite(ToDouble(in l) + ToDouble(in r)));

            case MagicExprTokenKind.Minus:
                return MagicExprValue.FromNumber(ClampFinite(ToDouble(in l) - ToDouble(in r)));

            case MagicExprTokenKind.Star:
                return MagicExprValue.FromNumber(ClampFinite(ToDouble(in l) * ToDouble(in r)));

            case MagicExprTokenKind.Slash:
            {
                double denom = ToDouble(in r);
                if (Math.Abs(denom) < 1e-12)
                {
                    error = "除数不能为 0";
                    return MagicExprValue.Null;
                }
                return MagicExprValue.FromNumber(ClampFinite(ToDouble(in l) / denom));
            }

            case MagicExprTokenKind.Percent:
            {
                double denom = ToDouble(in r);
                if (Math.Abs(denom) < 1e-12)
                {
                    error = "取模除数不能为 0";
                    return MagicExprValue.Null;
                }
                return MagicExprValue.FromNumber(ClampFinite(ToDouble(in l) % denom));
            }

            case MagicExprTokenKind.EqEq:
                return MagicExprValue.FromBool(ValuesEqual(in l, in r));

            case MagicExprTokenKind.BangEq:
                return MagicExprValue.FromBool(!ValuesEqual(in l, in r));

            case MagicExprTokenKind.Lt:
                return MagicExprValue.FromBool(ToDouble(in l) < ToDouble(in r));

            case MagicExprTokenKind.LtEq:
                return MagicExprValue.FromBool(ToDouble(in l) <= ToDouble(in r));

            case MagicExprTokenKind.Gt:
                return MagicExprValue.FromBool(ToDouble(in l) > ToDouble(in r));

            case MagicExprTokenKind.GtEq:
                return MagicExprValue.FromBool(ToDouble(in l) >= ToDouble(in r));

            default:
                error = "未知二元运算符";
                return MagicExprValue.Null;
        }
    }

    internal static bool ValuesEqual(in MagicExprValue a, in MagicExprValue b)
    {
        if (a.Kind == MagicExprValueKind.Null && b.Kind == MagicExprValueKind.Null) return true;
        if (a.Kind == MagicExprValueKind.Null || b.Kind == MagicExprValueKind.Null) return false;
        if (a.Kind == MagicExprValueKind.Boolean && b.Kind == MagicExprValueKind.Boolean) return a.BoolValue == b.BoolValue;
        if (a.Kind == MagicExprValueKind.String && b.Kind == MagicExprValueKind.String)
            return string.Equals(a.StringValue, b.StringValue, StringComparison.Ordinal);
        if (a.Kind == MagicExprValueKind.Number && b.Kind == MagicExprValueKind.Number)
            return Math.Abs(a.NumberValue - b.NumberValue) < 1e-9;
        return string.Equals(ToDisplayString(in a), ToDisplayString(in b), StringComparison.Ordinal);
    }

    private static double ClampFinite(double d) =>
        double.IsFinite(d) ? Math.Clamp(d, -1e12, 1e12) : 0;

    private static MagicExprValue ResolvePath(PathExpr path, MagicEvalContext ctx)
    {
        switch (path.PathKind)
        {
            case MagicPathKind.StateKey:
                return ctx.State.Values.TryGetValue(path.Seg1, out var val)
                    ? MagicExprValue.FromObject(val)
                    : MagicExprValue.Null;

            case MagicPathKind.StateField:
                if (ctx.State.Values.TryGetValue(path.Seg1, out var objVal) &&
                    objVal is Dictionary<string, object> obj &&
                    obj.TryGetValue(path.Seg2, out var fieldVal))
                {
                    return MagicExprValue.FromObject(fieldVal);
                }
                return MagicExprValue.Null;

            case MagicPathKind.SourceSeries:
                return ctx.Sources.TryGetValue(path.Seg1, out var srcSeries)
                    ? MagicExprValue.FromObject(srcSeries.Series)
                    : MagicExprValue.Null;

            case MagicPathKind.SourceField:
                return ctx.Sources.TryGetValue(path.Seg1, out var srcField) &&
                       srcField.Fields.TryGetValue(path.Seg2, out var fv)
                    ? MagicExprValue.FromObject(fv)
                    : MagicExprValue.Null;

            case MagicPathKind.ItemScalar:
                return ctx.Item is null
                    ? MagicExprValue.Null
                    : MagicExprValue.FromObject(ctx.Item.ScalarValue ?? string.Empty);

            case MagicPathKind.ItemField:
                return ctx.Item?.Fields is not null && ctx.Item.Fields.TryGetValue(path.Seg1, out var iv)
                    ? MagicExprValue.FromObject(iv)
                    : MagicExprValue.Null;

            case MagicPathKind.EventText:
                return MagicExprValue.FromString(ctx.EventText ?? string.Empty);

            case MagicPathKind.EventChecked:
                return MagicExprValue.FromBool(ctx.EventChecked ?? false);

            default:
                return MagicExprValue.Null;
        }
    }

    private static MagicExprValue EvalCall(CallExpr call, MagicEvalContext ctx, ref int steps, out string error)
    {
        error = string.Empty;
        var args = call.Args;
        int argc = args.Length;

        MagicExprValue a0 = default;
        MagicExprValue a1 = default;
        MagicExprValue a2 = default;

        if (argc >= 1)
        {
            a0 = EvalNode(args[0], ctx, ref steps, out error);
            if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;
            if (argc >= 2)
            {
                a1 = EvalNode(args[1], ctx, ref steps, out error);
                if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;
                if (argc >= 3)
                {
                    a2 = EvalNode(args[2], ctx, ref steps, out error);
                    if (!string.IsNullOrEmpty(error)) return MagicExprValue.Null;
                }
            }
        }

        return MagicExpressionFunctions.Evaluate(call.FunctionId, call.Name, in a0, in a1, in a2, argc, ctx, ref steps, out error);
    }
}
