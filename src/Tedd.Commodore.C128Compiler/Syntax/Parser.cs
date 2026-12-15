using System;
using System.Collections.Generic;
using Tedd.Commodore.C128Compiler.Diagnostics;

namespace Tedd.Commodore.C128Compiler.Syntax;

internal sealed class Parser
{
    private readonly List<Token> _tokens;
    private readonly DiagnosticBag _diagnostics;
    private int _pos;

    public Parser(List<Token> tokens, DiagnosticBag diagnostics)
    {
        _tokens = tokens;
        _diagnostics = diagnostics;
    }

    private Token Current => _pos < _tokens.Count ? _tokens[_pos] : _tokens[_tokens.Count - 1];
    private Token Peek(int ahead) => _pos + ahead < _tokens.Count ? _tokens[_pos + ahead] : _tokens[_tokens.Count - 1];
    private bool IsAtEnd => Current.Kind == TokenKind.EndOfFile;

    private Token Advance()
    {
        var tok = Current;
        if (!IsAtEnd) _pos++;
        return tok;
    }

    private bool Match(TokenKind kind)
    {
        if (Current.Kind != kind) return false;
        Advance();
        return true;
    }

    private Token Expect(TokenKind kind, string description, string? hint = null)
    {
        if (Current.Kind == kind)
            return Advance();

        _diagnostics.Error("C128E100",
            $"Expected {description}, but found '{FormatToken(Current)}'.",
            Current.Span, hint);
        return new Token(kind, "", Current.Span);
    }

    private static string FormatToken(Token t) =>
        t.Kind == TokenKind.EndOfFile ? "end of file" : t.Text;

    private readonly HashSet<string> _knownUserTypes = new(StringComparer.Ordinal);
    private string? _enclosingClassName;

    public CompilationUnit ParseCompilationUnit()
    {
        var unit = new CompilationUnit();
        ParseDeclarationsInto(unit, stopAtRBrace: false);
        return unit;
    }

    private void ParseDeclarationsInto(CompilationUnit unit, bool stopAtRBrace)
    {
        while (!IsAtEnd && !(stopAtRBrace && Current.Kind == TokenKind.RBrace))
        {
            if (Current.Kind == TokenKind.Semicolon)
            {
                Advance();
                continue;
            }

            if (Current.Kind == TokenKind.KwNamespace)
            {
                ParseNamespace(unit);
                continue;
            }

            if (Current.Kind == TokenKind.KwOn)
            {
                unit.Events.Add(ParseEventHandler());
                continue;
            }

            if (Current.Kind == TokenKind.KwAsm)
            {
                unit.TopLevelAsm.Add(ParseAsm());
                continue;
            }

            // Skip optional C#/Java visibility & static modifiers (public, private, internal, protected, static)
            int modLook = 0;
            while (IsAccessOrStaticModifier(Peek(modLook).Kind)) modLook++;

            if (Peek(modLook).Kind == TokenKind.KwEnum)
            {
                ConsumeAccessAndStaticModifiers();
                unit.Enums.Add(ParseEnumDecl());
                continue;
            }

            if (Peek(modLook).Kind == TokenKind.KwClass)
            {
                ConsumeAccessAndStaticModifiers();
                ParseClassDecl(unit);
                continue;
            }

            if (Peek(modLook).Kind == TokenKind.KwStruct && Peek(modLook + 1).Kind == TokenKind.Identifier && Peek(modLook + 2).Kind == TokenKind.LBrace)
            {
                ConsumeAccessAndStaticModifiers();
                unit.Structs.Add(ParseStructDecl());
                continue;
            }

            if (Peek(modLook).Kind is TokenKind.KwInline or TokenKind.KwNoInline || LooksLikeTypeStart(modLook))
            {
                ConsumeAccessAndStaticModifiers();
                ParseTopLevelDecl(unit);
            }
            else
            {
                _diagnostics.Error("C128E101",
                    $"Unexpected top-level token '{FormatToken(Current)}'. Expected a class, struct, enum, function, or variable declaration.",
                    Current.Span, "Top-level declarations must start with a type, class, struct, enum, or modifier (e.g., 'public static void Main()', 'const int', 'struct').");
                SynchronizeTopLevel();
            }
        }
    }

    private static bool IsAccessOrStaticModifier(TokenKind k) =>
        k is TokenKind.KwPublic or TokenKind.KwPrivate or TokenKind.KwInternal or TokenKind.KwProtected or TokenKind.KwStatic;

    private void ConsumeAccessAndStaticModifiers()
    {
        while (IsAccessOrStaticModifier(Current.Kind)) Advance();
    }

    private void ParseNamespace(CompilationUnit unit)
    {
        Advance(); // namespace
        Expect(TokenKind.Identifier, "namespace name");
        while (Match(TokenKind.Dot))
            Expect(TokenKind.Identifier, "namespace segment");

        // File-scoped C# namespace: `namespace MyGame;`
        if (Match(TokenKind.Semicolon))
            return;

        Expect(TokenKind.LBrace, "'{' or ';' after namespace name");
        ParseDeclarationsInto(unit, stopAtRBrace: true);
        Expect(TokenKind.RBrace, "'}' to close namespace");
    }

