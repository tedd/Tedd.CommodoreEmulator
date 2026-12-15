using System;
using System.Collections.Generic;

namespace Tedd.Commodore.Assembler;

/// <summary>MOS 6502 / 6510 / 8502 addressing modes.</summary>
public enum AddressingMode
{
    Implied,
    Accumulator,
    Immediate,
    ZeroPage,
    ZeroPageX,
    ZeroPageY,
    Absolute,
    AbsoluteX,
    AbsoluteY,
    Indirect,
    IndirectX,
    IndirectY,
    Relative,
}

/// <summary>Metadata for one 6502/6510/8502 opcode.</summary>
public readonly record struct OpcodeInfo(byte Opcode, string Mnemonic, AddressingMode Mode, int Length, bool IsIllegal);

/// <summary>
/// Complete NMOS 6502 / 6510 / 8502 opcode table (all 256 opcodes, documented and undocumented, plus aliases).
/// </summary>
public static class OpcodeTable
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["XAA"] = "ANE",
        ["AXS"] = "SBX",
        ["AAX"] = "SAX",
        ["AHX"] = "SHA",
        ["AXA"] = "SHA",
        ["SXA"] = "SHX",
        ["SYA"] = "SHY",
        ["SAY"] = "SHY",
        ["SHS"] = "TAS",
        ["LAR"] = "LAS",
        ["LAE"] = "LAS",
        ["KIL"] = "JAM",
        ["HLT"] = "JAM",
        ["CIM"] = "JAM",
        ["ISB"] = "ISC",
        ["INS"] = "ISC",
        ["DCM"] = "DCP",
        ["LSE"] = "SRE",
        ["ASO"] = "SLO",
        ["LXA"] = "LAX",
        ["OAL"] = "LAX",
        ["ATX"] = "LAX",
        ["AAC"] = "ANC",
        ["ASR"] = "ALR",
        ["DOP"] = "NOP",
        ["TOP"] = "NOP",
        ["SKB"] = "NOP",
        ["SKW"] = "NOP",
        ["IGN"] = "NOP",
        ["NOOP"] = "NOP",
        ["SBC2"] = "USBC",
    };

    private static readonly OpcodeInfo[] ByByte = BuildByByte();
    private static readonly Dictionary<(string Mnemonic, AddressingMode Mode), OpcodeInfo> Lookup = BuildLookup();
    private static readonly HashSet<string> Mnemonics = BuildMnemonicSet();

    /// <summary>All 256 NMOS 6502/6510/8502 opcode entries indexed by opcode byte ($00-$FF).</summary>
    public static IReadOnlyList<OpcodeInfo> AllOpcodes => ByByte;

    /// <summary>Canonical upper-case mnemonics (including explicit illegal variants) known to the assembler.</summary>
    public static IReadOnlyCollection<string> AllMnemonics => Mnemonics;

    /// <summary>Returns metadata for a single opcode byte.</summary>
    public static OpcodeInfo GetByByte(byte opcode) => ByByte[opcode];

    /// <summary>Returns all opcode bytes (documented and undocumented duplicates) matching a mnemonic and addressing mode.</summary>
    public static IReadOnlyList<OpcodeInfo> GetVariants(string mnemonic, AddressingMode mode)
    {
        string norm = Normalize(mnemonic);
        var list = new List<OpcodeInfo>();
        for (int i = 0; i < 256; i++)
        {
            var info = ByByte[i];
            if (info.Mode == mode && info.Mnemonic.Equals(norm, StringComparison.Ordinal))
                list.Add(info);
        }
        return list;
    }

    /// <summary>Normalizes aliases and upper-cases a mnemonic.</summary>
    public static string Normalize(string mnemonic)
    {
        if (mnemonic is null) throw new ArgumentNullException(nameof(mnemonic));
        return Aliases.TryGetValue(mnemonic, out var canonical) ? canonical : mnemonic.ToUpperInvariant();
    }

    /// <summary>Returns true if <paramref name="mnemonic"/> (or alias) is a valid 6502 instruction.</summary>
    public static bool IsMnemonic(string mnemonic) => !string.IsNullOrEmpty(mnemonic) && Mnemonics.Contains(Normalize(mnemonic));

    /// <summary>Looks up the canonical opcode for a mnemonic and addressing mode.</summary>
    public static bool TryGet(string mnemonic, AddressingMode mode, out OpcodeInfo info)
        => Lookup.TryGetValue((Normalize(mnemonic), mode), out info);

    /// <summary>Returns true if the mnemonic supports the given addressing mode.</summary>
    public static bool HasMode(string mnemonic, AddressingMode mode)
        => Lookup.ContainsKey((Normalize(mnemonic), mode));

    /// <summary>Returns the instruction byte length for an addressing mode.</summary>
    public static int ModeLength(AddressingMode mode) => mode switch
    {
        AddressingMode.Implied or AddressingMode.Accumulator => 1,
        AddressingMode.Immediate or AddressingMode.ZeroPage or AddressingMode.ZeroPageX or AddressingMode.ZeroPageY
            or AddressingMode.IndirectX or AddressingMode.IndirectY or AddressingMode.Relative => 2,
        AddressingMode.Absolute or AddressingMode.AbsoluteX or AddressingMode.AbsoluteY or AddressingMode.Indirect => 3,
        _ => 1,
    };

    private static OpcodeInfo[] BuildByByte()
    {
        var t = new OpcodeInfo[256];
        void Set(byte op, string m, AddressingMode mode, bool illegal = false)
            => t[op] = new OpcodeInfo(op, m, mode, ModeLength(mode), illegal);

        // Row 0x00
        Set(0x00, "BRK", AddressingMode.Implied);
        Set(0x01, "ORA", AddressingMode.IndirectX);
        Set(0x02, "JAM", AddressingMode.Implied, true);
        Set(0x03, "SLO", AddressingMode.IndirectX, true);
        Set(0x04, "NOP", AddressingMode.ZeroPage, true);
        Set(0x05, "ORA", AddressingMode.ZeroPage);
        Set(0x06, "ASL", AddressingMode.ZeroPage);
        Set(0x07, "SLO", AddressingMode.ZeroPage, true);
        Set(0x08, "PHP", AddressingMode.Implied);
        Set(0x09, "ORA", AddressingMode.Immediate);
        Set(0x0A, "ASL", AddressingMode.Accumulator);
        Set(0x0B, "ANC", AddressingMode.Immediate, true);
        Set(0x0C, "NOP", AddressingMode.Absolute, true);
        Set(0x0D, "ORA", AddressingMode.Absolute);
        Set(0x0E, "ASL", AddressingMode.Absolute);
        Set(0x0F, "SLO", AddressingMode.Absolute, true);

        // Row 0x10
        Set(0x10, "BPL", AddressingMode.Relative);
        Set(0x11, "ORA", AddressingMode.IndirectY);
        Set(0x12, "JAM", AddressingMode.Implied, true);
        Set(0x13, "SLO", AddressingMode.IndirectY, true);
        Set(0x14, "NOP", AddressingMode.ZeroPageX, true);
        Set(0x15, "ORA", AddressingMode.ZeroPageX);
        Set(0x16, "ASL", AddressingMode.ZeroPageX);
        Set(0x17, "SLO", AddressingMode.ZeroPageX, true);
        Set(0x18, "CLC", AddressingMode.Implied);
        Set(0x19, "ORA", AddressingMode.AbsoluteY);
        Set(0x1A, "NOP", AddressingMode.Implied, true);
        Set(0x1B, "SLO", AddressingMode.AbsoluteY, true);
        Set(0x1C, "NOP", AddressingMode.AbsoluteX, true);
        Set(0x1D, "ORA", AddressingMode.AbsoluteX);
        Set(0x1E, "ASL", AddressingMode.AbsoluteX);
        Set(0x1F, "SLO", AddressingMode.AbsoluteX, true);

        // Row 0x20
        Set(0x20, "JSR", AddressingMode.Absolute);
        Set(0x21, "AND", AddressingMode.IndirectX);
        Set(0x22, "JAM", AddressingMode.Implied, true);
        Set(0x23, "RLA", AddressingMode.IndirectX, true);
        Set(0x24, "BIT", AddressingMode.ZeroPage);
        Set(0x25, "AND", AddressingMode.ZeroPage);
        Set(0x26, "ROL", AddressingMode.ZeroPage);
        Set(0x27, "RLA", AddressingMode.ZeroPage, true);
        Set(0x28, "PLP", AddressingMode.Implied);
        Set(0x29, "AND", AddressingMode.Immediate);
        Set(0x2A, "ROL", AddressingMode.Accumulator);
        Set(0x2B, "ANC", AddressingMode.Immediate, true);
        Set(0x2C, "BIT", AddressingMode.Absolute);
        Set(0x2D, "AND", AddressingMode.Absolute);
        Set(0x2E, "ROL", AddressingMode.Absolute);
        Set(0x2F, "RLA", AddressingMode.Absolute, true);

        // Row 0x30
        Set(0x30, "BMI", AddressingMode.Relative);
        Set(0x31, "AND", AddressingMode.IndirectY);
        Set(0x32, "JAM", AddressingMode.Implied, true);
        Set(0x33, "RLA", AddressingMode.IndirectY, true);
        Set(0x34, "NOP", AddressingMode.ZeroPageX, true);
        Set(0x35, "AND", AddressingMode.ZeroPageX);
        Set(0x36, "ROL", AddressingMode.ZeroPageX);
        Set(0x37, "RLA", AddressingMode.ZeroPageX, true);
        Set(0x38, "SEC", AddressingMode.Implied);
        Set(0x39, "AND", AddressingMode.AbsoluteY);
        Set(0x3A, "NOP", AddressingMode.Implied, true);
        Set(0x3B, "RLA", AddressingMode.AbsoluteY, true);
        Set(0x3C, "NOP", AddressingMode.AbsoluteX, true);
        Set(0x3D, "AND", AddressingMode.AbsoluteX);
        Set(0x3E, "ROL", AddressingMode.AbsoluteX);
        Set(0x3F, "RLA", AddressingMode.AbsoluteX, true);

        // Row 0x40
        Set(0x40, "RTI", AddressingMode.Implied);
        Set(0x41, "EOR", AddressingMode.IndirectX);
        Set(0x42, "JAM", AddressingMode.Implied, true);
        Set(0x43, "SRE", AddressingMode.IndirectX, true);
        Set(0x44, "NOP", AddressingMode.ZeroPage, true);
        Set(0x45, "EOR", AddressingMode.ZeroPage);
        Set(0x46, "LSR", AddressingMode.ZeroPage);
        Set(0x47, "SRE", AddressingMode.ZeroPage, true);
        Set(0x48, "PHA", AddressingMode.Implied);
        Set(0x49, "EOR", AddressingMode.Immediate);
        Set(0x4A, "LSR", AddressingMode.Accumulator);
        Set(0x4B, "ALR", AddressingMode.Immediate, true);
        Set(0x4C, "JMP", AddressingMode.Absolute);
        Set(0x4D, "EOR", AddressingMode.Absolute);
        Set(0x4E, "LSR", AddressingMode.Absolute);
        Set(0x4F, "SRE", AddressingMode.Absolute, true);

        // Row 0x50
        Set(0x50, "BVC", AddressingMode.Relative);
        Set(0x51, "EOR", AddressingMode.IndirectY);
        Set(0x52, "JAM", AddressingMode.Implied, true);
        Set(0x53, "SRE", AddressingMode.IndirectY, true);
        Set(0x54, "NOP", AddressingMode.ZeroPageX, true);
        Set(0x55, "EOR", AddressingMode.ZeroPageX);
        Set(0x56, "LSR", AddressingMode.ZeroPageX);
        Set(0x57, "SRE", AddressingMode.ZeroPageX, true);
        Set(0x58, "CLI", AddressingMode.Implied);
        Set(0x59, "EOR", AddressingMode.AbsoluteY);
        Set(0x5A, "NOP", AddressingMode.Implied, true);
        Set(0x5B, "SRE", AddressingMode.AbsoluteY, true);
        Set(0x5C, "NOP", AddressingMode.AbsoluteX, true);
        Set(0x5D, "EOR", AddressingMode.AbsoluteX);
        Set(0x5E, "LSR", AddressingMode.AbsoluteX);
        Set(0x5F, "SRE", AddressingMode.AbsoluteX, true);

        // Row 0x60
        Set(0x60, "RTS", AddressingMode.Implied);
        Set(0x61, "ADC", AddressingMode.IndirectX);
        Set(0x62, "JAM", AddressingMode.Implied, true);
        Set(0x63, "RRA", AddressingMode.IndirectX, true);
        Set(0x64, "NOP", AddressingMode.ZeroPage, true);
        Set(0x65, "ADC", AddressingMode.ZeroPage);
        Set(0x66, "ROR", AddressingMode.ZeroPage);
        Set(0x67, "RRA", AddressingMode.ZeroPage, true);
        Set(0x68, "PLA", AddressingMode.Implied);
        Set(0x69, "ADC", AddressingMode.Immediate);
        Set(0x6A, "ROR", AddressingMode.Accumulator);
        Set(0x6B, "ARR", AddressingMode.Immediate, true);
        Set(0x6C, "JMP", AddressingMode.Indirect);
        Set(0x6D, "ADC", AddressingMode.Absolute);
        Set(0x6E, "ROR", AddressingMode.Absolute);
        Set(0x6F, "RRA", AddressingMode.Absolute, true);

        // Row 0x70
        Set(0x70, "BVS", AddressingMode.Relative);
        Set(0x71, "ADC", AddressingMode.IndirectY);
        Set(0x72, "JAM", AddressingMode.Implied, true);
        Set(0x73, "RRA", AddressingMode.IndirectY, true);
        Set(0x74, "NOP", AddressingMode.ZeroPageX, true);
        Set(0x75, "ADC", AddressingMode.ZeroPageX);
        Set(0x76, "ROR", AddressingMode.ZeroPageX);
        Set(0x77, "RRA", AddressingMode.ZeroPageX, true);
        Set(0x78, "SEI", AddressingMode.Implied);
        Set(0x79, "ADC", AddressingMode.AbsoluteY);
        Set(0x7A, "NOP", AddressingMode.Implied, true);
        Set(0x7B, "RRA", AddressingMode.AbsoluteY, true);
        Set(0x7C, "NOP", AddressingMode.AbsoluteX, true);
        Set(0x7D, "ADC", AddressingMode.AbsoluteX);
        Set(0x7E, "ROR", AddressingMode.AbsoluteX);
        Set(0x7F, "RRA", AddressingMode.AbsoluteX, true);

        // Row 0x80
        Set(0x80, "NOP", AddressingMode.Immediate, true);
        Set(0x81, "STA", AddressingMode.IndirectX);
        Set(0x82, "NOP", AddressingMode.Immediate, true);
        Set(0x83, "SAX", AddressingMode.IndirectX, true);
        Set(0x84, "STY", AddressingMode.ZeroPage);
        Set(0x85, "STA", AddressingMode.ZeroPage);
        Set(0x86, "STX", AddressingMode.ZeroPage);
        Set(0x87, "SAX", AddressingMode.ZeroPage, true);
        Set(0x88, "DEY", AddressingMode.Implied);
        Set(0x89, "NOP", AddressingMode.Immediate, true);
        Set(0x8A, "TXA", AddressingMode.Implied);
        Set(0x8B, "ANE", AddressingMode.Immediate, true);
        Set(0x8C, "STY", AddressingMode.Absolute);
        Set(0x8D, "STA", AddressingMode.Absolute);
        Set(0x8E, "STX", AddressingMode.Absolute);
        Set(0x8F, "SAX", AddressingMode.Absolute, true);

        // Row 0x90
        Set(0x90, "BCC", AddressingMode.Relative);
        Set(0x91, "STA", AddressingMode.IndirectY);
        Set(0x92, "JAM", AddressingMode.Implied, true);
        Set(0x93, "SHA", AddressingMode.IndirectY, true);
        Set(0x94, "STY", AddressingMode.ZeroPageX);
        Set(0x95, "STA", AddressingMode.ZeroPageX);
        Set(0x96, "STX", AddressingMode.ZeroPageY);
        Set(0x97, "SAX", AddressingMode.ZeroPageY, true);
        Set(0x98, "TYA", AddressingMode.Implied);
        Set(0x99, "STA", AddressingMode.AbsoluteY);
        Set(0x9A, "TXS", AddressingMode.Implied);
        Set(0x9B, "TAS", AddressingMode.AbsoluteY, true);
        Set(0x9C, "SHY", AddressingMode.AbsoluteX, true);
        Set(0x9D, "STA", AddressingMode.AbsoluteX);
        Set(0x9E, "SHX", AddressingMode.AbsoluteY, true);
        Set(0x9F, "SHA", AddressingMode.AbsoluteY, true);

        // Row 0xA0
        Set(0xA0, "LDY", AddressingMode.Immediate);
        Set(0xA1, "LDA", AddressingMode.IndirectX);
        Set(0xA2, "LDX", AddressingMode.Immediate);
        Set(0xA3, "LAX", AddressingMode.IndirectX, true);
        Set(0xA4, "LDY", AddressingMode.ZeroPage);
        Set(0xA5, "LDA", AddressingMode.ZeroPage);
        Set(0xA6, "LDX", AddressingMode.ZeroPage);
        Set(0xA7, "LAX", AddressingMode.ZeroPage, true);
        Set(0xA8, "TAY", AddressingMode.Implied);
        Set(0xA9, "LDA", AddressingMode.Immediate);
        Set(0xAA, "TAX", AddressingMode.Implied);
        Set(0xAB, "LAX", AddressingMode.Immediate, true);
        Set(0xAC, "LDY", AddressingMode.Absolute);
        Set(0xAD, "LDA", AddressingMode.Absolute);
        Set(0xAE, "LDX", AddressingMode.Absolute);
        Set(0xAF, "LAX", AddressingMode.Absolute, true);

        // Row 0xB0
        Set(0xB0, "BCS", AddressingMode.Relative);
        Set(0xB1, "LDA", AddressingMode.IndirectY);
        Set(0xB2, "JAM", AddressingMode.Implied, true);
        Set(0xB3, "LAX", AddressingMode.IndirectY, true);
        Set(0xB4, "LDY", AddressingMode.ZeroPageX);
        Set(0xB5, "LDA", AddressingMode.ZeroPageX);
        Set(0xB6, "LDX", AddressingMode.ZeroPageY);
        Set(0xB7, "LAX", AddressingMode.ZeroPageY, true);
        Set(0xB8, "CLV", AddressingMode.Implied);
        Set(0xB9, "LDA", AddressingMode.AbsoluteY);
        Set(0xBA, "TSX", AddressingMode.Implied);
        Set(0xBB, "LAS", AddressingMode.AbsoluteY, true);
        Set(0xBC, "LDY", AddressingMode.AbsoluteX);
        Set(0xBD, "LDA", AddressingMode.AbsoluteX);
        Set(0xBE, "LDX", AddressingMode.AbsoluteY);
        Set(0xBF, "LAX", AddressingMode.AbsoluteY, true);

        // Row 0xC0
        Set(0xC0, "CPY", AddressingMode.Immediate);
        Set(0xC1, "CMP", AddressingMode.IndirectX);
        Set(0xC2, "NOP", AddressingMode.Immediate, true);
        Set(0xC3, "DCP", AddressingMode.IndirectX, true);
        Set(0xC4, "CPY", AddressingMode.ZeroPage);
        Set(0xC5, "CMP", AddressingMode.ZeroPage);
        Set(0xC6, "DEC", AddressingMode.ZeroPage);
        Set(0xC7, "DCP", AddressingMode.ZeroPage, true);
        Set(0xC8, "INY", AddressingMode.Implied);
        Set(0xC9, "CMP", AddressingMode.Immediate);
        Set(0xCA, "DEX", AddressingMode.Implied);
        Set(0xCB, "SBX", AddressingMode.Immediate, true);
        Set(0xCC, "CPY", AddressingMode.Absolute);
        Set(0xCD, "CMP", AddressingMode.Absolute);
        Set(0xCE, "DEC", AddressingMode.Absolute);
        Set(0xCF, "DCP", AddressingMode.Absolute, true);

        // Row 0xD0
        Set(0xD0, "BNE", AddressingMode.Relative);
        Set(0xD1, "CMP", AddressingMode.IndirectY);
        Set(0xD2, "JAM", AddressingMode.Implied, true);
        Set(0xD3, "DCP", AddressingMode.IndirectY, true);
        Set(0xD4, "NOP", AddressingMode.ZeroPageX, true);
        Set(0xD5, "CMP", AddressingMode.ZeroPageX);
        Set(0xD6, "DEC", AddressingMode.ZeroPageX);
        Set(0xD7, "DCP", AddressingMode.ZeroPageX, true);
        Set(0xD8, "CLD", AddressingMode.Implied);
        Set(0xD9, "CMP", AddressingMode.AbsoluteY);
        Set(0xDA, "NOP", AddressingMode.Implied, true);
        Set(0xDB, "DCP", AddressingMode.AbsoluteY, true);
        Set(0xDC, "NOP", AddressingMode.AbsoluteX, true);
        Set(0xDD, "CMP", AddressingMode.AbsoluteX);
        Set(0xDE, "DEC", AddressingMode.AbsoluteX);
        Set(0xDF, "DCP", AddressingMode.AbsoluteX, true);

        // Row 0xE0
        Set(0xE0, "CPX", AddressingMode.Immediate);
        Set(0xE1, "SBC", AddressingMode.IndirectX);
        Set(0xE2, "NOP", AddressingMode.Immediate, true);
        Set(0xE3, "ISC", AddressingMode.IndirectX, true);
        Set(0xE4, "CPX", AddressingMode.ZeroPage);
        Set(0xE5, "SBC", AddressingMode.ZeroPage);
        Set(0xE6, "INC", AddressingMode.ZeroPage);
        Set(0xE7, "ISC", AddressingMode.ZeroPage, true);
        Set(0xE8, "INX", AddressingMode.Implied);
        Set(0xE9, "SBC", AddressingMode.Immediate);
        Set(0xEA, "NOP", AddressingMode.Implied);
        Set(0xEB, "SBC", AddressingMode.Immediate, true);
        Set(0xEC, "CPX", AddressingMode.Absolute);
        Set(0xED, "SBC", AddressingMode.Absolute);
        Set(0xEE, "INC", AddressingMode.Absolute);
        Set(0xEF, "ISC", AddressingMode.Absolute, true);

        // Row 0xF0
        Set(0xF0, "BEQ", AddressingMode.Relative);
        Set(0xF1, "SBC", AddressingMode.IndirectY);
        Set(0xF2, "JAM", AddressingMode.Implied, true);
        Set(0xF3, "ISC", AddressingMode.IndirectY, true);
        Set(0xF4, "NOP", AddressingMode.ZeroPageX, true);
        Set(0xF5, "SBC", AddressingMode.ZeroPageX);
        Set(0xF6, "INC", AddressingMode.ZeroPageX);
        Set(0xF7, "ISC", AddressingMode.ZeroPageX, true);
        Set(0xF8, "SED", AddressingMode.Implied);
        Set(0xF9, "SBC", AddressingMode.AbsoluteY);
        Set(0xFA, "NOP", AddressingMode.Implied, true);
        Set(0xFB, "ISC", AddressingMode.AbsoluteY, true);
        Set(0xFC, "NOP", AddressingMode.AbsoluteX, true);
        Set(0xFD, "SBC", AddressingMode.AbsoluteX);
        Set(0xFE, "INC", AddressingMode.AbsoluteX);
        Set(0xFF, "ISC", AddressingMode.AbsoluteX, true);

        return t;
    }

    private static Dictionary<(string, AddressingMode), OpcodeInfo> BuildLookup()
    {
        var table = new Dictionary<(string, AddressingMode), OpcodeInfo>();
        for (int i = 0; i < 256; i++)
        {
            var info = ByByte[i];
            var key = (info.Mnemonic, info.Mode);
            if (!table.TryGetValue(key, out var existing))
                table[key] = info;
            else if (existing.IsIllegal && !info.IsIllegal)
                table[key] = info;
        }

        // Explicit mnemonics for every duplicate undocumented opcode so all 256 opcodes are individually addressable
        table[("USBC", AddressingMode.Immediate)] = ByByte[0xEB];
        table[("ANC2", AddressingMode.Immediate)] = ByByte[0x2B];

        foreach (byte op in new byte[]
        {
            // Illegal NOP variants (Implied, Immediate, ZP, ZP,X, Abs, Abs,X)
            0x1A, 0x3A, 0x5A, 0x7A, 0xDA, 0xFA,
            0x80, 0x82, 0x89, 0xC2, 0xE2,
            0x04, 0x44, 0x64,
            0x14, 0x34, 0x54, 0x74, 0xD4, 0xF4,
            0x0C,
            0x1C, 0x3C, 0x5C, 0x7C, 0xDC, 0xFC,
        })
        {
            var info = ByByte[op];
            table[($"NOP{op:X2}", info.Mode)] = info;
        }

        foreach (byte op in new byte[]
        {
            // All 12 JAM/KIL/HLT variants
            0x02, 0x12, 0x22, 0x32, 0x42, 0x52, 0x62, 0x72, 0x92, 0xB2, 0xD2, 0xF2,
        })
        {
            var info = ByByte[op];
            table[($"JAM{op:X2}", info.Mode)] = info;
        }

        return table;
    }

    private static HashSet<string> BuildMnemonicSet()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in Lookup.Keys)
            set.Add(key.Mnemonic);
        return set;
    }
}
