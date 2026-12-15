using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using Tedd.Commodore.Assembler;
using Tedd.Commodore.Assembler.Cli;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Tests.Support;

namespace Tedd.Commodore.Tests.Compiler;

[TestFixture]
public class CommodoreAssemblerTests
{
    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes);

    // ------------------------------------------------------------------ C64 & C128 targets & BASIC upstart

    [Test]
    public void C64_BasicUpstart_AndBuiltInIncludes()
    {
        var result = CommodoreAssembler.Assemble("""
            .target c64
            .include <c64.inc>
            .basicupstart main

        main:
            lda #COLOR_BLACK
            sta VIC_BORDER
            sta VIC_BG0
            rts
        """);

        Assert.That(result.Target, Is.EqualTo(TargetMachine.C64));
        Assert.That(result.Origin, Is.EqualTo(0x0801));
        Assert.That(result.Labels["main"], Is.EqualTo(0x080D)); // 12-byte stub: 10 SYS 2061
        Assert.That(result.Labels["VIC_BORDER"], Is.EqualTo(0xD020));
        Assert.That(result.Labels["VIC_BG0"], Is.EqualTo(0xD021));

        // Verify BASIC stub: next line $080B, line 10, $9E "2061", $00, $00, $00
        Assert.That(result.Bytes[0..12], Is.EqualTo(new byte[]
        {
            0x0B, 0x08, 0x0A, 0x00, 0x9E,
            (byte)'2', (byte)'0', (byte)'6', (byte)'1',
            0x00, 0x00, 0x00,
        }));

        // Verify PRG header
        var prg = result.ToPrg();
        Assert.That(prg[0], Is.EqualTo(0x01));
        Assert.That(prg[1], Is.EqualTo(0x08));
        Assert.That(prg.Length, Is.EqualTo(result.Bytes.Length + 2));
    }

    [Test]
    public void C128_BasicUpstart_Banking_AndHardwareIncludes()
    {
        var result = CommodoreAssembler.Assemble("""
            .target c128
            .include <c128.inc>
            .basicupstart start

        start:
            lda #$00
            sta MMU_FF_CR
            lda #$01
            sta VIC_CLK
            jsr KERNAL_SWAPPER
            rts

            .bank 1
            * = $4000
        bank1_data:
            .byte $DE, $AD, $BE, $EF
        """);

        Assert.That(result.Target, Is.EqualTo(TargetMachine.C128));
        Assert.That(result.Origin, Is.EqualTo(0x1C01));
        Assert.That(result.Labels["start"], Is.EqualTo(0x1C0D)); // 7181
        Assert.That(result.Labels["MMU_FF_CR"], Is.EqualTo(0xFF00));
        Assert.That(result.Labels["VIC_CLK"], Is.EqualTo(0xD030));
        Assert.That(result.Labels["VDC_ADDR"], Is.EqualTo(0xD600));
        Assert.That(result.Bytes[0..12], Is.EqualTo(new byte[]
        {
            0x0B, 0x1C, 0x0A, 0x00, 0x9E,
            (byte)'7', (byte)'1', (byte)'8', (byte)'1',
            0x00, 0x00, 0x00,
        }));

        Assert.That(result.Segments, Has.Count.EqualTo(2));
        Assert.That(result.Segments[0].Bank, Is.EqualTo(0));
        Assert.That(result.Segments[1].Bank, Is.EqualTo(1));
        Assert.That(result.Segments[1].Address, Is.EqualTo(0x4000));
        Assert.That(result.Segments[1].Bytes, Is.EqualTo(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }));
    }

    [Test]
    public void KickAssemblerStyle_BasicUpstart2_And_BasicUpstart128()
    {
        var c64 = CommodoreAssembler.Assemble("BasicUpstart2(entry)\nentry: rts");
        Assert.That(c64.Origin, Is.EqualTo(0x0801));
        Assert.That(c64.Labels["entry"], Is.EqualTo(0x080D));

        var c128 = CommodoreAssembler.Assemble(".target c128\nBasicUpstart128(entry)\nentry: rts");
        Assert.That(c128.Origin, Is.EqualTo(0x1C01));
        Assert.That(c128.Labels["entry"], Is.EqualTo(0x1C0D));
    }

    // ------------------------------------------------------------------ Payloads & Relocation

    [Test]
    public void Payloads_Relocated_Emit_Xor_Slice_And_Introspection()
    {
        var result = CommodoreAssembler.Assemble("""
            * = $0810

            .payload Helper at $C000 {
            entry:
                lda #$42
                sta target
                rts
            target:
                .byte $00
            }

            main:
                lda #sizeof(Helper)
                lda #Helper.size
                lda #<Helper.start
                lda #>Helper.start
                lda #Helper[0]
                rts

            packed_raw:
                .emit Helper
            packed_xor:
                .emit Helper xor $55
            packed_slice:
                .emit Helper, 1, 2
        """);

        Assert.That(result.Payloads.ContainsKey("Helper"), Is.True);
        var helper = result.Payloads["Helper"];
        Assert.That(helper.LogicalAddress, Is.EqualTo(0xC000));
        // lda #$42 (A9 42), sta $C006 (8D 06 C0), rts (60), .byte $00 (00) => 7 bytes
        Assert.That(helper.Bytes, Is.EqualTo(new byte[] { 0xA9, 0x42, 0x8D, 0x06, 0xC0, 0x60, 0x00 }));
        Assert.That(helper.Length, Is.EqualTo(7));

        // Verify introspection constants emitted in main
        int off = 0;
        Assert.That(result.Bytes[off..11], Is.EqualTo(new byte[]
        {
            0xA9, 0x07, // sizeof(Helper)
            0xA9, 0x07, // Helper.size
            0xA9, 0x00, // <$C000
            0xA9, 0xC0, // >$C000
            0xA9, 0xA9, // Helper[0] = $A9
            0x60,       // rts
        }));

        // Verify raw emit
        int rawOff = result.Labels["packed_raw"] - result.Origin;
        Assert.That(result.Bytes[rawOff..(rawOff + 7)], Is.EqualTo(helper.Bytes));

        // Verify XOR emit
        int xorOff = result.Labels["packed_xor"] - result.Origin;
        var expectedXor = new byte[7];
        for (int i = 0; i < 7; i++) expectedXor[i] = (byte)(helper.Bytes[i] ^ 0x55);
        Assert.That(result.Bytes[xorOff..(xorOff + 7)], Is.EqualTo(expectedXor));

        // Verify slice emit (offset 1, length 2 => 0x42, 0x8D)
        int sliceOff = result.Labels["packed_slice"] - result.Origin;
        Assert.That(result.Bytes[sliceOff..(sliceOff + 2)], Is.EqualTo(new byte[] { 0x42, 0x8D }));
    }

    [Test]
    public void Payloads_Inline_FileLoaded_And_ExternalInjected()
    {
        var resolver = new InMemoryFileResolver()
            .AddBinary("sprite.bin", new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 });

        var options = new AssemblerOptions { FileResolver = resolver };
        options.ExternalPayloads["HostData"] = new byte[] { 0xAA, 0xBB, 0xCC };

        var result = CommodoreAssembler.Assemble("""
            * = $1000
            .payload FileSpr = "sprite.bin", 1, 3
            .payload inline InlineBlock {
                .byte $01, $02
            }
            .emit FileSpr
            .emit HostData
        """, options);

        Assert.That(result.Bytes, Is.EqualTo(new byte[] { 0x01, 0x02, 0x20, 0x30, 0x40, 0xAA, 0xBB, 0xCC }));
        Assert.That(result.Payloads["InlineBlock"].Bytes, Is.EqualTo(new byte[] { 0x01, 0x02 }));
        Assert.That(result.Payloads["FileSpr"].Bytes, Is.EqualTo(new byte[] { 0x20, 0x30, 0x40 }));
        Assert.That(result.Payloads["HostData"].Bytes, Is.EqualTo(new byte[] { 0xAA, 0xBB, 0xCC }));
    }

    [Test]
    public void Pseudopc_RelocatesLogicalLabelsWhileEmittingAtPhysicalPc()
    {
        var result = CommodoreAssembler.Assemble("""
            * = $1000
            start:
                .pseudopc $C000 {
                reloc_entry:
                    jmp reloc_loop
                reloc_loop:
                    rts
                }
            after:
                nop
        """);

        Assert.That(result.Labels["start"], Is.EqualTo(0x1000));
        Assert.That(result.Labels["reloc_entry"], Is.EqualTo(0xC000));
        Assert.That(result.Labels["reloc_loop"], Is.EqualTo(0xC003));
        Assert.That(result.Labels["after"], Is.EqualTo(0x1004));
        Assert.That(result.Bytes, Is.EqualTo(new byte[] { 0x4C, 0x03, 0xC0, 0x60, 0xEA }));
    }

    // ------------------------------------------------------------------ Variables, Math, Fill, Lists

    [Test]
    public void MutableVariables_MathFunctions_Lists_And_SineFill()
    {
        var result = CommodoreAssembler.Assemble("""
            * = $2000
            .var acc = 10
            acc += 5
            acc *= 2
            acc -= 3
            acc++
            .var arr = [1, 2, 4, 8]
            .byte acc, arr[2], arr.size, round(sin(PI / 2) * 100)

            sintab:
                .fill 4, round(128 + 127 * sin(2 * PI * i / 4))
        """);

        // acc = ((10+5)*2 - 3) + 1 = 28
        // sintab: i=0 -> 128, i=1 -> 255, i=2 -> 128, i=3 -> 1
        Assert.That(result.Bytes, Is.EqualTo(new byte[] { 28, 4, 4, 100, 128, 255, 128, 1 }));
    }

    // ------------------------------------------------------------------ Macros, Functions, Loops, Conditionals

    [Test]
    public void Macros_Functions_Loops_And_Conditionals()
    {
        var options = new AssemblerOptions();
        options.Defines["FAST"] = 1;

        var result = CommodoreAssembler.Assemble("""
            * = $1000

            .function square(n) {
                .var r = n * n
                .return r
            }

            .macro SetBorder(col) {
                lda #col
                sta $D020
            .done:
                nop
            }

            .if defined(FAST) {
                SetBorder(0)
                SetBorder(1)
            } .else {
                brk
            }

            .for i = 0 to 3 {
                .byte square(i)
            }

            .for (var k = 10, k > 7, k--) {
                .byte k
            }

            .var w = 1
            .while w < 8 {
                .byte w
                w *= 2
            }

            .rept 3, idx {
                .byte $F0 + idx
            }
        """, options);

        Assert.That(result.Bytes, Is.EqualTo(new byte[]
        {
            0xA9, 0x00, 0x8D, 0x20, 0xD0, 0xEA, // SetBorder(0)
            0xA9, 0x01, 0x8D, 0x20, 0xD0, 0xEA, // SetBorder(1)
            0, 1, 4, 9,                          // square(0..3)
            10, 9, 8,                            // paren for
            1, 2, 4,                             // while
            0xF0, 0xF1, 0xF2,                    // rept
        }));
    }

    // ------------------------------------------------------------------ Scopes, Local & Anonymous Labels, Structs, Enums

    [Test]
    public void Scopes_LocalLabels_AnonymousLabels_Structs_And_Enums()
    {
        var result = CommodoreAssembler.Assemble("""
            * = $1000

            .enum State {
                Idle,
                Running = 5,
                Paused
            }

            .struct Actor {
                x .byte
                y .byte
                ptr .word
            }

            .scope Player {
            update:
                lda #State.Running
                ldx #Actor.ptr
                ldy #Actor.size
            .loop:
                dex
                bne .loop
                rts
            }

            main:
                jsr Player.update
            !:  inx
                bne !-
                beq !+
                nop
            !:  rts
        """);

        Assert.That(result.Labels["State.Idle"], Is.EqualTo(0));
        Assert.That(result.Labels["State.Running"], Is.EqualTo(5));
        Assert.That(result.Labels["State.Paused"], Is.EqualTo(6));
        Assert.That(result.Labels["Actor.x"], Is.EqualTo(0));
        Assert.That(result.Labels["Actor.y"], Is.EqualTo(1));
        Assert.That(result.Labels["Actor.ptr"], Is.EqualTo(2));
        Assert.That(result.Labels["Actor.size"], Is.EqualTo(4));
        Assert.That(result.Labels["Player.update"], Is.EqualTo(0x1000));

        // Verify main anonymous branches
        int mainOff = result.Labels["main"] - 0x1000;
        // jsr $1000 (20 00 10), inx (E8), bne -3 (D0 FD), beq +1 (F0 01), nop (EA), rts (60)
        Assert.That(result.Bytes[mainOff..], Is.EqualTo(new byte[]
        {
            0x20, 0x00, 0x10,
            0xE8,
            0xD0, 0xFD,
            0xF0, 0x01,
            0xEA,
            0x60,
        }));
    }

    // ------------------------------------------------------------------ Zero-Page Convergence, Virtual Segments, Encodings, Directives

    [Test]
    public void ForwardZeroPageConvergence_And_VirtualZpSegment()
    {
        var result = CommodoreAssembler.Assemble("""
            .segment CODE, start=$1000
                lda zp_counter
                sta.a zp_counter
                rts

            .zp $FB
            zp_counter: .res 1
        """);

        // Multi-pass converges: lda zp_counter shrinks to ZP (A5 FB), while sta.a stays Absolute (8D FB 00)!
        Assert.That(result.Bytes, Is.EqualTo(new byte[] { 0xA5, 0xFB, 0x8D, 0xFB, 0x00, 0x60 }));
        Assert.That(result.Labels["zp_counter"], Is.EqualTo(0xFB));
    }

    [Test]
    public void TextEncodings_Align_Pad_Lobytes_Hibytes_Assert_Print()
    {
        var result = CommodoreAssembler.Assemble("""
            * = $1000
            .petscii "ab"
            .screencode "ab"
            .align 8, $EA
            aligned:
            .lobytes $1234, $ABCD
            .hibytes $1234, $ABCD
            .assert aligned == $1008, "aligned must be at $1008"
            .print "Aligned at ", hex(aligned, 4)
        """);

        Assert.That(result.Labels["aligned"], Is.EqualTo(0x1008));
        Assert.That(result.Bytes[0..2], Is.EqualTo(new byte[] { 0x41, 0x42 })); // PETSCII 'a', 'b'
        Assert.That(result.Bytes[2..4], Is.EqualTo(new byte[] { 0x01, 0x02 })); // ScreenCode 'a', 'b'
        Assert.That(result.Bytes[4..8], Is.EqualTo(new byte[] { 0xEA, 0xEA, 0xEA, 0xEA }));
        Assert.That(result.Bytes[8..12], Is.EqualTo(new byte[] { 0x34, 0xCD, 0x12, 0xAB }));
        Assert.That(result.Messages, Is.EqualTo(new[] { "Aligned at $1008" }));
    }

    [Test]
    public void IllegalOpcodes_CanBeDisabled()
    {
        var ok = CommodoreAssembler.Assemble("lax $10\nslo $20");
        Assert.That(ok.Bytes, Is.EqualTo(new byte[] { 0xA7, 0x10, 0x07, 0x20 }));

        var ex = Assert.Throws<AssemblerException>(() => CommodoreAssembler.Assemble(".illegal off\nlax $10"));
        Assert.That(ex!.Detail, Does.Contain("Illegal"));
    }

    [Test]
    public void FailedAssert_ThrowsAssemblerException()
    {
        var ex = Assert.Throws<AssemblerException>(() => CommodoreAssembler.Assemble("* = $1000\n.assert 1 == 2, \"math broke\""));
        Assert.That(ex!.Detail, Does.Contain("math broke"));
    }

    // ------------------------------------------------------------------ Output Writers (CRT, Intel HEX, VICE, Listing)

    [Test]
    public void OutputWriters_ProduceValidCrt_Hex_Vice_And_Listing()
    {
        var result = CommodoreAssembler.Assemble("""
            * = $8000
            start:
                lda #$01
                sta $D020
                rts
        """);

        var crt = result.ToCrt("TEST CART");
        Assert.That(crt.Length, Is.EqualTo(64 + 16 + 8192));
        Assert.That(Encoding.ASCII.GetString(crt, 0, 16), Is.EqualTo("C64 CARTRIDGE   "));
        Assert.That(Encoding.ASCII.GetString(crt, 64, 4), Is.EqualTo("CHIP"));
        Assert.That(crt[80..86], Is.EqualTo(result.Bytes));

        var hex = result.ToIntelHex();
        Assert.That(hex, Does.StartWith(":06800000A9018D20D060"));
        Assert.That(hex, Does.Contain(":00000001FF"));

        var vice = result.ToViceLabels();
        Assert.That(vice, Does.Contain("al C:8000 .start"));

        var listing = result.ToListing();
        Assert.That(listing, Does.Contain("00:$8000  A9 01"));
    }

    // ------------------------------------------------------------------ End-to-End Execution on Real 6502 CPU

    [Test]
    public void EndToEnd_AssembledPayloadProgram_ExecutesCorrectlyOn6502Cpu()
    {
        // Assemble a program with a relocated payload at $C000:
        // Main copies the payload from payload_src to $C000, calls $C000, which sums a 4-byte table into $0200.
        var result = CommodoreAssembler.Assemble("""
            * = $1000

            .payload Worker at $C000 {
            run:
                ldx #0
                lda #0
                clc
            .sum:
                adc table,x
                inx
                cpx #4
                bne .sum
                sta $0200
                rts
            table:
                .for i = 1 to 4 {
                    .byte i * 10
                }
            }

            main:
                ldx #0
            .copy:
                lda payload_src,x
                sta Worker.start,x
                inx
                cpx #sizeof(Worker)
                bne .copy
                jsr Worker.start
            done:
                nop

            payload_src:
                .emit Worker
        """);

        var host = new CpuTestHost();
        result.CopyTo(host.Ram);
        host.Cpu.PC = 0x1000;
        host.RunUntilPc(result.Labels["done"], maxCycles: 10_000);

        // 10 + 20 + 30 + 40 = 100 ($64)
        Assert.That(host.Ram[0x0200], Is.EqualTo(100));
    }

    // ------------------------------------------------------------------ CLI Utility Tests

    [Test]
    public void Cli_AssemblesPrg_Listing_Symbols_Vice_And_DumpsPayloads()
    {
        string tempDir = Path.Combine(@"D:\Workspaces\AI\c64asm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string asmPath = Path.Combine(tempDir, "demo.asm");
            string prgPath = Path.Combine(tempDir, "demo.prg");
            string lstPath = Path.Combine(tempDir, "demo.lst");
            string symPath = Path.Combine(tempDir, "demo.sym");
            string vsPath = Path.Combine(tempDir, "demo.vs");
            string payloadDir = Path.Combine(tempDir, "payloads");

            File.WriteAllText(asmPath, """
                .target c64
                .include <c64.inc>
                .basicupstart main

                .payload Music at $C000 {
                    .byte $11, $22, $33, $44
                }

            main:
                lda #START_COLOR
                sta VIC_BORDER
                rts
            """);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CliRunner.Run(new[]
            {
                asmPath,
                "-o", prgPath,
                "-D", "START_COLOR=6",
                "-l", lstPath,
                "-s", symPath,
                "--vice-labels", vsPath,
                "--dump-payloads", payloadDir,
                "-v",
            }, stdout, stderr);

            Assert.That(exit, Is.EqualTo(0), stderr.ToString());
            Assert.That(File.Exists(prgPath), Is.True);
            Assert.That(File.Exists(lstPath), Is.True);
            Assert.That(File.Exists(symPath), Is.True);
            Assert.That(File.Exists(vsPath), Is.True);
            Assert.That(File.ReadAllBytes(Path.Combine(payloadDir, "Music.bin")), Is.EqualTo(new byte[] { 0x11, 0x22, 0x33, 0x44 }));
            Assert.That(File.ReadAllText(vsPath), Does.Contain(".main"));
            Assert.That(stdout.ToString(), Does.Contain("Target:   C64"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // ------------------------------------------------------------------ C / KickAssembler '#' Preprocessor Directives

    [Test]
    public void HashPreprocessor_Define_Undef_FunctionMacros_And_Conditionals()
    {
        var result = CommodoreAssembler.Assemble("""
            #include <c64.inc>
            * = $1000

            #define FEATURE_A
            #define VALUE 10
            #define MASK (1 << 3)
            #define ADD(a, b) ((a) + (b))
            #define MULTI_EXPR (1 + \
                                2 + \
                                3)
            #define SET_BORDER(col) {
                lda #col
                sta VIC_BORDER
            }
            #define CLEAR_C clc

            #ifdef FEATURE_A
                lda #VALUE
            #else
                brk
            #endif

            #undef VALUE
            #ifndef VALUE
                #define VALUE 20
            #endif

            #if VALUE == 10
                brk
            #elif VALUE == 20
                lda #VALUE
            #else
                brk
            #endif

                lda #MASK
                lda #ADD(3, 4)
                lda #MULTI_EXPR
                CLEAR_C
                SET_BORDER(COLOR_BLUE)
                rts
        """);

        Assert.That(result.Bytes, Is.EqualTo(new byte[]
        {
            0xA9, 10,                // lda #10
            0xA9, 20,                // lda #20 (after #undef + #define)
            0xA9, 8,                 // lda #(1 << 3)
            0xA9, 7,                 // lda #ADD(3, 4)
            0xA9, 6,                 // lda #(1+2+3) with line continuation
            0x18,                    // clc (CLEAR_C)
            0xA9, 6, 0x8D, 0x20, 0xD0, // SET_BORDER(COLOR_BLUE)
            0x60,                    // rts
        }));
    }

    [Test]
    public void HashPreprocessor_Include_ImportOnce_PragmaOnce_Error_And_Warning()
    {
        var resolver = new InMemoryFileResolver()
            .AddText("once_a.inc", """
                #pragma once
                .byte $AA
            """)
            .AddText("once_b.inc", """
                #importonce
                .byte $BB
            """);

        var options = new AssemblerOptions { FileResolver = resolver };

        var result = CommodoreAssembler.Assemble("""
            * = $1000
            #region Data
            #include "once_a.inc"
            #include "once_a.inc"
            #import "once_b.inc"
            #import "once_b.inc"
            #warning Heads up unquoted warning
            #endregion
        """, options);

        // Each file included twice, but emitted only once due to #pragma once / #importonce
        Assert.That(result.Bytes, Is.EqualTo(new byte[] { 0xAA, 0xBB }));
        Assert.That(result.Diagnostics, Has.Count.EqualTo(1));
        Assert.That(result.Diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
        Assert.That(result.Diagnostics[0].Message, Is.EqualTo("Heads up unquoted warning"));

        var ex = Assert.Throws<AssemblerException>(() => CommodoreAssembler.Assemble("#error Unsupported platform"));
        Assert.That(ex!.Detail, Is.EqualTo("Unsupported platform"));
    }

    // ------------------------------------------------------------------ Exhaustive 256-Opcode & Illegal Opcode Verification

    [Test]
    public void All256Opcodes_MatchCpu6502_AssembleToExactByte_AndRespectIllegalFlag()
    {
        int documentedCount = 0;
        int illegalCount = 0;

        for (int op = 0; op < 256; op++)
        {
            byte b = (byte)op;
            var asmInfo = OpcodeTable.GetByByte(b);
            var cpuInfo = Cpu6502.GetOpcodeInfo(b);

            Assert.That(asmInfo.Opcode, Is.EqualTo(b));
            Assert.That(asmInfo.Mnemonic, Is.EqualTo(cpuInfo.Mnemonic), $"Opcode ${b:X2} mnemonic mismatch");
            Assert.That((int)asmInfo.Mode, Is.EqualTo((int)cpuInfo.Mode), $"Opcode ${b:X2} mode mismatch");
            Assert.That(asmInfo.Length, Is.EqualTo(cpuInfo.Length), $"Opcode ${b:X2} length mismatch");
            Assert.That(asmInfo.IsIllegal, Is.EqualTo(cpuInfo.Illegal), $"Opcode ${b:X2} illegal flag mismatch");

            if (asmInfo.IsIllegal) illegalCount++; else documentedCount++;

            // Pick exact mnemonic (using explicit variant for duplicate illegal opcodes)
            string mnemonic = asmInfo.Mnemonic;
            if (b == 0xEB) mnemonic = "USBC";
            else if (b == 0x2B) mnemonic = "ANC2";
            else if (asmInfo.IsIllegal && asmInfo.Mnemonic == "NOP") mnemonic = $"NOP{b:X2}";
            else if (asmInfo.IsIllegal && asmInfo.Mnemonic == "JAM") mnemonic = $"JAM{b:X2}";

            string operand = asmInfo.Mode switch
            {
                Tedd.Commodore.Assembler.AddressingMode.Implied => "",
                Tedd.Commodore.Assembler.AddressingMode.Accumulator => "A",
                Tedd.Commodore.Assembler.AddressingMode.Immediate => "#$12",
                Tedd.Commodore.Assembler.AddressingMode.ZeroPage => "$12",
                Tedd.Commodore.Assembler.AddressingMode.ZeroPageX => "$12,X",
                Tedd.Commodore.Assembler.AddressingMode.ZeroPageY => "$12,Y",
                Tedd.Commodore.Assembler.AddressingMode.Absolute => "$1234",
                Tedd.Commodore.Assembler.AddressingMode.AbsoluteX => "$1234,X",
                Tedd.Commodore.Assembler.AddressingMode.AbsoluteY => "$1234,Y",
                Tedd.Commodore.Assembler.AddressingMode.Indirect => "($1234)",
                Tedd.Commodore.Assembler.AddressingMode.IndirectX => "($12,X)",
                Tedd.Commodore.Assembler.AddressingMode.IndirectY => "($12),Y",
                Tedd.Commodore.Assembler.AddressingMode.Relative => "$1010",
                _ => throw new InvalidOperationException(),
            };

            string line = operand.Length == 0 ? mnemonic : $"{mnemonic} {operand}";
            var res = CommodoreAssembler.Assemble($"* = $1000\n{line}");

            Assert.That(res.Bytes.Length, Is.EqualTo(asmInfo.Length), $"${b:X2} ({line}) length");
            Assert.That(res.Bytes[0], Is.EqualTo(b), $"${b:X2} ({line}) must assemble to exact opcode byte");

            // Round-trip through Emulator Disassembler
            var (disasm, disLen) = Disassembler.Disassemble(a => a - 0x1000 < res.Bytes.Length ? res.Bytes[a - 0x1000] : (byte)0, 0x1000);
            Assert.That(disLen, Is.EqualTo(asmInfo.Length), $"${b:X2} disassembler length");
            Assert.That(disasm, Does.StartWith(cpuInfo.Mnemonic), $"${b:X2} disassembler mnemonic");

            // Verify .illegal off rejects every illegal opcode and allows every documented opcode
            if (asmInfo.IsIllegal)
            {
                Assert.Throws<AssemblerException>(() => CommodoreAssembler.Assemble($".illegal off\n* = $1000\n{line}"),
                    $"Illegal opcode ${b:X2} ({line}) must be rejected when .illegal off");
            }
            else
            {
                var docRes = CommodoreAssembler.Assemble($".illegal off\n* = $1000\n{line}");
                Assert.That(docRes.Bytes[0], Is.EqualTo(b));
            }
        }

        Assert.That(documentedCount, Is.EqualTo(151));
        Assert.That(illegalCount, Is.EqualTo(105));
    }

    [Test]
    public void IllegalOpcodeAliases_AndExactDuplicateVariants()
    {
        var result = CommodoreAssembler.Assemble("""
            * = $1000
            usbc #$12       ; EB 12 (undocumented SBC, NOT E9)
            sbc2 #$34       ; EB 34
            anc  #$55       ; 0B 55
            aac  #$55       ; 0B 55
            anc2 #$55       ; 2B 55
            aax  $10        ; 87 10 (SAX zp)
            aso  $10        ; 07 10 (SLO zp)
            lse  $10        ; 47 10 (SRE zp)
            dcm  $10        ; C7 10 (DCP zp)
            isb  $10        ; E7 10 (ISC zp)
            xaa  #$01       ; 8B 01 (ANE)
            axs  #$02       ; CB 02 (SBX)
            asr  #$04       ; 4B 04 (ALR)
            lar  $1234,y    ; BB 34 12 (LAS)
            ahx  $1234,y    ; 9F 34 12 (SHA)
            sxa  $1234,y    ; 9E 34 12 (SHX)
            sya  $1234,x    ; 9C 34 12 (SHY)
            shs  $1234,y    ; 9B 34 12 (TAS)
            dop  #$FF       ; 80 FF (NOP imm)
            top  $1234      ; 0C 34 12 (NOP abs)
            nopfa           ; FA (illegal implied NOP)
            jamf2           ; F2 (illegal JAM variant)
        """);

        Assert.That(result.Bytes, Is.EqualTo(new byte[]
        {
            0xEB, 0x12,
            0xEB, 0x34,
            0x0B, 0x55,
            0x0B, 0x55,
            0x2B, 0x55,
            0x87, 0x10,
            0x07, 0x10,
            0x47, 0x10,
            0xC7, 0x10,
            0xE7, 0x10,
            0x8B, 0x01,
            0xCB, 0x02,
            0x4B, 0x04,
            0xBB, 0x34, 0x12,
            0x9F, 0x34, 0x12,
            0x9E, 0x34, 0x12,
            0x9C, 0x34, 0x12,
            0x9B, 0x34, 0x12,
            0x80, 0xFF,
            0x0C, 0x34, 0x12,
            0xFA,
            0xF2,
        }));
    }

    [Test]
    public void EndToEnd_IllegalOpcodes_ExecuteCorrectlyOn6502Cpu()
    {
        var result = CommodoreAssembler.Assemble("""
            * = $1000
                lda #$15
                sta $20
                lax $20         ; A = X = $15
                sax $21         ; [$21] = A & X = $15
                slo $20         ; [$20] = $2A, A = $15 | $2A = $3F
                alr #$FE        ; A = ($3F & $FE) >> 1 = $1F
                sec
                usbc #$0F       ; A = $1F - $0F = $10
                sbx #$05        ; X = (A & X) - 5 = ($10 & $15) - 5 = $10 - 5 = $0B
                nop1a           ; 1-byte illegal NOP
                dop #$99        ; 2-byte illegal NOP
                top $1234       ; 3-byte illegal NOP
            done:
                nop
        """);

        var host = new CpuTestHost();
        result.CopyTo(host.Ram);
        host.Cpu.PC = 0x1000;
        host.RunUntilPc(result.Labels["done"], maxCycles: 1000);

        Assert.That(host.Ram[0x20], Is.EqualTo(0x2A));
        Assert.That(host.Ram[0x21], Is.EqualTo(0x15));
        Assert.That(host.Cpu.A, Is.EqualTo(0x10));
        Assert.That(host.Cpu.X, Is.EqualTo(0x0B));
    }
}
