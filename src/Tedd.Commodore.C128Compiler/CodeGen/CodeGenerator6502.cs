using System;
using System.Collections.Generic;
using System.Linq;
using Tedd.Commodore.C128Compiler.Diagnostics;
using Tedd.Commodore.C128Compiler.Semantics;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler.CodeGen;

/// <summary>
/// Generates MOS 8502 / 6502 assembly IR from the resolved and optimized AST.
/// Calling convention:
/// - 8-bit expression result in A
/// - 16-bit / pointer expression result in A (low byte) and X (high byte)
/// - Hot scalars and pointers are automatically promoted to C128 safe zero-page slots.
/// - Recursive functions save/restore their parameter and local frame on the hardware stack.
/// </summary>
internal sealed partial class CodeGenerator6502
{
    private readonly SemanticModel _model;
    private readonly CompilerOptions _options;
    private readonly DiagnosticBag _diagnostics;
    private readonly OptimizationStats _stats;

    private readonly List<AsmItem> _items = new();
    private readonly List<(string Label, byte[] Data)> _stringLiterals = new();
    private readonly List<VariableSymbol> _ramVariables = new();
    private readonly HashSet<FunctionSymbol> _recursiveFunctions = new();

    private readonly Stack<(string BreakLabel, string? ContinueLabel)> _breakContinue = new();
    private int _labelCounter;
    private FunctionSymbol? _currentFunction;
    private string? _eventExitLabel;

    // Compiler zero-page scratch slots (assigned from ZeroPageStart)
    private byte _zpR0L, _zpR0H;
    private byte _zpR1L, _zpR1H;
    private byte _zpR2L, _zpR2H;
    private byte _zpPtr0L, _zpPtr0H;
    private byte _zpPtr1L, _zpPtr1H;
    private byte _zpTmp0, _zpTmp1;
    private byte _nextZp;

    // On-demand runtime helper flags
    private bool _needMul8, _needMul16, _needUDiv8, _needUDiv16, _needSDiv16;

    public CodeGenerator6502(SemanticModel model, CompilerOptions options, DiagnosticBag diagnostics, OptimizationStats stats)
    {
        _model = model;
        _options = options;
        _diagnostics = diagnostics;
        _stats = stats;
    }

