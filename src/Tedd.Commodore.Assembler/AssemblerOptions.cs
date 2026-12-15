using System;
using System.Collections.Generic;

namespace Tedd.Commodore.Assembler;

/// <summary>
/// Configuration options for <see cref="CommodoreAssembler"/>.
/// </summary>
public sealed class AssemblerOptions
{
    /// <summary>Target Commodore machine (defaults to <see cref="TargetMachine.C64"/>).</summary>
    public TargetMachine Target { get; set; } = TargetMachine.C64;

    /// <summary>
    /// Default origin address when the source does not specify <c>* = ...</c> or <c>.org</c>.
    /// When null, defaults to <c>$0801</c> for C64, <c>$1C01</c> for C128, or <c>$1000</c> for Generic6502.
    /// </summary>
    public ushort? DefaultOrigin { get; set; }

    /// <summary>Logical file name of the root source (used in diagnostics and relative includes).</summary>
    public string SourceName { get; set; } = "<input>";

    /// <summary>Directories searched for <c>.include</c>, <c>.incbin</c>, and <c>.payload</c> files.</summary>
    public List<string> IncludePaths { get; } = new();

    /// <summary>Pre-defined compile-time constants (like CLI <c>-D NAME=VALUE</c>).</summary>
    public Dictionary<string, long> Defines { get; } = new(StringComparer.Ordinal);

    /// <summary>Pre-defined compile-time string constants.</summary>
    public Dictionary<string, string> StringDefines { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Named binary payloads injected programmatically from .NET code.
    /// Accessible in assembly via <c>.emit Name</c>, <c>sizeof(Name)</c>, <c>Name[i]</c>, etc.
    /// </summary>
    public Dictionary<string, byte[]> ExternalPayloads { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether undocumented/illegal NMOS 6502 opcodes are permitted (default true).</summary>
    public bool AllowIllegalOpcodes { get; set; } = true;

    /// <summary>Default text encoding for <c>.text</c> / <c>.byte</c> string literals (default ASCII).</summary>
    public TextEncoding DefaultEncoding { get; set; } = TextEncoding.Ascii;

    /// <summary>File resolver used for <c>.include</c> and <c>.incbin</c>. Defaults to <see cref="FileSystemResolver.Instance"/>.</summary>
    public IFileResolver FileResolver { get; set; } = FileSystemResolver.Instance;

    /// <summary>Maximum number of convergence passes before reporting unresolved/oscillating layout (default 12).</summary>
    public int MaxPasses { get; set; } = 12;

    /// <summary>Maximum macro/include nesting depth to guard against infinite recursion (default 64).</summary>
    public int MaxNestingDepth { get; set; } = 64;

    /// <summary>Maximum iterations allowed in a single <c>.for</c>/<c>.while</c>/<c>.rept</c> loop (default 100000).</summary>
    public int MaxLoopIterations { get; set; } = 100_000;

    /// <summary>Returns the effective default origin address for the configured <see cref="Target"/>.</summary>
    public ushort ResolveDefaultOrigin() => DefaultOrigin ?? Target switch
    {
        TargetMachine.C64 => 0x0801,
        TargetMachine.C128 => 0x1C01,
        _ => 0x1000,
    };
}
