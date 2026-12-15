using System;
using System.Text;
using NUnit.Framework;
using Tedd.Commodore.C128Compiler;
using Tedd.Commodore.Tests.Support;

namespace Tedd.Commodore.Tests.C128Compiler;

[TestFixture]
public sealed class C128CompilerExecutionTests
{
    private static (CpuTestHost Host, CompilerResult Result) CompileAndRun(string source, CompilerOptions? options = null, int maxCycles = 2_000_000)
    {
        options ??= new CompilerOptions
        {
            BaseAddress = 0x1300,
            EmitBasicStub = false
        };
        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(source, options);
        Assert.That(result.Success, Is.True, $"Compilation failed:\n{result.FormatDiagnostics(source)}");

        var host = new CpuTestHost();
        Array.Copy(result.MachineCode, 0, host.Ram, result.EntryPoint, result.MachineCode.Length);

        // Place a tiny harness at $0200: JSR entry; JMP $0203 (self-trap on return)
        const ushort harness = 0x0200;
        host.Ram[harness + 0] = 0x20; // JSR
        host.Ram[harness + 1] = (byte)(result.EntryPoint & 0xFF);
        host.Ram[harness + 2] = (byte)(result.EntryPoint >> 8);
        host.Ram[harness + 3] = 0x4C; // JMP $0203 (trap)
        host.Ram[harness + 4] = (byte)((harness + 3) & 0xFF);
        host.Ram[harness + 5] = (byte)((harness + 3) >> 8);

        host.Cpu.S = 0xFF;
        host.Cpu.PC = harness;
        host.RunUntilJamOrTrap(maxCycles);
        Assert.That(host.TrappedPc, Is.EqualTo(harness + 3),
            $"Program did not return cleanly to harness.\nRegisters: {host.Registers()}\nAssembly:\n{result.AssemblyListing}");

        return (host, result);
    }

    private static ushort ReadU16(byte[] ram, ushort addr) => (ushort)(ram[addr] | (ram[addr + 1] << 8));
    private static short ReadI16(byte[] ram, ushort addr) => (short)ReadU16(ram, addr);

