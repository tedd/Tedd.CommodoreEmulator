using NUnit.Framework;
using Tedd.Commodore.C128Compiler;

namespace Tedd.Commodore.Tests.C128Compiler;

[TestFixture]
public sealed class C128CompilerOptimizationTests
{
    [Test]
    public void ConstantFoldingAndStrengthReduction_AvoidRuntimeMathHelpers()
    {
        const string src = """
            volatile byte out0 @ 0x3000;
            volatile byte out1 @ 0x3001;
            volatile byte out2 @ 0x3002;
            volatile byte out3 @ 0x3003;
            volatile byte inp @ 0x3010;

            void main() {
                const byte K = 5;
                out0 = (10 + 20) * K; // folded to 150
                byte x = inp;
                out1 = x * 8;         // strength reduced to << 3
                out2 = x / 4;         // strength reduced to >> 2
                out3 = x % 16;        // strength reduced to & 15
            }
            """;

        var opt = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            EnableOptimizations = true,
            EnablePeepholeOptimizations = true
        });
        var unopt = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            EnableOptimizations = false,
            EnablePeepholeOptimizations = false
        });

        Assert.That(opt.Success, Is.True);
        Assert.That(unopt.Success, Is.True);
        Assert.That(opt.Stats.ConstantsFolded, Is.GreaterThan(0));
        Assert.That(opt.Stats.StrengthReductions, Is.GreaterThanOrEqualTo(3));
        Assert.That(opt.AssemblyListing, Does.Not.Contain("__rt_mul8"));
        Assert.That(opt.AssemblyListing, Does.Not.Contain("__rt_udiv8"));
        Assert.That(opt.MachineCode.Length, Is.LessThan(unopt.MachineCode.Length));
    }

    [Test]
    public void DeadFunctionAndDeadBranchElimination_StripsUnusedCode()
    {
        const string src = """
            volatile byte res @ 0x3000;

            byte unused_helper(byte a) {
                return a * 7 + 3;
            }

            void main() {
                if (false) {
                    res = 99;
                } else {
                    res = 12;
                }
                return;
                res = 55;
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            EnableOptimizations = true
        });

        Assert.That(result.Success, Is.True);
        Assert.That(result.Stats.DeadFunctionsRemoved, Is.EqualTo(1));
        Assert.That(result.Stats.DeadStatementsRemoved, Is.GreaterThanOrEqualTo(2));
        Assert.That(result.AssemblyListing, Does.Not.Contain("fn_unused_helper"));
    }

    [Test]
    public void TailCallAndPeepholeOptimizations_OptimizeJsrRtsToJmp()
    {
        const string src = """
            volatile byte out_val @ 0x3000;

            noinline void leaf(byte v) {
                out_val = v + 1;
            }

            noinline void wrapper(byte x) {
                leaf(x);
            }

            void main() {
                wrapper(5);
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            EnableOptimizations = true,
            EnablePeepholeOptimizations = true
        });

        Assert.That(result.Success, Is.True);
        Assert.That(result.Stats.TailCallsOptimized, Is.GreaterThan(0));
        Assert.That(result.Stats.PeepholeOptimizations, Is.GreaterThan(0));
        Assert.That(result.AssemblyListing, Does.Contain("[tail-call]"));
    }

    [Test]
    public void AutoZeroPageAllocation_PromotesHotVariables()
    {
        const string src = """
            volatile byte out_val @ 0x3000;

            void main() {
                byte sum = 0;
                for (byte i = 0; i < 10; i++) {
                    sum += i;
                }
                out_val = sum;
            }
            """;

        var withZp = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            EnableAutoZeroPage = true
        });
        var withoutZp = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            EnableAutoZeroPage = false
        });

        Assert.That(withZp.Success, Is.True);
        Assert.That(withZp.Stats.ZeroPageVariablesAllocated, Is.GreaterThan(0));
        Assert.That(withZp.MachineCode.Length, Is.LessThan(withoutZp.MachineCode.Length));
    }

    [Test]
    public void VolatileHardwareWrites_AreNeverEliminatedByPeephole()
    {
        const string src = """
            volatile byte border @ 0xD020;

            void main() {
                border = 1;
                byte a = border;
                border = a;
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            EnableOptimizations = true,
            EnablePeepholeOptimizations = true
        });

        Assert.That(result.Success, Is.True);
        // The volatile read LDA $D020 immediately after STA $D020 must remain intact!
        Assert.That(result.AssemblyListing, Does.Contain("LDA $D020"));
    }
}
