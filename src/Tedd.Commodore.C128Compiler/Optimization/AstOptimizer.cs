using System;
using System.Collections.Generic;
using System.Linq;
using Tedd.Commodore.C128Compiler.Semantics;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler.Optimization;

/// <summary>
/// High-level AST optimizer performing:
/// - Compile-time constant folding &amp; local constant propagation
/// - Compile-time evaluation of pure functions/methods called with constant arguments
/// - Folding of constant <c>if</c>, <c>while</c>, and <c>switch</c> statements
/// - Selective, profile-aware function inlining (not everywhere — respects <c>inline</c>/<c>noinline</c> and <see cref="OptimizationProfile"/>)
/// - Small constant-loop unrolling in <see cref="OptimizationProfile.Fast"/>
/// - Algebraic simplification, 6502 strength reduction, and dead code / dead function elimination
/// </summary>
internal sealed class AstOptimizer
{
    private readonly SemanticAnalyzer _sema;
    private readonly SemanticModel _model;
    private readonly CompilerOptions _options;
    private readonly OptimizationStats _stats;
    private readonly HashSet<VariableSymbol> _addressTaken = new();
    private readonly HashSet<FunctionSymbol> _recursiveFunctions = new();

    public AstOptimizer(SemanticAnalyzer sema, SemanticModel model, CompilerOptions options, OptimizationStats stats)
    {
        _sema = sema;
        _model = model;
        _options = options;
        _stats = stats;
    }

    public void Optimize(CompilationUnit unit)
    {
        CollectAddressTaken(unit);
        DetectRecursiveFunctions();

        // Run up to 2 optimization passes so inlining / const-call folding unlocks further folding & DCE
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var fn in _model.UserFunctions)
            {
                if (!fn.IsReachableFromMain && fn != _model.MainFunction) continue;
                if (fn.Declaration is not null)
                {
                    var env = new Dictionary<VariableSymbol, long>();
                    OptimizeBlock(fn.Declaration.Body, env);
                }
            }

