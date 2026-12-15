using System;
using System.IO;
using NUnit.Framework;
using Tedd.Commodore.C128Compiler;
using Tedd.Commodore.C128Compiler.Cli;
using Tedd.Commodore.Emulator.Bus;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Tests.Support;

namespace Tedd.Commodore.Tests.C128Compiler;

[TestFixture]
public sealed class RawMemoryAndCliTests
{
    /// <summary>
    /// A 128KB banked bus modeling C128 MMU $FF00 bank switching (with $0000-$1FFF common RAM)
    /// and C64 6510 PLA $01 ROM/RAM switching at $E000-$FFFF.
    /// </summary>
    private sealed class FullMemoryTestBus : IBus
    {
        public readonly byte[] Bank0 = new byte[0x10000];
        public readonly byte[] Bank1 = new byte[0x10000];
        public byte MmuCr = 0x00;
        public byte C64Pla = 0x37;
        public bool EmulateC64KernalRom;

        public byte Read(ushort address)
        {
            if (address == 0xFF00) return MmuCr;
            if (address == 0x0001 && EmulateC64KernalRom) return C64Pla;
            if (EmulateC64KernalRom && address >= 0xE000 && (C64Pla & 0x02) != 0)
                return 0xEE; // Simulated KERNAL ROM byte when HIRAM=1
            if (address >= 0x2000 && (MmuCr & 0x40) != 0)
                return Bank1[address];
            return Bank0[address];
        }

        public void Write(ushort address, byte value)
        {
            if (address == 0xFF00) { MmuCr = value; return; }
            if (address == 0x0001 && EmulateC64KernalRom) { C64Pla = value; return; }
            if (address >= 0x2000 && (MmuCr & 0x40) != 0)
                Bank1[address] = value;
            else
                Bank0[address] = value;
        }

        public byte Peek(ushort address) => Read(address);
    }

    private static (FullMemoryTestBus Bus, Cpu6502 Cpu, CompilerResult Result) RunOnFullMemoryBus(
        string source,
        TargetPlatform target,
        Action<FullMemoryTestBus>? setup = null)
    {
        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(source, new CompilerOptions
        {
            Target = target,
            BaseAddress = 0x1300,
            EmitBasicStub = false
        });
        Assert.That(result.Success, Is.True, $"Compilation failed:\n{result.FormatDiagnostics(source)}");

        var bus = new FullMemoryTestBus();
        Array.Copy(result.MachineCode, 0, bus.Bank0, result.EntryPoint, result.MachineCode.Length);
        setup?.Invoke(bus);

        const ushort harness = 0x0200;
        bus.Bank0[harness + 0] = 0x20;
        bus.Bank0[harness + 1] = (byte)(result.EntryPoint & 0xFF);
        bus.Bank0[harness + 2] = (byte)(result.EntryPoint >> 8);
        bus.Bank0[harness + 3] = 0x4C;
        bus.Bank0[harness + 4] = (byte)((harness + 3) & 0xFF);
        bus.Bank0[harness + 5] = (byte)((harness + 3) >> 8);

        var cpu = new Cpu6502(bus) { S = 0xFF, PC = harness };
        int cycles = 0, lastPc = -1;
        while (cycles < 2_000_000)
        {
            cpu.Clock();
            cycles++;
            if (cpu.AtInstructionBoundary)
            {
                if (cpu.PC == lastPc) break;
                lastPc = cpu.PC;
            }
        }
        Assert.That(cpu.PC, Is.EqualTo(harness + 3),
            $"Program did not return cleanly (PC=${cpu.PC:X4}).\nAssembly:\n{result.AssemblyListing}");
        return (bus, cpu, result);
    }

    [Test]
    public void Full64KB_Peek16Poke16MemsetMemcpy_WorksAcrossPages()
    {
        const string src = """
            void main() {
                // Direct 16-bit raw memory access anywhere in $0000-$FFFF
                poke16(0xC800, 0xBEEF);
                ushort v = peek16(0xC800);
                poke16(0xFF10, v);

                // Multi-page memset (300 bytes across $4000-$412B)
                memset(0x4000, 0x5A, 300);

                // Multi-page memcpy (270 bytes from $4000 to $5000)
                poke(0x4000, 0x11);
                poke(0x410D, 0x99);
                memcpy(0x5000, 0x4000, 270);
            }
            """;

        var (bus, _, _) = RunOnFullMemoryBus(src, TargetPlatform.C64);
        Assert.Multiple(() =>
        {
            Assert.That(bus.Bank0[0xC800], Is.EqualTo(0xEF));
            Assert.That(bus.Bank0[0xC801], Is.EqualTo(0xBE));
            Assert.That(bus.Bank0[0xFF10], Is.EqualTo(0xEF));
            Assert.That(bus.Bank0[0xFF11], Is.EqualTo(0xBE));
            Assert.That(bus.Bank0[0x4001], Is.EqualTo(0x5A));
            Assert.That(bus.Bank0[0x412B], Is.EqualTo(0x5A));
            Assert.That(bus.Bank0[0x412C], Is.EqualTo(0x00));
            Assert.That(bus.Bank0[0x5000], Is.EqualTo(0x11));
            Assert.That(bus.Bank0[0x5080], Is.EqualTo(0x5A));
            Assert.That(bus.Bank0[0x510D], Is.EqualTo(0x99));
            Assert.That(bus.Bank0[0x510E], Is.EqualTo(0x00));
        });
    }

