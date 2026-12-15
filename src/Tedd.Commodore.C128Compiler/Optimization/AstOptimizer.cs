using System;
using System.Collections.Generic;
using Tedd.Commodore.C128Compiler.Semantics;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler.Optimization;

/// <summary>
/// High-level AST optimizer performing constant folding, algebraic simplification,
/// 6502-targeted strength reduction (mul/div/mod by powers of two and small constants),
/// and dead code / dead branch elimination.
/// </summary>
internal sealed class AstOptimizer
{
    private readonly SemanticAnalyzer _sema;
    private readonly SemanticModel _model;
    private readonly OptimizationStats _stats;

    public AstOptimizer(SemanticAnalyzer sema, SemanticModel model, OptimizationStats stats)
    {
        _sema = sema;
        _model = model;
        _stats = stats;
    }

    public void Optimize(CompilationUnit unit)
    {
        foreach (var fn in _model.UserFunctions)
        {
            if (!fn.IsReachableFromMain && fn.Name != "main")
            {
                _stats.DeadFunctionsRemoved++;
                continue;
            }
            if (fn.Declaration is not null)
                OptimizeBlock(fn.Declaration.Body);
        }
    }

    private void OptimizeBlock(BlockStmt block)
    {
        var stmts = block.Statements;
        for (int i = 0; i < stmts.Count; i++)
        {
            stmts[i] = OptimizeStmt(stmts[i]);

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

    private Stmt OptimizeStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case BlockStmt b:
                OptimizeBlock(b);
                return b;

            case VarDeclStmt v:
                if (v.Initializer is not null)
                    v.Initializer = OptimizeExpr(v.Initializer);
                return v;

            case ExprStmt e:
                e.Expression = OptimizeExpr(e.Expression);
                return e;

            case IfStmt i:
                i.Condition = OptimizeExpr(i.Condition);
                i.ThenBranch = OptimizeStmt(i.ThenBranch);
                if (i.ElseBranch is not null)
                    i.ElseBranch = OptimizeStmt(i.ElseBranch);

                if (TryGetConst(i.Condition, out long condVal))
                {
                    _stats.DeadStatementsRemoved++;
                    if (condVal != 0)
                        return i.ThenBranch;
                    return i.ElseBranch ?? new BlockStmt(new List<Stmt>(), i.Span);
                }
                return i;

            case WhileStmt w:
                w.Condition = OptimizeExpr(w.Condition);
                w.Body = OptimizeStmt(w.Body);
                if (TryGetConst(w.Condition, out long wVal) && wVal == 0)
                {
                    _stats.DeadStatementsRemoved++;
                    return new BlockStmt(new List<Stmt>(), w.Span);
                }
                return w;

            case DoWhileStmt dw:
                dw.Body = OptimizeStmt(dw.Body);
                dw.Condition = OptimizeExpr(dw.Condition);
                return dw;

            case ForStmt f:
                if (f.Initializer is not null) f.Initializer = OptimizeStmt(f.Initializer);
                if (f.Condition is not null) f.Condition = OptimizeExpr(f.Condition);
                if (f.Increment is not null) f.Increment = OptimizeExpr(f.Increment);
                f.Body = OptimizeStmt(f.Body);
                return f;

            case SwitchStmt sw:
                sw.Expression = OptimizeExpr(sw.Expression);
                foreach (var c in sw.Cases)
                {
                    if (c.MatchExpr is not null) c.MatchExpr = OptimizeExpr(c.MatchExpr);
                    for (int idx = 0; idx < c.Statements.Count; idx++)
                        c.Statements[idx] = OptimizeStmt(c.Statements[idx]);
                }
                return sw;

            case ReturnStmt r:
                if (r.Value is not null) r.Value = OptimizeExpr(r.Value);
                return r;

            default:
                return stmt;
        }
    }