    private void ParseClassDecl(CompilationUnit unit)
    {
        Advance(); // class
        var nameTok = Expect(TokenKind.Identifier, "class name");
        Expect(TokenKind.LBrace, "'{' to start class body");
        string? prevClass = _enclosingClassName;
        _enclosingClassName = nameTok.Text;
        ParseDeclarationsInto(unit, stopAtRBrace: true);
        _enclosingClassName = prevClass;
        Expect(TokenKind.RBrace, "'}' to close class body");
        Match(TokenKind.Semicolon);
    }

    private EnumDecl ParseEnumDecl()
    {
        var start = Advance(); // enum
        var nameTok = Expect(TokenKind.Identifier, "enum name");
        _knownUserTypes.Add(nameTok.Text);
        Expect(TokenKind.LBrace, "'{' to start enum body");
        var members = new List<EnumMemberDecl>();
        while (!IsAtEnd && Current.Kind != TokenKind.RBrace)
        {
            var mName = Expect(TokenKind.Identifier, "enum member name");
            Expr? mVal = null;
            if (Match(TokenKind.Assign))
                mVal = ParseExpression();
            members.Add(new EnumMemberDecl(mName.Text, mVal, mName.Span));
            if (!Match(TokenKind.Comma)) break;
        }
        var close = Expect(TokenKind.RBrace, "'}' to close enum");
        Match(TokenKind.Semicolon);
        return new EnumDecl(nameTok.Text, members, SourceSpan.Combine(start.Span, close.Span));
    }

    private StructDecl ParseStructDecl()
    {
        var start = Advance(); // struct
        var name = Expect(TokenKind.Identifier, "struct name");
        _knownUserTypes.Add(name.Text);
        Expect(TokenKind.LBrace, "'{' to start struct body");
        var fields = new List<StructFieldDecl>();
        while (!IsAtEnd && Current.Kind != TokenKind.RBrace)
        {
            ConsumeAccessAndStaticModifiers();
            var fieldStart = Current.Span;
            var fType = ParseType();
            var fName = Expect(TokenKind.Identifier, "field name");
            if (Match(TokenKind.LBracket))
            {
                var lenTok = Expect(TokenKind.IntLiteral, "array length");
                Expect(TokenKind.RBracket, "']'");
                fType = TypeRef.MakeArray(fType, (int)lenTok.IntValue, SourceSpan.Combine(fType.Span, Current.Span), fType.IsConst, fType.IsVolatile);
            }
            var semi = Expect(TokenKind.Semicolon, "';' after struct field");
            fields.Add(new StructFieldDecl(fType, fName.Text, SourceSpan.Combine(fieldStart, semi.Span)));
        }
        var close = Expect(TokenKind.RBrace, "'}' to close struct definition");
        Match(TokenKind.Semicolon);
        return new StructDecl(name.Text, fields, SourceSpan.Combine(start.Span, close.Span));
    }

    private EventHandlerDecl ParseEventHandler()
    {
        var start = Advance(); // on
        var evName = Expect(TokenKind.Identifier, "hardware event name (raster, sprite_collision, sprite_bg_collision, cia1_timer, irq, nmi)");
        Expr? arg = null;
        if (Match(TokenKind.LParen))
        {
            arg = ParseExpression();
            Expect(TokenKind.RParen, "')' after event parameter");
        }
        var body = ParseBlock();
        var kind = evName.Text switch
        {
            "raster" => HardwareEventKind.Raster,
            "sprite_collision" => HardwareEventKind.SpriteCollision,
            "sprite_bg_collision" => HardwareEventKind.SpriteBgCollision,
            "cia1_timer" => HardwareEventKind.Cia1Timer,
            "irq" => HardwareEventKind.Irq,
            "nmi" => HardwareEventKind.Nmi,
            _ => ReportUnknownEvent(evName)
        };
        return new EventHandlerDecl(kind, evName.Text, arg, body, SourceSpan.Combine(start.Span, body.Span));
    }

    private HardwareEventKind ReportUnknownEvent(Token tok)
    {
        _diagnostics.Error("C128E107", $"Unknown hardware event '{tok.Text}'.", tok.Span,
            "Supported events: raster(line), sprite_collision, sprite_bg_collision, cia1_timer, irq, nmi.");
        return HardwareEventKind.Irq;
    }

