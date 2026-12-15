using System.Collections.Generic;
using System.Linq;
using Tedd.Commodore.C128Compiler.Diagnostics;

namespace Tedd.Commodore.C128Compiler;

/// <summary>
/// Metrics recording how many optimizations were performed during compilation.
/// </summary>
public sealed class OptimizationStats
{
    public int ConstantsFolded { get; set; }
    public int ConstantCallsFolded { get; set; }
    public int ConstantsPropagated { get; set; }
    public int BranchesFolded { get; set; }
    public int FunctionsInlined { get; set; }
    public int LoopsUnrolled { get; set; }
    public int AlgebraicSimplifications { get; set; }
    public int StrengthReductions { get; set; }
    public int DeadStatementsRemoved { get; set; }
    public int DeadFunctionsRemoved { get; set; }
    public int PeepholeOptimizations { get; set; }
    public int ZeroPageVariablesAllocated { get; set; }
    public int TailCallsOptimized { get; set; }
    public int LongBranchesRelaxed { get; set; }
    public int HardwareEventsCompiled { get; set; }
}

/// <summary>
/// Result of compiling C128C source code for Commodore 128 or Commodore 64.
/// </summary>
public sealed class CompilerResult
{
    public bool Success { get; init; }
    public TargetPlatform Target { get; init; }
    public byte[] MachineCode { get; init; } = System.Array.Empty<byte>();
    public byte[] PrgBytes { get; init; } = System.Array.Empty<byte>();
    public ushort LoadAddress { get; init; }
    public ushort EntryPoint { get; init; }
    public string AssemblyListing { get; init; } = string.Empty;
    public IReadOnlyList<CompilerDiagnostic> Diagnostics { get; init; } = System.Array.Empty<CompilerDiagnostic>();
    public IReadOnlyDictionary<string, ushort> Symbols { get; init; } = new Dictionary<string, ushort>();
    public OptimizationStats Stats { get; init; } = new();

    public IEnumerable<CompilerDiagnostic> Errors => Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);
    public IEnumerable<CompilerDiagnostic> Warnings => Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning);

    /// <summary>
    /// Formats all diagnostics with source snippets and carets for console/IDE output.
    /// </summary>
    public string FormatDiagnostics(string? sourceText = null)
    {
        return string.Join(System.Environment.NewLine + System.Environment.NewLine,
            Diagnostics.Select(d => d.Format(sourceText)));
    }
}
