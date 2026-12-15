using System;
using System.Collections.Generic;
using System.Text;
using Tedd.Commodore.C128Compiler.Diagnostics;

namespace Tedd.Commodore.C128Compiler.Syntax;

internal sealed class Lexer
{
    private static readonly Dictionary<string, TokenKind> Keywords = new(StringComparer.Ordinal)
    {
        ["void"] = TokenKind.KwVoid,
        ["bool"] = TokenKind.KwBool,
        ["boolean"] = TokenKind.KwBool,
        ["byte"] = TokenKind.KwByte,
        ["u8"] = TokenKind.KwByte,
        ["uint8"] = TokenKind.KwByte,
        ["uint8_t"] = TokenKind.KwByte,
        ["sbyte"] = TokenKind.KwSByte,
        ["i8"] = TokenKind.KwSByte,
        ["int8"] = TokenKind.KwSByte,
        ["int8_t"] = TokenKind.KwSByte,
        ["word"] = TokenKind.KwWord,
        ["ushort"] = TokenKind.KwWord,
        ["u16"] = TokenKind.KwWord,
        ["uint16"] = TokenKind.KwWord,
        ["uint16_t"] = TokenKind.KwWord,
        ["int"] = TokenKind.KwInt,
        ["i16"] = TokenKind.KwInt,
        ["int16"] = TokenKind.KwInt,
        ["int16_t"] = TokenKind.KwInt,
        ["short"] = TokenKind.KwInt,
        ["char"] = TokenKind.KwChar,
        ["unsigned"] = TokenKind.KwUnsigned,
        ["signed"] = TokenKind.KwSigned,
        ["const"] = TokenKind.KwConst,
        ["final"] = TokenKind.KwFinal,
        ["readonly"] = TokenKind.KwReadonly,
        ["volatile"] = TokenKind.KwVolatile,
        ["zeropage"] = TokenKind.KwZeroPage,
        ["zp"] = TokenKind.KwZeroPage,
        ["struct"] = TokenKind.KwStruct,
        ["class"] = TokenKind.KwClass,
        ["namespace"] = TokenKind.KwNamespace,
        ["enum"] = TokenKind.KwEnum,
        ["var"] = TokenKind.KwVar,
        ["public"] = TokenKind.KwPublic,
        ["private"] = TokenKind.KwPrivate,
        ["internal"] = TokenKind.KwInternal,
        ["protected"] = TokenKind.KwProtected,
        ["static"] = TokenKind.KwStatic,
        ["foreach"] = TokenKind.KwForEach,
        ["in"] = TokenKind.KwIn,
        ["new"] = TokenKind.KwNew,
        ["null"] = TokenKind.KwNull,
        ["if"] = TokenKind.KwIf,
        ["else"] = TokenKind.KwElse,
        ["while"] = TokenKind.KwWhile,
        ["do"] = TokenKind.KwDo,
        ["for"] = TokenKind.KwFor,
        ["switch"] = TokenKind.KwSwitch,
        ["case"] = TokenKind.KwCase,
        ["default"] = TokenKind.KwDefault,
        ["break"] = TokenKind.KwBreak,
        ["continue"] = TokenKind.KwContinue,
        ["return"] = TokenKind.KwReturn,
        ["true"] = TokenKind.KwTrue,
        ["false"] = TokenKind.KwFalse,
        ["sizeof"] = TokenKind.KwSizeOf,
        ["asm"] = TokenKind.KwAsm,
        ["inline"] = TokenKind.KwInline,
        ["noinline"] = TokenKind.KwNoInline,
        ["on"] = TokenKind.KwOn,
    };

    private readonly string _source;
    private readonly string _fileName;
    private readonly DiagnosticBag _diagnostics;
    private int _pos;
    private int _line = 1;
    private int _col = 1;

    public Lexer(string source, string fileName, DiagnosticBag diagnostics)
    {
        _source = source;
        _fileName = fileName;
        _diagnostics = diagnostics;
    }

    public List<Token> Tokenize()
    {
        var tokens = new List<Token>();
        while (true)
        {
            SkipWhitespaceAndComments();
            if (_pos >= _source.Length)
            {
                tokens.Add(new Token(TokenKind.EndOfFile, string.Empty,
                    new SourceSpan(_fileName, _line, _col, _line, _col, _pos, 0)));
                break;
            }

            var tok = NextToken();
            tokens.Add(tok);

            // If `asm` is followed by `{`, capture the raw balanced `{ ... }` block directly for Tedd.Commodore.Assembler
            if (tok.Kind == TokenKind.KwAsm)
            {
                SkipWhitespaceAndComments();
                if (_pos < _source.Length && Peek() == '{')
                {
                    tokens.Add(LexAsmBlockBody());
                }
            }
        }
        return tokens;
    }

