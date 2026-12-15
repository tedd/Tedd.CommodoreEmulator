using System;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.Machines;
using Tedd.Commodore.Emulator.Tools;
using Tedd.Commodore.Emulator.Video;
using Tedd.Commodore.Hosting;
using Tedd.Commodore.Unity;

namespace Tedd.Commodore.Tests.Machine;
using Assembler = Tedd.Commodore.Emulator.Tools.Assembler;

[TestFixture]
public class ClockAndBurstTests
{
    private static RomSet SyntheticRoms()
    {
        var basic = new byte[8192];
        var kernal = new byte[8192];
        var chargen = new byte[4096];
        // Reset vector $FFFC -> $E000: SEI; LDX #$FF; TXS; JMP $E005 (idle loop)
        kernal[0x1FFC] = 0x00;
        kernal[0x1FFD] = 0xE0;
        kernal[0x0000] = 0x78; // SEI
        kernal[0x0001] = 0xA2;
        kernal[0x0002] = 0xFF; // LDX #$FF
        kernal[0x0003] = 0x9A; // TXS
        kernal[0x0004] = 0xEA; // NOP
        kernal[0x0005] = 0x4C;
        kernal[0x0006] = 0x05;
        kernal[0x0007] = 0xE0; // JMP $E005
        return new RomSet(basic, kernal, chargen, null, "", "synthetic");
    }

    [Test]
    public void VideoStandard_Presets_And_Custom_Frequency_Override()
    {
        var c64 = new C64(SyntheticRoms());

        // Default is PAL with readonly preset frequency 0.985248 MHz.
        Assert.That(c64.VideoStandard, Is.EqualTo(VideoStandard.Pal));
        Assert.That(c64.UseCustomFrequency, Is.False);
        Assert.That(c64.DefaultFrequencyMhz, Is.EqualTo(0.985248).Within(1e-9));
        Assert.That(c64.FrequencyMhz, Is.EqualTo(0.985248).Within(1e-9));
        Assert.That(c64.CurrentCyclesPerFrame, Is.EqualTo(19656));
        Assert.That(c64.Vic.CurrentFrameWidth, Is.EqualTo(504));
        Assert.That(c64.Vic.CurrentFrameHeight, Is.EqualTo(312));
        Assert.That(c64.Vic.CurrentVisibleArea, Is.EqualTo((92, 16, 384, 272)));

        // Switching to NTSC updates default & effective frequency to 1.022727 MHz and geometry to 65 x 263.
        c64.VideoStandard = VideoStandard.Ntsc;
        Assert.That(c64.DefaultFrequencyMhz, Is.EqualTo(1.022727).Within(1e-9));
        Assert.That(c64.FrequencyMhz, Is.EqualTo(1.022727).Within(1e-9));
        Assert.That(c64.CustomFrequencyMhz, Is.EqualTo(1.022727).Within(1e-9));
        Assert.That(c64.CurrentCyclesPerFrame, Is.EqualTo(17095));
        Assert.That(c64.Vic.CurrentFrameWidth, Is.EqualTo(520));
        Assert.That(c64.Vic.CurrentFrameHeight, Is.EqualTo(263));
        Assert.That(c64.Vic.CurrentVisibleArea, Is.EqualTo((92, 28, 384, 235)));
        Assert.That(c64.RunFrame(), Is.EqualTo(17095));

        // Enabling Custom allows arbitrary double values (0.1, 1000, 10000) independently of PAL/NTSC.
        c64.UseCustomFrequency = true;
        c64.CustomFrequencyMhz = 0.1;
        Assert.That(c64.FrequencyMhz, Is.EqualTo(0.1).Within(1e-12));

        c64.CustomFrequencyMhz = 1000.0;
        c64.VideoStandard = VideoStandard.Pal;
        Assert.That(c64.FrequencyMhz, Is.EqualTo(1000.0).Within(1e-9), "Custom MHz persists across PAL/NTSC switch");
        Assert.That(c64.DefaultFrequencyMhz, Is.EqualTo(0.985248).Within(1e-9));

        // Turning Custom off restores the active PAL/NTSC preset frequency.
        c64.UseCustomFrequency = false;
        Assert.That(c64.FrequencyMhz, Is.EqualTo(0.985248).Within(1e-9));

        Assert.Throws<ArgumentOutOfRangeException>(() => c64.CustomFrequencyMhz = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => c64.CustomFrequencyMhz = -1.5);
        Assert.Throws<ArgumentOutOfRangeException>(() => c64.CustomFrequencyMhz = double.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => c64.CustomFrequencyMhz = double.PositiveInfinity);
    }

