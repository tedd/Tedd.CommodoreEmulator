using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace Tedd.Commodore.C128Compiler.Cli;

public static class Program
{
    public static int Main(string[] args) => CliRunner.Run(args, Console.Out, Console.Error);
}

public static class CliRunner
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            PrintUsage(stdout);
            return 1;
        }

        string? inputFile = null;
        string? outputFile = null;
        string? format = null;
        string? listingFile = null;
        string? symbolsFile = null;
        string? viceLabelsFile = null;
        bool verbose = false;

        var target = TargetPlatform.C128;
        var profile = OptimizationProfile.Balanced;
        ushort? baseAddress = null;
        bool emitBasicStub = true;
        bool enableOpt = true;
        bool enablePeephole = true;
        bool enableZp = true;
        bool enableStaticAnalysis = true;
        bool warningsAsErrors = false;
        bool useRamIrqVector = true;
        var defines = new Dictionary<string, string>(StringComparer.Ordinal);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    PrintUsage(stdout);
                    return 0;

                case "--version":
                {
                    var ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.1.0";
                    stdout.WriteLine($"c128c {ver}");
                    return 0;
                }

                case "-o":
                case "--output":
                    if (!TryNext(args, ref i, out outputFile, stderr, arg)) return 2;
                    break;

                case "-f":
                case "--format":
                    if (!TryNext(args, ref i, out format, stderr, arg)) return 2;
                    break;

                case "-t":
                case "--target":
                    if (!TryNext(args, ref i, out var targetStr, stderr, arg)) return 2;
                    if (!TryParseTarget(targetStr!, out target))
                    {
                        stderr.WriteLine($"error: unknown target '{targetStr}'. Expected c128 or c64.");
                        return 2;
                    }
                    break;

                case "-p":
                case "--profile":
                    if (!TryNext(args, ref i, out var profStr, stderr, arg)) return 2;
                    if (!TryParseProfile(profStr!, out profile))
                    {
                        stderr.WriteLine($"error: unknown profile '{profStr}'. Expected compact, balanced, or fast.");
                        return 2;
                    }
                    break;

                case "-O0":
                    enableOpt = false;
                    enablePeephole = false;
                    break;
                case "-Os":
                    profile = OptimizationProfile.Compact;
                    break;
                case "-O2":
                    profile = OptimizationProfile.Balanced;
                    break;
                case "-O3":
                    profile = OptimizationProfile.Fast;
                    break;

                case "-O":
                case "--origin":
                    if (!TryNext(args, ref i, out var originStr, stderr, arg)) return 2;
                    if (!TryParseAddress(originStr!, out ushort origin))
                    {
                        stderr.WriteLine($"error: invalid origin address '{originStr}'.");
                        return 2;
                    }
                    baseAddress = origin;
                    break;

                case "-D":
                case "--define":
                    if (!TryNext(args, ref i, out var defStr, stderr, arg)) return 2;
                    ApplyDefine(defStr!, defines);
                    break;

                case "--no-basic-stub":
                    emitBasicStub = false;
                    break;

                case "--no-opt":
                    enableOpt = false;
                    break;

                case "--no-peephole":
                    enablePeephole = false;
                    break;

                case "--no-zp":
                    enableZp = false;
                    break;

                case "--no-static-analysis":
                    enableStaticAnalysis = false;
                    break;

                case "--hw-irq-vector":
                    useRamIrqVector = false;
                    break;

                case "-Werror":
                case "--warnings-as-errors":
                    warningsAsErrors = true;
                    break;

                case "-l":
                case "--listing":
                    if (!TryNext(args, ref i, out listingFile, stderr, arg)) return 2;
                    break;

                case "-s":
                case "--symbols":
                    if (!TryNext(args, ref i, out symbolsFile, stderr, arg)) return 2;
                    break;

                case "--vice-labels":
                    if (!TryNext(args, ref i, out viceLabelsFile, stderr, arg)) return 2;
                    break;

                case "-v":
                case "--verbose":
                    verbose = true;
                    break;

                default:
                    if (arg.StartsWith("-", StringComparison.Ordinal))
                    {
                        stderr.WriteLine($"error: unknown option '{arg}'. Use --help for usage.");
                        return 2;
                    }
                    if (inputFile is not null)
                    {
                        stderr.WriteLine($"error: multiple input files specified ('{inputFile}' and '{arg}').");
                        return 2;
                    }
                    inputFile = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(inputFile))
        {
            stderr.WriteLine("error: no input file specified.");
            return 2;
        }

        if (!File.Exists(inputFile))
        {
            stderr.WriteLine($"error: input file '{inputFile}' not found.");
            return 1;
        }

        string effectiveFormat = (format ?? InferFormat(outputFile) ?? "prg").ToLowerInvariant();
        if (effectiveFormat is not ("prg" or "bin" or "raw" or "asm"))
        {
            stderr.WriteLine($"error: unsupported output format '{effectiveFormat}'. Expected prg, bin, or asm.");
            return 2;
        }

        string source = File.ReadAllText(inputFile);
        var options = new CompilerOptions
        {
            Target = target,
            Profile = profile,
            BaseAddress = baseAddress,
            EmitBasicStub = emitBasicStub,
            EnableOptimizations = enableOpt,
            EnablePeepholeOptimizations = enablePeephole,
            EnableAutoZeroPage = enableZp,
            EnableStaticAnalysis = enableStaticAnalysis,
            WarningsAsErrors = warningsAsErrors,
            UseRamIrqVector = useRamIrqVector,
            SourceName = inputFile
        };
        foreach (var kv in defines)
            options.Defines[kv.Key] = kv.Value;

        var result = C128Compiler.Compile(source, options);

        // Always print diagnostics (warnings & errors) to stderr
        if (result.Diagnostics.Count > 0)
            stderr.WriteLine(result.FormatDiagnostics(source));

        if (!result.Success)
            return 1;

        string outPath = outputFile ?? Path.ChangeExtension(inputFile, effectiveFormat == "raw" ? ".bin" : "." + effectiveFormat);
        EnsureParentDir(outPath);

        switch (effectiveFormat)
        {
            case "prg":
                File.WriteAllBytes(outPath, result.PrgBytes);
                break;
            case "bin":
            case "raw":
                File.WriteAllBytes(outPath, result.MachineCode);
                break;
            case "asm":
                File.WriteAllText(outPath, result.AssemblyListing, Encoding.UTF8);
                break;
        }

        if (listingFile is not null)
        {
            EnsureParentDir(listingFile);
            File.WriteAllText(listingFile, result.AssemblyListing, Encoding.UTF8);
        }

        if (symbolsFile is not null)
        {
            EnsureParentDir(symbolsFile);
            File.WriteAllText(symbolsFile, FormatSymbolTable(result.Symbols), Encoding.UTF8);
        }

        if (viceLabelsFile is not null)
        {
            EnsureParentDir(viceLabelsFile);
            File.WriteAllText(viceLabelsFile, FormatViceLabels(result.Symbols), Encoding.UTF8);
        }

        if (verbose)
        {
            var s = result.Stats;
            stdout.WriteLine($"Compiled '{inputFile}' -> '{outPath}' ({effectiveFormat.ToUpperInvariant()})");
            stdout.WriteLine($"  Target: {result.Target}, Profile: {profile}, Load: ${result.LoadAddress:X4}, Entry: ${result.EntryPoint:X4}");
            stdout.WriteLine($"  Size: {result.MachineCode.Length} bytes machine code, {result.PrgBytes.Length} bytes PRG");
            stdout.WriteLine($"  Optimizations: constFold={s.ConstantsFolded}, constCalls={s.ConstantCallsFolded}, branchFold={s.BranchesFolded}, inline={s.FunctionsInlined}, unroll={s.LoopsUnrolled}, strRed={s.StrengthReductions}, peephole={s.PeepholeOptimizations}, tailCalls={s.TailCallsOptimized}, zpVars={s.ZeroPageVariablesAllocated}, deadFns={s.DeadFunctionsRemoved}");
        }

        return 0;
    }

    private static string FormatSymbolTable(IReadOnlyDictionary<string, ushort> symbols)
    {
        var sb = new StringBuilder();
        foreach (var kv in symbols.OrderBy(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal))
            sb.AppendLine($"${kv.Value:X4}  {kv.Key}");
        return sb.ToString();
    }

    private static string FormatViceLabels(IReadOnlyDictionary<string, ushort> symbols)
    {
        var sb = new StringBuilder();
        foreach (var kv in symbols.OrderBy(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal))
            sb.AppendLine($"al C:{kv.Value:x4} .{kv.Key}");
        return sb.ToString();
    }

    private static void EnsureParentDir(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    private static bool TryNext(string[] args, ref int index, out string? value, TextWriter stderr, string flag)
    {
        if (index + 1 >= args.Length)
        {
            stderr.WriteLine($"error: option '{flag}' requires an argument.");
            value = null;
            return false;
        }
        value = args[++index];
        return true;
    }

    private static bool TryParseTarget(string s, out TargetPlatform target)
    {
        switch (s.Trim().ToLowerInvariant())
        {
            case "c128": case "128": target = TargetPlatform.C128; return true;
            case "c64": case "64": target = TargetPlatform.C64; return true;
            default: target = TargetPlatform.C128; return false;
        }
    }

    private static bool TryParseProfile(string s, out OptimizationProfile profile)
    {
        switch (s.Trim().ToLowerInvariant())
        {
            case "compact": case "size": profile = OptimizationProfile.Compact; return true;
            case "balanced": case "default": profile = OptimizationProfile.Balanced; return true;
            case "fast": case "speed": profile = OptimizationProfile.Fast; return true;
            default: profile = OptimizationProfile.Balanced; return false;
        }
    }

    private static bool TryParseAddress(string s, out ushort addr)
    {
        s = s.Trim();
        if (s.StartsWith("$", StringComparison.Ordinal))
            return ushort.TryParse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr);
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ushort.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr);
        return ushort.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out addr);
    }

    private static void ApplyDefine(string def, Dictionary<string, string> defines)
    {
        int eq = def.IndexOf('=');
        if (eq < 0) defines[def.Trim()] = "1";
        else defines[def.Substring(0, eq).Trim()] = def.Substring(eq + 1).Trim();
    }

    private static string? InferFormat(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return Path.GetExtension(path).TrimStart('.').ToLowerInvariant() switch
        {
            "prg" => "prg",
            "bin" or "raw" => "bin",
            "asm" or "s" => "asm",
            _ => null
        };
    }

    private static void PrintUsage(TextWriter w)
    {
        w.WriteLine("c128c - Commodore 128 & Commodore 64 optimizing C#/Java/C-like compiler");
        w.WriteLine();
        w.WriteLine("Usage: c128c <input.c128> [options]");
        w.WriteLine();
        w.WriteLine("Options:");
        w.WriteLine("  -o, --output <file>         Output file path (default: <input>.prg)");
        w.WriteLine("  -f, --format <fmt>          Output format: prg, bin, asm (default: inferred or prg)");
        w.WriteLine("  -t, --target <machine>      Target machine: c128 (default) or c64");
        w.WriteLine("  -p, --profile <profile>     Optimization profile: compact, balanced, fast");
        w.WriteLine("  -O0 / -Os / -O2 / -O3       Shorthand for no-opt / compact / balanced / fast");
        w.WriteLine("  -O, --origin <addr>         Base load address (e.g. $1C01, $0801, 0x1300)");
        w.WriteLine("  -D, --define <NAME[=VAL]>   Pre-define a preprocessor macro");
        w.WriteLine("      --no-basic-stub         Omit Commodore BASIC '10 SYS' upstart header");
        w.WriteLine("      --no-opt                Disable AST/IR optimizations");
        w.WriteLine("      --no-peephole           Disable 6502 peephole optimizations");
        w.WriteLine("      --no-zp                 Disable automatic zero-page promotion");
        w.WriteLine("      --no-static-analysis    Disable static analysis warnings");
        w.WriteLine("      --hw-irq-vector         Install event ISRs at $FFFE/$FFFA instead of $0314/$0318");
        w.WriteLine("  -Werror, --warnings-as-errors Treat warnings as errors");
        w.WriteLine("  -l, --listing <file>        Write annotated assembly listing (.lst)");
        w.WriteLine("  -s, --symbols <file>        Write symbol table (.sym)");
        w.WriteLine("      --vice-labels <file>    Write VICE monitor labels (.vs)");
        w.WriteLine("  -v, --verbose               Print summary and optimization statistics");
        w.WriteLine("      --version               Print compiler version");
        w.WriteLine("  -h, --help                  Show this help");
    }
}