    private char Peek(int ahead = 0) => _pos + ahead < _source.Length ? _source[_pos + ahead] : '\0';

    private char Advance()
    {
        char c = _source[_pos++];
        if (c == '\n') { _line++; _col = 1; }
        else { _col++; }
        return c;
    }

    private SourceSpan MakeSpan(int startLine, int startCol, int startPos)
        => new(_fileName, startLine, startCol, _line, _col, startPos, _pos - startPos);

    private void SkipWhitespaceAndComments()
    {
        while (_pos < _source.Length)
        {
            char c = Peek();
            if (char.IsWhiteSpace(c))
            {
                Advance();
            }
            else if (c == '/' && Peek(1) == '/')
            {
                while (_pos < _source.Length && Peek() != '\n')
                    Advance();
            }
            else if (c == '/' && Peek(1) == '*')
            {
                int sl = _line, sc = _col, sp = _pos;
                Advance(); Advance();
                bool closed = false;
                while (_pos < _source.Length)
                {
                    if (Peek() == '*' && Peek(1) == '/')
                    {
                        Advance(); Advance();
                        closed = true;
                        break;
                    }
                    Advance();
                }
                if (!closed)
                {
                    _diagnostics.Error("C128E010", "Unterminated block comment '/*'.",
                        MakeSpan(sl, sc, sp), "Add a closing '*/' before end of file.");
                }
            }
            else
            {
                break;
            }
        }
    }

