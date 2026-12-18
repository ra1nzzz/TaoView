using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace TaoView.Services.Magic;

/// <summary>
/// Low-allocation tokenizer and recursive-descent AST parser for Magic expressions.
/// </summary>
internal static class MagicExpressionParser
{
    [ThreadStatic]
    private static List<MagicExprToken>? _tlsTokens;

    internal static MagicExprFunctionId ResolveFunctionId(string name) => name switch
    {
        "now" => MagicExprFunctionId.Now,
        "formatTime" => MagicExprFunctionId.FormatTime,
        "formatDuration" => MagicExprFunctionId.FormatDuration,
        "daysUntil" => MagicExprFunctionId.DaysUntil,
        "daysSince" => MagicExprFunctionId.DaysSince,
        "elapsed" => MagicExprFunctionId.Elapsed,
        "remaining" => MagicExprFunctionId.Remaining,
        "duration" => MagicExprFunctionId.Duration,
        "isRunning" => MagicExprFunctionId.IsRunning,
        "formatNumber" => MagicExprFunctionId.FormatNumber,
        "fixed" => MagicExprFunctionId.Fixed,
        "clamp" => MagicExprFunctionId.Clamp,
        "round" => MagicExprFunctionId.Round,
        "abs" => MagicExprFunctionId.Abs,
        "min" => MagicExprFunctionId.Min,
        "max" => MagicExprFunctionId.Max,
        "length" => MagicExprFunctionId.Length,
        "string" => MagicExprFunctionId.String,
        "countWhere" => MagicExprFunctionId.CountWhere,
        "currentLyric" => MagicExprFunctionId.CurrentLyric,
        _ => MagicExprFunctionId.Unknown
    };

    private static bool TryGetFunctionInfo(string name, out MagicExprFunctionId id, out int minArgs, out int maxArgs)
    {
        id = ResolveFunctionId(name);
        switch (id)
        {
            case MagicExprFunctionId.Now:
                minArgs = 0; maxArgs = 0; return true;
            case MagicExprFunctionId.FormatTime:
            case MagicExprFunctionId.FormatNumber:
            case MagicExprFunctionId.Fixed:
                minArgs = 1; maxArgs = 2; return true;
            case MagicExprFunctionId.FormatDuration:
            case MagicExprFunctionId.DaysUntil:
            case MagicExprFunctionId.DaysSince:
            case MagicExprFunctionId.Elapsed:
            case MagicExprFunctionId.Remaining:
            case MagicExprFunctionId.Duration:
            case MagicExprFunctionId.IsRunning:
            case MagicExprFunctionId.Round:
            case MagicExprFunctionId.Abs:
            case MagicExprFunctionId.Length:
            case MagicExprFunctionId.String:
                minArgs = 1; maxArgs = 1; return true;
            case MagicExprFunctionId.Min:
            case MagicExprFunctionId.Max:
            case MagicExprFunctionId.CurrentLyric:
                minArgs = 2; maxArgs = 2; return true;
            case MagicExprFunctionId.Clamp:
            case MagicExprFunctionId.CountWhere:
                minArgs = 3; maxArgs = 3; return true;
            default:
                minArgs = 0; maxArgs = 0; return false;
        }
    }