    private void ParseTopLevelDecl(CompilationUnit unit)
    {
        var startSpan = Current.Span;
        bool isInlineHint = false;
        bool isNoInline = false;
        while (Current.Kind is TokenKind.KwInline or TokenKind.KwNoInline)
        {
            if (Match(TokenKind.KwInline)) isInlineHint = true;
            if (Match(TokenKind.KwNoInline)) isNoInline = true;
        }
        bool isZp = false;
        var type = ParseType(out isZp);
        var nameTok = Expect(TokenKind.Identifier, "identifier");

        if (Current.Kind == TokenKind.LParen)
        {
            if (isZp)
                _diagnostics.Error("C128E102", "'zeropage' qualifier cannot be applied to a function.", startSpan);

            Advance(); // (
            var parameters = new List<ParamDecl>();
            if (Current.Kind != TokenKind.RParen)
            {
                // Allow f(void)
                if (Current.Kind == TokenKind.KwVoid && Peek(1).Kind == TokenKind.RParen)
                {
                    Advance();
                }
                else
                {
                    do
                    {
                        var pStart = Current.Span;
                        var pType = ParseType();
                        var pName = Expect(TokenKind.Identifier, "parameter name");
                        parameters.Add(new ParamDecl(pType, pName.Text, SourceSpan.Combine(pStart, pName.Span)));
                    } while (Match(TokenKind.Comma));
                }
            }
            Expect(TokenKind.RParen, "')' after parameter list");
            var body = ParseBlock();
            string fnName = _enclosingClassName is not null
                ? $"{_enclosingClassName}.{nameTok.Text}"
                : nameTok.Text;
            unit.Functions.Add(new FunctionDecl(type, fnName, parameters, body,
                SourceSpan.Combine(startSpan, body.Span), isInlineHint, isNoInline));
        }
        else
        {
            if (isInlineHint || isNoInline)
                _diagnostics.Error("C128E108", "'inline'/'noinline' can only be applied to functions.", startSpan);
            string varName = _enclosingClassName is not null ? $"{_enclosingClassName}.{nameTok.Text}" : nameTok.Text;
            var renamedTok = nameTok with { Text = varName };
            var globalVar = FinishVarDecl(type, renamedTok, isZp, startSpan);
            unit.Globals.Add(globalVar);
        }
    }

    private VarDeclStmt FinishVarDecl(TypeRef type, Token nameTok, bool isZp, SourceSpan startSpan)
    {
        if (Match(TokenKind.LBracket))
        {
            int length = -1;
            if (Current.Kind != TokenKind.RBracket)
            {
                var lenExpr = ParseExpression();
                if (lenExpr is IntLiteralExpr il)
                    length = (int)il.Value;
                else
                    _diagnostics.Error("C128E103", "Array size must be an integer constant.", lenExpr.Span);
            }
            var rbrack = Expect(TokenKind.RBracket, "']'");
            type = TypeRef.MakeArray(type, length, SourceSpan.Combine(type.Span, rbrack.Span), type.IsConst, type.IsVolatile);
        }

        Expr? absAddr = null;
        if (Match(TokenKind.At))
        {
            absAddr = ParseExpression();
        }

        Expr? init = null;
        if (Match(TokenKind.Assign))
        {
            init = Current.Kind == TokenKind.LBrace ? ParseArrayInitializer() : ParseExpression();
            // Handle C#/Java `byte[] arr = new byte[8];` or `byte[] arr = new byte[] { 1, 2, 3 };`
            if (init is NewArrayExpr nae && type.IsArray)
            {
                if (nae.SizeExpr is IntLiteralExpr il && (type.ArrayLength ?? -1) < 0)
                    type = TypeRef.MakeArray(type.ElementType!, (int)il.Value, type.Span, type.IsConst, type.IsVolatile);
                init = nae.Initializer;
            }
        }

        var semi = Expect(TokenKind.Semicolon, "';' after variable declaration",
            "Did you forget a semicolon at the end of the declaration?");
        return new VarDeclStmt(type, nameTok.Text, isZp, absAddr, init, SourceSpan.Combine(startSpan, semi.Span));
    }

    private ArrayInitExpr ParseArrayInitializer()
    {
        var open = Expect(TokenKind.LBrace, "'{'");
        var elements = new List<Expr>();
        if (Current.Kind != TokenKind.RBrace)
        {
            do
            {
                if (Current.Kind == TokenKind.RBrace) break; // allow trailing comma
                elements.Add(ParseExpression());
            } while (Match(TokenKind.Comma));
        }
        var close = Expect(TokenKind.RBrace, "'}'");
        return new ArrayInitExpr(elements, SourceSpan.Combine(open.Span, close.Span));
    }

    private bool LooksLikeTypeStart(int offset = 0)
    {
        var tok = Peek(offset);
        var k = tok.Kind;
        if (k is TokenKind.KwVoid or TokenKind.KwBool or TokenKind.KwByte or TokenKind.KwSByte
            or TokenKind.KwWord or TokenKind.KwInt or TokenKind.KwChar or TokenKind.KwUnsigned
            or TokenKind.KwSigned or TokenKind.KwConst or TokenKind.KwFinal or TokenKind.KwReadonly
            or TokenKind.KwVolatile or TokenKind.KwZeroPage or TokenKind.KwStruct or TokenKind.KwVar)
            return true;

        // C#/Java-style struct/enum type name without `struct` keyword (e.g. `Point p;` or `Direction d = Direction.Up;`)
        if (k == TokenKind.Identifier && _knownUserTypes.Contains(tok.Text))
        {
            var next = Peek(offset + 1).Kind;
            return next is TokenKind.Identifier or TokenKind.Star or TokenKind.LBracket;
        }
        return false;
    }