    private Token NextToken()
    {
        int sl = _line, sc = _col, sp = _pos;
        char c = Peek();

        // Screen-code string literal: @"HELLO"
        if (c == '@' && Peek(1) == '"')
        {
            Advance(); // @
            return LexString(sl, sc, sp, isScreenCode: true);
        }

        if (c == '"')
            return LexString(sl, sc, sp, isScreenCode: false);

        if (c == '\'')
            return LexChar(sl, sc, sp);

        // Hex literal with $ prefix (6502 style)
        if (c == '$' && IsHexDigit(Peek(1)))
            return LexDollarHex(sl, sc, sp);

        if (char.IsDigit(c))
            return LexNumber(sl, sc, sp);

        if (char.IsLetter(c) || c == '_')
            return LexIdentifierOrKeyword(sl, sc, sp);

        Advance();
        switch (c)
        {
            case '(': return new Token(TokenKind.LParen, "(", MakeSpan(sl, sc, sp));
            case ')': return new Token(TokenKind.RParen, ")", MakeSpan(sl, sc, sp));
            case '{': return new Token(TokenKind.LBrace, "{", MakeSpan(sl, sc, sp));
            case '}': return new Token(TokenKind.RBrace, "}", MakeSpan(sl, sc, sp));
            case '[': return new Token(TokenKind.LBracket, "[", MakeSpan(sl, sc, sp));
            case ']': return new Token(TokenKind.RBracket, "]", MakeSpan(sl, sc, sp));
            case ';': return new Token(TokenKind.Semicolon, ";", MakeSpan(sl, sc, sp));
            case ',': return new Token(TokenKind.Comma, ",", MakeSpan(sl, sc, sp));
            case ':': return new Token(TokenKind.Colon, ":", MakeSpan(sl, sc, sp));
            case '.': return new Token(TokenKind.Dot, ".", MakeSpan(sl, sc, sp));
            case '@': return new Token(TokenKind.At, "@", MakeSpan(sl, sc, sp));
            case '?': return new Token(TokenKind.Question, "?", MakeSpan(sl, sc, sp));
            case '~': return new Token(TokenKind.Tilde, "~", MakeSpan(sl, sc, sp));

            case '+':
                if (Peek() == '+') { Advance(); return new Token(TokenKind.PlusPlus, "++", MakeSpan(sl, sc, sp)); }
                if (Peek() == '=') { Advance(); return new Token(TokenKind.PlusAssign, "+=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Plus, "+", MakeSpan(sl, sc, sp));

            case '-':
                if (Peek() == '-') { Advance(); return new Token(TokenKind.MinusMinus, "--", MakeSpan(sl, sc, sp)); }
                if (Peek() == '=') { Advance(); return new Token(TokenKind.MinusAssign, "-=", MakeSpan(sl, sc, sp)); }
                if (Peek() == '>') { Advance(); return new Token(TokenKind.Arrow, "->", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Minus, "-", MakeSpan(sl, sc, sp));

            case '*':
                if (Peek() == '=') { Advance(); return new Token(TokenKind.StarAssign, "*=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Star, "*", MakeSpan(sl, sc, sp));

            case '/':
                if (Peek() == '=') { Advance(); return new Token(TokenKind.SlashAssign, "/=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Slash, "/", MakeSpan(sl, sc, sp));

            case '%':
                if (Peek() == '=') { Advance(); return new Token(TokenKind.PercentAssign, "%=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Percent, "%", MakeSpan(sl, sc, sp));

            case '&':
                if (Peek() == '&') { Advance(); return new Token(TokenKind.AmpAmp, "&&", MakeSpan(sl, sc, sp)); }
                if (Peek() == '=') { Advance(); return new Token(TokenKind.AmpAssign, "&=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Amp, "&", MakeSpan(sl, sc, sp));

            case '|':
                if (Peek() == '|') { Advance(); return new Token(TokenKind.PipePipe, "||", MakeSpan(sl, sc, sp)); }
                if (Peek() == '=') { Advance(); return new Token(TokenKind.PipeAssign, "|=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Pipe, "|", MakeSpan(sl, sc, sp));

            case '^':
                if (Peek() == '=') { Advance(); return new Token(TokenKind.CaretAssign, "^=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Caret, "^", MakeSpan(sl, sc, sp));

            case '!':
                if (Peek() == '=') { Advance(); return new Token(TokenKind.NotEqual, "!=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Bang, "!", MakeSpan(sl, sc, sp));

            case '=':
                if (Peek() == '=') { Advance(); return new Token(TokenKind.Equal, "==", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Assign, "=", MakeSpan(sl, sc, sp));

            case '<':
                if (Peek() == '<')
                {
                    Advance();
                    if (Peek() == '=') { Advance(); return new Token(TokenKind.LShiftAssign, "<<=", MakeSpan(sl, sc, sp)); }
                    return new Token(TokenKind.LShift, "<<", MakeSpan(sl, sc, sp));
                }
                if (Peek() == '=') { Advance(); return new Token(TokenKind.LessEqual, "<=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Less, "<", MakeSpan(sl, sc, sp));

            case '>':
                if (Peek() == '>')
                {
                    Advance();
                    if (Peek() == '>') { Advance(); return new Token(TokenKind.URShift, ">>>", MakeSpan(sl, sc, sp)); }
                    if (Peek() == '=') { Advance(); return new Token(TokenKind.RShiftAssign, ">>=", MakeSpan(sl, sc, sp)); }
                    return new Token(TokenKind.RShift, ">>", MakeSpan(sl, sc, sp));
                }
                if (Peek() == '=') { Advance(); return new Token(TokenKind.GreaterEqual, ">=", MakeSpan(sl, sc, sp)); }
                return new Token(TokenKind.Greater, ">", MakeSpan(sl, sc, sp));

            default:
                _diagnostics.Error("C128E011", $"Unexpected character '{c}' (0x{(int)c:X2}).", MakeSpan(sl, sc, sp));
                return new Token(TokenKind.Identifier, c.ToString(), MakeSpan(sl, sc, sp));
        }
    }

    private Token LexAsmBlockBody()
    {
        int sl = _line, sc = _col, sp = _pos;
        Advance(); // consume opening '{'
        int bodyStart = _pos;
        int depth = 1;
        int parenDepth = 0;
        while (_pos < _source.Length && depth > 0)
        {
            char c = Peek();
            if (c == '"' || c == '\'')
            {
                char quote = Advance();
                while (_pos < _source.Length)
                {
                    char sc2 = Advance();
                    if (sc2 == '\\' && _pos < _source.Length) Advance();
                    else if (sc2 == quote) break;
                }
                continue;
            }
            if (c == '/' && Peek(1) == '/')
            {
                while (_pos < _source.Length && Peek() != '\n') Advance();
                continue;
            }
            if (c == '/' && Peek(1) == '*')
            {
                Advance(); Advance();
                while (_pos < _source.Length)
                {
                    if (Peek() == '*' && Peek(1) == '/') { Advance(); Advance(); break; }
                    Advance();
                }
                continue;
            }
            if (c == '(') { parenDepth++; Advance(); continue; }
            if (c == ')') { if (parenDepth > 0) parenDepth--; Advance(); continue; }
            if (c == ';' && parenDepth == 0)
            {
                // Assembly line comment inside asm { ... } (outside directive parens like .for (var i=0; ...))
                while (_pos < _source.Length && Peek() != '\n') Advance();
                continue;
            }
            if (c == '{') { depth++; Advance(); continue; }
            if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    int bodyEnd = _pos;
                    Advance(); // consume closing '}'
                    string raw = _source.Substring(bodyStart, bodyEnd - bodyStart);
                    return new Token(TokenKind.AsmBlockBody, raw, MakeSpan(sl, sc, sp), StringValue: raw);
                }
                Advance();
                continue;
            }
            Advance();
        }

        _diagnostics.Error("C128E021", "Unterminated 'asm { ... }' block.", MakeSpan(sl, sc, sp),
            "Add a closing '}' to end the inline assembly block.");
        string partial = _source.Substring(bodyStart, _pos - bodyStart);
        return new Token(TokenKind.AsmBlockBody, partial, MakeSpan(sl, sc, sp), StringValue: partial);
    }

    private Token LexIdentifierOrKeyword(int sl, int sc, int sp)
    {
        while (_pos < _source.Length && (char.IsLetterOrDigit(Peek()) || Peek() == '_'))
            Advance();
        string text = _source.Substring(sp, _pos - sp);
        var kind = Keywords.TryGetValue(text, out var kw) ? kw : TokenKind.Identifier;
        return new Token(kind, text, MakeSpan(sl, sc, sp));
    }

    private Token LexDollarHex(int sl, int sc, int sp)
    {
        Advance(); // $
        int digitsStart = _pos;
        while (_pos < _source.Length && (IsHexDigit(Peek()) || Peek() == '_'))
            Advance();
        string raw = _source.Substring(digitsStart, _pos - digitsStart).Replace("_", "");
        long val = ParseWithBase(raw, 16, MakeSpan(sl, sc, sp));
        return new Token(TokenKind.IntLiteral, _source.Substring(sp, _pos - sp), MakeSpan(sl, sc, sp), IntValue: val);
    }

    private Token LexNumber(int sl, int sc, int sp)
    {
        if (Peek() == '0' && (Peek(1) == 'x' || Peek(1) == 'X'))
        {
            Advance(); Advance();
            int start = _pos;
            while (_pos < _source.Length && (IsHexDigit(Peek()) || Peek() == '_'))
                Advance();
            string raw = _source.Substring(start, _pos - start).Replace("_", "");
            if (raw.Length == 0)
            {
                _diagnostics.Error("C128E012", "Expected hexadecimal digits after '0x'.", MakeSpan(sl, sc, sp));
                return new Token(TokenKind.IntLiteral, "0x", MakeSpan(sl, sc, sp), IntValue: 0);
            }
            long val = ParseWithBase(raw, 16, MakeSpan(sl, sc, sp));
            return new Token(TokenKind.IntLiteral, _source.Substring(sp, _pos - sp), MakeSpan(sl, sc, sp), IntValue: val);
        }

        if (Peek() == '0' && (Peek(1) == 'b' || Peek(1) == 'B'))
        {
            Advance(); Advance();
            int start = _pos;
            while (_pos < _source.Length && (Peek() == '0' || Peek() == '1' || Peek() == '_'))
                Advance();
            string raw = _source.Substring(start, _pos - start).Replace("_", "");
            if (raw.Length == 0)
            {
                _diagnostics.Error("C128E013", "Expected binary digits after '0b'.", MakeSpan(sl, sc, sp));
                return new Token(TokenKind.IntLiteral, "0b", MakeSpan(sl, sc, sp), IntValue: 0);
            }
            long val = ParseWithBase(raw, 2, MakeSpan(sl, sc, sp));
            return new Token(TokenKind.IntLiteral, _source.Substring(sp, _pos - sp), MakeSpan(sl, sc, sp), IntValue: val);
        }

        while (_pos < _source.Length && (char.IsDigit(Peek()) || Peek() == '_'))
            Advance();

        // Reject invalid trailing letters like 123abc (except optional u/U suffix)
        if (Peek() == 'u' || Peek() == 'U')
            Advance();
        else if (char.IsLetter(Peek()))
        {
            while (_pos < _source.Length && char.IsLetterOrDigit(Peek())) Advance();
            _diagnostics.Error("C128E014", $"Invalid numeric literal '{_source.Substring(sp, _pos - sp)}'.", MakeSpan(sl, sc, sp));
            return new Token(TokenKind.IntLiteral, _source.Substring(sp, _pos - sp), MakeSpan(sl, sc, sp), IntValue: 0);
        }

        string text = _source.Substring(sp, _pos - sp);
        string clean = text.Replace("_", "").TrimEnd('u', 'U');
        long decVal = ParseWithBase(clean, 10, MakeSpan(sl, sc, sp));
        return new Token(TokenKind.IntLiteral, text, MakeSpan(sl, sc, sp), IntValue: decVal);
    }

    private long ParseWithBase(string digits, int radix, SourceSpan span)
    {
        try
        {
            return Convert.ToInt64(digits, radix);
        }
        catch (OverflowException)
        {
            _diagnostics.Error("C128E015", $"Numeric literal '{digits}' is too large for a 16-bit C128 integer.", span);
            return 0;
        }
    }

    private Token LexChar(int sl, int sc, int sp)
    {
        Advance(); // opening '
        if (_pos >= _source.Length || Peek() == '\n')
        {
            _diagnostics.Error("C128E016", "Unterminated character literal.", MakeSpan(sl, sc, sp));
            return new Token(TokenKind.CharLiteral, "'", MakeSpan(sl, sc, sp), IntValue: 0);
        }

        int value = ReadEscapedChar(sl, sc, sp);
        if (Peek() != '\'')
        {
            _diagnostics.Error("C128E017", "Expected closing '\'' for character literal.", MakeSpan(sl, sc, sp));
            while (_pos < _source.Length && Peek() != '\'' && Peek() != '\n') Advance();
        }
        if (Peek() == '\'') Advance();

        return new Token(TokenKind.CharLiteral, _source.Substring(sp, _pos - sp), MakeSpan(sl, sc, sp), IntValue: value);
    }

    private Token LexString(int sl, int sc, int sp, bool isScreenCode)
    {
        Advance(); // opening "
        var sb = new StringBuilder();
        bool closed = false;
        while (_pos < _source.Length)
        {
            char c = Peek();
            if (c == '"')
            {
                Advance();
                closed = true;
                break;
            }
            if (c == '\n')
                break;
            sb.Append((char)ReadEscapedChar(sl, sc, sp));
        }

        if (!closed)
        {
            _diagnostics.Error("C128E018", "Unterminated string literal.", MakeSpan(sl, sc, sp),
                "Close the string with '\"' before the end of the line.");
        }

        return new Token(
            isScreenCode ? TokenKind.ScreenStringLiteral : TokenKind.StringLiteral,
            _source.Substring(sp, _pos - sp),
            MakeSpan(sl, sc, sp),
            StringValue: sb.ToString());
    }

    private int ReadEscapedChar(int sl, int sc, int sp)
    {
        char c = Advance();
        if (c != '\\') return c;
        if (_pos >= _source.Length) return 0;
        char esc = Advance();
        return esc switch
        {
            'n' => '\r', // PETSCII newline (CR = $0D)
            'r' => '\r',
            't' => '\t',
            '0' => 0,
            '\\' => '\\',
            '\'' => '\'',
            '"' => '"',
            'x' => ReadHexEscape(sl, sc, sp),
            _ => ReportBadEscape(esc, sl, sc, sp)
        };
    }

    private int ReadHexEscape(int sl, int sc, int sp)
    {
        int val = 0, count = 0;
        while (count < 2 && _pos < _source.Length && IsHexDigit(Peek()))
        {
            val = (val << 4) | HexVal(Advance());
            count++;
        }
        if (count == 0)
            _diagnostics.Error("C128E019", "Expected hexadecimal digits after '\\x'.", MakeSpan(sl, sc, sp));
        return val;
    }

    private int ReportBadEscape(char esc, int sl, int sc, int sp)
    {
        _diagnostics.Error("C128E020", $"Unknown escape sequence '\\{esc}'.", MakeSpan(sl, sc, sp));
        return esc;
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    private static int HexVal(char c) =>
        c <= '9' ? c - '0' : (c <= 'F' ? c - 'A' + 10 : c - 'a' + 10);
}
