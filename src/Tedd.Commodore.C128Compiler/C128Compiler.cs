using Tedd.Commodore.C128Compiler.CodeGen;
using Tedd.Commodore.C128Compiler.Diagnostics;
using Tedd.Commodore.C128Compiler.Optimization;
using Tedd.Commodore.C128Compiler.Preprocessing;
using Tedd.Commodore.C128Compiler.Semantics;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler;

/// <summary>
/// Public entry point for compiling C128C source code into Commodore 128 (MOS 8502 / 6502) machine code and PRG binaries.
/// </summary>
public static class C128Compiler
{
    /// <summary>
    /// Compiles a C128C source file from disk.
    /// </summary>
    public static CompilerResult CompileFile(string filePath, CompilerOptions? options = null)
    {
        if (filePath is null) throw new System.ArgumentNullException(nameof(filePath));
        string fullPath = System.IO.Path.GetFullPath(filePath);
        string source = System.IO.File.ReadAllText(fullPath);
        options ??= new CompilerOptions { SourceName = fullPath };
        return Compile(source, options);
    }

    /// <summary>
    /// Compiles <paramref name="source"/> with the specified <paramref name="options"/> (or C128 defaults).
    /// </summary>
    public static CompilerResult Compile(string source, CompilerOptions? options = null)
    {
        options ??= new CompilerOptions();
        var diagnostics = new DiagnosticBag();
        var stats = new OptimizationStats();

        // 1. Preprocess (#define, #include <c128.h>, etc.)
        var preprocessor = new Preprocessor();
        string preprocessed = preprocessor.Process(source, options, diagnostics);

        // 2. Lex
        var lexer = new Lexer(preprocessed, options.SourceName, diagnostics);
        var tokens = lexer.Tokenize();

        // 3. Parse
        var parser = new Parser(tokens, diagnostics);
        var unit = parser.ParseCompilationUnit();

        if (diagnostics.HasErrors)
            return Fail(diagnostics, stats);

        // 4. Semantic Analysis & Type Checking
        var sema = new SemanticAnalyzer(diagnostics, options);
        var model = sema.Analyze(unit);

        if (diagnostics.HasErrors)
            return Fail(diagnostics, stats, options.Target);

        // 5. Static Analysis (flow, uninitialized vars, unused symbols, C64/C128 hardware/ROM checks)
        var staticAnalyzer = new StaticAnalyzer(sema, model, diagnostics, options);
        staticAnalyzer.Analyze(unit);

        if (options.WarningsAsErrors)
            diagnostics.PromoteWarningsToErrors();

        if (diagnostics.HasErrors)
            return Fail(diagnostics, stats, options.Target);

        // 6. AST / IR Optimization (const-call folding, propagation, if/switch folding, selective inlining, unrolling)
        if (options.EnableOptimizations)
        {
            var optimizer = new AstOptimizer(sema, model, options, stats);
            optimizer.Optimize(unit);
        }

        // 7. MOS 6510 / 8502 Code Generation
        var codegen = new CodeGenerator6502(model, options, diagnostics, stats);
        var asmItems = codegen.Generate(unit);

        if (diagnostics.HasErrors)
            return Fail(diagnostics, stats, options.Target);

        // 8. Peephole Optimization
        if (options.EnablePeepholeOptimizations)
        {
            var peephole = new PeepholeOptimizer(stats);
            asmItems = peephole.Optimize(asmItems);
        }

        // 9. Machine Code & C64/C128 PRG Emission
        var emitter = new MachineCodeEmitter(model, options, diagnostics, stats);
        var (machineCode, prgBytes, loadAddr, entryPoint, listing, symbols) = emitter.Emit(asmItems);

        if (options.WarningsAsErrors)
            diagnostics.PromoteWarningsToErrors();

        return new CompilerResult
        {
            Success = !diagnostics.HasErrors,
            Target = options.Target,
            MachineCode = machineCode,
            PrgBytes = prgBytes,
            LoadAddress = loadAddr,
            EntryPoint = entryPoint,
            AssemblyListing = listing,
            Diagnostics = diagnostics.Items,
            Symbols = symbols,
            Stats = stats
        };
    }

    private static CompilerResult Fail(DiagnosticBag diagnostics, OptimizationStats stats, TargetPlatform target = TargetPlatform.C128) => new()
    {
        Success = false,
        Target = target,
        Diagnostics = diagnostics.Items,
        Stats = stats
    };
}
