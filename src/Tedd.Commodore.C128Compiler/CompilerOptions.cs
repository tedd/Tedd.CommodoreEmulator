namespace Tedd.Commodore.C128Compiler;

/// <summary>
/// Target Commodore machine architecture.
/// </summary>
public enum TargetPlatform
{
    /// <summary>Commodore 128 (MOS 8502, 128K RAM, MMU 8722, VIC-IIe 2 MHz, VDC 8563, BASIC 7.0 at $1C01).</summary>
    C128,

    /// <summary>Commodore 64 (MOS 6510, 64K RAM, PLA at $0001, VIC-II, SID 6581, CIA1/2, BASIC 2.0 at $0801).</summary>
    C64
}

/// <summary>
/// Optimization trade-off profile controlling inlining, loop unrolling, and strength reduction aggressiveness.
/// </summary>
public enum OptimizationProfile
{
    /// <summary>Minimize code size (compact PRG/RAM footprint). Prefers subroutines over inlining and avoids code-expanding transforms.</summary>
    Compact,

    /// <summary>Balanced trade-off between code size and execution speed (default).</summary>
    Balanced,

    /// <summary>Maximize runtime speed on 1 MHz / 2 MHz 6502/6510/8502. Aggressive inlining, small constant-loop unrolling, and shift-add multiplication.</summary>
    Fast
}

/// <summary>
/// Configuration options for compiling C128C source code to Commodore 128 (MOS 8502) or Commodore 64 (MOS 6510) machine code.
/// </summary>
public sealed class CompilerOptions
{
    /// <summary>
    /// Target machine (<see cref="TargetPlatform.C128"/> or <see cref="TargetPlatform.C64"/>).
    /// </summary>
    public TargetPlatform Target { get; init; } = TargetPlatform.C128;

    /// <summary>
    /// Optimization profile (<see cref="OptimizationProfile.Compact"/>, <see cref="OptimizationProfile.Balanced"/>, or <see cref="OptimizationProfile.Fast"/>).
    /// </summary>
    public OptimizationProfile Profile { get; init; } = OptimizationProfile.Balanced;

    /// <summary>
    /// Base load address for the compiled program.
    /// When null, defaults to <c>$1C01</c> on C128 (BASIC 7.0) or <c>$0801</c> on C64 (BASIC 2.0) if <see cref="EmitBasicStub"/> is true,
    /// or <c>$1300</c> (C128) / <c>$0810</c> (C64) when raw binary mode is used.
    /// </summary>
    public ushort? BaseAddress { get; init; }

    /// <summary>
    /// Resolves the effective load address based on <see cref="BaseAddress"/>, <see cref="Target"/>, and <see cref="EmitBasicStub"/>.
    /// </summary>
    public ushort EffectiveBaseAddress => BaseAddress ?? (Target switch
    {
        TargetPlatform.C64 => EmitBasicStub ? (ushort)0x0801 : (ushort)0x1000,
        _ => EmitBasicStub ? (ushort)0x1C01 : (ushort)0x1300
    });

    /// <summary>
    /// When true, prepends a Commodore BASIC <c>10 SYS &lt;entry&gt;</c> upstart stub at <see cref="EffectiveBaseAddress"/>
    /// (<c>$1C01</c> on C128, <c>$0801</c> on C64) so the resulting PRG can be launched with <c>RUN</c>.
    /// </summary>
    public bool EmitBasicStub { get; init; } = true;

    /// <summary>
    /// Enables AST/IR optimizations (constant folding, constant propagation, constant-call evaluation,
    /// dead-branch/if folding, selective inlining, algebraic simplification, strength reduction, dead code &amp; dead function elimination).
    /// </summary>
    public bool EnableOptimizations { get; init; } = true;

    /// <summary>
    /// Enables 6502/6510/8502 peephole optimizations (redundant load/store elimination, tail-call optimization,
    /// redundant CMP #0 removal, jump simplification).
    /// </summary>
    public bool EnablePeepholeOptimizations { get; init; } = true;

    /// <summary>
    /// Automatically promotes hot local/global variables and pointers into safe zero-page slots.
    /// </summary>
    public bool EnableAutoZeroPage { get; init; } = true;

    /// <summary>
    /// Enables static analysis warnings (uninitialized variables, unused symbols, unreachable code,
    /// narrowing conversions, signed/unsigned mismatches, C64/C128 hardware/ROM checks, etc.).
    /// </summary>
    public bool EnableStaticAnalysis { get; init; } = true;

    /// <summary>
    /// Treats all static analysis warnings as compilation errors.
    /// </summary>
    public bool WarningsAsErrors { get; init; }

    /// <summary>
    /// First usable zero-page address for compiler temporaries and promoted variables.
    /// Default <c>$02</c> (<c>$00/$01</c> are 6510/8502 I/O port).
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
    /// Predefined C64/C128 memory/hardware constants are automatically available even without <c>#include</c> when true.
    /// </summary>
    public bool IncludeBuiltInC128Symbols { get; init; } = true;

    /// <summary>
    /// When true, emits a final <c>RTS</c> at the end of <c>main()</c> (default: true, returns cleanly to BASIC/caller).
    /// </summary>
    public bool MainReturnsWithRts { get; init; } = true;

    /// <summary>
    /// Pre-defined preprocessor macros (equivalent to <c>#define NAME VALUE</c> or CLI <c>-D NAME=VALUE</c>).
    /// </summary>
    public System.Collections.Generic.Dictionary<string, string> Defines { get; } = new(System.StringComparer.Ordinal);

    /// <summary>
    /// When true, virtual <c>on ...</c> IRQ handlers install into the RAM KERNAL vector (<c>$0314/$0315</c>) and exit with <c>RTI</c>;
    /// when false, they install directly into the hardware vector (<c>$FFFE/$FFFF</c>) for banked-out KERNAL setups.
    /// </summary>
    public bool UseRamIrqVector { get; init; } = true;
}
