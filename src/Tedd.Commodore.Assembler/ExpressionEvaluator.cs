using System;
using System.Collections.Generic;
using System.Globalization;

namespace Tedd.Commodore.Assembler;

/// <summary>
/// Callback interface connecting the expression evaluator to the assembler's current pass state
/// (symbols, variables, payloads, PC, user-defined functions, anonymous labels).
/// </summary>
internal interface IEvalContext
{
    int CurrentPc { get; }
    int CurrentBank { get; }
    bool IsFinalPass { get; }

    bool TryResolveSymbol(string name, out AsmValue value);
    bool TryResolveLocalLabel(string localName, out AsmValue value);
    bool TryResolveAnonymousLabel(string marker, int tokenIndex, out AsmValue value);
    bool TryResolveMember(string scopePath, string member, out AsmValue value);
    bool IsSymbolDefined(string name);
    bool TryGetPayload(string name, out PayloadInfo payload);
    bool TryCallUserFunction(string name, List<AsmValue> args, Token callToken, out AsmValue result, out string? unresolvedSymbol);
}

internal readonly struct EvalOutcome
{
    public bool Resolved { get; }
    public AsmValue Value { get; }
    public string? UnresolvedSymbol { get; }

    public static EvalOutcome Ok(AsmValue value) => new(true, value, null);
    public static EvalOutcome Unresolved(string symbol) => new(false, default, symbol);

    private EvalOutcome(bool resolved, AsmValue value, string? sym)
    {
        Resolved = resolved;
        Value = value;
        UnresolvedSymbol = sym;
    }
}

/// <summary>
/// Recursive-descent expression parser and evaluator supporting 6502 low/high/bank byte prefixes,
/// integer and floating-point arithmetic, strings, lists, payloads, member access, indexing,
/// built-in math/encoding functions, and user-defined functions.
/// </summary>
internal sealed class ExpressionEvaluator
{
    private readonly IReadOnlyList<Token> _tokens;
    private readonly int _end;
    private readonly IEvalContext _ctx;
    private int _pos;
    private string? _unresolved;

    private ExpressionEvaluator(IReadOnlyList<Token> tokens, int start, int end, IEvalContext ctx)
    {
        _tokens = tokens;
        _pos = start;
        _end = end;
        _ctx = ctx;
    }

    public static EvalOutcome Evaluate(IReadOnlyList<Token> tokens, int start, int end, IEvalContext ctx)
    {
        if (start >= end)
        {
            var tok = start < tokens.Count ? tokens[start] : tokens[^1];
            throw new AssemblerException(tok.File, tok.Line, tok.Column, "Expected an expression.");
        }

        var eval = new ExpressionEvaluator(tokens, start, end, ctx);
        var val = eval.ParseBytePrefix();
        if (eval._pos != end)
        {
            var tok = tokens[eval._pos];
            throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Unexpected '{tok}' in expression.");
        }
        return eval._unresolved is not null ? EvalOutcome.Unresolved(eval._unresolved) : EvalOutcome.Ok(val);
    }

    /// <summary>
    /// Evaluates a sub-expression starting at <paramref name="pos"/> and advances <paramref name="pos"/>.
    /// </summary>
    public static EvalOutcome EvaluatePartial(IReadOnlyList<Token> tokens, ref int pos, int end, IEvalContext ctx)
    {
        var eval = new ExpressionEvaluator(tokens, pos, end, ctx);
        var val = eval.ParseBytePrefix();
        pos = eval._pos;
        return eval._unresolved is not null ? EvalOutcome.Unresolved(eval._unresolved) : EvalOutcome.Ok(val);
    }

    private Token Peek(int offset = 0)
    {
        int idx = _pos + offset;
        return idx < _end ? _tokens[idx] : new Token(TokenKind.EndOfFile, "", 0, 0, _tokens[^1].File, _tokens[^1].Line, _tokens[^1].Column);
    }

    private Token Advance() => _tokens[_pos++];

    private bool MatchSymbol(string sym)
    {
        if (_pos < _end && _tokens[_pos].IsSymbol(sym))
        {
            _pos++;
            return true;
        }
        return false;
    }