    [Test]
    public void C128_Full128KBBankedRawMemoryAccess_ReadsAndWritesBothBanks()
    {
        const string src = """
            volatile byte out_b0 @ 0x1E00;
            volatile byte out_b1 @ 0x1E01;
            volatile ushort out_w1 @ 0x1E02;

            void main() {
                poke_bank(0, 0x6000, 0xAA);
                poke_bank(1, 0x6000, 0x55);
                poke16_bank(1, 0x6010, 0x1234);

                out_b0 = peek_bank(0, 0x6000);
                out_b1 = peek_bank(1, 0x6000);
                out_w1 = peek16_bank(1, 0x6010);
            }
            """;

        var (bus, _, _) = RunOnFullMemoryBus(src, TargetPlatform.C128, b => b.MmuCr = 0x00);
        Assert.Multiple(() =>
        {
            Assert.That(bus.Bank0[0x6000], Is.EqualTo(0xAA));
            Assert.That(bus.Bank1[0x6000], Is.EqualTo(0x55));
            Assert.That(bus.Bank0[0x1E00], Is.EqualTo(0xAA));
            Assert.That(bus.Bank0[0x1E01], Is.EqualTo(0x55));
            Assert.That(bus.Bank0[0x1E02], Is.EqualTo(0x34));
            Assert.That(bus.Bank0[0x1E03], Is.EqualTo(0x12));
            // MMU CR restored to original value
            Assert.That(bus.MmuCr, Is.EqualTo(0x00));
        });
    }

    [Test]
    public void C64_Full64KBUnderRomRamAccess_BypassesKernalRomAndRestoresPla()
    {
        const string src = """
            volatile byte out_rom @ 0x3000;
            volatile byte out_ram @ 0x3001;

            void main() {
                out_rom = peek(0xE100);     // reads simulated KERNAL ROM ($EE)
                poke_ram(0xE100, 0x77);     // writes underlying RAM at $E100
                out_ram = peek_ram(0xE100); // reads underlying RAM ($77)
            }
            """;

        var (bus, _, _) = RunOnFullMemoryBus(src, TargetPlatform.C64, b =>
        {
            b.EmulateC64KernalRom = true;
            b.C64Pla = 0x37;
        });

        Assert.Multiple(() =>
        {
            Assert.That(bus.Bank0[0x3000], Is.EqualTo(0xEE));
            Assert.That(bus.Bank0[0x3001], Is.EqualTo(0x77));
            Assert.That(bus.Bank0[0xE100], Is.EqualTo(0x77));
            Assert.That(bus.C64Pla, Is.EqualTo(0x37)); // PLA restored!
        });
    }

    [Test]
    public void CliRunner_CompilesC128AndC64ProgramsWithListingSymbolsViceLabelsAndDefines()
    {
        string workDir = Path.Combine(@"D:\Workspaces\AI", "c128c-cli-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            string srcPath = Path.Combine(workDir, "game.c128");
            string prgPath = Path.Combine(workDir, "game.prg");
            string lstPath = Path.Combine(workDir, "game.lst");
            string symPath = Path.Combine(workDir, "game.sym");
            string vsPath = Path.Combine(workDir, "game.vs");

            File.WriteAllText(srcPath, """
                public class Program {
                    public static void Main() {
                        vic_set_border(MY_COLOR);
                    }
                }
                """);

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = CliRunner.Run(new[]
            {
                srcPath,
                "-t", "c64",
                "-p", "fast",
                "-D", "MY_COLOR=6",
                "-o", prgPath,
                "-l", lstPath,
                "-s", symPath,
                "--vice-labels", vsPath,
                "-v"
            }, stdout, stderr);

            Assert.Multiple(() =>
            {
                Assert.That(exit, Is.EqualTo(0), stderr.ToString());
                Assert.That(File.Exists(prgPath), Is.True);
                Assert.That(File.Exists(lstPath), Is.True);
                Assert.That(File.Exists(symPath), Is.True);
                Assert.That(File.Exists(vsPath), Is.True);
                byte[] prg = File.ReadAllBytes(prgPath);
                Assert.That(prg[0], Is.EqualTo(0x01));
                Assert.That(prg[1], Is.EqualTo(0x08)); // C64 $0801
                Assert.That(File.ReadAllText(vsPath), Does.Contain("al C:"));
                Assert.That(stdout.ToString(), Does.Contain("Target: C64"));
            });
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Test]
    public void CliRunner_WarningsAsErrorsAndHelpAndVersion_ReturnExpectedExitCodes()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.That(CliRunner.Run(new[] { "--help" }, stdout, stderr), Is.EqualTo(0));
        Assert.That(stdout.ToString(), Does.Contain("c128c"));

        stdout = new StringWriter();
        Assert.That(CliRunner.Run(new[] { "--version" }, stdout, stderr), Is.EqualTo(0));
        Assert.That(stdout.ToString(), Does.Contain("c128c"));

        Assert.That(CliRunner.Run(new[] { "--unknown-flag" }, stdout, stderr), Is.EqualTo(2));

        string workDir = Path.Combine(@"D:\Workspaces\AI", "c128c-cli-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            string srcPath = Path.Combine(workDir, "warn.c128");
            File.WriteAllText(srcPath, "void main() { byte unused = 1; }");
            var errOut = new StringWriter();
            int code = CliRunner.Run(new[] { srcPath, "-Werror" }, new StringWriter(), errOut);
            Assert.That(code, Is.EqualTo(1));
            Assert.That(errOut.ToString(), Does.Contain("C128W304"));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }
}