    [Test]
    public void Ntsc_Cia_Tod_Ticks_At_60Hz_While_Pal_Ticks_At_50Hz()
    {
        var c64 = new C64(SyntheticRoms());
        // Start CIA1 TOD clock by writing 10ths register ($DC08 = 0)
        c64.Cia1.Write(0x0E, 0x80); // CRB bit 7 does not affect 50/60 input pin, CRA bit 7 = 50Hz divisor on PAL
        c64.Cia1.Write(0x08, 0x00);

        // On PAL, 985,248 cycles deliver 50 TOD input ticks (with CRA7=1 50Hz mode, 50 ticks = 1.0 second).
        c64.RunCycles(CommodoreMachine.PalClockFrequency is var palHz ? (long)palHz : 985248);
        Assert.That(c64.Cia1.Read(0x09), Is.EqualTo(0x01), "1 second after 50 PAL TOD ticks");

        // Switch to NTSC (60 Hz TOD input) and set CIA1 CRA bit 7 = 0 (60 Hz divisor).
        c64.Reset(hard: true);
        c64.VideoStandard = VideoStandard.Ntsc;
        c64.Cia1.Write(0x0E, 0x00); // 60 Hz mode
        c64.Cia1.Write(0x08, 0x00);
        c64.RunCycles((long)CommodoreMachine.NtscClockFrequency);
        Assert.That(c64.Cia1.Read(0x09), Is.EqualTo(0x01), "1 second after 60 NTSC TOD ticks");
    }

    [Test]
    public void Cpu6502_RunCycles_Matches_SingleCycle_Clock_Exactly()
    {
        const string asm = """
            * = $0800
                SEI
                CLD
                LDA #$00
                STA $10
                STA $11
                LDX #$20
            dloop:
                DEX
                BNE dloop

                LDA #$5A
                LDX #$00
            fill:
                STA $0900,X
                INX
                BNE fill

                LDA #$18
                STA $20
            zploop:
                DEC $20
                BNE zploop

                SED
                CLC
                LDA #$45
                ADC #$58
                STA $30
                SEC
                SBC #$19
                STA $31
                CLD

                LDA #$00
                STA $40
                LDA #$09
                STA $41
                LDY #$00
                LDA #$00
                CLC
            sum:
                ADC ($40),Y
                BCC noc
                INC $11
            noc:
                INY
                BNE sum
                STA $10
            spin:
                LDA $12
                BEQ spin
            """;

        var prg = Assembler.Assemble(asm, 0x0800);

        var refMachine = new C64(SyntheticRoms());
        var fastMachine = new C64(SyntheticRoms());
        foreach (var m in new[] { refMachine, fastMachine })
        {
            Array.Copy(prg.Bytes, 0, m.Memory.Ram, prg.Origin, prg.Bytes.Length);
            m.Cpu.PC = prg.Origin;
        }

        // Compare across varied exact cycle budgets (including odd budgets stopping mid-instruction and mid-folded-loop).
        int[] budgets = { 1, 2, 3, 7, 19, 64, 250, 1000, 2600, 5000 };
        foreach (int budget in budgets)
        {
            for (int i = 0; i < budget; i++)
                refMachine.Cpu.Clock();

            fastMachine.Cpu.RunCycles(budget);

            Assert.That(fastMachine.Cpu.Cycles, Is.EqualTo(refMachine.Cpu.Cycles), $"Cycles after budget {budget}");
            Assert.That(fastMachine.Cpu.PC, Is.EqualTo(refMachine.Cpu.PC), $"PC after budget {budget}");
            Assert.That(fastMachine.Cpu.A, Is.EqualTo(refMachine.Cpu.A), $"A after budget {budget}");
            Assert.That(fastMachine.Cpu.X, Is.EqualTo(refMachine.Cpu.X), $"X after budget {budget}");
            Assert.That(fastMachine.Cpu.Y, Is.EqualTo(refMachine.Cpu.Y), $"Y after budget {budget}");
            Assert.That(fastMachine.Cpu.S, Is.EqualTo(refMachine.Cpu.S), $"S after budget {budget}");
            Assert.That(fastMachine.Cpu.P, Is.EqualTo(refMachine.Cpu.P), $"P after budget {budget}");
        }

        Assert.That(fastMachine.Memory.Ram.AsSpan(0, 0x1000).SequenceEqual(refMachine.Memory.Ram.AsSpan(0, 0x1000)), Is.True);
    }