    private void ExpectSymbol(string sym)
    {
        if (!MatchSymbol(sym))
        {
            var tok = Peek();
            throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Expected '{sym}' but found '{tok}'.");
        }
    }

    private void MarkUnresolved(string name)
    {
        _unresolved ??= name;
    }

    // 6502 low/high/bank byte prefix: <expr, >expr, ^expr applies to the whole expression to its right
    private AsmValue ParseBytePrefix()
    {
        if (_pos < _end && (_tokens[_pos].IsSymbol("<") || _tokens[_pos].IsSymbol(">") || _tokens[_pos].IsSymbol("^")))
        {
            var op = Advance();
            var inner = ParseBytePrefix();
            if (_unresolved is not null) return AsmValue.FromInt(0);
            long v = inner.AsInt(op.File, op.Line, op.Column);
            return op.Text switch
            {
                "<" => AsmValue.FromInt(v & 0xFF),
                ">" => AsmValue.FromInt((v >> 8) & 0xFF),
                "^" => AsmValue.FromInt((v >> 16) & 0xFF),
                _ => AsmValue.FromInt(v),
            };
        }
        return ParseTernary();
    }

    private AsmValue ParseTernary()
    {
        var cond = ParseLogicalOr();
        if (!MatchSymbol("?"))
            return cond;

        if (_unresolved is not null)
        {
            // Still parse both branches for syntax validation
            ParseBytePrefix();
            ExpectSymbol(":");
            ParseBytePrefix();
            return AsmValue.FromInt(0);
        }

        bool takeTrue = cond.AsBool();
        if (takeTrue)
        {
            var trueVal = ParseBytePrefix();
            ExpectSymbol(":");
            SkipBranch();
            return trueVal;
        }
        else
        {
            SkipBranch();
            ExpectSymbol(":");
            return ParseBytePrefix();
        }
    }

    private void SkipBranch()
    {
        int depth = 0;
        while (_pos < _end)
        {
            var t = _tokens[_pos];
            if (t.IsSymbol("(") || t.IsSymbol("[")) depth++;
            else if (t.IsSymbol(")") || t.IsSymbol("]"))
            {
                if (depth == 0) break;
                depth--;
            }
            else if (depth == 0 && (t.IsSymbol(":") || t.IsSymbol(",")))
                break;
            _pos++;
        }
    }

    private AsmValue ParseLogicalOr()
    {
        var left = ParseLogicalAnd();
        while (MatchSymbol("||"))
        {
            var right = ParseLogicalAnd();
            if (_unresolved is not null) continue;
            left = AsmValue.FromBool(left.AsBool() || right.AsBool());
        }
        return left;
    }

    private AsmValue ParseLogicalAnd()
    {
        var left = ParseBitwiseOr();
        while (MatchSymbol("&&"))
        {
            var right = ParseBitwiseOr();
            if (_unresolved is not null) continue;
            left = AsmValue.FromBool(left.AsBool() && right.AsBool());
        }
        return left;
    }

    private AsmValue ParseBitwiseOr()
    {
        var left = ParseBitwiseXor();
        while (_pos < _end && _tokens[_pos].IsSymbol("|"))
        {
            var op = Advance();
            var right = ParseBitwiseXor();
            if (_unresolved is not null) continue;
            left = AsmValue.FromInt(left.AsInt(op.File, op.Line, op.Column) | right.AsInt(op.File, op.Line, op.Column));
        }
        return left;
    }

    private AsmValue ParseBitwiseXor()
    {
        var left = ParseBitwiseAnd();
        while (_pos < _end && _tokens[_pos].IsSymbol("^"))
        {
            var op = Advance();
            var right = ParseBitwiseAnd();
            if (_unresolved is not null) continue;
            left = AsmValue.FromInt(left.AsInt(op.File, op.Line, op.Column) ^ right.AsInt(op.File, op.Line, op.Column));
        }
        return left;
    }

    private AsmValue ParseBitwiseAnd()
    {
        var left = ParseEquality();
        while (_pos < _end && _tokens[_pos].IsSymbol("&"))
        {
            var op = Advance();
            var right = ParseEquality();
            if (_unresolved is not null) continue;
            left = AsmValue.FromInt(left.AsInt(op.File, op.Line, op.Column) & right.AsInt(op.File, op.Line, op.Column));
        }
        return left;
    }