    private TypeRef ParseType() => ParseType(out _);

    private TypeRef ParseType(out bool isZeroPage)
    {
        var startSpan = Current.Span;
        bool isConst = false, isVolatile = false;
        isZeroPage = false;

        while (true)
        {
            if (Match(TokenKind.KwConst) || Match(TokenKind.KwFinal) || Match(TokenKind.KwReadonly)) { isConst = true; continue; }
            if (Match(TokenKind.KwVolatile)) { isVolatile = true; continue; }
            if (Match(TokenKind.KwZeroPage)) { isZeroPage = true; continue; }
            break;
        }

        if (Match(TokenKind.KwVar))
        {
            return TypeRef.MakeVar(SourceSpan.Combine(startSpan, Current.Span));
        }

        TypeRef baseType;
        if (Match(TokenKind.KwStruct))
        {
            var sName = Expect(TokenKind.Identifier, "struct type name");
            baseType = TypeRef.MakeStruct(sName.Text, SourceSpan.Combine(startSpan, sName.Span), isConst, isVolatile);
        }
        else if (Current.Kind == TokenKind.Identifier && _knownUserTypes.Contains(Current.Text))
        {
            var uName = Advance();
            baseType = TypeRef.MakeStruct(uName.Text, SourceSpan.Combine(startSpan, uName.Span), isConst, isVolatile);
        }
        else if (Match(TokenKind.KwUnsigned))
        {
            if (Match(TokenKind.KwChar) || Match(TokenKind.KwByte))
                baseType = TypeRef.MakePrimitive(PrimitiveKind.U8, SourceSpan.Combine(startSpan, Current.Span), isConst, isVolatile);
            else if (Match(TokenKind.KwInt) || Match(TokenKind.KwWord))
                baseType = TypeRef.MakePrimitive(PrimitiveKind.U16, SourceSpan.Combine(startSpan, Current.Span), isConst, isVolatile);
            else
                baseType = TypeRef.MakePrimitive(PrimitiveKind.U16, SourceSpan.Combine(startSpan, Current.Span), isConst, isVolatile);
        }
        else if (Match(TokenKind.KwSigned))
        {
            if (Match(TokenKind.KwChar) || Match(TokenKind.KwSByte))
                baseType = TypeRef.MakePrimitive(PrimitiveKind.I8, SourceSpan.Combine(startSpan, Current.Span), isConst, isVolatile);
            else
            {
                Match(TokenKind.KwInt);
                baseType = TypeRef.MakePrimitive(PrimitiveKind.I16, SourceSpan.Combine(startSpan, Current.Span), isConst, isVolatile);
            }
        }
        else
        {
            var tok = Advance();
            var prim = tok.Kind switch
            {
                TokenKind.KwVoid => PrimitiveKind.Void,
                TokenKind.KwBool => PrimitiveKind.Bool,
                TokenKind.KwByte or TokenKind.KwChar => PrimitiveKind.U8,
                TokenKind.KwSByte => PrimitiveKind.I8,
                TokenKind.KwWord => PrimitiveKind.U16,
                TokenKind.KwInt => PrimitiveKind.I16,
                _ => ReportInvalidType(tok)
            };
            baseType = TypeRef.MakePrimitive(prim, SourceSpan.Combine(startSpan, tok.Span), isConst, isVolatile);
        }

        while (Match(TokenKind.Star))
        {
            bool ptrConst = Match(TokenKind.KwConst);
            bool ptrVol = Match(TokenKind.KwVolatile);
            baseType = TypeRef.MakePointer(baseType, SourceSpan.Combine(startSpan, Current.Span), ptrConst, ptrVol);
        }

        // C#/Java-style array type syntax: `byte[] arr = { ... };`
        if (Current.Kind == TokenKind.LBracket && Peek(1).Kind == TokenKind.RBracket)
        {
            Advance();
            var rb = Advance();
            baseType = TypeRef.MakeArray(baseType, -1, SourceSpan.Combine(startSpan, rb.Span), isConst, isVolatile);
        }

        return baseType;
    }

    private PrimitiveKind ReportInvalidType(Token tok)
    {
        _diagnostics.Error("C128E104", $"Expected a type name, but found '{FormatToken(tok)}'.", tok.Span);
        return PrimitiveKind.U8;
    }

    private BlockStmt ParseBlock()
    {
        var open = Expect(TokenKind.LBrace, "'{'");
        var stmts = new List<Stmt>();
        while (!IsAtEnd && Current.Kind != TokenKind.RBrace)
        {
            if (Current.Kind == TokenKind.Semicolon)
            {
                Advance();
                continue;
            }
            int before = _pos;
            stmts.Add(ParseStatement());
            if (_pos == before) Advance(); // safety net against infinite loop on malformed input
        }
        var close = Expect(TokenKind.RBrace, "'}'");
        return new BlockStmt(stmts, SourceSpan.Combine(open.Span, close.Span));
    }

