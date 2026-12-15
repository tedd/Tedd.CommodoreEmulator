using System.Text;

namespace Tedd.Commodore.C128Compiler.CodeGen;

internal enum AsmOp
{
    ADC, AND, ASL,
    BCC, BCS, BEQ, BIT, BMI, BNE, BPL, BRK, BVC, BVS,
    CLC, CLD, CLI, CLV, CMP, CPX, CPY,
    DEC, DEX, DEY,
    EOR,
    INC, INX, INY,
    JMP, JSR,
    LDA, LDX, LDY, LSR,
    NOP,
    ORA,
    PHA, PHP, PLA, PLP,
    ROL, ROR, RTI, RTS,
    SBC, SEC, SED, SEI, STA, STX, STY,
    TAX, TAY, TSX, TXA, TXS, TYA
}

internal enum AsmMode
{
    Implied,
    Accumulator,
    Immediate,          // #$nn or #<label or #>label
    ZeroPage,           // $nn
    ZeroPageX,          // $nn,X
    ZeroPageY,          // $nn,Y
    Absolute,           // $nnnn or label
    AbsoluteX,          // $nnnn,X or label,X
    AbsoluteY,          // $nnnn,Y or label,Y
    Indirect,           // ($nnnn)
    IndirectX,          // ($nn,X)
    IndirectY,          // ($nn),Y
    Relative            // branch to label
}

internal enum LabelPart
{
    Full,
    LowByte,   // #<label
    HighByte   // #>label
}

internal abstract class AsmItem { }

internal sealed class AsmLabel : AsmItem
{
    public string Name { get; }
    public AsmLabel(string name) => Name = name;
}

internal sealed class AsmComment : AsmItem
{
    public string Text { get; }
    public AsmComment(string text) => Text = text;
}

internal sealed class AsmBytes : AsmItem
{
    public byte[] Data { get; }
    public string? Comment { get; }
    public AsmBytes(byte[] data, string? comment = null)
    {
        Data = data;
        Comment = comment;
    }
}

internal sealed class AsmInlineBlock : AsmItem
{
    public string Source { get; }
    public Diagnostics.SourceSpan Span { get; }
    public System.Collections.Generic.Dictionary<string, Semantics.VariableSymbol> VisibleSymbols { get; }
    public bool ExportLabels { get; }
    public byte[] AssembledBytes { get; set; } = System.Array.Empty<byte>();
    public string AssembledListing { get; set; } = string.Empty;

    public AsmInlineBlock(
        string source,
        Diagnostics.SourceSpan span,
        System.Collections.Generic.Dictionary<string, Semantics.VariableSymbol> visibleSymbols,
        bool exportLabels = false)
    {
        Source = source;
        Span = span;
        VisibleSymbols = visibleSymbols;
        ExportLabels = exportLabels;
    }
}

internal sealed class AsmInstr : AsmItem
{
    public AsmOp Op { get; set; }
    public AsmMode Mode { get; set; }
    public int Operand { get; set; }
    public string? Label { get; set; }
    public int LabelOffset { get; set; }
    public LabelPart LabelPart { get; set; }
    public bool IsVolatile { get; set; }
    public string? Comment { get; set; }

    public AsmInstr(AsmOp op, AsmMode mode = AsmMode.Implied, int operand = 0, string? label = null,
        int labelOffset = 0, LabelPart labelPart = LabelPart.Full, bool isVolatile = false, string? comment = null)
    {
        Op = op;
        Mode = mode;
        Operand = operand;
        Label = label;
        LabelOffset = labelOffset;
        LabelPart = labelPart;
        IsVolatile = isVolatile;
        Comment = comment;
    }

    public bool IsBranch => Op is AsmOp.BCC or AsmOp.BCS or AsmOp.BEQ or AsmOp.BMI or AsmOp.BNE or AsmOp.BPL or AsmOp.BVC or AsmOp.BVS;

    public string FormatOperand()
    {
        string sym = Label is not null
            ? (LabelOffset == 0 ? Label : (LabelOffset > 0 ? $"{Label}+{LabelOffset}" : $"{Label}{LabelOffset}"))
            : "";

        return Mode switch
        {
            AsmMode.Implied => "",
            AsmMode.Accumulator => "A",
            AsmMode.Immediate => Label is not null
                ? (LabelPart == LabelPart.LowByte ? $"#<{sym}" : LabelPart == LabelPart.HighByte ? $"#>{sym}" : $"#{sym}")
                : $"#${Operand & 0xFF:X2}",
            AsmMode.ZeroPage => $"${Operand & 0xFF:X2}",
            AsmMode.ZeroPageX => $"${Operand & 0xFF:X2},X",
            AsmMode.ZeroPageY => $"${Operand & 0xFF:X2},Y",
            AsmMode.Absolute => Label is not null ? sym : $"${Operand & 0xFFFF:X4}",
            AsmMode.AbsoluteX => Label is not null ? $"{sym},X" : $"${Operand & 0xFFFF:X4},X",
            AsmMode.AbsoluteY => Label is not null ? $"{sym},Y" : $"${Operand & 0xFFFF:X4},Y",
            AsmMode.Indirect => Label is not null ? $"({sym})" : $"(${Operand & 0xFFFF:X4})",
            AsmMode.IndirectX => $"(${Operand & 0xFF:X2},X)",
            AsmMode.IndirectY => $"(${Operand & 0xFF:X2}),Y",
            AsmMode.Relative => sym,
            _ => ""
        };
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append("    ").Append(Op);
        string op = FormatOperand();
        if (op.Length > 0) sb.Append(' ').Append(op);
        if (!string.IsNullOrEmpty(Comment)) sb.Append(" ; ").Append(Comment);
        return sb.ToString();
    }
}
