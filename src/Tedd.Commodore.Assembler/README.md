# Tedd.Commodore.Assembler

A modern, zero-dependency, multi-pass **Commodore 64** and **Commodore 128** (MOS 6502 / 6510 / 8502) assembler compiler library for .NET (`net11.0` and `netstandard2.1`).

## Features

- **C64 & C128 targets**: `.target c64` / `.target c128` / `.cpu 6502|6510|8502`, all 256 NMOS opcodes (documented + undocumented/illegal with aliases, toggleable via `.illegal off`), automatic zero-page optimization with `.z`/`.a` overrides, C128 `.bank` tracking, and built-in hardware includes (`.include <c64.inc>`, `<c128.inc>`, `<vic2.inc>`, `<sid.inc>`, `<cia.inc>`, `<kernal.inc>`, `<vdc.inc>`, `<mmu.inc>`).
- **BASIC upstart stubs**: `.basicupstart` / `.basicupstart2` / `BasicUpstart2(addr)` (C64 `$0801`) and `.basicupstart128` / `BasicUpstart128(addr)` (C128 `$1C01`).
- **Named Payloads & Relocation**:
  - `.payload Name [at $addr] [inline] { ... }` — assemble code/data payloads (including relocated overlays) into named buffers.
  - `.payload Name = "file.bin" [, offset [, length]]` — load external binary payloads.
  - `.emit Name [xor $key] [, offset [, length]]` — emit payloads with optional XOR transform and slicing.
  - Introspection in expressions: `sizeof(Name)`, `Name.size`, `Name.start`, `Name.end`, `Name[i]`.
  - Programmatic injection from .NET via `AssemblerOptions.ExternalPayloads` and inspection via `AssemblerResult.Payloads`.
  - `.pseudopc $addr { ... }` / `.relocate $addr { ... }` for classic C64/C128 relocated code.
- **Variables, Constants, Expressions & Math**:
  - Immutable constants (`.const`, `=`, `.equ`) with multi-pass forward references.
  - Mutable compile-time variables (`.var`, `.eval`, `:=`, `+=`, `-=`, `*=`, `/=`, `++`, `--`).
  - Integers, floating-point (`sin`, `cos`, `round`, `sqrt`, `pow`, `PI`, etc.), strings, lists (`[1, 2, 3]`), ternary `?:`, bitwise/logical operators, `<`/`>`/`^` byte extraction.
  - `.fill count, expr` with automatic `i` loop variable (e.g., sine tables).
- **Modern Language & Preprocessor Constructs**:
  - C/KickAssembler `#` preprocessor: `#define` (object-like, function-like `#define ADD(a,b) ((a)+(b))`, brace-block multi-instruction macros, `\` line continuation), `#undef`, `#include`/`#import`, `#importonce`, `#pragma once`, `#if`/`#ifdef`/`#ifndef`/`#elif`/`#else`/`#endif`, `#error`, `#warning`, `#region`/`#endregion`.
  - `.macro` / `.endmacro`, `.function` / `.endfunction`, `.if`/`.elif`/`.else`/`.endif`, `.ifdef`/`.ifndef`, `.for`, `.while`, `.rept`.
  - `.scope` / `.namespace`, local labels (`.loop:` / `@loop:`), anonymous labels (`+`, `++`, `-`, `--`, `!:`, `!+`, `!-`).
  - `.struct` / `.enum`, `.segment`, `.zp` / `.bss`, `.align`, `.pad`, `.lobytes`, `.hibytes`.
  - PETSCII & VIC-II screen code directives (`.petscii`, `.petsciiz`, `.screencode`, `.screencodez`, `.encoding`).
  - `.assert`, `.error`, `.warn`, `.print`.
- **Output Formats**: Commodore `.prg`, raw `.bin`, C64 `.crt` cartridge, Intel `.hex`, VICE monitor labels (`.vs`), symbol tables (`.sym`), and assembly listings (`.lst`).

## Quick Start

```csharp
using Tedd.Commodore.Assembler;

var source = """
    .target c64
    .include <c64.inc>
    .basicupstart main

main:
    lda #COLOR_BLACK
    sta VIC_BORDER
    sta VIC_BG0
    rts
""";

var result = CommodoreAssembler.Assemble(source);
byte[] prg = result.ToPrg();
```

For the command-line compiler (`c64asm`), install the companion tool package `Tedd.Commodore.Assembler.Cli`:

```bash
dotnet tool install -g Tedd.Commodore.Assembler.Cli
c64asm demo.asm -o demo.prg --vice-labels demo.vs -l demo.lst
```
