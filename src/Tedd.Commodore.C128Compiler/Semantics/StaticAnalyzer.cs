using System.Collections.Generic;
using Tedd.Commodore.C128Compiler.Diagnostics;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler.Semantics;

/// <summary>
/// Performs static analysis over the resolved AST to catch common C and Commodore 128 bugs:
/// uninitialized local reads, missing return paths, unreachable code, unused symbols,
/// narrowing/range truncation, signed/unsigned tautologies, assignment-in-condition,
/// shift count overflow, non-volatile hardware I/O access, and ROM writes.
/// </summary>
internal sealed class StaticAnalyzer
{
    private readonly SemanticAnalyzer _sema;
    private readonly SemanticModel _model;
    private readonly DiagnosticBag _diagnostics;
    private readonly CompilerOptions _options;

    public StaticAnalyzer(SemanticAnalyzer sema, SemanticModel model, DiagnosticBag diagnostics, CompilerOptions options)
    {
        _sema = sema;
        _model = model;
        _diagnostics = diagnostics;
        _options = options;
    }

    public void Analyze(CompilationUnit unit)
    {
        // Compute function reachability from main
        ComputeCallGraphReachability();

        // Check globals
        foreach (var g in _model.GlobalList)
        {
            if (g.FixedAddress.HasValue)
                CheckC128HardwareAddress(g.FixedAddress.Value, g.Type, g.Span, isWrite: true);

            if (_options.EnableStaticAnalysis && g.ReadCount == 0 && g.WriteCount == 0 && !g.Name.StartsWith("_"))
            {
                _diagnostics.Warning("C128W300", $"Global variable '{g.Name}' is never used.", g.Span,
                    "Remove it or prefix the name with '_' if intentionally unused.");
            }
        }

        // Check each user function
        foreach (var fn in _model.UserFunctions)
        {
            if (_options.EnableStaticAnalysis && !fn.IsReachableFromMain && fn != _model.MainFunction && !fn.Name.StartsWith("_"))
            {
                _diagnostics.Warning("C128W301", $"Function '{fn.Name}' is never called.", fn.Span,
                    "It will be stripped by dead-function elimination when optimizations are enabled.");
            }

            if (_options.EnableStaticAnalysis)
            {
                foreach (var p in fn.Parameters)
                {
                    if (p.ReadCount == 0 && p.WriteCount == 0 && !p.Name.StartsWith("_"))
                        _diagnostics.Warning("C128W302", $"Parameter '{p.Name}' in function '{fn.Name}' is never used.", p.Span);
                }
            }

            var initialized = new HashSet<VariableSymbol>(fn.Parameters);
            bool alwaysReturns = AnalyzeBlockFlow(fn.Declaration!.Body, initialized);

            if (!fn.Type.IsVoid && !alwaysReturns)
            {
                _diagnostics.Error("C128E260",
                    $"Not all code paths in function '{fn.Name}' return a value of type '{fn.Type}'.",
                    fn.Span, "Ensure every branch ends with a 'return' statement.");
            }

            if (_options.EnableStaticAnalysis)
            {
                foreach (var local in fn.Locals)
                {
                    if (local.ReadCount == 0 && local.WriteCount == 0 && !local.Name.StartsWith("_"))
                        _diagnostics.Warning("C128W303", $"Local variable '{local.Name}' is never used.", local.Span);
                    else if (local.ReadCount == 0 && local.WriteCount > 0 && !local.Type.IsVolatile && !local.Name.StartsWith("_"))
                        _diagnostics.Warning("C128W304", $"Local variable '{local.Name}' is assigned but its value is never read.", local.Span);
                }
            }
        }
        // Check event handlers too
        foreach (var ev in _model.Events)
        {
            var evInit = new HashSet<VariableSymbol>();
            AnalyzeBlockFlow(ev.Body, evInit);
        }
    }

