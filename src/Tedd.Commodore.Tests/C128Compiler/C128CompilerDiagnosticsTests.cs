using System.Linq;
using NUnit.Framework;
using Tedd.Commodore.C128Compiler;
using Tedd.Commodore.C128Compiler.Diagnostics;

namespace Tedd.Commodore.Tests.C128Compiler;

[TestFixture]
public sealed class C128CompilerDiagnosticsTests
{
    [Test]
    public void UndefinedIdentifier_ProducesDescriptiveErrorWithSuggestionAndCaret()
    {
        const string src = """
            void main() {
                byte counter = 1;
                counter = countre + 1;
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src);
        Assert.That(result.Success, Is.False);
        var err = result.Errors.First(e => e.Code == "C128E234");
        Assert.That(err.Hint, Does.Contain("counter"));

        string formatted = err.Format(src);
        Assert.That(formatted, Does.Contain("countre"));
        Assert.That(formatted, Does.Contain("^^^^^^^"));
        Assert.That(formatted, Does.Contain("help: Did you mean 'counter'?"));
    }

    [Test]
    public void SemanticErrors_CatchDivByZero_OutOfBounds_ConstWrite_MissingReturn()
    {
        const string src = """
            const byte MAX = 4;
            byte arr[4];

            byte bad_func(byte x) {
                if (x > 0) return x;
            }

            void main() {
                MAX = 5;
                byte a = 10 / 0;
                byte b = arr[4];
                byte c = bad_func(a + b);
                poke(0x3000, c);
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src);
        Assert.That(result.Success, Is.False);
        var codes = result.Errors.Select(e => e.Code).ToHashSet();
        Assert.Multiple(() =>
        {
            Assert.That(codes, Does.Contain("C128E254")); // write to const
            Assert.That(codes, Does.Contain("C128E241")); // div by zero
            Assert.That(codes, Does.Contain("C128E249")); // array out of bounds
        });
    }

    [Test]
    public void MissingReturnPath_ReportsError()
    {
        const string src = """
            byte compute(byte x) {
                if (x > 10) return 1;
            }

            void main() {
                poke(0x3000, compute(5));
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src);
        Assert.That(result.Success, Is.False);
        Assert.That(result.Errors.Any(e => e.Code == "C128E260"), Is.True);
    }

    [Test]
    public void StaticAnalysis_CatchesUninitializedLocal_UnreachableCode_AssignmentInCondition()
    {
        const string src = """
            volatile byte out_val @ 0x3000;

            void main() {
                byte uninit;
                byte x = uninit + 1;
                if (x = 5) {
                    out_val = x;
                }
                return;
                out_val = 99;
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src);
        Assert.That(result.Success, Is.True);
        var codes = result.Warnings.Select(w => w.Code).ToHashSet();
        Assert.Multiple(() =>
        {
            Assert.That(codes, Does.Contain("C128W309")); // uninitialized local
            Assert.That(codes, Does.Contain("C128W307")); // assignment in condition
            Assert.That(codes, Does.Contain("C128W305")); // unreachable code
        });
    }

    [Test]
    public void StaticAnalysis_CatchesNarrowing_Overflow_Tautology_ShiftOutOfRange()
    {
        const string src = """
            volatile byte out_val @ 0x3000;

            void main() {
                byte overflow = 300;
                word big = 1000;
                byte narrow = big;
                byte shifted = narrow << 8;
                if (overflow < 0) {
                    out_val = shifted;
                }
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src);
        Assert.That(result.Success, Is.True);
        var codes = result.Warnings.Select(w => w.Code).ToHashSet();
        Assert.Multiple(() =>
        {
            Assert.That(codes, Does.Contain("C128W314")); // constant overflow
            Assert.That(codes, Does.Contain("C128W315")); // implicit narrowing
            Assert.That(codes, Does.Contain("C128W313")); // shift count out of range
            Assert.That(codes, Does.Contain("C128W311")); // unsigned < 0 always false
        });
    }

    [Test]
    public void StaticAnalysis_CatchesC128NonVolatileIoAndKernalRomWrite()
    {
        const string src = """
            byte bad_border @ 0xD020;

            void main() {
                bad_border = 2;
                poke(0xE000, 1);
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src);
        Assert.That(result.Success, Is.True);
        var codes = result.Warnings.Select(w => w.Code).ToHashSet();
        Assert.Multiple(() =>
        {
            Assert.That(codes, Does.Contain("C128W316")); // non-volatile I/O access
            Assert.That(codes, Does.Contain("C128W317")); // KERNAL ROM write
        });
    }

    [Test]
    public void WarningsAsErrors_FailsCompilationOnStaticAnalysisWarning()
    {
        const string src = """
            void main() {
                byte unused_var = 5;
            }
            """;

        var result = Tedd.Commodore.C128Compiler.C128Compiler.Compile(src, new CompilerOptions
        {
            WarningsAsErrors = true
        });

        Assert.That(result.Success, Is.False);
        Assert.That(result.Errors.Any(e => e.Code == "C128W304"), Is.True);
    }
}
