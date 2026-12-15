namespace Tedd.Commodore.C128Compiler;

/// <summary>
/// Configuration options for compiling C128C source code to Commodore 128 (MOS 8502/6502) machine code.
/// </summary>
public sealed class CompilerOptions
{
    /// <summary>
    /// Base load address for the compiled program.
    /// Defaults to <c>$1C01</c> (standard Commodore 128 BASIC 7.0 start address) when <see cref="EmitBasicStub"/> is true,
    /// or <c>$1300</c> (C128 safe ML area in Bank 0) when raw binary mode is preferred.
    /// </summary>
    public ushort BaseAddress { get; init; } = 0x1C01;

    /// <summary>
    /// When true, prepends a Commodore 128 BASIC 7.0 <c>10 SYS &lt;entry&gt;</c> upstart stub at <see cref="BaseAddress"/>
    /// so the resulting PRG can be launched with <c>RUN</c>.
    /// </summary>
    public bool EmitBasicStub { get; init; } = true;

    /// <summary>
    /// Enables AST/IR optimizations (constant folding, constant propagation, algebraic simplification,
    /// strength reduction, dead code &amp; dead function elimination).
    /// </summary>
    public bool EnableOptimizations { get; init; } = true;

    /// <summary>
    /// Enables 6502/8502 peephole optimizations (redundant load/store elimination, register tracking,
    /// tail-call optimization, redundant CMP #0 removal, jump simplification).
    /// </summary>
    public bool EnablePeepholeOptimizations { get; init; } = true;

    /// <summary>
    /// Automatically promotes hot local/global variables and pointers into C128 safe zero-page slots.
    /// </summary>
    public bool EnableAutoZeroPage { get; init; } = true;

    /// <summary>
    /// Enables static analysis warnings (uninitialized variables, unused symbols, unreachable code,
    /// narrowing conversions, signed/unsigned mismatches, C128 hardware/ROM checks, etc.).
    /// </summary>
    public bool EnableStaticAnalysis { get; init; } = true;

    /// <summary>
    /// Treats all static analysis warnings as compilation errors.
    /// </summary>
    public bool WarningsAsErrors { get; init; }

    /// <summary>
    /// First usable zero-page address for compiler temporaries and promoted variables.
    /// Default <c>$02</c> (safe on C128 when BASIC is not running concurrently; <c>$00/$01</c> are 8502 I/O port).
    /// </summary>
    public byte ZeroPageStart { get; init; } = 0x02;

    /// <summary>
    /// Last inclusive usable zero-page address. Default <c>$8F</c> (leaves KERNAL/I/O ZP at <c>$90-$FF</c> intact).
    /// </summary>
    public byte ZeroPageEnd { get; init; } = 0x8F;

    /// <summary>
    /// Logical file name reported in diagnostics.
    /// </summary>
    public string SourceName { get; init; } = "main.c128";

    /// <summary>
    /// Predefined C128 memory/hardware constants are automatically available even without <c>#include &lt;c128.h&gt;</c>
    /// when true.
    /// </summary>
    public bool IncludeBuiltInC128Symbols { get; init; } = true;

    /// <summary>
    /// When true, emits a final <c>RTS</c> at the end of <c>main()</c> (default: true, returns cleanly to BASIC/caller).
    /// </summary>
    public bool MainReturnsWithRts { get; init; } = true;
}
