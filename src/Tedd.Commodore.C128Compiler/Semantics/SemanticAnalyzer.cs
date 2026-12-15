using System;
using System.Collections.Generic;
using System.Linq;
using Tedd.Commodore.C128Compiler.Diagnostics;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler.Semantics;

internal sealed class SemanticAnalyzer
{
    private readonly DiagnosticBag _diagnostics;
    private readonly CompilerOptions _options;
    private readonly SemanticModel _model = new();
    private readonly Stack<Dictionary<string, VariableSymbol>> _scopes = new();
    private FunctionSymbol? _currentFunction;
    private EventHandlerDecl? _currentEvent;
    private int _loopDepth;
    private int _switchDepth;
    private int _localCounter;

    public SemanticAnalyzer(DiagnosticBag diagnostics, CompilerOptions? options = null)
    {
        _diagnostics = diagnostics;
        _options = options ?? new CompilerOptions();
    }

    public SemanticModel Analyze(CompilationUnit unit)
    {
        RegisterBuiltInIntrinsics();

        // Pass 0: Enum declarations (compile-time constants)
        foreach (var e in unit.Enums)
            RegisterEnum(e);

        // Pass 1: Struct declarations
        foreach (var s in unit.Structs)
            RegisterStruct(s);

        // Pass 2: Global variables
        foreach (var g in unit.Globals)
            RegisterGlobal(g);

        // Pass 3: Function signatures (allows mutual recursion / forward calls)
        foreach (var f in unit.Functions)
            RegisterFunctionSignature(f);

        // Pass 4: Function bodies
        foreach (var f in unit.Functions)
        {
            if (_model.Functions.TryGetValue(f.Name, out var sym) && sym.Declaration == f)
                AnalyzeFunctionBody(sym);
        }

        // Pass 5: Hardware event handlers (virtual zero-overhead events)
        AnalyzeEventHandlers(unit);

        // Pass 6: Top-level inline asm blocks
        foreach (var asm in unit.TopLevelAsm)
            CaptureAsmSymbols(asm);

        if (_model.MainFunction is null)
        {
            _diagnostics.Error("C128E200", "Program does not define an entry point 'void main()' or 'static void Main()'.",
                SourceSpan.Synthetic, "Add 'void main() { ... }' or 'public static void Main() { ... }' to your program.");
        }

        return _model;
    }

    private void RegisterEnum(EnumDecl decl)
    {
        if (_model.Enums.ContainsKey(decl.Name))
        {
            _diagnostics.Error("C128E201", $"Duplicate enum definition '{decl.Name}'.", decl.Span);
            return;
        }
        var sym = new EnumSymbol(decl.Name, decl.Span);
        long nextVal = 0;
        foreach (var m in decl.Members)
        {
            if (sym.Members.ContainsKey(m.Name))
            {
                _diagnostics.Error("C128E202", $"Duplicate enum member '{m.Name}' in enum '{decl.Name}'.", m.Span);
                continue;
            }
            if (m.Value is not null)
            {
                AnalyzeExpr(m.Value);
                if (TryEvalConstInt(m.Value, out long v))
                    nextVal = v;
                else
                    _diagnostics.Error("C128E211", $"Enum member '{decl.Name}.{m.Name}' value must be a compile-time constant.", m.Value.Span);
            }
            sym.Members[m.Name] = nextVal++;
        }
        _model.Enums[decl.Name] = sym;
    }

