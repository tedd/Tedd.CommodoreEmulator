using System;
using System.Collections.Generic;
using System.Linq;

namespace Tedd.Commodore.C128Compiler.Diagnostics;

public sealed class DiagnosticBag
{
    private readonly List<CompilerDiagnostic> _items = new();

    public IReadOnlyList<CompilerDiagnostic> Items => _items;
    public bool HasErrors => _items.Any(d => d.Severity == DiagnosticSeverity.Error);
    public int ErrorCount => _items.Count(d => d.Severity == DiagnosticSeverity.Error);
    public int WarningCount => _items.Count(d => d.Severity == DiagnosticSeverity.Warning);

    public void Error(string code, string message, SourceSpan span, string? hint = null)
        => _items.Add(new CompilerDiagnostic(code, DiagnosticSeverity.Error, message, span, hint));

    public void Warning(string code, string message, SourceSpan span, string? hint = null)
        => _items.Add(new CompilerDiagnostic(code, DiagnosticSeverity.Warning, message, span, hint));

    public void Info(string code, string message, SourceSpan span, string? hint = null)
        => _items.Add(new CompilerDiagnostic(code, DiagnosticSeverity.Info, message, span, hint));

    public void PromoteWarningsToErrors()
    {
        for (int i = 0; i < _items.Count; i++)
        {
            var d = _items[i];
            if (d.Severity == DiagnosticSeverity.Warning)
                _items[i] = new CompilerDiagnostic(d.Code, DiagnosticSeverity.Error, d.Message, d.Span, d.Hint);
        }
    }

    /// <summary>
    /// Finds the closest identifier name within a small edit distance for "Did you mean '...'?" suggestions.
    /// </summary>
    public static string? FindClosestMatch(string target, IEnumerable<string> candidates)
    {
        if (string.IsNullOrEmpty(target)) return null;
        string? best = null;
        int bestDist = int.MaxValue;
        int maxAllowed = target.Length <= 3 ? 1 : (target.Length <= 6 ? 2 : 3);

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrEmpty(candidate) || candidate == target) continue;
            int dist = LevenshteinDistance(target, candidate);
            if (dist <= maxAllowed && dist < bestDist)
            {
                bestDist = dist;
                best = candidate;
            }
        }
        return best;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        int n = a.Length, m = b.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }
}
