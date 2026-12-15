using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tedd.Commodore.Assembler;

/// <summary>
/// Multi-pass compiler engine for <see cref="CommodoreAssembler"/>.
/// </summary>
internal sealed class AssemblerEngine : IEvalContext
{
    private sealed class SymbolEntry
    {
        public string Name = "";
        public AsmValue Value;
        public int Bank;
        public bool IsLabel;
        public bool IsConstant;
        public string File = "";
        public int Line;
    }

    private sealed class MacroDef
    {
        public string Name = "";
        public List<string> Params = new();
        public List<Token> Body = new();
    }

    private sealed class FunctionDef
    {
        public string Name = "";
        public List<string> Params = new();
        public List<Token> Body = new();
    }

    private sealed class SegmentBuilder
    {
        public string Name;
        public ushort StartAddress;
        public int Bank;
        public bool IsVirtual;
        public List<byte> Bytes = new();

        public SegmentBuilder(string name, ushort startAddress, int bank, bool isVirtual)
        {
            Name = name;
            StartAddress = startAddress;
            Bank = bank;
            IsVirtual = isVirtual;
        }
    }

    private sealed class PreprocessorDefine
    {
        public string Name = "";
        public List<string>? Params;
        public List<Token> Body = new();
        public bool HasBody;
    }

    private readonly record struct AnonLabelDef(int SiteId, ushort Address);

    private enum OperandShape { None, Accumulator, Immediate, Direct, DirectX, DirectY, IndirectX, IndirectY, Indirect }
    private enum SizeForce { Auto, ZeroPage, Absolute }

    private readonly string _rootSource;
    private readonly AssemblerOptions _options;
    private readonly Dictionary<string, string[]> _sourceLines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Token>> _lexCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeIncludes = new(StringComparer.OrdinalIgnoreCase);

    // Persistent across passes (for forward references & convergence checks)
    private Dictionary<string, SymbolEntry> _prevSymbols = new(StringComparer.Ordinal);
    private Dictionary<string, SymbolEntry> _symbols = new(StringComparer.Ordinal);
    private Dictionary<string, PayloadInfo> _prevPayloads = new(StringComparer.Ordinal);
    private Dictionary<string, PayloadInfo> _payloads = new(StringComparer.Ordinal);
    private List<AnonLabelDef> _prevAnonLabels = new();
    private List<AnonLabelDef> _anonLabels = new();

    // Per-pass state
    private readonly Dictionary<string, MacroDef> _macros = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FunctionDef> _functions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PreprocessorDefine> _defines = new(StringComparer.Ordinal);
    private readonly HashSet<string> _importedOnce = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandingDefines = new(StringComparer.Ordinal);
    private readonly Stack<Dictionary<string, AsmValue>> _varScopes = new();
    private readonly Stack<string> _scopeNames = new();
    private readonly List<SegmentBuilder> _segments = new();
    private readonly List<ListingEntry> _listing = new();
    private readonly List<AssemblerDiagnostic> _diagnostics = new();
    private readonly List<string> _messages = new();
    private readonly List<Action> _deferredAssertions = new();

    private TargetMachine _target;
    private bool _allowIllegal;
    private TextEncoding _encoding;
    private int _physicalPc;
    private int _logicalPc;
    private int _bank;
    private string _currentSegmentName = "CODE";
    private bool _currentSegmentVirtual;
    private string _currentGlobalLabel = "";
    private int _anonSiteCounter;
    private int _uniqueScopeCounter;
    private int _nestingDepth;
    private int _pass;
    private bool _isFinalPass;
    private bool _hadUnresolved;
    private List<byte>? _payloadCaptureBuffer;

    public int CurrentPc => _logicalPc;
    public int CurrentBank => _bank;
    public bool IsFinalPass => _isFinalPass;

    public AssemblerEngine(string source, AssemblerOptions options)
    {
        _rootSource = source;
        _options = options;
        _target = options.Target;
        _allowIllegal = options.AllowIllegalOpcodes;
        _encoding = options.DefaultEncoding;
        CacheSourceLines(options.SourceName, source);
    }