    private void RegisterBuiltInIntrinsics()
    {
        // Core CPU / full-memory raw access / banking
        AddIntrinsic("peek", C128Type.U8, null, ("addr", C128Type.U16));
        AddIntrinsic("poke", C128Type.Void, null, ("addr", C128Type.U16), ("value", C128Type.U8));
        AddIntrinsic("peek16", C128Type.U16, null, ("addr", C128Type.U16));
        AddIntrinsic("poke16", C128Type.Void, null, ("addr", C128Type.U16), ("value", C128Type.U16));
        AddIntrinsic("memset", C128Type.Void, null, ("dst", C128Type.U16), ("value", C128Type.U8), ("count", C128Type.U16));
        AddIntrinsic("memcpy", C128Type.Void, null, ("dst", C128Type.U16), ("src", C128Type.U16), ("count", C128Type.U16));
        AddIntrinsic("set_bank", C128Type.Void, null, ("config", C128Type.U8));
        AddIntrinsic("sei", C128Type.Void, null);
        AddIntrinsic("cli", C128Type.Void, null);
        AddIntrinsic("nop", C128Type.Void, null);
        AddIntrinsic("kernal_chrout", C128Type.Void, null, ("ch", C128Type.U8));

        // C128-only hardware & full 128KB banked RAM intrinsics
        AddIntrinsic("fast_mode", C128Type.Void, TargetPlatform.C128);
        AddIntrinsic("slow_mode", C128Type.Void, TargetPlatform.C128);
        AddIntrinsic("vdc_write", C128Type.Void, TargetPlatform.C128, ("reg", C128Type.U8), ("value", C128Type.U8));
        AddIntrinsic("vdc_read", C128Type.U8, TargetPlatform.C128, ("reg", C128Type.U8));
        AddIntrinsic("c128_set_ram_bank", C128Type.Void, TargetPlatform.C128, ("bank", C128Type.U8));
        AddIntrinsic("c128_set_common_ram", C128Type.Void, TargetPlatform.C128, ("rcr", C128Type.U8));
        AddIntrinsic("peek_bank", C128Type.U8, TargetPlatform.C128, ("bank", C128Type.U8), ("addr", C128Type.U16));
        AddIntrinsic("poke_bank", C128Type.Void, TargetPlatform.C128, ("bank", C128Type.U8), ("addr", C128Type.U16), ("value", C128Type.U8));
        AddIntrinsic("peek16_bank", C128Type.U16, TargetPlatform.C128, ("bank", C128Type.U8), ("addr", C128Type.U16));
        AddIntrinsic("poke16_bank", C128Type.Void, TargetPlatform.C128, ("bank", C128Type.U8), ("addr", C128Type.U16), ("value", C128Type.U16));

        // C64-only hardware & full 64KB under-ROM RAM intrinsics
        AddIntrinsic("c64_set_pla", C128Type.Void, TargetPlatform.C64, ("config", C128Type.U8));
        AddIntrinsic("peek_ram", C128Type.U8, TargetPlatform.C64, ("addr", C128Type.U16));
        AddIntrinsic("poke_ram", C128Type.Void, TargetPlatform.C64, ("addr", C128Type.U16), ("value", C128Type.U8));

        // VIC-II / VIC-IIe complete API
        AddIntrinsic("vic_set_bank", C128Type.Void, null, ("bank", C128Type.U8));
        AddIntrinsic("vic_set_screen_char", C128Type.Void, null, ("screenSlot", C128Type.U8), ("charSlot", C128Type.U8));
        AddIntrinsic("vic_set_border", C128Type.Void, null, ("color", C128Type.U8));
        AddIntrinsic("vic_set_bg", C128Type.Void, null, ("color", C128Type.U8));
        AddIntrinsic("vic_set_bg_color", C128Type.Void, null, ("index", C128Type.U8), ("color", C128Type.U8));
        AddIntrinsic("vic_set_scroll_x", C128Type.Void, null, ("px", C128Type.U8));
        AddIntrinsic("vic_set_scroll_y", C128Type.Void, null, ("py", C128Type.U8));
        AddIntrinsic("vic_raster", C128Type.U8, null);
        AddIntrinsic("vic_wait_raster", C128Type.Void, null, ("line", C128Type.U8));
        AddIntrinsic("vic_set_bitmap_mode", C128Type.Void, null, ("enabled", C128Type.Bool));
        AddIntrinsic("vic_set_multicolor", C128Type.Void, null, ("enabled", C128Type.Bool));

        // Sprites, sprite banks, pointers & swapping
        AddIntrinsic("sprite_enable", C128Type.Void, null, ("index", C128Type.U8), ("enabled", C128Type.Bool));
        AddIntrinsic("sprite_enable_mask", C128Type.Void, null, ("mask", C128Type.U8));
        AddIntrinsic("sprite_set_pos", C128Type.Void, null, ("index", C128Type.U8), ("x", C128Type.U16), ("y", C128Type.U8));
        AddIntrinsic("sprite_set_color", C128Type.Void, null, ("index", C128Type.U8), ("color", C128Type.U8));
        AddIntrinsic("sprite_set_multicolor", C128Type.Void, null, ("index", C128Type.U8), ("enabled", C128Type.Bool));
        AddIntrinsic("sprite_set_mc_colors", C128Type.Void, null, ("c1", C128Type.U8), ("c2", C128Type.U8));
        AddIntrinsic("sprite_set_expand", C128Type.Void, null, ("index", C128Type.U8), ("expandX", C128Type.Bool), ("expandY", C128Type.Bool));
        AddIntrinsic("sprite_set_priority", C128Type.Void, null, ("index", C128Type.U8), ("behindBg", C128Type.Bool));
        AddIntrinsic("sprite_set_pointer", C128Type.Void, null, ("screenBase", C128Type.U16), ("index", C128Type.U8), ("block", C128Type.U8));
        AddIntrinsic("sprite_swap", C128Type.Void, null, ("screenBase", C128Type.U16), ("index", C128Type.U8), ("frameBlock", C128Type.U8));
        AddIntrinsic("sprite_bank_ptr", C128Type.U8, null, ("vicBankBase", C128Type.U16), ("spriteAddr", C128Type.U16));
        AddIntrinsic("sprite_collisions", C128Type.U8, null);
        AddIntrinsic("sprite_bg_collisions", C128Type.U8, null);

        // Charmap, pointers & screen drawing
        AddIntrinsic("charmap_set_ptr", C128Type.Void, null, ("screenSlot", C128Type.U8), ("charSlot", C128Type.U8));
        AddIntrinsic("char_ptr", C128Type.U8, null, ("vicBankBase", C128Type.U16), ("charAddr", C128Type.U16));
        AddIntrinsic("screen_ptr", C128Type.U8, null, ("vicBankBase", C128Type.U16), ("screenAddr", C128Type.U16));
        AddIntrinsic("screen_put", C128Type.Void, null, ("x", C128Type.U8), ("y", C128Type.U8), ("ch", C128Type.U8));
        AddIntrinsic("screen_put_at", C128Type.Void, null, ("screenBase", C128Type.U16), ("x", C128Type.U8), ("y", C128Type.U8), ("ch", C128Type.U8));
        AddIntrinsic("screen_color", C128Type.Void, null, ("x", C128Type.U8), ("y", C128Type.U8), ("color", C128Type.U8));
        AddIntrinsic("screen_clear", C128Type.Void, null, ("fillCode", C128Type.U8), ("color", C128Type.U8));

        // SID sound & sound banks
        AddIntrinsic("sid_set_volume", C128Type.Void, null, ("volume", C128Type.U8));
        AddIntrinsic("sid_voice_freq", C128Type.Void, null, ("voice", C128Type.U8), ("freq", C128Type.U16));
        AddIntrinsic("sid_voice_pw", C128Type.Void, null, ("voice", C128Type.U8), ("pw", C128Type.U16));
        AddIntrinsic("sid_voice_ctrl", C128Type.Void, null, ("voice", C128Type.U8), ("ctrl", C128Type.U8));
        AddIntrinsic("sid_voice_adsr", C128Type.Void, null, ("voice", C128Type.U8), ("ad", C128Type.U8), ("sr", C128Type.U8));
        AddIntrinsic("sid_filter", C128Type.Void, null, ("cutoff", C128Type.U16), ("resFilt", C128Type.U8), ("modeVol", C128Type.U8));
        AddIntrinsic("sid_silence", C128Type.Void, null);

        // Joysticks & keyboard
        AddIntrinsic("joy_read", C128Type.U8, null, ("port", C128Type.U8));
        AddIntrinsic("joy_up", C128Type.Bool, null, ("port", C128Type.U8));
        AddIntrinsic("joy_down", C128Type.Bool, null, ("port", C128Type.U8));
        AddIntrinsic("joy_left", C128Type.Bool, null, ("port", C128Type.U8));
        AddIntrinsic("joy_right", C128Type.Bool, null, ("port", C128Type.U8));
        AddIntrinsic("joy_fire", C128Type.Bool, null, ("port", C128Type.U8));
        AddIntrinsic("key_scan_row", C128Type.U8, null, ("rowMask", C128Type.U8));
        AddIntrinsic("key_pressed", C128Type.Bool, null, ("row", C128Type.U8), ("col", C128Type.U8));
    }

    private void AddIntrinsic(string name, C128Type returnType, TargetPlatform? requiredTarget, params (string Name, C128Type Type)[] parameters)
    {
        var fn = new FunctionSymbol(name, returnType, null, isIntrinsic: true, SourceSpan.Synthetic, requiredTarget);
        foreach (var (pName, pType) in parameters)
            fn.Parameters.Add(new VariableSymbol(pName, pType, StorageClass.Parameter, false, SourceSpan.Synthetic, $"__int_{name}_{pName}"));
        _model.Functions[name] = fn;
    }

    private void RegisterStruct(StructDecl decl)
    {
        if (_model.Structs.ContainsKey(decl.Name))
        {
            _diagnostics.Error("C128E201", $"Duplicate struct definition '{decl.Name}'.", decl.Span);
            return;
        }
        var sym = new StructSymbol(decl.Name, decl.Span);
        int offset = 0;
        foreach (var f in decl.Fields)
        {
            if (sym.FieldMap.ContainsKey(f.Name))
            {
                _diagnostics.Error("C128E202", $"Duplicate field '{f.Name}' in struct '{decl.Name}'.", f.Span);
                continue;
            }
            var fType = ResolveType(f.Type);
            if (fType.IsVoid)
                _diagnostics.Error("C128E203", $"Struct field '{f.Name}' cannot have type 'void'.", f.Span);
            var fs = new FieldSymbol(f.Name, fType, offset, f.Span);
            sym.Fields.Add(fs);
            sym.FieldMap[f.Name] = fs;
            offset += fType.SizeBytes;
        }
        sym.TotalSize = offset;
        _model.Structs[decl.Name] = sym;
    }

