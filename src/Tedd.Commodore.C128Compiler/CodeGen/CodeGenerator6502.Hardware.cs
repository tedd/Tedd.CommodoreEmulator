using System;
using System.Collections.Generic;
using System.Linq;
using Tedd.Commodore.C128Compiler.Semantics;
using Tedd.Commodore.C128Compiler.Syntax;

namespace Tedd.Commodore.C128Compiler.CodeGen;

/// <summary>
/// Zero-overhead Commodore 64 / 128 hardware API intrinsics (VIC-II/VIC-IIe, sprites, sprite banks &amp; swapping,
/// charmaps, screen drawing, SID sound, joysticks, keyboard, memory bank switching) and virtual hardware event ISRs.
/// </summary>
internal sealed partial class CodeGenerator6502
{
    private void EmitHardwareIntrinsic(string name, List<Expr> args)
    {
        switch (name)
        {
            // ----- Full-Memory Raw Access (64KB & 128KB banked) -----
            case "peek16":
                if (TryConst(args[0], out long p16a))
                {
                    int a = (int)(p16a & 0xFFFF);
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, a, isVolatile: true));
                    Emit(new AsmInstr(AsmOp.LDX, AsmMode.Absolute, (a + 1) & 0xFFFF, isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U16);
                    EmitIndirectLoadFromAX(C128Type.U16.WithQualifiers(false, true));
                }
                return;

            case "poke16":
                if (TryConst(args[0], out long po16a))
                {
                    int a = (int)(po16a & 0xFFFF);
                    EmitExpr(args[1], C128Type.U16);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, a, isVolatile: true));
                    Emit(new AsmInstr(AsmOp.STX, AsmMode.Absolute, (a + 1) & 0xFFFF, isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U16);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
                    Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
                    EmitExpr(args[1], C128Type.U16);
                    Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                    Emit(new AsmInstr(AsmOp.TXA));
                    Emit(new AsmInstr(AsmOp.INY));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                }
                return;