    private void ComputeCallGraphReachability()
    {
        var queue = new Queue<FunctionSymbol>();
        if (_model.MainFunction is not null)
        {
            _model.MainFunction.IsReachableFromMain = true;
            queue.Enqueue(_model.MainFunction);
        }
        foreach (var ev in _model.Events)
        {
            foreach (var callee in CollectCalls(ev.Body))
            {
                if (!callee.IsReachableFromMain)
                {
                    callee.IsReachableFromMain = true;
                    queue.Enqueue(callee);
                }
            }
        }

        while (queue.Count > 0)
        {
            var fn = queue.Dequeue();
            if (fn.Declaration is null) continue;
            foreach (var callee in CollectCalls(fn.Declaration.Body))
            {
                if (!callee.IsReachableFromMain)
                {
                    callee.IsReachableFromMain = true;
                    queue.Enqueue(callee);
                }
            }
        }
    }

    private static IEnumerable<FunctionSymbol> CollectCalls(Stmt stmt)
    {
        switch (stmt)
        {
            case BlockStmt b:
                foreach (var s in b.Statements)
                    foreach (var c in CollectCalls(s)) yield return c;
                break;
            case VarDeclStmt v when v.Initializer is not null:
                foreach (var c in CollectCallsExpr(v.Initializer)) yield return c;
                break;
            case ExprStmt e:
                foreach (var c in CollectCallsExpr(e.Expression)) yield return c;
                break;
            case IfStmt i:
                foreach (var c in CollectCallsExpr(i.Condition)) yield return c;
                foreach (var c in CollectCalls(i.ThenBranch)) yield return c;
                if (i.ElseBranch is not null)
                    foreach (var c in CollectCalls(i.ElseBranch)) yield return c;
                break;
            case WhileStmt w:
                foreach (var c in CollectCallsExpr(w.Condition)) yield return c;
                foreach (var c in CollectCalls(w.Body)) yield return c;
                break;
            case DoWhileStmt dw:
                foreach (var c in CollectCalls(dw.Body)) yield return c;
                foreach (var c in CollectCallsExpr(dw.Condition)) yield return c;
                break;
            case ForStmt f:
                if (f.Initializer is not null) foreach (var c in CollectCalls(f.Initializer)) yield return c;
                if (f.Condition is not null) foreach (var c in CollectCallsExpr(f.Condition)) yield return c;
                if (f.Increment is not null) foreach (var c in CollectCallsExpr(f.Increment)) yield return c;
                foreach (var c in CollectCalls(f.Body)) yield return c;
                break;
            case ForEachStmt fe when fe.LoweredFor is not null:
                foreach (var c in CollectCalls(fe.LoweredFor)) yield return c;
                break;
            case SwitchStmt sw:
                foreach (var c in CollectCallsExpr(sw.Expression)) yield return c;
                foreach (var sc in sw.Cases)
                    foreach (var s in sc.Statements)
                        foreach (var c in CollectCalls(s)) yield return c;
                break;
            case ReturnStmt r when r.Value is not null:
                foreach (var c in CollectCallsExpr(r.Value)) yield return c;
                break;
        }
    }

    private static IEnumerable<FunctionSymbol> CollectCallsExpr(Expr expr)
    {
        switch (expr)
        {
            case CallExpr call:
                if (call.ResolvedFunction is not null) yield return call.ResolvedFunction;
                foreach (var a in call.Arguments)
                    foreach (var c in CollectCallsExpr(a)) yield return c;
                break;
            case UnaryExpr u:
                foreach (var c in CollectCallsExpr(u.Operand)) yield return c;
                break;
            case BinaryExpr b:
                foreach (var c in CollectCallsExpr(b.Left)) yield return c;
                foreach (var c in CollectCallsExpr(b.Right)) yield return c;
                break;
            case AssignExpr a:
                foreach (var c in CollectCallsExpr(a.Target)) yield return c;
                foreach (var c in CollectCallsExpr(a.Value)) yield return c;
                break;
            case TernaryExpr t:
                foreach (var c in CollectCallsExpr(t.Condition)) yield return c;
                foreach (var c in CollectCallsExpr(t.ThenExpr)) yield return c;
                foreach (var c in CollectCallsExpr(t.ElseExpr)) yield return c;
                break;
            case IndexExpr idx:
                foreach (var c in CollectCallsExpr(idx.Target)) yield return c;
                foreach (var c in CollectCallsExpr(idx.Index)) yield return c;
                break;
            case MemberExpr m:
                foreach (var c in CollectCallsExpr(m.Target)) yield return c;
                break;
            case CastExpr cs:
                foreach (var c in CollectCallsExpr(cs.Operand)) yield return c;
                break;
        }
    }

