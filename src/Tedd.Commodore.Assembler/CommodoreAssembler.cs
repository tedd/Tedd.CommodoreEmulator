using System;
using System.IO;

namespace Tedd.Commodore.Assembler;

/// <summary>
/// Entry point for the Commodore 64 and Commodore 128 multi-pass assembler compiler.
/// </summary>
public static class CommodoreAssembler
{
    /// <summary>Assembles source text using optional <paramref name="options"/>.</summary>
    /// <exception cref="AssemblerException">Thrown when assembly fails with syntax, symbol, or range errors.</exception>
    public static AssemblerResult Assemble(string source, AssemblerOptions? options = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        options ??= new AssemblerOptions();
        return new AssemblerEngine(source, options).Run();
    }

    /// <summary>Assembles a source file from disk.</summary>
    public static AssemblerResult AssembleFile(string filePath, AssemblerOptions? options = null)
    {
        if (filePath is null) throw new ArgumentNullException(nameof(filePath));
        string fullPath = Path.GetFullPath(filePath);
        string source = File.ReadAllText(fullPath);
        options ??= new AssemblerOptions();
        options.SourceName = fullPath;
        return new AssemblerEngine(source, options).Run();
    }
}