    private Expr OptimizeExpr(Expr expr)
    {
        switch (expr)
        {
            case IdentifierExpr id when id.ResolvedSymbol is VariableSymbol { Storage: StorageClass.Constant, CompileTimeValue: not null } cv:
                _stats.ConstantsFolded++;
                return MakeIntLit(cv.CompileTimeValue.Value, id.ResolvedType ?? cv.Type, id.Span);

            case SizeOfExpr sz:
                _stats.ConstantsFolded++;
                return MakeIntLit(_sema.ResolveType(sz.TargetType).SizeBytes, C128Type.U16, sz.Span);

            case UnaryExpr u:
                u.Operand = OptimizeExpr(u.Operand);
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
                // Double negation / double bitwise NOT
                if (u.Op == UnaryOp.BitNot && u.Operand is UnaryExpr { Op: UnaryOp.BitNot } innerNot)
                {
                    _stats.AlgebraicSimplifications++;
                    return innerNot.Operand;
                }
                return u;

            case BinaryExpr b:
                return OptimizeBinary(b);

            case AssignExpr a:
                a.Target = OptimizeExpr(a.Target);
                a.Value = OptimizeExpr(a.Value);
                // Simplify compound assignment with identity (e.g. x += 0)
                if (a.CompoundOp is BinaryOp.Add or BinaryOp.Sub or BinaryOp.BitOr or BinaryOp.BitXor or BinaryOp.Shl or BinaryOp.Shr
                    && TryGetConst(a.Value, out long av) && av == 0 && !IsVolatile(a.Target))
                {
                    _stats.AlgebraicSimplifications++;
                    return a.Target;
                }
                return a;

            case TernaryExpr t:
                t.Condition = OptimizeExpr(t.Condition);
                t.ThenExpr = OptimizeExpr(t.ThenExpr);
                t.ElseExpr = OptimizeExpr(t.ElseExpr);
                if (TryGetConst(t.Condition, out long tv))
                {
                    _stats.ConstantsFolded++;
                    return tv != 0 ? t.ThenExpr : t.ElseExpr;
                }
                return t;

            case CallExpr c:
                for (int i = 0; i < c.Arguments.Count; i++)
                    c.Arguments[i] = OptimizeExpr(c.Arguments[i]);
                return c;

            case IndexExpr idx:
                idx.Target = OptimizeExpr(idx.Target);
                idx.Index = OptimizeExpr(idx.Index);
                return idx;

            case MemberExpr m:
                m.Target = OptimizeExpr(m.Target);
                return m;

            case CastExpr cs:
                cs.Operand = OptimizeExpr(cs.Operand);
                if (TryGetConst(cs.Operand, out long cv2) && cs.ResolvedType is not null && cs.ResolvedType.IsNumeric)
                {
                    long masked = cs.ResolvedType.Primitive switch
                    {
                        PrimitiveKind.Bool => cv2 != 0 ? 1 : 0,
                        PrimitiveKind.U8 => cv2 & 0xFF,
                        PrimitiveKind.I8 => (sbyte)cv2,
                        PrimitiveKind.U16 => cv2 & 0xFFFF,
                        PrimitiveKind.I16 => (short)cv2,
                        _ => cv2
                    };
                    _stats.ConstantsFolded++;
                    return MakeIntLit(masked, cs.ResolvedType, cs.Span);
                }
                return cs;

            default:
                return expr;
        }
    }

    private Expr OptimizeBinary(BinaryExpr b)
    {
        b.Left = OptimizeExpr(b.Left);
        b.Right = OptimizeExpr(b.Right);

        bool leftConst = TryGetConst(b.Left, out long lv);
        bool rightConst = TryGetConst(b.Right, out long rv);

        // Full constant folding
        if (leftConst && rightConst)
        {
            if (b.Op is BinaryOp.Div or BinaryOp.Mod && rv == 0)
                return b;

            long res = b.Op switch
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

        // Algebraic simplifications & strength reductions (constant on right)
        if (rightConst)
        {
            switch (b.Op)
            {
                case BinaryOp.Add or BinaryOp.Sub or BinaryOp.BitOr or BinaryOp.BitXor or BinaryOp.Shl or BinaryOp.Shr when rv == 0:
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

                // Strength reduction: multiply by power of 2 -> shift left
                case BinaryOp.Mul when rv > 1 && IsPowerOfTwo(rv):
                    _stats.StrengthReductions++;
                    return new BinaryExpr(BinaryOp.Shl, b.Left, MakeIntLit(Log2(rv), C128Type.U8, b.Right.Span), b.Span)
                    {
                        ResolvedType = resType
                    };

                // Strength reduction: x * 3 -> (x << 1) + x (for pure simple operands)
                case BinaryOp.Mul when rv == 3 && IsSimplePure(b.Left):
                    _stats.StrengthReductions++;
                    var sh1 = new BinaryExpr(BinaryOp.Shl, b.Left, MakeIntLit(1, C128Type.U8, b.Right.Span), b.Span) { ResolvedType = resType };
                    return new BinaryExpr(BinaryOp.Add, sh1, b.Left, b.Span) { ResolvedType = resType };

                // Strength reduction: unsigned divide by power of 2 -> shift right
                case BinaryOp.Div when rv > 1 && IsPowerOfTwo(rv) && resType.IsUnsigned:
                    _stats.StrengthReductions++;
                    return new BinaryExpr(BinaryOp.Shr, b.Left, MakeIntLit(Log2(rv), C128Type.U8, b.Right.Span), b.Span)
                    {
                        ResolvedType = resType
                    };

                // Strength reduction: unsigned modulo by power of 2 -> bitwise AND
                case BinaryOp.Mod when rv > 1 && IsPowerOfTwo(rv) && resType.IsUnsigned:
                    _stats.StrengthReductions++;
                    return new BinaryExpr(BinaryOp.BitAnd, b.Left, MakeIntLit(rv - 1, resType, b.Right.Span), b.Span)
                    {
                        ResolvedType = resType
                    };
            }
        }

        // Same-variable simplifications: x - x -> 0, x ^ x -> 0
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

    private static int Log2(long n)
    {
        int p = 0;
        while ((n >>= 1) > 0) p++;
        return p;
    }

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
