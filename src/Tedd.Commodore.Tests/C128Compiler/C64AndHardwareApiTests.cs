using System;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Tedd.Commodore.C128Compiler;
using Tedd.Commodore.Tests.Support;

namespace Tedd.Commodore.Tests.C128Compiler;

[TestFixture]
public sealed class C64AndHardwareApiTests
{
    private static (CpuTestHost Host, CompilerResult Result) CompileAndRun(
        string source,
        CompilerOptions? options = null,
        Action<CpuTestHost>? preSetup = null,
        int maxCycles = 2_000_000)
    {
        options ??= new CompilerOptions
        {
            Target = TargetPlatform.C64,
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

    private static ushort ReadU16(byte[] ram, ushort addr) => (ushort)(ram[addr] | (ram[addr + 1] << 8));

    [Test]
    public void C64Target_Basic20PrgStub_StartsAt0801WithSysLine()
    {
        const string src = """
            #include <c64.h>
            void main() {
                vic_set_border(COLOR_BLACK);
                set_bank(C64_BANK_RAM_IO);
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            Target = TargetPlatform.C64,
            EmitBasicStub = true
        });

        Assert.That(result.Success, Is.True, result.FormatDiagnostics(src));
        Assert.That(result.Target, Is.EqualTo(TargetPlatform.C64));
        Assert.That(result.LoadAddress, Is.EqualTo(0x0801));
        Assert.That(result.PrgBytes[0], Is.EqualTo(0x01));
        Assert.That(result.PrgBytes[1], Is.EqualTo(0x08));
        Assert.That(result.PrgBytes[6], Is.EqualTo(0x9E)); // SYS token
        string digits = Encoding.ASCII.GetString(result.PrgBytes, 7, result.EntryPoint.ToString().Length);
        Assert.That(digits, Is.EqualTo(result.EntryPoint.ToString()));
        // On C64, set_bank writes to $01 (6510 PLA), not $FF00
        Assert.That(result.AssemblyListing, Does.Contain("STA $01"));
    }

    [Test]
    public void TargetSpecificIntrinsics_CatchMismatchedPlatformAtCompileTime()
    {
        const string c128OnlyOnC64 = """
            void main() {
                fast_mode();
                vdc_write(0, 1);
            }
            """;
        var r1 = Tedd.Commodore.C128Compiler.C128Compiler.Compile(c128OnlyOnC64, new CompilerOptions { Target = TargetPlatform.C64 });
        Assert.That(r1.Success, Is.False);
        Assert.That(r1.Errors.Count(e => e.Code == "C128E270"), Is.EqualTo(2));

        const string c64OnlyOnC128 = """
            void main() {
                c64_set_pla(0x35);
            }
            """;
        var r2 = Tedd.Commodore.C128Compiler.C128Compiler.Compile(c64OnlyOnC128, new CompilerOptions { Target = TargetPlatform.C128 });
        Assert.That(r2.Success, Is.False);
        Assert.That(r2.Errors.Any(e => e.Code == "C128E270"), Is.True);
    }

    [Test]
    public void ConstantCallFolding_And_IfSwitchFolding_EliminateRuntimeOverhead()
    {
        const string src = """
            volatile word out_sq @ 0x3000;
            volatile word out_fib @ 0x3002;
            volatile byte out_branch @ 0x3004;
            volatile byte out_sw @ 0x3005;

            word square(byte n) {
                return (word)n * (word)n;
            }

            word fib(byte n) {
                if (n <= 1) return n;
                return fib(n - 1) + fib(n - 2);
            }

            void main() {
                out_sq = square(9);   // folded at compile time to 81!
                out_fib = fib(10);    // folded at compile time to 55!

                byte mode = 2;
                if (mode == 2) {
                    out_branch = 77;
                } else {
                    out_branch = 99;
                }

                switch (mode) {
                    case 1: out_sw = 11; break;
                    case 2: out_sw = 22; break;
                    default: out_sw = 33; break;
                }
            }
            """;

        var (host, result) = CompileAndRun(src);
        Assert.Multiple(() =>
        {
            Assert.That(ReadU16(host.Ram, 0x3000), Is.EqualTo(81));
            Assert.That(ReadU16(host.Ram, 0x3002), Is.EqualTo(55));
            Assert.That(host.Ram[0x3004], Is.EqualTo(77));
            Assert.That(host.Ram[0x3005], Is.EqualTo(22));
            Assert.That(result.Stats.ConstantCallsFolded, Is.GreaterThanOrEqualTo(2));
            Assert.That(result.Stats.BranchesFolded, Is.GreaterThanOrEqualTo(2));
            // Both square() and fib() were folded away and stripped as dead functions!
            Assert.That(result.AssemblyListing, Does.Not.Contain("fn_square"));
            Assert.That(result.AssemblyListing, Does.Not.Contain("fn_fib"));
            Assert.That(result.AssemblyListing, Does.Not.Contain("__rt_mul16"));
        });
    }

    [Test]
    public void SelectiveInlining_And_CompactVsFastProfiles()
    {
        const string src = """
            volatile byte inp @ 0x3010;
            volatile byte out_inlined @ 0x3000;
            volatile byte out_noinline @ 0x3001;
            volatile byte out_loop[8] @ 0x3004;

            inline byte add_ten(byte x) {
                return x + 10;
            }

            noinline byte keep_sub(byte x) {
                return x + 3;
            }

            void main() {
                byte v = inp;
                out_inlined = add_ten(v);
                out_noinline = keep_sub(v);
                for (byte i = 0; i < 8; i++) {
                    out_loop[i] = (v + i) * 3;
                }
            }
            """;

        var (hostCompact, compact) = CompileAndRun(src,
            new CompilerOptions { Target = TargetPlatform.C64, Profile = OptimizationProfile.Compact, EmitBasicStub = false },
            preSetup: h => h.Ram[0x3010] = 5);

        var (hostFast, fast) = CompileAndRun(src,
            new CompilerOptions { Target = TargetPlatform.C64, Profile = OptimizationProfile.Fast, EmitBasicStub = false },
            preSetup: h => h.Ram[0x3010] = 5);

        Assert.Multiple(() =>
        {
            // Both profiles produce identical runtime results
            Assert.That(hostCompact.Ram[0x3000], Is.EqualTo(15));
            Assert.That(hostFast.Ram[0x3000], Is.EqualTo(15));
            Assert.That(hostCompact.Ram[0x3001], Is.EqualTo(8));
            Assert.That(hostFast.Ram[0x3001], Is.EqualTo(8));
            for (int i = 0; i < 8; i++)
            {
                Assert.That(hostCompact.Ram[0x3004 + i], Is.EqualTo((5 + i) * 3));
                Assert.That(hostFast.Ram[0x3004 + i], Is.EqualTo((5 + i) * 3));
            }

            // noinline was respected, inline was inlined, Fast unrolled the loop & ran in far fewer CPU cycles
            Assert.That(fast.Stats.FunctionsInlined, Is.GreaterThan(0));
            Assert.That(fast.Stats.LoopsUnrolled, Is.EqualTo(1));
            Assert.That(compact.Stats.LoopsUnrolled, Is.EqualTo(0));
            Assert.That(fast.AssemblyListing, Does.Contain("fn_keep_sub"));
            Assert.That(fast.AssemblyListing, Does.Not.Contain("fn_add_ten"));
            Assert.That(hostFast.Cpu.Cycles, Is.LessThan(hostCompact.Cpu.Cycles));
            Assert.That(compact.MachineCode.Length, Is.LessThan(fast.MachineCode.Length));
        });
    }

    [Test]
    public void HardwareApi_VicSpritesCharmapScreenSidJoystickKeyboard_ExecutesZeroOverhead()
    {
        const string src = """
            #include <c64.h>

            volatile byte out_joy @ 0x3020;
            volatile byte out_fire @ 0x3021;
            volatile byte out_key @ 0x3022;

            void main() {
                // VIC bank 1 ($4000), screen at $4400 (slot 1), charmap at $4800 (slot 1) -> $D018 = $12
                vic_set_bank(1);
                charmap_set_ptr(screen_ptr(VIC_BANK1, 0x4400), char_ptr(VIC_BANK1, 0x4800));
                vic_set_border(COLOR_BLACK);
                vic_set_bg(COLOR_BLUE);

                // Sprites: enable 0, set pos (300, 100), color red, pointer & frame swap
                sprite_enable(0, true);
                sprite_set_pos(0, 300, 100);
                sprite_set_color(0, COLOR_RED);
                byte frame0 = sprite_bank_ptr(VIC_BANK0, 0x2000); // 0x80
                sprite_set_pointer(SCREEN_RAM, 0, frame0);
                sprite_swap(SCREEN_RAM, 0, frame0 + 1);            // 0x81

                // Screen draw: constant coords + dynamic coords
                screen_put(5, 2, 0x01);          // $0400 + 85 = $0455
                screen_color(5, 2, COLOR_YELLOW);// $D800 + 85 = $D855
                byte dy = 3;
                screen_put(1, dy, 0x02);         // $0400 + 121 = $0479

                // SID voice 0
                sid_set_volume(15);
                sid_voice_freq(0, NOTE_A4);
                sid_voice_adsr(0, 0x09, 0xA0);
                sid_voice_ctrl(0, SID_WAVE_SAW | SID_GATE);

                // Joystick port 2 ($DC00) & keyboard space (row 7, col 4)
                out_joy = joy_read(JOY_PORT2);
                out_fire = joy_fire(JOY_PORT2) ? 1 : 0;
                out_key = key_pressed(KEY_SPACE_ROW, KEY_SPACE_COL) ? 1 : 0;
            }
            """;

        var (host, result) = CompileAndRun(src,
            preSetup: h =>
            {
                // CIA2 $DD00 starts with upper bits 0xFC
                h.Ram[0xDD00] = 0xFF;
                // Joy port 2 ($DC00): active-low -> press LEFT (bit 2 = 0) and FIRE (bit 4 = 0) => ~0x14 = 0xEB
                h.Ram[0xDC00] = 0xEB;
                // Keyboard col ($DC01): col 4 low (pressed) => ~(1<<4) = 0xEF
                h.Ram[0xDC01] = 0xEF;
            });

        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0xDD00] & 0x03, Is.EqualTo(2));         // VIC bank 1 -> inverted 2
            Assert.That(host.Ram[0xD018], Is.EqualTo(0x12));             // screen slot 1, char slot 1
            Assert.That(host.Ram[0xD020], Is.EqualTo(0));                // border black
            Assert.That(host.Ram[0xD021], Is.EqualTo(6));                // bg blue
            Assert.That(host.Ram[0xD015], Is.EqualTo(0x01));             // sprite 0 enabled
            Assert.That(host.Ram[0xD000], Is.EqualTo(44));               // 300 & 0xFF
            Assert.That(host.Ram[0xD010], Is.EqualTo(0x01));             // sprite 0 X MSB
            Assert.That(host.Ram[0xD001], Is.EqualTo(100));              // sprite 0 Y
            Assert.That(host.Ram[0xD027], Is.EqualTo(2));                // sprite 0 red
            Assert.That(host.Ram[0x07F8], Is.EqualTo(0x81));             // swapped sprite frame pointer
            Assert.That(host.Ram[0x0455], Is.EqualTo(0x01));             // screen_put(5, 2, 1)
            Assert.That(host.Ram[0xD855], Is.EqualTo(7));                // screen_color(5, 2, YELLOW)
            Assert.That(host.Ram[0x0479], Is.EqualTo(0x02));             // dynamic screen_put(1, 3, 2)
            Assert.That(host.Ram[0xD418], Is.EqualTo(15));               // SID volume
            Assert.That(ReadU16(host.Ram, 0xD400), Is.EqualTo(7496));    // NOTE_A4
            Assert.That(host.Ram[0xD405], Is.EqualTo(0x09));             // SID AD
            Assert.That(host.Ram[0xD406], Is.EqualTo(0xA0));             // SID SR
            Assert.That(host.Ram[0xD404], Is.EqualTo(0x21));             // SAW | GATE
            Assert.That(host.Ram[0x3020], Is.EqualTo(0x14));             // LEFT | FIRE
            Assert.That(host.Ram[0x3021], Is.EqualTo(1));                // joy_fire == true
            Assert.That(host.Ram[0x3022], Is.EqualTo(1));                // space key pressed
            // Zero event overhead when no `on ...` handlers declared
            Assert.That(result.Stats.HardwareEventsCompiled, Is.EqualTo(0));
            Assert.That(result.AssemblyListing, Does.Not.Contain("__irq_handler"));
        });
    }

    [Test]
    public void VirtualHardwareEvents_RasterChain_InstallsVectorAndDispatchesOnIrq()
    {
        const string src = """
            #include <c64.h>

            volatile byte hits @ 0x3030;

            on raster(100) {
                vic_set_border(COLOR_RED);
                hits++;
            }

            on raster(200) {
                vic_set_border(COLOR_GREEN);
                hits += 10;
            }

            void main() {
                hits = 0;
            }
            """;

        var (host, result) = CompileAndRun(src);

        Assert.That(result.Stats.HardwareEventsCompiled, Is.EqualTo(2));
        Assert.That(host.Ram[0xD01A], Is.EqualTo(0x01)); // Raster IRQ enabled
        Assert.That(host.Ram[0xD012], Is.EqualTo(100));  // Initial raster line 100

        ushort irqHandlerAddr = ReadU16(host.Ram, 0x0314);
        Assert.That(irqHandlerAddr, Is.EqualTo(result.Symbols["__irq_handler"]));

        // Simulate firing first raster IRQ at line 100 by pushing return PC & status and jumping to __irq_handler
        const ushort returnTrap = 0x0203;
        void TriggerIrq(byte rasterLine)
        {
            host.Ram[0xD019] = 0x01; // VIC raster IRQ flag set
            host.Ram[0xD012] = rasterLine;
            // Push return address & status onto stack (what hardware IRQ does)
            host.Ram[0x0100 + host.Cpu.S--] = (byte)(returnTrap >> 8);
            host.Ram[0x0100 + host.Cpu.S--] = (byte)(returnTrap & 0xFF);
            host.Ram[0x0100 + host.Cpu.S--] = host.Cpu.P;
            host.Cpu.PC = irqHandlerAddr;
            host.RunUntilJamOrTrap(100_000);
            Assert.That(host.TrappedPc, Is.EqualTo(returnTrap));
        }

        // First IRQ at line 100 -> border RED, hits = 1, next raster programmed to 200
        TriggerIrq(100);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0xD020], Is.EqualTo(2));   // COLOR_RED
            Assert.That(host.Ram[0x3030], Is.EqualTo(1));   // hits == 1
            Assert.That(host.Ram[0xD012], Is.EqualTo(200)); // Chained to line 200!
        });

        // Second IRQ at line 200 -> border GREEN, hits = 11, next raster wrapped back to 100
        TriggerIrq(200);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0xD020], Is.EqualTo(5));   // COLOR_GREEN
            Assert.That(host.Ram[0x3030], Is.EqualTo(11));  // hits == 11
            Assert.That(host.Ram[0xD012], Is.EqualTo(100)); // Wrapped back to 100!
        });
    }

    [Test]
    public void VirtualHardwareEvents_InvalidRasterLine_ReportsError()
    {
        const string src = """
            on raster(400) {
                nop();
            }
            void main() {}
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src);
        Assert.That(result.Success, Is.False);
        Assert.That(result.Errors.Any(e => e.Code == "C128E272"), Is.True);
    }
}