    public AssemblerResult Run()
    {
        var rootTokens = LexCached(_options.SourceName, _rootSource);

        int maxPasses = Math.Max(2, _options.MaxPasses);
        for (_pass = 1; _pass <= maxPasses; _pass++)
        {
            _isFinalPass = false;
            ResetPassState();
            ExecuteTokens(rootTokens, 0, rootTokens.Count - 1);

            bool converged = !_hadUnresolved && _pass >= 2 && SymbolsMatch(_prevSymbols, _symbols) && PayloadsMatch(_prevPayloads, _payloads);
            if (converged)
                break;

            _prevSymbols = new Dictionary<string, SymbolEntry>(_symbols, StringComparer.Ordinal);
            _prevPayloads = new Dictionary<string, PayloadInfo>(_payloads, StringComparer.Ordinal);
            _prevAnonLabels = new List<AnonLabelDef>(_anonLabels);

            if (_pass == maxPasses)
            {
                // Run final pass to report the exact unresolved symbol or error
                break;
            }
        }

        // Final emission pass: emits exact bytes, listing, .print messages, warnings, and validates all references & assertions
        _isFinalPass = true;
        ResetPassState();
        ExecuteTokens(rootTokens, 0, rootTokens.Count - 1);

        foreach (var check in _deferredAssertions)
            check();

        if (_diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new AssemblerException(_diagnostics);

        return BuildResult();
    }

    private void ResetPassState()
    {
        _symbols = new Dictionary<string, SymbolEntry>(StringComparer.Ordinal);
        _payloads = new Dictionary<string, PayloadInfo>(StringComparer.Ordinal);
        _anonLabels = new List<AnonLabelDef>();
        _macros.Clear();
        _functions.Clear();
        _defines.Clear();
        _importedOnce.Clear();
        _expandingDefines.Clear();
        _varScopes.Clear();
        _varScopes.Push(new Dictionary<string, AsmValue>(StringComparer.Ordinal));
        _scopeNames.Clear();
        _segments.Clear();
        _listing.Clear();
        _diagnostics.Clear();
        _messages.Clear();
        _deferredAssertions.Clear();
        _activeIncludes.Clear();

        _target = _options.Target;
        _allowIllegal = _options.AllowIllegalOpcodes;
        _encoding = _options.DefaultEncoding;
        ushort origin = _options.ResolveDefaultOrigin();
        _physicalPc = origin;
        _logicalPc = origin;
        _bank = 0;
        _currentSegmentName = "CODE";
        _currentSegmentVirtual = false;
        _currentGlobalLabel = "";
        _anonSiteCounter = 0;
        _uniqueScopeCounter = 0;
        _nestingDepth = 0;
        _hadUnresolved = false;
        _payloadCaptureBuffer = null;

        _segments.Add(new SegmentBuilder(_currentSegmentName, origin, _bank, false));

        // Seed pre-defined CLI / API defines
        foreach (var kv in _options.Defines)
        {
            _symbols[kv.Key] = new SymbolEntry
            {
                Name = kv.Key,
                Value = AsmValue.FromInt(kv.Value),
                IsConstant = true,
                File = "<define>",
                Line = 0,
            };
        }
        foreach (var kv in _options.StringDefines)
        {
            _symbols[kv.Key] = new SymbolEntry
            {
                Name = kv.Key,
                Value = AsmValue.FromString(kv.Value),
                IsConstant = true,
                File = "<define>",
                Line = 0,
            };
        }

        // Seed external payloads injected from .NET host
        foreach (var kv in _options.ExternalPayloads)
        {
            var copy = (byte[])kv.Value.Clone();
            _payloads[kv.Key] = new PayloadInfo(kv.Key, 0, 0, 0, copy);
        }
    }

    private static bool SymbolsMatch(Dictionary<string, SymbolEntry> a, Dictionary<string, SymbolEntry> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var bv)) return false;
            if (kv.Value.Value.Kind != bv.Value.Kind) return false;
            if (kv.Value.Value.Kind == AsmValueKind.Integer && kv.Value.Value.IntValue != bv.Value.IntValue) return false;
            if (kv.Value.Value.Kind == AsmValueKind.Float && Math.Abs(kv.Value.Value.FloatValue - bv.Value.FloatValue) > 1e-12) return false;
            if (kv.Value.Value.Kind == AsmValueKind.String && kv.Value.Value.StringValue != bv.Value.StringValue) return false;
        }
        return true;
    }

    private static bool PayloadsMatch(Dictionary<string, PayloadInfo> a, Dictionary<string, PayloadInfo> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var bp)) return false;
            if (kv.Value.Length != bp.Length || kv.Value.LogicalAddress != bp.LogicalAddress) return false;
        }
        return true;
    }

    private void CacheSourceLines(string fileName, string source)
    {
        if (!_sourceLines.ContainsKey(fileName))
            _sourceLines[fileName] = source.Replace("\r\n", "\n").Split('\n');
    }

    private string GetSourceLine(string fileName, int line)
    {
        if (_sourceLines.TryGetValue(fileName, out var lines) && line >= 1 && line <= lines.Length)
            return lines[line - 1];
        return "";
    }

    private List<Token> LexCached(string fileName, string source)
    {
        CacheSourceLines(fileName, source);
        if (!_lexCache.TryGetValue(fileName, out var tokens))
        {
            tokens = Lexer.Tokenize(source, fileName);
            _lexCache[fileName] = tokens;
        }
        return tokens;
    }

    // ------------------------------------------------------------------------------------------------
    // IEvalContext implementation
    // ------------------------------------------------------------------------------------------------

    public bool TryResolveSymbol(string name, out AsmValue value)
    {
        // 1. Mutable variables (innermost scope first)
        foreach (var frame in _varScopes)
        {
            if (frame.TryGetValue(name, out value))
                return true;
        }

        // 2. Preprocessor #define (object-like)
        if (_defines.TryGetValue(name, out var ppDef) && ppDef.Params is null)
        {
            if (!ppDef.HasBody)
            {
                value = AsmValue.FromInt(1);
                return true;
            }
            if (_expandingDefines.Add(name))
            {
                try
                {
                    var res = ExpressionEvaluator.Evaluate(ppDef.Body, 0, ppDef.Body.Count - 1, this);
                    if (res.Resolved)
                    {
                        value = res.Value;
                        return true;
                    }
                }
                finally
                {
                    _expandingDefines.Remove(name);
                }
            }
            value = default;
            return false;
        }

        // 3. Symbols in current scope chain (innermost -> outer -> global)
        if (_scopeNames.Count > 0)
        {
            var scopes = _scopeNames.ToArray(); // top-first
            for (int depth = scopes.Length; depth >= 1; depth--)
            {
                string prefix = BuildScopePrefix(scopes, depth);
                string qualified = prefix + "." + name;
                if (TryLookupSymbol(qualified, out value))
                    return true;
            }
        }

        // 3. Global symbol
        if (TryLookupSymbol(name, out value))
            return true;

        value = default;
        return false;
    }

    public bool TryResolveLocalLabel(string localName, out AsmValue value)
    {
        string qualified = QualifyLocalLabel(localName);
        return TryLookupSymbol(qualified, out value);
    }

    public bool TryResolveMember(string scopePath, string member, out AsmValue value)
    {
        string direct = scopePath + "." + member;
        if (TryLookupSymbol(direct, out value))
            return true;

        if (_scopeNames.Count > 0)
        {
            var scopes = _scopeNames.ToArray();
            for (int depth = scopes.Length; depth >= 1; depth--)
            {
                string qualified = BuildScopePrefix(scopes, depth) + "." + direct;
                if (TryLookupSymbol(qualified, out value))
                    return true;
            }
        }

        value = default;
        return false;
    }

    public bool TryResolveAnonymousLabel(string marker, int tokenIndex, out AsmValue value)
    {
        bool kickStyle = marker.StartsWith("!", StringComparison.Ordinal);
        string dirs = kickStyle ? marker.Substring(1) : marker;
        bool forward = dirs[0] == '+';
        int steps = dirs.Length;

        if (!forward)
        {
            // Backward: look in _anonLabels emitted so far in THIS pass
            if (_anonLabels.Count >= steps)
            {
                value = AsmValue.FromInt(_anonLabels[_anonLabels.Count - steps].Address);
                return true;
            }
            value = default;
            return false;
        }
        else
        {
            // Forward: find the Nth anonymous label whose SiteId > current _anonSiteCounter in _prevAnonLabels
            int count = 0;
            foreach (var def in _prevAnonLabels)
            {
                if (def.SiteId > _anonSiteCounter)
                {
                    count++;
                    if (count == steps)
                    {
                        value = AsmValue.FromInt(def.Address);
                        return true;
                    }
                }
            }
            value = default;
            return false;
        }
    }

    public bool IsSymbolDefined(string name)
    {
        if (_defines.ContainsKey(name)) return true;
        if (TryResolveSymbol(name, out _)) return true;
        if (_payloads.ContainsKey(name) || _prevPayloads.ContainsKey(name)) return true;
        if (_macros.ContainsKey(name) || _functions.ContainsKey(name)) return true;
        return false;
    }

    public bool TryGetPayload(string name, out PayloadInfo payload)
    {
        if (_payloads.TryGetValue(name, out payload!)) return true;
        if (_prevPayloads.TryGetValue(name, out payload!)) return true;
        payload = null!;
        return false;
    }

    public bool TryCallUserFunction(string name, List<AsmValue> args, Token callToken, out AsmValue result, out string? unresolvedSymbol)
    {
        result = default;
        unresolvedSymbol = null;

        // Function-like #define macro in expression position: #define ADD(a, b) ((a) + (b))
        if (_defines.TryGetValue(name, out var ppDef) && ppDef.Params is not null)
        {
            if (args.Count != ppDef.Params.Count)
                throw new AssemblerException(callToken.File, callToken.Line, callToken.Column,
                    $"Macro '{name}' expects {ppDef.Params.Count} argument(s), got {args.Count}.");
            if (++_nestingDepth > _options.MaxNestingDepth)
                throw new AssemblerException(callToken.File, callToken.Line, callToken.Column, $"Maximum macro recursion depth ({_options.MaxNestingDepth}) exceeded.");

            var ppFrame = new Dictionary<string, AsmValue>(StringComparer.Ordinal);
            for (int i = 0; i < ppDef.Params.Count; i++)
                ppFrame[ppDef.Params[i]] = args[i];

            _varScopes.Push(ppFrame);
            try
            {
                if (!ppDef.HasBody)
                {
                    result = AsmValue.FromInt(0);
                    return true;
                }
                var eval = ExpressionEvaluator.Evaluate(ppDef.Body, 0, ppDef.Body.Count - 1, this);
                if (!eval.Resolved)
                {
                    unresolvedSymbol = eval.UnresolvedSymbol;
                    return true;
                }
                result = eval.Value;
                return true;
            }
            finally
            {
                _varScopes.Pop();
                _nestingDepth--;
            }
        }

        if (!_functions.TryGetValue(name, out var fn))
            return false;

        if (args.Count != fn.Params.Count)
            throw new AssemblerException(callToken.File, callToken.Line, callToken.Column,
                $"Function '{name}' expects {fn.Params.Count} argument(s), got {args.Count}.");

        if (++_nestingDepth > _options.MaxNestingDepth)
            throw new AssemblerException(callToken.File, callToken.Line, callToken.Column, $"Maximum function recursion depth ({_options.MaxNestingDepth}) exceeded.");

        var frame = new Dictionary<string, AsmValue>(StringComparer.Ordinal);
        for (int i = 0; i < fn.Params.Count; i++)
            frame[fn.Params[i]] = args[i];

        _varScopes.Push(frame);
        try
        {
            var fnResult = ExecuteFunctionBody(fn.Body, out unresolvedSymbol);
            result = fnResult;
            return true;
        }
        finally
        {
            _varScopes.Pop();
            _nestingDepth--;
        }
    }

    private bool TryLookupSymbol(string qualifiedName, out AsmValue value)
    {
        if (_symbols.TryGetValue(qualifiedName, out var entry))
        {
            value = entry.Value;
            return true;
        }
        if (_prevSymbols.TryGetValue(qualifiedName, out var prev))
        {
            value = prev.Value;
            return true;
        }
        value = default;
        return false;
    }

    private string QualifyName(string name)
    {
        if (_scopeNames.Count == 0) return name;
        var scopes = _scopeNames.ToArray();
        return BuildScopePrefix(scopes, scopes.Length) + "." + name;
    }

    private string QualifyLocalLabel(string localName)
    {
        string prefix = string.IsNullOrEmpty(_currentGlobalLabel) ? "__root" : _currentGlobalLabel;
        return prefix + localName;
    }

    private static string BuildScopePrefix(string[] topFirstScopes, int depth)
    {
        // topFirstScopes[Length-1] is outermost; take 'depth' outermost scopes
        var sb = new StringBuilder();
        int start = topFirstScopes.Length - 1;
        for (int i = 0; i < depth; i++)
        {
            if (i > 0) sb.Append('.');
            sb.Append(topFirstScopes[start - i]);
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------------------------------------
    // Block & Statement Execution
    // ------------------------------------------------------------------------------------------------

    private void ExecuteTokens(IReadOnlyList<Token> tokens, int start, int end)
    {
        int i = start;
        while (i < end)
        {
            if (tokens[i].Kind is TokenKind.NewLine or TokenKind.EndOfFile)
            {
                i++;
                continue;
            }

            // Anonymous brace block: { ... }
            if (tokens[i].IsSymbol("{"))
            {
                int close = FindMatchingBrace(tokens, i, end);
                PushUniqueScope();
                try { ExecuteTokens(tokens, i + 1, close); }
                finally { PopScope(); }
                i = close + 1;
                continue;
            }

            // Anonymous label definitions at statement start: !: or + or -
            if (IsAnonymousLabelDefinition(tokens, i, end, out int afterAnon))
            {
                _anonSiteCounter++;
                _anonLabels.Add(new AnonLabelDef(_anonSiteCounter, (ushort)(_logicalPc & 0xFFFF)));
                i = afterAnon;
                continue;
            }

            // Local label definition: .loop: or @loop:
            if (tokens[i].Kind == TokenKind.LocalLabel && i + 1 < end && tokens[i + 1].IsSymbol(":"))
            {
                DefineLocalLabel(tokens[i]);
                i += 2;
                continue;
            }

            // Global label definition: label:
            if (tokens[i].Kind == TokenKind.Identifier && i + 1 < end && tokens[i + 1].IsSymbol(":"))
            {
                DefineLabel(tokens[i]);
                i += 2;
                continue;
            }

            // Directives that own multi-line blocks
            if (tokens[i].Kind == TokenKind.Directive)
            {
                string dir = tokens[i].Text;
                if (IsBlockDirective(dir))
                {
                    i = ExecuteBlockDirective(tokens, i, end);
                    continue;
                }
            }

            // Single-line statement up to NewLine or '}'
            int lineEnd = FindStatementEnd(tokens, i, end);
            ExecuteSingleStatement(tokens, i, lineEnd);
            i = lineEnd;
            if (i < end && tokens[i].Kind == TokenKind.NewLine) i++;
        }
    }

    private static bool IsBlockDirective(string dir) => dir is
        ".if" or ".ifdef" or ".ifndef" or ".for" or ".while" or ".rept" or ".repeat"
        or ".macro" or ".function" or ".scope" or ".namespace" or ".struct" or ".enum"
        or ".payload" or ".pseudopc" or ".relocate" or ".define";

    private static bool IsAnonymousLabelDefinition(IReadOnlyList<Token> tokens, int pos, int end, out int nextPos)
    {
        nextPos = pos;
        var t = tokens[pos];
        // KickAssembler "!:"
        if (t.IsSymbol("!") && pos + 1 < end && tokens[pos + 1].IsSymbol(":"))
        {
            nextPos = pos + 2;
            return true;
        }
        // Standalone "+" or "-" or "++" or "--" followed by ":" or NewLine
        if (t.IsSymbol("+") || t.IsSymbol("-") || t.IsSymbol("++") || t.IsSymbol("--"))
        {
            int scan = pos;
            char ch = t.Text[0];
            while (scan < end && tokens[scan].Kind == TokenKind.Symbol && (tokens[scan].Text == ch.ToString() || tokens[scan].Text == new string(ch, 2)))
                scan++;
            if (scan < end && tokens[scan].IsSymbol(":"))
            {
                nextPos = scan + 1;
                return true;
            }
            if (scan == end || tokens[scan].Kind == TokenKind.NewLine)
            {
                nextPos = scan;
                return true;
            }
        }
        return false;
    }

    private static int FindStatementEnd(IReadOnlyList<Token> tokens, int start, int end)
    {
        int i = start;
        while (i < end && tokens[i].Kind != TokenKind.NewLine && !tokens[i].IsSymbol("}"))
            i++;
        return i;
    }

    private static int FindMatchingBrace(IReadOnlyList<Token> tokens, int openBrace, int end)
    {
        int depth = 0;
        for (int i = openBrace; i < end; i++)
        {
            if (tokens[i].IsSymbol("{")) depth++;
            else if (tokens[i].IsSymbol("}") && --depth == 0) return i;
        }
        var t = tokens[openBrace];
        throw new AssemblerException(t.File, t.Line, t.Column, "Missing closing '}'.");
    }

    private static int FindMatchingParen(IReadOnlyList<Token> tokens, int openParen, int end)
    {
        int depth = 0;
        for (int i = openParen; i < end; i++)
        {
            if (tokens[i].IsSymbol("(")) depth++;
            else if (tokens[i].IsSymbol(")") && --depth == 0) return i;
        }
        var t = tokens[openParen];
        throw new AssemblerException(t.File, t.Line, t.Column, "Missing closing ')'.");
    }

    private static int FindTopLevelComma(IReadOnlyList<Token> tokens, int start, int end)
    {
        int depth = 0;
        for (int i = start; i < end; i++)
        {
            var t = tokens[i];
            if (t.IsSymbol("(") || t.IsSymbol("[")) depth++;
            else if (t.IsSymbol(")") || t.IsSymbol("]")) depth--;
            else if (depth == 0 && t.IsSymbol(",")) return i;
        }
        return -1;
    }

    // Finds either a `{ ... }` block or a keyword-terminated block (e.g. `.endfor`, `.endmacro`, etc.)
    private static (int BodyStart, int BodyEnd, int AfterBlock) ExtractBlock(
        IReadOnlyList<Token> tokens, int pos, int end, string openDir, params string[] endDirectives)
    {
        int p = pos;
        while (p < end && tokens[p].Kind == TokenKind.NewLine) p++;

        if (p < end && tokens[p].IsSymbol("{"))
        {
            int close = FindMatchingBrace(tokens, p, end);
            return (p + 1, close, close + 1);
        }

        // Keyword-terminated block
        int bodyStart = p;
        int depth = 1;
        while (p < end)
        {
            if (tokens[p].Kind == TokenKind.Directive)
            {
                if (tokens[p].Text.Equals(openDir, StringComparison.OrdinalIgnoreCase))
                {
                    // Check if the nested directive uses braces on its header line; if not, increment depth
                    int lineEnd = FindStatementEnd(tokens, p, end);
                    bool hasBrace = false;
                    for (int k = p; k < lineEnd; k++)
                        if (tokens[k].IsSymbol("{")) { hasBrace = true; break; }
                    if (!hasBrace) depth++;
                }
                else if (endDirectives.Any(e => tokens[p].Text.Equals(e, StringComparison.OrdinalIgnoreCase)))
                {
                    depth--;
                    if (depth == 0)
                        return (bodyStart, p, p + 1);
                }
            }
            p++;
        }

        var origin = tokens[Math.Min(pos, end - 1)];
        throw new AssemblerException(origin.File, origin.Line, origin.Column, $"Missing '{endDirectives[0]}' or '{{ ... }}' for '{openDir}'.");
    }

    // ------------------------------------------------------------------------------------------------
    // Block Directives: .if, .for, .while, .rept, .macro, .function, .scope, .struct, .enum, .payload, .pseudopc
    // ------------------------------------------------------------------------------------------------

    private int ExecuteBlockDirective(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        switch (dirTok.Text)
        {
            case ".if":
            case ".ifdef":
            case ".ifndef":
                return ExecuteIf(tokens, pos, end);

            case ".for":
                return ExecuteFor(tokens, pos, end);

            case ".while":
                return ExecuteWhile(tokens, pos, end);

            case ".rept":
            case ".repeat":
                return ExecuteRept(tokens, pos, end);

            case ".macro":
                return DefineMacro(tokens, pos, end);

            case ".function":
                return DefineFunction(tokens, pos, end);

            case ".scope":
            case ".namespace":
                return ExecuteScope(tokens, pos, end);

            case ".struct":
                return ExecuteStruct(tokens, pos, end);

            case ".enum":
                return ExecuteEnum(tokens, pos, end);

            case ".payload":
                return ExecutePayload(tokens, pos, end);

            case ".pseudopc":
            case ".relocate":
                return ExecutePseudopc(tokens, pos, end);

            case ".define":
                return ExecuteDefine(tokens, pos, end);

            default:
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Unhandled block directive '{dirTok.Text}'.");
        }
    }

    private int ExecuteIf(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;

        bool EvaluateCondition(string kind, int condStart, int condEnd)
        {
            if (kind is ".ifdef" or ".ifndef")
            {
                if (condStart >= condEnd || tokens[condStart].Kind is not (TokenKind.Identifier or TokenKind.LocalLabel))
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"{kind} expects a symbol name.");
                bool def = IsSymbolDefined(tokens[condStart].Text);
                return kind == ".ifdef" ? def : !def;
            }
            var res = EvaluateExprRequired(tokens, condStart, condEnd, allowUnresolvedEarly: true);
            return res.Resolved && res.Value.AsBool();
        }

        // Find end of condition (either '{' or NewLine)
        int condEnd = p;
        while (condEnd < end && tokens[condEnd].Kind != TokenKind.NewLine && !tokens[condEnd].IsSymbol("{"))
            condEnd++;

        bool usesBraces = condEnd < end && tokens[condEnd].IsSymbol("{");
        if (!usesBraces)
        {
            int nextNonNl = condEnd;
            while (nextNonNl < end && tokens[nextNonNl].Kind == TokenKind.NewLine) nextNonNl++;
            if (nextNonNl < end && tokens[nextNonNl].IsSymbol("{"))
            {
                usesBraces = true;
            }
        }

        if (usesBraces)
        {
            bool taken = false;
            string curKind = dirTok.Text;
            int curCondStart = p;
            int curCondEnd = condEnd;
            int curPos = condEnd;

            while (true)
            {
                while (curPos < end && tokens[curPos].Kind == TokenKind.NewLine) curPos++;
                if (curPos >= end || !tokens[curPos].IsSymbol("{"))
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected '{' in .if block.");
                int close = FindMatchingBrace(tokens, curPos, end);

                if (!taken && (curKind == ".else" || EvaluateCondition(curKind, curCondStart, curCondEnd)))
                {
                    taken = true;
                    ExecuteTokens(tokens, curPos + 1, close);
                }

                curPos = close + 1;
                int look = curPos;
                while (look < end && tokens[look].Kind == TokenKind.NewLine) look++;
                if (look < end && tokens[look].IsDirective(".else"))
                {
                    look++;
                    if (look < end && (tokens[look].IsKeyword("if") || tokens[look].IsDirective(".if")))
                    {
                        curKind = ".if";
                        curCondStart = look + 1;
                        curCondEnd = curCondStart;
                        while (curCondEnd < end && tokens[curCondEnd].Kind != TokenKind.NewLine && !tokens[curCondEnd].IsSymbol("{"))
                            curCondEnd++;
                        curPos = curCondEnd;
                        continue;
                    }
                    curKind = ".else";
                    curPos = look;
                    continue;
                }
                if (look < end && (tokens[look].IsDirective(".elif") || tokens[look].IsDirective(".elseif")))
                {
                    curKind = ".if";
                    curCondStart = look + 1;
                    curCondEnd = curCondStart;
                    while (curCondEnd < end && tokens[curCondEnd].Kind != TokenKind.NewLine && !tokens[curCondEnd].IsSymbol("{"))
                        curCondEnd++;
                    curPos = curCondEnd;
                    continue;
                }
                return curPos;
            }
        }
        else
        {
            // Keyword-delimited .if ... .elif ... .else ... .endif
            var branches = new List<(string Kind, int CondStart, int CondEnd, int BodyStart, int BodyEnd)>();
            string curKind = dirTok.Text;
            int curCondStart = p;
            int curCondEnd = condEnd;
            int curBodyStart = condEnd < end && tokens[condEnd].Kind == TokenKind.NewLine ? condEnd + 1 : condEnd;

            int scan = curBodyStart;
            int depth = 1;
            while (scan < end)
            {
                if (tokens[scan].Kind == TokenKind.Directive)
                {
                    string d = tokens[scan].Text;
                    if (d is ".if" or ".ifdef" or ".ifndef")
                    {
                        int le = FindStatementEnd(tokens, scan, end);
                        bool hasBrace = false;
                        for (int k = scan; k < le; k++) if (tokens[k].IsSymbol("{")) { hasBrace = true; break; }
                        if (!hasBrace) depth++;
                    }
                    else if (d == ".endif")
                    {
                        depth--;
                        if (depth == 0)
                        {
                            branches.Add((curKind, curCondStart, curCondEnd, curBodyStart, scan));
                            scan++;
                            break;
                        }
                    }
                    else if (depth == 1 && d is ".elif" or ".elseif" or ".else")
                    {
                        branches.Add((curKind, curCondStart, curCondEnd, curBodyStart, scan));
                        curKind = d == ".else" ? ".else" : ".if";
                        curCondStart = scan + 1;
                        curCondEnd = FindStatementEnd(tokens, scan + 1, end);
                        curBodyStart = curCondEnd < end && tokens[curCondEnd].Kind == TokenKind.NewLine ? curCondEnd + 1 : curCondEnd;
                        scan = curBodyStart;
                        continue;
                    }
                }
                scan++;
            }

            if (depth != 0)
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Missing '.endif' for '.if'.");

            foreach (var b in branches)
            {
                if (b.Kind == ".else" || EvaluateCondition(b.Kind, b.CondStart, b.CondEnd))
                {
                    ExecuteTokens(tokens, b.BodyStart, b.BodyEnd);
                    break;
                }
            }
            return scan;
        }
    }

    private int ExecuteFor(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;

        // Style 1: .for (var i = 0; i < 10; i++) { ... } or .for (i = 0; i < 10; i += 1) { ... }
        if (p < end && tokens[p].IsSymbol("("))
        {
            int close = FindMatchingParen(tokens, p, end);
            // Parse init; cond; step inside parens — wait: ';' is comment in lexer, so support ',' OR C-style?
            // Wait! In our lexer ';' starts a comment! Let's support ',' as separator inside .for (var i = 0, i < 10, i++)
            // OR .for i = 0 to 10 [step 1] { ... }!
            return ExecuteParenFor(tokens, p + 1, close, close + 1, end, dirTok);
        }

        // Style 2: .for i = start to finish [step s] { ... } / .endfor
        if (p < end && tokens[p].IsKeyword("var")) p++;
        if (p >= end || tokens[p].Kind != TokenKind.Identifier)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected loop variable name after '.for'.");
        string varName = tokens[p++].Text;
        if (p >= end || !tokens[p].IsSymbol("="))
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected '=' in '.for' header.");
        p++;

        int toIdx = -1;
        int stepIdx = -1;
        int headerEnd = p;
        while (headerEnd < end && tokens[headerEnd].Kind != TokenKind.NewLine && !tokens[headerEnd].IsSymbol("{"))
        {
            if (tokens[headerEnd].IsKeyword("to") && toIdx < 0) toIdx = headerEnd;
            else if (tokens[headerEnd].IsKeyword("step") && stepIdx < 0) stepIdx = headerEnd;
            headerEnd++;
        }

        if (toIdx < 0)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected 'to' in '.for' loop (e.g. .for i = 0 to 15 { ... }).");

        var startVal = EvaluateExprRequired(tokens, p, toIdx).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
        var endVal = EvaluateExprRequired(tokens, toIdx + 1, stepIdx >= 0 ? stepIdx : headerEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
        long stepVal = stepIdx >= 0
            ? EvaluateExprRequired(tokens, stepIdx + 1, headerEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column)
            : (startVal <= endVal ? 1 : -1);

        if (stepVal == 0)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "'.for' step cannot be 0.");

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, headerEnd, end, ".for", ".endfor");

        var loopFrame = new Dictionary<string, AsmValue>(StringComparer.Ordinal);
        _varScopes.Push(loopFrame);
        try
        {
            int iterations = 0;
            for (long cur = startVal; stepVal > 0 ? cur <= endVal : cur >= endVal; cur += stepVal)
            {
                if (++iterations > _options.MaxLoopIterations)
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Loop exceeded maximum iterations ({_options.MaxLoopIterations}).");
                loopFrame[varName] = AsmValue.FromInt(cur);
                PushUniqueScope();
                try { ExecuteTokens(tokens, bodyStart, bodyEnd); }
                finally { PopScope(); }
            }
        }
        finally
        {
            _varScopes.Pop();
        }
        return afterBlock;
    }

    private int ExecuteParenFor(IReadOnlyList<Token> tokens, int innerStart, int innerEnd, int afterParen, int end, Token dirTok)
    {
        // Split by top-level commas: .for (var i = 0, i < 10, i++)
        var parts = new List<(int Start, int End)>();
        int s = innerStart;
        while (s < innerEnd)
        {
            int c = FindTopLevelComma(tokens, s, innerEnd);
            int pe = c < 0 ? innerEnd : c;
            parts.Add((s, pe));
            if (c < 0) break;
            s = c + 1;
        }
        if (parts.Count != 3)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected 3 clauses in '.for (init, cond, step)'.");

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, afterParen, end, ".for", ".endfor");

        var loopFrame = new Dictionary<string, AsmValue>(StringComparer.Ordinal);
        _varScopes.Push(loopFrame);
        try
        {
            // Init
            int initStart = parts[0].Start;
            if (initStart < parts[0].End && (tokens[initStart].IsKeyword("var") || tokens[initStart].IsDirective(".var")))
                initStart++;
            ExecuteVarAssignment(tokens, initStart, parts[0].End, declareInCurrentFrame: true);

            int iterations = 0;
            while (true)
            {
                var cond = EvaluateExprRequired(tokens, parts[1].Start, parts[1].End);
                if (!cond.Value.AsBool()) break;
                if (++iterations > _options.MaxLoopIterations)
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Loop exceeded maximum iterations ({_options.MaxLoopIterations}).");

                PushUniqueScope();
                try { ExecuteTokens(tokens, bodyStart, bodyEnd); }
                finally { PopScope(); }

                // Step
                ExecuteVarAssignment(tokens, parts[2].Start, parts[2].End, declareInCurrentFrame: false);
            }
        }
        finally
        {
            _varScopes.Pop();
        }
        return afterBlock;
    }

    private int ExecuteWhile(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int condStart = pos + 1;
        int condEnd = condStart;
        while (condEnd < end && tokens[condEnd].Kind != TokenKind.NewLine && !tokens[condEnd].IsSymbol("{"))
            condEnd++;

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, condEnd, end, ".while", ".endwhile");

        int iterations = 0;
        while (EvaluateExprRequired(tokens, condStart, condEnd).Value.AsBool())
        {
            if (++iterations > _options.MaxLoopIterations)
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"'.while' loop exceeded maximum iterations ({_options.MaxLoopIterations}).");
            PushUniqueScope();
            try { ExecuteTokens(tokens, bodyStart, bodyEnd); }
            finally { PopScope(); }
        }
        return afterBlock;
    }

    private int ExecuteRept(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int exprStart = pos + 1;
        int exprEnd = exprStart;
        while (exprEnd < end && tokens[exprEnd].Kind != TokenKind.NewLine && !tokens[exprEnd].IsSymbol("{"))
            exprEnd++;

        // Optional loop variable: .rept 8, i { ... }
        string? varName = null;
        int comma = FindTopLevelComma(tokens, exprStart, exprEnd);
        int countEnd = exprEnd;
        if (comma >= 0)
        {
            countEnd = comma;
            if (comma + 1 < exprEnd && tokens[comma + 1].Kind == TokenKind.Identifier)
                varName = tokens[comma + 1].Text;
        }

        long count = EvaluateExprRequired(tokens, exprStart, countEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
        if (count < 0 || count > _options.MaxLoopIterations)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Repeat count {count} is out of range.");

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, exprEnd, end, dirTok.Text, ".endrep", ".endrepeat");

        var loopFrame = new Dictionary<string, AsmValue>(StringComparer.Ordinal);
        _varScopes.Push(loopFrame);
        try
        {
            for (long i = 0; i < count; i++)
            {
                loopFrame[varName ?? "i"] = AsmValue.FromInt(i);
                PushUniqueScope();
                try { ExecuteTokens(tokens, bodyStart, bodyEnd); }
                finally { PopScope(); }
            }
        }
        finally
        {
            _varScopes.Pop();
        }
        return afterBlock;
    }

    private int DefineMacro(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;
        if (p >= end || tokens[p].Kind != TokenKind.Identifier)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected macro name after '.macro'.");
        string name = tokens[p++].Text;

        var paramList = new List<string>();
        if (p < end && tokens[p].IsSymbol("("))
        {
            int close = FindMatchingParen(tokens, p, end);
            int q = p + 1;
            while (q < close)
            {
                if (tokens[q].Kind != TokenKind.Identifier)
                    throw new AssemblerException(tokens[q].File, tokens[q].Line, tokens[q].Column, $"Expected parameter name in macro '{name}'.");
                paramList.Add(tokens[q++].Text);
                if (q < close && tokens[q].IsSymbol(",")) q++;
            }
            p = close + 1;
        }
        else
        {
            // Space/comma-separated parameter list until NewLine or '{'
            while (p < end && tokens[p].Kind != TokenKind.NewLine && !tokens[p].IsSymbol("{"))
            {
                if (tokens[p].Kind == TokenKind.Identifier)
                    paramList.Add(tokens[p].Text);
                p++;
            }
        }

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, p, end, ".macro", ".endmacro");
        var body = new List<Token>(bodyEnd - bodyStart + 1);
        for (int k = bodyStart; k < bodyEnd; k++) body.Add(tokens[k]);
        body.Add(new Token(TokenKind.EndOfFile, "", 0, 0, dirTok.File, dirTok.Line, dirTok.Column));

        _macros[name] = new MacroDef { Name = name, Params = paramList, Body = body };
        return afterBlock;
    }

    private int DefineFunction(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;
        if (p >= end || tokens[p].Kind != TokenKind.Identifier)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected function name after '.function'.");
        string name = tokens[p++].Text;

        var paramList = new List<string>();
        if (p < end && tokens[p].IsSymbol("("))
        {
            int close = FindMatchingParen(tokens, p, end);
            int q = p + 1;
            while (q < close)
            {
                if (tokens[q].Kind != TokenKind.Identifier)
                    throw new AssemblerException(tokens[q].File, tokens[q].Line, tokens[q].Column, $"Expected parameter name in function '{name}'.");
                paramList.Add(tokens[q++].Text);
                if (q < close && tokens[q].IsSymbol(",")) q++;
            }
            p = close + 1;
        }

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, p, end, ".function", ".endfunction");
        var body = new List<Token>(bodyEnd - bodyStart + 1);
        for (int k = bodyStart; k < bodyEnd; k++) body.Add(tokens[k]);
        body.Add(new Token(TokenKind.EndOfFile, "", 0, 0, dirTok.File, dirTok.Line, dirTok.Column));

        _functions[name] = new FunctionDef { Name = name, Params = paramList, Body = body };
        return afterBlock;
    }

    private AsmValue ExecuteFunctionBody(List<Token> body, out string? unresolved)
    {
        unresolved = null;
        int i = 0;
        int end = body.Count - 1;
        while (i < end)
        {
            if (body[i].Kind is TokenKind.NewLine or TokenKind.EndOfFile) { i++; continue; }

            if (body[i].IsDirective(".return"))
            {
                int le = FindStatementEnd(body, i + 1, end);
                var outcome = ExpressionEvaluator.Evaluate(body, i + 1, le, this);
                if (!outcome.Resolved) { unresolved = outcome.UnresolvedSymbol; return AsmValue.FromInt(0); }
                return outcome.Value;
            }
            if (body[i].IsDirective(".var") || body[i].IsDirective(".eval"))
            {
                int le = FindStatementEnd(body, i + 1, end);
                ExecuteVarAssignment(body, i + 1, le, declareInCurrentFrame: body[i].IsDirective(".var"));
                i = le + 1;
                continue;
            }
            if (body[i].IsDirective(".if"))
            {
                // Simple return-capable .if inside functions
                int p = i + 1;
                int condEnd = p;
                while (condEnd < end && body[condEnd].Kind != TokenKind.NewLine && !body[condEnd].IsSymbol("{")) condEnd++;
                var cond = ExpressionEvaluator.Evaluate(body, p, condEnd, this);
                if (!cond.Resolved) { unresolved = cond.UnresolvedSymbol; return AsmValue.FromInt(0); }
                var (bs, be, after) = ExtractBlock(body, condEnd, end, ".if", ".endif");
                if (cond.Value.AsBool())
                {
                    var sub = new List<Token>(be - bs + 1);
                    for (int k = bs; k < be; k++) sub.Add(body[k]);
                    sub.Add(body[^1]);
                    return ExecuteFunctionBody(sub, out unresolved);
                }
                i = after;
                continue;
            }

            int stmtEnd = FindStatementEnd(body, i, end);
            ExecuteVarAssignment(body, i, stmtEnd, declareInCurrentFrame: false);
            i = stmtEnd + 1;
        }
        return AsmValue.FromInt(0);
    }

    private int ExecuteScope(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;
        string? name = null;
        if (p < end && tokens[p].Kind == TokenKind.Identifier)
            name = tokens[p++].Text;

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, p, end, dirTok.Text, ".endscope", ".endnamespace");

        if (name is not null)
            _scopeNames.Push(name);
        else
            PushUniqueScope();

        string prevGlobal = _currentGlobalLabel;
        _varScopes.Push(new Dictionary<string, AsmValue>(StringComparer.Ordinal));
        try
        {
            ExecuteTokens(tokens, bodyStart, bodyEnd);
        }
        finally
        {
            _varScopes.Pop();
            _currentGlobalLabel = prevGlobal;
            PopScope();
        }
        return afterBlock;
    }

    private int ExecuteStruct(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;
        if (p >= end || tokens[p].Kind != TokenKind.Identifier)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected struct name after '.struct'.");
        string structName = tokens[p++].Text;

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, p, end, ".struct", ".endstruct");

        long offset = 0;
        int i = bodyStart;
        while (i < bodyEnd)
        {
            if (tokens[i].Kind == TokenKind.NewLine) { i++; continue; }
            int lineEnd = FindStatementEnd(tokens, i, bodyEnd);
            if (tokens[i].Kind != TokenKind.Identifier)
                throw new AssemblerException(tokens[i].File, tokens[i].Line, tokens[i].Column, $"Expected field name in struct '{structName}'.");
            string fieldName = tokens[i].Text;
            int q = i + 1;
            if (q < lineEnd && tokens[q].IsSymbol(":")) q++;

            long fieldSize = 1;
            if (q < lineEnd && tokens[q].Kind == TokenKind.Directive)
            {
                string dt = tokens[q++].Text;
                fieldSize = dt switch
                {
                    ".byte" or ".db" or ".sbyte" => q < lineEnd ? EvaluateExprRequired(tokens, q, lineEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column) : 1,
                    ".word" or ".dw" => (q < lineEnd ? EvaluateExprRequired(tokens, q, lineEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column) : 1) * 2,
                    ".dword" or ".dd" => (q < lineEnd ? EvaluateExprRequired(tokens, q, lineEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column) : 1) * 4,
                    ".res" or ".dsb" => EvaluateExprRequired(tokens, q, lineEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column),
                    _ => throw new AssemblerException(tokens[q - 1].File, tokens[q - 1].Line, tokens[q - 1].Column, $"Unsupported field type '{dt}' in struct '{structName}'."),
                };
            }
            else if (q < lineEnd)
            {
                fieldSize = EvaluateExprRequired(tokens, q, lineEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
            }

            SetSymbol(QualifyName($"{structName}.{fieldName}"), AsmValue.FromInt(offset), isLabel: false, isConst: true, tokens[i]);
            offset += fieldSize;
            i = lineEnd + 1;
        }

        SetSymbol(QualifyName($"{structName}.size"), AsmValue.FromInt(offset), isLabel: false, isConst: true, dirTok);
        return afterBlock;
    }

    private int ExecuteEnum(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;
        string? enumName = null;
        if (p < end && tokens[p].Kind == TokenKind.Identifier)
            enumName = tokens[p++].Text;

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, p, end, ".enum", ".endenum");

        long nextValue = 0;
        int i = bodyStart;
        while (i < bodyEnd)
        {
            if (tokens[i].Kind == TokenKind.NewLine || tokens[i].IsSymbol(",")) { i++; continue; }
            if (tokens[i].Kind != TokenKind.Identifier)
                throw new AssemblerException(tokens[i].File, tokens[i].Line, tokens[i].Column, $"Expected enumerator name in '.enum'.");
            var memberTok = tokens[i++];
            if (i < bodyEnd && tokens[i].IsSymbol("="))
            {
                i++;
                int exprEnd = i;
                while (exprEnd < bodyEnd && tokens[exprEnd].Kind != TokenKind.NewLine && !tokens[exprEnd].IsSymbol(","))
                    exprEnd++;
                nextValue = EvaluateExprRequired(tokens, i, exprEnd).Value.AsInt(memberTok.File, memberTok.Line, memberTok.Column);
                i = exprEnd;
            }

            string fullName = enumName is not null ? QualifyName($"{enumName}.{memberTok.Text}") : QualifyName(memberTok.Text);
            SetSymbol(fullName, AsmValue.FromInt(nextValue), isLabel: false, isConst: true, memberTok);
            nextValue++;
        }

        return afterBlock;
    }

    private int ExecutePayload(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;
        bool inline = false;

        if (p < end && tokens[p].IsKeyword("inline"))
        {
            inline = true;
            p++;
        }

        if (p >= end || tokens[p].Kind != TokenKind.Identifier)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected payload name after '.payload'.");
        string name = tokens[p++].Text;

        // Form 1: .payload Name = "file.bin" [, offset [, length]]
        if (p < end && tokens[p].IsSymbol("="))
        {
            int lineEnd = FindStatementEnd(tokens, p + 1, end);
            byte[] data = LoadBinaryDirective(tokens, p + 1, lineEnd, dirTok);
            _payloads[name] = new PayloadInfo(name, (ushort)(_logicalPc & 0xFFFF), (ushort)(_physicalPc & 0xFFFF), _bank, data);
            if (inline)
                EmitBytes(data, dirTok);
            return lineEnd < end && tokens[lineEnd].Kind == TokenKind.NewLine ? lineEnd + 1 : lineEnd;
        }

        // Form 2: .payload Name [at <addr>] [inline] { ... } / .endpayload
        ushort? atAddr = null;
        while (p < end && tokens[p].Kind != TokenKind.NewLine && !tokens[p].IsSymbol("{"))
        {
            if (tokens[p].IsKeyword("inline"))
            {
                inline = true;
                p++;
            }
            else if (tokens[p].IsKeyword("at"))
            {
                p++;
                int exprEnd = p;
                while (exprEnd < end && tokens[exprEnd].Kind != TokenKind.NewLine
                       && !tokens[exprEnd].IsSymbol("{") && !tokens[exprEnd].IsKeyword("inline"))
                    exprEnd++;
                long addrVal = EvaluateExprRequired(tokens, p, exprEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
                if (addrVal < 0 || addrVal > 0xFFFF)
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Payload address ${addrVal:X} is outside $0000-$FFFF.");
                atAddr = (ushort)addrVal;
                p = exprEnd;
            }
            else
            {
                throw new AssemblerException(tokens[p].File, tokens[p].Line, tokens[p].Column, $"Unexpected '{tokens[p]}' in '.payload' header.");
            }
        }

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, p, end, ".payload", ".endpayload");

        int savedPhys = _physicalPc;
        int savedLog = _logicalPc;
        var savedCapture = _payloadCaptureBuffer;
        var capture = new List<byte>();
        _payloadCaptureBuffer = capture;

        ushort logicalStart = atAddr ?? (ushort)(_logicalPc & 0xFFFF);
        ushort physicalStart = (ushort)(_physicalPc & 0xFFFF);
        _logicalPc = logicalStart;

        _scopeNames.Push(name);
        try
        {
            ExecuteTokens(tokens, bodyStart, bodyEnd);
        }
        finally
        {
            PopScope();
            _payloadCaptureBuffer = savedCapture;
            _logicalPc = savedLog;
            _physicalPc = savedPhys;
        }

        var bytes = capture.ToArray();
        _payloads[name] = new PayloadInfo(name, logicalStart, physicalStart, _bank, bytes);

        if (inline)
            EmitBytes(bytes, dirTok);

        return afterBlock;
    }

    private int ExecutePseudopc(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int exprStart = pos + 1;
        int exprEnd = exprStart;
        while (exprEnd < end && tokens[exprEnd].Kind != TokenKind.NewLine && !tokens[exprEnd].IsSymbol("{"))
            exprEnd++;

        long targetPc = EvaluateExprRequired(tokens, exprStart, exprEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
        if (targetPc < 0 || targetPc > 0xFFFF)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Relocation address ${targetPc:X} is outside $0000-$FFFF.");

        var (bodyStart, bodyEnd, afterBlock) = ExtractBlock(tokens, exprEnd, end, dirTok.Text, ".realpc", ".endrelocate");

        int savedLogical = _logicalPc;
        int physStart = _physicalPc;
        _logicalPc = (int)targetPc;
        try
        {
            ExecuteTokens(tokens, bodyStart, bodyEnd);
        }
        finally
        {
            int emitted = _physicalPc - physStart;
            _logicalPc = savedLogical + emitted;
        }
        return afterBlock;
    }

    // ------------------------------------------------------------------------------------------------
    // Single-line Statement Execution
    // ------------------------------------------------------------------------------------------------

    private void ExecuteSingleStatement(IReadOnlyList<Token> tokens, int start, int end)
    {
        if (start >= end) return;

        var first = tokens[start];

        // Origin assignment: * = expr
        if (first.IsSymbol("*"))
        {
            if (start + 1 >= end || !tokens[start + 1].IsSymbol("="))
                throw new AssemblerException(first.File, first.Line, first.Column, "Expected '=' after '*'.");
            SetOrigin(tokens, start + 2, end, first);
            return;
        }

        // Directives
        if (first.Kind == TokenKind.Directive)
        {
            ExecuteLineDirective(tokens, start, end);
            return;
        }

        // KickAssembler-style built-in pseudo calls: BasicUpstart2(addr), BasicUpstart128(addr)
        if (first.Kind == TokenKind.Identifier && start + 1 < end && tokens[start + 1].IsSymbol("("))
        {
            if (first.Text.Equals("BasicUpstart2", StringComparison.OrdinalIgnoreCase))
            {
                int close = FindMatchingParen(tokens, start + 1, end);
                EmitBasicUpstart(tokens, start + 2, close, TargetMachine.C64, first);
                return;
            }
            if (first.Text.Equals("BasicUpstart128", StringComparison.OrdinalIgnoreCase))
            {
                int close = FindMatchingParen(tokens, start + 1, end);
                EmitBasicUpstart(tokens, start + 2, close, TargetMachine.C128, first);
                return;
            }
        }

        // Mutable variable update: name := expr, name += expr, name -= expr, name *= expr, name /= expr, name++, name--
        if (first.Kind == TokenKind.Identifier && start + 1 < end
            && (tokens[start + 1].IsSymbol(":=") || tokens[start + 1].IsSymbol("+=") || tokens[start + 1].IsSymbol("-=")
             || tokens[start + 1].IsSymbol("*=") || tokens[start + 1].IsSymbol("/=")
             || tokens[start + 1].IsSymbol("++") || tokens[start + 1].IsSymbol("--")))
        {
            ExecuteVarAssignment(tokens, start, end, declareInCurrentFrame: false);
            return;
        }

        // Constant assignment: name = expr  OR  name .equ expr
        if (first.Kind == TokenKind.Identifier && start + 1 < end
            && (tokens[start + 1].IsSymbol("=") || tokens[start + 1].IsDirective(".equ")))
        {
            DefineConstant(first, tokens, start + 2, end);
            return;
        }

        // Macro invocation: MacroName(args...) or MacroName arg1, arg2
        if (first.Kind == TokenKind.Identifier && _macros.TryGetValue(first.Text, out var macro))
        {
            InvokeMacro(macro, tokens, start + 1, end, first);
            return;
        }

        // Preprocessor #define statement macro invocation (object-like or function-like)
        if (first.Kind == TokenKind.Identifier && _defines.TryGetValue(first.Text, out var ppDef) && ppDef.HasBody)
        {
            InvokePreprocessorDefine(ppDef, tokens, start + 1, end, first);
            return;
        }

        // Instruction (including mnemonic.z / mnemonic.a)
        if (first.Kind == TokenKind.Identifier && TryParseMnemonic(tokens, start, end, out string mnemonic, out SizeForce force, out int afterMnemonic))
        {
            AssembleInstruction(mnemonic, force, tokens, afterMnemonic, end, first);
            return;
        }

        // Implicit label without colon at start of line followed by instruction/directive/newline
        if (first.Kind == TokenKind.Identifier)
        {
            if (start + 1 == end)
            {
                DefineLabel(first);
                return;
            }
            // Check if next token is a directive, mnemonic, or macro
            var next = tokens[start + 1];
            if (next.Kind == TokenKind.Directive || (next.Kind == TokenKind.Identifier && (_macros.ContainsKey(next.Text) || _defines.ContainsKey(next.Text) || TryParseMnemonic(tokens, start + 1, end, out _, out _, out _))))
            {
                DefineLabel(first);
                ExecuteSingleStatement(tokens, start + 1, end);
                return;
            }
            throw new AssemblerException(first.File, first.Line, first.Column, $"Unknown mnemonic, macro, or directive '{first.Text}'.");
        }

        throw new AssemblerException(first.File, first.Line, first.Column, $"Unexpected '{first}'.");
    }

    private void ExecuteLineDirective(IReadOnlyList<Token> tokens, int start, int end)
    {
        var dirTok = tokens[start];
        int p = start + 1;

        switch (dirTok.Text)
        {
            case ".org":
            case ".pc":
                if (p < end && tokens[p].IsSymbol("=")) p++;
                SetOrigin(tokens, p, end, dirTok);
                return;

            case ".target":
            case ".cpu":
            {
                if (p >= end) throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Expected target name after '{dirTok.Text}'.");
                string t = tokens[p].Text.ToLowerInvariant();
                _target = t switch
                {
                    "c64" or "6510" => TargetMachine.C64,
                    "c128" or "8502" => TargetMachine.C128,
                    "6502" or "6502ill" or "generic" => TargetMachine.Generic6502,
                    _ => throw new AssemblerException(tokens[p].File, tokens[p].Line, tokens[p].Column, $"Unknown target/CPU '{tokens[p].Text}'. Expected c64, c128, 6502, 6510, or 8502."),
                };
                if (t == "6502ill") _allowIllegal = true;
                return;
            }

            case ".illegal":
            {
                if (p >= end) throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected 'on'/'off' or boolean after '.illegal'.");
                string v = tokens[p].Text.ToLowerInvariant();
                _allowIllegal = v is "on" or "true" or "1" || (v is not ("off" or "false" or "0") && EvaluateExprRequired(tokens, p, end).Value.AsBool());
                return;
            }

            case ".bank":
            {
                long b = EvaluateExprRequired(tokens, p, end).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
                if (b < 0 || b > 255)
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Bank {b} is out of range (0..255).");
                _bank = (int)b;
                StartNewSegment(_currentSegmentName, (ushort)(_physicalPc & 0xFFFF), _bank, _currentSegmentVirtual);
                return;
            }

            case ".segment":
            {
                if (p >= end || tokens[p].Kind is not (TokenKind.Identifier or TokenKind.String))
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected segment name after '.segment'.");
                string segName = tokens[p++].Text;
                ushort segAddr = (ushort)(_physicalPc & 0xFFFF);
                int segBank = _bank;
                bool isVirtual = false;

                while (p < end)
                {
                    if (tokens[p].IsSymbol(",")) { p++; continue; }
                    if (tokens[p].Kind == TokenKind.Identifier && p + 1 < end && tokens[p + 1].IsSymbol("="))
                    {
                        string key = tokens[p].Text.ToLowerInvariant();
                        p += 2;
                        int valEnd = FindTopLevelComma(tokens, p, end);
                        if (valEnd < 0) valEnd = end;
                        var val = EvaluateExprRequired(tokens, p, valEnd).Value;
                        switch (key)
                        {
                            case "start" or "origin" or "at":
                                segAddr = (ushort)val.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
                                break;
                            case "bank":
                                segBank = (int)val.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
                                break;
                            case "virtual":
                                isVirtual = val.AsBool();
                                break;
                            default:
                                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Unknown .segment attribute '{key}'.");
                        }
                        p = valEnd;
                    }
                    else
                    {
                        throw new AssemblerException(tokens[p].File, tokens[p].Line, tokens[p].Column, $"Unexpected '{tokens[p]}' in '.segment'.");
                    }
                }

                _currentSegmentName = segName;
                _currentSegmentVirtual = isVirtual;
                _bank = segBank;
                _physicalPc = segAddr;
                _logicalPc = segAddr;
                StartNewSegment(segName, segAddr, segBank, isVirtual);
                return;
            }

            case ".zp":
            case ".bss":
            {
                ushort addr = p < end
                    ? (ushort)EvaluateExprRequired(tokens, p, end).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column)
                    : (ushort)(dirTok.Text == ".zp" ? 0x02 : _physicalPc);
                _currentSegmentName = dirTok.Text == ".zp" ? "ZP" : "BSS";
                _currentSegmentVirtual = true;
                _physicalPc = addr;
                _logicalPc = addr;
                StartNewSegment(_currentSegmentName, addr, _bank, isVirtual: true);
                return;
            }

            case ".const":
            {
                if (p >= end || tokens[p].Kind != TokenKind.Identifier)
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected constant name after '.const'.");
                var nameTok = tokens[p++];
                if (p >= end || !tokens[p].IsSymbol("="))
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected '=' after constant name.");
                DefineConstant(nameTok, tokens, p + 1, end);
                return;
            }

            case ".var":
                ExecuteVarAssignment(tokens, p, end, declareInCurrentFrame: true);
                return;

            case ".eval":
                ExecuteVarAssignment(tokens, p, end, declareInCurrentFrame: false);
                return;

            case ".encoding":
            {
                var val = EvaluateExprRequired(tokens, p, end).Value;
                if (val.Kind != AsmValueKind.String || !CommodoreEncoding.TryParseEncoding(val.StringValue!, out var enc))
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected encoding name: \"ascii\", \"petscii\", \"petscii_upper\", \"screencode\", or \"screencode_upper\".");
                _encoding = enc;
                return;
            }

            case ".byte":
            case ".db":
                EmitByteList(tokens, p, end, dirTok, signed: false, encodingOverride: null, nullTerminated: false);
                return;

            case ".sbyte":
                EmitByteList(tokens, p, end, dirTok, signed: true, encodingOverride: null, nullTerminated: false);
                return;

            case ".text":
            case ".ascii":
                EmitByteList(tokens, p, end, dirTok, signed: false, encodingOverride: dirTok.Text == ".ascii" ? TextEncoding.Ascii : _encoding, nullTerminated: false);
                return;

            case ".asciiz":
                EmitByteList(tokens, p, end, dirTok, signed: false, encodingOverride: TextEncoding.Ascii, nullTerminated: true);
                return;

            case ".petscii":
            case ".pet":
                EmitByteList(tokens, p, end, dirTok, signed: false, encodingOverride: TextEncoding.Petscii, nullTerminated: false);
                return;

            case ".petsciiz":
                EmitByteList(tokens, p, end, dirTok, signed: false, encodingOverride: TextEncoding.Petscii, nullTerminated: true);
                return;

            case ".screencode":
            case ".scr":
                EmitByteList(tokens, p, end, dirTok, signed: false, encodingOverride: TextEncoding.ScreenCode, nullTerminated: false);
                return;

            case ".screencodez":
                EmitByteList(tokens, p, end, dirTok, signed: false, encodingOverride: TextEncoding.ScreenCode, nullTerminated: true);
                return;

            case ".word":
            case ".dw":
                EmitWordList(tokens, p, end, dirTok, bigEndian: false);
                return;

            case ".wordbe":
            case ".dwbe":
                EmitWordList(tokens, p, end, dirTok, bigEndian: true);
                return;

            case ".dword":
            case ".dd":
                EmitDwordList(tokens, p, end, dirTok);
                return;

            case ".lobytes":
                EmitSplitByteList(tokens, p, end, dirTok, high: false);
                return;

            case ".hibytes":
                EmitSplitByteList(tokens, p, end, dirTok, high: true);
                return;

            case ".res":
            case ".dsb":
                EmitReserve(tokens, p, end, dirTok);
                return;

            case ".fill":
                EmitFill(tokens, p, end, dirTok);
                return;

            case ".align":
                EmitAlign(tokens, p, end, dirTok);
                return;

            case ".pad":
                EmitPad(tokens, p, end, dirTok);
                return;

            case ".incbin":
            {
                byte[] data = LoadBinaryDirective(tokens, p, end, dirTok);
                EmitBytes(data, dirTok);
                return;
            }

            case ".emit":
            case ".insert":
                EmitNamedPayload(tokens, p, end, dirTok);
                return;

            case ".include":
            case ".import":
                ExecuteInclude(tokens, p, end, dirTok);
                return;

            case ".basicupstart":
                EmitBasicUpstart(tokens, p, end, _target == TargetMachine.C128 ? TargetMachine.C128 : TargetMachine.C64, dirTok);
                return;

            case ".basicupstart2":
                EmitBasicUpstart(tokens, p, end, TargetMachine.C64, dirTok);
                return;

            case ".basicupstart128":
                EmitBasicUpstart(tokens, p, end, TargetMachine.C128, dirTok);
                return;

            case ".assert":
            {
                int comma = FindTopLevelComma(tokens, p, end);
                int condEnd = comma >= 0 ? comma : end;
                string? msg = null;
                if (comma >= 0)
                {
                    var mv = ExpressionEvaluator.Evaluate(tokens, comma + 1, end, this);
                    if (mv.Resolved) msg = mv.Value.AsDisplayString();
                }
                if (_isFinalPass)
                {
                    var condRes = EvaluateExprRequired(tokens, p, condEnd);
                    if (!condRes.Value.AsBool())
                        _diagnostics.Add(new AssemblerDiagnostic(DiagnosticSeverity.Error, dirTok.File, dirTok.Line, dirTok.Column, msg ?? "Assertion failed."));
                }
                return;
            }

            case ".undef":
            {
                if (p >= end || tokens[p].Kind != TokenKind.Identifier)
                    throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected symbol name after '#undef'.");
                string symName = tokens[p].Text;
                _defines.Remove(symName);
                _symbols.Remove(symName);
                return;
            }

            case ".importonce":
                _importedOnce.Add(dirTok.File);
                return;

            case ".pragma":
                if (p < end && tokens[p].IsKeyword("once"))
                    _importedOnce.Add(dirTok.File);
                return;

            case ".region":
            case ".endregion":
                return;

            case ".error":
            {
                string msg = ExtractDiagnosticMessage(tokens, p, end, "User error.");
                if (_isFinalPass)
                    _diagnostics.Add(new AssemblerDiagnostic(DiagnosticSeverity.Error, dirTok.File, dirTok.Line, dirTok.Column, msg));
                return;
            }

            case ".warn":
            case ".warning":
            {
                string msg = ExtractDiagnosticMessage(tokens, p, end, "User warning.");
                if (_isFinalPass)
                    _diagnostics.Add(new AssemblerDiagnostic(DiagnosticSeverity.Warning, dirTok.File, dirTok.Line, dirTok.Column, msg));
                return;
            }

            case ".print":
            {
                if (_isFinalPass)
                {
                    var parts = SplitTopLevelArgs(tokens, p, end);
                    var sb = new StringBuilder();
                    foreach (var (a, b) in parts)
                    {
                        var val = EvaluateExprRequired(tokens, a, b).Value;
                        sb.Append(val.AsDisplayString());
                    }
                    _messages.Add(sb.ToString());
                }
                return;
            }

            default:
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Unknown directive '{dirTok.Text}'.");
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Symbols, Variables, Macros, Includes
    // ------------------------------------------------------------------------------------------------

    private void DefineLabel(Token tok)
    {
        string qualified = QualifyName(tok.Text);
        _currentGlobalLabel = qualified;
        SetSymbol(qualified, AsmValue.FromInt(_logicalPc), isLabel: true, isConst: false, tok);
    }

    private void DefineLocalLabel(Token tok)
    {
        string qualified = QualifyLocalLabel(tok.Text);
        SetSymbol(qualified, AsmValue.FromInt(_logicalPc), isLabel: true, isConst: false, tok);
    }

    private void DefineConstant(Token nameTok, IReadOnlyList<Token> tokens, int exprStart, int exprEnd)
    {
        var outcome = ExpressionEvaluator.Evaluate(tokens, exprStart, exprEnd, this);
        if (!outcome.Resolved)
        {
            _hadUnresolved = true;
            if (_isFinalPass)
                throw new AssemblerException(nameTok.File, nameTok.Line, nameTok.Column, $"Undefined symbol '{outcome.UnresolvedSymbol}' in constant '{nameTok.Text}'.");
            return;
        }
        SetSymbol(QualifyName(nameTok.Text), outcome.Value, isLabel: false, isConst: true, nameTok);
    }

    private void SetSymbol(string qualifiedName, AsmValue value, bool isLabel, bool isConst, Token tok)
    {
        if (_symbols.ContainsKey(qualifiedName))
            throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Symbol '{qualifiedName}' is already defined.");
        _symbols[qualifiedName] = new SymbolEntry
        {
            Name = qualifiedName,
            Value = value,
            Bank = _bank,
            IsLabel = isLabel,
            IsConstant = isConst,
            File = tok.File,
            Line = tok.Line,
        };
    }

    private void ExecuteVarAssignment(IReadOnlyList<Token> tokens, int start, int end, bool declareInCurrentFrame)
    {
        if (start >= end || tokens[start].Kind != TokenKind.Identifier)
        {
            var t = start < tokens.Count ? tokens[start] : tokens[^1];
            throw new AssemblerException(t.File, t.Line, t.Column, "Expected variable name.");
        }

        var nameTok = tokens[start];
        string name = nameTok.Text;
        int p = start + 1;

        if (p >= end)
            throw new AssemblerException(nameTok.File, nameTok.Line, nameTok.Column, $"Expected assignment operator after '{name}'.");

        var op = tokens[p];
        if (op.IsSymbol("++") || op.IsSymbol("--"))
        {
            if (!TryGetVar(name, out var cur))
                throw new AssemblerException(nameTok.File, nameTok.Line, nameTok.Column, $"Undefined variable '{name}'.");
            long delta = op.IsSymbol("++") ? 1 : -1;
            var updated = cur.Kind == AsmValueKind.Float
                ? AsmValue.FromFloat(cur.FloatValue + delta)
                : AsmValue.FromInt(cur.AsInt(op.File, op.Line, op.Column) + delta);
            AssignVar(name, updated, declareInCurrentFrame);
            return;
        }

        if (op.IsSymbol("=") || op.IsSymbol(":="))
        {
            var val = EvaluateExprRequired(tokens, p + 1, end, allowUnresolvedEarly: true);
            if (!val.Resolved)
            {
                _hadUnresolved = true;
                if (_isFinalPass)
                    throw new AssemblerException(op.File, op.Line, op.Column, $"Undefined symbol '{val.UnresolvedSymbol}'.");
                AssignVar(name, AsmValue.FromInt(0), declareInCurrentFrame);
                return;
            }
            AssignVar(name, val.Value, declareInCurrentFrame);
            return;
        }

        if (op.IsSymbol("+=") || op.IsSymbol("-=") || op.IsSymbol("*=") || op.IsSymbol("/="))
        {
            if (!TryGetVar(name, out var cur))
                throw new AssemblerException(nameTok.File, nameTok.Line, nameTok.Column, $"Undefined variable '{name}'.");
            var rhs = EvaluateExprRequired(tokens, p + 1, end).Value;
            AsmValue next;
            if (op.IsSymbol("+=") && (cur.Kind == AsmValueKind.String || rhs.Kind == AsmValueKind.String))
            {
                next = AsmValue.FromString(cur.AsDisplayString() + rhs.AsDisplayString());
            }
            else if (cur.Kind == AsmValueKind.Float || rhs.Kind == AsmValueKind.Float)
            {
                double l = cur.AsDouble(op.File, op.Line, op.Column);
                double r = rhs.AsDouble(op.File, op.Line, op.Column);
                if (op.IsSymbol("/=") && r == 0.0) throw new AssemblerException(op.File, op.Line, op.Column, "Division by zero.");
                next = AsmValue.FromFloat(op.Text switch
                {
                    "+=" => l + r,
                    "-=" => l - r,
                    "*=" => l * r,
                    "/=" => l / r,
                    _ => l,
                });
            }
            else
            {
                long l = cur.AsInt(op.File, op.Line, op.Column);
                long r = rhs.AsInt(op.File, op.Line, op.Column);
                if (op.IsSymbol("/=") && r == 0) throw new AssemblerException(op.File, op.Line, op.Column, "Division by zero.");
                next = AsmValue.FromInt(op.Text switch
                {
                    "+=" => l + r,
                    "-=" => l - r,
                    "*=" => l * r,
                    "/=" => l / r,
                    _ => l,
                });
            }
            AssignVar(name, next, declareInCurrentFrame: false);
            return;
        }

        throw new AssemblerException(op.File, op.Line, op.Column, $"Unexpected '{op}' in variable assignment.");
    }

    private bool TryGetVar(string name, out AsmValue value)
    {
        foreach (var frame in _varScopes)
        {
            if (frame.TryGetValue(name, out value))
                return true;
        }
        value = default;
        return false;
    }

    private void AssignVar(string name, AsmValue value, bool declareInCurrentFrame)
    {
        if (declareInCurrentFrame)
        {
            _varScopes.Peek()[name] = value;
            return;
        }
        foreach (var frame in _varScopes)
        {
            if (frame.ContainsKey(name))
            {
                frame[name] = value;
                return;
            }
        }
        _varScopes.Peek()[name] = value;
    }

    private void InvokeMacro(MacroDef macro, IReadOnlyList<Token> tokens, int argStart, int argEnd, Token callTok)
    {
        if (++_nestingDepth > _options.MaxNestingDepth)
            throw new AssemblerException(callTok.File, callTok.Line, callTok.Column, $"Maximum macro nesting depth ({_options.MaxNestingDepth}) exceeded.");

        int aStart = argStart;
        int aEnd = argEnd;
        if (aStart < aEnd && tokens[aStart].IsSymbol("("))
        {
            int close = FindMatchingParen(tokens, aStart, aEnd);
            aStart++;
            aEnd = close;
        }

        var argSlices = aStart < aEnd ? SplitTopLevelArgs(tokens, aStart, aEnd) : new List<(int, int)>();
        if (argSlices.Count != macro.Params.Count)
            throw new AssemblerException(callTok.File, callTok.Line, callTok.Column,
                $"Macro '{macro.Name}' expects {macro.Params.Count} argument(s), got {argSlices.Count}.");

        var frame = new Dictionary<string, AsmValue>(StringComparer.Ordinal);
        for (int i = 0; i < macro.Params.Count; i++)
        {
            var outcome = ExpressionEvaluator.Evaluate(tokens, argSlices[i].Item1, argSlices[i].Item2, this);
            if (!outcome.Resolved)
            {
                _hadUnresolved = true;
                if (_isFinalPass)
                    throw new AssemblerException(callTok.File, callTok.Line, callTok.Column, $"Undefined symbol '{outcome.UnresolvedSymbol}' in macro '{macro.Name}' argument.");
                frame[macro.Params[i]] = AsmValue.FromInt(0);
            }
            else
            {
                frame[macro.Params[i]] = outcome.Value;
            }
        }

        PushUniqueScope();
        _varScopes.Push(frame);
        string prevGlobal = _currentGlobalLabel;
        _currentGlobalLabel = QualifyName("__m");
        try
        {
            ExecuteTokens(macro.Body, 0, macro.Body.Count - 1);
        }
        finally
        {
            _currentGlobalLabel = prevGlobal;
            _varScopes.Pop();
            PopScope();
            _nestingDepth--;
        }
    }

    private int ExecuteDefine(IReadOnlyList<Token> tokens, int pos, int end)
    {
        var dirTok = tokens[pos];
        int p = pos + 1;
        if (p >= end || tokens[p].Kind != TokenKind.Identifier)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected macro name after '#define'.");

        var nameTok = tokens[p++];
        string name = nameTok.Text;
        List<string>? paramList = null;

        // C preprocessor rule: '(' immediately adjacent to NAME (no whitespace) starts a function-like macro parameter list
        if (p < end && tokens[p].IsSymbol("(") && tokens[p].Line == nameTok.Line && tokens[p].Column == nameTok.Column + nameTok.Text.Length)
        {
            int close = FindMatchingParen(tokens, p, end);
            paramList = new List<string>();
            int q = p + 1;
            while (q < close)
            {
                if (tokens[q].Kind != TokenKind.Identifier)
                    throw new AssemblerException(tokens[q].File, tokens[q].Line, tokens[q].Column, $"Expected parameter name in '#define {name}'.");
                paramList.Add(tokens[q++].Text);
                if (q < close && tokens[q].IsSymbol(",")) q++;
            }
            p = close + 1;
        }

        // Optional brace-delimited multi-statement body: #define NAME(a, b) { ... }
        if (p < end && tokens[p].IsSymbol("{"))
        {
            int close = FindMatchingBrace(tokens, p, end);
            var body = new List<Token>(close - p);
            for (int k = p + 1; k < close; k++) body.Add(tokens[k]);
            body.Add(new Token(TokenKind.EndOfFile, "", 0, 0, dirTok.File, dirTok.Line, dirTok.Column));
            _defines[name] = new PreprocessorDefine { Name = name, Params = paramList, Body = body, HasBody = body.Count > 1 };
            return close + 1;
        }

        // Single-line (or backslash-continued) body until NewLine
        int lineEnd = FindStatementEnd(tokens, p, end);
        var lineBody = new List<Token>(Math.Max(1, lineEnd - p + 1));
        for (int k = p; k < lineEnd; k++) lineBody.Add(tokens[k]);
        lineBody.Add(new Token(TokenKind.EndOfFile, "", 0, 0, dirTok.File, dirTok.Line, dirTok.Column));
        _defines[name] = new PreprocessorDefine
        {
            Name = name,
            Params = paramList,
            Body = lineBody,
            HasBody = lineEnd > p,
        };
        return lineEnd < end && tokens[lineEnd].Kind == TokenKind.NewLine ? lineEnd + 1 : lineEnd;
    }

    private void InvokePreprocessorDefine(PreprocessorDefine def, IReadOnlyList<Token> tokens, int argStart, int argEnd, Token callTok)
    {
        if (++_nestingDepth > _options.MaxNestingDepth)
            throw new AssemblerException(callTok.File, callTok.Line, callTok.Column, $"Maximum macro nesting depth ({_options.MaxNestingDepth}) exceeded.");

        var frame = new Dictionary<string, AsmValue>(StringComparer.Ordinal);
        if (def.Params is not null)
        {
            int aStart = argStart;
            int aEnd = argEnd;
            if (aStart < aEnd && tokens[aStart].IsSymbol("("))
            {
                int close = FindMatchingParen(tokens, aStart, aEnd);
                aStart++;
                aEnd = close;
            }
            var argSlices = aStart < aEnd ? SplitTopLevelArgs(tokens, aStart, aEnd) : new List<(int, int)>();
            if (argSlices.Count != def.Params.Count)
                throw new AssemblerException(callTok.File, callTok.Line, callTok.Column,
                    $"Macro '{def.Name}' expects {def.Params.Count} argument(s), got {argSlices.Count}.");

            for (int i = 0; i < def.Params.Count; i++)
            {
                var outcome = ExpressionEvaluator.Evaluate(tokens, argSlices[i].Item1, argSlices[i].Item2, this);
                if (!outcome.Resolved)
                {
                    _hadUnresolved = true;
                    if (_isFinalPass)
                        throw new AssemblerException(callTok.File, callTok.Line, callTok.Column, $"Undefined symbol '{outcome.UnresolvedSymbol}' in macro '{def.Name}' argument.");
                    frame[def.Params[i]] = AsmValue.FromInt(0);
                }
                else
                {
                    frame[def.Params[i]] = outcome.Value;
                }
            }
        }

        PushUniqueScope();
        _varScopes.Push(frame);
        string prevGlobal = _currentGlobalLabel;
        _currentGlobalLabel = QualifyName("__pp");
        try
        {
            ExecuteTokens(def.Body, 0, def.Body.Count - 1);
        }
        finally
        {
            _currentGlobalLabel = prevGlobal;
            _varScopes.Pop();
            PopScope();
            _nestingDepth--;
        }
    }

    private string ExtractDiagnosticMessage(IReadOnlyList<Token> tokens, int start, int end, string fallback)
    {
        if (start >= end) return fallback;
        // If single string or valid expression, evaluate it; otherwise join raw tokens (C-style `#error message without quotes`)
        try
        {
            var mv = ExpressionEvaluator.Evaluate(tokens, start, end, this);
            if (mv.Resolved)
                return mv.Value.AsDisplayString();
        }
        catch (AssemblerException)
        {
            // Fall through to raw C-style token join
        }

        var sb = new StringBuilder();
        for (int i = start; i < end; i++)
        {
            if (i > start) sb.Append(' ');
            sb.Append(tokens[i].Text);
        }
        return sb.Length > 0 ? sb.ToString() : fallback;
    }

    private void ExecuteInclude(IReadOnlyList<Token> tokens, int start, int end, Token dirTok)
    {
        if (start >= end)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected file path after '.include'.");

        string? text;
        string resolvedPath;

        // Virtual built-in include: .include <c64.inc>
        if (tokens[start].IsSymbol("<"))
        {
            var sb = new StringBuilder();
            int p = start + 1;
            while (p < end && !tokens[p].IsSymbol(">"))
                sb.Append(tokens[p++].Text);
            if (p >= end || !tokens[p].IsSymbol(">"))
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Missing '>' in built-in include.");
            string name = sb.ToString();
            if (!BuiltInIncludes.TryGet(name, out text))
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Unknown built-in include '<{name}>'.");
            resolvedPath = $"<{name}>";
        }
        else
        {
            var pathVal = EvaluateExprRequired(tokens, start, end).Value;
            if (pathVal.Kind != AsmValueKind.String)
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Include path must be a string.");
            string path = pathVal.StringValue!;
            text = _options.FileResolver.ReadText(path, dirTok.File, _options.IncludePaths, out resolvedPath);
            if (text is null && BuiltInIncludes.TryGet(path, out var builtIn))
            {
                text = builtIn;
                resolvedPath = $"<{path}>";
            }
            if (text is null)
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Include file '{path}' not found.");
        }

        if (_importedOnce.Contains(resolvedPath))
            return;

        if (!_activeIncludes.Add(resolvedPath))
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Circular include detected: '{resolvedPath}'.");
        if (++_nestingDepth > _options.MaxNestingDepth)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Maximum include depth ({_options.MaxNestingDepth}) exceeded.");

        try
        {
            var incTokens = LexCached(resolvedPath, text);
            ExecuteTokens(incTokens, 0, incTokens.Count - 1);
        }
        finally
        {
            _nestingDepth--;
            _activeIncludes.Remove(resolvedPath);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Data, Payloads, Relocation, BASIC Upstart
    // ------------------------------------------------------------------------------------------------

    private void SetOrigin(IReadOnlyList<Token> tokens, int start, int end, Token tok)
    {
        long addr = EvaluateExprRequired(tokens, start, end).Value.AsInt(tok.File, tok.Line, tok.Column);
        if (addr < 0 || addr > 0xFFFF)
            throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Origin ${addr:X} is outside $0000-$FFFF.");
        _physicalPc = (int)addr;
        _logicalPc = (int)addr;
        StartNewSegment(_currentSegmentName, (ushort)addr, _bank, _currentSegmentVirtual);
    }

    private void StartNewSegment(string name, ushort address, int bank, bool isVirtual)
    {
        if (_payloadCaptureBuffer is not null) return;
        // Reuse last segment if it's empty
        if (_segments.Count > 0 && _segments[^1].Bytes.Count == 0)
        {
            _segments[^1].Name = name;
            _segments[^1].StartAddress = address;
            _segments[^1].Bank = bank;
            _segments[^1].IsVirtual = isVirtual;
            return;
        }
        _segments.Add(new SegmentBuilder(name, address, bank, isVirtual));
    }

    private void EmitBytes(byte[] data, Token tok)
    {
        if (_isFinalPass && _payloadCaptureBuffer is null && !_currentSegmentVirtual && data.Length > 0)
        {
            _listing.Add(new ListingEntry(tok.File, tok.Line, (ushort)(_logicalPc & 0xFFFF), _bank, (byte[])data.Clone(), GetSourceLine(tok.File, tok.Line)));
        }

        if (_payloadCaptureBuffer is not null)
        {
            _payloadCaptureBuffer.AddRange(data);
            _logicalPc += data.Length;
            return;
        }

        if (!_currentSegmentVirtual)
            _segments[^1].Bytes.AddRange(data);

        _physicalPc += data.Length;
        _logicalPc += data.Length;
        if (_physicalPc > 0x10000 || _logicalPc > 0x10000)
            throw new AssemblerException(tok.File, tok.Line, tok.Column, "Output address exceeded $FFFF.");
    }

    private void EmitByteList(IReadOnlyList<Token> tokens, int start, int end, Token dirTok, bool signed, TextEncoding? encodingOverride, bool nullTerminated)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count == 0)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"{dirTok.Text} requires at least one argument.");

        var enc = encodingOverride ?? _encoding;
        var buf = new List<byte>();

        foreach (var (a, b) in args)
        {
            var res = ExpressionEvaluator.Evaluate(tokens, a, b, this);
            if (!res.Resolved)
            {
                _hadUnresolved = true;
                if (_isFinalPass)
                    throw new AssemblerException(tokens[a].File, tokens[a].Line, tokens[a].Column, $"Undefined symbol '{res.UnresolvedSymbol}'.");
                buf.Add(0);
                continue;
            }
            AppendValueBytes(buf, res.Value, enc, signed, tokens[a]);
        }

        if (nullTerminated)
            buf.Add(0);

        EmitBytes(buf.ToArray(), dirTok);
    }

    private static void AppendValueBytes(List<byte> buf, AsmValue val, TextEncoding enc, bool signed, Token tok)
    {
        switch (val.Kind)
        {
            case AsmValueKind.String:
                buf.AddRange(CommodoreEncoding.EncodeString(val.StringValue!, enc));
                break;

            case AsmValueKind.List:
                foreach (var item in val.ListValue!)
                    AppendValueBytes(buf, item, enc, signed, tok);
                break;

            case AsmValueKind.Payload:
                buf.AddRange(val.PayloadValue!.Bytes);
                break;

            default:
                long v = val.AsInt(tok.File, tok.Line, tok.Column);
                if (signed)
                {
                    if (v < -128 || v > 127)
                        throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Signed byte {v} is out of range (-128..127).");
                }
                else
                {
                    if (v < -128 || v > 0xFF)
                        throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Value {v} (${v:X}) does not fit in a byte.");
                }
                buf.Add((byte)(v & 0xFF));
                break;
        }
    }

    private void EmitWordList(IReadOnlyList<Token> tokens, int start, int end, Token dirTok, bool bigEndian)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count == 0)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"{dirTok.Text} requires at least one argument.");

        var buf = new List<byte>(args.Count * 2);
        foreach (var (a, b) in args)
        {
            var res = ExpressionEvaluator.Evaluate(tokens, a, b, this);
            if (!res.Resolved)
            {
                _hadUnresolved = true;
                if (_isFinalPass)
                    throw new AssemblerException(tokens[a].File, tokens[a].Line, tokens[a].Column, $"Undefined symbol '{res.UnresolvedSymbol}'.");
                buf.Add(0); buf.Add(0);
                continue;
            }
            long v = res.Value.AsInt(tokens[a].File, tokens[a].Line, tokens[a].Column);
            if (v < -0x8000 || v > 0xFFFF)
                throw new AssemblerException(tokens[a].File, tokens[a].Line, tokens[a].Column, $"Value {v} does not fit in a 16-bit word.");
            byte lo = (byte)(v & 0xFF);
            byte hi = (byte)((v >> 8) & 0xFF);
            if (bigEndian) { buf.Add(hi); buf.Add(lo); }
            else { buf.Add(lo); buf.Add(hi); }
        }
        EmitBytes(buf.ToArray(), dirTok);
    }

    private void EmitDwordList(IReadOnlyList<Token> tokens, int start, int end, Token dirTok)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count == 0)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"{dirTok.Text} requires at least one argument.");

        var buf = new List<byte>(args.Count * 4);
        foreach (var (a, b) in args)
        {
            var res = ExpressionEvaluator.Evaluate(tokens, a, b, this);
            if (!res.Resolved)
            {
                _hadUnresolved = true;
                if (_isFinalPass)
                    throw new AssemblerException(tokens[a].File, tokens[a].Line, tokens[a].Column, $"Undefined symbol '{res.UnresolvedSymbol}'.");
                buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
                continue;
            }
            long v = res.Value.AsInt(tokens[a].File, tokens[a].Line, tokens[a].Column);
            buf.Add((byte)(v & 0xFF));
            buf.Add((byte)((v >> 8) & 0xFF));
            buf.Add((byte)((v >> 16) & 0xFF));
            buf.Add((byte)((v >> 24) & 0xFF));
        }
        EmitBytes(buf.ToArray(), dirTok);
    }

    private void EmitSplitByteList(IReadOnlyList<Token> tokens, int start, int end, Token dirTok, bool high)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count == 0)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"{dirTok.Text} requires at least one argument.");

        var buf = new byte[args.Count];
        for (int idx = 0; idx < args.Count; idx++)
        {
            var (a, b) = args[idx];
            var res = ExpressionEvaluator.Evaluate(tokens, a, b, this);
            if (!res.Resolved)
            {
                _hadUnresolved = true;
                if (_isFinalPass)
                    throw new AssemblerException(tokens[a].File, tokens[a].Line, tokens[a].Column, $"Undefined symbol '{res.UnresolvedSymbol}'.");
                continue;
            }
            long v = res.Value.AsInt(tokens[a].File, tokens[a].Line, tokens[a].Column);
            buf[idx] = high ? (byte)((v >> 8) & 0xFF) : (byte)(v & 0xFF);
        }
        EmitBytes(buf, dirTok);
    }

    private void EmitReserve(IReadOnlyList<Token> tokens, int start, int end, Token dirTok)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count is < 1 or > 2)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"{dirTok.Text} takes count [, fill].");

        long count = EvaluateExprRequired(tokens, args[0].Item1, args[0].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
        if (count < 0 || count > 0x10000)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"{dirTok.Text} count {count} is out of range.");

        byte fill = 0;
        if (args.Count == 2)
        {
            var fv = ExpressionEvaluator.Evaluate(tokens, args[1].Item1, args[1].Item2, this);
            if (fv.Resolved) fill = ToByte(fv.Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column), dirTok);
            else if (_isFinalPass) throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Undefined symbol '{fv.UnresolvedSymbol}'.");
            else _hadUnresolved = true;
        }

        var data = new byte[count];
        if (fill != 0) Array.Fill(data, fill);
        EmitBytes(data, dirTok);
    }

    // KickAssembler-style .fill count, expr (where 'i' is 0..count-1)
    private void EmitFill(IReadOnlyList<Token> tokens, int start, int end, Token dirTok)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count is < 1 or > 2)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, ".fill takes count [, expr].");

        long count = EvaluateExprRequired(tokens, args[0].Item1, args[0].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
        if (count < 0 || count > 0x10000)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $".fill count {count} is out of range.");

        var data = new byte[count];
        if (args.Count == 2)
        {
            var frame = new Dictionary<string, AsmValue>(StringComparer.Ordinal);
            _varScopes.Push(frame);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    frame["i"] = AsmValue.FromInt(i);
                    var fv = ExpressionEvaluator.Evaluate(tokens, args[1].Item1, args[1].Item2, this);
                    if (!fv.Resolved)
                    {
                        _hadUnresolved = true;
                        if (_isFinalPass)
                            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Undefined symbol '{fv.UnresolvedSymbol}'.");
                        break;
                    }
                    data[i] = ToByte(fv.Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column), dirTok);
                }
            }
            finally
            {
                _varScopes.Pop();
            }
        }
        EmitBytes(data, dirTok);
    }

    private void EmitAlign(IReadOnlyList<Token> tokens, int start, int end, Token dirTok)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count is < 1 or > 2)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, ".align takes boundary [, fill].");

        long boundary = EvaluateExprRequired(tokens, args[0].Item1, args[0].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
        if (boundary <= 0 || boundary > 0x10000)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $".align boundary {boundary} is out of range.");

        byte fill = args.Count == 2 ? ToByte(EvaluateExprRequired(tokens, args[1].Item1, args[1].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column), dirTok) : (byte)0;
        long rem = _logicalPc % boundary;
        if (rem == 0) return;
        int pad = (int)(boundary - rem);
        var data = new byte[pad];
        if (fill != 0) Array.Fill(data, fill);
        EmitBytes(data, dirTok);
    }

    private void EmitPad(IReadOnlyList<Token> tokens, int start, int end, Token dirTok)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count is < 1 or > 2)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, ".pad takes targetAddress [, fill].");

        long target = EvaluateExprRequired(tokens, args[0].Item1, args[0].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
        if (target < _logicalPc)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $".pad target ${target:X4} is behind current PC ${_logicalPc:X4}.");
        if (target > 0x10000)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $".pad target ${target:X4} exceeds $10000.");

        byte fill = args.Count == 2 ? ToByte(EvaluateExprRequired(tokens, args[1].Item1, args[1].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column), dirTok) : (byte)0;
        int pad = (int)(target - _logicalPc);
        if (pad == 0) return;
        var data = new byte[pad];
        if (fill != 0) Array.Fill(data, fill);
        EmitBytes(data, dirTok);
    }

    private byte[] LoadBinaryDirective(IReadOnlyList<Token> tokens, int start, int end, Token dirTok)
    {
        var args = SplitTopLevelArgs(tokens, start, end);
        if (args.Count is < 1 or > 3)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected \"file\" [, offset [, length]].");

        var pathVal = EvaluateExprRequired(tokens, args[0].Item1, args[0].Item2).Value;
        if (pathVal.Kind != AsmValueKind.String)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Binary file path must be a string.");

        byte[]? raw = _options.FileResolver.ReadBytes(pathVal.StringValue!, dirTok.File, _options.IncludePaths, out _);
        if (raw is null)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Binary file '{pathVal.StringValue}' not found.");

        int offset = args.Count >= 2 ? (int)EvaluateExprRequired(tokens, args[1].Item1, args[1].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column) : 0;
        int length = args.Count >= 3 ? (int)EvaluateExprRequired(tokens, args[2].Item1, args[2].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column) : raw.Length - offset;

        if (offset < 0 || length < 0 || offset + length > raw.Length)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Binary slice offset={offset}, length={length} exceeds file length {raw.Length}.");

        var slice = new byte[length];
        Array.Copy(raw, offset, slice, 0, length);
        return slice;
    }

    private void EmitNamedPayload(IReadOnlyList<Token> tokens, int start, int end, Token dirTok)
    {
        if (start >= end || tokens[start].Kind != TokenKind.Identifier)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, "Expected payload name after '.emit'.");

        string name = tokens[start].Text;
        int p = start + 1;
        byte? xorKey = null;

        // Optional: xor <expr>
        if (p < end && tokens[p].IsKeyword("xor"))
        {
            p++;
            int comma = FindTopLevelComma(tokens, p, end);
            int keyEnd = comma >= 0 ? comma : end;
            xorKey = ToByte(EvaluateExprRequired(tokens, p, keyEnd).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column), dirTok);
            p = comma >= 0 ? comma + 1 : end;
        }
        else if (p < end && tokens[p].IsSymbol(","))
        {
            p++;
        }

        if (!TryGetPayload(name, out var payload))
        {
            _hadUnresolved = true;
            if (_isFinalPass)
                throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Undefined payload '{name}'.");
            return;
        }

        int offset = 0;
        int length = payload.Length;
        if (p < end)
        {
            var sliceArgs = SplitTopLevelArgs(tokens, p, end);
            if (sliceArgs.Count >= 1)
                offset = (int)EvaluateExprRequired(tokens, sliceArgs[0].Item1, sliceArgs[0].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
            if (sliceArgs.Count >= 2)
                length = (int)EvaluateExprRequired(tokens, sliceArgs[1].Item1, sliceArgs[1].Item2).Value.AsInt(dirTok.File, dirTok.Line, dirTok.Column);
            else
                length = payload.Length - offset;
        }

        if (offset < 0 || length < 0 || offset + length > payload.Length)
            throw new AssemblerException(dirTok.File, dirTok.Line, dirTok.Column, $"Payload '{name}' slice offset={offset}, length={length} is out of range (length {payload.Length}).");

        var output = new byte[length];
        Array.Copy(payload.Bytes, offset, output, 0, length);
        if (xorKey.HasValue)
        {
            byte k = xorKey.Value;
            for (int i = 0; i < output.Length; i++)
                output[i] ^= k;
        }
        EmitBytes(output, dirTok);
    }

    private void EmitBasicUpstart(IReadOnlyList<Token> tokens, int start, int end, TargetMachine machine, Token tok)
    {
        // Standard C64 ($0801) or C128 ($1C01) BASIC stub: 10 SYS <addr>
        ushort basicOrigin = machine == TargetMachine.C128 ? (ushort)0x1C01 : (ushort)0x0801;
        if (_segments.Count == 1 && _segments[0].Bytes.Count == 0 && _logicalPc == _options.ResolveDefaultOrigin())
        {
            _physicalPc = basicOrigin;
            _logicalPc = basicOrigin;
            StartNewSegment(_currentSegmentName, basicOrigin, _bank, false);
        }

        long targetAddr;
        if (start < end)
        {
            var res = ExpressionEvaluator.Evaluate(tokens, start, end, this);
            if (!res.Resolved)
            {
                _hadUnresolved = true;
                if (_isFinalPass)
                    throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Undefined symbol '{res.UnresolvedSymbol}' in BASIC upstart.");
                // Assume 4-digit address (e.g. 2061 or 7181) until resolved
                targetAddr = _logicalPc + 12;
            }
            else
            {
                targetAddr = res.Value.AsInt(tok.File, tok.Line, tok.Column);
            }
        }
        else
        {
            // Target the byte immediately following the stub:
            // 2 (next line ptr) + 2 (line number 10) + 1 ($9E SYS) + digits + 1 (0) + 2 (end of BASIC $0000)
            int digits = (_logicalPc + 12) >= 10000 ? 5 : 4;
            targetAddr = _logicalPc + 8 + digits;
        }

        string addrStr = targetAddr.ToString(CultureInfo.InvariantCulture);
        ushort nextLinePtr = (ushort)(_logicalPc + 5 + addrStr.Length + 1);
        var bytes = new List<byte>(8 + addrStr.Length)
        {
            (byte)(nextLinePtr & 0xFF),
            (byte)((nextLinePtr >> 8) & 0xFF),
            0x0A, 0x00, // Line 10
            0x9E,       // SYS token
        };
        foreach (char c in addrStr)
            bytes.Add((byte)c);
        bytes.Add(0x00); // End of line
        bytes.Add(0x00); // End of BASIC program
        bytes.Add(0x00);

        EmitBytes(bytes.ToArray(), tok);
    }

    // ------------------------------------------------------------------------------------------------
    // 6502 / 6510 / 8502 Instruction Assembly
    // ------------------------------------------------------------------------------------------------

    private static bool TryParseMnemonic(IReadOnlyList<Token> tokens, int pos, int end, out string mnemonic, out SizeForce force, out int nextPos)
    {
        force = SizeForce.Auto;
        nextPos = pos + 1;
        mnemonic = tokens[pos].Text;

        if (!OpcodeTable.IsMnemonic(mnemonic))
            return false;

        // Check for size suffix: lda.z, lda.b, lda.a, lda.w
        if (pos + 2 < end && tokens[pos + 1].IsSymbol(".") && tokens[pos + 2].Kind == TokenKind.Identifier)
        {
            string suf = tokens[pos + 2].Text.ToLowerInvariant();
            force = suf switch
            {
                "z" or "b" => SizeForce.ZeroPage,
                "a" or "w" => SizeForce.Absolute,
                _ => SizeForce.Auto,
            };
            if (force != SizeForce.Auto)
                nextPos = pos + 3;
        }

        mnemonic = OpcodeTable.Normalize(mnemonic);
        return true;
    }

    private void AssembleInstruction(string mnemonic, SizeForce force, IReadOnlyList<Token> tokens, int opStart, int opEnd, Token instrTok)
    {
        var (shape, exprStart, exprEnd) = ParseOperand(tokens, opStart, opEnd, mnemonic);

        bool resolved = true;
        long value = 0;
        string? unresolvedSym = null;

        if (exprStart < exprEnd)
        {
            var outcome = ExpressionEvaluator.Evaluate(tokens, exprStart, exprEnd, this);
            resolved = outcome.Resolved;
            unresolvedSym = outcome.UnresolvedSymbol;
            if (resolved)
                value = outcome.Value.AsInt(instrTok.File, instrTok.Line, instrTok.Column);
            else
                _hadUnresolved = true;
        }

        var mode = DecideMode(mnemonic, shape, resolved, value, force, instrTok);
        if (!OpcodeTable.TryGet(mnemonic, mode, out var opInfo))
            throw new AssemblerException(instrTok.File, instrTok.Line, instrTok.Column, $"{mnemonic} does not support {mode} addressing.");

        if (opInfo.IsIllegal && !_allowIllegal)
            throw new AssemblerException(instrTok.File, instrTok.Line, instrTok.Column, $"Illegal/undocumented opcode '{mnemonic}' (${opInfo.Opcode:X2}) is disabled.");

        if (!resolved)
        {
            if (_isFinalPass)
                throw new AssemblerException(instrTok.File, instrTok.Line, instrTok.Column, $"Undefined symbol '{unresolvedSym}'.");
            EmitBytes(new byte[opInfo.Length], instrTok);
            return;
        }

        byte[] encoded;
        switch (mode)
        {
            case AddressingMode.Implied:
            case AddressingMode.Accumulator:
                encoded = new[] { opInfo.Opcode };
                break;

            case AddressingMode.Immediate:
                encoded = new[] { opInfo.Opcode, ToByte(value, instrTok) };
                break;

            case AddressingMode.ZeroPage:
            case AddressingMode.ZeroPageX:
            case AddressingMode.ZeroPageY:
            case AddressingMode.IndirectX:
            case AddressingMode.IndirectY:
                if (value < 0 || value > 0xFF)
                    throw new AssemblerException(instrTok.File, instrTok.Line, instrTok.Column, $"Zero-page operand ${value:X} is out of range for {mnemonic}.");
                encoded = new[] { opInfo.Opcode, (byte)value };
                break;

            case AddressingMode.Absolute:
            case AddressingMode.AbsoluteX:
            case AddressingMode.AbsoluteY:
            case AddressingMode.Indirect:
                if (value < 0 || value > 0xFFFF)
                    throw new AssemblerException(instrTok.File, instrTok.Line, instrTok.Column, $"Address ${value:X} is outside $0000-$FFFF.");
                encoded = new[] { opInfo.Opcode, (byte)(value & 0xFF), (byte)(value >> 8) };
                break;

            case AddressingMode.Relative:
            {
                long offset = value - (_logicalPc + 2);
                if (offset < -128 || offset > 127)
                {
                    if (_isFinalPass)
                        throw new AssemblerException(instrTok.File, instrTok.Line, instrTok.Column,
                            $"Branch target ${value:X4} is out of range (offset {offset}, allowed -128..127).");
                    offset = 0;
                }
                encoded = new[] { opInfo.Opcode, (byte)(offset & 0xFF) };
                break;
            }

            default:
                throw new AssemblerException(instrTok.File, instrTok.Line, instrTok.Column, $"Unsupported addressing mode {mode}.");
        }

        EmitBytes(encoded, instrTok);
    }

    private static (OperandShape Shape, int ExprStart, int ExprEnd) ParseOperand(IReadOnlyList<Token> tokens, int start, int end, string mnemonic)
    {
        if (start >= end)
            return (OperandShape.None, start, start);

        var first = tokens[start];
        if (first.IsSymbol("#"))
            return (OperandShape.Immediate, start + 1, end);

        if (first.IsSymbol("("))
        {
            int close = FindMatchingParen(tokens, start, end);
            if (close == end - 1)
            {
                if (close - 2 > start && tokens[close - 2].IsSymbol(",") && IsRegister(tokens[close - 1], 'X'))
                    return (OperandShape.IndirectX, start + 1, close - 2);
                return (OperandShape.Indirect, start + 1, close);
            }
            if (close == end - 3 && tokens[close + 1].IsSymbol(",") && IsRegister(tokens[close + 2], 'Y'))
                return (OperandShape.IndirectY, start + 1, close);
        }

        if (end - start == 1 && IsRegister(first, 'A') && OpcodeTable.HasMode(mnemonic, AddressingMode.Accumulator))
            return (OperandShape.Accumulator, start, start);

        int comma = FindTopLevelComma(tokens, start, end);
        if (comma >= 0)
        {
            if (comma + 2 != end)
                throw new AssemblerException(tokens[comma].File, tokens[comma].Line, tokens[comma].Column, "Expected ',X' or ',Y' at end of operand.");
            var reg = tokens[comma + 1];
            if (IsRegister(reg, 'X')) return (OperandShape.DirectX, start, comma);
            if (IsRegister(reg, 'Y')) return (OperandShape.DirectY, start, comma);
            throw new AssemblerException(reg.File, reg.Line, reg.Column, $"Expected index register X or Y after ',', got '{reg}'.");
        }

        return (OperandShape.Direct, start, end);
    }

    private static bool IsRegister(Token t, char reg)
        => t.Kind == TokenKind.Identifier && t.Text.Length == 1 && char.ToUpperInvariant(t.Text[0]) == reg;

    private static AddressingMode DecideMode(string m, OperandShape shape, bool known, long value, SizeForce force, Token tok)
    {
        switch (shape)
        {
            case OperandShape.None:
                if (OpcodeTable.HasMode(m, AddressingMode.Implied)) return AddressingMode.Implied;
                if (OpcodeTable.HasMode(m, AddressingMode.Accumulator)) return AddressingMode.Accumulator;
                throw new AssemblerException(tok.File, tok.Line, tok.Column, $"{m} requires an operand.");
            case OperandShape.Accumulator:
                return AddressingMode.Accumulator;
            case OperandShape.Immediate:
                return RequireMode(m, AddressingMode.Immediate, "immediate", tok);
            case OperandShape.IndirectX:
                return RequireMode(m, AddressingMode.IndirectX, "(zp,X)", tok);
            case OperandShape.IndirectY:
                return RequireMode(m, AddressingMode.IndirectY, "(zp),Y", tok);
            case OperandShape.Indirect:
                return RequireMode(m, AddressingMode.Indirect, "(abs)", tok);
            case OperandShape.Direct:
                if (OpcodeTable.HasMode(m, AddressingMode.Relative)) return AddressingMode.Relative;
                return ChooseSize(m, AddressingMode.ZeroPage, AddressingMode.Absolute, known, value, force, tok);
            case OperandShape.DirectX:
                return ChooseSize(m, AddressingMode.ZeroPageX, AddressingMode.AbsoluteX, known, value, force, tok);
            case OperandShape.DirectY:
                return ChooseSize(m, AddressingMode.ZeroPageY, AddressingMode.AbsoluteY, known, value, force, tok);
            default:
                throw new AssemblerException(tok.File, tok.Line, tok.Column, "Unknown operand shape.");
        }
    }

    private static AddressingMode RequireMode(string m, AddressingMode mode, string desc, Token tok)
    {
        if (!OpcodeTable.HasMode(m, mode))
            throw new AssemblerException(tok.File, tok.Line, tok.Column, $"{m} does not support {desc} addressing.");
        return mode;
    }

    private static AddressingMode ChooseSize(string m, AddressingMode zp, AddressingMode abs, bool known, long value, SizeForce force, Token tok)
    {
        bool hasZp = OpcodeTable.HasMode(m, zp);
        bool hasAbs = OpcodeTable.HasMode(m, abs);
        if (!hasZp && !hasAbs)
            throw new AssemblerException(tok.File, tok.Line, tok.Column, $"{m} does not support {abs} addressing.");
        if (force == SizeForce.ZeroPage)
            return hasZp ? zp : throw new AssemblerException(tok.File, tok.Line, tok.Column, $"{m} has no {zp} form.");
        if (force == SizeForce.Absolute)
            return hasAbs ? abs : throw new AssemblerException(tok.File, tok.Line, tok.Column, $"{m} has no {abs} form.");

        if (hasZp && known && value >= 0 && value <= 0xFF)
            return zp;
        return hasAbs ? abs : zp;
    }

    // ------------------------------------------------------------------------------------------------
    // Helpers & Result Building
    // ------------------------------------------------------------------------------------------------

    private EvalOutcome EvaluateExprRequired(IReadOnlyList<Token> tokens, int start, int end, bool allowUnresolvedEarly = false)
    {
        var res = ExpressionEvaluator.Evaluate(tokens, start, end, this);
        if (!res.Resolved)
        {
            _hadUnresolved = true;
            if (!allowUnresolvedEarly || _isFinalPass)
            {
                var tok = start < tokens.Count ? tokens[start] : tokens[^1];
                throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Undefined symbol '{res.UnresolvedSymbol}'.");
            }
        }
        return res;
    }

    private static List<(int, int)> SplitTopLevelArgs(IReadOnlyList<Token> tokens, int start, int end)
    {
        var list = new List<(int, int)>();
        int p = start;
        while (p < end)
        {
            int c = FindTopLevelComma(tokens, p, end);
            int pe = c < 0 ? end : c;
            if (pe == p)
                throw new AssemblerException(tokens[p].File, tokens[p].Line, tokens[p].Column, "Expected an argument.");
            list.Add((p, pe));
            if (c < 0) break;
            p = c + 1;
            if (p >= end)
                throw new AssemblerException(tokens[c].File, tokens[c].Line, tokens[c].Column, "Expected an argument after ','.");
        }
        return list;
    }

    private static byte ToByte(long value, Token tok)
    {
        if (value < -128 || value > 0xFF)
            throw new AssemblerException(tok.File, tok.Line, tok.Column, $"Value {value} (${value:X}) does not fit in a byte.");
        return (byte)(value & 0xFF);
    }

    private void PushUniqueScope() => _scopeNames.Push($"__s{++_uniqueScopeCounter}");
    private void PopScope() => _scopeNames.Pop();

    private AssemblerResult BuildResult()
    {
        var segments = new List<OutputSegment>();
        foreach (var sb in _segments)
        {
            if (sb.Bytes.Count > 0 || sb.IsVirtual)
                segments.Add(new OutputSegment(sb.Name, sb.StartAddress, sb.Bank, sb.IsVirtual, sb.Bytes.ToArray()));
        }

        var labels = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var symbols = new Dictionary<string, long>(StringComparer.Ordinal);
        var details = new List<SymbolInfo>();

        foreach (var entry in _symbols.Values)
        {
            // Skip internal anonymous scope symbols from public label maps unless they are named
            if (entry.Name.Contains("__s", StringComparison.Ordinal))
                continue;
            if (entry.Value.IsNumber)
            {
                long v = entry.Value.Kind == AsmValueKind.Float ? (long)Math.Round(entry.Value.FloatValue) : entry.Value.IntValue;
                labels[entry.Name] = (ushort)(v & 0xFFFF);
                symbols[entry.Name] = v;
                details.Add(new SymbolInfo(entry.Name, v, entry.Bank, entry.IsLabel, entry.IsConstant, entry.File, entry.Line));
            }
        }

        var emittedSegments = segments.Where(s => !s.IsVirtual && s.Bytes.Length > 0).ToList();
        ushort defaultOrigin = _options.ResolveDefaultOrigin();
        if (emittedSegments.Count == 0)
        {
            return new AssemblerResult(
                _target, defaultOrigin, defaultOrigin, Array.Empty<byte>(),
                segments, _payloads, labels, symbols, details, _listing, _diagnostics, _messages, _pass);
        }

        int lowest = int.MaxValue, highest = 0;
        foreach (var s in emittedSegments)
        {
            lowest = Math.Min(lowest, s.Address);
            highest = Math.Max(highest, s.End);
        }

        var image = new byte[highest - lowest];
        var written = new Dictionary<(int Bank, int Addr), bool>();
        foreach (var s in emittedSegments)
        {
            for (int i = 0; i < s.Bytes.Length; i++)
            {
                var key = (s.Bank, s.Address + i);
                if (written.ContainsKey(key))
                    throw new AssemblerException(_options.SourceName, 0, 0, $"Output overlaps at bank {s.Bank} ${s.Address + i:X4}.");
                written[key] = true;
            }
            Array.Copy(s.Bytes, 0, image, s.Address - lowest, s.Bytes.Length);
        }

        return new AssemblerResult(
            _target,
            (ushort)lowest,
            emittedSegments[0].Address,
            image,
            segments,
            _payloads,
            labels,
            symbols,
            details,
            _listing,
            _diagnostics,
            _messages,
            _pass);
    }
}