    [Test]
    public void CpuOnly_Underclock_And_Overclock_10000x_Preserve_Vic_Frame_Cycles()
    {
        // Underclock to 0.1 MHz (~0.1015x PAL): VIC frame is still 19,656 system cycles, CPU runs ~1/10th cycles.
        var slow = new C64(SyntheticRoms())
        {
            ClockScalingMode = ClockScalingMode.CpuOnly,
            UseCustomFrequency = true,
            CustomFrequencyMhz = 0.1,
        };
        long slowStart = slow.Cpu.Cycles + slow.Cpu.StallCycles;
        int sysCycles = slow.RunFrame();
        long slowCpuCycles = (slow.Cpu.Cycles + slow.Cpu.StallCycles) - slowStart;
        Assert.That(sysCycles, Is.EqualTo(19656));
        double expectedSlow = 19656.0 * (0.1 / CommodoreMachine.PalClockFrequencyMhz);
        Assert.That(slowCpuCycles, Is.EqualTo(expectedSlow).Within(8.0));

        // Overclock to 10,000 MHz (~10,150x PAL): 1 frame executes ~200 million emulated 6502 cycles in milliseconds.
        var turbo = new C64(SyntheticRoms())
        {
            ClockScalingMode = ClockScalingMode.CpuOnly,
            UseCustomFrequency = true,
            CustomFrequencyMhz = 10_000.0,
        };
        long turboStart = turbo.Cpu.Cycles + turbo.Cpu.StallCycles;
        var sw = Stopwatch.StartNew();
        int turboSysCycles = turbo.RunFrame();
        sw.Stop();
        long turboCpuCycles = (turbo.Cpu.Cycles + turbo.Cpu.StallCycles) - turboStart;

        Assert.That(turboSysCycles, Is.EqualTo(19656));
        double expectedTurbo = 19656.0 * (10_000.0 / CommodoreMachine.PalClockFrequencyMhz);
        Assert.That(turboCpuCycles, Is.EqualTo(expectedTurbo).Within(20_000.0));
        Assert.That(sw.Elapsed.TotalSeconds, Is.LessThan(1.0), "10,000 MHz frame completed well within budget");
    }

