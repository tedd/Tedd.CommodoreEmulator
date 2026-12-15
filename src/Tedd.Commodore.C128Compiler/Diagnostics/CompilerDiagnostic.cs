using System;
using System.Text;

namespace Tedd.Commodore.C128Compiler.Diagnostics;

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error
}

/// <summary>
/// A descriptive compiler diagnostic with error code, severity, exact source span, message, and optional actionable hint.
/// </summary>
public sealed class CompilerDiagnostic
{
    public string Code { get; }
    public DiagnosticSeverity Severity { get; }
    public string Message { get; }
    public SourceSpan Span { get; }
    public string? Hint { get; }

    public CompilerDiagnostic(string code, DiagnosticSeverity severity, string message, SourceSpan span, string? hint = null)
    {
        Code = code;
        Severity = severity;
        Message = message;
        Span = span;
        Hint = hint;
    }

    /// <summary>
    /// Formats this diagnostic in a Clang/Rust-inspired style with line numbers, source snippet, caret underline, and hint.
    /// </summary>
    public string Format(string? sourceText = null)
    {
        var sb = new StringBuilder();
        string sev = Severity switch
        {
            DiagnosticSeverity.Error => "error",
            DiagnosticSeverity.Warning => "warning",
            _ => "info"
        };

        if (Span.IsSynthetic)
            sb.Append($"{sev}[{Code}]: {Message}");
        else
            sb.Append($"{Span.FileName}({Span.StartLine},{Span.StartColumn}): {sev}[{Code}]: {Message}");

        if (!string.IsNullOrEmpty(sourceText) && !Span.IsSynthetic)
        {
            var lines = sourceText.Replace("\r\n", "\n").Split('\n');
            if (Span.StartLine >= 1 && Span.StartLine <= lines.Length)
            {
                string lineText = lines[Span.StartLine - 1];
                string lineNum = Span.StartLine.ToString();
                string pad = new string(' ', lineNum.Length);

                sb.AppendLine();
                sb.AppendLine($"{pad} |");
                sb.AppendLine($"{lineNum} | {lineText}");

                int col = Math.Max(1, Span.StartColumn);
                int caretLen;
                if (Span.EndLine == Span.StartLine && Span.EndColumn > Span.StartColumn)
                    caretLen = Span.EndColumn - Span.StartColumn;
                else
                    caretLen = Math.Max(1, Span.Length > 0 ? Math.Min(Span.Length, Math.Max(1, lineText.Length - col + 1)) : 1);

                sb.Append($"{pad} | {new string(' ', col - 1)}{new string('^', caretLen)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(Hint))
        {
            sb.AppendLine();
            sb.Append($"  help: {Hint}");
        }

        return sb.ToString();
    }

    public override string ToString() => Format();
}