    private AsmValue ParseEquality()
    {
        var left = ParseRelational();
        while (_pos < _end && (_tokens[_pos].IsSymbol("==") || _tokens[_pos].IsSymbol("!=")))
        {
            var op = Advance();
            var right = ParseRelational();
            if (_unresolved is not null) continue;
            bool eq = AreEqual(left, right, op);
            left = AsmValue.FromBool(op.Text == "==" ? eq : !eq);
        }
        return left;
    }

    private static bool AreEqual(AsmValue a, AsmValue b, Token op)
    {
        if (a.Kind == AsmValueKind.String && b.Kind == AsmValueKind.String)
            return string.Equals(a.StringValue, b.StringValue, StringComparison.Ordinal);
        if (a.IsNumber && b.IsNumber)
        {
            if (a.Kind == AsmValueKind.Float || b.Kind == AsmValueKind.Float)
                return Math.Abs(a.AsDouble(op.File, op.Line, op.Column) - b.AsDouble(op.File, op.Line, op.Column)) < 1e-12;
            return a.IntValue == b.IntValue;
        }
        return false;
    }

    private AsmValue ParseRelational()
    {
        var left = ParseShift();
        while (_pos < _end && (_tokens[_pos].IsSymbol("<") || _tokens[_pos].IsSymbol("<=")
                            || _tokens[_pos].IsSymbol(">") || _tokens[_pos].IsSymbol(">=")))
        {
            var op = Advance();
            var right = ParseShift();
            if (_unresolved is not null) continue;
            double l = left.AsDouble(op.File, op.Line, op.Column);
            double r = right.AsDouble(op.File, op.Line, op.Column);
            left = AsmValue.FromBool(op.Text switch
            {
                "<" => l < r,
                "<=" => l <= r,
                ">" => l > r,
                ">=" => l >= r,
                _ => false,
            });
        }
        return left;
    }

    private AsmValue ParseShift()
    {
        var left = ParseAdditive();
        while (_pos < _end && (_tokens[_pos].IsSymbol("<<") || _tokens[_pos].IsSymbol(">>")))
        {
            var op = Advance();
            var right = ParseAdditive();
            if (_unresolved is not null) continue;
            long l = left.AsInt(op.File, op.Line, op.Column);
            int r = (int)right.AsInt(op.File, op.Line, op.Column);
            left = AsmValue.FromInt(op.Text == "<<" ? (l << r) : (l >> r));
        }
        return left;
    }