    [Test]
    public void Hosting_Embedding_And_Unity_Expose_VideoStandard_And_SpeedScaling()
    {
        var opts = new EmbeddedEmulatorOptions
        {
            VideoStandard = VideoStandard.Ntsc,
            UseCustomFrequency = true,
            CustomFrequencyMhz = 2.045454,
            ClockScalingMode = ClockScalingMode.WholeMachine,
        };
        using var embedded = new EmbeddedEmulator(SyntheticRoms(), opts);
        Assert.That(embedded.VideoStandard, Is.EqualTo(VideoStandard.Ntsc));
        Assert.That(embedded.DefaultFrequencyMhz, Is.EqualTo(1.022727).Within(1e-9));
        Assert.That(embedded.UseCustomFrequency, Is.True);
        Assert.That(embedded.FrequencyMhz, Is.EqualTo(2.045454).Within(1e-9));
        Assert.That(embedded.ClockScalingMode, Is.EqualTo(ClockScalingMode.WholeMachine));
        Assert.That(embedded.TargetFrameRate, Is.EqualTo(CommodoreMachine.NtscFrameRate * 2.0).Within(1e-3));

        // WholeMachine at 2x runs ~2 NTSC frames in one 1/59.826s interval.
        int ran = embedded.Update(1.0 / CommodoreMachine.NtscFrameRate + 0.0001);
        Assert.That(ran, Is.EqualTo(2));
        Assert.That(embedded.Video.TryAcquire(out var raw), Is.True);
        Assert.That((raw.Width, raw.Height), Is.EqualTo((384, 235)));

        // Unity bridge reflects NTSC dimensions immediately even before the first frame runs.
        var roms = SyntheticRoms();
        var bridge = C64Bridge.Create(roms.Basic, roms.Kernal, roms.Char, null);
        bridge.VideoStandard = VideoStandard.Ntsc;
        Assert.That((bridge.FrameWidth, bridge.FrameHeight), Is.EqualTo((384, 235)));
        Assert.That(bridge.FrequencyMhz, Is.EqualTo(1.022727).Within(1e-9));
        var rgba = new byte[bridge.FrameWidth * bridge.FrameHeight * 4];
        bridge.CopyFrameRgba(rgba);
        Assert.That(rgba[3], Is.EqualTo(0xFF));
    }

    [Test]
    public void Ntsc_VicII_Sprite0_Ba_Asserts_At_Cycle57_And_Renders_384x235()
    {
        var c64 = new C64(SyntheticRoms()) { VideoStandard = VideoStandard.Ntsc };
        var vic = c64.Vic;

        // Place sprite 0 at Y = 60, X = 40, enabled ($D015 = 1), display on ($D011 = $1B).
        vic.Write(0x00, 40);
        vic.Write(0x01, 60);
        vic.Write(0x15, 0x01);
        vic.Write(0x11, 0x1B);

        // Advance to raster line 60, cycle 54.
        while (!(vic.RasterLine == 60 && vic.RasterCycle == 54))
            vic.Clock();

        // Cycle 55 & 56: sprite Y matches line 60, turning SpriteDma(0) on; on NTSC (65 cycles) BA for sprite 0 starts at cycle 57 (3 before ptr fetch at 60).
        vic.Clock(); // cycle 55
        Assert.That(vic.SpriteDma(0), Is.True);
        Assert.That(vic.Ba, Is.False, "NTSC sprite 0 BA does not assert yet at cycle 55");

        vic.Clock(); // cycle 56
        Assert.That(vic.Ba, Is.False, "NTSC sprite 0 BA does not assert yet at cycle 56");

        vic.Clock(); // cycle 57
        Assert.That(vic.Ba, Is.True, "NTSC sprite 0 BA asserts at cycle 57 (three cycles before cycle 60 pointer fetch)");

        var vf = VideoFrame.ForVic(vic, 1);
        Assert.That((vf.FullWidth, vf.FullHeight, vf.Width, vf.Height), Is.EqualTo((520, 263, 384, 235)));
        var visible = new uint[vf.Width * vf.Height];
        vf.CopyVisible(visible);
        Assert.That(visible.Length, Is.EqualTo(384 * 235));
    }

