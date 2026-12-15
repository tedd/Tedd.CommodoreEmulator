using System;
using System.Linq;
using NUnit.Framework;
using Tedd.Commodore.C128Compiler;
using Tedd.Commodore.Tests.Support;

namespace Tedd.Commodore.Tests.C128Compiler;

[TestFixture]
public sealed class InlineAssemblerTests
{
    private static (CpuTestHost Host, CompilerResult Result) CompileAndRun(
        string source,
        TargetPlatform target = TargetPlatform.C128,
        Action<CpuTestHost>? preSetup = null,
        int maxCycles = 2_000_000)
    {
        var options = new CompilerOptions
        {
            Target = target,
            EmitBasicStub = false
        };
        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(source, options);
        Assert.That(result.Success, Is.True, $"Compilation failed:\n{result.FormatDiagnostics(source)}");

        var host = new CpuTestHost();
        Array.Copy(result.MachineCode, 0, host.Ram, result.EntryPoint, result.MachineCode.Length);
        preSetup?.Invoke(host);

        const ushort harness = 0x0200;
        host.Ram[harness + 0] = 0x20; // JSR entry
        host.Ram[harness + 1] = (byte)(result.EntryPoint & 0xFF);
        host.Ram[harness + 2] = (byte)(result.EntryPoint >> 8);
        host.Ram[harness + 3] = 0x4C; // JMP $0203 (trap)
        host.Ram[harness + 4] = (byte)((harness + 3) & 0xFF);
        host.Ram[harness + 5] = (byte)((harness + 3) >> 8);

        host.Cpu.S = 0xFF;
        host.Cpu.PC = harness;
        host.RunUntilJamOrTrap(maxCycles);
        Assert.That(host.TrappedPc, Is.EqualTo(harness + 3),
            $"Program did not return cleanly.\nRegisters: {host.Registers()}\nAssembly:\n{result.AssemblyListing}");

        return (host, result);
    }

    [Test]
    public void AsmBlock_LabelsLoopsBranchesAndComments_ExecutesOn8502()
    {
        const string src = """
            void main() {
                asm {
                    ; Fill $3000..$3007 with values 1..8
                    ldx #$00
                fill_loop:
                    txa
                    clc
                    adc #$01
                    sta $3000,x
                    inx
                    cpx #$08
                    bne fill_loop
                }
            }
            """;

        var (host, result) = CompileAndRun(src);
        for (int i = 0; i < 8; i++)
            Assert.That(host.Ram[0x3000 + i], Is.EqualTo(i + 1));
        Assert.That(result.AssemblyListing, Does.Contain("inline asm"));
    }

    [Test]
    public void AsmStringSyntax_MultiLineAndMultipleArgs_ExecutesAccurately()
    {
        const string src = """
            void main() {
                asm("lda #$12", "sta $3000");
                asm("ldx #$34\nstx $3001");
            }
            """;

        var (host, _) = CompileAndRun(src);
        Assert.That(host.Ram[0x3000], Is.EqualTo(0x12));
        Assert.That(host.Ram[0x3001], Is.EqualTo(0x34));
    }