    private Stmt ParseStatement()
    {
        if (Current.Kind == TokenKind.LBrace) return ParseBlock();
        if (Current.Kind == TokenKind.KwIf) return ParseIf();
        if (Current.Kind == TokenKind.KwWhile) return ParseWhile();
        if (Current.Kind == TokenKind.KwDo) return ParseDoWhile();
        if (Current.Kind == TokenKind.KwFor) return ParseFor();
        if (Current.Kind == TokenKind.KwForEach) return ParseForEach();
        if (Current.Kind == TokenKind.KwSwitch) return ParseSwitch();
        if (Current.Kind == TokenKind.KwReturn) return ParseReturn();
        if (Current.Kind == TokenKind.KwBreak)
        {
            var tok = Advance();
            var semi = Expect(TokenKind.Semicolon, "';' after 'break'");
            return new BreakStmt(SourceSpan.Combine(tok.Span, semi.Span));
        }
        if (Current.Kind == TokenKind.KwContinue)
        {
            var tok = Advance();
            var semi = Expect(TokenKind.Semicolon, "';' after 'continue'");
            return new ContinueStmt(SourceSpan.Combine(tok.Span, semi.Span));
        }
        if (Current.Kind == TokenKind.KwAsm) return ParseAsm();

        if (LooksLikeTypeStart())
        {
            var start = Current.Span;
            var type = ParseType(out bool isZp);
            var name = Expect(TokenKind.Identifier, "variable name");
            return FinishVarDecl(type, name, isZp, start);
        }

        var expr = ParseExpression();
        var end = Expect(TokenKind.Semicolon, "';' after expression",
            "Every statement in C128C must end with a semicolon ';'.");
        return new ExprStmt(expr, SourceSpan.Combine(expr.Span, end.Span));
    }

    private IfStmt ParseIf()
    {
        var kw = Advance();
        Expect(TokenKind.LParen, "'(' after 'if'");
        var cond = ParseExpression();
        Expect(TokenKind.RParen, "')' after 'if' condition");
        var thenBranch = ParseStatement();
        Stmt? elseBranch = null;
        if (Match(TokenKind.KwElse))
            elseBranch = ParseStatement();
        return new IfStmt(cond, thenBranch, elseBranch,
            SourceSpan.Combine(kw.Span, (elseBranch ?? thenBranch).Span));
    }

    private WhileStmt ParseWhile()
    {
        var kw = Advance();
        Expect(TokenKind.LParen, "'(' after 'while'");
        var cond = ParseExpression();
        Expect(TokenKind.RParen, "')' after 'while' condition");
        var body = ParseStatement();
        return new WhileStmt(cond, body, SourceSpan.Combine(kw.Span, body.Span));
    }

    private DoWhileStmt ParseDoWhile()
    {
        var kw = Advance();
        var body = ParseStatement();
        Expect(TokenKind.KwWhile, "'while' after 'do' body");
        Expect(TokenKind.LParen, "'('");
        var cond = ParseExpression();
        Expect(TokenKind.RParen, "')'");
        var semi = Expect(TokenKind.Semicolon, "';' after do-while statement");
        return new DoWhileStmt(body, cond, SourceSpan.Combine(kw.Span, semi.Span));
    }

    private ForStmt ParseFor()
    {
        var kw = Advance();
        Expect(TokenKind.LParen, "'(' after 'for'");
        Stmt? init = null;
        if (Current.Kind != TokenKind.Semicolon)
        {
            if (LooksLikeTypeStart())
            {
                var s = Current.Span;
                var t = ParseType(out bool isZp);
                var n = Expect(TokenKind.Identifier, "loop variable name");
                init = FinishVarDecl(t, n, isZp, s);
            }
            else
            {
                var e = ParseExpression();
                var semi = Expect(TokenKind.Semicolon, "';' after for-initializer");
                init = new ExprStmt(e, SourceSpan.Combine(e.Span, semi.Span));
            }
        }
        else
        {
            Advance();
        }

        Expr? cond = null;
        if (Current.Kind != TokenKind.Semicolon)
            cond = ParseExpression();
        Expect(TokenKind.Semicolon, "';' after for-condition");

        Expr? inc = null;
        if (Current.Kind != TokenKind.RParen)
            inc = ParseExpression();
        Expect(TokenKind.RParen, "')' after for-clauses");

        var body = ParseStatement();
        return new ForStmt(init, cond, inc, body, SourceSpan.Combine(kw.Span, body.Span));
    }

    private ForEachStmt ParseForEach()
    {
        var kw = Advance(); // foreach
        Expect(TokenKind.LParen, "'(' after 'foreach'");
        var itemType = ParseType();
        var itemName = Expect(TokenKind.Identifier, "loop element variable name");
        Expect(TokenKind.KwIn, "'in' in foreach statement");
        var collection = ParseExpression();
        Expect(TokenKind.RParen, "')' after foreach collection");
        var body = ParseStatement();
        return new ForEachStmt(itemType, itemName.Text, collection, body, SourceSpan.Combine(kw.Span, body.Span));
    }