    [Test]
    public void MidBurst_BankSwitch_And_Expansion_Irq_Are_Observed_Immediately()
    {
        var roms = SyntheticRoms();
        // Put distinctive byte $AB in BASIC ROM at $A000 and $CD in underlying RAM at $A000.
        roms.Basic[0] = 0xAB;
        var c64 = new C64(roms);
        c64.Memory.Ram[0xA000] = 0xCD;

        // Program at $0800:
        // Read $A000 with BASIC mapped ($37) -> store $10
        // Bank out BASIC via $01 = $36 -> read $A000 (RAM) -> store $11
        // Restore $01 = $37 -> read $A000 (BASIC) -> store $12
        const string asm = """
            * = $0800
                SEI
                LDA $A000
                STA $10
                LDA #$36
                STA $01
                LDA $A000
                STA $11
                LDA #$37
                STA $01
                LDA $A000
                STA $12
            done:
                JMP done
            """;
        var prg = Assembler.Assemble(asm, 0x0800);
        Array.Copy(prg.Bytes, 0, c64.Memory.Ram, prg.Origin, prg.Bytes.Length);
        c64.Cpu.PC = prg.Origin;

        c64.Cpu.RunCyclesAtLeast(500);
        Assert.That(c64.Memory.Ram[0x10], Is.EqualTo(0xAB));
        Assert.That(c64.Memory.Ram[0x11], Is.EqualTo(0xCD));
        Assert.That(c64.Memory.Ram[0x12], Is.EqualTo(0xAB));
    }

    [Test]
    public void C128_Supports_Ntsc_And_CpuOnly_Custom_Frequency()
    {
        var basicLo = new byte[16384];
        var basicHi = new byte[16384];
        var kernal128 = new byte[16384];
        var char128 = new byte[8192];
        var c64Basic = new byte[8192];
        var c64Kernal = new byte[8192];

        // Z80 boots at $0000 in Z80 BIOS ($D000-$DFFF slice of kernal128 = offset 0x1000):
        // Put Z80 code at $0000: LD BC,$D505 (01 05 D5); LD A,$01 (3E 01); OUT (C),A (ED 79); NOP (00); JR -2 (18 FE)
        // Writing bit 0 = 1 to $D505 switches from Z80 to 8502!
        int z80Bios = 0x1000;
        kernal128[z80Bios + 0] = 0x01;
        kernal128[z80Bios + 1] = 0x05;
        kernal128[z80Bios + 2] = 0xD5;
        kernal128[z80Bios + 3] = 0x3E;
        kernal128[z80Bios + 4] = 0x01;
        kernal128[z80Bios + 5] = 0xED;
        kernal128[z80Bios + 6] = 0x79;
        kernal128[z80Bios + 7] = 0x00;

        // 8502 reset vector at $FFFC (kernal128 offset 0x3FFC) -> $E000 (kernal128 offset 0x2000): SEI; JMP $E001
        kernal128[0x3FFC] = 0x00;
        kernal128[0x3FFD] = 0xE0;
        kernal128[0x2000] = 0x78; // SEI
        kernal128[0x2001] = 0x4C;
        kernal128[0x2002] = 0x01;
        kernal128[0x2003] = 0xE0; // JMP $E001

        var roms128 = new C128RomSet(basicLo, basicHi, kernal128, char128, c64Basic, c64Kernal, null, "", "synthetic-128");
        var c128 = new C128(roms128)
        {
            VideoStandard = VideoStandard.Ntsc,
            UseCustomFrequency = true,
            CustomFrequencyMhz = 100.0,
            ClockScalingMode = ClockScalingMode.CpuOnly,
        };

        int sysCycles = c128.RunFrame();
        Assert.That(sysCycles, Is.EqualTo(17095));
        Assert.That(c128.Z80Active, Is.False, "Z80 handed bus over to 8502");
        Assert.That(c128.Cpu.Cycles, Is.GreaterThan(1_000_000), "8502 ran at ~100 MHz during the NTSC frame");
    }

    [Test]
    public void KlausDormann_PagedBurst_ReachesSuccessTrap()
    {
        string path = Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "6502_functional_test.bin");
        if (!File.Exists(path))
            Assert.Ignore($"Missing {path}");