    [Test]
    public void AsmBlock_AccessesLocalsParametersGlobalsZeroPageConstantsAndArrays()
    {
        const string src = """
            const byte OFFSET = 5;
            const byte lut[] = { 10, 20, 30, 40 };
            zeropage byte zp_acc = 0;
            volatile byte out_res @ 0x3010;
            volatile byte out_arr @ 0x3011;

            noinline byte compute_asm(byte param) {
                byte local_tmp = 0;
                asm {
                    lda param
                    clc
                    adc #OFFSET
                    sta local_tmp
                    sta zp_acc
                    ldx #$02
                    lda lut,x
                    sta out_arr
                }
                return local_tmp;
            }

            void main() {
                byte r = compute_asm(12); // 12 + 5 = 17
                out_res = r + zp_acc;     // 17 + 17 = 34
            }
            """;

        var (host, result) = CompileAndRun(src);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0x3010], Is.EqualTo(34));
            Assert.That(host.Ram[0x3011], Is.EqualTo(30)); // lut[2]
            // Static analysis must NOT warn that local_tmp / param / lut are unused
            Assert.That(result.Warnings, Is.Empty, result.FormatDiagnostics(src));
        });
    }

    [Test]
    public void AsmBlock_ForLoopAndNestedBraces_HandledByCommodoreAssembler()
    {
        const string src = """
            void main() {
                asm {
                    .for i = 0 to 3 {
                        lda #(i * 10 + 1)
                        sta $3020 + i
                    }
                }
            }
            """;

        var (host, _) = CompileAndRun(src, TargetPlatform.C64);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0x3020], Is.EqualTo(1));
            Assert.That(host.Ram[0x3021], Is.EqualTo(11));
            Assert.That(host.Ram[0x3022], Is.EqualTo(21));
            Assert.That(host.Ram[0x3023], Is.EqualTo(31));
        });
    }

    [Test]
    public void AsmBlock_MacrosAndDataTables_AssembledByCommodoreAssembler()
    {
        const string src = """
            void main() {
                asm {
                    .macro StoreVal(addr, val) {
                        lda #val
                        sta addr
                    }

                    StoreVal($3030, $AA)
                    StoreVal($3031, $55)

                    ldx #$02
                    lda my_data,x
                    sta $3032
                    jmp done_inline
                my_data:
                    .byte $11, $22, $33, $44
                done_inline:
                }
            }
            """;

        var (host, _) = CompileAndRun(src, TargetPlatform.C128);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0x3030], Is.EqualTo(0xAA));
            Assert.That(host.Ram[0x3031], Is.EqualTo(0x55));
            Assert.That(host.Ram[0x3032], Is.EqualTo(0x33));
        });
    }

    [Test]
    public void TopLevelAsmSubroutine_And_CallingCFunctionFromAsm()
    {
        const string src = """
            volatile byte out0 @ 0x3040;
            volatile byte out1 @ 0x3041;

            noinline void set_from_c() {
                out1 = 0x99;
            }

            asm {
            custom_sub:
                lda #$42
                sta $3040
                rts
            }

            void main() {
                asm {
                    jsr custom_sub
                    jsr set_from_c
                }
            }
            """;

        var (host, _) = CompileAndRun(src, TargetPlatform.C64);
        Assert.That(host.Ram[0x3040], Is.EqualTo(0x42));
        Assert.That(host.Ram[0x3041], Is.EqualTo(0x99));
    }

    [Test]
    public void AsmBlock_BuiltInAssemblerIncludes_WorkForC64AndC128()
    {
        const string c64Src = """
            void main() {
                asm {
                    .include <c64.inc>
                    lda #$06
                    sta VIC_BORDER
                }
            }
            """;
        var (host64, _) = CompileAndRun(c64Src, TargetPlatform.C64);
        Assert.That(host64.Ram[0xD020], Is.EqualTo(6));

        const string c128Src = """
            void main() {
                asm {
                    .include <c128.inc>
                    lda #$01
                    sta $D030
                }
            }
            """;
        var (host128, _) = CompileAndRun(c128Src, TargetPlatform.C128);
        Assert.That(host128.Ram[0xD030], Is.EqualTo(1));
    }

    [Test]
    public void AsmBlock_InsideHardwareEventHandler_ExecutesOnIrq()
    {
        const string src = """
            volatile byte irq_flag @ 0x3050;

            on raster(80) {
                asm {
                    inc irq_flag
                    lda #$07
                    sta $D020
                }
            }

            void main() {
                irq_flag = 0;
            }
            """;

        var (host, result) = CompileAndRun(src, TargetPlatform.C64);
        ushort irqHandler = (ushort)(host.Ram[0x0314] | (host.Ram[0x0315] << 8));
        Assert.That(irqHandler, Is.EqualTo(result.Symbols["__irq_handler"]));

        const ushort trap = 0x0203;
        host.Ram[0xD019] = 0x01;
        host.Ram[0xD012] = 80;
        host.Ram[0x0100 + host.Cpu.S--] = (byte)(trap >> 8);
        host.Ram[0x0100 + host.Cpu.S--] = (byte)(trap & 0xFF);
        host.Ram[0x0100 + host.Cpu.S--] = host.Cpu.P;
        host.Cpu.PC = irqHandler;
        host.RunUntilJamOrTrap(100_000);

        Assert.That(host.Ram[0x3050], Is.EqualTo(1));
        Assert.That(host.Ram[0xD020], Is.EqualTo(7));
    }

    [Test]
    public void AsmBlock_InvalidMnemonicOrUndefinedSymbol_ReportsDescriptiveDiagnostic()
    {
        const string badMnemonic = """
            void main() {
                asm {
                    xyz #$01
                }
            }
            """;
        var r1 = Tedd.Commodore.C128Compiler.C128Compiler.Compile(badMnemonic);
        Assert.That(r1.Success, Is.False);
        Assert.That(r1.Errors.Any(e => e.Code == "C128E404"), Is.True);
        Assert.That(r1.FormatDiagnostics(badMnemonic), Does.Contain("Inline assembler error"));

        const string badSymbol = """
            void main() {
                asm {
                    lda nonexistent_symbol_xyz
                }
            }
            """;
        var r2 = Tedd.Commodore.C128Compiler.C128Compiler.Compile(badSymbol);
        Assert.That(r2.Success, Is.False);
        Assert.That(r2.Errors.Any(e => e.Code == "C128E404"), Is.True);
    }

    [Test]
    public void AsmBlock_UnterminatedBlock_ReportsLexerError()
    {
        const string unterminated = """
            void main() {
                asm {
                    nop
            """;
        var r = Tedd.Commodore.C128Compiler.C128Compiler.Compile(unterminated);
        Assert.That(r.Success, Is.False);
        Assert.That(r.Errors.Any(e => e.Code == "C128E021"), Is.True);
    }

    [Test]
    public void AsmBlock_IndirectZeroPageAddressing_WorksWithCVariables()
    {
        const string src = """
            zeropage word ptr = 0x3060;
            void main() {
                asm {
                    ldy #$00
                    lda #$5A
                    sta (ptr),y
                    iny
                    lda #$A5
                    sta (ptr),y
                }
            }
            """;

        var (host, _) = CompileAndRun(src, TargetPlatform.C64);
        Assert.That(host.Ram[0x3060], Is.EqualTo(0x5A));
        Assert.That(host.Ram[0x3061], Is.EqualTo(0xA5));
    }
}
