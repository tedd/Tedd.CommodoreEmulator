using System;
using NUnit.Framework;
using Tedd.Commodore.C128Compiler;
using Tedd.Commodore.Tests.Support;

namespace Tedd.Commodore.Tests.C128Compiler;

[TestFixture]
public sealed class CSharpJavaSyntaxTests
{
    private static (CpuTestHost Host, CompilerResult Result) CompileAndRun(string source, TargetPlatform target = TargetPlatform.C128)
    {
        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(source, new CompilerOptions
        {
            Target = target,
            EmitBasicStub = false
        });
        Assert.That(result.Success, Is.True, $"Compilation failed:\n{result.FormatDiagnostics(source)}");

        var host = new CpuTestHost();
        Array.Copy(result.MachineCode, 0, host.Ram, result.EntryPoint, result.MachineCode.Length);

        const ushort harness = 0x0200;
        host.Ram[harness + 0] = 0x20;
        host.Ram[harness + 1] = (byte)(result.EntryPoint & 0xFF);
        host.Ram[harness + 2] = (byte)(result.EntryPoint >> 8);
        host.Ram[harness + 3] = 0x4C;
        host.Ram[harness + 4] = (byte)((harness + 3) & 0xFF);
        host.Ram[harness + 5] = (byte)((harness + 3) >> 8);

        host.Cpu.S = 0xFF;
        host.Cpu.PC = harness;
        host.RunUntilJamOrTrap(2_000_000);
        Assert.That(host.TrappedPc, Is.EqualTo(harness + 3),
            $"Program did not return cleanly.\nRegisters: {host.Registers()}\nAssembly:\n{result.AssemblyListing}");

        return (host, result);
    }

    private static ushort ReadU16(byte[] ram, ushort addr) => (ushort)(ram[addr] | (ram[addr + 1] << 8));

    [Test]
    public void ConstIntIfFold_CompilesToExactSameBytesAsDirectBody()
    {
        const string withConstIf = """
            volatile byte out_val @ 0x3000;

            void main() {
                const int a = 1;
                if (a == 1) {
                    out_val = 42;
                } else {
                    out_val = 99;
                }
            }
            """;

        const string directBody = """
            volatile byte out_val @ 0x3000;

            void main() {
                out_val = 42;
            }
            """;

        var (hostFolded, resFolded) = CompileAndRun(withConstIf);
        var (hostDirect, resDirect) = CompileAndRun(directBody);

        Assert.Multiple(() =>
        {
            Assert.That(hostFolded.Ram[0x3000], Is.EqualTo(42));
            Assert.That(hostDirect.Ram[0x3000], Is.EqualTo(42));
            // Exact byte-for-byte identity with writing the body directly!
            Assert.That(resFolded.MachineCode, Is.EqualTo(resDirect.MachineCode));
            Assert.That(resFolded.AssemblyListing, Does.Not.Contain("CMP"));
            Assert.That(resFolded.AssemblyListing, Does.Not.Contain("BEQ"));
            Assert.That(resFolded.AssemblyListing, Does.Not.Contain("BNE"));
            Assert.That(resFolded.Stats.BranchesFolded, Is.GreaterThanOrEqualTo(1));
        });
    }

    [Test]
    public void CSharpStyle_NamespaceClassEnumVarForeachLengthAndStruct_ExecutesAccurately()
    {
        const string src = """
            namespace MyC64Game;

            public enum Direction {
                Up = 1,
                Down = 2,
                Left = 4,
                Right = 8
            }

            public struct Vec2 {
                public byte X;
                public byte Y;
            }

            public static class MathHelper {
                public static ushort Double(ushort v) {
                    return v + v;
                }
            }

            public class Program {
                private static volatile byte out_sum @ 0x3010;
                private static volatile byte out_len @ 0x3011;
                private static volatile byte out_dir @ 0x3012;
                private static volatile ushort out_dbl @ 0x3013;
                private static volatile byte out_vx @ 0x3015;
                private static volatile byte out_vy @ 0x3016;

                private static readonly byte[] scores = { 10, 20, 30, 40 };
                private static Vec2 playerPos;

                public static void Main() {
                    var sum = (byte)0;
                    foreach (var s in scores) {
                        sum += s;
                    }
                    out_sum = sum; // 100
                    out_len = scores.Length; // 4

                    const Direction dir = Direction.Left;
                    if (dir == Direction.Left) {
                        out_dir = (byte)dir; // 4 (folded!)
                    } else {
                        out_dir = 0;
                    }

                    out_dbl = MathHelper.Double(150); // 300 (const-call folded!)

                    playerPos.X = 12;
                    playerPos.Y = 34;
                    out_vx = playerPos.X;
                    out_vy = playerPos.Y;
                }
            }
            """;

        var (host, result) = CompileAndRun(src, TargetPlatform.C64);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0x3010], Is.EqualTo(100));
            Assert.That(host.Ram[0x3011], Is.EqualTo(4));
            Assert.That(host.Ram[0x3012], Is.EqualTo(4));
            Assert.That(ReadU16(host.Ram, 0x3013), Is.EqualTo(300));
            Assert.That(host.Ram[0x3015], Is.EqualTo(12));
            Assert.That(host.Ram[0x3016], Is.EqualTo(34));
            Assert.That(result.Stats.BranchesFolded, Is.GreaterThanOrEqualTo(1));
            Assert.That(result.Stats.ConstantCallsFolded, Is.GreaterThanOrEqualTo(1));
        });
    }

    [Test]
    public void JavaStyle_FinalBooleanNewArrayLengthAndUnsignedRightShift_ExecutesAccurately()
    {
        const string src = """
            public class JavaDemo {
                public static final int MODE = 2;
                public static volatile byte out_mode @ 0x3020;
                public static volatile byte out_len @ 0x3021;
                public static volatile ushort out_ushr @ 0x3022;
                public static volatile byte out_buf2 @ 0x3024;
                public static byte[] buffer = new byte[4];

                public static void main() {
                    boolean active = true;
                    if (MODE == 2 && active) {
                        out_mode = 77;
                    } else {
                        out_mode = 0;
                    }

                    out_len = buffer.length; // 4
                    for (var i = (byte)0; i < buffer.length; i++) {
                        buffer[i] = i + 5;
                    }
                    out_buf2 = buffer[2]; // 7

                    // Unsigned right shift >>> on negative 16-bit signed value (-16 = 0xFFF0; 0xFFF0 >>> 4 = 0x0FFF)
                    short neg = -16;
                    out_ushr = (ushort)(neg >>> 4);
                }
            }
            """;

        var (host, result) = CompileAndRun(src, TargetPlatform.C128);
        Assert.Multiple(() =>
        {
            Assert.That(host.Ram[0x3020], Is.EqualTo(77));
            Assert.That(host.Ram[0x3021], Is.EqualTo(4));
            Assert.That(ReadU16(host.Ram, 0x3022), Is.EqualTo(0x0FFF));
            Assert.That(host.Ram[0x3024], Is.EqualTo(7));
            Assert.That(result.Stats.BranchesFolded, Is.GreaterThanOrEqualTo(1));
        });
    }
}