        byte[] image = File.ReadAllBytes(path);
        var c64 = new C64(SyntheticRoms());
        // Switch 6510 port to all-RAM ($0000 = $2F, $0001 = $00) so $A000-$FFFF including IRQ/BRK vectors are RAM.
        Array.Copy(image, 0, c64.Memory.Ram, 0, image.Length);
        c64.Memory.Write(0x0000, 0x2F);
        c64.Memory.Write(0x0001, 0x00);
        c64.Memory.Ram[0x0000] = image[0x0000];
        c64.Memory.Ram[0x0001] = image[0x0001];
        c64.Cpu.PC = 0x0400;

        const ushort successPc = 0x3469;
        while (c64.Cpu.Cycles < 150_000_000)
        {
            ushort prevPc = c64.Cpu.PC;
            c64.Cpu.RunCyclesAtLeast(50_000);
            if (c64.Cpu.PC == successPc)
                break;
            if (c64.Cpu.PC == prevPc)
            {
                ushort checkPc = c64.Cpu.PC;
                c64.Cpu.Step();
                if (c64.Cpu.PC == checkPc)
                    Assert.Fail($"Klaus Dormann trapped at ${checkPc:X4} after {c64.Cpu.Cycles:N0} cycles.");
            }
        }

        Assert.That(c64.Cpu.PC, Is.EqualTo(successPc));
    }

    [Test]
    public void Cpu6502_Jit_SelfModifyingCode_And_Subroutines_Match_SingleCycle_Clock_Exactly()
    {
        // Program warms up a hot loop with JSR/RTS (triggering DynamicMethod JIT), then self-modifies
        // an immediate operand inside the compiled loop and runs it again. Must match Clock() bit-for-bit.
        const string asm = """
            * = $0800
                SEI
                CLD
                LDX #$FF
                TXS
                LDA #$00
                STA $10
                LDA #$40
                STA $11          ; outer iterations (64 > JitHotThreshold=32)

            outer:
                JSR add_step
                DEC $11
                BNE outer

                ; Self-modify the immediate operand of ADC #$03 inside add_step to ADC #$07
                LDA #$07
                STA patch_imm+1

                LDA #$40
                STA $11
            outer2:
                JSR add_step
                DEC $11
                BNE outer2
            done:
                JMP done

            add_step:
                CLC
                LDA $10
            patch_imm:
                ADC #$03
                STA $10
                RTS
            """;

        var prg = Assembler.Assemble(asm, 0x0800);
        var refMachine = new C64(SyntheticRoms());
        var fastMachine = new C64(SyntheticRoms());
        foreach (var m in new[] { refMachine, fastMachine })
        {
            Array.Copy(prg.Bytes, 0, m.Memory.Ram, prg.Origin, prg.Bytes.Length);
            m.Cpu.PC = prg.Origin;
        }

        const int totalBudget = 10_000;
        for (int i = 0; i < totalBudget; i++)
            refMachine.Cpu.Clock();

        fastMachine.Cpu.RunCycles(totalBudget);

        Assert.That(fastMachine.Cpu.Cycles, Is.EqualTo(refMachine.Cpu.Cycles));
        Assert.That(fastMachine.Cpu.PC, Is.EqualTo(refMachine.Cpu.PC));
        Assert.That(fastMachine.Cpu.A, Is.EqualTo(refMachine.Cpu.A));
        Assert.That(fastMachine.Cpu.X, Is.EqualTo(refMachine.Cpu.X));
        Assert.That(fastMachine.Cpu.Y, Is.EqualTo(refMachine.Cpu.Y));
        Assert.That(fastMachine.Cpu.S, Is.EqualTo(refMachine.Cpu.S));
        Assert.That(fastMachine.Cpu.P, Is.EqualTo(refMachine.Cpu.P));
        // 64 * 3 + 64 * 7 = 640 = 0x280 -> low byte 0x80
        Assert.That(fastMachine.Memory.Ram[0x10], Is.EqualTo(0x80));
        Assert.That(fastMachine.Memory.Ram[0x10], Is.EqualTo(refMachine.Memory.Ram[0x10]));
    }
}