    public static bool TryParseExpression(
        string raw,
        bool allowItem,
        bool allowEventText,
        bool allowEventChecked,
        out MagicCompiledExpr? compiled,
        out string error)
    {
        compiled = null;
        error = string.Empty;

        var tokens = _tlsTokens;
        if (tokens is null)
        {
            tokens = new List<MagicExprToken>(48);
            _tlsTokens = tokens;
        }
        else
        {
            tokens.Clear();
        }

        if (!TryTokenize(raw, tokens, out error))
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

    private static bool TryTokenize(string raw, List<MagicExprToken> tokens, out string error)
    {
        error = string.Empty;
        ReadOnlySpan<char> span = raw.AsSpan();
        int len = span.Length;
        int i = 0;

        while (i < len)
        {
            char c = span[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (char.IsDigit(c) || (c == '.' && i + 1 < len && char.IsDigit(span[i + 1])))
            {
                int start = i;
                bool hasDot = false;
                while (i < len && (char.IsDigit(span[i]) || (!hasDot && span[i] == '.')))
                {
                    if (span[i] == '.') hasDot = true;
                    i++;
                }
                ReadOnlySpan<char> numSpan = span.Slice(start, i - start);
                if (!double.TryParse(numSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) || !double.IsFinite(num))
                {
                    error = $"非法数字字面量：{numSpan.ToString()}";
                    return false;
                }
                tokens.Add(new MagicExprToken(MagicExprTokenKind.Number, string.Empty, num));
                continue;
            }

            if (c == '"' || c == '\'')
            {
                char quote = c;
                i++;
                int contentStart = i;
                bool hasEscape = false;
                bool closed = false;
                while (i < len)
                {
                    char ch = span[i++];
                    if (ch == '\\' && i < len)
                    {
                        hasEscape = true;
                        i++;
                        continue;
                    }
                    if (ch == quote)
                    {
                        closed = true;
                        break;
                    }
                }
                if (!closed)
                {
                    error = "字符串字面量未闭合";
                    return false;
                }

                string strVal;
                if (!hasEscape)
                {
                    strVal = raw.Substring(contentStart, (i - 1) - contentStart);
                }
                else
                {
                    var sb = new StringBuilder((i - 1) - contentStart);
                    for (int k = contentStart; k < i - 1;)
                    {
                        char ch = span[k++];
                        if (ch == '\\' && k < i - 1)
                        {
                            char esc = span[k++];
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
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                    }
                    strVal = sb.ToString();
                }

                tokens.Add(new MagicExprToken(MagicExprTokenKind.String, strVal));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < len && (char.IsLetterOrDigit(span[i]) || span[i] == '_')) i++;
                tokens.Add(new MagicExprToken(MagicExprTokenKind.Identifier, InternCommonIdent(span.Slice(start, i - start))));
                continue;
            }

            if (i + 1 < len)
            {
                char next = span[i + 1];
                if (c == '=' && next == '=') { tokens.Add(new(MagicExprTokenKind.EqEq, "==")); i += 2; continue; }
                if (c == '!' && next == '=') { tokens.Add(new(MagicExprTokenKind.BangEq, "!=")); i += 2; continue; }
                if (c == '<' && next == '=') { tokens.Add(new(MagicExprTokenKind.LtEq, "<=")); i += 2; continue; }
                if (c == '>' && next == '=') { tokens.Add(new(MagicExprTokenKind.GtEq, ">=")); i += 2; continue; }
                if (c == '&' && next == '&') { tokens.Add(new(MagicExprTokenKind.AndAnd, "&&")); i += 2; continue; }
                if (c == '|' && next == '|') { tokens.Add(new(MagicExprTokenKind.OrOr, "||")); i += 2; continue; }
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

    private static string InternCommonIdent(ReadOnlySpan<char> ident)
    {
        return ident switch
        {
            "state" => "state",
            "source" => "source",
            "item" => "item",
            "event" => "event",
            "true" => "true",
            "false" => "false",
            "text" => "text",
            "checked" => "checked",
            "clamp" => "clamp",
            "min" => "min",
            "max" => "max",
            "round" => "round",
            "abs" => "abs",
            "string" => "string",
            "formatNumber" => "formatNumber",
            "formatTime" => "formatTime",
            "formatDuration" => "formatDuration",
            "currentLyric" => "currentLyric",
            _ => ident.ToString()
        };
    }

    private ref struct Parser
    {
        private readonly List<MagicExprToken> _tokens;
        private readonly bool _allowItem;
        private readonly bool _allowEventText;
        private readonly bool _allowEventChecked;
        private int _pos;
        private int _nodeCount;
        private string _error;

        public MagicTickRequirement TickRequirement { get; private set; }
        public bool UsesClock { get; private set; }
        public bool UsesNetwork { get; private set; }

        public Parser(List<MagicExprToken> tokens, bool allowItem, bool allowEventText, bool allowEventChecked)
        {
            _tokens = tokens;
            _allowItem = allowItem;
            _allowEventText = allowEventText;
            _allowEventChecked = allowEventChecked;
            _pos = 0;
            _nodeCount = 0;
            _error = string.Empty;
            TickRequirement = MagicTickRequirement.None;
            UsesClock = false;
            UsesNetwork = false;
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

        private readonly MagicExprToken Current => _pos < _tokens.Count ? _tokens[_pos] : _tokens[^1];

        private bool Fail(string msg)
        {
            if (string.IsNullOrEmpty(_error)) _error = msg;
            return false;
        }

        private bool CheckDepth(int depth)
        {
            if (depth > MagicExpressionEngine.MaxAstDepth)
                return Fail($"表达式嵌套超过上限 ({MagicExpressionEngine.MaxAstDepth})");
            return true;
        }

        private bool CountNode()
        {
            if (++_nodeCount > MagicExpressionEngine.MaxAstNodes)
                return Fail($"表达式节点超过上限 ({MagicExpressionEngine.MaxAstNodes})");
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

                if (Current.Kind == MagicExprTokenKind.LParen)
                {
                    if (!CountNode()) return null;
                    return ParseCall(tok.Text, depth + 1);
                }

                if (!CountNode()) return null;
                var segs = ImmutableArray.CreateBuilder<string>(3);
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
            if (!TryGetFunctionInfo(name, out var fnId, out int minArgs, out int maxArgs))
            {
                Fail($"不支持的函数：{name}");
                return null;
            }

            _pos++; // consume '('
            var args = ImmutableArray.CreateBuilder<MagicExprNode>(maxArgs);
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

            if (args.Count < minArgs || args.Count > maxArgs)
            {
                Fail($"函数 {name} 参数个数应为 {minArgs}..{maxArgs}");
                return null;
            }

            switch (fnId)
            {
                case MagicExprFunctionId.Now:
                    UsesClock = true;
                    UpgradeTick(MagicTickRequirement.HighFreq1Hz);
                    break;
                case MagicExprFunctionId.FormatTime:
                {
                    UsesClock = true;
                    bool hasSeconds = args.Count > 0 && args[0] is LiteralExpr { Value: string pat } && pat.Contains("ss", StringComparison.Ordinal);
                    UpgradeTick(hasSeconds ? MagicTickRequirement.HighFreq1Hz : MagicTickRequirement.LowFreq15s);
                    break;
                }
                case MagicExprFunctionId.DaysUntil:
                case MagicExprFunctionId.DaysSince:
                    UsesClock = true;
                    UpgradeTick(MagicTickRequirement.LowFreq15s);
                    break;
                case MagicExprFunctionId.Elapsed:
                case MagicExprFunctionId.Remaining:
                case MagicExprFunctionId.Duration:
                case MagicExprFunctionId.IsRunning:
                    UsesClock = true;
                    break;
            }

            return new CallExpr(name, args.ToImmutable(), fnId);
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
