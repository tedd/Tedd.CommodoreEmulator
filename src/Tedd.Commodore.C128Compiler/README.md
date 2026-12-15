# Tedd.Commodore.C128Compiler

An optimizing **C# / Java / C-like language compiler** targeting the **Commodore 128 (MOS 8502)** and **Commodore 64 (MOS 6510)** for .NET (`net11.0` and `netstandard2.1`).

> Full Language & Hardware API Reference: [docs/C128C-LANGUAGE-AND-API.md](../../docs/C128C-LANGUAGE-AND-API.md)

## Features

- **C# / Java / C-like syntax**: `namespace`, `class`, `struct`, `enum`, `var`, `const` / `final` / `readonly`, `byte` / `sbyte` / `ushort` / `word` / `short` / `int` / `bool` / `boolean`, `foreach`, `arr.Length` / `arr.length`, `>>>`, pointers, and hardware-mapped globals (`volatile byte border @ 0xD020;`).
- **Dual Target Support**:
  - **Commodore 128 (`TargetPlatform.C128`)**: BASIC 7.0 `$1C01` PRG stub, MMU 8722 banking (`$FF00`), 2 MHz VIC-IIe fast mode (`$D030`), 80-column VDC (`$D600`/`$D601`).
  - **Commodore 64 (`TargetPlatform.C64`)**: BASIC 2.0 `$0801` PRG stub, 6510 PLA banking (`$0001`), VIC-II, SID 6581, CIA1/2.
- **Optimizing Pipeline (`Compact`, `Balanced`, `Fast` profiles)**:
  - Constant folding & local constant propagation (`const int a = 1; if (a == 1) { ... }` compiles strictly to the taken body).
  - Compile-time evaluation of pure functions called with constant arguments.
  - Selective function inlining (`inline` / `noinline` + profile heuristics), `Fast`-mode small loop unrolling, strength reduction, dead code & dead function elimination, automatic zero-page promotion, peephole & tail-call optimization, and automatic long-branch relaxation.
- **Zero-Overhead Hardware API**: VIC-II/VIC-IIe, sprites, sprite banks & swapping, charmaps, screen drawing, SID voices/filters, joysticks, keyboard matrix, and memory bank switching — compiled directly to minimal 6502/8502 instructions with no unused runtime overhead.
- **Zero-Overhead Virtual Hardware Events**: `on raster(line)`, `on sprite_collision`, `on sprite_bg_collision`, `on cia1_timer`, `on irq`, `on nmi` (0 bytes emitted when unused; tight shared ISR with automatic multi-line raster chaining when used).
- **Full Inline Assembler**: `asm { ... }`, `asm("...")`, and top-level `asm { ... }` powered by `Tedd.Commodore.Assembler`, with direct access to C locals, parameters, globals, constants, arrays, and functions.
- **Static Analysis & Rich Diagnostics**: Clang/Rust-style carets, `"Did you mean '...'?"` suggestions, uninitialized variable flow checks, narrowing/overflow warnings, and C64/C128 I/O & ROM checks.

## Quick Start

```csharp
using Tedd.Commodore.C128Compiler;

const string source = """
    namespace Demo;

    public class Program {
        public static void Main() {
            const int FAST = 1;
            if (FAST == 1) {
                fast_mode(); // 2 MHz on C128 (if-check folded away at compile time)
            }
            vic_set_border(COLOR_BLACK);
            vic_set_bg(COLOR_BLUE);
            screen_put(0, 0, 1); // 'A' at $0400
        }
    }
    """;

CompilerResult result = C128Compiler.Compile(source, new CompilerOptions
{
    Target = TargetPlatform.C128,
    Profile = OptimizationProfile.Balanced,
    EmitBasicStub = true
});

if (!result.Success)
    Console.WriteLine(result.FormatDiagnostics(source));
else
    File.WriteAllBytes("demo.prg", result.PrgBytes);
```