    private SwitchStmt ParseSwitch()
    {
        var kw = Advance();
        Expect(TokenKind.LParen, "'(' after 'switch'");
        var expr = ParseExpression();
        Expect(TokenKind.RParen, "')' after switch expression");
        Expect(TokenKind.LBrace, "'{' to start switch body");

        var cases = new List<SwitchCase>();
        while (!IsAtEnd && Current.Kind != TokenKind.RBrace)
        {
            if (Match(TokenKind.KwCase))
            {
                var cStart = Current.Span;
                var val = ParseExpression();
                Expect(TokenKind.Colon, "':' after case value");
                var stmts = new List<Stmt>();
                while (!IsAtEnd && Current.Kind != TokenKind.KwCase && Current.Kind != TokenKind.KwDefault && Current.Kind != TokenKind.RBrace)
                    stmts.Add(ParseStatement());
                cases.Add(new SwitchCase(val, stmts, cStart));
            }
            else if (Match(TokenKind.KwDefault))
            {
                var dStart = Current.Span;
                Expect(TokenKind.Colon, "':' after 'default'");
                var stmts = new List<Stmt>();
                while (!IsAtEnd && Current.Kind != TokenKind.KwCase && Current.Kind != TokenKind.KwDefault && Current.Kind != TokenKind.RBrace)
                    stmts.Add(ParseStatement());
                cases.Add(new SwitchCase(null, stmts, dStart));
            }
            else
            {
                _diagnostics.Error("C128E105", $"Expected 'case' or 'default' inside switch, found '{FormatToken(Current)}'.", Current.Span);
                Advance();
            }
        }
        var close = Expect(TokenKind.RBrace, "'}' to close switch");
        return new SwitchStmt(expr, cases, SourceSpan.Combine(kw.Span, close.Span));
    }

    private ReturnStmt ParseReturn()
    {
        var kw = Advance();
        Expr? val = null;
        if (Current.Kind != TokenKind.Semicolon)
            val = ParseExpression();
        var semi = Expect(TokenKind.Semicolon, "';' after return statement");
        return new ReturnStmt(val, SourceSpan.Combine(kw.Span, semi.Span));
    }

    private AsmStmt ParseAsm()
    {
        var kw = Advance();
        if (Current.Kind == TokenKind.AsmBlockBody)
        {
            var bodyTok = Advance();
            Match(TokenKind.Semicolon); // optional trailing semicolon after asm { ... }
            return new AsmStmt(bodyTok.StringValue ?? "", SourceSpan.Combine(kw.Span, bodyTok.Span));
        }

        var lines = new List<string>();
        Expect(TokenKind.LParen, "'(' or '{' after 'asm'");
        do
        {
            var str = Expect(TokenKind.StringLiteral, "assembly source string literal");
            if (!string.IsNullOrEmpty(str.StringValue))
                lines.Add(str.StringValue!);
        } while (Match(TokenKind.Comma));
        Expect(TokenKind.RParen, "')' after asm arguments");
        var semi = Expect(TokenKind.Semicolon, "';' after asm statement");
        return new AsmStmt(string.Join("\n", lines), SourceSpan.Combine(kw.Span, semi.Span));
    }

    // Expressions (precedence climbing)
    private Expr ParseExpression() => ParseAssignment();

    private Expr ParseAssignment()
    {
        var left = ParseTernary();
        BinaryOp? compound = Current.Kind switch
        {
            TokenKind.Assign => null,
            TokenKind.PlusAssign => BinaryOp.Add,
            TokenKind.MinusAssign => BinaryOp.Sub,
            TokenKind.StarAssign => BinaryOp.Mul,
            TokenKind.SlashAssign => BinaryOp.Div,
            TokenKind.PercentAssign => BinaryOp.Mod,
            TokenKind.AmpAssign => BinaryOp.BitAnd,
            TokenKind.PipeAssign => BinaryOp.BitOr,
            TokenKind.CaretAssign => BinaryOp.BitXor,
            TokenKind.LShiftAssign => BinaryOp.Shl,
            TokenKind.RShiftAssign => BinaryOp.Shr,
            _ => (BinaryOp?)(BinaryOp)(-1)
        };

        if (Current.Kind is TokenKind.Assign or TokenKind.PlusAssign or TokenKind.MinusAssign or TokenKind.StarAssign
            or TokenKind.SlashAssign or TokenKind.PercentAssign or TokenKind.AmpAssign or TokenKind.PipeAssign
            or TokenKind.CaretAssign or TokenKind.LShiftAssign or TokenKind.RShiftAssign)
        {
            Advance();
            var right = ParseAssignment();
            return new AssignExpr(left, compound, right, SourceSpan.Combine(left.Span, right.Span));
        }

        return left;
    }

