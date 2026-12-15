namespace Tedd.Commodore.C128Compiler.Diagnostics;

/// <summary>
/// Represents a 1-based source location span for accurate error reporting and caret underlines.
/// </summary>
public readonly record struct SourceSpan(
    string FileName,
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn,
    int Offset = 0,
    int Length = 0)
{
    public static readonly SourceSpan Synthetic = new("<internal>", 0, 0, 0, 0, 0, 0);

    public bool IsSynthetic => StartLine <= 0;

    public static SourceSpan Combine(SourceSpan a, SourceSpan b)
    {
        if (a.IsSynthetic) return b;
        if (b.IsSynthetic) return a;
        int startLine = a.StartLine < b.StartLine || (a.StartLine == b.StartLine && a.StartColumn <= b.StartColumn)
            ? a.StartLine : b.StartLine;
        int startCol = a.StartLine < b.StartLine || (a.StartLine == b.StartLine && a.StartColumn <= b.StartColumn)
            ? a.StartColumn : b.StartColumn;
        int endLine = a.EndLine > b.EndLine || (a.EndLine == b.EndLine && a.EndColumn >= b.EndColumn)
            ? a.EndLine : b.EndLine;
        int endCol = a.EndLine > b.EndLine || (a.EndLine == b.EndLine && a.EndColumn >= b.EndColumn)
            ? a.EndColumn : b.EndColumn;
        int offset = a.Offset <= b.Offset ? a.Offset : b.Offset;
        int endOffset = (a.Offset + a.Length) >= (b.Offset + b.Length) ? (a.Offset + a.Length) : (b.Offset + b.Length);
        return new SourceSpan(a.FileName, startLine, startCol, endLine, endCol, offset, endOffset - offset);
    }

    public override string ToString() => IsSynthetic ? FileName : $"{FileName}({StartLine},{StartColumn})";
}