    private AsmValue ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (_pos < _end && (_tokens[_pos].IsSymbol("+") || _tokens[_pos].IsSymbol("-")))
        {
            var op = Advance();
            var right = ParseMultiplicative();
            if (_unresolved is not null) continue;
            if (op.Text == "+" && (left.Kind == AsmValueKind.String || right.Kind == AsmValueKind.String))
            {
                left = AsmValue.FromString(left.AsDisplayString() + right.AsDisplayString());
            }
            else if (left.Kind == AsmValueKind.Float || right.Kind == AsmValueKind.Float)
            {
                double l = left.AsDouble(op.File, op.Line, op.Column);
                double r = right.AsDouble(op.File, op.Line, op.Column);
                left = AsmValue.FromFloat(op.Text == "+" ? l + r : l - r);
            }
            else
            {
                long l = left.AsInt(op.File, op.Line, op.Column);
                long r = right.AsInt(op.File, op.Line, op.Column);
                left = AsmValue.FromInt(op.Text == "+" ? l + r : l - r);
            }
        }
        return left;
    }

    private AsmValue ParseMultiplicative()
    {
        var left = ParseUnary();
        while (_pos < _end && (_tokens[_pos].IsSymbol("*") || _tokens[_pos].IsSymbol("/") || _tokens[_pos].IsSymbol("%")))
        {
            var op = Advance();
            var right = ParseUnary();
            if (_unresolved is not null) continue;
            if (left.Kind == AsmValueKind.Float || right.Kind == AsmValueKind.Float)
            {
                double l = left.AsDouble(op.File, op.Line, op.Column);
                double r = right.AsDouble(op.File, op.Line, op.Column);
                if ((op.Text == "/" || op.Text == "%") && r == 0.0)
                    throw new AssemblerException(op.File, op.Line, op.Column, "Division by zero.");
                left = AsmValue.FromFloat(op.Text switch
                {
                    "*" => l * r,
                    "/" => l / r,
                    "%" => l % r,
                    _ => 0,
                });
            }
            else
            {
                long l = left.AsInt(op.File, op.Line, op.Column);
                long r = right.AsInt(op.File, op.Line, op.Column);
                if ((op.Text == "/" || op.Text == "%") && r == 0)
                    throw new AssemblerException(op.File, op.Line, op.Column, "Division by zero.");
                left = AsmValue.FromInt(op.Text switch
                {
                    "*" => l * r,
                    "/" => l / r,
                    "%" => l % r,
                    _ => 0,
                });
            }
        }
        return left;
    }

    private AsmValue ParseUnary()
    {
        if (_pos < _end)
        {
            var tok = _tokens[_pos];
            // Anonymous forward/backward label reference: standalone +, ++, -, --, !+, !-
            if (IsAnonymousLabelRef())
            {
                int startIdx = _pos;
                string marker = ReadAnonymousMarker();
                if (_ctx.TryResolveAnonymousLabel(marker, startIdx, out var anonVal))
                    return anonVal;
                MarkUnresolved(marker);
                return AsmValue.FromInt(0);
            }

            if (tok.IsSymbol("+"))
            {
                Advance();
                return ParseUnary();
            }
            if (tok.IsSymbol("-"))
            {
                Advance();
                var v = ParseUnary();
                if (_unresolved is not null) return AsmValue.FromInt(0);
                return v.Kind == AsmValueKind.Float
                    ? AsmValue.FromFloat(-v.FloatValue)
                    : AsmValue.FromInt(-v.AsInt(tok.File, tok.Line, tok.Column));
            }
            if (tok.IsSymbol("~"))
            {
                Advance();
                var v = ParseUnary();
                if (_unresolved is not null) return AsmValue.FromInt(0);
                return AsmValue.FromInt(~v.AsInt(tok.File, tok.Line, tok.Column));
            }
            if (tok.IsSymbol("!"))
            {
                Advance();
                var v = ParseUnary();
                if (_unresolved is not null) return AsmValue.FromInt(0);
                return AsmValue.FromBool(!v.AsBool());
            }
        }
        return ParsePostfix();
    }

    private bool IsAnonymousLabelRef()
    {
        if (_pos >= _end) return false;
        var t = _tokens[_pos];
        // !+ or !- (KickAssembler anonymous label ref)
        if (t.IsSymbol("!") && _pos + 1 < _end && (_tokens[_pos + 1].IsSymbol("+") || _tokens[_pos + 1].IsSymbol("-")
                                                || _tokens[_pos + 1].IsSymbol("++") || _tokens[_pos + 1].IsSymbol("--")))
            return true;

        // Only treat +/++/-/-- as anonymous label if it's at the end of the expression (or followed by binary op / closing paren / comma)
        if (t.IsSymbol("+") || t.IsSymbol("++") || t.IsSymbol("-") || t.IsSymbol("--"))
        {
            int scan = _pos;
            char ch = t.Text[0];
            while (scan < _end && _tokens[scan].Kind == TokenKind.Symbol && (_tokens[scan].Text == ch.ToString() || _tokens[scan].Text == new string(ch, 2)))
                scan++;
            // If nothing follows, or what follows is not a primary start, it's an anonymous label!
            if (scan == _end) return true;
            var next = _tokens[scan];
            if (next.IsSymbol(")") || next.IsSymbol("]") || next.IsSymbol(",")) return true;
        }
        return false;
    }

    private string ReadAnonymousMarker()
    {
        if (_tokens[_pos].IsSymbol("!"))
        {
            Advance();
            var sb = new System.Text.StringBuilder("!");
            char ch = _tokens[_pos].Text[0];
            while (_pos < _end && _tokens[_pos].Kind == TokenKind.Symbol && (_tokens[_pos].Text == ch.ToString() || _tokens[_pos].Text == new string(ch, 2)))
                sb.Append(Advance().Text);
            return sb.ToString();
        }
        else
        {
            var sb = new System.Text.StringBuilder();
            char ch = _tokens[_pos].Text[0];
            while (_pos < _end && _tokens[_pos].Kind == TokenKind.Symbol && (_tokens[_pos].Text == ch.ToString() || _tokens[_pos].Text == new string(ch, 2)))
                sb.Append(Advance().Text);
            return sb.ToString();
        }
    }

    private AsmValue ParsePostfix()
    {
        var val = ParsePrimary(out string? symbolPath);

        while (_pos < _end)
        {
            // Member access: .member or ::member
            if (_tokens[_pos].IsSymbol(".") || _tokens[_pos].IsSymbol("::"))
            {
                var sep = Advance();
                var memberTok = Peek();
                if (memberTok.Kind != TokenKind.Identifier)
                    throw new AssemblerException(memberTok.File, memberTok.Line, memberTok.Column, $"Expected member name after '{sep.Text}'.");
                Advance();

                // Check scope/namespace/struct lookup first if we have a symbol path
                if (symbolPath is not null)
                {
                    string qualified = symbolPath + "." + memberTok.Text;
                    if (_ctx.TryResolveMember(symbolPath, memberTok.Text, out var memberVal))
                    {
                        val = memberVal;
                        symbolPath = qualified;
                        _unresolved = null;
                        continue;
                    }
                    // If the base wasn't resolved yet, keep chaining the qualified path (e.g. A.B.C)
                    if (_unresolved is not null)
                    {
                        symbolPath = qualified;
                        _unresolved = qualified;
                        continue;
                    }
                }

                // Built-in properties on values (payload.size, list.size, str.length, etc.)
                val = EvaluateMemberProperty(val, memberTok);
                symbolPath = null;
                continue;
            }

            // Indexing: expr[index]
            if (MatchSymbol("["))
            {
                var idxTok = Peek();
                var idxVal = ParseBytePrefix();
                ExpectSymbol("]");
                symbolPath = null;
                if (_unresolved is not null)
                {
                    val = AsmValue.FromInt(0);
                    continue;
                }
                int idx = (int)idxVal.AsInt(idxTok.File, idxTok.Line, idxTok.Column);
                val = EvaluateIndex(val, idx, idxTok);
                continue;
            }

            break;
        }

        return val;
    }

    private AsmValue EvaluateMemberProperty(AsmValue target, Token memberTok)
    {
        if (_unresolved is not null) return AsmValue.FromInt(0);

        string prop = memberTok.Text.ToLowerInvariant();
        // Optional empty call parens: e.g. list.size()
        if (_pos + 1 < _end && _tokens[_pos].IsSymbol("(") && _tokens[_pos + 1].IsSymbol(")"))
        {
            _pos += 2;
        }

        switch (target.Kind)
        {
            case AsmValueKind.Payload:
                var p = target.PayloadValue!;
                return prop switch
                {
                    "size" or "length" => AsmValue.FromInt(p.Length),
                    "start" or "address" or "addr" => AsmValue.FromInt(p.LogicalAddress),
                    "end" => AsmValue.FromInt(p.LogicalEnd),
                    "physical" or "phys" => AsmValue.FromInt(p.PhysicalAddress),
                    "bank" => AsmValue.FromInt(p.Bank),
                    "name" => AsmValue.FromString(p.Name),
                    _ => throw new AssemblerException(memberTok.File, memberTok.Line, memberTok.Column, $"Payload has no property '{memberTok.Text}'."),
                };

            case AsmValueKind.List:
                return prop switch
                {
                    "size" or "length" or "count" => AsmValue.FromInt(target.ListValue!.Count),
                    _ => throw new AssemblerException(memberTok.File, memberTok.Line, memberTok.Column, $"List has no property '{memberTok.Text}'."),
                };

            case AsmValueKind.String:
                return prop switch
                {
                    "size" or "length" => AsmValue.FromInt(target.StringValue!.Length),
                    _ => throw new AssemblerException(memberTok.File, memberTok.Line, memberTok.Column, $"String has no property '{memberTok.Text}'."),
                };

            default:
                throw new AssemblerException(memberTok.File, memberTok.Line, memberTok.Column, $"Cannot access property '{memberTok.Text}' on {target.Kind}.");
        }
    }

    private static AsmValue EvaluateIndex(AsmValue target, int idx, Token tok)
    {
        switch (target.Kind)
        {
            case AsmValueKind.List:
                var list = target.ListValue!;
                if (idx < 0 || idx >= list.Count)
                    throw new AssemblerException(tok.File, tok.Line, tok.Column, $"List index {idx} is out of range (0..{list.Count - 1}).");
                return list[idx];

            case AsmValueKind.Payload:
                var p = target.PayloadValue!;
                if (idx < 0 || idx >= p.Length)
                    throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Payload '{p.Name}' index {idx} is out of range (0..{p.Length - 1}).");
                return AsmValue.FromInt(p.Bytes[idx]);

            case AsmValueKind.String:
                var s = target.StringValue!;
                if (idx < 0 || idx >= s.Length)
                    throw new AssemblerException(tok.File, tok.Line, tok.Column, $"String index {idx} is out of range (0..{s.Length - 1}).");
                return AsmValue.FromInt(s[idx]);

            default:
                throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Cannot index value of type {target.Kind}.");
        }
    }

    private AsmValue ParsePrimary(out string? symbolPath)
    {
        symbolPath = null;
        if (_pos >= _end)
        {
            var eof = Peek();
            throw new AssemblerException(eof.File, eof.Line, eof.Column, "Unexpected end of expression.");
        }

        var tok = _tokens[_pos];

        if (tok.Kind == TokenKind.Number)
        {
            Advance();
            return AsmValue.FromInt(tok.IntValue);
        }

        if (tok.Kind == TokenKind.Float)
        {
            Advance();
            return AsmValue.FromFloat(tok.FloatValue);
        }

        if (tok.Kind == TokenKind.String)
        {
            Advance();
            return AsmValue.FromString(tok.Text);
        }

        if (tok.IsSymbol("*"))
        {
            Advance();
            return AsmValue.FromInt(_ctx.CurrentPc);
        }

        if (tok.IsSymbol("("))
        {
            Advance();
            var inner = ParseBytePrefix();
            ExpectSymbol(")");
            return inner;
        }

        // List literal: [a, b, c]
        if (tok.IsSymbol("["))
        {
            Advance();
            var items = new List<AsmValue>();
            if (!MatchSymbol("]"))
            {
                while (true)
                {
                    items.Add(ParseBytePrefix());
                    if (!MatchSymbol(",")) break;
                    if (Peek().IsSymbol("]")) break; // allow trailing comma
                }
                ExpectSymbol("]");
            }
            return AsmValue.FromList(items);
        }

        if (tok.Kind == TokenKind.LocalLabel)
        {
            Advance();
            if (_ctx.TryResolveLocalLabel(tok.Text, out var localVal))
                return localVal;
            MarkUnresolved(tok.Text);
            return AsmValue.FromInt(0);
        }

        if (tok.Kind == TokenKind.Identifier)
        {
            Advance();

            // Function call: name(args...)
            if (_pos < _end && _tokens[_pos].IsSymbol("("))
                return ParseFunctionCall(tok);

            // Built-in constants
            if (tok.Text.Equals("PI", StringComparison.Ordinal)) return AsmValue.FromFloat(Math.PI);
            if (tok.Text.Equals("E", StringComparison.Ordinal)) return AsmValue.FromFloat(Math.E);
            if (tok.Text.Equals("true", StringComparison.OrdinalIgnoreCase)) return AsmValue.FromInt(1);
            if (tok.Text.Equals("false", StringComparison.OrdinalIgnoreCase)) return AsmValue.FromInt(0);

            symbolPath = tok.Text;
            if (_ctx.TryResolveSymbol(tok.Text, out var symVal))
                return symVal;

            if (_ctx.TryGetPayload(tok.Text, out var payload))
                return AsmValue.FromPayload(payload);

            MarkUnresolved(tok.Text);
            return AsmValue.FromInt(0);
        }

        throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Unexpected '{tok}' in expression.");
    }

    private AsmValue ParseFunctionCall(Token nameTok)
    {
        ExpectSymbol("(");
        string fn = nameTok.Text.ToLowerInvariant();

        // Special form: defined(symbol)
        if (fn == "defined")
        {
            var argTok = Peek();
            if (argTok.Kind is not (TokenKind.Identifier or TokenKind.LocalLabel))
                throw new AssemblerException(argTok.File, argTok.Line, argTok.Column, "defined() expects a symbol name.");
            Advance();
            string name = argTok.Text;
            while (_pos < _end && (_tokens[_pos].IsSymbol(".") || _tokens[_pos].IsSymbol("::")))
            {
                Advance();
                var next = Advance();
                name += "." + next.Text;
            }
            ExpectSymbol(")");
            return AsmValue.FromBool(_ctx.IsSymbolDefined(name));
        }

        // Special form: sizeof(payloadOrStruct)
        if (fn == "sizeof")
        {
            var argTok = Peek();
            if (argTok.Kind == TokenKind.Identifier && _pos + 1 < _end && _tokens[_pos + 1].IsSymbol(")"))
            {
                Advance();
                ExpectSymbol(")");
                if (_ctx.TryGetPayload(argTok.Text, out var payload))
                    return AsmValue.FromInt(payload.Length);
                if (_ctx.TryResolveMember(argTok.Text, "size", out var sz))
                    return sz;
                if (_ctx.TryResolveSymbol(argTok.Text, out var v))
                {
                    if (v.Kind == AsmValueKind.Payload) return AsmValue.FromInt(v.PayloadValue!.Length);
                    if (v.Kind == AsmValueKind.List) return AsmValue.FromInt(v.ListValue!.Count);
                    if (v.Kind == AsmValueKind.String) return AsmValue.FromInt(v.StringValue!.Length);
                }
                MarkUnresolved(argTok.Text);
                return AsmValue.FromInt(0);
            }
        }

        var args = new List<AsmValue>();
        if (!MatchSymbol(")"))
        {
            while (true)
            {
                args.Add(ParseBytePrefix());
                if (!MatchSymbol(",")) break;
            }
            ExpectSymbol(")");
        }

        if (_unresolved is not null)
            return AsmValue.FromInt(0);

        // User-defined function first
        if (_ctx.TryCallUserFunction(nameTok.Text, args, nameTok, out var userRes, out var userUnres))
        {
            if (userUnres is not null)
            {
                MarkUnresolved(userUnres);
                return AsmValue.FromInt(0);
            }
            return userRes;
        }

        return EvaluateBuiltInFunction(fn, args, nameTok);
    }

    private static AsmValue EvaluateBuiltInFunction(string fn, List<AsmValue> args, Token tok)
    {
        void RequireArgs(int count)
        {
            if (args.Count != count)
                throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Function '{tok.Text}' expects {count} argument(s), got {args.Count}.");
        }

        double D(int i) => args[i].AsDouble(tok.File, tok.Line, tok.Column);
        long I(int i) => args[i].AsInt(tok.File, tok.Line, tok.Column);

        switch (fn)
        {
            case "sin": RequireArgs(1); return AsmValue.FromFloat(Math.Sin(D(0)));
            case "cos": RequireArgs(1); return AsmValue.FromFloat(Math.Cos(D(0)));
            case "tan": RequireArgs(1); return AsmValue.FromFloat(Math.Tan(D(0)));
            case "asin": RequireArgs(1); return AsmValue.FromFloat(Math.Asin(D(0)));
            case "acos": RequireArgs(1); return AsmValue.FromFloat(Math.Acos(D(0)));
            case "atan": RequireArgs(1); return AsmValue.FromFloat(Math.Atan(D(0)));
            case "atan2": RequireArgs(2); return AsmValue.FromFloat(Math.Atan2(D(0), D(1)));
            case "sqrt": RequireArgs(1); return AsmValue.FromFloat(Math.Sqrt(D(0)));
            case "pow": RequireArgs(2); return AsmValue.FromFloat(Math.Pow(D(0), D(1)));
            case "log": RequireArgs(1); return AsmValue.FromFloat(Math.Log(D(0)));
            case "exp": RequireArgs(1); return AsmValue.FromFloat(Math.Exp(D(0)));
            case "floor": RequireArgs(1); return AsmValue.FromInt((long)Math.Floor(D(0)));
            case "ceil": RequireArgs(1); return AsmValue.FromInt((long)Math.Ceiling(D(0)));
            case "round": RequireArgs(1); return AsmValue.FromInt((long)Math.Round(D(0), MidpointRounding.AwayFromZero));
            case "int": RequireArgs(1); return AsmValue.FromInt(args[0].Kind == AsmValueKind.Float ? (long)args[0].FloatValue : I(0));
            case "float": RequireArgs(1); return AsmValue.FromFloat(D(0));
            case "toradians": RequireArgs(1); return AsmValue.FromFloat(D(0) * Math.PI / 180.0);
            case "todegrees": RequireArgs(1); return AsmValue.FromFloat(D(0) * 180.0 / Math.PI);

            case "abs":
                RequireArgs(1);
                return args[0].Kind == AsmValueKind.Float ? AsmValue.FromFloat(Math.Abs(D(0))) : AsmValue.FromInt(Math.Abs(I(0)));

            case "min":
                RequireArgs(2);
                return (args[0].Kind == AsmValueKind.Float || args[1].Kind == AsmValueKind.Float)
                    ? AsmValue.FromFloat(Math.Min(D(0), D(1)))
                    : AsmValue.FromInt(Math.Min(I(0), I(1)));

            case "max":
                RequireArgs(2);
                return (args[0].Kind == AsmValueKind.Float || args[1].Kind == AsmValueKind.Float)
                    ? AsmValue.FromFloat(Math.Max(D(0), D(1)))
                    : AsmValue.FromInt(Math.Max(I(0), I(1)));

            case "clamp":
                RequireArgs(3);
                if (args[0].Kind == AsmValueKind.Float || args[1].Kind == AsmValueKind.Float || args[2].Kind == AsmValueKind.Float)
                    return AsmValue.FromFloat(Math.Max(D(1), Math.Min(D(2), D(0))));
                return AsmValue.FromInt(Math.Max(I(1), Math.Min(I(2), I(0))));

            case "lo": RequireArgs(1); return AsmValue.FromInt(I(0) & 0xFF);
            case "hi": RequireArgs(1); return AsmValue.FromInt((I(0) >> 8) & 0xFF);
            case "bank": RequireArgs(1); return AsmValue.FromInt((I(0) >> 16) & 0xFF);

            case "len":
            case "size":
            case "sizeof":
                RequireArgs(1);
                return args[0].Kind switch
                {
                    AsmValueKind.String => AsmValue.FromInt(args[0].StringValue!.Length),
                    AsmValueKind.List => AsmValue.FromInt(args[0].ListValue!.Count),
                    AsmValueKind.Payload => AsmValue.FromInt(args[0].PayloadValue!.Length),
                    _ => throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Cannot get size of {args[0].Kind}."),
                };

            case "petscii":
                RequireArgs(1);
                if (args[0].Kind == AsmValueKind.String && args[0].StringValue is { Length: 1 } petStr)
                    return AsmValue.FromInt(CommodoreEncoding.AsciiToPetscii(petStr[0]));
                return AsmValue.FromInt(CommodoreEncoding.AsciiToPetscii((char)I(0)));

            case "screencode":
                RequireArgs(1);
                if (args[0].Kind == AsmValueKind.String && args[0].StringValue is { Length: 1 } scrStr)
                    return AsmValue.FromInt(CommodoreEncoding.EncodeChar(scrStr[0], TextEncoding.ScreenCode));
                return AsmValue.FromInt(CommodoreEncoding.EncodeChar((char)I(0), TextEncoding.ScreenCode));

            case "hex":
                if (args.Count is < 1 or > 2)
                    throw new AssemblerException(tok.File, tok.Line, tok.Column, "hex() expects 1 or 2 arguments.");
                int width = args.Count == 2 ? (int)I(1) : 2;
                return AsmValue.FromString("$" + I(0).ToString("X" + width, CultureInfo.InvariantCulture));

            case "str":
                RequireArgs(1);
                return AsmValue.FromString(args[0].AsDisplayString());

            default:
                throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Unknown function '{tok.Text}'.");
        }
    }
}
