using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace Tedd.Commodore.Assembler.Cli;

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
        string? dumpPayloadsDir = null;
        string crtName = "C64 CARTRIDGE";
        bool verbose = false;
        var options = new AssemblerOptions();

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
                    stdout.WriteLine($"c64asm {ver}");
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
                    if (!TryParseTarget(targetStr!, out var target))
                    {
                        stderr.WriteLine($"error: unknown target '{targetStr}'. Expected c64, c128, or 6502.");
                        return 2;
                    }
                    options.Target = target;
                    break;

                case "-O":
                case "--origin":
                    if (!TryNext(args, ref i, out var originStr, stderr, arg)) return 2;
                    if (!TryParseAddress(originStr!, out var origin))
                    {
                        stderr.WriteLine($"error: invalid origin address '{originStr}'.");
                        return 2;
                    }
                    options.DefaultOrigin = origin;
                    break;

                case "-I":
                case "--include":
                    if (!TryNext(args, ref i, out var incDir, stderr, arg)) return 2;
                    options.IncludePaths.Add(incDir!);
                    break;

                case "-D":
                case "--define":
                    if (!TryNext(args, ref i, out var defStr, stderr, arg)) return 2;
                    if (!ApplyDefine(defStr!, options, stderr)) return 2;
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

                case "--dump-payloads":
                    if (!TryNext(args, ref i, out dumpPayloadsDir, stderr, arg)) return 2;
                    break;

                case "--crt-name":
                    if (!TryNext(args, ref i, out var cn, stderr, arg)) return 2;
                    crtName = cn!;
                    break;

                case "--no-illegal":
                    options.AllowIllegalOpcodes = false;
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
        if (effectiveFormat is not ("prg" or "bin" or "raw" or "crt" or "hex"))
        {
            stderr.WriteLine($"error: unsupported output format '{effectiveFormat}'. Expected prg, bin, crt, or hex.");
            return 2;
        }

        outputFile ??= Path.ChangeExtension(inputFile, effectiveFormat == "raw" ? ".bin" : "." + effectiveFormat);

        try
        {
            var result = CommodoreAssembler.AssembleFile(inputFile, options);

            foreach (var diag in result.Diagnostics)
                stderr.WriteLine(diag.ToString());

            foreach (var msg in result.Messages)
                stdout.WriteLine(msg);

            var outDir = Path.GetDirectoryName(Path.GetFullPath(outputFile));
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            switch (effectiveFormat)
            {
                case "prg":
                    File.WriteAllBytes(outputFile, result.ToPrg());
                    break;
                case "bin":
                case "raw":
                    File.WriteAllBytes(outputFile, result.ToBin());
                    break;
                case "crt":
                    File.WriteAllBytes(outputFile, result.ToCrt(crtName));
                    break;
                case "hex":
                    File.WriteAllText(outputFile, result.ToIntelHex());
                    break;
            }

            if (!string.IsNullOrEmpty(listingFile))
                File.WriteAllText(listingFile, result.ToListing());

            if (!string.IsNullOrEmpty(symbolsFile))
                File.WriteAllText(symbolsFile, result.ToSymbolTable());

            if (!string.IsNullOrEmpty(viceLabelsFile))
                File.WriteAllText(viceLabelsFile, result.ToViceLabels());

            if (!string.IsNullOrEmpty(dumpPayloadsDir))
            {
                Directory.CreateDirectory(dumpPayloadsDir);
                foreach (var kv in result.Payloads)
                {
                    string payloadPath = Path.Combine(dumpPayloadsDir, kv.Key + ".bin");
                    File.WriteAllBytes(payloadPath, kv.Value.Bytes);
                }
            }

            if (verbose)
            {
                stdout.WriteLine($"Target:   {result.Target}");
                stdout.WriteLine($"Range:    ${result.Origin:X4}-${result.EndAddress:X4} ({result.Bytes.Length} bytes, {result.PassCount} passes)");
                stdout.WriteLine($"Output:   {outputFile} ({effectiveFormat.ToUpperInvariant()})");
                if (result.Segments.Count > 0)
                {
                    stdout.WriteLine("Segments:");
                    foreach (var seg in result.Segments)
                        stdout.WriteLine($"  {seg.Name,-12} bank {seg.Bank} ${seg.Address:X4}-${seg.End:X4} ({seg.Bytes.Length} bytes){(seg.IsVirtual ? " [virtual]" : "")}");
                }
                if (result.Payloads.Count > 0)
                {
                    stdout.WriteLine("Payloads:");
                    foreach (var p in result.Payloads.Values)
                        stdout.WriteLine($"  {p.Name,-12} logical ${p.LogicalAddress:X4} ({p.Length} bytes)");
                }
            }

            return 0;
        }
        catch (AssemblerException ex)
        {
            foreach (var diag in ex.Diagnostics)
                stderr.WriteLine(diag.ToString());
            return 1;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static bool TryNext(string[] args, ref int i, out string? value, TextWriter stderr, string option)
    {
        if (i + 1 >= args.Length)
        {
            stderr.WriteLine($"error: option '{option}' requires a value.");
            value = null;
            return false;
        }
        value = args[++i];
        return true;
    }

    private static bool TryParseTarget(string s, out TargetMachine target)
    {
        switch (s.ToLowerInvariant())
        {
            case "c64":
            case "6510":
                target = TargetMachine.C64;
                return true;
            case "c128":
            case "8502":
                target = TargetMachine.C128;
                return true;
            case "6502":
            case "generic":
                target = TargetMachine.Generic6502;
                return true;
            default:
                target = TargetMachine.C64;
                return false;
        }
    }

    private static bool TryParseAddress(string s, out ushort addr)
    {
        addr = 0;
        s = s.Trim();
        if (s.StartsWith("$", StringComparison.Ordinal))
            return ushort.TryParse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr);
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ushort.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr);
        return ushort.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out addr);
    }

    private static bool ApplyDefine(string expr, AssemblerOptions options, TextWriter stderr)
    {
        int eq = expr.IndexOf('=');
        if (eq < 0)
        {
            options.Defines[expr] = 1;
            return true;
        }
        string name = expr.Substring(0, eq).Trim();
        string val = expr.Substring(eq + 1).Trim();
        if (string.IsNullOrEmpty(name))
        {
            stderr.WriteLine($"error: invalid define '{expr}'.");
            return false;
        }
        if (val.StartsWith("$", StringComparison.Ordinal) && long.TryParse(val.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hv))
        {
            options.Defines[name] = hv;
            return true;
        }
        if (val.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && long.TryParse(val.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long xhv))
        {
            options.Defines[name] = xhv;
            return true;
        }
        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long dv))
        {
            options.Defines[name] = dv;
            return true;
        }
        options.StringDefines[name] = val;
        return true;
    }

    private static string? InferFormat(string? outputFile)
    {
        if (string.IsNullOrEmpty(outputFile)) return null;
        return Path.GetExtension(outputFile).ToLowerInvariant() switch
        {
            ".prg" => "prg",
            ".bin" or ".raw" => "bin",
            ".crt" => "crt",
            ".hex" => "hex",
            _ => null,
        };
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("""
            c64asm - Modern Commodore 64 & Commodore 128 Assembler Compiler

            Usage:
              c64asm <input.asm> [options]

            Options:
              -o, --output <file>         Output file path (default: <input>.prg)
              -f, --format <fmt>          Output format: prg, bin, crt, hex
              -t, --target <machine>      Target machine: c64, c128, 6502 (default: c64)
              -O, --origin <addr>         Default origin ($0801, 0x1000, 4096)
              -I, --include <dir>         Add include/binary search directory (repeatable)
              -D, --define <NAME[=VAL]>   Define compile-time symbol (repeatable)
              -l, --listing <file>        Write assembly listing (.lst)
              -s, --symbols <file>        Write symbol table (.sym)
              --vice-labels <file>        Write VICE monitor labels (.vs)
              --dump-payloads <dir>       Export each named payload to <dir>/<name>.bin
              --crt-name <title>          Cartridge header title (for -f crt)
              --no-illegal                Disallow undocumented/illegal 6502 opcodes
              -v, --verbose               Print build summary, segments, and payloads
              -h, --help                  Show this help message
              --version                   Show version
            """);
    }
}
