using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Tedd.Commodore.Assembler;
using Tedd.Commodore.C128Compiler.Diagnostics;
using Tedd.Commodore.C128Compiler.Semantics;

namespace Tedd.Commodore.C128Compiler.CodeGen;

/// <summary>
/// Two-pass MOS 6502 / 8502 assembler and C128 PRG emitter with automatic long-branch relaxation
/// and optional Commodore 128 BASIC 7.0 <c>10 SYS ...</c> upstart stub.
/// </summary>
internal sealed class MachineCodeEmitter
{
    private static readonly Dictionary<(AsmOp, AsmMode), byte> Opcodes = new()
    {
        [(AsmOp.ADC, AsmMode.Immediate)] = 0x69, [(AsmOp.ADC, AsmMode.ZeroPage)] = 0x65, [(AsmOp.ADC, AsmMode.ZeroPageX)] = 0x75,
        [(AsmOp.ADC, AsmMode.Absolute)] = 0x6D, [(AsmOp.ADC, AsmMode.AbsoluteX)] = 0x7D, [(AsmOp.ADC, AsmMode.AbsoluteY)] = 0x79,
        [(AsmOp.ADC, AsmMode.IndirectX)] = 0x61, [(AsmOp.ADC, AsmMode.IndirectY)] = 0x71,

        [(AsmOp.AND, AsmMode.Immediate)] = 0x29, [(AsmOp.AND, AsmMode.ZeroPage)] = 0x25, [(AsmOp.AND, AsmMode.ZeroPageX)] = 0x35,
        [(AsmOp.AND, AsmMode.Absolute)] = 0x2D, [(AsmOp.AND, AsmMode.AbsoluteX)] = 0x3D, [(AsmOp.AND, AsmMode.AbsoluteY)] = 0x39,
        [(AsmOp.AND, AsmMode.IndirectX)] = 0x21, [(AsmOp.AND, AsmMode.IndirectY)] = 0x31,

        [(AsmOp.ASL, AsmMode.Accumulator)] = 0x0A, [(AsmOp.ASL, AsmMode.ZeroPage)] = 0x06, [(AsmOp.ASL, AsmMode.ZeroPageX)] = 0x16,
        [(AsmOp.ASL, AsmMode.Absolute)] = 0x0E, [(AsmOp.ASL, AsmMode.AbsoluteX)] = 0x1E,

        [(AsmOp.BCC, AsmMode.Relative)] = 0x90, [(AsmOp.BCS, AsmMode.Relative)] = 0xB0, [(AsmOp.BEQ, AsmMode.Relative)] = 0xF0,
        [(AsmOp.BMI, AsmMode.Relative)] = 0x30, [(AsmOp.BNE, AsmMode.Relative)] = 0xD0, [(AsmOp.BPL, AsmMode.Relative)] = 0x10,
        [(AsmOp.BVC, AsmMode.Relative)] = 0x50, [(AsmOp.BVS, AsmMode.Relative)] = 0x70,

        [(AsmOp.BIT, AsmMode.ZeroPage)] = 0x24, [(AsmOp.BIT, AsmMode.Absolute)] = 0x2C,
        [(AsmOp.BRK, AsmMode.Implied)] = 0x00,

        [(AsmOp.CLC, AsmMode.Implied)] = 0x18, [(AsmOp.CLD, AsmMode.Implied)] = 0xD8,
        [(AsmOp.CLI, AsmMode.Implied)] = 0x58, [(AsmOp.CLV, AsmMode.Implied)] = 0xB8,

        [(AsmOp.CMP, AsmMode.Immediate)] = 0xC9, [(AsmOp.CMP, AsmMode.ZeroPage)] = 0xC5, [(AsmOp.CMP, AsmMode.ZeroPageX)] = 0xD5,
        [(AsmOp.CMP, AsmMode.Absolute)] = 0xCD, [(AsmOp.CMP, AsmMode.AbsoluteX)] = 0xDD, [(AsmOp.CMP, AsmMode.AbsoluteY)] = 0xD9,
        [(AsmOp.CMP, AsmMode.IndirectX)] = 0xC1, [(AsmOp.CMP, AsmMode.IndirectY)] = 0xD1,

        [(AsmOp.CPX, AsmMode.Immediate)] = 0xE0, [(AsmOp.CPX, AsmMode.ZeroPage)] = 0xE4, [(AsmOp.CPX, AsmMode.Absolute)] = 0xEC,
        [(AsmOp.CPY, AsmMode.Immediate)] = 0xC0, [(AsmOp.CPY, AsmMode.ZeroPage)] = 0xC4, [(AsmOp.CPY, AsmMode.Absolute)] = 0xCC,

        [(AsmOp.DEC, AsmMode.ZeroPage)] = 0xC6, [(AsmOp.DEC, AsmMode.ZeroPageX)] = 0xD6,
        [(AsmOp.DEC, AsmMode.Absolute)] = 0xCE, [(AsmOp.DEC, AsmMode.AbsoluteX)] = 0xDE,
        [(AsmOp.DEX, AsmMode.Implied)] = 0xCA, [(AsmOp.DEY, AsmMode.Implied)] = 0x88,

        [(AsmOp.EOR, AsmMode.Immediate)] = 0x49, [(AsmOp.EOR, AsmMode.ZeroPage)] = 0x45, [(AsmOp.EOR, AsmMode.ZeroPageX)] = 0x55,
        [(AsmOp.EOR, AsmMode.Absolute)] = 0x4D, [(AsmOp.EOR, AsmMode.AbsoluteX)] = 0x5D, [(AsmOp.EOR, AsmMode.AbsoluteY)] = 0x59,
        [(AsmOp.EOR, AsmMode.IndirectX)] = 0x41, [(AsmOp.EOR, AsmMode.IndirectY)] = 0x51,

        [(AsmOp.INC, AsmMode.ZeroPage)] = 0xE6, [(AsmOp.INC, AsmMode.ZeroPageX)] = 0xF6,
        [(AsmOp.INC, AsmMode.Absolute)] = 0xEE, [(AsmOp.INC, AsmMode.AbsoluteX)] = 0xFE,
        [(AsmOp.INX, AsmMode.Implied)] = 0xE8, [(AsmOp.INY, AsmMode.Implied)] = 0xC8,

        [(AsmOp.JMP, AsmMode.Absolute)] = 0x4C, [(AsmOp.JMP, AsmMode.Indirect)] = 0x6C,
        [(AsmOp.JSR, AsmMode.Absolute)] = 0x20,

        [(AsmOp.LDA, AsmMode.Immediate)] = 0xA9, [(AsmOp.LDA, AsmMode.ZeroPage)] = 0xA5, [(AsmOp.LDA, AsmMode.ZeroPageX)] = 0xB5,
        [(AsmOp.LDA, AsmMode.Absolute)] = 0xAD, [(AsmOp.LDA, AsmMode.AbsoluteX)] = 0xBD, [(AsmOp.LDA, AsmMode.AbsoluteY)] = 0xB9,
        [(AsmOp.LDA, AsmMode.IndirectX)] = 0xA1, [(AsmOp.LDA, AsmMode.IndirectY)] = 0xB1,

        [(AsmOp.LDX, AsmMode.Immediate)] = 0xA2, [(AsmOp.LDX, AsmMode.ZeroPage)] = 0xA6, [(AsmOp.LDX, AsmMode.ZeroPageY)] = 0xB6,
        [(AsmOp.LDX, AsmMode.Absolute)] = 0xAE, [(AsmOp.LDX, AsmMode.AbsoluteY)] = 0xBE,

        [(AsmOp.LDY, AsmMode.Immediate)] = 0xA0, [(AsmOp.LDY, AsmMode.ZeroPage)] = 0xA4, [(AsmOp.LDY, AsmMode.ZeroPageX)] = 0xB4,
        [(AsmOp.LDY, AsmMode.Absolute)] = 0xAC, [(AsmOp.LDY, AsmMode.AbsoluteX)] = 0xBC,

        [(AsmOp.LSR, AsmMode.Accumulator)] = 0x4A, [(AsmOp.LSR, AsmMode.ZeroPage)] = 0x46, [(AsmOp.LSR, AsmMode.ZeroPageX)] = 0x56,
        [(AsmOp.LSR, AsmMode.Absolute)] = 0x4E, [(AsmOp.LSR, AsmMode.AbsoluteX)] = 0x5E,

        [(AsmOp.NOP, AsmMode.Implied)] = 0xEA,

        [(AsmOp.ORA, AsmMode.Immediate)] = 0x09, [(AsmOp.ORA, AsmMode.ZeroPage)] = 0x05, [(AsmOp.ORA, AsmMode.ZeroPageX)] = 0x15,
        [(AsmOp.ORA, AsmMode.Absolute)] = 0x0D, [(AsmOp.ORA, AsmMode.AbsoluteX)] = 0x1D, [(AsmOp.ORA, AsmMode.AbsoluteY)] = 0x19,
        [(AsmOp.ORA, AsmMode.IndirectX)] = 0x01, [(AsmOp.ORA, AsmMode.IndirectY)] = 0x11,

        [(AsmOp.PHA, AsmMode.Implied)] = 0x48, [(AsmOp.PHP, AsmMode.Implied)] = 0x08,
        [(AsmOp.PLA, AsmMode.Implied)] = 0x68, [(AsmOp.PLP, AsmMode.Implied)] = 0x28,

        [(AsmOp.ROL, AsmMode.Accumulator)] = 0x2A, [(AsmOp.ROL, AsmMode.ZeroPage)] = 0x26, [(AsmOp.ROL, AsmMode.ZeroPageX)] = 0x36,
        [(AsmOp.ROL, AsmMode.Absolute)] = 0x2E, [(AsmOp.ROL, AsmMode.AbsoluteX)] = 0x3E,

        [(AsmOp.ROR, AsmMode.Accumulator)] = 0x6A, [(AsmOp.ROR, AsmMode.ZeroPage)] = 0x66, [(AsmOp.ROR, AsmMode.ZeroPageX)] = 0x76,
        [(AsmOp.ROR, AsmMode.Absolute)] = 0x6E, [(AsmOp.ROR, AsmMode.AbsoluteX)] = 0x7E,

        [(AsmOp.RTI, AsmMode.Implied)] = 0x40, [(AsmOp.RTS, AsmMode.Implied)] = 0x60,

        [(AsmOp.SBC, AsmMode.Immediate)] = 0xE9, [(AsmOp.SBC, AsmMode.ZeroPage)] = 0xE5, [(AsmOp.SBC, AsmMode.ZeroPageX)] = 0xF5,
        [(AsmOp.SBC, AsmMode.Absolute)] = 0xED, [(AsmOp.SBC, AsmMode.AbsoluteX)] = 0xFD, [(AsmOp.SBC, AsmMode.AbsoluteY)] = 0xF9,
        [(AsmOp.SBC, AsmMode.IndirectX)] = 0xE1, [(AsmOp.SBC, AsmMode.IndirectY)] = 0xF1,

        [(AsmOp.SEC, AsmMode.Implied)] = 0x38, [(AsmOp.SED, AsmMode.Implied)] = 0xF8, [(AsmOp.SEI, AsmMode.Implied)] = 0x78,

        [(AsmOp.STA, AsmMode.ZeroPage)] = 0x85, [(AsmOp.STA, AsmMode.ZeroPageX)] = 0x95,
        [(AsmOp.STA, AsmMode.Absolute)] = 0x8D, [(AsmOp.STA, AsmMode.AbsoluteX)] = 0x9D, [(AsmOp.STA, AsmMode.AbsoluteY)] = 0x99,
        [(AsmOp.STA, AsmMode.IndirectX)] = 0x81, [(AsmOp.STA, AsmMode.IndirectY)] = 0x91,

        [(AsmOp.STX, AsmMode.ZeroPage)] = 0x86, [(AsmOp.STX, AsmMode.ZeroPageY)] = 0x96, [(AsmOp.STX, AsmMode.Absolute)] = 0x8E,
        [(AsmOp.STY, AsmMode.ZeroPage)] = 0x84, [(AsmOp.STY, AsmMode.ZeroPageX)] = 0x94, [(AsmOp.STY, AsmMode.Absolute)] = 0x8C,

        [(AsmOp.TAX, AsmMode.Implied)] = 0xAA, [(AsmOp.TAY, AsmMode.Implied)] = 0xA8,
        [(AsmOp.TSX, AsmMode.Implied)] = 0xBA, [(AsmOp.TXA, AsmMode.Implied)] = 0x8A,
        [(AsmOp.TXS, AsmMode.Implied)] = 0x9A, [(AsmOp.TYA, AsmMode.Implied)] = 0x98,
    };