    private void RegisterGlobal(VarDeclStmt decl)
    {
        if (_model.Globals.ContainsKey(decl.Name))
        {
            _diagnostics.Error("C128E204", $"Global variable '{decl.Name}' is already defined.", decl.Span);
            return;
        }

        var type = ResolveType(decl.Type);
        if (type.IsVoid)
            _diagnostics.Error("C128E205", $"Variable '{decl.Name}' cannot have type 'void'.", decl.Span);

        // Infer unsized array length from initializer
        if (type.IsArray && type.ArrayLength < 0)
        {
            if (decl.Initializer is ArrayInitExpr ai)
                type = C128Type.ArrayOf(type.ElementType!, ai.Elements.Count, type.IsConst, type.IsVolatile);
            else if (decl.Initializer is StringLiteralExpr sl)
                type = C128Type.ArrayOf(type.ElementType!, sl.Value.Length + 1, type.IsConst, type.IsVolatile);
            else
                _diagnostics.Error("C128E206", $"Array '{decl.Name}' has no size and no initializer.", decl.Span);
        }

        ushort? fixedAddr = null;
        if (decl.AbsoluteAddress is not null)
        {
            AnalyzeExpr(decl.AbsoluteAddress);
            if (TryEvalConstInt(decl.AbsoluteAddress, out long addr))
            {
                if (addr < 0 || addr > 0xFFFF)
                    _diagnostics.Error("C128E207", $"Absolute address 0x{addr:X} for '{decl.Name}' is outside the 16-bit C128 address space ($0000-$FFFF).", decl.AbsoluteAddress.Span);
                else
                    fixedAddr = (ushort)addr;
            }
            else
            {
                _diagnostics.Error("C128E208", $"Absolute address for '{decl.Name}' must be a compile-time constant.", decl.AbsoluteAddress.Span);
            }
        }

        StorageClass storage = fixedAddr.HasValue ? StorageClass.AbsoluteHardware : StorageClass.Global;
        long? constVal = null;
        byte[]? initBytes = null;

        if (decl.Initializer is not null)
        {
            if (fixedAddr.HasValue)
            {
                _diagnostics.Error("C128E209", $"Hardware-mapped variable '{decl.Name}' (@ 0x{fixedAddr.Value:X4}) cannot have a static initializer.", decl.Initializer.Span,
                    "Assign to hardware-mapped registers inside main() or a function instead.");
            }
            else if (type.IsArray)
            {
                initBytes = EvaluateArrayInitializer(decl.Name, type, decl.Initializer);
            }
            else
            {
                var initType = AnalyzeExpr(decl.Initializer);
                if (!type.IsAssignableFrom(initType))
                    _diagnostics.Error("C128E210", $"Cannot initialize '{decl.Name}' of type '{type}' with value of type '{initType}'.", decl.Initializer.Span);

                if (TryEvalConstInt(decl.Initializer, out long v))
                {
                    if (type.IsConst && !type.IsVolatile)
                    {
                        storage = StorageClass.Constant;
                        constVal = v;
                    }
                    else
                    {
                        initBytes = EncodeScalar(v, type.SizeBytes);
                    }
                }
                else
                {
                    _diagnostics.Error("C128E211", $"Global variable '{decl.Name}' initializer must be a compile-time constant.", decl.Initializer.Span);
                }
            }
        }
        else if (type.IsConst && !fixedAddr.HasValue)
        {
            _diagnostics.Error("C128E212", $"Constant '{decl.Name}' must be initialized.", decl.Span);
        }

        var sym = new VariableSymbol(decl.Name, type, storage, decl.IsZeroPage, decl.Span, $"g_{SanitizeLabel(decl.Name)}")
        {
            FixedAddress = fixedAddr,
            CompileTimeValue = constVal,
            InitialData = initBytes
        };
        if (fixedAddr.HasValue)
        {
            sym.AllocatedAddress = fixedAddr.Value;
            sym.IsInZeroPage = fixedAddr.Value < 0x100;
        }

        _model.Globals[decl.Name] = sym;
        _model.GlobalList.Add(sym);
        _model.VarDeclSymbols[decl] = sym;
    }

    private byte[] EvaluateArrayInitializer(string name, C128Type arrayType, Expr init)
    {
        var elemType = arrayType.ElementType!;
        int totalBytes = arrayType.SizeBytes;
        var data = new byte[totalBytes];

        if (init is StringLiteralExpr sl)
        {
            if (elemType.SizeBytes != 1)
            {
                _diagnostics.Error("C128E213", $"String literal cannot initialize array of '{elemType}'.", init.Span);
                return data;
            }
            var encoded = EncodeString(sl.Value, sl.IsScreenCode);
            if (encoded.Length > arrayType.ArrayLength)
                _diagnostics.Error("C128E214", $"String literal (length {encoded.Length} incl. NUL) overflows '{name}[{arrayType.ArrayLength}]'.", init.Span);
            Array.Copy(encoded, 0, data, 0, Math.Min(encoded.Length, data.Length));
            return data;
        }

        if (init is ArrayInitExpr ai)
        {
            if (ai.Elements.Count > arrayType.ArrayLength)
                _diagnostics.Error("C128E215", $"Too many initializers ({ai.Elements.Count}) for array '{name}[{arrayType.ArrayLength}]'.", ai.Span);

            for (int i = 0; i < Math.Min(ai.Elements.Count, arrayType.ArrayLength); i++)
            {
                AnalyzeExpr(ai.Elements[i]);
                if (!TryEvalConstInt(ai.Elements[i], out long val))
                {
                    _diagnostics.Error("C128E216", $"Array initializer element {i} for '{name}' must be a compile-time constant.", ai.Elements[i].Span);
                    continue;
                }
                var bytes = EncodeScalar(val, elemType.SizeBytes);
                Array.Copy(bytes, 0, data, i * elemType.SizeBytes, elemType.SizeBytes);
            }
            return data;
        }

        _diagnostics.Error("C128E217", $"Invalid initializer for array '{name}'. Expected '{{ ... }}' or string literal.", init.Span);
        return data;
    }

    private void RegisterFunctionSignature(FunctionDecl decl)
    {
        if (_model.Functions.ContainsKey(decl.Name))
        {
            _diagnostics.Error("C128E218", $"Function '{decl.Name}' is already defined.", decl.Span);
            return;
        }

        var retType = ResolveType(decl.ReturnType);
        if (retType.IsArray || retType.IsStruct)
            _diagnostics.Error("C128E219", $"Function '{decl.Name}' cannot return aggregate type '{retType}'. Return a scalar or pointer instead.", decl.ReturnType.Span);

        var fn = new FunctionSymbol(decl.Name, retType, decl, isIntrinsic: false, decl.Span);
        var seenParams = new HashSet<string>();
        foreach (var p in decl.Parameters)
        {
            if (!seenParams.Add(p.Name))
            {
                _diagnostics.Error("C128E220", $"Duplicate parameter name '{p.Name}' in function '{decl.Name}'.", p.Span);
                continue;
            }
            var pType = ResolveType(p.Type);
            if (pType.IsVoid)
                _diagnostics.Error("C128E221", $"Parameter '{p.Name}' cannot have type 'void'.", p.Span);
            fn.Parameters.Add(new VariableSymbol(p.Name, pType, StorageClass.Parameter, false, p.Span, $"p_{SanitizeLabel(decl.Name)}_{p.Name}"));
        }

        _model.Functions[decl.Name] = fn;
        _model.UserFunctions.Add(fn);
        if (string.Equals(decl.Name, "main", StringComparison.OrdinalIgnoreCase) ||
            decl.Name.EndsWith(".main", StringComparison.OrdinalIgnoreCase))
        {
            _model.MainFunction = fn;
            fn.IsReachableFromMain = true;
        }
    }