            case "memset":
            {
                // memset(dst, value, count) -> full 64KB memory fill
                EmitExpr(args[0], C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
                Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
                EmitExpr(args[1], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                EmitExpr(args[2], C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR0H));

                string pageLoop = NewLabel("mset_pg");
                string tailCheck = NewLabel("mset_tc");
                string tailLoop = NewLabel("mset_tl");
                string done = NewLabel("mset_done");

                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
                Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR0H));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: tailCheck));
                Emit(new AsmLabel(pageLoop));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                Emit(new AsmInstr(AsmOp.INY));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: pageLoop));
                Emit(new AsmInstr(AsmOp.INC, AsmMode.ZeroPage, _zpPtr0H));
                Emit(new AsmInstr(AsmOp.DEX));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: pageLoop));
                Emit(new AsmLabel(tailCheck));
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: done));
                Emit(new AsmLabel(tailLoop));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                Emit(new AsmInstr(AsmOp.INY));
                Emit(new AsmInstr(AsmOp.DEX));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: tailLoop));
                Emit(new AsmLabel(done));
                return;
            }

            case "memcpy":
            {
                // memcpy(dst, src, count) -> full 64KB memory copy
                EmitExpr(args[0], C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
                Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
                EmitExpr(args[1], C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr1L));
                Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr1H));
                EmitExpr(args[2], C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR0H));

                string pageLoop = NewLabel("mcpy_pg");
                string tailCheck = NewLabel("mcpy_tc");
                string tailLoop = NewLabel("mcpy_tl");
                string done = NewLabel("mcpy_done");

                Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR0H));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: tailCheck));
                Emit(new AsmLabel(pageLoop));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, _zpPtr1L, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                Emit(new AsmInstr(AsmOp.INY));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: pageLoop));
                Emit(new AsmInstr(AsmOp.INC, AsmMode.ZeroPage, _zpPtr1H));
                Emit(new AsmInstr(AsmOp.INC, AsmMode.ZeroPage, _zpPtr0H));
                Emit(new AsmInstr(AsmOp.DEX));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: pageLoop));
                Emit(new AsmLabel(tailCheck));
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpR0L));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: done));
                Emit(new AsmLabel(tailLoop));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, _zpPtr1L, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                Emit(new AsmInstr(AsmOp.INY));
                Emit(new AsmInstr(AsmOp.DEX));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: tailLoop));
                Emit(new AsmLabel(done));
                return;
            }

            case "peek_bank":
                EmitC128BankedPeek(args[0], args[1], is16: false);
                return;

            case "peek16_bank":
                EmitC128BankedPeek(args[0], args[1], is16: true);
                return;

            case "poke_bank":
                EmitC128BankedPoke(args[0], args[1], args[2], is16: false);
                return;

            case "poke16_bank":
                EmitC128BankedPoke(args[0], args[1], args[2], is16: true);
                return;

            case "peek_ram":
                // C64 full 64KB RAM read under BASIC/I/O/KERNAL via 6510 PLA $01 = $30
                EmitExpr(args[0], C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
                Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
                Emit(new AsmInstr(AsmOp.PHP));
                Emit(new AsmInstr(AsmOp.SEI));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, 0x01, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp1));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0x30, comment: "C64 all-RAM"));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, 0x01, isVolatile: true));
                Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp1));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, 0x01, isVolatile: true));
                Emit(new AsmInstr(AsmOp.PLP));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
                return;

            case "poke_ram":
                // C64 full 64KB RAM write under BASIC/I/O/KERNAL via 6510 PLA $01 = $30
                EmitExpr(args[0], C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
                Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
                EmitExpr(args[1], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                Emit(new AsmInstr(AsmOp.PHP));
                Emit(new AsmInstr(AsmOp.SEI));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, 0x01, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp1));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0x30, comment: "C64 all-RAM"));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, 0x01, isVolatile: true));
                Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp1));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, 0x01, isVolatile: true));
                Emit(new AsmInstr(AsmOp.PLP));
                return;

            // ----- Bank Switching -----
            case "c128_set_ram_bank":
                if (TryConst(args[0], out long rb))
                {
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, (rb & 1) != 0 ? 0x7E : 0x3E, comment: "C128 RAM bank"));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xFF00, isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x01));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ORA, AsmMode.Immediate, 0x3E));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xFF00, isVolatile: true));
                }
                return;

            case "c128_set_common_ram":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD506, isVolatile: true, comment: "MMU RCR"));
                return;

            case "c64_set_pla":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, 0x01, isVolatile: true, comment: "C64 6510 PLA"));
                return;

            // ----- VIC-II / VIC-IIe -----
            case "vic_set_bank":
                // CIA2 $DD00 bits 0-1 are inverted VIC bank (0->$03, 1->$02, 2->$01, 3->$00)
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xDD00, isVolatile: true, comment: "VIC bank via CIA2"));
                Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0xFC));
                if (TryConst(args[0], out long vb))
                {
                    int inv = (~(int)vb) & 0x03;
                    if (inv != 0) Emit(new AsmInstr(AsmOp.ORA, AsmMode.Immediate, inv));
                }
                else
                {
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                    EmitExpr(args[0], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0x03));
                    Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x03));
                    Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
                }
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xDD00, isVolatile: true));
                return;

            case "vic_set_screen_char":
            case "charmap_set_ptr":
                if (TryConst(args[0], out long scSlot) && TryConst(args[1], out long chSlot))
                {
                    int val = (((int)scSlot & 0x0F) << 4) | (((int)chSlot & 0x07) << 1);
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, val, comment: "VIC $D018 screen/char ptr"));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD018, isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x07));
                    Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
                    Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD018, isVolatile: true));
                }
                return;

            case "vic_set_border":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD020, isVolatile: true, comment: "VIC border"));
                return;

            case "vic_set_bg":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD021, isVolatile: true, comment: "VIC background"));
                return;

            case "vic_set_bg_color":
                if (TryConst(args[0], out long bgIdx))
                {
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD021 + ((int)bgIdx & 3), isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.TAX));
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0xD021, isVolatile: true));
                }
                return;

            case "vic_set_scroll_x":
                EmitRegisterMaskModify(0xD016, 0xF8, args[0], 0x07, "VIC scroll X");
                return;

            case "vic_set_scroll_y":
                EmitRegisterMaskModify(0xD011, 0xF8, args[0], 0x07, "VIC scroll Y");
                return;

            case "vic_raster":
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD012, isVolatile: true, comment: "VIC raster"));
                return;

            case "vic_wait_raster":
            {
                string wait = NewLabel("wrast");
                if (TryConst(args[0], out long rl))
                {
                    Emit(new AsmLabel(wait));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD012, isVolatile: true));
                    Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, (int)(rl & 0xFF)));
                    Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: wait));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                    Emit(new AsmLabel(wait));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD012, isVolatile: true));
                    Emit(new AsmInstr(AsmOp.CMP, AsmMode.ZeroPage, _zpTmp0));
                    Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: wait));
                }
                return;
            }

            case "vic_set_bitmap_mode":
                EmitSetClearBit(0xD011, 5, args[0], "VIC bitmap mode");
                return;

            case "vic_set_multicolor":
                EmitSetClearBit(0xD016, 4, args[0], "VIC multicolor");
                return;

            // ----- Sprites, Sprite Banks, Pointers & Swapping -----
            case "sprite_enable":
                EmitIndexedBitToggle(0xD015, args[0], args[1], "sprite enable");
                return;

            case "sprite_enable_mask":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD015, isVolatile: true, comment: "VIC sprite mask"));
                return;

            case "sprite_set_pos":
                EmitSpriteSetPos(args[0], args[1], args[2]);
                return;

            case "sprite_set_color":
                if (TryConst(args[0], out long scIdx))
                {
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD027 + ((int)scIdx & 7), isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpTmp0));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0xD027, isVolatile: true));
                }
                return;

            case "sprite_set_multicolor":
                EmitIndexedBitToggle(0xD01C, args[0], args[1], "sprite multicolor");
                return;

            case "sprite_set_mc_colors":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD025, isVolatile: true));
                EmitExpr(args[1], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD026, isVolatile: true));
                return;

            case "sprite_set_expand":
                EmitIndexedBitToggle(0xD01D, args[0], args[1], "sprite expand X");
                EmitIndexedBitToggle(0xD017, args[0], args[2], "sprite expand Y");
                return;

            case "sprite_set_priority":
                EmitIndexedBitToggle(0xD01B, args[0], args[1], "sprite priority");
                return;

            case "sprite_set_pointer":
            case "sprite_swap":
                if (TryConst(args[0], out long scrBase) && TryConst(args[1], out long spIdx))
                {
                    int ptrAddr = ((int)scrBase + 0x03F8 + ((int)spIdx & 7)) & 0xFFFF;
                    EmitExpr(args[2], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, ptrAddr, isVolatile: true, comment: "sprite ptr/swap"));
                }
                else if (TryConst(args[0], out long scrBase2))
                {
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                    EmitExpr(args[2], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.LDX, AsmMode.ZeroPage, _zpTmp0));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, ((int)scrBase2 + 0x03F8) & 0xFFFF, isVolatile: true));
                }
                else
                {
                    EmitExpr(args[0], C128Type.U16);
                    EmitAddConst(0x03F8, is16: true);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
                    Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
                    EmitExpr(args[1], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                    EmitExpr(args[2], C128Type.U8);
                    Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, _zpTmp0));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
                }
                return;

            case "sprite_bank_ptr":
            case "char_ptr":
            case "screen_ptr":
            {
                int shift = name == "sprite_bank_ptr" ? 6 : (name == "char_ptr" ? 11 : 10);
                if (TryConst(args[0], out long bBase) && TryConst(args[1], out long tAddr))
                {
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, (int)(((tAddr - bBase) >> shift) & 0xFF)));
                }
                else
                {
                    // Dynamic fallback: (target - bank) >> shift
                    EmitExpr(args[1], C128Type.U16);
                    Emit(new AsmInstr(AsmOp.PHA)); Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA));
                    EmitExpr(args[0], C128Type.U16);
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR1L));
                    Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR1H));
                    Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0H));
                    Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
                    EmitBinary16FromR0R1(BinaryOp.Sub, false);
                    EmitConstShift(false, shift, is16: true, isSigned: false);
                }
                return;
            }

            case "sprite_collisions":
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD01E, isVolatile: true));
                return;

            case "sprite_bg_collisions":
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD01F, isVolatile: true));
                return;

            // ----- Screen Draw -----
            case "screen_put":
                EmitScreenWrite(0x0400, null, args[0], args[1], args[2], "screen_put");
                return;

            case "screen_put_at":
                if (TryConst(args[0], out long sBase))
                    EmitScreenWrite((ushort)sBase, null, args[1], args[2], args[3], "screen_put_at");
                else
                    EmitScreenWrite(0, args[0], args[1], args[2], args[3], "screen_put_at");
                return;

            case "screen_color":
                EmitScreenWrite(0xD800, null, args[0], args[1], args[2], "screen_color");
                return;

            case "screen_clear":
            {
                string loop = NewLabel("sclr");
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
                EmitExpr(args[1], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp1));
                Emit(new AsmInstr(AsmOp.LDX, AsmMode.Immediate, 0));
                Emit(new AsmLabel(loop));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0x0400, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0x0500, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0x0600, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0x06E8, isVolatile: true));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp1));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0xD800, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0xD900, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0xDA00, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteX, 0xDAE8, isVolatile: true));
                Emit(new AsmInstr(AsmOp.INX));
                Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: loop));
                return;
            }

            // ----- SID Sound & Sound Banks -----
            case "sid_set_volume":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD418, isVolatile: true, comment: "SID volume"));
                return;

            case "sid_voice_freq":
                EmitSidVoiceWord(args[0], 0, args[1], "SID freq");
                return;

            case "sid_voice_pw":
                EmitSidVoiceWord(args[0], 2, args[1], "SID pulse width");
                return;

            case "sid_voice_ctrl":
                EmitSidVoiceByte(args[0], 4, args[1], "SID ctrl");
                return;

            case "sid_voice_adsr":
                EmitSidVoiceByte(args[0], 5, args[1], "SID AD");
                EmitSidVoiceByte(args[0], 6, args[2], "SID SR");
                return;

            case "sid_filter":
                EmitExpr(args[0], C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD415, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STX, AsmMode.Absolute, 0xD416, isVolatile: true));
                EmitExpr(args[1], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD417, isVolatile: true));
                EmitExpr(args[2], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD418, isVolatile: true));
                return;

            case "sid_silence":
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0, comment: "SID silence"));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD404, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD40B, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD412, isVolatile: true));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD418, isVolatile: true));
                return;

            // ----- Joysticks & Keyboard -----
            case "joy_read":
                EmitJoyPortRead(args[0]);
                Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
                Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x1F));
                return;

            case "joy_up":    EmitJoyBit(args[0], 0x01); return;
            case "joy_down":  EmitJoyBit(args[0], 0x02); return;
            case "joy_left":  EmitJoyBit(args[0], 0x04); return;
            case "joy_right": EmitJoyBit(args[0], 0x08); return;
            case "joy_fire":  EmitJoyBit(args[0], 0x10); return;

            case "key_scan_row":
                EmitExpr(args[0], C128Type.U8);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xDC00, isVolatile: true, comment: "CIA1 keyboard row"));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xDC01, isVolatile: true));
                Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
                return;

            case "key_pressed":
                if (TryConst(args[0], out long kr) && TryConst(args[1], out long kc))
                {
                    int rowMask = (~(1 << ((int)kr & 7))) & 0xFF;
                    int colMask = 1 << ((int)kc & 7);
                    string notPressed = NewLabel("kp");
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, rowMask));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xDC00, isVolatile: true));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xDC01, isVolatile: true));
                    Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, colMask));
                    Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: notPressed));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
                    string done = NewLabel("kpd");
                    Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: done));
                    Emit(new AsmLabel(notPressed));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
                    Emit(new AsmLabel(done));
                }
                else
                {
                    // Dynamic row/col bit mask
                    EmitShiftOneBy(args[0]);
                    Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
                    Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xDC00, isVolatile: true));
                    EmitShiftOneBy(args[1]);
                    Emit(new AsmInstr(AsmOp.AND, AsmMode.Absolute, 0xDC01, isVolatile: true));
                    string pressed = NewLabel("kp_d");
                    string end = NewLabel("kp_de");
                    Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: pressed));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
                    Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: end));
                    Emit(new AsmLabel(pressed));
                    Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
                    Emit(new AsmLabel(end));
                }
                return;
        }
    }

    // -------------------------------------------------------------------------
    // Zero-Overhead Virtual Hardware Events (on raster, on sprite_collision, on cia1_timer, on irq, on nmi)
    // -------------------------------------------------------------------------
    private void EmitEventSetup()
    {
        if (_model.Events.Count == 0) return;

        var irqEvents = _model.Events.Where(e => e.Kind != HardwareEventKind.Nmi).ToList();
        var nmiEvent = _model.Events.FirstOrDefault(e => e.Kind == HardwareEventKind.Nmi);
        var rasterEvents = irqEvents.Where(e => e.Kind == HardwareEventKind.Raster).OrderBy(e => e.ResolvedParameter).ToList();

        Emit(new AsmComment("=== Zero-overhead hardware event setup ==="));
        Emit(new AsmInstr(AsmOp.SEI));

        ushort irqVec = _options.UseRamIrqVector ? (ushort)0x0314 : (ushort)0xFFFE;
        ushort nmiVec = _options.UseRamIrqVector ? (ushort)0x0318 : (ushort)0xFFFA;

        if (irqEvents.Count > 0)
        {
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, label: "__irq_handler", labelPart: LabelPart.LowByte));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, irqVec, isVolatile: true));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, label: "__irq_handler", labelPart: LabelPart.HighByte));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, irqVec + 1, isVolatile: true));

            byte vicMask = 0;
            if (rasterEvents.Count > 0) vicMask |= 0x01;
            if (irqEvents.Any(e => e.Kind == HardwareEventKind.SpriteBgCollision)) vicMask |= 0x02;
            if (irqEvents.Any(e => e.Kind == HardwareEventKind.SpriteCollision)) vicMask |= 0x04;

            if (vicMask != 0)
            {
                if (rasterEvents.Count > 0)
                    EmitProgramRasterLine(rasterEvents[0].ResolvedParameter);

                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0x0F));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD019, isVolatile: true, comment: "ack VIC IRQs"));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, vicMask));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD01A, isVolatile: true, comment: "enable VIC IRQ sources"));
            }
        }

        if (nmiEvent is not null)
        {
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, label: "__nmi_handler", labelPart: LabelPart.LowByte));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, nmiVec, isVolatile: true));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, label: "__nmi_handler", labelPart: LabelPart.HighByte));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, nmiVec + 1, isVolatile: true));
        }

        Emit(new AsmInstr(AsmOp.CLI));
    }

    private void EmitEventHandlers()
    {
        if (_model.Events.Count == 0) return;

        var irqEvents = _model.Events.Where(e => e.Kind != HardwareEventKind.Nmi).ToList();
        var nmiEvent = _model.Events.FirstOrDefault(e => e.Kind == HardwareEventKind.Nmi);

        if (irqEvents.Count > 0)
        {
            Emit(new AsmComment("=== Virtual Hardware IRQ Dispatcher ==="));
            Emit(new AsmLabel("__irq_handler"));
            Emit(new AsmInstr(AsmOp.PHA));
            Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA));
            Emit(new AsmInstr(AsmOp.TYA)); Emit(new AsmInstr(AsmOp.PHA));

            string irqDone = "__irq_done";
            _eventExitLabel = irqDone;

            // 1. Raster events (single or chained multi-line raster splits!)
            var rasterEvents = irqEvents.Where(e => e.Kind == HardwareEventKind.Raster).OrderBy(e => e.ResolvedParameter).ToList();
            if (rasterEvents.Count > 0)
            {
                string skipRaster = NewLabel("ev_no_rast");
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD019, isVolatile: true));
                Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x01));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: skipRaster));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD019, isVolatile: true, comment: "ack raster IRQ"));

                if (rasterEvents.Count == 1)
                {
                    _stats.HardwareEventsCompiled++;
                    EmitStmt(rasterEvents[0].Body);
                }
                else
                {
                    string afterRast = NewLabel("ev_rast_done");
                    for (int i = 0; i < rasterEvents.Count; i++)
                    {
                        var ev = rasterEvents[i];
                        var nextEv = rasterEvents[(i + 1) % rasterEvents.Count];
                        string nextCheck = NewLabel("ev_rnext");
                        _stats.HardwareEventsCompiled++;
                        if (i < rasterEvents.Count - 1)
                        {
                            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD012, isVolatile: true));
                            Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, (ev.ResolvedParameter + 4) & 0xFF));
                            Emit(new AsmInstr(AsmOp.BCS, AsmMode.Relative, label: nextCheck));
                        }
                        EmitStmt(ev.Body);
                        EmitProgramRasterLine(nextEv.ResolvedParameter);
                        if (i < rasterEvents.Count - 1)
                        {
                            Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: afterRast));
                            Emit(new AsmLabel(nextCheck));
                        }
                    }
                    Emit(new AsmLabel(afterRast));
                }
                Emit(new AsmLabel(skipRaster));
            }

            // 2. Sprite-sprite collision event
            var sprColl = irqEvents.FirstOrDefault(e => e.Kind == HardwareEventKind.SpriteCollision);
            if (sprColl is not null)
            {
                _stats.HardwareEventsCompiled++;
                string skip = NewLabel("ev_no_sc");
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD019, isVolatile: true));
                Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x04));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: skip));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD019, isVolatile: true));
                EmitStmt(sprColl.Body);
                Emit(new AsmLabel(skip));
            }

            // 3. Sprite-background collision event
            var sprBgColl = irqEvents.FirstOrDefault(e => e.Kind == HardwareEventKind.SpriteBgCollision);
            if (sprBgColl is not null)
            {
                _stats.HardwareEventsCompiled++;
                string skip = NewLabel("ev_no_sbc");
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD019, isVolatile: true));
                Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x02));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: skip));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD019, isVolatile: true));
                EmitStmt(sprBgColl.Body);
                Emit(new AsmLabel(skip));
            }

            // 4. CIA1 timer event
            var cia1 = irqEvents.FirstOrDefault(e => e.Kind == HardwareEventKind.Cia1Timer);
            if (cia1 is not null)
            {
                _stats.HardwareEventsCompiled++;
                string skip = NewLabel("ev_no_cia1");
                Emit(new AsmInstr(AsmOp.BIT, AsmMode.Absolute, 0xDC0D, isVolatile: true, comment: "read & ack CIA1 ICR"));
                Emit(new AsmInstr(AsmOp.BPL, AsmMode.Relative, label: skip));
                EmitStmt(cia1.Body);
                Emit(new AsmLabel(skip));
            }

            // 5. Generic IRQ event
            var genIrq = irqEvents.FirstOrDefault(e => e.Kind == HardwareEventKind.Irq);
            if (genIrq is not null)
            {
                _stats.HardwareEventsCompiled++;
                EmitStmt(genIrq.Body);
            }

            Emit(new AsmLabel(irqDone));
            Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.TAY));
            Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.TAX));
            Emit(new AsmInstr(AsmOp.PLA));
            Emit(new AsmInstr(AsmOp.RTI));
            _eventExitLabel = null;
        }

        if (nmiEvent is not null)
        {
            _stats.HardwareEventsCompiled++;
            Emit(new AsmComment("=== Virtual Hardware NMI Handler ==="));
            Emit(new AsmLabel("__nmi_handler"));
            Emit(new AsmInstr(AsmOp.PHA));
            Emit(new AsmInstr(AsmOp.TXA)); Emit(new AsmInstr(AsmOp.PHA));
            Emit(new AsmInstr(AsmOp.TYA)); Emit(new AsmInstr(AsmOp.PHA));
            _eventExitLabel = "__nmi_done";
            EmitStmt(nmiEvent.Body);
            Emit(new AsmLabel("__nmi_done"));
            Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.TAY));
            Emit(new AsmInstr(AsmOp.PLA)); Emit(new AsmInstr(AsmOp.TAX));
            Emit(new AsmInstr(AsmOp.PLA));
            Emit(new AsmInstr(AsmOp.RTI));
            _eventExitLabel = null;
        }
    }

    private void EmitProgramRasterLine(int line)
    {
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, line & 0xFF, comment: $"raster line {line}"));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD012, isVolatile: true));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD011, isVolatile: true));
        if ((line & 0x100) != 0)
            Emit(new AsmInstr(AsmOp.ORA, AsmMode.Immediate, 0x80));
        else
            Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x7F));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD011, isVolatile: true));
    }

    // ----- Small helpers for hardware intrinsics -----
    private void EmitSpriteSetPos(Expr idxExpr, Expr xExpr, Expr yExpr)
    {
        if (TryConst(idxExpr, out long spIdx))
        {
            int idx = (int)spIdx & 7;
            int bit = 1 << idx;
            int regX = 0xD000 + idx * 2;
            int regY = regX + 1;

            if (TryConst(xExpr, out long xVal))
            {
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, (int)(xVal & 0xFF)));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, regX, isVolatile: true));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD010, isVolatile: true));
                Emit(new AsmInstr((xVal & 0x100) != 0 ? AsmOp.ORA : AsmOp.AND, AsmMode.Immediate,
                    (xVal & 0x100) != 0 ? bit : (~bit & 0xFF)));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD010, isVolatile: true));
            }
            else
            {
                EmitExpr(xExpr, C128Type.U16);
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, regX, isVolatile: true));
                string hiZero = NewLabel("spx0");
                string hiDone = NewLabel("spxd");
                Emit(new AsmInstr(AsmOp.TXA));
                Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: hiZero));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD010, isVolatile: true));
                Emit(new AsmInstr(AsmOp.ORA, AsmMode.Immediate, bit));
                Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: hiDone));
                Emit(new AsmLabel(hiZero));
                Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD010, isVolatile: true));
                Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, ~bit & 0xFF));
                Emit(new AsmLabel(hiDone));
                Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD010, isVolatile: true));
            }

            EmitExpr(yExpr, C128Type.U8);
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, regY, isVolatile: true));
        }
        else
        {
            EmitExpr(idxExpr, C128Type.U8);
            Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 7));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp1)); // index
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0)); // index*2
            EmitExpr(xExpr, C128Type.U16);
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteY, 0xD000, isVolatile: true));
            Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR2H));
            EmitExpr(yExpr, C128Type.U8);
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteY, 0xD001, isVolatile: true));
            // Update MSB bit
            EmitShiftOneByZp(_zpTmp1);
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
            string msb0 = NewLabel("spmx0");
            string msbd = NewLabel("spmxd");
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: msb0));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xD010, isVolatile: true));
            Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: msbd));
            Emit(new AsmLabel(msb0));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
            Emit(new AsmInstr(AsmOp.AND, AsmMode.Absolute, 0xD010, isVolatile: true));
            Emit(new AsmLabel(msbd));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xD010, isVolatile: true));
        }
    }

    private void EmitScreenWrite(ushort constBase, Expr? dynamicBase, Expr xExpr, Expr yExpr, Expr valExpr, string comment)
    {
        // Fast zero-overhead path: constant base, x, y -> single LDA val; STA addr!
        if (dynamicBase is null && TryConst(xExpr, out long cx) && TryConst(yExpr, out long cy))
        {
            ushort addr = (ushort)((constBase + cy * 40 + cx) & 0xFFFF);
            EmitExpr(valExpr, C128Type.U8);
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, addr, isVolatile: true, comment: comment));
            return;
        }

        // Dynamic path: base + y * 40 + x = base + (y << 5) + (y << 3) + x
        EmitExpr(yExpr, C128Type.U16);
        EmitConstShift(true, 3, is16: true, isSigned: false); // y * 8
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR0L));
        Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR0H));
        EmitConstShift(true, 2, is16: true, isSigned: false); // y * 32
        Emit(new AsmInstr(AsmOp.CLC));
        Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR0L));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
        Emit(new AsmInstr(AsmOp.TXA));
        Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpR0H));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0H));

        // + base
        if (dynamicBase is null)
        {
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpPtr0L));
            Emit(new AsmInstr(AsmOp.CLC));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, constBase & 0xFF));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpPtr0H));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, (constBase >> 8) & 0xFF));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0H));
        }
        else
        {
            EmitExpr(dynamicBase, C128Type.U16);
            Emit(new AsmInstr(AsmOp.CLC));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpPtr0L));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
            Emit(new AsmInstr(AsmOp.TXA));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.ZeroPage, _zpPtr0H));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0H));
        }

        EmitExpr(xExpr, C128Type.U8);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
        EmitExpr(valExpr, C128Type.U8);
        Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, _zpTmp0));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true, comment: comment));
    }

    private void EmitSidVoiceWord(Expr voiceExpr, int regOffset, Expr valExpr, string comment)
    {
        if (TryConst(voiceExpr, out long v))
        {
            int reg = 0xD400 + ((int)v * 7) + regOffset;
            EmitExpr(valExpr, C128Type.U16);
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, reg, isVolatile: true, comment: comment));
            Emit(new AsmInstr(AsmOp.STX, AsmMode.Absolute, reg + 1, isVolatile: true));
        }
        else
        {
            EmitSidVoiceOffset(voiceExpr, regOffset);
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
            EmitExpr(valExpr, C128Type.U16);
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteY, 0xD400, isVolatile: true));
            Emit(new AsmInstr(AsmOp.TXA));
            Emit(new AsmInstr(AsmOp.INY));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteY, 0xD400, isVolatile: true));
        }
    }

    private void EmitSidVoiceByte(Expr voiceExpr, int regOffset, Expr valExpr, string comment)
    {
        if (TryConst(voiceExpr, out long v))
        {
            int reg = 0xD400 + ((int)v * 7) + regOffset;
            EmitExpr(valExpr, C128Type.U8);
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, reg, isVolatile: true, comment: comment));
        }
        else
        {
            EmitSidVoiceOffset(voiceExpr, regOffset);
            Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
            EmitExpr(valExpr, C128Type.U8);
            Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, _zpTmp0));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.AbsoluteY, 0xD400, isVolatile: true));
        }
    }

    private void EmitSidVoiceOffset(Expr voiceExpr, int regOffset)
    {
        // voice * 7 + regOffset = (voice << 3) - voice + regOffset
        EmitExpr(voiceExpr, C128Type.U8);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp1));
        Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
        Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
        Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
        Emit(new AsmInstr(AsmOp.SEC));
        Emit(new AsmInstr(AsmOp.SBC, AsmMode.ZeroPage, _zpTmp1));
        if (regOffset != 0)
        {
            Emit(new AsmInstr(AsmOp.CLC));
            Emit(new AsmInstr(AsmOp.ADC, AsmMode.Immediate, regOffset));
        }
    }

    private void EmitJoyPortRead(Expr portExpr)
    {
        if (TryConst(portExpr, out long port))
        {
            ushort reg = port == 1 ? (ushort)0xDC01 : (ushort)0xDC00;
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, reg, isVolatile: true));
        }
        else
        {
            string p2 = NewLabel("jp2");
            string pd = NewLabel("jpd");
            EmitExpr(portExpr, C128Type.U8);
            Emit(new AsmInstr(AsmOp.CMP, AsmMode.Immediate, 1));
            Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: p2));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xDC01, isVolatile: true));
            Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: pd));
            Emit(new AsmLabel(p2));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xDC00, isVolatile: true));
            Emit(new AsmLabel(pd));
        }
    }

    private void EmitJoyBit(Expr portExpr, byte bitMask)
    {
        EmitJoyPortRead(portExpr);
        Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, bitMask));
        string pressed = NewLabel("jb1");
        string done = NewLabel("jbd");
        Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: pressed));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: done));
        Emit(new AsmLabel(pressed));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
        Emit(new AsmLabel(done));
    }

    private void EmitRegisterMaskModify(ushort reg, byte keepMask, Expr valExpr, byte valMask, string comment)
    {
        EmitExpr(valExpr, C128Type.U8);
        Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, valMask));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, reg, isVolatile: true, comment: comment));
        Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, keepMask));
        Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, reg, isVolatile: true));
    }

    private void EmitSetClearBit(ushort reg, int bitIndex, Expr boolExpr, string comment)
    {
        int bit = 1 << bitIndex;
        if (TryConst(boolExpr, out long b))
        {
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, reg, isVolatile: true, comment: comment));
            Emit(new AsmInstr(b != 0 ? AsmOp.ORA : AsmOp.AND, AsmMode.Immediate, b != 0 ? bit : (~bit & 0xFF)));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, reg, isVolatile: true));
        }
        else
        {
            string clr = NewLabel("bclr");
            string end = NewLabel("bend");
            EmitExpr(boolExpr, C128Type.Bool);
            Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: clr));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, reg, isVolatile: true));
            Emit(new AsmInstr(AsmOp.ORA, AsmMode.Immediate, bit));
            Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: end));
            Emit(new AsmLabel(clr));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, reg, isVolatile: true));
            Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, ~bit & 0xFF));
            Emit(new AsmLabel(end));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, reg, isVolatile: true));
        }
    }

    private void EmitIndexedBitToggle(ushort reg, Expr indexExpr, Expr boolExpr, string comment)
    {
        if (TryConst(indexExpr, out long idx))
        {
            EmitSetClearBit(reg, (int)idx & 7, boolExpr, comment);
            return;
        }
        EmitShiftOneBy(indexExpr);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
        string clr = NewLabel("ibc");
        string end = NewLabel("ibe");
        EmitExpr(boolExpr, C128Type.Bool);
        Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: clr));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, reg, isVolatile: true));
        Emit(new AsmInstr(AsmOp.ORA, AsmMode.ZeroPage, _zpTmp0));
        Emit(new AsmInstr(AsmOp.JMP, AsmMode.Absolute, label: end));
        Emit(new AsmLabel(clr));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
        Emit(new AsmInstr(AsmOp.EOR, AsmMode.Immediate, 0xFF));
        Emit(new AsmInstr(AsmOp.AND, AsmMode.Absolute, reg, isVolatile: true));
        Emit(new AsmLabel(end));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, reg, isVolatile: true));
    }

    private void EmitShiftOneBy(Expr indexExpr)
    {
        EmitExpr(indexExpr, C128Type.U8);
        Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 7));
        Emit(new AsmInstr(AsmOp.TAY));
        EmitShiftOneByY();
    }

    private void EmitShiftOneByZp(byte zpAddr)
    {
        Emit(new AsmInstr(AsmOp.LDY, AsmMode.ZeroPage, zpAddr));
        EmitShiftOneByY();
    }

    private void EmitShiftOneByY()
    {
        string loop = NewLabel("s1l");
        string done = NewLabel("s1d");
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, 1));
        Emit(new AsmInstr(AsmOp.CPY, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.BEQ, AsmMode.Relative, label: done));
        Emit(new AsmLabel(loop));
        Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
        Emit(new AsmInstr(AsmOp.DEY));
        Emit(new AsmInstr(AsmOp.BNE, AsmMode.Relative, label: loop));
        Emit(new AsmLabel(done));
    }

    private void EmitC128BankedPeek(Expr bankExpr, Expr addrExpr, bool is16)
    {
        EmitC128ComputeBankMmuByte(bankExpr);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
        EmitExpr(addrExpr, C128Type.U16);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
        Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
        Emit(new AsmInstr(AsmOp.PHP));
        Emit(new AsmInstr(AsmOp.SEI));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xFF00, isVolatile: true));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp1));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xFF00, isVolatile: true, comment: "C128 128K bank all-RAM"));
        Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
        if (is16)
        {
            Emit(new AsmInstr(AsmOp.INY));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
            Emit(new AsmInstr(AsmOp.TAX));
        }
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp1));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xFF00, isVolatile: true));
        Emit(new AsmInstr(AsmOp.PLP));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
    }

    private void EmitC128BankedPoke(Expr bankExpr, Expr addrExpr, Expr valExpr, bool is16)
    {
        EmitC128ComputeBankMmuByte(bankExpr);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpR2L));
        EmitExpr(addrExpr, C128Type.U16);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpPtr0L));
        Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpPtr0H));
        EmitExpr(valExpr, is16 ? C128Type.U16 : C128Type.U8);
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp0));
        if (is16) Emit(new AsmInstr(AsmOp.STX, AsmMode.ZeroPage, _zpR2H));
        Emit(new AsmInstr(AsmOp.PHP));
        Emit(new AsmInstr(AsmOp.SEI));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.Absolute, 0xFF00, isVolatile: true));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.ZeroPage, _zpTmp1));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2L));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xFF00, isVolatile: true, comment: "C128 128K bank all-RAM"));
        Emit(new AsmInstr(AsmOp.LDY, AsmMode.Immediate, 0));
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp0));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
        if (is16)
        {
            Emit(new AsmInstr(AsmOp.INY));
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpR2H));
            Emit(new AsmInstr(AsmOp.STA, AsmMode.IndirectY, _zpPtr0L, isVolatile: true));
        }
        Emit(new AsmInstr(AsmOp.LDA, AsmMode.ZeroPage, _zpTmp1));
        Emit(new AsmInstr(AsmOp.STA, AsmMode.Absolute, 0xFF00, isVolatile: true));
        Emit(new AsmInstr(AsmOp.PLP));
    }

    private void EmitC128ComputeBankMmuByte(Expr bankExpr)
    {
        if (TryConst(bankExpr, out long b))
        {
            Emit(new AsmInstr(AsmOp.LDA, AsmMode.Immediate, (b & 1) != 0 ? 0x7F : 0x3F));
        }
        else
        {
            EmitExpr(bankExpr, C128Type.U8);
            Emit(new AsmInstr(AsmOp.AND, AsmMode.Immediate, 0x01));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
            Emit(new AsmInstr(AsmOp.ASL, AsmMode.Accumulator));
            Emit(new AsmInstr(AsmOp.ORA, AsmMode.Immediate, 0x3F));
        }
    }

    private static bool TryConst(Expr e, out long value)
    {
        if (e is IntLiteralExpr il) { value = il.Value; return true; }
        if (e is BoolLiteralExpr bl) { value = bl.Value ? 1 : 0; return true; }
        value = 0;
        return false;
    }
}