    private bool AnalyzeBlockFlow(BlockStmt block, HashSet<VariableSymbol> initialized)
    {
        bool terminated = false;
        bool returned = false;
        bool warnedUnreachable = false;

        foreach (var stmt in block.Statements)
        {
            if (terminated)
            {
                if (_options.EnableStaticAnalysis && !warnedUnreachable)
                {
                    _diagnostics.Warning("C128W305", "Unreachable code detected.", stmt.Span,
                        "Statements after 'return', 'break', or 'continue' will never execute.");
                    warnedUnreachable = true;
                }
                continue;
            }

            var (stmtReturns, stmtTerminates) = AnalyzeStmtFlow(stmt, initialized);
            if (stmtReturns) returned = true;
            if (stmtTerminates) terminated = true;
        }

        return returned;
    }

    private (bool AlwaysReturns, bool AlwaysTerminates) AnalyzeStmtFlow(Stmt stmt, HashSet<VariableSymbol> initialized)
    {
        switch (stmt)
        {
            case BlockStmt b:
                bool br = AnalyzeBlockFlow(b, initialized);
                return (br, br);

            case VarDeclStmt v:
                if (v.Initializer is not null)
                {
                    AnalyzeExprFlow(v.Initializer, initialized);
                    if (_model.VarDeclSymbols.TryGetValue(v, out var sym))
                    {
                        CheckImplicitConversion(sym.Type, v.Initializer, v.Initializer.Span);
                        initialized.Add(sym);
                    }
                }
                else if (_model.VarDeclSymbols.TryGetValue(v, out var arrSym) && (arrSym.Type.IsArray || arrSym.Type.IsStruct))
                {
                    // Arrays/structs are addressable aggregates
                    initialized.Add(arrSym);
                }
                return (false, false);

            case ExprStmt e:
                AnalyzeExprFlow(e.Expression, initialized);
                if (_options.EnableStaticAnalysis && IsPureExpression(e.Expression))
                {
                    _diagnostics.Warning("C128W306", "Expression statement has no side effects and its result is discarded.", e.Span);
                }
                return (false, false);

            case IfStmt i:
                AnalyzeConditionFlow(i.Condition, initialized);
                var thenInit = new HashSet<VariableSymbol>(initialized);
                var elseInit = new HashSet<VariableSymbol>(initialized);
                var (tRet, tTerm) = AnalyzeStmtFlow(i.ThenBranch, thenInit);
                bool eRet = false, eTerm = false;
                if (i.ElseBranch is not null)
                    (eRet, eTerm) = AnalyzeStmtFlow(i.ElseBranch, elseInit);

                if (i.ElseBranch is not null)
                {
                    // Definite assignment: initialized after if/else if initialized in both non-terminating branches
                    if (!tTerm && !eTerm)
                    {
                        thenInit.IntersectWith(elseInit);
                        initialized.UnionWith(thenInit);
                    }
                    else if (!tTerm) initialized.UnionWith(thenInit);
                    else if (!eTerm) initialized.UnionWith(elseInit);
                    return (tRet && eRet, tTerm && eTerm);
                }
                return (false, false);

            case WhileStmt w:
                AnalyzeConditionFlow(w.Condition, initialized);
                var loopInit = new HashSet<VariableSymbol>(initialized);
                AnalyzeStmtFlow(w.Body, loopInit);
                // If condition is constant true and no break, loop never falls through
                if (_sema.TryEvalConstInt(w.Condition, out long wv) && wv != 0 && !ContainsBreak(w.Body))
                    return (true, true);
                return (false, false);

            case DoWhileStmt dw:
                var (dRet, dTerm) = AnalyzeStmtFlow(dw.Body, initialized);
                AnalyzeConditionFlow(dw.Condition, initialized);
                return (dRet, dTerm);

            case ForStmt f:
                if (f.Initializer is not null) AnalyzeStmtFlow(f.Initializer, initialized);
                if (f.Condition is not null) AnalyzeConditionFlow(f.Condition, initialized);
                var fInit = new HashSet<VariableSymbol>(initialized);
                AnalyzeStmtFlow(f.Body, fInit);
                if (f.Increment is not null) AnalyzeExprFlow(f.Increment, fInit);
                if (f.Condition is null && !ContainsBreak(f.Body))
                    return (true, true);
                return (false, false);

            case ForEachStmt fe when fe.LoweredFor is not null:
                return AnalyzeStmtFlow(fe.LoweredFor, initialized);

            case SwitchStmt sw:
                AnalyzeExprFlow(sw.Expression, initialized);
                bool hasDefault = false;
                bool allCasesReturn = true;
                foreach (var c in sw.Cases)
                {
                    if (c.MatchExpr is null) hasDefault = true;
                    var cInit = new HashSet<VariableSymbol>(initialized);
                    bool cRet = false;
                    foreach (var s in c.Statements)
                    {
                        var (sr, _) = AnalyzeStmtFlow(s, cInit);
                        if (sr) cRet = true;
                    }
                    if (!cRet) allCasesReturn = false;
                }
                return (hasDefault && allCasesReturn, hasDefault && allCasesReturn);

            case ReturnStmt r:
                if (r.Value is not null) AnalyzeExprFlow(r.Value, initialized);
                return (true, true);

            case BreakStmt:
            case ContinueStmt:
                return (false, true);

            case AsmStmt asm:
                // Inline assembly may initialize any visible local variable
                foreach (var sym in asm.VisibleSymbols.Values)
                    if (sym.Storage == StorageClass.Local)
                        initialized.Add(sym);
                return (false, false);

            default:
                return (false, false);
        }
    }