    internal static string SanitizeLabel(string name) => name.Replace('.', '_');

    private void AnalyzeEventHandlers(CompilationUnit unit)
    {
        var seenRasterLines = new HashSet<int>();
        var seenSingleEvents = new HashSet<HardwareEventKind>();

        foreach (var ev in unit.Events)
        {
            if (ev.Kind == HardwareEventKind.Raster)
            {
                if (ev.Argument is null)
                {
                    _diagnostics.Error("C128E271", "'on raster' requires a raster line number, e.g. 'on raster(100) { ... }'.", ev.Span);
                }
                else
                {
                    AnalyzeExpr(ev.Argument);
                    if (TryEvalConstInt(ev.Argument, out long line))
                    {
                        if (line < 0 || line > 311)
                            _diagnostics.Error("C128E272", $"Raster line {line} is out of range (valid PAL/NTSC range: 0..311).", ev.Argument.Span);
                        else if (!seenRasterLines.Add((int)line))
                            _diagnostics.Error("C128E273", $"Duplicate 'on raster({line})' event handler.", ev.Span);
                        else
                            ev.ResolvedParameter = (int)line;
                    }
                    else
                    {
                        _diagnostics.Error("C128E274", "Raster event line must be a compile-time constant.", ev.Argument.Span);
                    }
                }
            }
            else
            {
                if (ev.Argument is not null)
                    _diagnostics.Error("C128E275", $"Event 'on {ev.EventName}' does not take an argument.", ev.Argument.Span);
                if (!seenSingleEvents.Add(ev.Kind))
                    _diagnostics.Error("C128E276", $"Duplicate 'on {ev.EventName}' event handler.", ev.Span);
            }

            _model.Events.Add(ev);
            var locals = new List<VariableSymbol>();
            _model.EventLocals[ev] = locals;

            _currentEvent = ev;
            _scopes.Clear();
            PushScope();
            AnalyzeBlock(ev.Body, createScope: false);
            PopScope();
            _currentEvent = null;
        }
    }

    private void AnalyzeFunctionBody(FunctionSymbol fn)
    {
        _currentFunction = fn;
        _scopes.Clear();
        PushScope();
        foreach (var p in fn.Parameters)
            _scopes.Peek()[p.Name] = p;

        AnalyzeBlock(fn.Declaration!.Body, createScope: false);
        PopScope();
        _currentFunction = null;
    }

    private void PushScope() => _scopes.Push(new Dictionary<string, VariableSymbol>());
    private void PopScope() => _scopes.Pop();

    private void AnalyzeBlock(BlockStmt block, bool createScope = true)
    {
        if (createScope) PushScope();
        foreach (var stmt in block.Statements)
            AnalyzeStmt(stmt);
        if (createScope) PopScope();
    }

    private void AnalyzeStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case BlockStmt b:
                AnalyzeBlock(b);
                break;

            case VarDeclStmt v:
                AnalyzeLocalVarDecl(v);
                break;

            case ExprStmt e:
                AnalyzeExpr(e.Expression);
                break;

            case IfStmt ifs:
                AnalyzeCondition(ifs.Condition);
                AnalyzeStmt(ifs.ThenBranch);
                if (ifs.ElseBranch is not null) AnalyzeStmt(ifs.ElseBranch);
                break;

            case WhileStmt w:
                AnalyzeCondition(w.Condition);
                _loopDepth++;
                AnalyzeStmt(w.Body);
                _loopDepth--;
                break;

            case DoWhileStmt dw:
                _loopDepth++;
                AnalyzeStmt(dw.Body);
                _loopDepth--;
                AnalyzeCondition(dw.Condition);
                break;

            case ForStmt f:
                PushScope();
                if (f.Initializer is not null) AnalyzeStmt(f.Initializer);
                if (f.Condition is not null) AnalyzeCondition(f.Condition);
                if (f.Increment is not null) AnalyzeExpr(f.Increment);
                _loopDepth++;
                AnalyzeStmt(f.Body);
                _loopDepth--;
                PopScope();
                break;

            case ForEachStmt fe:
                AnalyzeForEach(fe);
                break;

            case SwitchStmt sw:
                var swType = AnalyzeExpr(sw.Expression);
                if (!swType.IsNumeric)
                    _diagnostics.Error("C128E222", $"Switch expression must be an integer or bool, got '{swType}'.", sw.Expression.Span);
                _switchDepth++;
                var seenCases = new HashSet<long>();
                bool seenDefault = false;
                foreach (var c in sw.Cases)
                {
                    if (c.MatchExpr is null)
                    {
                        if (seenDefault)
                            _diagnostics.Error("C128E223", "Duplicate 'default' label in switch statement.", c.Span);
                        seenDefault = true;
                    }
                    else
                    {
                        AnalyzeExpr(c.MatchExpr);
                        if (TryEvalConstInt(c.MatchExpr, out long cv))
                        {
                            if (!seenCases.Add(cv))
                                _diagnostics.Error("C128E224", $"Duplicate case value '{cv}' in switch statement.", c.MatchExpr.Span);
                        }
                        else
                        {
                            _diagnostics.Error("C128E225", "Switch case label must be a compile-time integer constant.", c.MatchExpr.Span);
                        }
                    }
                    foreach (var s in c.Statements) AnalyzeStmt(s);
                }
                _switchDepth--;
                break;

            case ReturnStmt r:
                if (_currentEvent is not null)
                {
                    if (r.Value is not null)
                        _diagnostics.Error("C128E226", "Hardware event handler cannot return a value.", r.Value.Span);
                    break;
                }
                if (_currentFunction!.Type.IsVoid)
                {
                    if (r.Value is not null)
                        _diagnostics.Error("C128E226", $"Void function '{_currentFunction.Name}' cannot return a value.", r.Value.Span);
                }
                else
                {
                    if (r.Value is null)
                    {
                        _diagnostics.Error("C128E227", $"Function '{_currentFunction.Name}' must return a value of type '{_currentFunction.Type}'.", r.Span);
                    }
                    else
                    {
                        var rt = AnalyzeExpr(r.Value);
                        if (!_currentFunction.Type.IsAssignableFrom(rt))
                            _diagnostics.Error("C128E228", $"Cannot return type '{rt}' from function '{_currentFunction.Name}' returning '{_currentFunction.Type}'.", r.Value.Span);
                    }
                }
                break;

            case BreakStmt br:
                if (_loopDepth == 0 && _switchDepth == 0)
                    _diagnostics.Error("C128E229", "'break' statement can only be used inside a loop or switch.", br.Span);
                break;

            case ContinueStmt co:
                if (_loopDepth == 0)
                    _diagnostics.Error("C128E230", "'continue' statement can only be used inside a loop.", co.Span);
                break;