    public List<AsmItem> Generate(CompilationUnit unit)
    {
        AllocateZeroPageAndMemory();
        DetectRecursiveFunctions();

        // Entry point jump to main
        Emit(new AsmComment($"{_options.Target} compiled program entry ({_options.Profile} profile)"));
        Emit(new AsmLabel("__entry"));

        // Zero-initialize any zero-page globals that have initializers
        EmitZeroPageInitializers();

        // Install zero-overhead hardware event handlers ONLY if declared
        EmitEventSetup();

        string mainLabel = $"fn_{SemanticAnalyzer.SanitizeLabel(_model.MainFunction!.Name)}";
        Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: mainLabel, comment: $"call {_model.MainFunction.Name}()"));
        if (_options.MainReturnsWithRts)
            Emit(new AsmInstr(AsmOp.RTS, AsmMode.Implied, comment: "return to caller / BASIC"));

        // Emit virtual hardware event ISRs ONLY if declared
        EmitEventHandlers();

        // Emit functions
        foreach (var fn in _model.UserFunctions)
        {
            if (_options.EnableOptimizations && !fn.IsReachableFromMain && fn != _model.MainFunction)
                continue;
            EmitFunction(fn);
        }

        // Emit top-level inline assembly blocks (exporting their labels to function asm blocks)
        if (unit.TopLevelAsm.Count > 0)
        {
            Emit(new AsmComment("=== Top-level inline assembly ==="));
            foreach (var asm in unit.TopLevelAsm)
                Emit(new AsmInlineBlock(asm.Source, asm.Span, asm.VisibleSymbols, exportLabels: true));
        }

        // Emit on-demand runtime math helpers
        EmitRuntimeHelpers();

        // Emit string literals
        if (_stringLiterals.Count > 0)
        {
            Emit(new AsmComment("=== String literals ==="));
            foreach (var (lbl, data) in _stringLiterals)
            {
                Emit(new AsmLabel(lbl));
                Emit(new AsmBytes(data));
            }
        }

        // Emit static RAM variables (.data / .bss)
        if (_ramVariables.Count > 0)
        {
            Emit(new AsmComment("=== Static RAM variables ==="));
            foreach (var v in _ramVariables)
            {
                Emit(new AsmLabel(v.UniqueLabel));
                byte[] init = v.InitialData ?? new byte[Math.Max(1, v.Type.SizeBytes)];
                Emit(new AsmBytes(init, $"{v.Name} ({v.Type})"));
            }
        }

        return _items;
    }

    private void AllocateZeroPageAndMemory()
    {
        _nextZp = _options.ZeroPageStart;
        _zpR0L = AllocScratchZp(); _zpR0H = AllocScratchZp();
        _zpR1L = AllocScratchZp(); _zpR1H = AllocScratchZp();
        _zpR2L = AllocScratchZp(); _zpR2H = AllocScratchZp();
        _zpPtr0L = AllocScratchZp(); _zpPtr0H = AllocScratchZp();
        _zpPtr1L = AllocScratchZp(); _zpPtr1H = AllocScratchZp();
        _zpTmp0 = AllocScratchZp(); _zpTmp1 = AllocScratchZp();

        // Gather all variables needing storage
        var allVars = new List<VariableSymbol>();
        foreach (var g in _model.GlobalList)
        {
            if (g.Storage is StorageClass.Constant or StorageClass.AbsoluteHardware) continue;
            allVars.Add(g);
        }
        foreach (var fn in _model.UserFunctions)
        {
            if (_options.EnableOptimizations && !fn.IsReachableFromMain && fn != _model.MainFunction) continue;
            allVars.AddRange(fn.Parameters);
            foreach (var loc in fn.Locals)
            {
                if (loc.Storage == StorageClass.Constant) continue;
                allVars.Add(loc);
            }
        }
        foreach (var evLocals in _model.EventLocals.Values)
        {
            foreach (var loc in evLocals)
            {
                if (loc.Storage == StorageClass.Constant) continue;
                allVars.Add(loc);
            }
        }

        // 1. Explicit zeropage variables first
        foreach (var v in allVars.Where(v => v.RequestedZeroPage))
        {
            if (!TryAllocVariableZeroPage(v))
            {
                _diagnostics.Warning("C128W400",
                    $"Zero page full (${_options.ZeroPageStart:X2}-${_options.ZeroPageEnd:X2}); '{v.Name}' placed in normal RAM.",
                    v.Span);
                _ramVariables.Add(v);
            }
        }

        // 2. Auto-promote hot scalar & pointer variables (1-2 bytes) to ZP
        var remaining = allVars.Where(v => !v.RequestedZeroPage).ToList();
        if (_options.EnableAutoZeroPage)
        {
            var candidates = remaining
                .Where(v => v.Type.SizeBytes is 1 or 2 && !v.Type.IsArray && !v.Type.IsStruct)
                .OrderByDescending(v => (v.Type.IsPointer ? 1000 : 0) + v.UsageScore)
                .ToList();

            foreach (var v in candidates)
            {
                if (TryAllocVariableZeroPage(v))
                    continue;
                _ramVariables.Add(v);
            }

            foreach (var v in remaining.Where(v => !v.IsInZeroPage && !_ramVariables.Contains(v)))
                _ramVariables.Add(v);
        }
        else
        {
            _ramVariables.AddRange(remaining);
        }
    }

    private byte AllocScratchZp()
    {
        if (_nextZp > _options.ZeroPageEnd)
        {
            _diagnostics.Error("C128E401", "Insufficient zero-page range configured for compiler scratch registers.", SourceSpan.Synthetic);
            return 0xFB;
        }
        return _nextZp++;
    }

    private bool TryAllocVariableZeroPage(VariableSymbol v)
    {
        int size = v.Type.SizeBytes;
        if (size <= 0 || size > 16) return false;
        if (_nextZp + size - 1 > _options.ZeroPageEnd) return false;

        v.AllocatedAddress = _nextZp;
        v.IsInZeroPage = true;
        _nextZp = (byte)(_nextZp + size);
        _stats.ZeroPageVariablesAllocated++;
        return true;
    }

    private void EmitZeroPageInitializers()
    {
        foreach (var g in _model.GlobalList)
        {
            if (!g.IsInZeroPage || g.Storage != StorageClass.Global) continue;
            if (g.InitialData is not null)
            {
                for (int i = 0; i < g.InitialData.Length; i++)
                {
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, g.InitialData[i]));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, g.AllocatedAddress + i, comment: $"init {g.Name}"));
                }
            }
            else
            {
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
                for (int i = 0; i < g.Type.SizeBytes; i++)
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, g.AllocatedAddress + i));
            }
        }
    }

    private void DetectRecursiveFunctions()
    {
        // Build call graph among user functions and detect cycles via DFS
        var calls = new Dictionary<FunctionSymbol, HashSet<FunctionSymbol>>();
        foreach (var fn in _model.UserFunctions)
        {
            var set = new HashSet<FunctionSymbol>();
            if (fn.Declaration is not null) CollectDirectCalls(fn.Declaration.Body, set);
            calls[fn] = set;
        }

        foreach (var fn in _model.UserFunctions)
        {
            // Can fn reach itself?
            var visited = new HashSet<FunctionSymbol>();
            var stack = new Stack<FunctionSymbol>(calls[fn]);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == fn) { _recursiveFunctions.Add(fn); break; }
                if (!visited.Add(cur)) continue;
                if (calls.TryGetValue(cur, out var next))
                    foreach (var n in next) stack.Push(n);
            }
        }
    }

    private static void CollectDirectCalls(Stmt stmt, HashSet<FunctionSymbol> set)
    {
        switch (stmt)
        {
            case BlockStmt b: foreach (var s in b.Statements) CollectDirectCalls(s, set); break;
            case VarDeclStmt v when v.Initializer is not null: CollectDirectCallsExpr(v.Initializer, set); break;
            case ExprStmt e: CollectDirectCallsExpr(e.Expression, set); break;
            case IfStmt i:
                CollectDirectCallsExpr(i.Condition, set);
                CollectDirectCalls(i.ThenBranch, set);
                if (i.ElseBranch is not null) CollectDirectCalls(i.ElseBranch, set);
                break;
            case WhileStmt w: CollectDirectCallsExpr(w.Condition, set); CollectDirectCalls(w.Body, set); break;
            case DoWhileStmt dw: CollectDirectCalls(dw.Body, set); CollectDirectCallsExpr(dw.Condition, set); break;
            case ForStmt f:
                if (f.Initializer is not null) CollectDirectCalls(f.Initializer, set);
                if (f.Condition is not null) CollectDirectCallsExpr(f.Condition, set);
                if (f.Increment is not null) CollectDirectCallsExpr(f.Increment, set);
                CollectDirectCalls(f.Body, set);
                break;
            case SwitchStmt sw:
                CollectDirectCallsExpr(sw.Expression, set);
                foreach (var c in sw.Cases) foreach (var s in c.Statements) CollectDirectCalls(s, set);
                break;
            case ReturnStmt r when r.Value is not null: CollectDirectCallsExpr(r.Value, set); break;
        }
    }

    private static void CollectDirectCallsExpr(Expr expr, HashSet<FunctionSymbol> set)
    {
        switch (expr)
        {
            case CallExpr c:
                if (c.ResolvedFunction is { IsIntrinsic: false }) set.Add(c.ResolvedFunction);
                foreach (var a in c.Arguments) CollectDirectCallsExpr(a, set);
                break;
            case UnaryExpr u: CollectDirectCallsExpr(u.Operand, set); break;
            case BinaryExpr b: CollectDirectCallsExpr(b.Left, set); CollectDirectCallsExpr(b.Right, set); break;
            case AssignExpr a: CollectDirectCallsExpr(a.Target, set); CollectDirectCallsExpr(a.Value, set); break;
            case TernaryExpr t: CollectDirectCallsExpr(t.Condition, set); CollectDirectCallsExpr(t.ThenExpr, set); CollectDirectCallsExpr(t.ElseExpr, set); break;
            case IndexExpr idx: CollectDirectCallsExpr(idx.Target, set); CollectDirectCallsExpr(idx.Index, set); break;
            case MemberExpr m: CollectDirectCallsExpr(m.Target, set); break;
            case CastExpr cs: CollectDirectCallsExpr(cs.Operand, set); break;
        }
    }

    private void EmitFunction(FunctionSymbol fn)
    {
        _currentFunction = fn;
        Emit(new AsmComment($"--- function {fn.Type} {fn.Name}({string.Join(", ", fn.Parameters.Select(p => $"{p.Type} {p.Name}"))}) ---"));
        Emit(new AsmLabel($"fn_{SemanticAnalyzer.SanitizeLabel(fn.Name)}"));

        EmitStmt(fn.Declaration!.Body);

        // Ensure trailing RTS for void functions
        if (_items.Count == 0 || _items[_items.Count - 1] is not AsmInstr { Op: AsmOp.RTS })
            Emit(new AsmInstr(AsmOp.RTS));

        _currentFunction = null;
    }

    private void EmitStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case BlockStmt b:
                foreach (var s in b.Statements) EmitStmt(s);
                break;

            case VarDeclStmt v:
                if (_model.VarDeclSymbols.TryGetValue(v, out var sym) && sym.Storage != StorageClass.Constant && v.Initializer is not null)
                {
                    EmitExpr(v.Initializer, sym.Type);
                    EmitStoreVariable(sym);
                }
                break;

            case ExprStmt e:
                EmitExpr(e.Expression, e.Expression.ResolvedType ?? C128Type.U8);
                break;

            case IfStmt ifs:
                EmitIf(ifs);
                break;

            case WhileStmt w:
                EmitWhile(w);
                break;

            case DoWhileStmt dw:
                EmitDoWhile(dw);
                break;

            case ForStmt f:
                EmitFor(f);
                break;

            case ForEachStmt fe when fe.LoweredFor is not null:
                EmitFor(fe.LoweredFor);
                break;

            case SwitchStmt sw:
                EmitSwitch(sw);
                break;

            case ReturnStmt r:
                if (_eventExitLabel is not null)
                {
                    Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: _eventExitLabel));
                    break;
                }
                if (r.Value is not null)
                    EmitExpr(r.Value, _currentFunction!.Type);
                Emit(new AsmInstr(AsmOp.RTS));
                break;

            case BreakStmt:
                Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: _breakContinue.Peek().BreakLabel));
                break;

            case ContinueStmt:
                Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: _breakContinue.Peek().ContinueLabel!));
                break;

            case AsmStmt asm:
                Emit(new AsmInlineBlock(asm.Source, asm.Span, asm.VisibleSymbols));
                break;
        }
    }

    private void EmitIf(IfStmt ifs)
    {
        string elseLbl = NewLabel("else");
        string endLbl = NewLabel("endif");

        EmitBranchIfFalse(ifs.Condition, ifs.ElseBranch is not null ? elseLbl : endLbl);
        EmitStmt(ifs.ThenBranch);
        if (ifs.ElseBranch is not null)
        {
            Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: endLbl));
            Emit(new AsmLabel(elseLbl));
            EmitStmt(ifs.ElseBranch);
        }
        Emit(new AsmLabel(endLbl));
    }

    private void EmitWhile(WhileStmt w)
    {
        string condLbl = NewLabel("while_cond");
        string endLbl = NewLabel("while_end");
        _breakContinue.Push((endLbl, condLbl));

        Emit(new AsmLabel(condLbl));
        EmitBranchIfFalse(w.Condition, endLbl);
        EmitStmt(w.Body);
        Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: condLbl));
        Emit(new AsmLabel(endLbl));

        _breakContinue.Pop();
    }

    private void EmitDoWhile(DoWhileStmt dw)
    {
        string bodyLbl = NewLabel("do_body");
        string condLbl = NewLabel("do_cond");
        string endLbl = NewLabel("do_end");
        _breakContinue.Push((endLbl, condLbl));

        Emit(new AsmLabel(bodyLbl));
        EmitStmt(dw.Body);
        Emit(new AsmLabel(condLbl));
        EmitBranchIfTrue(dw.Condition, bodyLbl);
        Emit(new AsmLabel(endLbl));

        _breakContinue.Pop();
    }

    private void EmitFor(ForStmt f)
    {
        string condLbl = NewLabel("for_cond");
        string incLbl = NewLabel("for_inc");
        string endLbl = NewLabel("for_end");

        if (f.Initializer is not null) EmitStmt(f.Initializer);

        _breakContinue.Push((endLbl, incLbl));
        Emit(new AsmLabel(condLbl));
        if (f.Condition is not null)
            EmitBranchIfFalse(f.Condition, endLbl);
        EmitStmt(f.Body);
        Emit(new AsmLabel(incLbl));
        if (f.Increment is not null)
            EmitExpr(f.Increment, f.Increment.ResolvedType ?? C128Type.U8);
        Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: condLbl));
        Emit(new AsmLabel(endLbl));
        _breakContinue.Pop();
    }

    private void EmitSwitch(SwitchStmt sw)
    {
        string endLbl = NewLabel("switch_end");
        var swType = sw.Expression.ResolvedType ?? C128Type.U8;
        bool is16 = swType.Is16Bit;

        EmitExpr(sw.Expression, swType);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
        if (is16) Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR2H));

        var caseLabels = new string[sw.Cases.Count];
        string? defaultLabel = null;
        for (int i = 0; i < sw.Cases.Count; i++)
        {
            caseLabels[i] = NewLabel("case");
            if (sw.Cases[i].MatchExpr is null) defaultLabel = caseLabels[i];
        }

        // Dispatch checks
        for (int i = 0; i < sw.Cases.Count; i++)
        {
            var c = sw.Cases[i];
            if (c.MatchExpr is null) continue;
            long val = (c.MatchExpr as IntLiteralExpr)?.Value ?? 0;
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, (int)(val & 0xFF)));
            if (!is16)
            {
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: caseLabels[i]));
            }
            else
            {
                string nextCheck = NewLabel("case_next");
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: nextCheck));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2H));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, (int)((val >> 8) & 0xFF)));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: caseLabels[i]));
                Emit(new AsmLabel(nextCheck));
            }
        }

        Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: defaultLabel ?? endLbl));

        _breakContinue.Push((endLbl, _breakContinue.Count > 0 ? _breakContinue.Peek().ContinueLabel : null));
        for (int i = 0; i < sw.Cases.Count; i++)
        {
            Emit(new AsmLabel(caseLabels[i]));
            foreach (var s in sw.Cases[i].Statements) EmitStmt(s);
        }
        _breakContinue.Pop();
        Emit(new AsmLabel(endLbl));
    }

    // Condition branching
    private void EmitBranchIfFalse(Expr cond, string falseLabel)
    {
        var ct = cond.ResolvedType ?? C128Type.Bool;
        EmitExpr(cond, ct);
        if (ct.Is16Bit)
        {
            Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
        }
        else
        {
            Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 0));
        }
        Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: falseLabel));
    }

    private void EmitBranchIfTrue(Expr cond, string trueLabel)
    {
        var ct = cond.ResolvedType ?? C128Type.Bool;
        EmitExpr(cond, ct);
        if (ct.Is16Bit)
        {
            Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
        }
        else
        {
            Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 0));
        }
        Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: trueLabel));
    }

    // Expression emission: produces result in A (8-bit) or A:X (16-bit), converted to targetType
    private void EmitExpr(Expr expr, C128Type targetType)
    {
        var exprType = expr.ResolvedType ?? targetType;
        switch (expr)
        {
            case IntLiteralExpr il:
                EmitLoadConstant(il.Value, targetType.Is16Bit);
                return;

            case BoolLiteralExpr bl:
                EmitLoadConstant(bl.Value ? 1 : 0, targetType.Is16Bit);
                return;

            case StringLiteralExpr sl:
                string sLbl = NewLabel("str");
                _stringLiterals.Add((sLbl, SemanticAnalyzer.EncodeString(sl.Value, sl.IsScreenCode)));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, label: sLbl, labelPart: LabelPart.LowByte));
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, label: sLbl, labelPart: LabelPart.HighByte));
                return;

            case IdentifierExpr id:
                var sym = (VariableSymbol)id.ResolvedSymbol!;
                if (sym.Storage == StorageClass.Constant && sym.CompileTimeValue.HasValue)
                {
                    EmitLoadConstant(sym.CompileTimeValue.Value, targetType.Is16Bit);
                    return;
                }
                if (sym.Type.IsArray)
                {
                    EmitLoadAddress(sym);
                    return;
                }
                EmitLoadVariable(sym);
                EmitConvert(sym.Type, targetType);
                return;

            case CastExpr cs:
                EmitExpr(cs.Operand, cs.ResolvedType!);
                EmitConvert(cs.ResolvedType!, targetType);
                return;

            case UnaryExpr u:
                EmitUnary(u, targetType);
                return;

            case BinaryExpr b:
                EmitBinary(b);
                EmitConvert(b.ResolvedType ?? C128Type.U8, targetType);
                return;

            case AssignExpr a:
                EmitAssign(a);
                EmitConvert(a.ResolvedType ?? C128Type.U8, targetType);
                return;

            case TernaryExpr t:
                string fLbl = NewLabel("tern_else");
                string eLbl = NewLabel("tern_end");
                EmitBranchIfFalse(t.Condition, fLbl);
                EmitExpr(t.ThenExpr, targetType);
                Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: eLbl));
                Emit(new AsmLabel(fLbl));
                EmitExpr(t.ElseExpr, targetType);
                Emit(new AsmLabel(eLbl));
                return;

            case CallExpr c:
                EmitCall(c);
                if (!c.ResolvedFunction!.Type.IsVoid && !targetType.IsVoid)
                    EmitConvert(c.ResolvedFunction.Type, targetType);
                return;

            case IndexExpr idx:
                EmitLoadIndex(idx);
                EmitConvert(idx.ResolvedType!, targetType);
                return;

            case MemberExpr mem:
                EmitLoadMember(mem);
                EmitConvert(mem.ResolvedType!, targetType);
                return;
        }
    }

    private void EmitUnary(UnaryExpr u, C128Type targetType)
    {
        var ut = u.ResolvedType ?? C128Type.U8;
        switch (u.Op)
        {
            case UnaryOp.Negate:
                EmitExpr(u.Operand, ut);
                if (ut.Is8Bit)
                {
                    Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
                    Emit(new AsmInstr(AsmOp.CLC));
                    Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, 1));
                }
                else
                {
                    Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
                    Emit(new AsmInstr(AsmOp.CLC));
                    Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, 1));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
                    Emit(new AsmInstr(AsmOp.TXA));
                    Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
                    Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, 0));
                    Emit(new AsmInstr(AsmOp.TAX));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                }
                EmitConvert(ut, targetType);
                return;

            case UnaryOp.BitNot:
                EmitExpr(u.Operand, ut);
                Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
                if (ut.Is16Bit)
                {
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
                    Emit(new AsmInstr(AsmOp.TXA));
                    Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
                    Emit(new AsmInstr(AsmOp.TAX));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                }
                EmitConvert(ut, targetType);
                return;

            case UnaryOp.LogNot:
                var opT = u.Operand.ResolvedType ?? C128Type.U8;
                EmitExpr(u.Operand, opT);
                if (opT.Is16Bit)
                {
                    Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpTmp0));
                    Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
                }
                string isZero = NewLabel("lnot_1");
                string done = NewLabel("lnot_end");
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: isZero));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
                Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: done));
                Emit(new AsmLabel(isZero));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
                Emit(new AsmLabel(done));
                EmitConvert(C128Type.Bool, targetType);
                return;

            case UnaryOp.AddressOf:
                EmitAddressOf(u.Operand);
                return;

            case UnaryOp.Deref:
                EmitDerefLoad(u.Operand, ut);
                EmitConvert(ut, targetType);
                return;

            case UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.PostInc or UnaryOp.PostDec:
                EmitIncDec(u, targetType);
                return;
        }
    }

    private void EmitIncDec(UnaryExpr u, C128Type targetType)
    {
        bool isInc = u.Op is UnaryOp.PreInc or UnaryOp.PostInc;
        bool isPost = u.Op is UnaryOp.PostInc or UnaryOp.PostDec;
        var t = u.Operand.ResolvedType ?? C128Type.U8;
        int step = t.IsPointer ? Math.Max(1, t.Pointee!.SizeBytes) : 1;

        // Fast 6502 path: INC / DEC directly on an 8-bit variable!
        if (u.Operand is IdentifierExpr { ResolvedSymbol: VariableSymbol vs } && t.Is8Bit && step == 1)
        {
            if (isPost) EmitLoadVariable(vs);
            EmitVarInstruction(isInc ? AsmOp.INC : AsmOp.DEC, vs, 0);
            if (!isPost) EmitLoadVariable(vs);
            EmitConvert(t, targetType);
            return;
        }

        // Fast 16-bit INC by 1 on variable
        if (u.Operand is IdentifierExpr { ResolvedSymbol: VariableSymbol vs16 } && t.Is16Bit && isInc && step == 1 && !isPost)
        {
            string skip = NewLabel("inc16");
            EmitVarInstruction(AsmOp.INC, vs16, 0);
            Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: skip));
            EmitVarInstruction(AsmOp.INC, vs16, 1);
            Emit(new AsmLabel(skip));
            EmitLoadVariable(vs16);
            EmitConvert(t, targetType);
            return;
        }

        // General path
        EmitExpr(u.Operand, t);
        if (isPost)
        {
            Emit(new AsmInstr(AsmOp.PHA));
            if (t.Is16Bit) { Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA)); }
        }
        if (isInc) EmitAddConst(step, t.Is16Bit);
        else EmitSubConst(step, t.Is16Bit);
        EmitStoreLValue(u.Operand, t);
        if (isPost)
        {
            if (t.Is16Bit) { Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.TAX)); }
            Emit(new AsmInstr(AsmOp.PLA));
        }
        EmitConvert(t, targetType);
    }

    private void EmitAssign(AssignExpr a)
    {
        var targetType = a.Target.ResolvedType ?? C128Type.U8;

        // Fast path: x += 1 or x -= 1 on 8-bit variable
        if (a.CompoundOp is BinaryOp.Add or BinaryOp.Sub &&
            a.Target is IdentifierExpr { ResolvedSymbol: VariableSymbol vs } &&
            targetType.Is8Bit &&
            a.Value is IntLiteralExpr { Value: 1 })
        {
            EmitVarInstruction(a.CompoundOp == BinaryOp.Add ? AsmOp.INC : AsmOp.DEC, vs, 0);
            EmitLoadVariable(vs);
            return;
        }

        if (a.CompoundOp is null)
        {
            EmitExpr(a.Value, targetType);
            EmitStoreLValue(a.Target, targetType);
        }
        else
        {
            var synthetic = new BinaryExpr(a.CompoundOp.Value, a.Target, a.Value, a.Span) { ResolvedType = targetType };
            EmitBinary(synthetic);
            EmitStoreLValue(a.Target, targetType);
        }
    }

    private void EmitBinary(BinaryExpr b)
    {
        // Short-circuit logical AND / OR
        if (b.Op == BinaryOp.LogAnd)
        {
            string falseLbl = NewLabel("and_f");
            string endLbl = NewLabel("and_end");
            EmitBranchIfFalse(b.Left, falseLbl);
            EmitBranchIfFalse(b.Right, falseLbl);
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
            Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: endLbl));
            Emit(new AsmLabel(falseLbl));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
            Emit(new AsmLabel(endLbl));
            return;
        }
        if (b.Op == BinaryOp.LogOr)
        {
            string trueLbl = NewLabel("or_t");
            string endLbl = NewLabel("or_end");
            EmitBranchIfTrue(b.Left, trueLbl);
            EmitBranchIfTrue(b.Right, trueLbl);
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
            Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: endLbl));
            Emit(new AsmLabel(trueLbl));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
            Emit(new AsmLabel(endLbl));
            return;
        }

        // Comparisons
        if (b.Op is BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge)
        {
            EmitComparison(b);
            return;
        }

        var resType = b.ResolvedType ?? C128Type.U8;
        bool is16 = resType.Is16Bit;

        // Fast shift by constant
        if (b.Op is BinaryOp.Shl or BinaryOp.Shr or BinaryOp.UShr && b.Right is IntLiteralExpr shiftLit)
        {
            EmitExpr(b.Left, resType);
            bool signedShift = b.Op == BinaryOp.Shr && resType.IsSigned;
            EmitConstShift(b.Op == BinaryOp.Shl, (int)shiftLit.Value, is16, signedShift);
            return;
        }

        // Fast right-constant 8-bit arithmetic/bitwise
        if (!is16 && b.Right is IntLiteralExpr rLit && b.Op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.BitAnd or BinaryOp.BitOr or BinaryOp.BitXor)
        {
            EmitExpr(b.Left, resType);
            int imm = (int)(rLit.Value & 0xFF);
            switch (b.Op)
            {
                case BinaryOp.Add: Emit(new AsmInstr(AsmOp.CLC)); Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, imm)); break;
                case BinaryOp.Sub: Emit(new AsmInstr(AsmOp.SEC)); Emit(new AsmInstr(AsmOp.SBC, AsmMode.Immediate, imm)); break;
                case BinaryOp.BitAnd: Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, imm)); break;
                case BinaryOp.BitOr: Emit(new AsmInstr(AsmOp.ORA, AsmMode.Immediate, imm)); break;
                case BinaryOp.BitXor: Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, imm)); break;
            }
            return;
        }

        // Fast right-variable 8-bit arithmetic/bitwise (no stack spill!)
        if (!is16 && b.Right is IdentifierExpr { ResolvedSymbol: VariableSymbol rv } && rv.Storage != StorageClass.Constant &&
            rv.Type.Is8Bit && b.Op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.BitAnd or BinaryOp.BitOr or BinaryOp.BitXor)
        {
            EmitExpr(b.Left, resType);
            switch (b.Op)
            {
                case BinaryOp.Add: Emit(new AsmInstr(AsmOp.CLC)); EmitVarInstruction(AsmOp.ADC, rv, 0); break;
                case BinaryOp.Sub: Emit(new AsmInstr(AsmOp.SEC)); EmitVarInstruction(AsmOp.SBC, rv, 0); break;
                case BinaryOp.BitAnd: EmitVarInstruction(AsmOp.AND, rv, 0); break;
                case BinaryOp.BitOr: EmitVarInstruction(AsmOp.ORA, rv, 0); break;
                case BinaryOp.BitXor: EmitVarInstruction(AsmOp.EOR, rv, 0); break;
            }
            return;
        }

        // Pointer arithmetic scaling: ptr + n => ptr + n * sizeof(*ptr)
        bool scalePointer = resType.IsPointer && b.Op is BinaryOp.Add or BinaryOp.Sub && resType.Pointee!.SizeBytes > 1;

        // General evaluation: Left -> push on hardware stack, Right -> R1, pop Left -> R0
        EmitExpr(b.Left, resType);
        Emit(new AsmInstr(AsmOp.PHA));
        if (is16) { Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA)); }

        EmitExpr(b.Right, is16 ? C128Type.U16 : C128Type.U8);
        if (scalePointer && resType.Pointee!.SizeBytes == 2)
            EmitConstShift(isLeft: true, 1, is16: true, isSigned: false);

        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR1L));
        if (is16) Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR1H));

        if (is16)
        {
            Emit(new AsmInstr(AsmOp.PLA));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0H));
        }
        Emit(new AsmInstr(AsmOp.PLA));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));

        if (!is16)
            EmitBinary8FromR0R1(b.Op, resType.IsSigned);
        else
            EmitBinary16FromR0R1(b.Op, resType.IsSigned);
    }

    private void EmitBinary8FromR0R1(BinaryOp op, bool isSigned)
    {
        switch (op)
        {
            case BinaryOp.Add:
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.CLC));
                Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR1L));
                break;
            case BinaryOp.Sub:
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.SEC));
                Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, _zpR1L));
                break;
            case BinaryOp.BitAnd:
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.AND, AsmMode.ZeroPage, _zpR1L));
                break;
            case BinaryOp.BitOr:
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpR1L));
                break;
            case BinaryOp.BitXor:
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.EOR, AsmMode.ZeroPage, _zpR1L));
                break;
            case BinaryOp.Shl:
            case BinaryOp.Shr:
            case BinaryOp.UShr:
                string loop = NewLabel("sh8");
                string done = NewLabel("sh8_end");
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, _zpR1L));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: done));
                Emit(new AsmLabel(loop));
                if (op == BinaryOp.Shl)
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                else if (op == BinaryOp.Shr && isSigned)
                {
                    Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 0x80));
                    Emit(new AsmInstr(AsmOp.ROR, AsmMode.Accumulator));
                }
                else
                    Emit(new AsmInstr(AsmOp.LSR, AsmMode.Accumulator));
                Emit(new AsmInstr(AsmOp.DEY));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: loop));
                Emit(new AsmLabel(done));
                break;
            case BinaryOp.Mul:
                _needMul8 = true;
                Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: "__rt_mul8"));
                break;
            case BinaryOp.Div:
            case BinaryOp.Mod:
                if (isSigned)
                {
                    // Sign-extend R0L and R1L to 16-bit and call __rt_sdiv16
                    EmitSignExtendZp(_zpR0L, _zpR0H);
                    EmitSignExtendZp(_zpR1L, _zpR1H);
                    _needSDiv16 = true;
                    Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: "__rt_sdiv16"));
                    if (op == BinaryOp.Mod)
                        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
                }
                else
                {
                    _needUDiv8 = true;
                    Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: "__rt_udiv8"));
                    if (op == BinaryOp.Mod)
                        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L)); // remainder in R2L
                }
                break;
        }
    }

    private void EmitBinary16FromR0R1(BinaryOp op, bool isSigned)
    {
        switch (op)
        {
            case BinaryOp.Add:
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.CLC));
                Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR1L));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0H));
                Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR1H));
                Emit(new AsmInstr(AsmOp.TAX));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                break;
            case BinaryOp.Sub:
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.SEC));
                Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, _zpR1L));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0H));
                Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, _zpR1H));
                Emit(new AsmInstr(AsmOp.TAX));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                break;
            case BinaryOp.BitAnd:
            case BinaryOp.BitOr:
            case BinaryOp.BitXor:
                var asmOp = op == BinaryOp.BitAnd ? AsmOp.AND : (op == BinaryOp.BitOr ? AsmOp.ORA : AsmOp.EOR);
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0H));
                Emit(new AsmInstr(asmOp, AsmMode.ZeroPage, _zpR1H));
                Emit(new AsmInstr(AsmOp.TAX));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(asmOp, AsmMode.ZeroPage, _zpR1L));
                break;
            case BinaryOp.Shl:
            case BinaryOp.Shr:
            case BinaryOp.UShr:
                string loop = NewLabel("sh16");
                string done = NewLabel("sh16_end");
                Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, _zpR1L));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: done));
                Emit(new AsmLabel(loop));
                if (op == BinaryOp.Shl)
                {
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.ZeroPage, _zpR0L));
                    Emit(new AsmInstr(AsmOp.ROL, AsmMode.ZeroPage, _zpR0H));
                }
                else if (op == BinaryOp.Shr && isSigned)
                {
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0H));
                    Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 0x80));
                    Emit(new AsmInstr(AsmOp.ROR, AsmMode.ZeroPage, _zpR0H));
                    Emit(new AsmInstr(AsmOp.ROR, AsmMode.ZeroPage, _zpR0L));
                }
                else
                {
                    Emit(new AsmInstr(AsmOp.LSR, AsmMode.ZeroPage, _zpR0H));
                    Emit(new AsmInstr(AsmOp.ROR, AsmMode.ZeroPage, _zpR0L));
                }
                Emit(new AsmInstr(AsmOp.DEY));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: loop));
                Emit(new AsmLabel(done));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR0H));
                break;
            case BinaryOp.Mul:
                _needMul16 = true;
                Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: "__rt_mul16"));
                break;
            case BinaryOp.Div:
            case BinaryOp.Mod:
                if (isSigned)
                {
                    _needSDiv16 = true;
                    Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: "__rt_sdiv16"));
                }
                else
                {
                    _needUDiv16 = true;
                    Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: "__rt_udiv16"));
                }
                if (op == BinaryOp.Mod)
                {
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
                    Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR2H));
                }
                break;
        }
    }

    private void EmitComparison(BinaryExpr b)
    {
        var common = C128Type.CommonArithmetic(b.Left.ResolvedType ?? C128Type.U8, b.Right.ResolvedType ?? C128Type.U8);
        bool is16 = common.Is16Bit;
        bool isSigned = common.IsSigned;

        // Evaluate Left -> stack, Right -> R1, Left -> R0
        EmitExpr(b.Left, common);
        Emit(new AsmInstr(AsmOp.PHA));
        if (is16) { Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA)); }

        EmitExpr(b.Right, common);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR1L));
        if (is16) Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR1H));

        if (is16) { Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0H)); }
        Emit(new AsmInstr(AsmOp.PLA));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));

        string trueLbl = NewLabel("cmp_t");
        string endLbl = NewLabel("cmp_end");

        // For > and <=, swap R0 and R1 and use < and >=
        byte lhsL = _zpR0L, lhsH = _zpR0H, rhsL = _zpR1L, rhsH = _zpR1H;
        var op = b.Op;
        if (op == BinaryOp.Gt) { (lhsL, rhsL) = (rhsL, lhsL); (lhsH, rhsH) = (rhsH, lhsH); op = BinaryOp.Lt; }
        else if (op == BinaryOp.Le) { (lhsL, rhsL) = (rhsL, lhsL); (lhsH, rhsH) = (rhsH, lhsH); op = BinaryOp.Ge; }

        if (!is16)
        {
            if (op == BinaryOp.Eq)
            {
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsL));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, rhsL));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: trueLbl));
            }
            else if (op == BinaryOp.Ne)
            {
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsL));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, rhsL));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: trueLbl));
            }
            else if (!isSigned)
            {
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsL));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, rhsL));
                Emit(new AsmInstr(op == BinaryOp.Lt ? AsmOp.BCC : AsmOp.BCS, AsmMode.Relative, label: trueLbl));
            }
            else
            {
                // Signed 8-bit: SBC sets N^V = 1 iff lhs < rhs
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsL));
                Emit(new AsmInstr(AsmOp.SEC));
                Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, rhsL));
                EmitSignedBranch(op == BinaryOp.Lt, trueLbl);
            }
        }
        else
        {
            if (op == BinaryOp.Eq)
            {
                string failLbl = NewLabel("eq_f");
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsL));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, rhsL));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: failLbl));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsH));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, rhsH));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: trueLbl));
                Emit(new AsmLabel(failLbl));
            }
            else if (op == BinaryOp.Ne)
            {
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsL));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, rhsL));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: trueLbl));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsH));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, rhsH));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: trueLbl));
            }
            else if (!isSigned)
            {
                // Unsigned 16-bit: subtract lhs - rhs; C=0 => lhs < rhs, C=1 => lhs >= rhs
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsL));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, rhsL));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsH));
                Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, rhsH));
                Emit(new AsmInstr(op == BinaryOp.Lt ? AsmOp.BCC : AsmOp.BCS, AsmMode.Relative, label: trueLbl));
            }
            else
            {
                // Signed 16-bit: 16-bit SBC sets N and V on high byte!
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsL));
                Emit(new AsmInstr(AsmOp.SEC));
                Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, rhsL));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, lhsH));
                Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, rhsH));
                EmitSignedBranch(op == BinaryOp.Lt, trueLbl);
            }
        }

        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: endLbl));
        Emit(new AsmLabel(trueLbl));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
        Emit(new AsmLabel(endLbl));
    }

    private void EmitSignedBranch(bool branchIfLess, string targetLabel)
    {
        // On 6502, after SBC: if V=1, flip N (EOR #$80) so N=1 iff signed result < 0
        string noOverflow = NewLabel("sov");
        Emit(new AsmInstr(AsmOp.BVC, AsmMode.Relative, label: noOverflow));
        Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0x80));
        Emit(new AsmLabel(noOverflow));
        Emit(new AsmInstr(branchIfLess ? AsmOp.BMI : AsmOp.BPL, AsmMode.Relative, label: targetLabel));
    }

    private void EmitCall(CallExpr c)
    {
        var fn = c.ResolvedFunction!;
        if (fn.IsIntrinsic)
        {
            EmitIntrinsic(fn.Name, c.Arguments);
            return;
        }

        bool isRecursiveCaller = _currentFunction is not null && _recursiveFunctions.Contains(_currentFunction);

        // Save caller's own frame on the hardware stack if caller is recursive
        if (isRecursiveCaller)
        {
            foreach (var p in _currentFunction!.Parameters) EmitPushVariable(p);
            foreach (var l in _currentFunction.Locals.Where(l => l.Storage != StorageClass.Constant)) EmitPushVariable(l);
        }

        // Evaluate arguments into callee's parameter slots.
        // If multiple arguments exist, evaluate all onto the hardware stack first so nested calls don't clobber earlier args!
        if (c.Arguments.Count == 1)
        {
            EmitExpr(c.Arguments[0], fn.Parameters[0].Type);
            EmitStoreVariable(fn.Parameters[0]);
        }
        else if (c.Arguments.Count > 1)
        {
            for (int i = 0; i < c.Arguments.Count; i++)
            {
                var pt = fn.Parameters[i].Type;
                EmitExpr(c.Arguments[i], pt);
                Emit(new AsmInstr(AsmOp.PHA));
                if (pt.Is16Bit) { Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA)); }
            }
            for (int i = c.Arguments.Count - 1; i >= 0; i--)
            {
                var pt = fn.Parameters[i].Type;
                if (pt.Is16Bit) { Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.TAX)); }
                Emit(new AsmInstr(AsmOp.PLA));
                EmitStoreVariable(fn.Parameters[i]);
            }
        }

        Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: $"fn_{SemanticAnalyzer.SanitizeLabel(fn.Name)}"));

        // Restore caller's frame (preserving return value in A/X)
        if (isRecursiveCaller)
        {
            bool hasRet = !fn.Type.IsVoid;
            if (hasRet)
            {
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
                if (fn.Type.Is16Bit) Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR2H));
            }
            var locals = _currentFunction!.Locals.Where(l => l.Storage != StorageClass.Constant).ToList();
            for (int i = locals.Count - 1; i >= 0; i--) EmitPopVariable(locals[i]);
            for (int i = _currentFunction.Parameters.Count - 1; i >= 0; i--) EmitPopVariable(_currentFunction.Parameters[i]);
            if (hasRet)
            {
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
                if (fn.Type.Is16Bit) Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR2H));
            }
        }
    }

    private void EmitIntrinsic(string name, List<Expr> args)
    {
        switch (name)
        {
            case "sei": Emit(new AsmInstr(AsmOp.SEI)); break;
            case "cli": Emit(new AsmInstr(AsmOp.CLI)); break;
            case "nop": Emit(new AsmInstr(AsmOp.NOP)); break;
            case "fast_mode":
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0x01, comment: "C128 2 MHz mode"));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD030, isVolatile: true));
                break;
            case "slow_mode":
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0x00, comment: "C128 1 MHz mode"));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD030, isVolatile: true));
                break;
            case "set_bank":
                EmitExpr(args[0], C128Type.U8);
                if (_options.Target == TargetPlatform.C64)
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, 0x01, isVolatile: true, comment: "C64 6510 PLA"));
                else
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xFF00, isVolatile: true, comment: "C128 MMU CR"));
                break;
            case "kernal_chrout":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, 0xFFD2, comment: "KERNAL CHROUT"));
                break;
            case "poke":
                if (args[0] is IntLiteralExpr pokeAddr)
                {
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, (int)(pokeAddr.Value & 0xFFFF), isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U16);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
                    Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                }
                break;
            case "peek":
                if (args[0] is IntLiteralExpr peekAddr)
                {
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, (int)(peekAddr.Value & 0xFFFF), isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U16);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
                    Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
                    Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                }
                break;
            case "vdc_write":
            {
                string wait = NewLabel("vdc_w");
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD600, isVolatile: true, comment: "VDC reg"));
                Emit(new AsmLabel(wait));
                Emit(new AsmInstr(AsmOp.BIT, AsmMode.Absolute, 0xD600, isVolatile: true));
                Emit(new AsmInstr(AsmOp.BPL, AsmMode.Relative, label: wait));
                EmitExpr(args[1], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD601, isVolatile: true, comment: "VDC data"));
                break;
            }
            case "vdc_read":
            {
                string wait = NewLabel("vdc_r");
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD600, isVolatile: true, comment: "VDC reg"));
                Emit(new AsmLabel(wait));
                Emit(new AsmInstr(AsmOp.BIT, AsmMode.Absolute, 0xD600, isVolatile: true));
                Emit(new AsmInstr(AsmOp.BPL, AsmMode.Relative, label: wait));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD601, isVolatile: true, comment: "VDC data"));
                break;
            }
            default:
                EmitHardwareIntrinsic(name, args);
                break;
        }
    }

    // Memory / lvalue helpers
    private void EmitStoreLValue(Expr target, C128Type valueType)
    {
        switch (target)
        {
            case IdentifierExpr id:
                EmitStoreVariable((VariableSymbol)id.ResolvedSymbol!);
                return;

            case UnaryExpr { Op: UnaryOp.Deref } d:
                EmitDerefStore(d.Operand, valueType);
                return;

            case IndexExpr idx:
                EmitStoreIndex(idx, valueType);
                return;

            case MemberExpr mem:
                EmitStoreMember(mem, valueType);
                return;
        }
    }

    private void EmitAddressOf(Expr expr)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                EmitLoadAddress((VariableSymbol)id.ResolvedSymbol!);
                return;

            case MemberExpr mem:
                if (mem.IsPointerArrow) EmitExpr(mem.Target, C128Type.U16);
                else EmitAddressOf(mem.Target);
                if (mem.ResolvedFieldOffset > 0) EmitAddConst(mem.ResolvedFieldOffset, is16: true);
                return;

            case IndexExpr idx:
                EmitElementAddress(idx);
                return;
        }
    }

    private void EmitElementAddress(IndexExpr idx)
    {
        var elemType = idx.ResolvedType!;
        int elemSize = Math.Max(1, elemType.SizeBytes);

        // Compute base address
        if (idx.Target.ResolvedType!.IsArray)
            EmitAddressOf(idx.Target);
        else
            EmitExpr(idx.Target, C128Type.U16);

        if (idx.Index is IntLiteralExpr il)
        {
            int byteOff = (int)il.Value * elemSize;
            if (byteOff != 0) EmitAddConst(byteOff, is16: true);
            return;
        }

        Emit(new AsmInstr(AsmOp.PHA));
        Emit(new AsmInstr(AsmOp.TXA));
        Emit(new AsmInstr(AsmOp.PHA));

        EmitExpr(idx.Index, C128Type.U16);
        if (elemSize == 2) EmitConstShift(true, 1, is16: true, isSigned: false);
        else if (elemSize > 2)
        {
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR0H));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, elemSize & 0xFF));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR1L));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, (elemSize >> 8) & 0xFF));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR1H));
            _needMul16 = true;
            Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: "__rt_mul16"));
        }

        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR1L));
        Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR1H));
        Emit(new AsmInstr(AsmOp.PLA));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0H));
        Emit(new AsmInstr(AsmOp.PLA));
        Emit(new AsmInstr(AsmOp.CLC));
        Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR1L));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0H));
        Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR1H));
        Emit(new AsmInstr(AsmOp.TAX));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
    }

    private void EmitLoadIndex(IndexExpr idx)
    {
        var elemType = idx.ResolvedType!;
        // Fast path: 8-bit static/hardware array indexed by 8-bit expression -> LDA arr,X
        if (idx.Target is IdentifierExpr { ResolvedSymbol: VariableSymbol arr } && arr.Type.IsArray && elemType.Is8Bit && !arr.IsInZeroPage)
        {
            bool isAbs = arr.Storage == StorageClass.AbsoluteHardware;
            if (idx.Index is IntLiteralExpr il)
            {
                if (isAbs)
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, (arr.AllocatedAddress + (int)il.Value) & 0xFFFF, isVolatile: elemType.IsVolatile));
                else
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, label: arr.UniqueLabel, labelOffset: (int)il.Value, isVolatile: elemType.IsVolatile));
                return;
            }
            if (idx.Index.ResolvedType?.Is8Bit == true)
            {
                EmitExpr(idx.Index, C128Type.U8);
                Emit(new AsmInstr(AsmOp.TAX));
                if (isAbs)
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.AbsoluteX, arr.AllocatedAddress, isVolatile: elemType.IsVolatile));
                else
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.AbsoluteX, label: arr.UniqueLabel, isVolatile: elemType.IsVolatile));
                return;
            }
        }

        EmitElementAddress(idx);
        EmitIndirectLoadFromAX(elemType);
    }

    private void EmitStoreIndex(IndexExpr idx, C128Type elemType)
    {
        // Fast path: 8-bit static/hardware array indexed by constant or 8-bit var
        if (idx.Target is IdentifierExpr { ResolvedSymbol: VariableSymbol arr } && arr.Type.IsArray && elemType.Is8Bit && !arr.IsInZeroPage)
        {
            bool isAbs = arr.Storage == StorageClass.AbsoluteHardware;
            if (idx.Index is IntLiteralExpr il)
            {
                if (isAbs)
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, (arr.AllocatedAddress + (int)il.Value) & 0xFFFF, isVolatile: elemType.IsVolatile));
                else
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, label: arr.UniqueLabel, labelOffset: (int)il.Value, isVolatile: elemType.IsVolatile));
                return;
            }
            if (idx.Index is IdentifierExpr { ResolvedSymbol: VariableSymbol iv } && iv.Type.Is8Bit && iv.Storage != StorageClass.Constant)
            {
                EmitVarInstruction(AsmOp.LDX, iv, 0);
                if (isAbs)
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, arr.AllocatedAddress, isVolatile: elemType.IsVolatile));
                else
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, label: arr.UniqueLabel, isVolatile: elemType.IsVolatile));
                return;
            }
        }

        // General path: preserve value on stack, compute address, store
        Emit(new AsmInstr(AsmOp.PHA));
        if (elemType.Is16Bit) { Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA)); }
        EmitElementAddress(idx);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
        Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
        if (elemType.Is16Bit)
        {
            Emit(new AsmInstr(AsmOp.PLA));
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 1));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: elemType.IsVolatile));
            Emit(new AsmInstr(AsmOp.TAX));
        }
        Emit(new AsmInstr(AsmOp.PLA));
        Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: elemType.IsVolatile));
    }

    private void EmitLoadMember(MemberExpr mem)
    {
        var fieldType = mem.ResolvedType!;
        if (mem.ResolvedConstValue.HasValue)
        {
            EmitLoadConstant(mem.ResolvedConstValue.Value, fieldType.Is16Bit);
            return;
        }
        if (mem.ResolvedStaticSymbol is not null)
        {
            EmitLoadVariable(mem.ResolvedStaticSymbol);
            return;
        }
        // Fast path: static struct variable
        if (!mem.IsPointerArrow && mem.Target is IdentifierExpr { ResolvedSymbol: VariableSymbol sv } && !sv.IsInZeroPage)
        {
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, label: sv.UniqueLabel, labelOffset: mem.ResolvedFieldOffset, isVolatile: fieldType.IsVolatile));
            if (fieldType.Is16Bit)
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.Absolute, label: sv.UniqueLabel, labelOffset: mem.ResolvedFieldOffset + 1, isVolatile: fieldType.IsVolatile));
            return;
        }
        EmitAddressOf(mem);
        EmitIndirectLoadFromAX(fieldType);
    }

    private void EmitStoreMember(MemberExpr mem, C128Type fieldType)
    {
        if (mem.ResolvedStaticSymbol is not null)
        {
            EmitStoreVariable(mem.ResolvedStaticSymbol);
            return;
        }
        if (!mem.IsPointerArrow && mem.Target is IdentifierExpr { ResolvedSymbol: VariableSymbol sv } && !sv.IsInZeroPage)
        {
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, label: sv.UniqueLabel, labelOffset: mem.ResolvedFieldOffset, isVolatile: fieldType.IsVolatile));
            if (fieldType.Is16Bit)
                Emit(new AsmInstr(AsmOp.STX, AsmMode.Absolute, label: sv.UniqueLabel, labelOffset: mem.ResolvedFieldOffset + 1, isVolatile: fieldType.IsVolatile));
            return;
        }
        Emit(new AsmInstr(AsmOp.PHA));
        if (fieldType.Is16Bit) { Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA)); }
        EmitAddressOf(mem);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
        Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
        if (fieldType.Is16Bit)
        {
            Emit(new AsmInstr(AsmOp.PLA));
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 1));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: fieldType.IsVolatile));
            Emit(new AsmInstr(AsmOp.TAX));
        }
        Emit(new AsmInstr(AsmOp.PLA));
        Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: fieldType.IsVolatile));
    }

    private void EmitDerefLoad(Expr ptrExpr, C128Type valueType)
    {
        // Fast path: *(byte*)0xD020
        if (ptrExpr is CastExpr { Operand: IntLiteralExpr addrLit })
        {
            ushort addr = (ushort)(addrLit.Value & 0xFFFF);
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, addr, isVolatile: valueType.IsVolatile));
            if (valueType.Is16Bit)
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.Absolute, (addr + 1) & 0xFFFF, isVolatile: valueType.IsVolatile));
            return;
        }
        // Fast path: pointer in zero page
        if (ptrExpr is IdentifierExpr { ResolvedSymbol: VariableSymbol { IsInZeroPage: true } zpPtr })
        {
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, zpPtr.AllocatedAddress, isVolatile: valueType.IsVolatile));
            if (valueType.Is16Bit)
            {
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                Emit(new AsmInstr(AsmOp.INY));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, zpPtr.AllocatedAddress, isVolatile: valueType.IsVolatile));
                Emit(new AsmInstr(AsmOp.TAX));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
            }
            return;
        }

        EmitExpr(ptrExpr, C128Type.U16);
        EmitIndirectLoadFromAX(valueType);
    }

    private void EmitDerefStore(Expr ptrExpr, C128Type valueType)
    {
        if (ptrExpr is CastExpr { Operand: IntLiteralExpr addrLit })
        {
            ushort addr = (ushort)(addrLit.Value & 0xFFFF);
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, addr, isVolatile: valueType.IsVolatile));
            if (valueType.Is16Bit)
                Emit(new AsmInstr(AsmOp.STX, AsmMode.Absolute, (addr + 1) & 0xFFFF, isVolatile: valueType.IsVolatile));
            return;
        }
        if (ptrExpr is IdentifierExpr { ResolvedSymbol: VariableSymbol { IsInZeroPage: true } zpPtr })
        {
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, zpPtr.AllocatedAddress, isVolatile: valueType.IsVolatile));
            if (valueType.Is16Bit)
            {
                Emit(new AsmInstr(AsmOp.PHA));
                Emit(new AsmInstr(AsmOp.TXA));
                Emit(new AsmInstr(AsmOp.INY));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, zpPtr.AllocatedAddress, isVolatile: valueType.IsVolatile));
                Emit(new AsmInstr(AsmOp.PLA));
            }
            return;
        }

        Emit(new AsmInstr(AsmOp.PHA));
        if (valueType.Is16Bit) { Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA)); }
        EmitExpr(ptrExpr, C128Type.U16);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
        Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
        if (valueType.Is16Bit)
        {
            Emit(new AsmInstr(AsmOp.PLA));
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 1));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: valueType.IsVolatile));
            Emit(new AsmInstr(AsmOp.TAX));
        }
        Emit(new AsmInstr(AsmOp.PLA));
        Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: valueType.IsVolatile));
    }

    private void EmitIndirectLoadFromAX(C128Type valueType)
    {
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
        Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
        Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, _zpPtr0L, isVolatile: valueType.IsVolatile));
        if (valueType.Is16Bit)
        {
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.INY));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, _zpPtr0L, isVolatile: valueType.IsVolatile));
            Emit(new AsmInstr(AsmOp.TAX));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
        }
    }

    private void EmitLoadConstant(long value, bool is16)
    {
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, (int)(value & 0xFF)));
        if (is16) Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, (int)((value >> 8) & 0xFF)));
    }

    private void EmitLoadAddress(VariableSymbol v)
    {
        if (v.Storage == StorageClass.AbsoluteHardware || v.IsInZeroPage)
        {
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, v.AllocatedAddress & 0xFF));
            Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, (v.AllocatedAddress >> 8) & 0xFF));
        }
        else
        {
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, label: v.UniqueLabel, labelPart: LabelPart.LowByte));
            Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, label: v.UniqueLabel, labelPart: LabelPart.HighByte));
        }
    }

    private void EmitLoadVariable(VariableSymbol v)
    {
        EmitVarInstruction(AsmOp.LDA, v, 0);
        if (v.Type.Is16Bit) EmitVarInstruction(AsmOp.LDX, v, 1);
    }

    private void EmitStoreVariable(VariableSymbol v)
    {
        EmitVarInstruction(AsmOp.STA, v, 0);
        if (v.Type.Is16Bit) EmitVarInstruction(AsmOp.STX, v, 1);
    }

    private void EmitPushVariable(VariableSymbol v)
    {
        for (int i = 0; i < v.Type.SizeBytes; i++)
        {
            EmitVarInstruction(AsmOp.LDA, v, i);
            Emit(new AsmInstr(AsmOp.PHA));
        }
    }

    private void EmitPopVariable(VariableSymbol v)
    {
        for (int i = v.Type.SizeBytes - 1; i >= 0; i--)
        {
            Emit(new AsmInstr(AsmOp.PLA));
            EmitVarInstruction(AsmOp.STA, v, i);
        }
    }

    private void EmitVarInstruction(AsmOp op, VariableSymbol v, int byteOffset)
    {
        bool vol = v.Type.IsVolatile || v.Storage == StorageClass.AbsoluteHardware;
        if (v.IsInZeroPage)
        {
            Emit(new AsmInstr(op, AsmMode.ZeroPage, v.AllocatedAddress + byteOffset, isVolatile: vol));
        }
        else if (v.Storage == StorageClass.AbsoluteHardware)
        {
            Emit(new AsmInstr(op, AsmMode.Absolute, (v.AllocatedAddress + byteOffset) & 0xFFFF, isVolatile: vol));
        }
        else
        {
            Emit(new AsmInstr(op, AsmMode.Absolute, label: v.UniqueLabel, labelOffset: byteOffset, isVolatile: vol));
        }
    }

    private void EmitConvert(C128Type from, C128Type to)
    {
        if (from.IsVoid || to.IsVoid) return;
        if (from.Is8Bit && to.Is16Bit)
        {
            if (from.IsSigned)
            {
                // Sign-extend A into X
                string pos = NewLabel("sext");
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 0x00));
                Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 0x80));
                Emit(new AsmInstr(AsmOp.BCC, AsmMode.Relative, label: pos));
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 0xFF));
                Emit(new AsmLabel(pos));
            }
            else
            {
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 0x00));
            }
        }
        else if (to.IsBool && !from.IsBool)
        {
            if (from.Is16Bit)
            {
                Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpTmp0));
                Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
            }
            string z = NewLabel("tobool");
            Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: z));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
            Emit(new AsmLabel(z));
        }
    }

    private void EmitAddConst(int amount, bool is16)
    {
        Emit(new AsmInstr(AsmOp.CLC));
        Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, amount & 0xFF));
        if (is16)
        {
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.TXA));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, (amount >> 8) & 0xFF));
            Emit(new AsmInstr(AsmOp.TAX));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
        }
    }

    private void EmitSubConst(int amount, bool is16)
    {
        Emit(new AsmInstr(AsmOp.SEC));
        Emit(new AsmInstr(AsmOp.SBC, AsmMode.Immediate, amount & 0xFF));
        if (is16)
        {
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.TXA));
            Emit(new AsmInstr(AsmOp.SBC, AsmMode.Immediate, (amount >> 8) & 0xFF));
            Emit(new AsmInstr(AsmOp.TAX));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
        }
    }

    private void EmitConstShift(bool isLeft, int count, bool is16, bool isSigned)
    {
        if (count <= 0) return;
        if (!is16)
        {
            if (count >= 8) { Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0)); return; }
            for (int i = 0; i < count; i++)
            {
                if (isLeft) Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                else if (isSigned)
                {
                    Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 0x80));
                    Emit(new AsmInstr(AsmOp.ROR, AsmMode.Accumulator));
                }
                else Emit(new AsmInstr(AsmOp.LSR, AsmMode.Accumulator));
            }
        }
        else
        {
            if (count == 8)
            {
                if (isLeft)
                {
                    Emit(new AsmInstr(AsmOp.TAX));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
                }
                else
                {
                    Emit(new AsmInstr(AsmOp.TXA));
                    if (isSigned)
                    {
                        string pos = NewLabel("asr8");
                        Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 0x00));
                        Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 0x80));
                        Emit(new AsmInstr(AsmOp.BCC, AsmMode.Relative, label: pos));
                        Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 0xFF));
                        Emit(new AsmLabel(pos));
                    }
                    else Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 0));
                }
                return;
            }
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR0H));
            for (int i = 0; i < Math.Min(count, 16); i++)
            {
                if (isLeft)
                {
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.ZeroPage, _zpR0L));
                    Emit(new AsmInstr(AsmOp.ROL, AsmMode.ZeroPage, _zpR0H));
                }
                else if (isSigned)
                {
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0H));
                    Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 0x80));
                    Emit(new AsmInstr(AsmOp.ROR, AsmMode.ZeroPage, _zpR0H));
                    Emit(new AsmInstr(AsmOp.ROR, AsmMode.ZeroPage, _zpR0L));
                }
                else
                {
                    Emit(new AsmInstr(AsmOp.LSR, AsmMode.ZeroPage, _zpR0H));
                    Emit(new AsmInstr(AsmOp.ROR, AsmMode.ZeroPage, _zpR0L));
                }
            }
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR0H));
        }
    }

    private void EmitSignExtendZp(byte lo, byte hi)
    {
        string pos = NewLabel("sx");
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, lo));
        Emit(new AsmInstr(AsmOp.BPL, AsmMode.Relative, label: pos));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0xFF));
        Emit(new AsmLabel(pos));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, hi));
    }

    // Compact on-demand 6502/8502 math helpers
    private void EmitRuntimeHelpers()
    {
        if (_needSDiv16) _needUDiv16 = true;

        if (_needMul8)
        {
            // R0L * R1L -> A
            Emit(new AsmComment("=== Runtime: 8x8 -> 8 multiply ==="));
            Emit(new AsmLabel("__rt_mul8"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
            Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 8));
            Emit(new AsmLabel("__rt_mul8_loop"));
            Emit(new AsmInstr(AsmOp.LSR, AsmMode.ZeroPage, _zpR1L));
            Emit(new AsmInstr(AsmOp.BCC, AsmMode.Relative, label: "__rt_mul8_skip"));
            Emit(new AsmInstr(AsmOp.CLC));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmLabel("__rt_mul8_skip"));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.DEX));
            Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: "__rt_mul8_loop"));
            Emit(new AsmInstr(AsmOp.RTS));
        }

        if (_needMul16)
        {
            // R0 * R1 -> A:X (16-bit)
            Emit(new AsmComment("=== Runtime: 16x16 -> 16 multiply ==="));
            Emit(new AsmLabel("__rt_mul16"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 16));
            Emit(new AsmLabel("__rt_mul16_loop"));
            Emit(new AsmInstr(AsmOp.LSR, AsmMode.ZeroPage, _zpR1H));
            Emit(new AsmInstr(AsmOp.ROR, AsmMode.ZeroPage, _zpR1L));
            Emit(new AsmInstr(AsmOp.BCC, AsmMode.Relative, label: "__rt_mul16_skip"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.CLC));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR0H));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmLabel("__rt_mul16_skip"));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.ROL, AsmMode.ZeroPage, _zpR0H));
            Emit(new AsmInstr(AsmOp.DEY));
            Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: "__rt_mul16_loop"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.RTS));
        }

        if (_needUDiv8)
        {
            // R0L / R1L -> quotient in A, remainder in R2L
            Emit(new AsmComment("=== Runtime: 8/8 unsigned divide & modulo ==="));
            Emit(new AsmLabel("__rt_udiv8"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 8));
            Emit(new AsmLabel("__rt_udiv8_loop"));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.ROL, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.SEC));
            Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, _zpR1L));
            Emit(new AsmInstr(AsmOp.BCC, AsmMode.Relative, label: "__rt_udiv8_skip"));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.INC, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmLabel("__rt_udiv8_skip"));
            Emit(new AsmInstr(AsmOp.DEX));
            Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: "__rt_udiv8_loop"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.RTS));
        }

        if (_needUDiv16)
        {
            // R0 / R1 -> quotient in A:X (and R0), remainder in R2
            Emit(new AsmComment("=== Runtime: 16/16 unsigned divide & modulo ==="));
            Emit(new AsmLabel("__rt_udiv16"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 16));
            Emit(new AsmLabel("__rt_udiv16_loop"));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.ROL, AsmMode.ZeroPage, _zpR0H));
            Emit(new AsmInstr(AsmOp.ROL, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.ROL, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.SEC));
            Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, _zpR1L));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, _zpR1H));
            Emit(new AsmInstr(AsmOp.BCC, AsmMode.Relative, label: "__rt_udiv16_skip"));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
            Emit(new AsmInstr(AsmOp.INC, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmLabel("__rt_udiv16_skip"));
            Emit(new AsmInstr(AsmOp.DEY));
            Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: "__rt_udiv16_loop"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR0H));
            Emit(new AsmInstr(AsmOp.RTS));
        }

        if (_needSDiv16)
        {
            // Signed 16-bit division: R0 / R1 -> quotient A:X, remainder R2
            Emit(new AsmComment("=== Runtime: 16/16 signed divide & modulo ==="));
            Emit(new AsmLabel("__rt_sdiv16"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0H));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr1L)); // dividend sign
            Emit(new AsmInstr(AsmOp.EOR, AsmMode.ZeroPage, _zpR1H));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr1H)); // quotient sign
            // abs(R0)
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0H));
            Emit(new AsmInstr(AsmOp.BPL, AsmMode.Relative, label: "__rt_sdiv16_p0"));
            EmitNegateZp16(_zpR0L, _zpR0H);
            Emit(new AsmLabel("__rt_sdiv16_p0"));
            // abs(R1)
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR1H));
            Emit(new AsmInstr(AsmOp.BPL, AsmMode.Relative, label: "__rt_sdiv16_p1"));
            EmitNegateZp16(_zpR1L, _zpR1H);
            Emit(new AsmLabel("__rt_sdiv16_p1"));
            Emit(new AsmInstr(AsmOp.JSR, AsmMode.Absolute, label: "__rt_udiv16"));
            // negate quotient if signs differed
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpPtr1H));
            Emit(new AsmInstr(AsmOp.BPL, AsmMode.Relative, label: "__rt_sdiv16_qok"));
            EmitNegateZp16(_zpR0L, _zpR0H);
            Emit(new AsmLabel("__rt_sdiv16_qok"));
            // negate remainder if dividend was negative
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpPtr1L));
            Emit(new AsmInstr(AsmOp.BPL, AsmMode.Relative, label: "__rt_sdiv16_rok"));
            EmitNegateZp16(_zpR2L, _zpR2H);
            Emit(new AsmLabel("__rt_sdiv16_rok"));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR0L));
            Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR0H));
            Emit(new AsmInstr(AsmOp.RTS));
        }
    }

    private void EmitNegateZp16(byte lo, byte hi)
    {
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.SEC));
        Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, lo));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, lo));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, hi));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, hi));
    }

    private void Emit(AsmItem item) => _items.Add(item);
    private string NewLabel(string prefix) => $"__L_{prefix}_{_labelCounter++}";
}