    private void AnalyzeConditionFlow(Expr cond, HashSet<VariableSymbol> initialized)
    {
        if (_options.EnableStaticAnalysis)
        {
            if (cond is AssignExpr { CompoundOp: null })
            {
                _diagnostics.Warning("C128W307", "Assignment '=' used inside a condition. Did you mean equality '=='?", cond.Span,
                    "Wrap the assignment in parentheses or use '==' for comparison.");
            }
            else if (_sema.TryEvalConstInt(cond, out long val) && cond is not BoolLiteralExpr)
            {
                _diagnostics.Warning("C128W308",
                    $"Condition always evaluates to {(val != 0 ? "true" : "false")}.", cond.Span);
            }
        }
        AnalyzeExprFlow(cond, initialized);
    }

    private void AnalyzeExprFlow(Expr expr, HashSet<VariableSymbol> initialized)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                if (_options.EnableStaticAnalysis &&
                    id.ResolvedSymbol is VariableSymbol { Storage: StorageClass.Local } lv &&
                    !initialized.Contains(lv))
                {
                    _diagnostics.Warning("C128W309",
                        $"Local variable '{lv.Name}' may be used before it is initialized.",
                        id.Span, $"Initialize '{lv.Name}' when declaring it (e.g., '{lv.Type} {lv.Name} = 0;').");
                }
                break;

            case AssignExpr a:
                if (a.CompoundOp is not null)
                    AnalyzeExprFlow(a.Target, initialized);
                else if (a.Target is not IdentifierExpr)
                    AnalyzeExprFlow(a.Target, initialized);

                AnalyzeExprFlow(a.Value, initialized);

                if (_options.EnableStaticAnalysis)
                {
                    if (a.CompoundOp is null && a.Target is IdentifierExpr lid && a.Value is IdentifierExpr rid &&
                        ReferenceEquals(lid.ResolvedSymbol, rid.ResolvedSymbol) && lid.ResolvedSymbol is not null &&
                        !lid.ResolvedSymbol.Type.IsVolatile)
                    {
                        _diagnostics.Warning("C128W310", $"Redundant self-assignment of '{lid.Name}'.", a.Span);
                    }

                    if (a.Target.ResolvedType is not null)
                        CheckImplicitConversion(a.Target.ResolvedType, a.Value, a.Value.Span);

                    if (a.Target is UnaryExpr { Op: UnaryOp.Deref } deref)
                        CheckPointerAccess(deref.Operand, deref.ResolvedType, a.Span, isWrite: true);
                }

