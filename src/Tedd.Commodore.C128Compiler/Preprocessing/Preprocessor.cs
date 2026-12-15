using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Tedd.Commodore.C128Compiler.Diagnostics;

namespace Tedd.Commodore.C128Compiler.Preprocessing;

/// <summary>
/// Lightweight C-like preprocessor supporting <c>#define</c> object-like macros and built-in C128 headers
/// (<c>&lt;c128.h&gt;</c>, <c>&lt;vic.h&gt;</c>, <c>&lt;vdc.h&gt;</c>, <c>&lt;sid.h&gt;</c>, <c>&lt;mmu.h&gt;</c>).
/// Preserves original line numbers so diagnostics always point to the user's exact source line.
/// </summary>
internal sealed class Preprocessor
{
    private static readonly Dictionary<string, Dictionary<string, string>> BuiltInHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vic.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VIC_CTRL1"] = "0xD011",
            ["VIC_RASTER"] = "0xD012",
            ["VIC_SPRITE_EN"] = "0xD015",
            ["VIC_CTRL2"] = "0xD016",
            ["VIC_MEM_PTR"] = "0xD018",
            ["VIC_IRQ_FLAG"] = "0xD019",
            ["VIC_IRQ_MASK"] = "0xD01A",
            ["VIC_BORDER"] = "0xD020",
            ["VIC_BG"] = "0xD021",
            ["VIC_BG0"] = "0xD021",
            ["VIC_BG1"] = "0xD022",
            ["VIC_BG2"] = "0xD023",
            ["VIC_BG3"] = "0xD024",
            ["VIC_KEY_EXT"] = "0xD02F",
            ["VIC_CLOCK"] = "0xD030",
            ["SCREEN_RAM"] = "0x0400",
            ["COLOR_RAM"] = "0xD800",
            ["COLOR_BLACK"] = "0",
            ["COLOR_WHITE"] = "1",
            ["COLOR_RED"] = "2",
            ["COLOR_CYAN"] = "3",
            ["COLOR_PURPLE"] = "4",
            ["COLOR_GREEN"] = "5",
            ["COLOR_BLUE"] = "6",
            ["COLOR_YELLOW"] = "7",
            ["COLOR_ORANGE"] = "8",
            ["COLOR_BROWN"] = "9",
            ["COLOR_LIGHT_RED"] = "10",
            ["COLOR_DARK_GRAY"] = "11",
            ["COLOR_GRAY"] = "12",
            ["COLOR_LIGHT_GREEN"] = "13",
            ["COLOR_LIGHT_BLUE"] = "14",
            ["COLOR_LIGHT_GRAY"] = "15",
        },
        ["mmu.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MMU_CR"] = "0xFF00",
            ["MMU_PCRA"] = "0xFF01",
            ["MMU_PCRB"] = "0xFF02",
            ["MMU_PCRC"] = "0xFF03",
            ["MMU_PCRD"] = "0xFF04",
            ["MMU_D500"] = "0xD500",
            ["MMU_MCR"] = "0xD505",
            ["MMU_RCR"] = "0xD506",
            ["MMU_P0L"] = "0xD507",
            ["MMU_P0H"] = "0xD508",
            ["MMU_P1L"] = "0xD509",
            ["MMU_P1H"] = "0xD50A",
            ["MMU_VERSION"] = "0xD50B",
            ["MMU_BANK15"] = "0x00",
            ["MMU_BANK0_RAM"] = "0x3F",
            ["MMU_BANK0_IO"] = "0x3E",
            ["MMU_BANK1_RAM"] = "0x7F",
            ["MMU_BANK1_IO"] = "0x7E",
        },
        ["vdc.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VDC_ADDR"] = "0xD600",
            ["VDC_STATUS"] = "0xD600",
            ["VDC_DATA"] = "0xD601",
        },
        ["sid.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SID_BASE"] = "0xD400",
            ["SID_V1_FREQ_LO"] = "0xD400",
            ["SID_V1_FREQ_HI"] = "0xD401",
            ["SID_V1_CTRL"] = "0xD404",
            ["SID_V1_AD"] = "0xD405",
            ["SID_V1_SR"] = "0xD406",
            ["SID_VOLUME"] = "0xD418",
        }
    };

    private static readonly Regex IdentifierRegex = new(@"\b[A-Za-z_][A-Za-z0-9_]*\b", RegexOptions.Compiled);

    public string Process(string source, CompilerOptions options, DiagnosticBag diagnostics)
    {
        var defines = new Dictionary<string, string>(StringComparer.Ordinal);

        if (options.IncludeBuiltInC128Symbols)
            AddAllC128Defines(defines);

        string normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var output = new StringBuilder(normalized.Length);

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.TrimStart();

            if (trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                int lineNo = i + 1;
                var span = new SourceSpan(options.SourceName, lineNo, 1, lineNo, line.Length + 1);
                HandleDirective(trimmed, defines, span, diagnostics);
                // Preserve exact line count for diagnostics
                output.Append('\n');
                continue;
            }

            if (defines.Count > 0)
                line = ExpandLine(line, defines);

            output.Append(line);
            if (i < lines.Length - 1)
                output.Append('\n');
        }

        return output.ToString();
    }

    private static void HandleDirective(string trimmed, Dictionary<string, string> defines, SourceSpan span, DiagnosticBag diagnostics)
    {
        string body = trimmed.Substring(1).Trim();
        if (body.StartsWith("define", StringComparison.Ordinal) && (body.Length == 6 || char.IsWhiteSpace(body[6])))
        {
            string rest = body.Substring(6).Trim();
            int sep = -1;
            for (int i = 0; i < rest.Length; i++)
            {
                if (char.IsWhiteSpace(rest[i])) { sep = i; break; }
            }
            if (sep < 0)
            {
                if (rest.Length == 0)
                    diagnostics.Error("C128E001", "Expected macro name after '#define'.", span);
                else
                    defines[rest] = "1";
                return;
            }
            string name = rest.Substring(0, sep);
            string value = StripLineComment(rest.Substring(sep + 1)).Trim();
            defines[name] = value;
        }
        else if (body.StartsWith("include", StringComparison.Ordinal) && (body.Length == 7 || char.IsWhiteSpace(body[7])))
        {
            string rest = body.Substring(7).Trim();
            if ((rest.StartsWith("<", StringComparison.Ordinal) && rest.EndsWith(">", StringComparison.Ordinal)) ||
                (rest.StartsWith("\"", StringComparison.Ordinal) && rest.EndsWith("\"", StringComparison.Ordinal)))
            {
                string header = rest.Substring(1, rest.Length - 2).Trim();
                if (string.Equals(header, "c128.h", StringComparison.OrdinalIgnoreCase))
                {
                    AddAllC128Defines(defines);
                }
                else if (BuiltInHeaders.TryGetValue(header, out var defs))
                {
                    foreach (var kv in defs)
                        defines[kv.Key] = kv.Value;
                }
                else
                {
                    diagnostics.Error("C128E002", $"Unknown header '{header}'.", span,
                        "Built-in headers are <c128.h>, <vic.h>, <mmu.h>, <vdc.h>, and <sid.h>.");
                }
            }
            else
            {
                diagnostics.Error("C128E003", "Malformed '#include' directive. Expected <header.h>.", span);
            }
        }
        else if (body.StartsWith("undef", StringComparison.Ordinal) && (body.Length == 5 || char.IsWhiteSpace(body[5])))
        {
            string name = body.Substring(5).Trim();
            defines.Remove(name);
        }
        else
        {
            diagnostics.Error("C128E004", $"Unsupported preprocessor directive '#{body.Split(' ')[0]}'.", span,
                "Supported directives are #define, #undef, and #include.");
        }
    }

    private static void AddAllC128Defines(Dictionary<string, string> defines)
    {
        foreach (var header in BuiltInHeaders.Values)
            foreach (var kv in header)
                defines[kv.Key] = kv.Value;
    }

    private static string StripLineComment(string text)
    {
        int idx = text.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? text.Substring(0, idx) : text;
    }

    private static string ExpandLine(string line, Dictionary<string, string> defines)
    {
        // Do not expand inside string literals, char literals, or line comments
        var sb = new StringBuilder(line.Length);
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '/')
            {
                sb.Append(line, i, line.Length - i);
                break;
            }
            if (c == '"' || c == '\'')
            {
                char quote = c;
                sb.Append(c);
                i++;
                while (i < line.Length)
                {
                    char sc = line[i++];
                    sb.Append(sc);
                    if (sc == '\\' && i < line.Length)
                        sb.Append(line[i++]);
                    else if (sc == quote)
                        break;
                }
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_'))
                    i++;
                string ident = line.Substring(start, i - start);
                if (defines.TryGetValue(ident, out var replacement))
                    sb.Append(replacement);
                else
                    sb.Append(ident);
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }
}