    [Test]
    public void ByteArithmeticAndBitwise_ExecutesAccuratelyOn8502()
    {
        const string src = """
            volatile byte r0 @ 0x3000;
            volatile byte r1 @ 0x3001;
            volatile byte r2 @ 0x3002;
            volatile byte r3 @ 0x3003;
            volatile byte r4 @ 0x3004;
            volatile byte r5 @ 0x3005;
            volatile byte r6 @ 0x3006;

            void main() {
                byte a = 25;
                byte b = 7;
                r0 = a + b;      // 32
                r1 = a - b;      // 18
                r2 = a * b;      // 175
                r3 = a / b;      // 3
                r4 = a % b;      // 4
                r5 = (a & 0x0F) | 0xA0; // 0xA9
                r6 = (a ^ 0xFF); // 230
            }
            """;

        var (host, _) = CompileAndRun(src);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0x3000], Is.EqualTo(32));
            Assert.That(host.Ram[0x3001], Is.EqualTo(18));
            Assert.That(host.Ram[0x3002], Is.EqualTo(175));
            Assert.That(host.Ram[0x3003], Is.EqualTo(3));
            Assert.That(host.Ram[0x3004], Is.EqualTo(4));
            Assert.That(host.Ram[0x3005], Is.EqualTo(0xA9));
            Assert.That(host.Ram[0x3006], Is.EqualTo(230));
        });
    }

    [Test]
    public void SixteenBitUnsignedAndSignedArithmetic_ExecutesAccurately()
    {
        const string src = """
            volatile word u_sum @ 0x3010;
            volatile word u_mul @ 0x3012;
            volatile word u_div @ 0x3014;
            volatile word u_mod @ 0x3016;
            volatile int s_div @ 0x3018;
            volatile int s_mod @ 0x301A;
            volatile byte cmp_ok @ 0x301C;

            void main() {
                word a = 1234;
                word b = 56;
                u_sum = a + b;      // 1290
                u_mul = b * 100;    // 5600
                u_div = a / b;      // 22
                u_mod = a % b;      // 2

                int neg = -1000;
                int d = 30;
                s_div = neg / d;    // -33
                s_mod = neg % d;    // -10

                int p = 50;
                cmp_ok = (neg < p && p > -10 && neg <= -1000) ? 1 : 0;
            }
            """;

        var (host, _) = CompileAndRun(src);
        Assert.Multiple(() =>
        {
            Assert.That(ReadU16(host.Ram, 0x3010), Is.EqualTo(1290));
            Assert.That(ReadU16(host.Ram, 0x3012), Is.EqualTo(5600));
            Assert.That(ReadU16(host.Ram, 0x3014), Is.EqualTo(22));
            Assert.That(ReadU16(host.Ram, 0x3016), Is.EqualTo(2));
            Assert.That(ReadI16(host.Ram, 0x3018), Is.EqualTo(-33));
            Assert.That(ReadI16(host.Ram, 0x301A), Is.EqualTo(-10));
            Assert.That(host.Ram[0x301C], Is.EqualTo(1));
        });
    }

    [Test]
    public void LoopsBreakContinueAndSwitch_ExecuteAccurately()
    {
        const string src = """
            volatile word sum @ 0x3020;
            volatile byte sw_res @ 0x3022;
            volatile byte do_cnt @ 0x3023;

            void main() {
                word acc = 0;
                for (byte i = 1; i <= 20; i++) {
                    if ((i & 1) == 0) continue; // skip evens
                    if (i > 15) break;          // stop at 15: 1+3+5+7+9+11+13+15 = 64
                    acc += i;
                }
                sum = acc;

                byte k = 2;
                switch (k) {
                    case 1: sw_res = 10; break;
                    case 2: sw_res = 42; break;
                    default: sw_res = 99; break;
                }

                byte c = 0;
                do {
                    c++;
                } while (c < 5);
                do_cnt = c;
            }
            """;

        var (host, _) = CompileAndRun(src);
        Assert.Multiple(() =>
        {
            Assert.That(ReadU16(host.Ram, 0x3020), Is.EqualTo(64));
            Assert.That(host.Ram[0x3022], Is.EqualTo(42));
            Assert.That(host.Ram[0x3023], Is.EqualTo(5));
        });
    }

    [Test]
    public void FunctionsAndRecursion_FactorialAndFibonacci()
    {
        const string src = """
            volatile word fact6 @ 0x3030;
            volatile word fib10 @ 0x3032;

            word factorial(byte n) {
                if (n <= 1) return 1;
                return (word)n * factorial(n - 1);
            }

            word fib(byte n) {
                if (n <= 1) return n;
                return fib(n - 1) + fib(n - 2);
            }

            void main() {
                fact6 = factorial(6); // 720
                fib10 = fib(10);      // 55
            }
            """;

        var (host, _) = CompileAndRun(src);
        Assert.Multiple(() =>
        {
            Assert.That(ReadU16(host.Ram, 0x3030), Is.EqualTo(720));
            Assert.That(ReadU16(host.Ram, 0x3032), Is.EqualTo(55));
        });
    }

    [Test]
    public void ArraysStringsPointersAndStructs_ExecuteAccurately()
    {
        const string src = """
            struct Point {
                byte x;
                word y;
            };

            const byte lut[] = { 10, 20, 30, 40 };
            byte buf[4];
            struct Point pt;

            volatile byte out_lut @ 0x3040;
            volatile byte out_str @ 0x3041;
            volatile byte out_px @ 0x3042;
            volatile word out_py @ 0x3043;
            volatile word out_ptr @ 0x3045;

            void main() {
                for (byte i = 0; i < 4; i++) {
                    buf[i] = lut[i] + i;
                }
                out_lut = buf[3]; // 40 + 3 = 43

                const byte* msg = @"ABC"; // screen codes: A=1, B=2, C=3
                out_str = msg[1]; // 2

                pt.x = 7;
                pt.y = 1024;
                struct Point* pp = &pt;
                pp->y += 5;
                out_px = pp->x;
                out_py = pt.y;

                word val = 0x1234;
                word* pv = &val;
                *pv = *pv + 1;
                out_ptr = val;
            }
            """;

        var (host, _) = CompileAndRun(src);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0x3040], Is.EqualTo(43));
            Assert.That(host.Ram[0x3041], Is.EqualTo(2));
            Assert.That(host.Ram[0x3042], Is.EqualTo(7));
            Assert.That(ReadU16(host.Ram, 0x3043), Is.EqualTo(1029));
            Assert.That(ReadU16(host.Ram, 0x3045), Is.EqualTo(0x1235));
        });
    }

    [Test]
    public void C128HardwareIntrinsicsAndInlineAsm_WriteExpectedRegisters()
    {
        const string src = """
            #include <c128.h>

            volatile byte border @ VIC_BORDER;
            volatile byte result @ 0x3050;

            void main() {
                fast_mode();
                set_bank(MMU_BANK0_IO);
                border = COLOR_BLUE;
                poke(SCREEN_RAM, 1);
                result = peek(SCREEN_RAM);
                asm("lda #$77", "sta $3051");
            }
            """;

        var (host, _) = CompileAndRun(src);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0xD030], Is.EqualTo(0x01)); // 2 MHz mode
            Assert.That(host.Ram[0xFF00], Is.EqualTo(0x3E)); // MMU_BANK0_IO
            Assert.That(host.Ram[0xD020], Is.EqualTo(6));    // COLOR_BLUE
            Assert.That(host.Ram[0x0400], Is.EqualTo(1));    // SCREEN_RAM
            Assert.That(host.Ram[0x3050], Is.EqualTo(1));    // peek(SCREEN_RAM)
            Assert.That(host.Ram[0x3051], Is.EqualTo(0x77)); // inline asm
        });
    }

    [Test]
    public void C128Basic70PrgStub_StartsAt1C01WithValidSysLine()
    {
        const string src = """
            void main() {
                poke(0x0400, 1);
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            BaseAddress = 0x1C01,
            EmitBasicStub = true
        });

        Assert.That(result.Success, Is.True);
        Assert.That(result.LoadAddress, Is.EqualTo(0x1C01));
        Assert.That(result.PrgBytes[0], Is.EqualTo(0x01));
        Assert.That(result.PrgBytes[1], Is.EqualTo(0x1C));
        // Line 10, SYS token $9E, ASCII digits of EntryPoint
        Assert.That(result.PrgBytes[4], Is.EqualTo(10));
        Assert.That(result.PrgBytes[5], Is.EqualTo(0));
        Assert.That(result.PrgBytes[6], Is.EqualTo(0x9E));

        string expectedDigits = result.EntryPoint.ToString();
        string actualDigits = Encoding.ASCII.GetString(result.PrgBytes, 7, expectedDigits.Length);
        Assert.That(actualDigits, Is.EqualTo(expectedDigits));
    }

    [Test]
    public void LongBranchRelaxation_HandlesBranchesOver127Bytes()
    {
        var sb = new StringBuilder();
        sb.AppendLine("volatile byte flag_in @ 0x305F;");
        sb.AppendLine("volatile byte out_val @ 0x3060;");
        sb.AppendLine("void main() {");
        sb.AppendLine("    if (flag_in == 1) {");
        // Emit > 150 bytes of non-eliminated volatile writes inside the taken branch
        for (int i = 0; i < 40; i++)
            sb.AppendLine($"        poke(0x3100 + {i}, {i});");
        sb.AppendLine("        out_val = 99;");
        sb.AppendLine("    } else {");
        sb.AppendLine("        out_val = 55;");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        var (host, result) = CompileAndRun(sb.ToString());
        Assert.That(result.Stats.LongBranchesRelaxed, Is.GreaterThan(0));
        Assert.That(host.Ram[0x3060], Is.EqualTo(55));
    }
}