                if (a.Target is IdentifierExpr tid && tid.ResolvedSymbol is VariableSymbol tvs)
                    initialized.Add(tvs);
                break;

            case UnaryExpr u:
                if (u.Op == UnaryOp.AddressOf && u.Operand is IdentifierExpr aid && aid.ResolvedSymbol is VariableSymbol avs)
                {
                    // Taking address may initialize via pointer
                    initialized.Add(avs);
                    break;
                }
                AnalyzeExprFlow(u.Operand, initialized);
                if (_options.EnableStaticAnalysis && u.Op == UnaryOp.Deref)
                    CheckPointerAccess(u.Operand, u.ResolvedType, u.Span, isWrite: false);
                break;

            case BinaryExpr b:
                AnalyzeExprFlow(b.Left, initialized);
                AnalyzeExprFlow(b.Right, initialized);
                if (_options.EnableStaticAnalysis)
                    CheckBinaryWarnings(b);
                break;

            case TernaryExpr t:
                AnalyzeConditionFlow(t.Condition, initialized);
                AnalyzeExprFlow(t.ThenExpr, initialized);
                AnalyzeExprFlow(t.ElseExpr, initialized);
                break;

            case CallExpr c:
                foreach (var arg in c.Arguments)
                    AnalyzeExprFlow(arg, initialized);
                if (_options.EnableStaticAnalysis && c.Callee == "poke" && c.Arguments.Count >= 1 &&
                    _sema.TryEvalConstInt(c.Arguments[0], out long pokeAddr))
                {
                    CheckC128HardwareAddress((ushort)pokeAddr, C128Type.U8.WithQualifiers(false, true), c.Arguments[0].Span, isWrite: true);
                }
                break;

            case IndexExpr idx:
                AnalyzeExprFlow(idx.Target, initialized);
                AnalyzeExprFlow(idx.Index, initialized);
                break;

            case MemberExpr m:
                if (m.ResolvedConstValue.HasValue || m.ResolvedStaticSymbol is not null) break;
                AnalyzeExprFlow(m.Target, initialized);
                break;