    private Expr ParseTernary()
    {
        var cond = ParseLogOr();
        if (Match(TokenKind.Question))
        {
            var thenExpr = ParseExpression();
            Expect(TokenKind.Colon, "':' in ternary expression");
            var elseExpr = ParseTernary();
            return new TernaryExpr(cond, thenExpr, elseExpr, SourceSpan.Combine(cond.Span, elseExpr.Span));
        }
        return cond;
    }

    private Expr ParseLogOr()
    {
        var left = ParseLogAnd();
        while (Match(TokenKind.PipePipe))
        {
            var right = ParseLogAnd();
            left = new BinaryExpr(BinaryOp.LogOr, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseLogAnd()
    {
        var left = ParseBitOr();
        while (Match(TokenKind.AmpAmp))
        {
            var right = ParseBitOr();
            left = new BinaryExpr(BinaryOp.LogAnd, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseBitOr()
    {
        var left = ParseBitXor();
        while (Match(TokenKind.Pipe))
        {
            var right = ParseBitXor();
            left = new BinaryExpr(BinaryOp.BitOr, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseBitXor()
    {
        var left = ParseBitAnd();
        while (Match(TokenKind.Caret))
        {
            var right = ParseBitAnd();
            left = new BinaryExpr(BinaryOp.BitXor, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseBitAnd()
    {
        var left = ParseEquality();
        while (Match(TokenKind.Amp))
        {
            var right = ParseEquality();
            left = new BinaryExpr(BinaryOp.BitAnd, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseEquality()
    {
        var left = ParseRelational();
        while (Current.Kind is TokenKind.Equal or TokenKind.NotEqual)
        {
            var op = Advance().Kind == TokenKind.Equal ? BinaryOp.Eq : BinaryOp.Ne;
            var right = ParseRelational();
            left = new BinaryExpr(op, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseRelational()
    {
        var left = ParseShift();
        while (Current.Kind is TokenKind.Less or TokenKind.LessEqual or TokenKind.Greater or TokenKind.GreaterEqual)
        {
            var op = Advance().Kind switch
            {
                TokenKind.Less => BinaryOp.Lt,
                TokenKind.LessEqual => BinaryOp.Le,
                TokenKind.Greater => BinaryOp.Gt,
                _ => BinaryOp.Ge
            };
            var right = ParseShift();
            left = new BinaryExpr(op, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseShift()
    {
        var left = ParseAdditive();
        while (Current.Kind is TokenKind.LShift or TokenKind.RShift or TokenKind.URShift)
        {
            var tok = Advance();
            var op = tok.Kind == TokenKind.LShift ? BinaryOp.Shl : (tok.Kind == TokenKind.URShift ? BinaryOp.UShr : BinaryOp.Shr);
            var right = ParseAdditive();
            left = new BinaryExpr(op, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (Current.Kind is TokenKind.Plus or TokenKind.Minus)
        {
            var op = Advance().Kind == TokenKind.Plus ? BinaryOp.Add : BinaryOp.Sub;
            var right = ParseMultiplicative();
            left = new BinaryExpr(op, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseMultiplicative()
    {
        var left = ParseUnary();
        while (Current.Kind is TokenKind.Star or TokenKind.Slash or TokenKind.Percent)
        {
            var op = Advance().Kind switch
            {
                TokenKind.Star => BinaryOp.Mul,
                TokenKind.Slash => BinaryOp.Div,
                _ => BinaryOp.Mod
            };
            var right = ParseUnary();
            left = new BinaryExpr(op, left, right, SourceSpan.Combine(left.Span, right.Span));
        }
        return left;
    }

    private Expr ParseUnary()
    {
        // C-style cast: (type)expr
        if (Current.Kind == TokenKind.LParen && LooksLikeTypeStart(1))
        {
            var open = Advance();
            var targetType = ParseType();
            Expect(TokenKind.RParen, "')' after cast type");
            var operand = ParseUnary();
            return new CastExpr(targetType, operand, SourceSpan.Combine(open.Span, operand.Span));
        }

        if (Current.Kind == TokenKind.KwSizeOf)
        {
            var kw = Advance();
            Expect(TokenKind.LParen, "'(' after 'sizeof'");
            var targetType = ParseType();
            var close = Expect(TokenKind.RParen, "')' after sizeof type");
            return new SizeOfExpr(targetType, SourceSpan.Combine(kw.Span, close.Span));
        }

        if (Current.Kind is TokenKind.Minus or TokenKind.Plus or TokenKind.Tilde or TokenKind.Bang
            or TokenKind.Star or TokenKind.Amp or TokenKind.PlusPlus or TokenKind.MinusMinus)
        {
            var tok = Advance();
            var operand = ParseUnary();
            if (tok.Kind == TokenKind.Plus) return operand;
            var op = tok.Kind switch
            {
                TokenKind.Minus => UnaryOp.Negate,
                TokenKind.Tilde => UnaryOp.BitNot,
                TokenKind.Bang => UnaryOp.LogNot,
                TokenKind.Star => UnaryOp.Deref,
                TokenKind.Amp => UnaryOp.AddressOf,
                TokenKind.PlusPlus => UnaryOp.PreInc,
                _ => UnaryOp.PreDec
            };
            return new UnaryExpr(op, operand, SourceSpan.Combine(tok.Span, operand.Span));
        }

        return ParsePostfix();
    }

    private Expr ParsePostfix()
    {
        var expr = ParsePrimary();
        while (true)
        {
            if (Match(TokenKind.LBracket))
            {
                var index = ParseExpression();
                var close = Expect(TokenKind.RBracket, "']'");
                expr = new IndexExpr(expr, index, SourceSpan.Combine(expr.Span, close.Span));
            }
            else if (Match(TokenKind.Dot))
            {
                var member = Expect(TokenKind.Identifier, "member name");
                // C#/Java static class method call: `Math.Square(5)`
                if (expr is IdentifierExpr clsId && Match(TokenKind.LParen))
                {
                    var args = new List<Expr>();
                    if (Current.Kind != TokenKind.RParen)
                    {
                        do { args.Add(ParseExpression()); } while (Match(TokenKind.Comma));
                    }
                    var close = Expect(TokenKind.RParen, "')' after argument list");
                    expr = new CallExpr($"{clsId.Name}.{member.Text}", args, SourceSpan.Combine(expr.Span, close.Span));
                }
                else
                {
                    expr = new MemberExpr(expr, member.Text, isPointerArrow: false, SourceSpan.Combine(expr.Span, member.Span));
                }
            }
            else if (Match(TokenKind.Arrow))
            {
                var member = Expect(TokenKind.Identifier, "member name");
                expr = new MemberExpr(expr, member.Text, isPointerArrow: true, SourceSpan.Combine(expr.Span, member.Span));
            }
            else if (Current.Kind is TokenKind.PlusPlus or TokenKind.MinusMinus)
            {
                var tok = Advance();
                var op = tok.Kind == TokenKind.PlusPlus ? UnaryOp.PostInc : UnaryOp.PostDec;
                expr = new UnaryExpr(op, expr, SourceSpan.Combine(expr.Span, tok.Span));
            }
            else
            {
                break;
            }
        }
        return expr;
    }

    private Expr ParsePrimary()
    {
        var tok = Current;
        switch (tok.Kind)
        {
            case TokenKind.IntLiteral:
            case TokenKind.CharLiteral:
                Advance();
                return new IntLiteralExpr(tok.IntValue, tok.Span);

            case TokenKind.KwTrue:
                Advance();
                return new BoolLiteralExpr(true, tok.Span);

            case TokenKind.KwFalse:
                Advance();
                return new BoolLiteralExpr(false, tok.Span);

            case TokenKind.KwNull:
                Advance();
                return new IntLiteralExpr(0, tok.Span);

            case TokenKind.KwNew:
            {
                Advance();
                var elemType = ParseType();
                Expr? sizeExpr = null;
                ArrayInitExpr? initExpr = null;
                if (elemType.IsArray)
                {
                    // `new byte[] { 1, 2, 3 }`
                    elemType = elemType.ElementType!;
                    initExpr = ParseArrayInitializer();
                }
                else
                {
                    Expect(TokenKind.LBracket, "'[' after 'new <type>'");
                    if (Current.Kind != TokenKind.RBracket)
                        sizeExpr = ParseExpression();
                    Expect(TokenKind.RBracket, "']'");
                    if (Current.Kind == TokenKind.LBrace)
                        initExpr = ParseArrayInitializer();
                }
                return new NewArrayExpr(elemType, sizeExpr, initExpr, SourceSpan.Combine(tok.Span, Current.Span));
            }

            case TokenKind.StringLiteral:
                Advance();
                return new StringLiteralExpr(tok.StringValue ?? "", false, tok.Span);

            case TokenKind.ScreenStringLiteral:
                Advance();
                return new StringLiteralExpr(tok.StringValue ?? "", true, tok.Span);

            case TokenKind.Identifier:
                Advance();
                if (Match(TokenKind.LParen))
                {
                    var args = new List<Expr>();
                    if (Current.Kind != TokenKind.RParen)
                    {
                        do { args.Add(ParseExpression()); } while (Match(TokenKind.Comma));
                    }
                    var close = Expect(TokenKind.RParen, "')' after argument list");
                    return new CallExpr(tok.Text, args, SourceSpan.Combine(tok.Span, close.Span));
                }
                return new IdentifierExpr(tok.Text, tok.Span);

            case TokenKind.LParen:
                Advance();
                var inner = ParseExpression();
                Expect(TokenKind.RParen, "')'");
                return inner;

            default:
                _diagnostics.Error("C128E106", $"Expected an expression, but found '{FormatToken(tok)}'.", tok.Span);
                Advance();
                return new IntLiteralExpr(0, tok.Span);
        }
    }

    private void SynchronizeTopLevel()
    {
        while (!IsAtEnd)
        {
            if (Current.Kind == TokenKind.Semicolon || Current.Kind == TokenKind.RBrace)
            {
                Advance();
                return;
            }
            if (LooksLikeTypeStart())
                return;
            Advance();
        }
    }
}
