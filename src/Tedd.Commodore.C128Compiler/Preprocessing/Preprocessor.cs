using System;
using System.Collections.Generic;
using System.Text;
using Tedd.Commodore.C128Compiler.Diagnostics;

namespace Tedd.Commodore.C128Compiler.Preprocessing;

/// <summary>
/// Lightweight C-like preprocessor supporting <c>#define</c>, <c>#undef</c>, and built-in Commodore 64 / 128 headers:
/// <c>&lt;c128.h&gt;</c>, <c>&lt;c64.h&gt;</c>, <c>&lt;vic.h&gt;</c>, <c>&lt;sprites.h&gt;</c>, <c>&lt;screen.h&gt;</c>,
/// <c>&lt;charmap.h&gt;</c>, <c>&lt;sid.h&gt;</c>, <c>&lt;cia.h&gt;</c>, <c>&lt;joystick.h&gt;</c>, <c>&lt;keyboard.h&gt;</c>,
/// <c>&lt;mmu.h&gt;</c>, <c>&lt;vdc.h&gt;</c>, and <c>&lt;events.h&gt;</c>.
/// Preserves exact line numbers so diagnostics always point to the user's source line.
/// </summary>
internal sealed class Preprocessor
{
    private static readonly Dictionary<string, Dictionary<string, string>> BuiltInHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vic.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Sprite X/Y & MSB
            ["VIC_SPR0_X"] = "0xD000", ["VIC_SPR0_Y"] = "0xD001",
            ["VIC_SPR1_X"] = "0xD002", ["VIC_SPR1_Y"] = "0xD003",
            ["VIC_SPR2_X"] = "0xD004", ["VIC_SPR2_Y"] = "0xD005",
            ["VIC_SPR3_X"] = "0xD006", ["VIC_SPR3_Y"] = "0xD007",
            ["VIC_SPR4_X"] = "0xD008", ["VIC_SPR4_Y"] = "0xD009",
            ["VIC_SPR5_X"] = "0xD00A", ["VIC_SPR5_Y"] = "0xD00B",
            ["VIC_SPR6_X"] = "0xD00C", ["VIC_SPR6_Y"] = "0xD00D",
            ["VIC_SPR7_X"] = "0xD00E", ["VIC_SPR7_Y"] = "0xD00F",
            ["VIC_SPR_MSB_X"] = "0xD010",
            // Control & Raster
            ["VIC_CTRL1"] = "0xD011",
            ["VIC_RASTER"] = "0xD012",
            ["VIC_LP_X"] = "0xD013",
            ["VIC_LP_Y"] = "0xD014",
            ["VIC_SPRITE_EN"] = "0xD015",
            ["VIC_CTRL2"] = "0xD016",
            ["VIC_SPR_EXP_Y"] = "0xD017",
            ["VIC_MEM_PTR"] = "0xD018",
            ["VIC_IRQ_FLAG"] = "0xD019",
            ["VIC_IRQ_MASK"] = "0xD01A",
            ["VIC_SPR_PRI"] = "0xD01B",
            ["VIC_SPR_MC"] = "0xD01C",
            ["VIC_SPR_EXP_X"] = "0xD01D",
            ["VIC_SPR_COLL"] = "0xD01E",
            ["VIC_SPR_BG_COLL"] = "0xD01F",
            // Colors
            ["VIC_BORDER"] = "0xD020",
            ["VIC_BG"] = "0xD021",
            ["VIC_BG0"] = "0xD021",
            ["VIC_BG1"] = "0xD022",
            ["VIC_BG2"] = "0xD023",
            ["VIC_BG3"] = "0xD024",
            ["VIC_SPR_MC0"] = "0xD025",
            ["VIC_SPR_MC1"] = "0xD026",
            ["VIC_SPR0_COL"] = "0xD027",
            ["VIC_SPR1_COL"] = "0xD028",
            ["VIC_SPR2_COL"] = "0xD029",
            ["VIC_SPR3_COL"] = "0xD02A",
            ["VIC_SPR4_COL"] = "0xD02B",
            ["VIC_SPR5_COL"] = "0xD02C",
            ["VIC_SPR6_COL"] = "0xD02D",
            ["VIC_SPR7_COL"] = "0xD02E",
            // C128 VIC-IIe extensions
            ["VIC_KEY_EXT"] = "0xD02F",
            ["VIC_CLOCK"] = "0xD030",
            // Default screen & color memory
            ["SCREEN_RAM"] = "0x0400",
            ["SPRITE_PTRS"] = "0x07F8",
            ["COLOR_RAM"] = "0xD800",
            ["VIC_BANK0"] = "0x0000",
            ["VIC_BANK1"] = "0x4000",
            ["VIC_BANK2"] = "0x8000",
            ["VIC_BANK3"] = "0xC000",
            // Palette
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
        ["sprites.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SPRITE_PTR_OFFSET"] = "0x03F8",
            ["SPRITE_BLOCK_SIZE"] = "64",
            ["SPRITE_0"] = "0", ["SPRITE_1"] = "1", ["SPRITE_2"] = "2", ["SPRITE_3"] = "3",
            ["SPRITE_4"] = "4", ["SPRITE_5"] = "5", ["SPRITE_6"] = "6", ["SPRITE_7"] = "7",
        },
        ["screen.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SCREEN_WIDTH"] = "40",
            ["SCREEN_HEIGHT"] = "25",
            ["SCREEN_SIZE"] = "1000",
        },
        ["charmap.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CHAR_ROM_UPPER"] = "0x1000",
            ["CHAR_ROM_LOWER"] = "0x1800",
            ["CHAR_SLOT_UPPER"] = "2",
            ["CHAR_SLOT_LOWER"] = "3",
        },
        ["cia.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CIA1_PRA"] = "0xDC00",
            ["CIA1_PRB"] = "0xDC01",
            ["CIA1_DDRA"] = "0xDC02",
            ["CIA1_DDRB"] = "0xDC03",
            ["CIA1_TA_LO"] = "0xDC04",
            ["CIA1_TA_HI"] = "0xDC05",
            ["CIA1_TB_LO"] = "0xDC06",
            ["CIA1_TB_HI"] = "0xDC07",
            ["CIA1_ICR"] = "0xDC0D",
            ["CIA1_CRA"] = "0xDC0E",
            ["CIA1_CRB"] = "0xDC0F",
            ["CIA2_PRA"] = "0xDD00",
            ["CIA2_PRB"] = "0xDD01",
            ["CIA2_DDRA"] = "0xDD02",
            ["CIA2_DDRB"] = "0xDD03",
            ["CIA2_ICR"] = "0xDD0D",
            ["CIA2_CRA"] = "0xDD0E",
            ["CIA2_CRB"] = "0xDD0F",
        },
        ["joystick.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["JOY_PORT1"] = "1",
            ["JOY_PORT2"] = "2",
            ["JOY_UP"] = "0x01",
            ["JOY_DOWN"] = "0x02",
            ["JOY_LEFT"] = "0x04",
            ["JOY_RIGHT"] = "0x08",
            ["JOY_FIRE"] = "0x10",
        },
        ["keyboard.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["KEY_ROW_0"] = "0", ["KEY_ROW_1"] = "1", ["KEY_ROW_2"] = "2", ["KEY_ROW_3"] = "3",
            ["KEY_ROW_4"] = "4", ["KEY_ROW_5"] = "5", ["KEY_ROW_6"] = "6", ["KEY_ROW_7"] = "7",
            ["KEY_SPACE_ROW"] = "7", ["KEY_SPACE_COL"] = "4",
            ["KEY_RETURN_ROW"] = "0", ["KEY_RETURN_COL"] = "1",
            ["KEY_RUNSTOP_ROW"] = "7", ["KEY_RUNSTOP_COL"] = "7",
        },
        ["sid.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SID_BASE"] = "0xD400",
            ["SID_V1_FREQ_LO"] = "0xD400", ["SID_V1_FREQ_HI"] = "0xD401",
            ["SID_V1_PW_LO"] = "0xD402",   ["SID_V1_PW_HI"] = "0xD403",
            ["SID_V1_CTRL"] = "0xD404",    ["SID_V1_AD"] = "0xD405", ["SID_V1_SR"] = "0xD406",
            ["SID_V2_FREQ_LO"] = "0xD407", ["SID_V2_FREQ_HI"] = "0xD408",
            ["SID_V2_PW_LO"] = "0xD409",   ["SID_V2_PW_HI"] = "0xD40A",
            ["SID_V2_CTRL"] = "0xD40B",    ["SID_V2_AD"] = "0xD40C", ["SID_V2_SR"] = "0xD40D",
            ["SID_V3_FREQ_LO"] = "0xD40E", ["SID_V3_FREQ_HI"] = "0xD40F",
            ["SID_V3_PW_LO"] = "0xD410",   ["SID_V3_PW_HI"] = "0xD411",
            ["SID_V3_CTRL"] = "0xD412",    ["SID_V3_AD"] = "0xD413", ["SID_V3_SR"] = "0xD414",
            ["SID_FC_LO"] = "0xD415",      ["SID_FC_HI"] = "0xD416",
            ["SID_RES_FILT"] = "0xD417",   ["SID_VOLUME"] = "0xD418",
            ["SID_POTX"] = "0xD419",       ["SID_POTY"] = "0xD41A",
            ["SID_OSC3"] = "0xD41B",       ["SID_ENV3"] = "0xD41C",
            // Waveforms & control bits
            ["SID_GATE"] = "0x01",
            ["SID_SYNC"] = "0x02",
            ["SID_RING"] = "0x04",
            ["SID_TEST"] = "0x08",
            ["SID_WAVE_TRI"] = "0x10",
            ["SID_WAVE_SAW"] = "0x20",
            ["SID_WAVE_PULSE"] = "0x40",
            ["SID_WAVE_NOISE"] = "0x80",
            // Filter modes
            ["SID_FILT_LP"] = "0x10",
            ["SID_FILT_BP"] = "0x20",
            ["SID_FILT_HP"] = "0x40",
            ["SID_V3_OFF"] = "0x80",
            // PAL SID note frequencies (octave 4)
            ["NOTE_C4"] = "4457", ["NOTE_D4"] = "5003", ["NOTE_E4"] = "5616",
            ["NOTE_F4"] = "5950", ["NOTE_G4"] = "6678", ["NOTE_A4"] = "7496", ["NOTE_B4"] = "8414",
            ["NOTE_C5"] = "8914",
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
        ["c64_pla.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CPU_PORT_DDR"] = "0x0000",
            ["CPU_PORT_DATA"] = "0x0001",
            ["C64_BANK_ALL_RAM"] = "0x30",
            ["C64_BANK_CHAR_ROM"] = "0x31",
            ["C64_BANK_RAM_IO"] = "0x35",
            ["C64_BANK_KERNAL_IO"] = "0x36",
            ["C64_BANK_DEFAULT"] = "0x37",
        },
        ["events.h"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["IRQ_VEC_LO"] = "0x0314",
            ["IRQ_VEC_HI"] = "0x0315",
            ["NMI_VEC_LO"] = "0x0318",
            ["NMI_VEC_HI"] = "0x0319",
            ["HW_IRQ_VEC"] = "0xFFFE",
            ["HW_NMI_VEC"] = "0xFFFA",
        }
    };

    public string Process(string source, CompilerOptions options, DiagnosticBag diagnostics)
    {
        var defines = new Dictionary<string, string>(StringComparer.Ordinal);

        // Target platform compile-time defines so user code can branch on TARGET_C64 / TARGET_C128 (folded away at compile time!)
        defines["TARGET_C64"] = options.Target == TargetPlatform.C64 ? "1" : "0";
        defines["TARGET_C128"] = options.Target == TargetPlatform.C128 ? "1" : "0";

        if (options.IncludeBuiltInC128Symbols)
            AddAllTargetDefines(defines, options.Target);

        foreach (var kv in options.Defines)
            defines[kv.Key] = kv.Value;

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
                HandleDirective(trimmed, defines, options.Target, span, diagnostics);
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

    private static void HandleDirective(string trimmed, Dictionary<string, string> defines, TargetPlatform target, SourceSpan span, DiagnosticBag diagnostics)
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
                    AddAllTargetDefines(defines, TargetPlatform.C128);
                }
                else if (string.Equals(header, "c64.h", StringComparison.OrdinalIgnoreCase))
                {
                    AddAllTargetDefines(defines, TargetPlatform.C64);
                }
                else if (BuiltInHeaders.TryGetValue(header, out var defs))
                {
                    foreach (var kv in defs)
                        defines[kv.Key] = kv.Value;
                }
                else
                {
                    diagnostics.Error("C128E002", $"Unknown header '{header}'.", span,
                        "Built-in headers: <c128.h>, <c64.h>, <vic.h>, <sprites.h>, <screen.h>, <charmap.h>, <sid.h>, <cia.h>, <joystick.h>, <keyboard.h>, <mmu.h>, <vdc.h>, <events.h>.");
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

    private static void AddAllTargetDefines(Dictionary<string, string> defines, TargetPlatform target)
    {
        string[] common = { "vic.h", "sprites.h", "screen.h", "charmap.h", "cia.h", "joystick.h", "keyboard.h", "sid.h", "c64_pla.h", "events.h" };
        foreach (var h in common)
            foreach (var kv in BuiltInHeaders[h])
                defines[kv.Key] = kv.Value;

        if (target == TargetPlatform.C128)
        {
            foreach (var h in new[] { "mmu.h", "vdc.h" })
                foreach (var kv in BuiltInHeaders[h])
                    defines[kv.Key] = kv.Value;
        }
    }

    private static string StripLineComment(string text)
    {
        int idx = text.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? text.Substring(0, idx) : text;
    }

    private static string ExpandLine(string line, Dictionary<string, string> defines)
    {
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
