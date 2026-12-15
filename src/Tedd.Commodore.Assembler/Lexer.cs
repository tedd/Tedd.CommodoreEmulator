using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Tedd.Commodore.Assembler;

internal enum TokenKind
{
    Identifier,
    Directive,
    LocalLabel,
    Number,
    Float,
    String,
    Symbol,
    NewLine,
    EndOfFile,
}

internal readonly record struct Token(
    TokenKind Kind,
    string Text,
    long IntValue,
    double FloatValue,
    string File,
    int Line,
    int Column)
{
    public bool IsSymbol(string sym) => Kind == TokenKind.Symbol && Text == sym;
    public bool IsKeyword(string kw) => Kind == TokenKind.Identifier && Text.Equals(kw, StringComparison.OrdinalIgnoreCase);
    public bool IsDirective(string dir) => Kind == TokenKind.Directive && Text.Equals(dir, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => Kind switch
    {
        TokenKind.String => $"\"{Text}\"",
        TokenKind.NewLine => "<newline>",
        TokenKind.EndOfFile => "<eof>",
        _ => Text,
    };
}

/// <summary>
/// Full-source lexer supporting modern assembler syntax: line comments (<c>;</c>, <c>//</c>),
/// block comments (<c>/* ... */</c>), hex/bin/dec/float/char/string literals with <c>_</c> separators,
/// directives, local labels, anonymous labels, braces, brackets, and C-style operators.
/// </summary>
internal static class Lexer
{
    private static readonly string[] TwoCharSymbols =
    {
        "<<", ">>", "==", "!=", "<=", ">=", "&&", "||",
        "++", "--", ":=", "+=", "-=", "*=", "/=", "::",
    };

    private const string OneCharSymbols = "+-*/%&|^~!()[]{},#<>?:=.";

    private static readonly HashSet<string> KnownDirectives = new(StringComparer.OrdinalIgnoreCase)
    {
        ".org", ".pc", ".target", ".cpu", ".illegal", ".bank", ".segment", ".zp", ".bss",
        ".const", ".var", ".eval", ".equ", ".define", ".undef",
        ".byte", ".db", ".sbyte", ".word", ".dw", ".wordbe", ".dwbe", ".dword", ".dd",
        ".lobytes", ".hibytes",
        ".text", ".ascii", ".asciiz", ".petscii", ".pet", ".petsciiz", ".screencode", ".scr", ".screencodez",
        ".encoding",
        ".res", ".dsb", ".fill", ".align", ".pad",
        ".incbin", ".include", ".import", ".importonce", ".pragma",
        ".payload", ".endpayload", ".emit", ".insert",
        ".pseudopc", ".realpc", ".relocate", ".endrelocate",
        ".basicupstart", ".basicupstart2", ".basicupstart128",
        ".if", ".ifdef", ".ifndef", ".elif", ".elseif", ".else", ".endif",
        ".for", ".endfor", ".while", ".endwhile", ".rept", ".repeat", ".endrep", ".endrepeat",
        ".macro", ".endmacro", ".function", ".endfunction", ".return",
        ".scope", ".endscope", ".namespace", ".endnamespace",
        ".struct", ".endstruct", ".enum", ".endenum",
        ".assert", ".error", ".warn", ".warning", ".print",
        ".region", ".endregion",
    };

    private static readonly HashSet<string> HashPreprocessorDirectives = new(StringComparer.OrdinalIgnoreCase)
    {
        "define", "undef", "include", "import", "importonce", "pragma",
        "if", "ifdef", "ifndef", "elif", "elseif", "else", "endif",
        "error", "warning", "warn", "print", "assert", "region", "endregion",
    };

    public static List<Token> Tokenize(string source, string fileName)
    {
        var tokens = new List<Token>();
        int i = 0;
        int line = 1;
        int lineStart = 0;

        while (i < source.Length)
        {
            char c = source[i];

            if (c == '\r')
            {
                if (i + 1 < source.Length && source[i + 1] == '\n') i++;
                EmitNewLine(tokens, fileName, line, i - lineStart + 1);
                i++;
                line++;
                lineStart = i;
                continue;
            }
            if (c == '\n')
            {
                EmitNewLine(tokens, fileName, line, i - lineStart + 1);
                i++;
                line++;
                lineStart = i;
                continue;
            }
            if (c == ' ' || c == '\t' || c == '\f' || c == '\v')
            {
                i++;
                continue;
            }

            // Backslash line continuation: '\' followed by optional spaces/tabs and newline
            if (c == '\\')
            {
                int k = i + 1;
                while (k < source.Length && (source[k] == ' ' || source[k] == '\t')) k++;
                if (k < source.Length && (source[k] == '\r' || source[k] == '\n'))
                {
                    if (source[k] == '\r' && k + 1 < source.Length && source[k + 1] == '\n') k++;
                    i = k + 1;
                    line++;
                    lineStart = i;
                    continue;
                }
            }

            // C / KickAssembler '#' preprocessor directives at start of line (#define, #include, #ifdef, #importonce, #pragma, ...)
            if (c == '#' && (tokens.Count == 0 || tokens[^1].Kind == TokenKind.NewLine))
            {
                int colHash = i - lineStart + 1;
                int k = i + 1;
                while (k < source.Length && (source[k] == ' ' || source[k] == '\t')) k++;
                if (k < source.Length && IsIdentifierStart(source[k]))
                {
                    int kwStart = k;
                    while (k < source.Length && IsIdentifierPart(source[k])) k++;
                    string kw = source.Substring(kwStart, k - kwStart);
                    if (HashPreprocessorDirectives.Contains(kw))
                    {
                        tokens.Add(new Token(TokenKind.Directive, "." + kw.ToLowerInvariant(), 0, 0, fileName, line, colHash));
                        i = k;
                        continue;
                    }
                }
            }

            // Comments: ';' or '//' to end of line, or '/* ... */'
            if (c == ';' || (c == '/' && i + 1 < source.Length && source[i + 1] == '/'))
            {
                while (i < source.Length && source[i] != '\r' && source[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                int commentLine = line;
                int commentCol = i - lineStart + 1;
                i += 2;
                bool closed = false;
                while (i + 1 < source.Length)
                {
                    if (source[i] == '*' && source[i + 1] == '/')
                    {
                        i += 2;
                        closed = true;
                        break;
                    }
                    if (source[i] == '\n')
                    {
                        line++;
                        lineStart = i + 1;
                    }
                    i++;
                }
                if (!closed)
                    throw new AssemblerException(fileName, commentLine, commentCol, "Unterminated block comment '/*'.");
                continue;
            }

            int start = i;
            int col = start - lineStart + 1;

            // Hex literal: $xxxx
            if (c == '$')
            {
                i++;
                var digits = ReadDigits(source, ref i, IsHexDigit);
                if (digits.Length == 0)
                    throw new AssemblerException(fileName, line, col, "Expected hexadecimal digits after '$'.");
                tokens.Add(new Token(TokenKind.Number, source.Substring(start, i - start), ParseInt(digits, 16, fileName, line, col), 0, fileName, line, col));
                continue;
            }

            // Binary literal: %0101_1010 (only if followed by 0 or 1; otherwise modulo operator '%')
            if (c == '%' && i + 1 < source.Length && (source[i + 1] == '0' || source[i + 1] == '1'))
            {
                i++;
                var digits = ReadDigits(source, ref i, ch => ch == '0' || ch == '1');
                tokens.Add(new Token(TokenKind.Number, source.Substring(start, i - start), ParseInt(digits, 2, fileName, line, col), 0, fileName, line, col));
                continue;
            }

            // 0x / 0b / decimal / float
            if (char.IsDigit(c))
            {
                if (c == '0' && i + 1 < source.Length && (source[i + 1] == 'x' || source[i + 1] == 'X'))
                {
                    i += 2;
                    var digits = ReadDigits(source, ref i, IsHexDigit);
                    if (digits.Length == 0)
                        throw new AssemblerException(fileName, line, col, "Expected hexadecimal digits after '0x'.");
                    tokens.Add(new Token(TokenKind.Number, source.Substring(start, i - start), ParseInt(digits, 16, fileName, line, col), 0, fileName, line, col));
                    continue;
                }
                if (c == '0' && i + 1 < source.Length && (source[i + 1] == 'b' || source[i + 1] == 'B'))
                {
                    i += 2;
                    var digits = ReadDigits(source, ref i, ch => ch == '0' || ch == '1');
                    if (digits.Length == 0)
                        throw new AssemblerException(fileName, line, col, "Expected binary digits after '0b'.");
                    tokens.Add(new Token(TokenKind.Number, source.Substring(start, i - start), ParseInt(digits, 2, fileName, line, col), 0, fileName, line, col));
                    continue;
                }

                var intPart = ReadDigits(source, ref i, char.IsDigit);
                bool isFloat = false;
                if (i < source.Length && source[i] == '.' && i + 1 < source.Length && char.IsDigit(source[i + 1]))
                {
                    isFloat = true;
                    i++;
                    ReadDigits(source, ref i, char.IsDigit);
                }
                if (i < source.Length && (source[i] == 'e' || source[i] == 'E'))
                {
                    isFloat = true;
                    i++;
                    if (i < source.Length && (source[i] == '+' || source[i] == '-')) i++;
                    var exp = ReadDigits(source, ref i, char.IsDigit);
                    if (exp.Length == 0)
                        throw new AssemblerException(fileName, line, col, "Expected exponent digits in floating-point literal.");
                }

                var raw = source.Substring(start, i - start);
                if (isFloat)
                {
                    if (!double.TryParse(raw.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double fv))
                        throw new AssemblerException(fileName, line, col, $"Invalid floating-point literal '{raw}'.");
                    tokens.Add(new Token(TokenKind.Float, raw, 0, fv, fileName, line, col));
                }
                else
                {
                    tokens.Add(new Token(TokenKind.Number, raw, ParseInt(intPart, 10, fileName, line, col), 0, fileName, line, col));
                }
                continue;
            }

            // Character literal: 'c' or '\n'
            if (c == '\'')
            {
                i++;
                if (i >= source.Length)
                    throw new AssemblerException(fileName, line, col, "Unterminated character literal.");
                char ch;
                if (source[i] == '\\' && i + 1 < source.Length)
                {
                    i++;
                    ch = UnescapeChar(source[i++]);
                }
                else
                {
                    ch = source[i++];
                }
                if (i >= source.Length || source[i] != '\'')
                    throw new AssemblerException(fileName, line, col, "Malformed character literal; expected closing '\''.");
                i++;
                tokens.Add(new Token(TokenKind.Number, source.Substring(start, i - start), ch, 0, fileName, line, col));
                continue;
            }

            // String literal: "..."
            if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < source.Length && source[i] != '\r' && source[i] != '\n')
                {
                    char s = source[i++];
                    if (s == '"')
                    {
                        closed = true;
                        break;
                    }
                    if (s == '\\' && i < source.Length)
                        sb.Append(UnescapeChar(source[i++]));
                    else
                        sb.Append(s);
                }
                if (!closed)
                    throw new AssemblerException(fileName, line, col, "Unterminated string literal.");
                tokens.Add(new Token(TokenKind.String, sb.ToString(), 0, 0, fileName, line, col));
                continue;
            }

            // Dot-prefixed token: member access (foo.bar, no whitespace before '.') vs directive (.byte) vs local label (.loop)
            if (c == '.' && i + 1 < source.Length && IsIdentifierStart(source[i + 1]))
            {
                bool adjacentToValue = i > 0 && !char.IsWhiteSpace(source[i - 1]) && tokens.Count > 0 && (
                    tokens[^1].Kind is TokenKind.Identifier or TokenKind.LocalLabel or TokenKind.String or TokenKind.Number
                    || tokens[^1].IsSymbol(")") || tokens[^1].IsSymbol("]"));

                if (adjacentToValue)
                {
                    // Member access operator '.' (e.g. Sprite.x, payload.size, Scope.label, lda.z)
                    tokens.Add(new Token(TokenKind.Symbol, ".", 0, 0, fileName, line, col));
                    i++;
                    continue;
                }

                i++;
                while (i < source.Length && IsIdentifierPart(source[i])) i++;
                var text = source.Substring(start, i - start);
                if (KnownDirectives.Contains(text))
                    tokens.Add(new Token(TokenKind.Directive, text.ToLowerInvariant(), 0, 0, fileName, line, col));
                else
                    tokens.Add(new Token(TokenKind.LocalLabel, text, 0, 0, fileName, line, col));
                continue;
            }

            // @local label
            if (c == '@' && i + 1 < source.Length && IsIdentifierStart(source[i + 1]))
            {
                i++;
                while (i < source.Length && IsIdentifierPart(source[i])) i++;
                tokens.Add(new Token(TokenKind.LocalLabel, source.Substring(start, i - start), 0, 0, fileName, line, col));
                continue;
            }

            // Identifier (may have .z/.b/.a/.w size suffix on mnemonics, handled cleanly without breaking Scope.Name)
            if (IsIdentifierStart(c))
            {
                i++;
                while (i < source.Length && IsIdentifierPart(source[i])) i++;
                var text = source.Substring(start, i - start);
                tokens.Add(new Token(TokenKind.Identifier, text, 0, 0, fileName, line, col));
                continue;
            }

            // Two-character symbols
            bool matchedTwo = false;
            foreach (var sym in TwoCharSymbols)
            {
                if (i + sym.Length <= source.Length && string.CompareOrdinal(source, i, sym, 0, sym.Length) == 0)
                {
                    // Avoid merging ++ or -- when it could be anonymous labels at line start? Actually '++' and '--' are valid for both!
                    tokens.Add(new Token(TokenKind.Symbol, sym, 0, 0, fileName, line, col));
                    i += sym.Length;
                    matchedTwo = true;
                    break;
                }
            }
            if (matchedTwo) continue;

            // Single-character symbol
            if (OneCharSymbols.IndexOf(c) >= 0)
            {
                tokens.Add(new Token(TokenKind.Symbol, c.ToString(), 0, 0, fileName, line, col));
                i++;
                continue;
            }

            throw new AssemblerException(fileName, line, col, $"Unexpected character '{c}'.");
        }

        EmitNewLine(tokens, fileName, line, i - lineStart + 1);
        tokens.Add(new Token(TokenKind.EndOfFile, "", 0, 0, fileName, line, i - lineStart + 1));
        return tokens;
    }

    private static void EmitNewLine(List<Token> tokens, string file, int line, int col)
    {
        if (tokens.Count > 0 && tokens[^1].Kind != TokenKind.NewLine)
            tokens.Add(new Token(TokenKind.NewLine, "\n", 0, 0, file, line, col));
    }

    private static string ReadDigits(string src, ref int i, Func<char, bool> pred)
    {
        var sb = new StringBuilder();
        while (i < src.Length && (pred(src[i]) || src[i] == '_'))
        {
            if (src[i] != '_') sb.Append(src[i]);
            i++;
        }
        return sb.ToString();
    }

    private static long ParseInt(string digits, int radix, string file, int line, int col)
    {
        long value = 0;
        foreach (char d in digits)
        {
            int digit = d switch
            {
                >= '0' and <= '9' => d - '0',
                >= 'a' and <= 'f' => d - 'a' + 10,
                >= 'A' and <= 'F' => d - 'A' + 10,
                _ => 99,
            };
            if (digit >= radix)
                throw new AssemblerException(file, line, col, $"Invalid digit '{d}' in base-{radix} literal.");
            unchecked
            {
                value = value * radix + digit;
            }
        }
        return value;
    }

    private static char UnescapeChar(char e) => e switch
    {
        'n' => '\n',
        'r' => '\r',
        't' => '\t',
        '0' => '\0',
        '\\' => '\\',
        '"' => '"',
        '\'' => '\'',
        _ => e,
    };

    private static bool IsHexDigit(char c) => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';
}