            foreach (var ev in _model.Events)
            {
                var env = new Dictionary<VariableSymbol, long>();
                OptimizeBlock(ev.Body, env);
            }
        }

        // Recompute call reachability after constant-call folding and selective inlining
        RecomputeReachability();
        foreach (var fn in _model.UserFunctions)
        {
            if (!fn.IsReachableFromMain && fn != _model.MainFunction)
                _stats.DeadFunctionsRemoved++;
        }
    }

    private void OptimizeBlock(BlockStmt block, Dictionary<VariableSymbol, long> env)
    {
        var stmts = block.Statements;
        for (int i = 0; i < stmts.Count; i++)
        {
            // Selective void-function inlining for ExprStmt(CallExpr)
            if (stmts[i] is ExprStmt { Expression: CallExpr call } && TryInlineVoidCall(call, out var inlinedBlock))
            {
                stmts[i] = inlinedBlock;
                _stats.FunctionsInlined++;
            }

            // Lower foreach directly to its ForStmt so loop unrolling and constant propagation apply automatically!
            if (stmts[i] is ForEachStmt { LoweredFor: not null } fe)
                stmts[i] = fe.LoweredFor;

            // Fast-profile small constant-loop unrolling
            if (_options.Profile == OptimizationProfile.Fast && stmts[i] is ForStmt forStmt && TryUnrollForLoop(forStmt, out var unrolled))
            {
                stmts[i] = unrolled;
                _stats.LoopsUnrolled++;
            }

            stmts[i] = OptimizeStmt(stmts[i], env);

            // Flatten nested blocks introduced by inlining / unrolling / if-folding
            if (stmts[i] is BlockStmt nested && nested.Statements.Count > 0 && !ContainsVarDecl(nested))
            {
                stmts.RemoveAt(i);
                stmts.InsertRange(i, nested.Statements);
                i += nested.Statements.Count - 1;
                continue;
            }

            // Remove pure expression statements
            if (stmts[i] is ExprStmt es && IsPure(es.Expression))
            {
                stmts.RemoveAt(i--);
                _stats.DeadStatementsRemoved++;
                continue;
            }

            // Remove empty blocks
            if (stmts[i] is BlockStmt { Statements.Count: 0 })
            {
                stmts.RemoveAt(i--);
                _stats.DeadStatementsRemoved++;
                continue;
            }

            // Remove unreachable statements after return / break / continue
            if (stmts[i] is ReturnStmt or BreakStmt or ContinueStmt)
            {
                int deadCount = stmts.Count - (i + 1);
                if (deadCount > 0)
                {
                    stmts.RemoveRange(i + 1, deadCount);
                    _stats.DeadStatementsRemoved += deadCount;
                }
                break;
            }
        }
    }

    private Stmt OptimizeStmt(Stmt stmt, Dictionary<VariableSymbol, long> env)
    {
        switch (stmt)
        {
            case BlockStmt b:
                OptimizeBlock(b, env);
                return b;

            case VarDeclStmt v:
                if (v.Initializer is not null)
                    v.Initializer = OptimizeExpr(v.Initializer, env);
                if (_model.VarDeclSymbols.TryGetValue(v, out var sym))
                {
                    if (v.Initializer is not null && TryGetConst(v.Initializer, out long cv) &&
                        CanTrackConstant(sym))
                    {
                        env[sym] = MaskToType(cv, sym.Type);
                    }
                    else
                    {
                        env.Remove(sym);
                    }
                }
                return v;

            case ExprStmt e:
                e.Expression = OptimizeExpr(e.Expression, env);
                return e;

            case IfStmt i:
                i.Condition = OptimizeExpr(i.Condition, env);
                if (TryGetConst(i.Condition, out long condVal))
                {
                    _stats.BranchesFolded++;
                    _stats.DeadStatementsRemoved++;
                    if (condVal != 0)
                        return OptimizeStmt(i.ThenBranch, env);
                    return i.ElseBranch is not null
                        ? OptimizeStmt(i.ElseBranch, env)
                        : new BlockStmt(new List<Stmt>(), i.Span);
                }

                var thenEnv = new Dictionary<VariableSymbol, long>(env);
                var elseEnv = new Dictionary<VariableSymbol, long>(env);
                i.ThenBranch = OptimizeStmt(i.ThenBranch, thenEnv);
                if (i.ElseBranch is not null)
                    i.ElseBranch = OptimizeStmt(i.ElseBranch, elseEnv);

                // Merge constant environments (keep only constants identical in both branches)
                MergeEnv(env, thenEnv, elseEnv);
                return i;

            case WhileStmt w:
                // Invalidate any variables modified inside the loop before optimizing condition
                InvalidateModified(w.Body, env);
                w.Condition = OptimizeExpr(w.Condition, env);
                if (TryGetConst(w.Condition, out long wVal) && wVal == 0)
                {
                    _stats.BranchesFolded++;
                    _stats.DeadStatementsRemoved++;
                    return new BlockStmt(new List<Stmt>(), w.Span);
                }
                var wEnv = new Dictionary<VariableSymbol, long>(env);
                w.Body = OptimizeStmt(w.Body, wEnv);
                InvalidateModified(w.Body, env);
                return w;

            case DoWhileStmt dw:
                InvalidateModified(dw.Body, env);
                var dwEnv = new Dictionary<VariableSymbol, long>(env);
                dw.Body = OptimizeStmt(dw.Body, dwEnv);
                dw.Condition = OptimizeExpr(dw.Condition, dwEnv);
                InvalidateModified(dw.Body, env);
                return dw;

            case ForStmt f:
                if (f.Initializer is not null) f.Initializer = OptimizeStmt(f.Initializer, env);
                InvalidateModified(f.Body, env);
                if (f.Increment is not null) InvalidateModifiedExpr(f.Increment, env);
                if (f.Condition is not null) f.Condition = OptimizeExpr(f.Condition, env);
                if (f.Condition is not null && TryGetConst(f.Condition, out long fVal) && fVal == 0)
                {
                    _stats.BranchesFolded++;
                    _stats.DeadStatementsRemoved++;
                    return f.Initializer ?? new BlockStmt(new List<Stmt>(), f.Span);
                }
                var fEnv = new Dictionary<VariableSymbol, long>(env);
                f.Body = OptimizeStmt(f.Body, fEnv);
                if (f.Increment is not null) f.Increment = OptimizeExpr(f.Increment, new Dictionary<VariableSymbol, long>());
                InvalidateModified(f.Body, env);
                return f;

            case SwitchStmt sw:
                sw.Expression = OptimizeExpr(sw.Expression, env);
                if (TryGetConst(sw.Expression, out long swVal))
                {
                    // Fold switch on constant to the single matching case (when cases end with break/return)
                    SwitchCase? matched = null;
                    SwitchCase? defCase = null;
                    foreach (var c in sw.Cases)
                    {
                        if (c.MatchExpr is null) defCase = c;
                        else if (TryGetConst(c.MatchExpr, out long cv) && cv == swVal) { matched = c; break; }
                    }
                    matched ??= defCase;
                    if (matched is not null && EndsWithBreakOrReturn(matched.Statements))
                    {
                        _stats.BranchesFolded++;
                        _stats.DeadStatementsRemoved++;
                        var bodyStmts = matched.Statements.Where(s => s is not BreakStmt).ToList();
                        var foldedBlock = new BlockStmt(bodyStmts, sw.Span);
                        OptimizeBlock(foldedBlock, env);
                        return foldedBlock;
                    }
                }
                foreach (var c in sw.Cases)
                {
                    if (c.MatchExpr is not null) c.MatchExpr = OptimizeExpr(c.MatchExpr, env);
                    var cEnv = new Dictionary<VariableSymbol, long>(env);
                    for (int idx = 0; idx < c.Statements.Count; idx++)
                        c.Statements[idx] = OptimizeStmt(c.Statements[idx], cEnv);
                }
                env.Clear();
                return sw;

            case ReturnStmt r:
                if (r.Value is not null) r.Value = OptimizeExpr(r.Value, env);
                return r;

            case AsmStmt:
                env.Clear();
                return stmt;

            default:
                return stmt;
        }
    }

    private Expr OptimizeExpr(Expr expr, Dictionary<VariableSymbol, long> env)
    {
        switch (expr)
        {
            case IdentifierExpr id when id.ResolvedSymbol is VariableSymbol vs:
                if (vs.Storage == StorageClass.Constant && vs.CompileTimeValue.HasValue)
                {
                    _stats.ConstantsFolded++;
                    return MakeIntLit(vs.CompileTimeValue.Value, id.ResolvedType ?? vs.Type, id.Span);
                }
                if (env.TryGetValue(vs, out long knownVal) && CanTrackConstant(vs))
                {
                    _stats.ConstantsPropagated++;
                    return MakeIntLit(knownVal, id.ResolvedType ?? vs.Type, id.Span);
                }
                return id;

            case SizeOfExpr sz:
                _stats.ConstantsFolded++;
                return MakeIntLit(_sema.ResolveType(sz.TargetType).SizeBytes, C128Type.U16, sz.Span);

            case UnaryExpr u:
                if (u.Op is UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.PostInc or UnaryOp.PostDec)
                {
                    if (u.Operand is IdentifierExpr { ResolvedSymbol: VariableSymbol uvs })
                        env.Remove(uvs);
                    return u;
                }
                u.Operand = OptimizeExpr(u.Operand, env);
                if (u.Op is UnaryOp.Negate or UnaryOp.BitNot or UnaryOp.LogNot && TryGetConst(u.Operand, out long uv))
                {
                    long folded = u.Op switch
                    {
                        UnaryOp.Negate => -uv,
                        UnaryOp.BitNot => ~uv,
                        _ => uv == 0 ? 1 : 0
                    };
                    _stats.ConstantsFolded++;
                    return u.Op == UnaryOp.LogNot
                        ? new BoolLiteralExpr(folded != 0, u.Span) { ResolvedType = C128Type.Bool }
                        : MakeIntLit(folded, u.ResolvedType ?? C128Type.I16, u.Span);
                }
                if (u.Op == UnaryOp.BitNot && u.Operand is UnaryExpr { Op: UnaryOp.BitNot } innerNot)
                {
                    _stats.AlgebraicSimplifications++;
                    return innerNot.Operand;
                }
                return u;

            case BinaryExpr b:
                return OptimizeBinary(b, env);

            case AssignExpr a:
                // Don't replace target identifier with constant!
                if (a.Target is not IdentifierExpr)
                    a.Target = OptimizeExpr(a.Target, env);
                a.Value = OptimizeExpr(a.Value, env);

                if (a.CompoundOp is BinaryOp.Add or BinaryOp.Sub or BinaryOp.BitOr or BinaryOp.BitXor or BinaryOp.Shl or BinaryOp.Shr
                    && TryGetConst(a.Value, out long av) && av == 0 && !IsVolatile(a.Target))
                {
                    _stats.AlgebraicSimplifications++;
                    return a.Target;
                }

                if (a.Target is IdentifierExpr { ResolvedSymbol: VariableSymbol tvs })
                {
                    if (a.CompoundOp is null && TryGetConst(a.Value, out long assignedVal) && CanTrackConstant(tvs))
                        env[tvs] = MaskToType(assignedVal, tvs.Type);
                    else
                        env.Remove(tvs);
                }
                return a;

            case TernaryExpr t:
                t.Condition = OptimizeExpr(t.Condition, env);
                if (TryGetConst(t.Condition, out long tv))
                {
                    _stats.ConstantsFolded++;
                    _stats.BranchesFolded++;
                    return OptimizeExpr(tv != 0 ? t.ThenExpr : t.ElseExpr, env);
                }
                t.ThenExpr = OptimizeExpr(t.ThenExpr, new Dictionary<VariableSymbol, long>(env));
                t.ElseExpr = OptimizeExpr(t.ElseExpr, new Dictionary<VariableSymbol, long>(env));
                return t;

            case CallExpr c:
                for (int i = 0; i < c.Arguments.Count; i++)
                    c.Arguments[i] = OptimizeExpr(c.Arguments[i], env);

                // 1. Fold pure compile-time pointer calculation intrinsics (sprite_bank_ptr, char_ptr, screen_ptr)
                if (c.Callee is "sprite_bank_ptr" or "char_ptr" or "screen_ptr" && c.Arguments.Count == 2 &&
                    TryGetConst(c.Arguments[0], out long bankBase) && TryGetConst(c.Arguments[1], out long targetAddr))
                {
                    int shift = c.Callee == "sprite_bank_ptr" ? 6 : (c.Callee == "char_ptr" ? 11 : 10);
                    long ptr = ((targetAddr - bankBase) >> shift) & 0xFF;
                    _stats.ConstantsFolded++;
                    return MakeIntLit(ptr, C128Type.U8, c.Span);
                }

                // 2. Compile-time evaluation of pure user functions called with all constant arguments!
                if (c.ResolvedFunction is { IsIntrinsic: false } fn && TryEvaluateConstantCall(fn, c.Arguments, out long evalResult))
                {
                    _stats.ConstantCallsFolded++;
                    _stats.ConstantsFolded++;
                    return fn.Type.IsBool
                        ? new BoolLiteralExpr(evalResult != 0, c.Span) { ResolvedType = C128Type.Bool }
                        : MakeIntLit(evalResult, fn.Type, c.Span);
                }

                // 3. Selective expression-function inlining (where applicable, respecting OptimizationProfile)
                if (c.ResolvedFunction is { IsIntrinsic: false } inlineFn && TryInlineExprCall(inlineFn, c.Arguments, c.Span, out var inlinedExpr))
                {
                    _stats.FunctionsInlined++;
                    return OptimizeExpr(inlinedExpr, env);
                }

                // Non-pure calls may mutate globals
                InvalidateGlobals(env);
                return c;

            case IndexExpr idx:
                idx.Target = OptimizeExpr(idx.Target, env);
                idx.Index = OptimizeExpr(idx.Index, env);
                return idx;

            case MemberExpr m:
                if (m.ResolvedConstValue.HasValue)
                {
                    _stats.ConstantsFolded++;
                    return MakeIntLit(m.ResolvedConstValue.Value, m.ResolvedType ?? C128Type.U8, m.Span);
                }
                if (m.ResolvedStaticSymbol is not null)
                    return m;
                m.Target = OptimizeExpr(m.Target, env);
                return m;

            case CastExpr cs:
                cs.Operand = OptimizeExpr(cs.Operand, env);
                if (TryGetConst(cs.Operand, out long cv2) && cs.ResolvedType is not null && cs.ResolvedType.IsNumeric)
                {
                    _stats.ConstantsFolded++;
                    return MakeIntLit(MaskToType(cv2, cs.ResolvedType), cs.ResolvedType, cs.Span);
                }
                return cs;

            default:
                return expr;
        }
    }

    private Expr OptimizeBinary(BinaryExpr b, Dictionary<VariableSymbol, long> env)
    {
        b.Left = OptimizeExpr(b.Left, env);
        b.Right = OptimizeExpr(b.Right, env);

        bool leftConst = TryGetConst(b.Left, out long lv);
        bool rightConst = TryGetConst(b.Right, out long rv);

        if (leftConst && rightConst)
        {
            if (b.Op is BinaryOp.Div or BinaryOp.Mod && rv == 0)
                return b;

            long res = EvalBinaryOp(b.Op, lv, rv);
            _stats.ConstantsFolded++;
            if (b.ResolvedType?.IsBool == true)
                return new BoolLiteralExpr(res != 0, b.Span) { ResolvedType = C128Type.Bool };
            return MakeIntLit(res, b.ResolvedType ?? C128Type.U16, b.Span);
        }

        // Canonicalize commutative ops so constant is on the right
        if (leftConst && !rightConst && b.Op is BinaryOp.Add or BinaryOp.Mul or BinaryOp.BitAnd or BinaryOp.BitOr or BinaryOp.BitXor)
        {
            (b.Left, b.Right) = (b.Right, b.Left);
            (leftConst, rightConst) = (false, true);
            rv = lv;
        }

        var resType = b.ResolvedType ?? C128Type.U8;

        if (rightConst)
        {
            switch (b.Op)
            {
                case BinaryOp.Add or BinaryOp.Sub or BinaryOp.BitOr or BinaryOp.BitXor or BinaryOp.Shl or BinaryOp.Shr or BinaryOp.UShr when rv == 0:
                    _stats.AlgebraicSimplifications++;
                    return b.Left;

                case BinaryOp.Mul when rv == 1:
                case BinaryOp.Div when rv == 1:
                    _stats.AlgebraicSimplifications++;
                    return b.Left;

                case BinaryOp.Mul when rv == 0 && IsPure(b.Left):
                case BinaryOp.BitAnd when rv == 0 && IsPure(b.Left):
                case BinaryOp.Mod when rv == 1 && IsPure(b.Left):
                    _stats.AlgebraicSimplifications++;
                    return MakeIntLit(0, resType, b.Span);

                // Strength reduction: multiply by power of 2 -> shift left (good in all profiles)
                case BinaryOp.Mul when rv > 1 && IsPowerOfTwo(rv):
                    _stats.StrengthReductions++;
                    return new BinaryExpr(BinaryOp.Shl, b.Left, MakeIntLit(Log2(rv), C128Type.U8, b.Right.Span), b.Span)
                    {
                        ResolvedType = resType
                    };

                // Multi-instruction shift-add multiplies: enabled in Balanced (for *3) and Fast (for *3, *5, *10), skipped in Compact
                case BinaryOp.Mul when rv == 3 && _options.Profile != OptimizationProfile.Compact && IsSimplePure(b.Left):
                {
                    _stats.StrengthReductions++;
                    var sh1 = new BinaryExpr(BinaryOp.Shl, b.Left, MakeIntLit(1, C128Type.U8, b.Right.Span), b.Span) { ResolvedType = resType };
                    return new BinaryExpr(BinaryOp.Add, sh1, b.Left, b.Span) { ResolvedType = resType };
                }
                case BinaryOp.Mul when rv == 5 && _options.Profile == OptimizationProfile.Fast && IsSimplePure(b.Left):
                {
                    _stats.StrengthReductions++;
                    var sh2 = new BinaryExpr(BinaryOp.Shl, b.Left, MakeIntLit(2, C128Type.U8, b.Right.Span), b.Span) { ResolvedType = resType };
                    return new BinaryExpr(BinaryOp.Add, sh2, b.Left, b.Span) { ResolvedType = resType };
                }
                case BinaryOp.Mul when rv == 10 && _options.Profile == OptimizationProfile.Fast && IsSimplePure(b.Left):
                {
                    _stats.StrengthReductions++;
                    var sh2 = new BinaryExpr(BinaryOp.Shl, b.Left, MakeIntLit(2, C128Type.U8, b.Right.Span), b.Span) { ResolvedType = resType };
                    var mul5 = new BinaryExpr(BinaryOp.Add, sh2, b.Left, b.Span) { ResolvedType = resType };
                    return new BinaryExpr(BinaryOp.Shl, mul5, MakeIntLit(1, C128Type.U8, b.Right.Span), b.Span) { ResolvedType = resType };
                }

                // Unsigned divide by power of 2 -> shift right
                case BinaryOp.Div when rv > 1 && IsPowerOfTwo(rv) && resType.IsUnsigned:
                    _stats.StrengthReductions++;
                    return new BinaryExpr(BinaryOp.Shr, b.Left, MakeIntLit(Log2(rv), C128Type.U8, b.Right.Span), b.Span)
                    {
                        ResolvedType = resType
                    };

                // Unsigned modulo by power of 2 -> bitwise AND
                case BinaryOp.Mod when rv > 1 && IsPowerOfTwo(rv) && resType.IsUnsigned:
                    _stats.StrengthReductions++;
                    return new BinaryExpr(BinaryOp.BitAnd, b.Left, MakeIntLit(rv - 1, resType, b.Right.Span), b.Span)
                    {
                        ResolvedType = resType
                    };
            }
        }

        if (b.Left is IdentifierExpr lid && b.Right is IdentifierExpr rid &&
            ReferenceEquals(lid.ResolvedSymbol, rid.ResolvedSymbol) && lid.ResolvedSymbol is not null &&
            !lid.ResolvedSymbol.Type.IsVolatile)
        {
            if (b.Op is BinaryOp.Sub or BinaryOp.BitXor)
            {
                _stats.AlgebraicSimplifications++;
                return MakeIntLit(0, resType, b.Span);
            }
        }

        return b;
    }

    // -------------------------------------------------------------------------
    // Compile-time Constant Function Evaluator (folds methods on constants!)
    // -------------------------------------------------------------------------
    private bool TryEvaluateConstantCall(FunctionSymbol fn, List<Expr> args, out long result)
    {
        result = 0;
        if (fn.Declaration is null || fn.Type.IsVoid || args.Count != fn.Parameters.Count)
            return false;

        var argVals = new long[args.Count];
        for (int i = 0; i < args.Count; i++)
        {
            if (!TryGetConst(args[i], out argVals[i]))
                return false;
        }

        if (!IsFunctionPureForConstEval(fn))
            return false;

        int budget = 2000;
        return TryInterpretFunction(fn, argVals, ref budget, out result);
    }

    private bool IsFunctionPureForConstEval(FunctionSymbol fn)
    {
        if (fn.Declaration is null) return false;
        return IsStmtPureForConstEval(fn.Declaration.Body);
    }

    private static bool IsStmtPureForConstEval(Stmt stmt) => stmt switch
    {
        BlockStmt b => b.Statements.All(IsStmtPureForConstEval),
        VarDeclStmt v => v.Initializer is null || IsExprPureForConstEval(v.Initializer),
        ExprStmt e => IsExprPureForConstEval(e.Expression),
        IfStmt i => IsExprPureForConstEval(i.Condition) && IsStmtPureForConstEval(i.ThenBranch) && (i.ElseBranch is null || IsStmtPureForConstEval(i.ElseBranch)),
        WhileStmt w => IsExprPureForConstEval(w.Condition) && IsStmtPureForConstEval(w.Body),
        DoWhileStmt dw => IsStmtPureForConstEval(dw.Body) && IsExprPureForConstEval(dw.Condition),
        ForStmt f => (f.Initializer is null || IsStmtPureForConstEval(f.Initializer)) &&
                     (f.Condition is null || IsExprPureForConstEval(f.Condition)) &&
                     (f.Increment is null || IsExprPureForConstEval(f.Increment)) &&
                     IsStmtPureForConstEval(f.Body),
        ReturnStmt r => r.Value is null || IsExprPureForConstEval(r.Value),
        BreakStmt or ContinueStmt => true,
        _ => false
    };

    private static bool IsExprPureForConstEval(Expr expr) => expr switch
    {
        IntLiteralExpr or BoolLiteralExpr or SizeOfExpr => true,
        IdentifierExpr id => id.ResolvedSymbol is VariableSymbol vs &&
                             vs.Storage is StorageClass.Local or StorageClass.Parameter or StorageClass.Constant &&
                             !vs.Type.IsVolatile,
        UnaryExpr u => u.Op is not (UnaryOp.Deref or UnaryOp.AddressOf) && IsExprPureForConstEval(u.Operand),
        BinaryExpr b => IsExprPureForConstEval(b.Left) && IsExprPureForConstEval(b.Right),
        AssignExpr a => a.Target is IdentifierExpr { ResolvedSymbol: VariableSymbol { Storage: StorageClass.Local or StorageClass.Parameter } } &&
                        IsExprPureForConstEval(a.Value),
        TernaryExpr t => IsExprPureForConstEval(t.Condition) && IsExprPureForConstEval(t.ThenExpr) && IsExprPureForConstEval(t.ElseExpr),
        CastExpr c => IsExprPureForConstEval(c.Operand),
        CallExpr c => c.ResolvedFunction is { IsIntrinsic: false } && c.Arguments.All(IsExprPureForConstEval),
        _ => false
    };

    private enum FlowSignal { None, Return, Break, Continue }

    private bool TryInterpretFunction(FunctionSymbol fn, long[] argVals, ref int budget, out long result)
    {
        result = 0;
        var locals = new Dictionary<VariableSymbol, long>();
        for (int i = 0; i < fn.Parameters.Count; i++)
            locals[fn.Parameters[i]] = MaskToType(argVals[i], fn.Parameters[i].Type);

        if (!TryInterpretStmt(fn.Declaration!.Body, locals, ref budget, out var sig, out long retVal))
            return false;

        if (sig == FlowSignal.Return)
        {
            result = MaskToType(retVal, fn.Type);
            return true;
        }
        return false;
    }

    private bool TryInterpretStmt(Stmt stmt, Dictionary<VariableSymbol, long> locals, ref int budget, out FlowSignal signal, out long retVal)
    {
        signal = FlowSignal.None;
        retVal = 0;
        if (--budget <= 0) return false;

        switch (stmt)
        {
            case BlockStmt b:
                foreach (var s in b.Statements)
                {
                    if (!TryInterpretStmt(s, locals, ref budget, out signal, out retVal)) return false;
                    if (signal != FlowSignal.None) return true;
                }
                return true;

            case VarDeclStmt v:
                if (_model.VarDeclSymbols.TryGetValue(v, out var sym))
                {
                    long val = 0;
                    if (v.Initializer is not null && !TryInterpretExpr(v.Initializer, locals, ref budget, out val))
                        return false;
                    locals[sym] = MaskToType(val, sym.Type);
                }
                return true;

            case ExprStmt e:
                return TryInterpretExpr(e.Expression, locals, ref budget, out _);

            case IfStmt i:
                if (!TryInterpretExpr(i.Condition, locals, ref budget, out long cVal)) return false;
                if (cVal != 0) return TryInterpretStmt(i.ThenBranch, locals, ref budget, out signal, out retVal);
                if (i.ElseBranch is not null) return TryInterpretStmt(i.ElseBranch, locals, ref budget, out signal, out retVal);
                return true;

            case WhileStmt w:
                while (true)
                {
                    if (--budget <= 0) return false;
                    if (!TryInterpretExpr(w.Condition, locals, ref budget, out long wc)) return false;
                    if (wc == 0) break;
                    if (!TryInterpretStmt(w.Body, locals, ref budget, out var ws, out retVal)) return false;
                    if (ws == FlowSignal.Return) { signal = FlowSignal.Return; return true; }
                    if (ws == FlowSignal.Break) break;
                }
                return true;

            case ForStmt f:
                if (f.Initializer is not null && !TryInterpretStmt(f.Initializer, locals, ref budget, out _, out _)) return false;
                while (true)
                {
                    if (--budget <= 0) return false;
                    if (f.Condition is not null)
                    {
                        if (!TryInterpretExpr(f.Condition, locals, ref budget, out long fc)) return false;
                        if (fc == 0) break;
                    }
                    if (!TryInterpretStmt(f.Body, locals, ref budget, out var fs, out retVal)) return false;
                    if (fs == FlowSignal.Return) { signal = FlowSignal.Return; return true; }
                    if (fs == FlowSignal.Break) break;
                    if (f.Increment is not null && !TryInterpretExpr(f.Increment, locals, ref budget, out _)) return false;
                }
                return true;

            case ReturnStmt r:
                if (r.Value is not null && !TryInterpretExpr(r.Value, locals, ref budget, out retVal)) return false;
                signal = FlowSignal.Return;
                return true;

            case BreakStmt:
                signal = FlowSignal.Break;
                return true;

            case ContinueStmt:
                signal = FlowSignal.Continue;
                return true;

            default:
                return false;
        }
    }

    private bool TryInterpretExpr(Expr expr, Dictionary<VariableSymbol, long> locals, ref int budget, out long value)
    {
        value = 0;
        if (--budget <= 0) return false;

        switch (expr)
        {
            case IntLiteralExpr il: value = il.Value; return true;
            case BoolLiteralExpr bl: value = bl.Value ? 1 : 0; return true;
            case IdentifierExpr id when id.ResolvedSymbol is VariableSymbol vs:
                if (vs.Storage == StorageClass.Constant && vs.CompileTimeValue.HasValue) { value = vs.CompileTimeValue.Value; return true; }
                return locals.TryGetValue(vs, out value);

            case UnaryExpr u:
                if (u.Op is UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.PostInc or UnaryOp.PostDec)
                {
                    if (u.Operand is not IdentifierExpr { ResolvedSymbol: VariableSymbol uvs } || !locals.TryGetValue(uvs, out long cur))
                        return false;
                    long next = MaskToType(cur + (u.Op is UnaryOp.PreInc or UnaryOp.PostInc ? 1 : -1), uvs.Type);
                    locals[uvs] = next;
                    value = u.Op is UnaryOp.PostInc or UnaryOp.PostDec ? cur : next;
                    return true;
                }
                if (!TryInterpretExpr(u.Operand, locals, ref budget, out long uv)) return false;
                value = u.Op switch
                {
                    UnaryOp.Negate => -uv,
                    UnaryOp.BitNot => ~uv,
                    UnaryOp.LogNot => uv == 0 ? 1 : 0,
                    _ => uv
                };
                return true;

            case BinaryExpr b:
                if (b.Op == BinaryOp.LogAnd)
                {
                    if (!TryInterpretExpr(b.Left, locals, ref budget, out long la)) return false;
                    if (la == 0) { value = 0; return true; }
                    if (!TryInterpretExpr(b.Right, locals, ref budget, out long ra)) return false;
                    value = ra != 0 ? 1 : 0;
                    return true;
                }
                if (b.Op == BinaryOp.LogOr)
                {
                    if (!TryInterpretExpr(b.Left, locals, ref budget, out long lo)) return false;
                    if (lo != 0) { value = 1; return true; }
                    if (!TryInterpretExpr(b.Right, locals, ref budget, out long ro)) return false;
                    value = ro != 0 ? 1 : 0;
                    return true;
                }
                if (!TryInterpretExpr(b.Left, locals, ref budget, out long lv) ||
                    !TryInterpretExpr(b.Right, locals, ref budget, out long rv)) return false;
                if (b.Op is BinaryOp.Div or BinaryOp.Mod && rv == 0) return false;
                value = EvalBinaryOp(b.Op, lv, rv);
                if (b.ResolvedType is not null && b.ResolvedType.IsInteger)
                    value = MaskToType(value, b.ResolvedType);
                return true;

            case AssignExpr a:
                if (a.Target is not IdentifierExpr { ResolvedSymbol: VariableSymbol avs }) return false;
                if (!TryInterpretExpr(a.Value, locals, ref budget, out long rhs)) return false;
                if (a.CompoundOp is not null)
                {
                    if (!locals.TryGetValue(avs, out long cur)) return false;
                    if (a.CompoundOp is BinaryOp.Div or BinaryOp.Mod && rhs == 0) return false;
                    rhs = EvalBinaryOp(a.CompoundOp.Value, cur, rhs);
                }
                value = MaskToType(rhs, avs.Type);
                locals[avs] = value;
                return true;

            case TernaryExpr t:
                if (!TryInterpretExpr(t.Condition, locals, ref budget, out long tc)) return false;
                return TryInterpretExpr(tc != 0 ? t.ThenExpr : t.ElseExpr, locals, ref budget, out value);

            case CastExpr cs:
                if (!TryInterpretExpr(cs.Operand, locals, ref budget, out long cv)) return false;
                value = cs.ResolvedType is not null ? MaskToType(cv, cs.ResolvedType) : cv;
                return true;

            case CallExpr call when call.ResolvedFunction is { IsIntrinsic: false } callee:
                if (!IsFunctionPureForConstEval(callee) || call.Arguments.Count != callee.Parameters.Count) return false;
                var cArgs = new long[call.Arguments.Count];
                for (int i = 0; i < call.Arguments.Count; i++)
                    if (!TryInterpretExpr(call.Arguments[i], locals, ref budget, out cArgs[i])) return false;
                return TryInterpretFunction(callee, cArgs, ref budget, out value);

            default:
                return false;
        }
    }

    // -------------------------------------------------------------------------
    // Selective Function Inlining (where applicable, NOT everywhere)
    // -------------------------------------------------------------------------
    private bool ShouldInlineExprFunction(FunctionSymbol fn, Expr returnExpr)
    {
        if (fn.Declaration is null || fn == _model.MainFunction || fn.Declaration.IsNoInline || _recursiveFunctions.Contains(fn))
            return false;

        int cost = CountExprNodes(returnExpr);
        int maxNodes = _options.Profile switch
        {
            OptimizationProfile.Compact => fn.Declaration.IsInlineHint ? 8 : 5,
            OptimizationProfile.Balanced => fn.Declaration.IsInlineHint ? 24 : 12,
            OptimizationProfile.Fast => fn.Declaration.IsInlineHint ? 48 : 28,
            _ => 12
        };

        // Always inline tiny single-use non-recursive helpers
        if (fn.CallCount == 1 && cost <= maxNodes * 2)
            return true;

        return cost <= maxNodes;
    }

    private bool TryInlineExprCall(FunctionSymbol fn, List<Expr> args, Diagnostics.SourceSpan callSpan, out Expr inlined)
    {
        inlined = null!;
        if (fn.Declaration is null || fn.Declaration.Body.Statements.Count != 1 ||
            fn.Declaration.Body.Statements[0] is not ReturnStmt { Value: not null } ret ||
            args.Count != fn.Parameters.Count)
            return false;

        if (!ShouldInlineExprFunction(fn, ret.Value))
            return false;

        // Safety: do not duplicate side-effecting arguments (only substitute if arg is pure or referenced <= 1 time)
        var paramMap = new Dictionary<VariableSymbol, Expr>();
        for (int i = 0; i < fn.Parameters.Count; i++)
        {
            int uses = CountSymbolUses(ret.Value, fn.Parameters[i]);
            if (uses > 1 && !IsSimplePure(args[i]) && !TryGetConst(args[i], out _))
                return false;
            paramMap[fn.Parameters[i]] = args[i];
        }

        inlined = CloneAndSubstituteExpr(ret.Value, paramMap, callSpan);
        return true;
    }

    private bool TryInlineVoidCall(CallExpr call, out BlockStmt inlinedBlock)
    {
        inlinedBlock = null!;
        if (call.ResolvedFunction is not { IsIntrinsic: false } fn || fn.Declaration is null || !fn.Type.IsVoid)
            return false;
        if (fn == _model.MainFunction || fn.Declaration.IsNoInline || _recursiveFunctions.Contains(fn))
            return false;
        if (fn.Locals.Count > 0 || call.Arguments.Count != fn.Parameters.Count)
            return false;

        int stmts = fn.Declaration.Body.Statements.Count;
        int maxStmts = _options.Profile switch
        {
            OptimizationProfile.Compact => fn.Declaration.IsInlineHint ? 2 : (fn.CallCount == 1 ? 3 : 1),
            OptimizationProfile.Balanced => fn.Declaration.IsInlineHint ? 6 : (fn.CallCount == 1 ? 8 : 3),
            OptimizationProfile.Fast => fn.Declaration.IsInlineHint ? 12 : 8,
            _ => 3
        };
        if (stmts == 0 || stmts > maxStmts || ContainsEarlyReturn(fn.Declaration.Body))
            return false;

        var paramMap = new Dictionary<VariableSymbol, Expr>();
        for (int i = 0; i < fn.Parameters.Count; i++)
        {
            if (!IsSimplePure(call.Arguments[i]) && !TryGetConst(call.Arguments[i], out _))
                return false;
            paramMap[fn.Parameters[i]] = call.Arguments[i];
        }

        var cloned = new List<Stmt>(stmts);
        foreach (var s in fn.Declaration.Body.Statements)
        {
            if (s is ReturnStmt) continue;
            cloned.Add(CloneAndSubstituteStmt(s, paramMap));
        }
        inlinedBlock = new BlockStmt(cloned, call.Span);
        return true;
    }

    // -------------------------------------------------------------------------
    // Fast-profile Small Constant-Loop Unrolling
    // -------------------------------------------------------------------------
    private bool TryUnrollForLoop(ForStmt f, out BlockStmt unrolled)
    {
        unrolled = null!;
        if (f.Initializer is not VarDeclStmt { Initializer: IntLiteralExpr startLit } initDecl ||
            !_model.VarDeclSymbols.TryGetValue(initDecl, out var loopVar))
            return false;

        if (f.Condition is not BinaryExpr { Op: BinaryOp.Lt or BinaryOp.Le } cond ||
            cond.Left is not IdentifierExpr lid || !ReferenceEquals(lid.ResolvedSymbol, loopVar) ||
            cond.Right is not IntLiteralExpr endLit)
            return false;

        if (f.Increment is not UnaryExpr { Op: UnaryOp.PreInc or UnaryOp.PostInc } inc ||
            inc.Operand is not IdentifierExpr iid || !ReferenceEquals(iid.ResolvedSymbol, loopVar))
            return false;

        long start = startLit.Value;
        long end = cond.Op == BinaryOp.Lt ? endLit.Value : endLit.Value + 1;
        long trips = end - start;
        if (trips <= 0 || trips > 8) return false;

        // Only unroll small bodies without break/continue/return/var-decls or writes to loopVar
        var bodyStmts = f.Body is BlockStmt b ? b.Statements : new List<Stmt> { f.Body };
        if (bodyStmts.Count == 0 || bodyStmts.Count > 4) return false;
        if (bodyStmts.Any(s => ContainsControlJumpOrDecl(s) || ModifiesSymbol(s, loopVar))) return false;

        var outStmts = new List<Stmt>((int)(trips * bodyStmts.Count));
        for (long i = start; i < end; i++)
        {
            var map = new Dictionary<VariableSymbol, Expr>
            {
                [loopVar] = MakeIntLit(i, loopVar.Type, f.Span)
            };
            foreach (var s in bodyStmts)
                outStmts.Add(CloneAndSubstituteStmt(s, map));
        }

        unrolled = new BlockStmt(outStmts, f.Span);
        return true;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    private Expr CloneAndSubstituteExpr(Expr expr, Dictionary<VariableSymbol, Expr> map, Diagnostics.SourceSpan? overrideSpan = null)
    {
        var span = overrideSpan ?? expr.Span;
        switch (expr)
        {
            case IntLiteralExpr il: return new IntLiteralExpr(il.Value, span) { ResolvedType = il.ResolvedType };
            case BoolLiteralExpr bl: return new BoolLiteralExpr(bl.Value, span) { ResolvedType = bl.ResolvedType };
            case StringLiteralExpr sl: return new StringLiteralExpr(sl.Value, sl.IsScreenCode, span) { ResolvedType = sl.ResolvedType };
            case IdentifierExpr id:
                if (id.ResolvedSymbol is VariableSymbol vs && map.TryGetValue(vs, out var repl))
                    return CloneAndSubstituteExpr(repl, new Dictionary<VariableSymbol, Expr>(), span);
                return new IdentifierExpr(id.Name, span) { ResolvedSymbol = id.ResolvedSymbol, ResolvedType = id.ResolvedType };
            case UnaryExpr u:
                return new UnaryExpr(u.Op, CloneAndSubstituteExpr(u.Operand, map), span) { ResolvedType = u.ResolvedType };
            case BinaryExpr b:
                return new BinaryExpr(b.Op, CloneAndSubstituteExpr(b.Left, map), CloneAndSubstituteExpr(b.Right, map), span) { ResolvedType = b.ResolvedType };
            case AssignExpr a:
                return new AssignExpr(CloneAndSubstituteExpr(a.Target, map), a.CompoundOp, CloneAndSubstituteExpr(a.Value, map), span) { ResolvedType = a.ResolvedType };
            case TernaryExpr t:
                return new TernaryExpr(CloneAndSubstituteExpr(t.Condition, map), CloneAndSubstituteExpr(t.ThenExpr, map), CloneAndSubstituteExpr(t.ElseExpr, map), span) { ResolvedType = t.ResolvedType };
            case CallExpr c:
                return new CallExpr(c.Callee, c.Arguments.Select(a => CloneAndSubstituteExpr(a, map)).ToList(), span)
                {
                    ResolvedFunction = c.ResolvedFunction,
                    ResolvedType = c.ResolvedType
                };
            case IndexExpr idx:
                return new IndexExpr(CloneAndSubstituteExpr(idx.Target, map), CloneAndSubstituteExpr(idx.Index, map), span) { ResolvedType = idx.ResolvedType };
            case MemberExpr m:
                return new MemberExpr(CloneAndSubstituteExpr(m.Target, map), m.MemberName, m.IsPointerArrow, span)
                {
                    ResolvedFieldOffset = m.ResolvedFieldOffset,
                    ResolvedConstValue = m.ResolvedConstValue,
                    ResolvedStaticSymbol = m.ResolvedStaticSymbol,
                    ResolvedType = m.ResolvedType
                };
            case CastExpr cs:
                return new CastExpr(cs.TargetType, CloneAndSubstituteExpr(cs.Operand, map), span) { ResolvedType = cs.ResolvedType };
            default:
                return expr;
        }
    }

    private Stmt CloneAndSubstituteStmt(Stmt stmt, Dictionary<VariableSymbol, Expr> map) => stmt switch
    {
        BlockStmt b => new BlockStmt(b.Statements.Select(s => CloneAndSubstituteStmt(s, map)).ToList(), b.Span),
        ExprStmt e => new ExprStmt(CloneAndSubstituteExpr(e.Expression, map), e.Span),
        IfStmt i => new IfStmt(CloneAndSubstituteExpr(i.Condition, map), CloneAndSubstituteStmt(i.ThenBranch, map),
            i.ElseBranch is not null ? CloneAndSubstituteStmt(i.ElseBranch, map) : null, i.Span),
        AsmStmt a => CloneAsmStmt(a),
        _ => stmt
    };

    private static AsmStmt CloneAsmStmt(AsmStmt a)
    {
        var copy = new AsmStmt(a.Source, a.Span);
        foreach (var kv in a.VisibleSymbols) copy.VisibleSymbols[kv.Key] = kv.Value;
        return copy;
    }

    private static int CountExprNodes(Expr e) => e switch
    {
        BinaryExpr b => 1 + CountExprNodes(b.Left) + CountExprNodes(b.Right),
        UnaryExpr u => 1 + CountExprNodes(u.Operand),
        TernaryExpr t => 1 + CountExprNodes(t.Condition) + CountExprNodes(t.ThenExpr) + CountExprNodes(t.ElseExpr),
        CallExpr c => 2 + c.Arguments.Sum(CountExprNodes),
        IndexExpr idx => 1 + CountExprNodes(idx.Target) + CountExprNodes(idx.Index),
        CastExpr cs => CountExprNodes(cs.Operand),
        _ => 1
    };

    private static int CountSymbolUses(Expr e, VariableSymbol sym) => e switch
    {
        IdentifierExpr id => ReferenceEquals(id.ResolvedSymbol, sym) ? 1 : 0,
        BinaryExpr b => CountSymbolUses(b.Left, sym) + CountSymbolUses(b.Right, sym),
        UnaryExpr u => CountSymbolUses(u.Operand, sym),
        TernaryExpr t => CountSymbolUses(t.Condition, sym) + CountSymbolUses(t.ThenExpr, sym) + CountSymbolUses(t.ElseExpr, sym),
        CallExpr c => c.Arguments.Sum(a => CountSymbolUses(a, sym)),
        IndexExpr idx => CountSymbolUses(idx.Target, sym) + CountSymbolUses(idx.Index, sym),
        CastExpr cs => CountSymbolUses(cs.Operand, sym),
        _ => 0
    };

    private static bool ContainsEarlyReturn(BlockStmt body)
    {
        for (int i = 0; i < body.Statements.Count; i++)
        {
            var s = body.Statements[i];
            if (s is ReturnStmt && i < body.Statements.Count - 1) return true;
            if (s is IfStmt or WhileStmt or DoWhileStmt or ForStmt or SwitchStmt) return true;
        }
        return false;
    }

    private static bool ContainsVarDecl(BlockStmt b) => b.Statements.Any(s => s is VarDeclStmt);

    private static bool ContainsControlJumpOrDecl(Stmt s) => s switch
    {
        ReturnStmt or BreakStmt or ContinueStmt or VarDeclStmt => true,
        BlockStmt b => b.Statements.Any(ContainsControlJumpOrDecl),
        IfStmt i => ContainsControlJumpOrDecl(i.ThenBranch) || (i.ElseBranch is not null && ContainsControlJumpOrDecl(i.ElseBranch)),
        WhileStmt or DoWhileStmt or ForStmt or SwitchStmt => true,
        _ => false
    };

    private static bool ModifiesSymbol(Stmt s, VariableSymbol sym) => s switch
    {
        BlockStmt b => b.Statements.Any(x => ModifiesSymbol(x, sym)),
        ExprStmt e => ModifiesSymbolExpr(e.Expression, sym),
        IfStmt i => ModifiesSymbolExpr(i.Condition, sym) || ModifiesSymbol(i.ThenBranch, sym) || (i.ElseBranch is not null && ModifiesSymbol(i.ElseBranch, sym)),
        _ => false
    };

    private static bool ModifiesSymbolExpr(Expr e, VariableSymbol sym) => e switch
    {
        AssignExpr a => (a.Target is IdentifierExpr id && ReferenceEquals(id.ResolvedSymbol, sym)) || ModifiesSymbolExpr(a.Value, sym),
        UnaryExpr u when u.Op is UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.PostInc or UnaryOp.PostDec
            => u.Operand is IdentifierExpr id && ReferenceEquals(id.ResolvedSymbol, sym),
        BinaryExpr b => ModifiesSymbolExpr(b.Left, sym) || ModifiesSymbolExpr(b.Right, sym),
        CallExpr c => c.Arguments.Any(a => ModifiesSymbolExpr(a, sym)),
        _ => false
    };

    private bool CanTrackConstant(VariableSymbol sym) =>
        sym.Storage is StorageClass.Local or StorageClass.Parameter &&
        !sym.Type.IsVolatile && !sym.Type.IsArray && !sym.Type.IsStruct &&
        !_addressTaken.Contains(sym);

    private static void MergeEnv(Dictionary<VariableSymbol, long> target, Dictionary<VariableSymbol, long> a, Dictionary<VariableSymbol, long> b)
    {
        var keys = target.Keys.Union(a.Keys).ToList();
        target.Clear();
        foreach (var k in keys)
        {
            if (a.TryGetValue(k, out long av) && b.TryGetValue(k, out long bv) && av == bv)
                target[k] = av;
        }
    }

    private static void InvalidateGlobals(Dictionary<VariableSymbol, long> env)
    {
        foreach (var k in env.Keys.Where(v => v.Storage == StorageClass.Global).ToList())
            env.Remove(k);
    }

    private static void InvalidateModified(Stmt stmt, Dictionary<VariableSymbol, long> env)
    {
        switch (stmt)
        {
            case BlockStmt b: foreach (var s in b.Statements) InvalidateModified(s, env); break;
            case ExprStmt e: InvalidateModifiedExpr(e.Expression, env); break;
            case IfStmt i:
                InvalidateModifiedExpr(i.Condition, env);
                InvalidateModified(i.ThenBranch, env);
                if (i.ElseBranch is not null) InvalidateModified(i.ElseBranch, env);
                break;
            case WhileStmt w: InvalidateModifiedExpr(w.Condition, env); InvalidateModified(w.Body, env); break;
            case DoWhileStmt dw: InvalidateModified(dw.Body, env); InvalidateModifiedExpr(dw.Condition, env); break;
            case ForStmt f:
                if (f.Initializer is not null) InvalidateModified(f.Initializer, env);
                if (f.Condition is not null) InvalidateModifiedExpr(f.Condition, env);
                if (f.Increment is not null) InvalidateModifiedExpr(f.Increment, env);
                InvalidateModified(f.Body, env);
                break;
            case AsmStmt: env.Clear(); break;
        }
    }

    private static void InvalidateModifiedExpr(Expr expr, Dictionary<VariableSymbol, long> env)
    {
        switch (expr)
        {
            case AssignExpr a:
                if (a.Target is IdentifierExpr { ResolvedSymbol: VariableSymbol vs }) env.Remove(vs);
                InvalidateModifiedExpr(a.Value, env);
                break;
            case UnaryExpr u when u.Op is UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.PostInc or UnaryOp.PostDec:
                if (u.Operand is IdentifierExpr { ResolvedSymbol: VariableSymbol uvs }) env.Remove(uvs);
                break;
            case BinaryExpr b: InvalidateModifiedExpr(b.Left, env); InvalidateModifiedExpr(b.Right, env); break;
            case CallExpr c:
                foreach (var a in c.Arguments) InvalidateModifiedExpr(a, env);
                InvalidateGlobals(env);
                break;
        }
    }

    private void CollectAddressTaken(CompilationUnit unit)
    {
        foreach (var f in unit.Functions) CollectAddressTakenStmt(f.Body);
        foreach (var ev in unit.Events) CollectAddressTakenStmt(ev.Body);
    }

    private void CollectAddressTakenStmt(Stmt s)
    {
        switch (s)
        {
            case BlockStmt b: foreach (var x in b.Statements) CollectAddressTakenStmt(x); break;
            case VarDeclStmt v when v.Initializer is not null: CollectAddressTakenExpr(v.Initializer); break;
            case ExprStmt e: CollectAddressTakenExpr(e.Expression); break;
            case IfStmt i:
                CollectAddressTakenExpr(i.Condition); CollectAddressTakenStmt(i.ThenBranch);
                if (i.ElseBranch is not null) CollectAddressTakenStmt(i.ElseBranch);
                break;
            case WhileStmt w: CollectAddressTakenExpr(w.Condition); CollectAddressTakenStmt(w.Body); break;
            case DoWhileStmt dw: CollectAddressTakenStmt(dw.Body); CollectAddressTakenExpr(dw.Condition); break;
            case ForStmt f:
                if (f.Initializer is not null) CollectAddressTakenStmt(f.Initializer);
                if (f.Condition is not null) CollectAddressTakenExpr(f.Condition);
                if (f.Increment is not null) CollectAddressTakenExpr(f.Increment);
                CollectAddressTakenStmt(f.Body);
                break;
            case ReturnStmt r when r.Value is not null: CollectAddressTakenExpr(r.Value); break;
        }
    }

    private void CollectAddressTakenExpr(Expr e)
    {
        switch (e)
        {
            case UnaryExpr { Op: UnaryOp.AddressOf, Operand: IdentifierExpr { ResolvedSymbol: VariableSymbol vs } }:
                _addressTaken.Add(vs);
                break;
            case UnaryExpr u: CollectAddressTakenExpr(u.Operand); break;
            case BinaryExpr b: CollectAddressTakenExpr(b.Left); CollectAddressTakenExpr(b.Right); break;
            case AssignExpr a: CollectAddressTakenExpr(a.Target); CollectAddressTakenExpr(a.Value); break;
            case CallExpr c: foreach (var a in c.Arguments) CollectAddressTakenExpr(a); break;
            case TernaryExpr t: CollectAddressTakenExpr(t.Condition); CollectAddressTakenExpr(t.ThenExpr); CollectAddressTakenExpr(t.ElseExpr); break;
            case CastExpr cs: CollectAddressTakenExpr(cs.Operand); break;
        }
    }

    private void DetectRecursiveFunctions()
    {
        var graph = new Dictionary<FunctionSymbol, HashSet<FunctionSymbol>>();
        foreach (var fn in _model.UserFunctions)
        {
            var set = new HashSet<FunctionSymbol>();
            if (fn.Declaration is not null) CollectCallsStmt(fn.Declaration.Body, set);
            graph[fn] = set;
        }
        foreach (var fn in _model.UserFunctions)
        {
            var visited = new HashSet<FunctionSymbol>();
            var stack = new Stack<FunctionSymbol>(graph[fn]);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == fn) { _recursiveFunctions.Add(fn); break; }
                if (!visited.Add(cur)) continue;
                if (graph.TryGetValue(cur, out var next))
                    foreach (var n in next) stack.Push(n);
            }
        }
    }

    private void RecomputeReachability()
    {
        foreach (var fn in _model.UserFunctions) fn.IsReachableFromMain = false;
        var queue = new Queue<FunctionSymbol>();
        if (_model.MainFunction is not null)
        {
            _model.MainFunction.IsReachableFromMain = true;
            queue.Enqueue(_model.MainFunction);
        }
        foreach (var ev in _model.Events)
        {
            var calls = new HashSet<FunctionSymbol>();
            CollectCallsStmt(ev.Body, calls);
            foreach (var c in calls)
                if (!c.IsReachableFromMain) { c.IsReachableFromMain = true; queue.Enqueue(c); }
        }
        while (queue.Count > 0)
        {
            var fn = queue.Dequeue();
            if (fn.Declaration is null) continue;
            var calls = new HashSet<FunctionSymbol>();
            CollectCallsStmt(fn.Declaration.Body, calls);
            foreach (var c in calls)
                if (!c.IsReachableFromMain) { c.IsReachableFromMain = true; queue.Enqueue(c); }
        }
    }

    private void CollectCallsStmt(Stmt stmt, HashSet<FunctionSymbol> set)
    {
        switch (stmt)
        {
            case BlockStmt b: foreach (var s in b.Statements) CollectCallsStmt(s, set); break;
            case VarDeclStmt v when v.Initializer is not null: CollectCallsExpr(v.Initializer, set); break;
            case ExprStmt e: CollectCallsExpr(e.Expression, set); break;
            case IfStmt i:
                CollectCallsExpr(i.Condition, set); CollectCallsStmt(i.ThenBranch, set);
                if (i.ElseBranch is not null) CollectCallsStmt(i.ElseBranch, set);
                break;
            case WhileStmt w: CollectCallsExpr(w.Condition, set); CollectCallsStmt(w.Body, set); break;
            case DoWhileStmt dw: CollectCallsStmt(dw.Body, set); CollectCallsExpr(dw.Condition, set); break;
            case ForStmt f:
                if (f.Initializer is not null) CollectCallsStmt(f.Initializer, set);
                if (f.Condition is not null) CollectCallsExpr(f.Condition, set);
                if (f.Increment is not null) CollectCallsExpr(f.Increment, set);
                CollectCallsStmt(f.Body, set);
                break;
            case SwitchStmt sw:
                CollectCallsExpr(sw.Expression, set);
                foreach (var c in sw.Cases) foreach (var s in c.Statements) CollectCallsStmt(s, set);
                break;
            case ReturnStmt r when r.Value is not null: CollectCallsExpr(r.Value, set); break;
            case AsmStmt asm:
                foreach (var fn in _model.UserFunctions)
                    if (asm.Source.Contains(fn.Name, StringComparison.Ordinal))
                        set.Add(fn);
                break;
        }
    }

    private static void CollectCallsExpr(Expr expr, HashSet<FunctionSymbol> set)
    {
        switch (expr)
        {
            case CallExpr c:
                if (c.ResolvedFunction is { IsIntrinsic: false }) set.Add(c.ResolvedFunction);
                foreach (var a in c.Arguments) CollectCallsExpr(a, set);
                break;
            case UnaryExpr u: CollectCallsExpr(u.Operand, set); break;
            case BinaryExpr b: CollectCallsExpr(b.Left, set); CollectCallsExpr(b.Right, set); break;
            case AssignExpr a: CollectCallsExpr(a.Target, set); CollectCallsExpr(a.Value, set); break;
            case TernaryExpr t: CollectCallsExpr(t.Condition, set); CollectCallsExpr(t.ThenExpr, set); CollectCallsExpr(t.ElseExpr, set); break;
            case IndexExpr idx: CollectCallsExpr(idx.Target, set); CollectCallsExpr(idx.Index, set); break;
            case MemberExpr m: CollectCallsExpr(m.Target, set); break;
            case CastExpr cs: CollectCallsExpr(cs.Operand, set); break;
        }
    }

    private static bool EndsWithBreakOrReturn(List<Stmt> stmts) =>
        stmts.Count > 0 && stmts[stmts.Count - 1] is BreakStmt or ReturnStmt;

    private static long EvalBinaryOp(BinaryOp op, long lv, long rv) => op switch
    {
        BinaryOp.Add => lv + rv,
        BinaryOp.Sub => lv - rv,
        BinaryOp.Mul => lv * rv,
        BinaryOp.Div => lv / rv,
        BinaryOp.Mod => lv % rv,
        BinaryOp.BitAnd => lv & rv,
        BinaryOp.BitOr => lv | rv,
        BinaryOp.BitXor => lv ^ rv,
        BinaryOp.Shl => lv << (int)rv,
        BinaryOp.Shr => lv >> (int)rv,
        BinaryOp.UShr => (long)((ulong)(lv & 0xFFFF) >> (int)rv),
        BinaryOp.Eq => lv == rv ? 1 : 0,
        BinaryOp.Ne => lv != rv ? 1 : 0,
        BinaryOp.Lt => lv < rv ? 1 : 0,
        BinaryOp.Le => lv <= rv ? 1 : 0,
        BinaryOp.Gt => lv > rv ? 1 : 0,
        BinaryOp.Ge => lv >= rv ? 1 : 0,
        BinaryOp.LogAnd => (lv != 0 && rv != 0) ? 1 : 0,
        BinaryOp.LogOr => (lv != 0 || rv != 0) ? 1 : 0,
        _ => 0
    };

    private static long MaskToType(long value, C128Type type) => type.Primitive switch
    {
        PrimitiveKind.Bool => value != 0 ? 1 : 0,
        PrimitiveKind.U8 => value & 0xFF,
        PrimitiveKind.I8 => (sbyte)value,
        PrimitiveKind.U16 => value & 0xFFFF,
        PrimitiveKind.I16 => (short)value,
        _ => value & 0xFFFF
    };

    private static bool TryGetConst(Expr expr, out long value)
    {
        if (expr is IntLiteralExpr il) { value = il.Value; return true; }
        if (expr is BoolLiteralExpr bl) { value = bl.Value ? 1 : 0; return true; }
        value = 0;
        return false;
    }

    private static IntLiteralExpr MakeIntLit(long value, C128Type type, Diagnostics.SourceSpan span)
        => new(value, span) { ResolvedType = type.Unqualified() };

    private static bool IsPowerOfTwo(long n) => n > 0 && (n & (n - 1)) == 0;
    private static int Log2(long n) { int p = 0; while ((n >>= 1) > 0) p++; return p; }
    private static bool IsVolatile(Expr e) => e.ResolvedType?.IsVolatile == true;
    private static bool IsSimplePure(Expr e) => e is IdentifierExpr id && id.ResolvedSymbol?.Type.IsVolatile != true;

    private static bool IsPure(Expr e) => e switch
    {
        IntLiteralExpr or BoolLiteralExpr or StringLiteralExpr or SizeOfExpr => true,
        IdentifierExpr id => id.ResolvedSymbol?.Type.IsVolatile != true,
        BinaryExpr b => IsPure(b.Left) && IsPure(b.Right),
        UnaryExpr u => u.Op is not (UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.PostInc or UnaryOp.PostDec or UnaryOp.Deref) && IsPure(u.Operand),
        CastExpr c => IsPure(c.Operand),
        _ => false
    };
}