    private readonly SemanticModel _model;
    private readonly CompilerOptions _options;
    private readonly DiagnosticBag _diagnostics;
    private readonly OptimizationStats _stats;

    public MachineCodeEmitter(SemanticModel model, CompilerOptions options, DiagnosticBag diagnostics, OptimizationStats stats)
    {
        _model = model;
        _options = options;
        _diagnostics = diagnostics;
        _stats = stats;
    }

    public (byte[] MachineCode, byte[] PrgBytes, ushort LoadAddress, ushort EntryPoint, string Listing, Dictionary<string, ushort> Symbols)
        Emit(List<AsmItem> items)
    {
        ushort loadAddress = _options.EffectiveBaseAddress;
        byte[] basicStub = Array.Empty<byte>();
        ushort codeStart = loadAddress;

        if (_options.EmitBasicStub)
        {
            basicStub = BuildBasicStub(loadAddress, out codeStart);
        }

        // Iteratively assign label addresses, assemble inline `asm` blocks via Tedd.Commodore.Assembler,
        // and relax any out-of-range relative branches until layout converges.
        var labels = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var inlineExportedLabels = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var blockOwnSymbols = new Dictionary<AsmInlineBlock, HashSet<string>>();
        bool hasInlineAsm = false;
        foreach (var it in items)
            if (it is AsmInlineBlock) { hasInlineAsm = true; break; }

        bool layoutChanged;
        int pass = 0;
        const int maxPasses = 32;
        do
        {
            layoutChanged = false;
            var prevLabels = new Dictionary<string, ushort>(labels, StringComparer.Ordinal);
            labels.Clear();
            foreach (var kv in inlineExportedLabels)
                labels[kv.Key] = kv.Value;

            int pc = codeStart;
            foreach (var item in items)
            {
                if (item is AsmLabel l)
                {
                    labels[l.Name] = (ushort)pc;
                }
                else if (item is AsmInstr ins)
                {
                    pc += InstructionSize(ins.Mode);
                }
                else if (item is AsmBytes b)
                {
                    pc += b.Data.Length;
                }
                else if (item is AsmInlineBlock blk)
                {
                    int oldLen = blk.AssembledBytes.Length;
                    bool isFirstPass = pass == 0;
                    blockOwnSymbols.TryGetValue(blk, out var ownSyms);
                    if (TryAssembleInlineBlock(blk, (ushort)pc, prevLabels, ownSyms, reportErrors: false, out var asmResult))
                    {
                        blk.AssembledBytes = asmResult.Bytes;
                        blk.AssembledListing = asmResult.ToListing();

                        // Track symbols defined in this block's own source (Line > 0) so we never feed them back into its own Defines
                        if (ownSyms is null)
                        {
                            ownSyms = new HashSet<string>(StringComparer.Ordinal);
                            blockOwnSymbols[blk] = ownSyms;
                        }
                        foreach (var symInfo in asmResult.SymbolDetails)
                        {
                            if (symInfo.Line > 0)
                                ownSyms.Add(symInfo.Name);
                        }

                        if (blk.ExportLabels)
                        {
                            foreach (var symInfo in asmResult.SymbolDetails)
                            {
                                if (symInfo.Line > 0 && symInfo.IsLabel && !blk.VisibleSymbols.ContainsKey(symInfo.Name) && !_model.Functions.ContainsKey(symInfo.Name))
                                    inlineExportedLabels[symInfo.Name] = (ushort)(symInfo.Value & 0xFFFF);
                            }
                        }
                        if (blk.AssembledBytes.Length != oldLen || isFirstPass)
                            layoutChanged = true;
                    }
                    pc += blk.AssembledBytes.Length;
                }
            }

            // Check if any label moved
            if (!layoutChanged && prevLabels.Count != labels.Count)
                layoutChanged = true;
            else if (!layoutChanged)
            {
                foreach (var kv in labels)
                {
                    if (!prevLabels.TryGetValue(kv.Key, out ushort oldAddr) || oldAddr != kv.Value)
                    {
                        layoutChanged = true;
                        break;
                    }
                }
            }

            // Check relative branch distances & relax out-of-range branches
            pc = codeStart;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is AsmBytes b) { pc += b.Data.Length; continue; }
                if (items[i] is AsmInlineBlock blk) { pc += blk.AssembledBytes.Length; continue; }
                if (items[i] is not AsmInstr ins) continue;
                int size = InstructionSize(ins.Mode);
                if (ins.Mode == AsmMode.Relative && ins.Label is not null && labels.TryGetValue(ins.Label, out ushort target))
                {
                    int rel = target - (pc + 2);
                    if (rel < -128 || rel > 127)
                    {
                        string skipLbl = $"__br_{pass}_{i}";
                        var invOp = InvertBranch(ins.Op);
                        items[i] = new AsmInstr(invOp, AsmMode.Relative, label: skipLbl, comment: "long-branch relaxation");
                        items.Insert(i + 1, new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: ins.Label));
                        items.Insert(i + 2, new AsmLabel(skipLbl));
                        _stats.LongBranchesRelaxed++;
                        layoutChanged = true;
                        break;
                    }
                }
                pc += size;
            }
            pass++;
        } while (layoutChanged && pass < maxPasses);

        // Final verification pass for inline asm blocks (now with converged labels & full error reporting)
        if (hasInlineAsm)
        {
            int pc = codeStart;
            foreach (var item in items)
            {
                if (item is AsmInstr ins) pc += InstructionSize(ins.Mode);
                else if (item is AsmBytes b) pc += b.Data.Length;
                else if (item is AsmInlineBlock blk)
                {
                    blockOwnSymbols.TryGetValue(blk, out var ownSyms);
                    if (TryAssembleInlineBlock(blk, (ushort)pc, labels, ownSyms, reportErrors: true, out var asmResult))
                    {
                        blk.AssembledBytes = asmResult.Bytes;
                        blk.AssembledListing = asmResult.ToListing();
                        foreach (var d in asmResult.Diagnostics)
                        {
                            if (d.Severity == Assembler.DiagnosticSeverity.Warning)
                                _diagnostics.Warning("C128W405", $"Inline assembler warning: {d.Message}", blk.Span);
                        }
                    }
                    pc += blk.AssembledBytes.Length;
                }
            }
        }

        // Final encoding pass + assembly listing
        var code = new List<byte>();
        var listing = new StringBuilder();
        string cpuName = _options.Target == TargetPlatform.C64 ? "Commodore 64 (MOS 6510)" : "Commodore 128 (MOS 8502)";
        string basicVer = _options.Target == TargetPlatform.C64 ? "BASIC 2.0" : "BASIC 7.0";
        listing.AppendLine($"; {cpuName} assembly generated by Tedd.Commodore.C128Compiler ({_options.Profile} profile)");
        listing.AppendLine($"; Load address: ${loadAddress:X4}, Entry point: ${codeStart:X4}");
        if (basicStub.Length > 0)
            listing.AppendLine($"; {basicVer} upstart stub: 10 SYS {codeStart} ({basicStub.Length} bytes at ${loadAddress:X4})");
        listing.AppendLine();

        int curPc = codeStart;
        foreach (var item in items)
        {
            switch (item)
            {
                case AsmComment c:
                    listing.AppendLine($"; {c.Text}");
                    break;

                case AsmLabel l:
                    listing.AppendLine($"{l.Name}: ; ${curPc:X4}");
                    break;

                case AsmBytes b:
                    code.AddRange(b.Data);
                    listing.Append($"    .byte ");
                    for (int i = 0; i < Math.Min(b.Data.Length, 16); i++)
                    {
                        if (i > 0) listing.Append(", ");
                        listing.Append($"${b.Data[i]:X2}");
                    }
                    if (b.Data.Length > 16) listing.Append($", ... ({b.Data.Length} bytes total)");
                    if (!string.IsNullOrEmpty(b.Comment)) listing.Append($" ; {b.Comment}");
                    listing.AppendLine();
                    curPc += b.Data.Length;
                    break;

                case AsmInlineBlock blk:
                    code.AddRange(blk.AssembledBytes);
                    listing.AppendLine($"; --- inline asm (${curPc:X4}, {blk.AssembledBytes.Length} bytes) ---");
                    if (!string.IsNullOrWhiteSpace(blk.AssembledListing))
                    {
                        foreach (var line in blk.AssembledListing.Replace("\r\n", "\n").Split('\n'))
                            if (line.Length > 0) listing.AppendLine("  " + line);
                    }
                    curPc += blk.AssembledBytes.Length;
                    break;

                case AsmInstr ins:
                    if (!Opcodes.TryGetValue((ins.Op, ins.Mode), out byte opcode))
                    {
                        _diagnostics.Error("C128E402", $"Unsupported 6502 instruction/addressing mode: {ins.Op} ({ins.Mode}).", SourceSpan.Synthetic);
                        break;
                    }
                    code.Add(opcode);
                    int size = InstructionSize(ins.Mode);
                    int resolvedVal = ins.Operand;
                    if (ins.Label is not null)
                    {
                        if (!labels.TryGetValue(ins.Label, out ushort addr))
                        {
                            _diagnostics.Error("C128E403", $"Unresolved internal label '{ins.Label}'.", SourceSpan.Synthetic);
                            addr = 0;
                        }
                        int fullAddr = (addr + ins.LabelOffset) & 0xFFFF;
                        resolvedVal = ins.LabelPart switch
                        {
                            LabelPart.LowByte => fullAddr & 0xFF,
                            LabelPart.HighByte => (fullAddr >> 8) & 0xFF,
                            _ => fullAddr
                        };
                    }

                    if (size == 2)
                    {
                        if (ins.Mode == AsmMode.Relative)
                        {
                            int rel = resolvedVal - (curPc + 2);
                            code.Add((byte)(sbyte)rel);
                        }
                        else
                        {
                            code.Add((byte)(resolvedVal & 0xFF));
                        }
                    }
                    else if (size == 3)
                    {
                        code.Add((byte)(resolvedVal & 0xFF));
                        code.Add((byte)((resolvedVal >> 8) & 0xFF));
                    }

                    listing.AppendLine($"${curPc:X4}: {ins}");
                    curPc += size;
                    break;
            }
        }

        // Target memory boundary check
        if (_options.EnableStaticAnalysis)
        {
            if (_options.Target == TargetPlatform.C128 && codeStart < 0x4000 && curPc > 0x4000)
            {
                _diagnostics.Warning("C128W401",
                    $"Compiled image (${loadAddress:X4}-${curPc:X4}) crosses $4000 (C128 BASIC 7.0 ROM in Bank 15).",
                    SourceSpan.Synthetic, "Call set_bank(MMU_BANK0_IO) if your code needs RAM above $4000.");
            }
            else if (_options.Target == TargetPlatform.C64 && codeStart < 0xA000 && curPc > 0xA000)
            {
                _diagnostics.Warning("C128W401",
                    $"Compiled image (${loadAddress:X4}-${curPc:X4}) crosses $A000 (C64 BASIC 2.0 ROM).",
                    SourceSpan.Synthetic, "Call set_bank(C64_BANK_RAM_IO) / c64_set_pla(C64_BANK_RAM_IO) to page out BASIC ROM.");
            }
        }

        var machineCode = code.ToArray();
        var prg = new byte[2 + basicStub.Length + machineCode.Length];
        prg[0] = (byte)(loadAddress & 0xFF);
        prg[1] = (byte)((loadAddress >> 8) & 0xFF);
        Array.Copy(basicStub, 0, prg, 2, basicStub.Length);
        Array.Copy(machineCode, 0, prg, 2 + basicStub.Length, machineCode.Length);

        return (machineCode, prg, loadAddress, codeStart, listing.ToString(), labels);
    }

    private bool TryAssembleInlineBlock(
        AsmInlineBlock blk,
        ushort originPc,
        Dictionary<string, ushort> knownLabels,
        HashSet<string>? ownSymbols,
        bool reportErrors,
        out AssemblerResult result)
    {
        var asmOpts = new AssemblerOptions
        {
            Target = _options.Target == TargetPlatform.C64 ? TargetMachine.C64 : TargetMachine.C128,
            DefaultOrigin = originPc,
            SourceName = blk.Span.IsSynthetic ? _options.SourceName : blk.Span.FileName
        };

        // Export compiler labels (including functions and top-level asm labels), skipping any symbol defined by this block itself
        foreach (var kv in knownLabels)
        {
            if (ownSymbols is not null && ownSymbols.Contains(kv.Key)) continue;
            asmOpts.Defines[kv.Key] = kv.Value;
        }

        // Export user functions by their clean C name (e.g. `jsr my_func`)
        foreach (var fn in _model.UserFunctions)
        {
            if (ownSymbols is not null && ownSymbols.Contains(fn.Name)) continue;
            string fnLbl = $"fn_{SemanticAnalyzer.SanitizeLabel(fn.Name)}";
            asmOpts.Defines[SemanticAnalyzer.SanitizeLabel(fn.Name)] = knownLabels.TryGetValue(fnLbl, out ushort fnAddr) ? fnAddr : 0x1000;
        }

        // Export all visible C variables, constants, hardware-mapped regs, ZP locals & RAM locals
        foreach (var kv in blk.VisibleSymbols)
        {
            if (ownSymbols is not null && ownSymbols.Contains(kv.Key)) continue;
            var sym = kv.Value;
            if (sym.Storage == StorageClass.Constant && sym.CompileTimeValue.HasValue)
            {
                asmOpts.Defines[kv.Key] = sym.CompileTimeValue.Value;
            }
            else if (sym.Storage == StorageClass.AbsoluteHardware || sym.IsInZeroPage)
            {
                asmOpts.Defines[kv.Key] = sym.AllocatedAddress;
            }
            else
            {
                // RAM variable: use resolved label address, or 16-bit placeholder on pass 1 so absolute addressing is chosen
                asmOpts.Defines[kv.Key] = knownLabels.TryGetValue(sym.UniqueLabel, out ushort addr) ? addr : 0x1000;
            }
        }

        try
        {
            result = CommodoreAssembler.Assemble(blk.Source, asmOpts);
            return true;
        }
        catch (AssemblerException ex)
        {
            if (reportErrors)
            {
                if (ex.Diagnostics.Count > 0)
                {
                    foreach (var d in ex.Diagnostics)
                    {
                        if (d.Severity == Assembler.DiagnosticSeverity.Error)
                        {
                            var span = blk.Span.IsSynthetic
                                ? blk.Span
                                : new SourceSpan(blk.Span.FileName,
                                    blk.Span.StartLine + Math.Max(0, d.Line - 1),
                                    Math.Max(1, d.Column),
                                    blk.Span.StartLine + Math.Max(0, d.Line - 1),
                                    Math.Max(1, d.Column) + 1);
                            _diagnostics.Error("C128E404", $"Inline assembler error: {d.Message}", span);
                        }
                    }
                }
                else
                {
                    _diagnostics.Error("C128E404", $"Inline assembler error: {ex.Detail}", blk.Span);
                }
            }
            result = null!;
            return false;
        }
    }

    /// <summary>
    /// Builds a standard Commodore BASIC (2.0 on C64 / 7.0 on C128) upstart line: <c>10 SYS &lt;entry&gt;</c>.
    /// </summary>
    private static byte[] BuildBasicStub(ushort baseAddress, out ushort entryPoint)
    {
        // Compute stub length (fixed-point since entry address digits can be 4 or 5 chars)
        int digitLen = (baseAddress + 12).ToString(CultureInfo.InvariantCulture).Length;
        int stubLen = 2 + 2 + 1 + digitLen + 1 + 2; // nextPtr(2) + lineNo(2) + SYS(1) + digits + NUL(1) + endProg(2)
        entryPoint = (ushort)(baseAddress + stubLen);
        string digits = entryPoint.ToString(CultureInfo.InvariantCulture);
        if (digits.Length != digitLen)
        {
            stubLen = 2 + 2 + 1 + digits.Length + 1 + 2;
            entryPoint = (ushort)(baseAddress + stubLen);
            digits = entryPoint.ToString(CultureInfo.InvariantCulture);
        }

        ushort nextLineAddr = (ushort)(baseAddress + stubLen - 2);
        var stub = new byte[stubLen];
        int p = 0;
        stub[p++] = (byte)(nextLineAddr & 0xFF);
        stub[p++] = (byte)((nextLineAddr >> 8) & 0xFF);
        stub[p++] = 10; // line 10 low
        stub[p++] = 0;  // line 10 high
        stub[p++] = 0x9E; // BASIC SYS token
        foreach (char c in digits)
            stub[p++] = (byte)c;
        stub[p++] = 0x00; // end of BASIC line
        stub[p++] = 0x00; // end of BASIC program (lo)
        stub[p++] = 0x00; // end of BASIC program (hi)
        return stub;
    }

    private static int InstructionSize(AsmMode mode) => mode switch
    {
        AsmMode.Implied or AsmMode.Accumulator => 1,
        AsmMode.Immediate or AsmMode.ZeroPage or AsmMode.ZeroPageX or AsmMode.ZeroPageY
            or AsmMode.IndirectX or AsmMode.IndirectY or AsmMode.Relative => 2,
        _ => 3
    };

    private static AsmOp InvertBranch(AsmOp op) => op switch
    {
        AsmOp.BEQ => AsmOp.BNE,
        AsmOp.BNE => AsmOp.BEQ,
        AsmOp.BCC => AsmOp.BCS,
        AsmOp.BCS => AsmOp.BCC,
        AsmOp.BMI => AsmOp.BPL,
        AsmOp.BPL => AsmOp.BMI,
        AsmOp.BVC => AsmOp.BVS,
        AsmOp.BVS => AsmOp.BVC,
        _ => op
    };
}