            case AsmStmt asm:
                CaptureAsmSymbols(asm);
                break;
        }
    }

    private void CaptureAsmSymbols(AsmStmt asm)
    {
        // Capture all globals first, then overlay enclosing local scopes (innermost wins)
        foreach (var kv in _model.Globals)
            asm.VisibleSymbols[kv.Key] = kv.Value;

        var scopeList = _scopes.Reverse();
        foreach (var scope in scopeList)
            foreach (var kv in scope)
                asm.VisibleSymbols[kv.Key] = kv.Value;

        // Mark any visible variable or user function whose identifier appears in the asm source as used/reachable
        foreach (var kv in asm.VisibleSymbols)
        {
            if (ContainsIdentifierWord(asm.Source, kv.Key))
            {
                kv.Value.ReadCount++;
                kv.Value.WriteCount++;
            }
        }
        foreach (var fn in _model.UserFunctions)
        {
            if (ContainsIdentifierWord(asm.Source, fn.Name))
            {
                fn.CallCount++;
                fn.IsReachableFromMain = true;
            }
        }
    }

    private static bool ContainsIdentifierWord(string text, string word)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(word)) return false;
        int idx = 0;
        while ((idx = text.IndexOf(word, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !(char.IsLetterOrDigit(text[idx - 1]) || text[idx - 1] == '_');
            int end = idx + word.Length;
            bool rightOk = end >= text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] == '_');
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    private void AnalyzeForEach(ForEachStmt fe)
    {
        var collType = AnalyzeExpr(fe.Collection);
        if (!collType.IsArray || collType.ArrayLength < 0)
        {
            _diagnostics.Error("C128E258", $"'foreach' requires a fixed-size array, got '{collType}'.", fe.Collection.Span);
            return;
        }

        string idxName = $"__fe_i_{_localCounter++}";
        var idxTypeRef = TypeRef.MakePrimitive(collType.ArrayLength <= 255 ? PrimitiveKind.U8 : PrimitiveKind.U16, fe.Span);
        var idxInit = new VarDeclStmt(idxTypeRef, idxName, false, null, new IntLiteralExpr(0, fe.Span), fe.Span);
        var idxCond = new BinaryExpr(BinaryOp.Lt, new IdentifierExpr(idxName, fe.Span), new IntLiteralExpr(collType.ArrayLength, fe.Span), fe.Span);
        var idxInc = new UnaryExpr(UnaryOp.PostInc, new IdentifierExpr(idxName, fe.Span), fe.Span);
        var elemDecl = new VarDeclStmt(fe.ItemType, fe.ItemName, false, null,
            new IndexExpr(fe.Collection, new IdentifierExpr(idxName, fe.Span), fe.Span), fe.Span);

        var bodyStmts = new List<Stmt> { elemDecl };
        if (fe.Body is BlockStmt blk) bodyStmts.AddRange(blk.Statements);
        else bodyStmts.Add(fe.Body);

        var lowered = new ForStmt(idxInit, idxCond, idxInc, new BlockStmt(bodyStmts, fe.Body.Span), fe.Span);
        fe.LoweredFor = lowered;
        AnalyzeStmt(lowered);
    }

    private void AnalyzeLocalVarDecl(VarDeclStmt v)
    {
        var currentScope = _scopes.Peek();
        if (currentScope.ContainsKey(v.Name))
        {
            _diagnostics.Error("C128E231", $"Local variable '{v.Name}' is already declared in this scope.", v.Span);
            return;
        }

        C128Type type;
        if (v.Type.IsVarInferred)
        {
            if (v.Initializer is null)
            {
                _diagnostics.Error("C128E259", $"Implicitly typed variable 'var {v.Name}' must be initialized.", v.Span);
                type = C128Type.U8;
            }
            else
            {
                type = AnalyzeExpr(v.Initializer).Unqualified();
            }
        }
        else
        {
            type = ResolveType(v.Type);
        }

        if (type.IsVoid)
            _diagnostics.Error("C128E205", $"Variable '{v.Name}' cannot have type 'void'.", v.Span);

        if (v.AbsoluteAddress is not null)
            _diagnostics.Error("C128E232", $"Absolute address mapping '@' is only allowed on global variables, not local '{v.Name}'.", v.AbsoluteAddress.Span);

        long? constVal = null;
        StorageClass storage = StorageClass.Local;

        if (v.Initializer is not null)
        {
            var initType = v.Type.IsVarInferred ? type : AnalyzeExpr(v.Initializer);
            if (!type.IsAssignableFrom(initType))
                _diagnostics.Error("C128E210", $"Cannot initialize '{v.Name}' of type '{type}' with value of type '{initType}'.", v.Initializer.Span);

            if (type.IsConst && !type.IsVolatile && TryEvalConstInt(v.Initializer, out long cv))
            {
                storage = StorageClass.Constant;
                constVal = cv;
            }
        }
        else if (type.IsConst)
        {
            _diagnostics.Error("C128E212", $"Constant '{v.Name}' must be initialized.", v.Span);
        }

        string ownerName = SanitizeLabel(_currentFunction?.Name ?? $"ev_{_currentEvent?.EventName}");
        string label = $"l_{ownerName}_{v.Name}_{_localCounter++}";
        var sym = new VariableSymbol(v.Name, type, storage, v.IsZeroPage, v.Span, label)
        {
            CompileTimeValue = constVal
        };
        if (v.Initializer is not null) sym.WriteCount++;

        currentScope[v.Name] = sym;
        if (_currentFunction is not null)
            _currentFunction.Locals.Add(sym);
        else if (_currentEvent is not null)
            _model.EventLocals[_currentEvent].Add(sym);
        _model.VarDeclSymbols[v] = sym;
    }

    private void AnalyzeCondition(Expr cond)
    {
        var t = AnalyzeExpr(cond);
        if (!t.IsNumeric && !t.IsPointer)
            _diagnostics.Error("C128E233", $"Condition expression must be numeric or pointer, got '{t}'.", cond.Span);
    }

    private C128Type AnalyzeExpr(Expr expr, bool isWriteTarget = false)
    {
        C128Type result = expr switch
        {
            IntLiteralExpr il => InferIntLiteralType(il.Value),
            BoolLiteralExpr => C128Type.Bool,
            StringLiteralExpr => C128Type.PointerOf(C128Type.U8.WithQualifiers(true, false)),
            IdentifierExpr id => AnalyzeIdentifier(id, isWriteTarget),
            UnaryExpr u => AnalyzeUnary(u),
            BinaryExpr b => AnalyzeBinary(b),
            AssignExpr a => AnalyzeAssign(a),
            TernaryExpr t => AnalyzeTernary(t),
            CallExpr c => AnalyzeCall(c),
            IndexExpr idx => AnalyzeIndex(idx),
            MemberExpr mem => AnalyzeMember(mem, isWriteTarget),
            CastExpr cast => AnalyzeCast(cast),
            SizeOfExpr sz => AnalyzeSizeOf(sz),
            ArrayInitExpr => C128Type.Void,
            _ => C128Type.U8
        };

        expr.ResolvedType = result;
        return result;
    }

    private static C128Type InferIntLiteralType(long value)
    {
        if (value >= 0 && value <= 255) return C128Type.U8;
        if (value >= -128 && value <= 127) return C128Type.I8;
        if (value >= 0 && value <= 65535) return C128Type.U16;
        return C128Type.I16;
    }

    private C128Type AnalyzeIdentifier(IdentifierExpr id, bool isWriteTarget)
    {
        var sym = LookupVariable(id.Name);
        if (sym is null)
        {
            var candidates = _scopes.SelectMany(s => s.Keys).Concat(_model.Globals.Keys);
            string? suggestion = DiagnosticBag.FindClosestMatch(id.Name, candidates);
            string? hint = suggestion is not null ? $"Did you mean '{suggestion}'?" : null;
            _diagnostics.Error("C128E234", $"Undefined identifier '{id.Name}'.", id.Span, hint);
            return C128Type.U8;
        }

        id.ResolvedSymbol = sym;
        if (isWriteTarget) sym.WriteCount++;
        else sym.ReadCount++;
        return sym.Type;
    }

    private C128Type AnalyzeUnary(UnaryExpr u)
    {
        if (u.Op is UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.PostInc or UnaryOp.PostDec)
        {
            var t = AnalyzeExpr(u.Operand, isWriteTarget: true);
            ValidateLValue(u.Operand, "increment/decrement");
            if (!t.IsNumeric && !t.IsPointer)
                _diagnostics.Error("C128E235", $"Cannot apply increment/decrement to type '{t}'.", u.Span);
            return t.Unqualified();
        }

        var opType = AnalyzeExpr(u.Operand);
        switch (u.Op)
        {
            case UnaryOp.Negate:
                if (!opType.IsNumeric)
                    _diagnostics.Error("C128E236", $"Cannot negate value of type '{opType}'.", u.Span);
                return opType.Is16Bit ? C128Type.I16 : C128Type.I8;

            case UnaryOp.BitNot:
                if (!opType.IsNumeric)
                    _diagnostics.Error("C128E237", $"Bitwise NOT '~' requires an integer operand, got '{opType}'.", u.Span);
                return opType.Unqualified();

            case UnaryOp.LogNot:
                return C128Type.Bool;

            case UnaryOp.Deref:
                if (opType.IsPointer) return opType.Pointee!;
                if (opType.IsArray) return opType.ElementType!;
                _diagnostics.Error("C128E238", $"Cannot dereference non-pointer type '{opType}'.", u.Span);
                return C128Type.U8;

            case UnaryOp.AddressOf:
                if (u.Operand is not (IdentifierExpr or IndexExpr or MemberExpr))
                    _diagnostics.Error("C128E239", "Cannot take the address of a temporary/rvalue expression.", u.Span);
                return C128Type.PointerOf(opType);

            default:
                return opType;
        }
    }

    private C128Type AnalyzeBinary(BinaryExpr b)
    {
        var lt = AnalyzeExpr(b.Left);
        var rt = AnalyzeExpr(b.Right);

        if (b.Op is BinaryOp.LogAnd or BinaryOp.LogOr)
            return C128Type.Bool;

        if (b.Op is BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge)
        {
            if ((!lt.IsNumeric && !lt.IsPointer) || (!rt.IsNumeric && !rt.IsPointer))
                _diagnostics.Error("C128E240", $"Cannot compare '{lt}' with '{rt}'.", b.Span);
            return C128Type.Bool;
        }

        if (b.Op is BinaryOp.Div or BinaryOp.Mod)
        {
            if (TryEvalConstInt(b.Right, out long rv) && rv == 0)
            {
                _diagnostics.Error("C128E241",
                    b.Op == BinaryOp.Div ? "Division by zero." : "Modulo by zero.",
                    b.Right.Span, "The right-hand operand evaluates to constant 0.");
            }
        }

        if ((lt.IsPointer || lt.IsArray) && b.Op is BinaryOp.Add or BinaryOp.Sub && rt.IsInteger)
            return lt.IsArray ? C128Type.PointerOf(lt.ElementType!) : lt.Unqualified();

        if (!lt.IsNumeric || !rt.IsNumeric)
        {
            _diagnostics.Error("C128E242", $"Operator '{b.Op}' cannot be applied to '{lt}' and '{rt}'.", b.Span);
            return C128Type.U8;
        }

        return C128Type.CommonArithmetic(lt, rt);
    }

    private C128Type AnalyzeAssign(AssignExpr a)
    {
        var targetType = AnalyzeExpr(a.Target, isWriteTarget: true);
        if (a.CompoundOp is not null && a.Target is IdentifierExpr id && id.ResolvedSymbol is VariableSymbol vs)
            vs.ReadCount++; // compound assignment also reads the target

        var valueType = AnalyzeExpr(a.Value);
        ValidateLValue(a.Target, "assignment");

        if (a.CompoundOp is BinaryOp.Div or BinaryOp.Mod && TryEvalConstInt(a.Value, out long rv) && rv == 0)
            _diagnostics.Error("C128E241", "Division or modulo by zero in compound assignment.", a.Value.Span);

        if (!targetType.IsAssignableFrom(valueType))
            _diagnostics.Error("C128E243", $"Cannot assign value of type '{valueType}' to target of type '{targetType}'.", a.Span);

        return targetType.Unqualified();
    }

    private C128Type AnalyzeTernary(TernaryExpr t)
    {
        AnalyzeCondition(t.Condition);
        var tt = AnalyzeExpr(t.ThenExpr);
        var et = AnalyzeExpr(t.ElseExpr);
        if (tt.Equals(et)) return tt.Unqualified();
        if (tt.IsNumeric && et.IsNumeric) return C128Type.CommonArithmetic(tt, et);
        _diagnostics.Error("C128E244", $"Incompatible branch types '{tt}' and '{et}' in ternary expression.", t.Span);
        return tt;
    }

    private C128Type AnalyzeCall(CallExpr c)
    {
        if (!_model.Functions.TryGetValue(c.Callee, out var fn))
        {
            // Also check enclosing class scope (e.g. calling Helper() from Program.Main() or MyClass.Method())
            if (_currentFunction is not null)
            {
                int dot = _currentFunction.Name.IndexOf('.');
                if (dot > 0)
                {
                    string qualified = _currentFunction.Name.Substring(0, dot + 1) + c.Callee;
                    _model.Functions.TryGetValue(qualified, out fn);
                }
            }
        }
        if (fn is null)
        {
            string? suggestion = DiagnosticBag.FindClosestMatch(c.Callee, _model.Functions.Keys);
            string? hint = suggestion is not null ? $"Did you mean '{suggestion}(...)'?" : null;
            _diagnostics.Error("C128E245", $"Undefined function '{c.Callee}'.", c.Span, hint);
            foreach (var arg in c.Arguments) AnalyzeExpr(arg);
            return C128Type.U8;
        }

        c.ResolvedFunction = fn;
        fn.CallCount++;

        if (fn.RequiredTarget.HasValue && fn.RequiredTarget.Value != _options.Target)
        {
            _diagnostics.Error("C128E270",
                $"Intrinsic '{fn.Name}' is only available when targeting {fn.RequiredTarget.Value}, but current target is {_options.Target}.",
                c.Span, $"Switch CompilerOptions.Target to TargetPlatform.{fn.RequiredTarget.Value} or remove the call.");
        }

        if (c.Arguments.Count != fn.Parameters.Count)
        {
            _diagnostics.Error("C128E246",
                $"Function '{fn.Name}' expects {fn.Parameters.Count} argument(s), but {c.Arguments.Count} were provided.",
                c.Span);
        }

        for (int i = 0; i < c.Arguments.Count; i++)
        {
            var argType = AnalyzeExpr(c.Arguments[i]);
            if (i < fn.Parameters.Count)
            {
                var paramType = fn.Parameters[i].Type;
                if (!paramType.IsAssignableFrom(argType))
                {
                    _diagnostics.Error("C128E247",
                        $"Argument {i + 1} ('{fn.Parameters[i].Name}') of '{fn.Name}' expects '{paramType}', but got '{argType}'.",
                        c.Arguments[i].Span);
                }
            }
        }

        return fn.Type;
    }

    private C128Type AnalyzeIndex(IndexExpr idx)
    {
        var targetType = AnalyzeExpr(idx.Target);
        var indexType = AnalyzeExpr(idx.Index);

        if (!indexType.IsNumeric)
            _diagnostics.Error("C128E248", $"Array/pointer index must be an integer, got '{indexType}'.", idx.Index.Span);

        if (targetType.IsArray)
        {
            if (TryEvalConstInt(idx.Index, out long ci) && (ci < 0 || ci >= targetType.ArrayLength))
            {
                _diagnostics.Error("C128E249",
                    $"Array index {ci} is out of bounds for array of length {targetType.ArrayLength}.",
                    idx.Index.Span, $"Valid indices are 0..{targetType.ArrayLength - 1}.");
            }
            return targetType.ElementType!.WithQualifiers(targetType.IsConst || targetType.ElementType.IsConst,
                targetType.IsVolatile || targetType.ElementType.IsVolatile);
        }

        if (targetType.IsPointer)
            return targetType.Pointee!;

        _diagnostics.Error("C128E250", $"Cannot index into non-array, non-pointer type '{targetType}'.", idx.Span);
        return C128Type.U8;
    }

    private C128Type AnalyzeMember(MemberExpr mem, bool isWriteTarget = false)
    {
        // 1. Enum member access: `Direction.Up` (zero-overhead compile-time constant!)
        if (!mem.IsPointerArrow && mem.Target is IdentifierExpr enumId && _model.Enums.TryGetValue(enumId.Name, out var enumSym))
        {
            if (enumSym.Members.TryGetValue(mem.MemberName, out long val))
            {
                mem.ResolvedConstValue = val;
                return InferIntLiteralType(val);
            }
            string? sug = DiagnosticBag.FindClosestMatch(mem.MemberName, enumSym.Members.Keys);
            _diagnostics.Error("C128E253", $"Enum '{enumSym.Name}' has no member named '{mem.MemberName}'.",
                mem.Span, sug is not null ? $"Did you mean '{sug}'?" : null);
            return C128Type.U8;
        }

        // 2. Static class field/const access: `Config.Speed`
        if (!mem.IsPointerArrow && mem.Target is IdentifierExpr clsId)
        {
            string qualified = $"{clsId.Name}.{mem.MemberName}";
            if (_model.Globals.TryGetValue(qualified, out var staticSym))
            {
                mem.ResolvedStaticSymbol = staticSym;
                if (isWriteTarget) staticSym.WriteCount++;
                else staticSym.ReadCount++;
                if (staticSym.Storage == StorageClass.Constant && staticSym.CompileTimeValue.HasValue)
                    mem.ResolvedConstValue = staticSym.CompileTimeValue.Value;
                return staticSym.Type;
            }
        }

        var targetType = AnalyzeExpr(mem.Target);

        // 3. C#/Java array length property: `arr.Length` or `arr.length` (compile-time constant!)
        if (!mem.IsPointerArrow && targetType.IsArray &&
            (mem.MemberName == "Length" || mem.MemberName == "length"))
        {
            mem.ResolvedConstValue = targetType.ArrayLength;
            return targetType.ArrayLength <= 255 ? C128Type.U8 : C128Type.U16;
        }

        StructSymbol? st = null;
        if (mem.IsPointerArrow)
        {
            if (targetType.IsPointer && targetType.Pointee!.IsStruct)
                st = targetType.Pointee.Struct;
            else
                _diagnostics.Error("C128E251", $"Operator '->' requires a pointer to struct, got '{targetType}'.", mem.Span);
        }
        else
        {
            if (targetType.IsStruct)
                st = targetType.Struct;
            else
                _diagnostics.Error("C128E252", $"Operator '.' requires a struct value, got '{targetType}'.", mem.Span);
        }

        if (st is null) return C128Type.U8;

        if (!st.FieldMap.TryGetValue(mem.MemberName, out var field))
        {
            string? suggestion = DiagnosticBag.FindClosestMatch(mem.MemberName, st.FieldMap.Keys);
            _diagnostics.Error("C128E253", $"Struct '{st.Name}' has no field named '{mem.MemberName}'.",
                mem.Span, suggestion is not null ? $"Did you mean '{suggestion}'?" : null);
            return C128Type.U8;
        }

        mem.ResolvedFieldOffset = field.Offset;
        return field.Type.WithQualifiers(targetType.IsConst || field.Type.IsConst, targetType.IsVolatile || field.Type.IsVolatile);
    }

    private C128Type AnalyzeCast(CastExpr cast)
    {
        AnalyzeExpr(cast.Operand);
        return ResolveType(cast.TargetType);
    }

    private C128Type AnalyzeSizeOf(SizeOfExpr sz)
    {
        ResolveType(sz.TargetType);
        return C128Type.U16;
    }

    private void ValidateLValue(Expr target, string context)
    {
        switch (target)
        {
            case IdentifierExpr id:
                if (id.ResolvedSymbol is VariableSymbol vs && vs.Type.IsConst)
                    _diagnostics.Error("C128E254", $"Cannot modify 'const' variable '{vs.Name}' in {context}.", target.Span);
                else if (id.ResolvedSymbol is VariableSymbol arr && arr.Type.IsArray)
                    _diagnostics.Error("C128E255", $"Cannot assign directly to array '{arr.Name}'.", target.Span);
                return;

            case UnaryExpr { Op: UnaryOp.Deref } d:
                if (d.ResolvedType?.IsConst == true)
                    _diagnostics.Error("C128E254", $"Cannot modify 'const' memory through pointer in {context}.", target.Span);
                return;

            case IndexExpr idx:
                if (idx.ResolvedType?.IsConst == true)
                    _diagnostics.Error("C128E254", $"Cannot modify 'const' array/pointer element in {context}.", target.Span);
                return;

            case MemberExpr mem:
                if (mem.ResolvedType?.IsConst == true)
                    _diagnostics.Error("C128E254", $"Cannot modify 'const' struct field '{mem.MemberName}' in {context}.", target.Span);
                return;

            default:
                _diagnostics.Error("C128E256", $"Left-hand side of {context} is not a modifiable lvalue.", target.Span);
                return;
        }
    }

    private VariableSymbol? LookupVariable(string name)
    {
        foreach (var scope in _scopes)
            if (scope.TryGetValue(name, out var sym))
                return sym;
        if (_model.Globals.TryGetValue(name, out var g))
            return g;
        if (_currentFunction is not null)
        {
            int dot = _currentFunction.Name.IndexOf('.');
            if (dot > 0 && _model.Globals.TryGetValue(_currentFunction.Name.Substring(0, dot + 1) + name, out var cg))
                return cg;
        }
        return null;
    }

    public C128Type ResolveType(TypeRef typeRef)
    {
        if (typeRef.IsPointer)
            return C128Type.PointerOf(ResolveType(typeRef.Pointee!), typeRef.IsConst, typeRef.IsVolatile);

        if (typeRef.IsArray)
            return C128Type.ArrayOf(ResolveType(typeRef.ElementType!), typeRef.ArrayLength ?? -1, typeRef.IsConst, typeRef.IsVolatile);

        if (typeRef.IsStruct)
        {
            // Enums are represented as 8-bit/16-bit integer values with zero overhead
            if (_model.Enums.ContainsKey(typeRef.StructName!))
                return C128Type.U8.WithQualifiers(typeRef.IsConst, typeRef.IsVolatile);

            if (!_model.Structs.TryGetValue(typeRef.StructName!, out var s))
            {
                _diagnostics.Error("C128E257", $"Unknown type '{typeRef.StructName}'.", typeRef.Span);
                return C128Type.U8;
            }
            return C128Type.StructOf(s, typeRef.IsConst, typeRef.IsVolatile);
        }

        var baseType = typeRef.Primitive switch
        {
            PrimitiveKind.Void => C128Type.Void,
            PrimitiveKind.Bool => C128Type.Bool,
            PrimitiveKind.U8 => C128Type.U8,
            PrimitiveKind.I8 => C128Type.I8,
            PrimitiveKind.U16 => C128Type.U16,
            PrimitiveKind.I16 => C128Type.I16,
            _ => C128Type.U8
        };
        return baseType.WithQualifiers(typeRef.IsConst, typeRef.IsVolatile);
    }

    public bool TryEvalConstInt(Expr expr, out long value)
    {
        switch (expr)
        {
            case IntLiteralExpr il:
                value = il.Value;
                return true;
            case BoolLiteralExpr bl:
                value = bl.Value ? 1 : 0;
                return true;
            case IdentifierExpr id when id.ResolvedSymbol is VariableSymbol { CompileTimeValue: not null } vs:
                value = vs.CompileTimeValue.Value;
                return true;
            case MemberExpr { ResolvedConstValue: not null } mc:
                value = mc.ResolvedConstValue.Value;
                return true;
            case SizeOfExpr sz:
                value = ResolveType(sz.TargetType).SizeBytes;
                return true;
            case CastExpr c when TryEvalConstInt(c.Operand, out long cv):
                var t = ResolveType(c.TargetType);
                value = t.Primitive switch
                {
                    PrimitiveKind.Bool => cv != 0 ? 1 : 0,
                    PrimitiveKind.U8 => cv & 0xFF,
                    PrimitiveKind.I8 => (sbyte)cv,
                    PrimitiveKind.U16 => cv & 0xFFFF,
                    PrimitiveKind.I16 => (short)cv,
                    _ => cv
                };
                return true;
            case UnaryExpr u when TryEvalConstInt(u.Operand, out long uv):
                switch (u.Op)
                {
                    case UnaryOp.Negate: value = -uv; return true;
                    case UnaryOp.BitNot: value = ~uv; return true;
                    case UnaryOp.LogNot: value = uv == 0 ? 1 : 0; return true;
                }
                break;
            case BinaryExpr b when TryEvalConstInt(b.Left, out long lv) && TryEvalConstInt(b.Right, out long rv):
                switch (b.Op)
                {
                    case BinaryOp.Add: value = lv + rv; return true;
                    case BinaryOp.Sub: value = lv - rv; return true;
                    case BinaryOp.Mul: value = lv * rv; return true;
                    case BinaryOp.Div: if (rv == 0) { value = 0; return false; } value = lv / rv; return true;
                    case BinaryOp.Mod: if (rv == 0) { value = 0; return false; } value = lv % rv; return true;
                    case BinaryOp.BitAnd: value = lv & rv; return true;
                    case BinaryOp.BitOr: value = lv | rv; return true;
                    case BinaryOp.BitXor: value = lv ^ rv; return true;
                    case BinaryOp.Shl: value = lv << (int)rv; return true;
                    case BinaryOp.Shr: value = lv >> (int)rv; return true;
                    case BinaryOp.UShr: value = (long)((ulong)(lv & 0xFFFF) >> (int)rv); return true;
                    case BinaryOp.Eq: value = lv == rv ? 1 : 0; return true;
                    case BinaryOp.Ne: value = lv != rv ? 1 : 0; return true;
                    case BinaryOp.Lt: value = lv < rv ? 1 : 0; return true;
                    case BinaryOp.Le: value = lv <= rv ? 1 : 0; return true;
                    case BinaryOp.Gt: value = lv > rv ? 1 : 0; return true;
                    case BinaryOp.Ge: value = lv >= rv ? 1 : 0; return true;
                    case BinaryOp.LogAnd: value = (lv != 0 && rv != 0) ? 1 : 0; return true;
                    case BinaryOp.LogOr: value = (lv != 0 || rv != 0) ? 1 : 0; return true;
                }
                break;
            case TernaryExpr te when TryEvalConstInt(te.Condition, out long cv):
                return TryEvalConstInt(cv != 0 ? te.ThenExpr : te.ElseExpr, out value);
            case CallExpr call when call.Callee is "sprite_bank_ptr" or "char_ptr" or "screen_ptr" && call.Arguments.Count == 2:
                if (TryEvalConstInt(call.Arguments[0], out long bankBase) && TryEvalConstInt(call.Arguments[1], out long targetAddr))
                {
                    int shift = call.Callee == "sprite_bank_ptr" ? 6 : (call.Callee == "char_ptr" ? 11 : 10);
                    value = ((targetAddr - bankBase) >> shift) & 0xFF;
                    return true;
                }
                break;
        }
        value = 0;
        return false;
    }

    public static byte[] EncodeScalar(long value, int sizeBytes)
    {
        if (sizeBytes == 1) return new[] { (byte)(value & 0xFF) };
        return new[] { (byte)(value & 0xFF), (byte)((value >> 8) & 0xFF) };
    }

    public static byte[] EncodeString(string text, bool isScreenCode)
    {
        var bytes = new byte[text.Length + 1];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (isScreenCode)
                bytes[i] = ToScreenCode(c);
            else
                bytes[i] = ToPetscii(c);
        }
        bytes[text.Length] = 0;
        return bytes;
    }

    public static byte ToPetscii(char c)
    {
        if (c >= 'a' && c <= 'z') return (byte)(c - 'a' + 0x41); // uppercase PETSCII
        if (c >= 'A' && c <= 'Z') return (byte)(c - 'A' + 0xC1); // shifted PETSCII or standard
        return (byte)(c & 0xFF);
    }

    public static byte ToScreenCode(char c)
    {
        char up = char.ToUpperInvariant(c);
        if (up >= '@' && up <= '_') return (byte)(up - '@');
        if (up >= ' ' && up <= '?') return (byte)up;
        return (byte)(c & 0xFF);
    }
}