            case CastExpr cs:
                AnalyzeExprFlow(cs.Operand, initialized);
                break;
        }
    }

    private void CheckBinaryWarnings(BinaryExpr b)
    {
        var lt = b.Left.ResolvedType;
        var rt = b.Right.ResolvedType;
        if (lt is null || rt is null) return;

        // Tautological unsigned comparisons against 0
        if (b.Op is BinaryOp.Lt or BinaryOp.Ge && lt.IsUnsigned && _sema.TryEvalConstInt(b.Right, out long rv) && rv == 0)
        {
            string truth = b.Op == BinaryOp.Lt ? "false" : "true";
            _diagnostics.Warning("C128W311",
                $"Comparison of unsigned type '{lt}' {(b.Op == BinaryOp.Lt ? "< 0" : ">= 0")} is always {truth}.",
                b.Span, "Use a signed type ('sbyte' or 'int') if negative values are intended.");
        }

        // Signed / unsigned comparison mismatch
        if (b.Op is BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge &&
            lt.IsInteger && rt.IsInteger && lt.IsSigned != rt.IsSigned &&
            b.Left is not IntLiteralExpr && b.Right is not IntLiteralExpr)
        {
            _diagnostics.Warning("C128W312",
                $"Comparison between signed '{lt}' and unsigned '{rt}' may produce unexpected results.",
                b.Span, "Cast both operands to the same signedness.");
        }

        // Shift count out of range
        if (b.Op is BinaryOp.Shl or BinaryOp.Shr or BinaryOp.UShr && _sema.TryEvalConstInt(b.Right, out long shift))
        {
            int width = b.ResolvedType?.BitWidth ?? lt.BitWidth;
            if (shift < 0 || shift >= width)
            {
                _diagnostics.Warning("C128W313",
                    $"Shift count {shift} is out of range for {width}-bit type '{b.ResolvedType ?? lt}'.",
                    b.Right.Span, $"Valid shift counts are 0..{width - 1}.");
            }
        }
    }

    private void CheckImplicitConversion(C128Type targetType, Expr valueExpr, SourceSpan span)
    {
        if (!_options.EnableStaticAnalysis) return;
        if (!targetType.IsInteger) return;

        if (_sema.TryEvalConstInt(valueExpr, out long cv))
        {
            if (cv < targetType.MinValue || cv > targetType.MaxValue)
            {
                _diagnostics.Warning("C128W314",
                    $"Constant value {cv} overflows target type '{targetType}' (valid range {targetType.MinValue}..{targetType.MaxValue}) and will be truncated.",
                    span);
            }
            return;
        }

        var srcType = valueExpr.ResolvedType;
        if (srcType is not null && srcType.IsInteger && srcType.SizeBytes > targetType.SizeBytes && valueExpr is not CastExpr)
        {
            _diagnostics.Warning("C128W315",
                $"Implicit narrowing conversion from '{srcType}' ({srcType.BitWidth}-bit) to '{targetType}' ({targetType.BitWidth}-bit) may lose the high byte.",
                span, $"Use an explicit cast '({targetType})...' if truncation is intentional.");
        }
    }

    private void CheckPointerAccess(Expr ptrExpr, C128Type? derefType, SourceSpan span, bool isWrite)
    {
        if (ptrExpr is CastExpr cs && _sema.TryEvalConstInt(cs.Operand, out long addr))
            CheckC128HardwareAddress((ushort)addr, derefType, span, isWrite);
    }

    private void CheckC128HardwareAddress(ushort addr, C128Type? valueType, SourceSpan span, bool isWrite)
    {
        if (!_options.EnableStaticAnalysis) return;

        // C64/C128 I/O area: $D000-$DFFF (VIC-II/VIC-IIe, SID, CIA1/2, Color RAM, plus C128 MMU/VDC) and C128 $FF00-$FF04 MMU window
        bool isIo = (addr >= 0xD000 && addr <= 0xDFFF) ||
                    (_options.Target == TargetPlatform.C128 && addr >= 0xFF00 && addr <= 0xFF04);
        if (isIo && valueType is not null && !valueType.IsVolatile)
        {
            _diagnostics.Warning("C128W316",
                $"{_options.Target} hardware/I/O address ${addr:X4} accessed without 'volatile'.",
                span, "Mark hardware registers as 'volatile' so the optimizer does not eliminate or cache reads/writes.");
        }

        // Writing to KERNAL ROM ($E000-$FFFF) in default bank configuration
        bool isKernalRom = _options.Target == TargetPlatform.C128
            ? ((addr >= 0xE000 && addr <= 0xFEFF) || addr >= 0xFF05)
            : (addr >= 0xE000 && addr <= 0xFFFF);
        if (isWrite && isKernalRom)
        {
            string bankHint = _options.Target == TargetPlatform.C128
                ? "Switch MMU configuration via set_bank() if you intend to read back RAM at this address."
                : "Switch 6510 PLA configuration via set_bank(C64_BANK_RAM_IO) / c64_set_pla() if you intend to read back RAM.";
            _diagnostics.Warning("C128W317",
                $"Write to address ${addr:X4} targets {_options.Target} KERNAL ROM space under default banking (writes pass through to underlying RAM).",
                span, bankHint);
        }
    }

    private static bool IsPureExpression(Expr expr) => expr switch
    {
        IntLiteralExpr or BoolLiteralExpr or StringLiteralExpr or IdentifierExpr or SizeOfExpr => true,
        BinaryExpr b => IsPureExpression(b.Left) && IsPureExpression(b.Right),
        UnaryExpr u => u.Op is not (UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.PostInc or UnaryOp.PostDec) && IsPureExpression(u.Operand),
        CastExpr c => IsPureExpression(c.Operand),
        _ => false
    };

    private static bool ContainsBreak(Stmt stmt) => stmt switch
    {
        BreakStmt => true,
        BlockStmt b => b.Statements.Exists(ContainsBreak),
        IfStmt i => ContainsBreak(i.ThenBranch) || (i.ElseBranch is not null && ContainsBreak(i.ElseBranch)),
        _ => false
    };
}
