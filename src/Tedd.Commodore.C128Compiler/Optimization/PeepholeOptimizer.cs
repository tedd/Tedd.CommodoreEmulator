using System.Collections.Generic;
using Tedd.Commodore.C128Compiler.CodeGen;

namespace Tedd.Commodore.C128Compiler.Optimization;

/// <summary>
/// Peephole optimizer over the 6502/8502 assembly instruction stream.
/// Respects <see cref="AsmInstr.IsVolatile"/> and branch/flag dependencies so hardware I/O and control flow remain exact.
/// </summary>
internal sealed class PeepholeOptimizer
{
    private readonly OptimizationStats _stats;

    public PeepholeOptimizer(OptimizationStats stats)
    {
        _stats = stats;
    }

    public List<AsmItem> Optimize(List<AsmItem> items)
    {
        var list = new List<AsmItem>(items);
        bool changed;
        int passes = 0;

        do
        {
            changed = false;
            passes++;

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not AsmInstr cur) continue;

                // 1. JMP L immediately followed by L:
                if (cur.Op == AsmOp.JMP && cur.Mode == AsmMode.Absolute && cur.Label is not null)
                {
                    int nextReal = FindNextNonComment(list, i + 1);
                    if (nextReal >= 0 && list[nextReal] is AsmLabel lbl && lbl.Name == cur.Label)
                    {
                        list.RemoveAt(i--);
                        _stats.PeepholeOptimizations++;
                        changed = true;
                        continue;
                    }
                }

                // 2. Tail-call optimization: JSR target; RTS -> JMP target
                if (cur.Op == AsmOp.JSR && cur.Mode == AsmMode.Absolute)
                {
                    int nextIdx = FindNextNonComment(list, i + 1);
                    if (nextIdx >= 0 && list[nextIdx] is AsmInstr { Op: AsmOp.RTS })
                    {
                        cur.Op = AsmOp.JMP;
                        cur.Comment = (cur.Comment is not null ? cur.Comment + " " : "") + "[tail-call]";
                        list.RemoveAt(nextIdx);
                        _stats.PeepholeOptimizations++;
                        _stats.TailCallsOptimized++;
                        changed = true;
                        continue;
                    }
                }

                // 3. PHA immediately followed by PLA -> remove both (if next after PLA isn't a branch)
                if (cur.Op == AsmOp.PHA)
                {
                    int nextIdx = FindNextNonComment(list, i + 1);
                    if (nextIdx >= 0 && list[nextIdx] is AsmInstr { Op: AsmOp.PLA })
                    {
                        int afterIdx = FindNextNonComment(list, nextIdx + 1);
                        if (afterIdx < 0 || list[afterIdx] is not AsmInstr { IsBranch: true })
                        {
                            list.RemoveAt(nextIdx);
                            list.RemoveAt(i--);
                            _stats.PeepholeOptimizations++;
                            changed = true;
                            continue;
                        }
                    }
                }

                // 4. STA X; LDA X -> STA X (when not volatile and next isn't a branch)
                if (cur.Op == AsmOp.STA && !cur.IsVolatile)
                {
                    int nextIdx = FindNextNonComment(list, i + 1);
                    if (nextIdx >= 0 && list[nextIdx] is AsmInstr next &&
                        next.Op == AsmOp.LDA && !next.IsVolatile &&
                        SameTarget(cur, next))
                    {
                        int afterIdx = FindNextNonComment(list, nextIdx + 1);
                        if (afterIdx < 0 || list[afterIdx] is not AsmInstr { IsBranch: true })
                        {
                            list.RemoveAt(nextIdx);
                            _stats.PeepholeOptimizations++;
                            changed = true;
                            continue;
                        }
                    }
                }

                // 5. Redundant CMP #$00 after an instruction that already sets Z from A, when followed by BEQ/BNE
                if (cur.Op is AsmOp.LDA or AsmOp.AND or AsmOp.ORA or AsmOp.EOR or AsmOp.TXA or AsmOp.TYA or AsmOp.PLA)
                {
                    int nextIdx = FindNextNonComment(list, i + 1);
                    if (nextIdx >= 0 && list[nextIdx] is AsmInstr { Op: AsmOp.CMP, Mode: AsmMode.Immediate, Operand: 0, Label: null })
                    {
                        int afterIdx = FindNextNonComment(list, nextIdx + 1);
                        if (afterIdx >= 0 && list[afterIdx] is AsmInstr { Op: AsmOp.BEQ or AsmOp.BNE })
                        {
                            list.RemoveAt(nextIdx);
                            _stats.PeepholeOptimizations++;
                            changed = true;
                            continue;
                        }
                    }
                }

                // 6. Redundant LDA #imm followed by another LDA #imm (when first isn't volatile)
                if (cur.Op == AsmOp.LDA && cur.Mode == AsmMode.Immediate && !cur.IsVolatile)
                {
                    int nextIdx = FindNextNonComment(list, i + 1);
                    if (nextIdx >= 0 && list[nextIdx] is AsmInstr next &&
                        next.Op == AsmOp.LDA && next.Mode == AsmMode.Immediate &&
                        cur.Label is null && next.Label is null && cur.Operand == next.Operand)
                    {
                        list.RemoveAt(nextIdx);
                        _stats.PeepholeOptimizations++;
                        changed = true;
                        continue;
                    }
                }

                // 7. TAX; TXA -> TAX (when next isn't a branch)
                if (cur.Op == AsmOp.TAX)
                {
                    int nextIdx = FindNextNonComment(list, i + 1);
                    if (nextIdx >= 0 && list[nextIdx] is AsmInstr { Op: AsmOp.TXA })
                    {
                        int afterIdx = FindNextNonComment(list, nextIdx + 1);
                        if (afterIdx < 0 || list[afterIdx] is not AsmInstr { IsBranch: true })
                        {
                            list.RemoveAt(nextIdx);
                            _stats.PeepholeOptimizations++;
                            changed = true;
                            continue;
                        }
                    }
                }

                // 8. CLC; ADC #$00 -> remove when next doesn't rely on carry/flags
                if (cur.Op == AsmOp.CLC)
                {
                    int nextIdx = FindNextNonComment(list, i + 1);
                    if (nextIdx >= 0 && list[nextIdx] is AsmInstr { Op: AsmOp.ADC, Mode: AsmMode.Immediate, Operand: 0, Label: null })
                    {
                        int afterIdx = FindNextNonComment(list, nextIdx + 1);
                        if (afterIdx < 0 || list[afterIdx] is not AsmInstr { IsBranch: true } and not AsmInstr { Op: AsmOp.ADC or AsmOp.ROL or AsmOp.ROR })
                        {
                            list.RemoveAt(nextIdx);
                            list.RemoveAt(i--);
                            _stats.PeepholeOptimizations++;
                            changed = true;
                            continue;
                        }
                    }
                }
            }
        } while (changed && passes < 8);

        return list;
    }

    private static int FindNextNonComment(List<AsmItem> list, int start)
    {
        for (int i = start; i < list.Count; i++)
        {
            if (list[i] is AsmComment) continue;
            return i;
        }
        return -1;
    }

    private static bool SameTarget(AsmInstr a, AsmInstr b) =>
        a.Mode == b.Mode && a.Operand == b.Operand && a.Label == b.Label && a.LabelOffset == b.LabelOffset;
}
