using System;
using System.Collections.Generic;
using System.Linq;

namespace Tedd.Commodore.Assembler;

/// <summary>Severity of an assembler diagnostic.</summary>
public enum DiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>A source-located diagnostic message emitted during assembly.</summary>
public readonly record struct AssemblerDiagnostic(
    DiagnosticSeverity Severity,
    string File,
    int Line,
    int Column,
    string Message)
{
    public override string ToString()
    {
        var prefix = Severity switch
        {
            DiagnosticSeverity.Warning => "warning",
            DiagnosticSeverity.Error => "error",
            _ => "info",
        };
        if (Line > 0 && Column > 0)
            return $"{File}({Line},{Column}): {prefix}: {Message}";
        if (Line > 0)
            return $"{File}({Line}): {prefix}: {Message}";
        return $"{File}: {prefix}: {Message}";
    }
}

/// <summary>
/// Exception thrown by <see cref="CommodoreAssembler"/> when assembly fails with one or more errors.
/// </summary>
public sealed class AssemblerException : Exception
{
    /// <summary>Source file where the primary error occurred.</summary>
    public string File { get; }

    /// <summary>1-based line number of the primary error (0 if not tied to a line).</summary>
    public int Line { get; }

    /// <summary>1-based column number of the primary error (0 if unknown).</summary>
    public int Column { get; }

    /// <summary>The error message without file/line prefix.</summary>
    public string Detail { get; }

    /// <summary>All diagnostics collected during assembly.</summary>
    public IReadOnlyList<AssemblerDiagnostic> Diagnostics { get; }

    public AssemblerException(string file, int line, int column, string detail)
        : this(new[] { new AssemblerDiagnostic(DiagnosticSeverity.Error, file, line, column, detail) })
    {
    }

    public AssemblerException(IReadOnlyList<AssemblerDiagnostic> diagnostics)
        : base(FormatMessage(diagnostics))
    {
        Diagnostics = diagnostics;
        var primary = diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        File = primary.File ?? "<input>";
        Line = primary.Line;
        Column = primary.Column;
        Detail = primary.Message ?? "Assembly failed.";
    }

    private static string FormatMessage(IReadOnlyList<AssemblerDiagnostic> diagnostics)
    {
        if (diagnostics.Count == 0)
            return "Assembly failed.";
        var primary = diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (primary.Message is null)
            primary = diagnostics[0];
        return primary.ToString();
    }
}
