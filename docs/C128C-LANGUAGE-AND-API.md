# C128C Language & Commodore 64 / 128 Hardware API Reference

`Tedd.Commodore.C128Compiler` compiles a C# / Java / C-like language directly into native **MOS 8502 (Commodore 128)** and **MOS 6510 (Commodore 64)** machine code, `.PRG` executables, and annotated assembly listings.

---

## Table of Contents

1. [Targets & Memory Model](#1-targets--memory-model)
2. [Language Reference](#2-language-reference)
   - [Program Structure (C#, Java & C Styles)](#21-program-structure-c-java--c-styles)
   - [Types & Literals](#22-types--literals)
   - [Qualifiers & Hardware-Mapped Variables](#23-qualifiers--hardware-mapped-variables)
   - [Enums, Structs, Arrays & Pointers](#24-enums-structs-arrays--pointers)
   - [Operators & Control Flow](#25-operators--control-flow)
   - [Preprocessor & Built-In Headers](#26-preprocessor--built-in-headers)
3. [Optimizations & Profiles](#3-optimizations--profiles)
4. [Zero-Overhead Hardware & Game API](#4-zero-overhead-hardware--game-api)
   - [Core CPU & Memory Bank Switching](#41-core-cpu--memory-bank-switching)
   - [VIC-II / VIC-IIe Video & Raster](#42-vic-ii--vic-iie-video--raster)
   - [Sprites, Sprite Banks, Pointers & Swapping](#43-sprites-sprite-banks-pointers--swapping)
   - [Charmaps, Pointers & Screen Drawing](#44-charmaps-pointers--screen-drawing)
   - [SID 6581 Sound & Sound Banks](#45-sid-6581-sound--sound-banks)
   - [Joysticks & Keyboard Matrix](#46-joysticks--keyboard-matrix)
   - [C128-Only Extensions (2 MHz & 80-Column VDC)](#47-c128-only-extensions-2-mhz--80-column-vdc)
5. [Virtual Hardware Events (`on ...`)](#5-virtual-hardware-events-on-)
6. [Inline Assembler (`Tedd.Commodore.Assembler`)](#6-inline-assembler-teddcommodoreassembler)
7. [Static Analysis & Diagnostic Codes](#7-static-analysis--diagnostic-codes)
8. [.NET Compiler API](#8-net-compiler-api)

---

## 1. Targets & Memory Model

Set `CompilerOptions.Target` to target either machine:

| Feature | `TargetPlatform.C128` (default) | `TargetPlatform.C64` |
|---|---|---|
| CPU | MOS 8502 (1 MHz / 2 MHz) | MOS 6510 (1 MHz) |
| Default PRG Load Address (`EmitBasicStub = true`) | `$1C01` (BASIC 7.0 `10 SYS ...`) | `$0801` (BASIC 2.0 `10 SYS ...`) |
| Default Raw Load Address (`EmitBasicStub = false`) | `$1300` | `$1000` |
| Default Compiler Zero Page | `$02–$8F` | `$02–$8F` |
| `set_bank(cfg)` target register | `$FF00` (MMU 8722 CR) | `$0001` (6510 PLA Port) |
| Compile-time defines | `TARGET_C128 = 1`, `TARGET_C64 = 0` | `TARGET_C64 = 1`, `TARGET_C128 = 0` |
| ROM overlap warning threshold | `$4000` (BASIC 7.0 ROM) | `$A000` (BASIC 2.0 ROM) |

Platform-specific intrinsics are checked at compile time (`C128E270`): calling `fast_mode()`, `slow_mode()`, `vdc_read()`, `vdc_write()`, `c128_set_ram_bank()`, or `c128_set_common_ram()` on `TargetPlatform.C64` (or `c64_set_pla()` on `TargetPlatform.C128`) produces a compile error.

---

## 2. Language Reference

### 2.1 Program Structure (C#, Java & C Styles)

Every program requires an entry point named `main()` or `Main()` (either top-level or inside a `class`).

**C# style:**
```csharp
namespace MyGame;

public enum Mode { Title = 0, Playing = 1 }

public class Program {
    private static volatile byte border @ VIC_BORDER;

    public static void Main() {
        const Mode m = Mode.Playing;
        if (m == Mode.Playing) {
            border = COLOR_BLACK;
        }
    }
}
```

**Java style:**
```java
public class Demo {
    public static final int SPEED = 2;
    public static byte[] scores = new byte[4];

    public static void main() {
        boolean active = true;
        for (var i = (byte)0; i < scores.length; i++) {
            scores[i] = i * SPEED;
        }
    }
}
```

**C style:**
```c
#include <c128.h>

void main() {
    fast_mode();
    vic_set_border(COLOR_BLUE);
}
```

- Visibility and static modifiers (`public`, `private`, `internal`, `protected`, `static`) are accepted on classes, structs, enums, fields, and methods.
- Block namespaces (`namespace Foo { ... }`) and C# file-scoped namespaces (`namespace Foo;`) are supported.
- Static class members are accessed via `ClassName.Method(...)` and `ClassName.Field` (or unqualified within the same class).

### 2.2 Types & Literals

| Type | Aliases | Size | Range |
|---|---|---|---|
| `void` | — | 0 | Return type only |
| `bool` | `boolean` | 1 byte | `false` (`0`), `true` (`1`) |
| `byte` | `u8`, `uint8`, `uint8_t`, `char`, `unsigned char` | 1 byte | `0..255` |
| `sbyte` | `i8`, `int8`, `int8_t`, `signed char` | 1 byte | `-128..127` |
| `ushort` | `word`, `u16`, `uint16`, `uint16_t`, `unsigned int` | 2 bytes | `0..65535` |
| `int` | `short`, `i16`, `int16`, `int16_t`, `signed int` | 2 bytes | `-32768..32767` |
| `T*` | Pointer to `T` | 2 bytes | `$0000..$FFFF` |
| `T[N]` / `T[]` | Fixed-size array | `N * sizeof(T)` | 0-indexed |
| `var` | Local type inference | Inferred | Must have initializer |

**Literals:**
- Decimal: `42`, `1000`, `1_000`
- Hexadecimal: `0xD020` or `$D020`
- Binary: `0b1010_0101`
- Character: `'A'`, `'\n'` (PETSCII CR `$0D`), `'\0'`, `'\x41'`
- PETSCII string: `"HELLO"` (NUL-terminated `const byte*`)
- Screen-code string: `@"HELLO"` (VIC-II screen codes, e.g. `'A' = 1`, NUL-terminated `const byte*`)
- Boolean & null: `true`, `false`, `null` (`0`)

### 2.3 Qualifiers & Hardware-Mapped Variables

| Qualifier | Meaning |
|---|---|
| `const` / `final` / `readonly` | Immutable; scalar constants are folded at compile time with 0 bytes of RAM allocated. |
| `volatile` | Prevents optimizer & peephole passes from caching, reordering, or eliminating reads/writes. Recommended for all hardware registers (`$D000–$DFFF`, `$FF00–$FF04`). |
| `zeropage` / `zp` | Requests placement in fast 3-cycle zero page (`$02–$8F`). |
| `inline` / `noinline` | Advises or forbids function inlining. |
| `@ <addr>` | Binds a global scalar or array to an exact hardware/memory address, e.g. `volatile byte border @ 0xD020;` or `volatile byte screen[1000] @ 0x0400;`. |

### 2.4 Enums, Structs, Arrays & Pointers

- **Enums** are zero-overhead compile-time integer constants:
  ```csharp
  enum State { Idle = 0, Running, Paused }
  State s = State.Running; // compiles directly to LDA #$01
  ```
- **Structs** can be declared with `struct Vec2 { public byte X; public byte Y; }` and used either as `Vec2 p;` (C#/Java style) or `struct Vec2 p;` (C style), with `.` and `->` member access.
- **Arrays**:
  - C#/Java style: `byte[] table = { 1, 2, 3 };`, `byte[] buf = new byte[16];`
  - C style: `const byte table[] = { 1, 2, 3 };`, `byte buf[16];`
  - `.Length` (C#) and `.length` (Java) fold at compile time directly to the constant length.
- **Pointers**: `&x`, `*p`, `p[i]`, pointer arithmetic (`ushort*` scales by 2), and `*(volatile byte*)0xD020 = 6;`.

### 2.5 Operators & Control Flow

- **Arithmetic & Bitwise**: `+`, `-`, `*`, `/`, `%`, `&`, `|`, `^`, `~`, `<<`, `>>` (arithmetic for signed, logical for unsigned), `>>>` (unsigned right shift).
- **Assignment**: `=`, `+=`, `-=`, `*=`, `/=`, `%=`, `&=`, `|=`, `^=`, `<<=`, `>>=`, `++`, `--`.
- **Comparison & Logic**: `==`, `!=`, `<`, `<=`, `>`, `>=`, `!`, `&&` (short-circuit), `||` (short-circuit), `cond ? a : b`, `(type)expr`, `sizeof(type)`.
- **Control Flow**: `if`/`else`, `while`, `do { ... } while (...);`, `for`, `foreach (var x in arr)`, `switch`/`case`/`default`, `break`, `continue`, `return`.
- **Recursion**: Automatically detected via call-graph analysis. Non-recursive functions use fast zero-overhead static parameter/local slots; recursive functions automatically save and restore their frame on the hardware stack.

### 2.6 Preprocessor & Built-In Headers

Supported directives: `#define NAME value`, `#undef NAME`, `#include <header.h>`.

When `CompilerOptions.IncludeBuiltInC128Symbols` is `true` (default), target hardware constants are pre-defined automatically. Explicit `#include` headers are also available:

| Header | Contents |
|---|---|
| `<c128.h>` | All C128 headers (VIC, sprites, screen, charmap, CIA, joystick, keyboard, SID, MMU, VDC, events) |
| `<c64.h>` | All C64 headers (VIC, sprites, screen, charmap, CIA, joystick, keyboard, SID, PLA, events) |
| `<vic.h>` | `VIC_SPR0_X..VIC_SPR7_Y`, `VIC_SPR_MSB_X`, `VIC_CTRL1/2`, `VIC_RASTER`, `VIC_SPRITE_EN`, `VIC_MEM_PTR`, `VIC_IRQ_FLAG/MASK`, `VIC_BORDER`, `VIC_BG0..3`, `VIC_CLOCK`, `SCREEN_RAM`, `SPRITE_PTRS`, `COLOR_RAM`, `VIC_BANK0..3`, `COLOR_BLACK..COLOR_LIGHT_GRAY` |
| `<sprites.h>` | `SPRITE_0..SPRITE_7`, `SPRITE_PTR_OFFSET` (`$03F8`), `SPRITE_BLOCK_SIZE` (`64`) |
| `<screen.h>` | `SCREEN_WIDTH` (`40`), `SCREEN_HEIGHT` (`25`), `SCREEN_SIZE` (`1000`) |
| `<charmap.h>` | `CHAR_ROM_UPPER` (`$1000`), `CHAR_ROM_LOWER` (`$1800`), `CHAR_SLOT_UPPER`, `CHAR_SLOT_LOWER` |
| `<sid.h>` | Voice 1–3 registers (`$D400–$D414`), filter/volume (`$D415–$D418`), `SID_GATE`, `SID_WAVE_TRI/SAW/PULSE/NOISE`, `SID_FILT_LP/BP/HP`, `NOTE_C4..NOTE_C5` |
| `<cia.h>` | `CIA1_PRA..CIA1_CRB` (`$DC00–$DC0F`), `CIA2_PRA..CIA2_CRB` (`$DD00–$DD0F`) |
| `<joystick.h>` | `JOY_PORT1`, `JOY_PORT2`, `JOY_UP`, `JOY_DOWN`, `JOY_LEFT`, `JOY_RIGHT`, `JOY_FIRE` |
| `<keyboard.h>` | `KEY_ROW_0..KEY_ROW_7`, `KEY_SPACE_ROW/COL`, `KEY_RETURN_ROW/COL`, `KEY_RUNSTOP_ROW/COL` |
| `<mmu.h>` | `MMU_CR` (`$FF00`), `MMU_PCRA..D`, `MMU_MCR`, `MMU_RCR`, `MMU_BANK15`, `MMU_BANK0_RAM/IO`, `MMU_BANK1_RAM/IO` |
| `<vdc.h>` | `VDC_ADDR` (`$D600`), `VDC_STATUS` (`$D600`), `VDC_DATA` (`$D601`) |
| `<events.h>` | `IRQ_VEC_LO/HI` (`$0314/$0315`), `NMI_VEC_LO/HI` (`$0318/$0319`), `HW_IRQ_VEC`, `HW_NMI_VEC` |

---

## 3. Optimizations & Profiles

Select a profile via `CompilerOptions.Profile`:

| Profile | Behavior |
|---|---|
| `OptimizationProfile.Compact` | Minimizes code size. Only inlines single-expression or `inline`-marked tiny helpers; keeps loops rolled; avoids code-expanding shift-add multiplies. |
| `OptimizationProfile.Balanced` *(default)* | Good balance of size and speed. Selective inlining of small/single-use functions, power-of-two & `* 3` strength reduction, constant folding/propagation. |
| `OptimizationProfile.Fast` | Maximizes 6502/8502 cycle speed. Higher inline threshold, unrolls small constant-bound `for`/`foreach` loops (<= 8 iterations), aggressive shift-add multiplies (`* 3`, `* 5`, `* 10`). |

### Optimization Passes
1. **Constant Folding & Local Constant Propagation**:
   ```csharp
   const int a = 1;
   if (a == 1) {
       out_val = 42;
   } else {
       out_val = 99;
   }
   ```
   Compiles byte-for-byte identically to `out_val = 42;` (`LDA #$2A; STA $3000; RTS`) — zero comparison, zero branch, zero dead code, zero RAM allocated for `a`. Works identically for `final`, `readonly`, `enum` members, `arr.Length`, and propagated local constants in `if`, `while`, `for`, `switch`, and `?:`.
2. **Compile-Time Function Evaluation**: Pure functions (including recursive ones like `fib(10)` or `square(9)`) called with all-constant arguments are evaluated at compile time and replaced with their constant result.
3. **Selective Function Inlining**: Inlines small or single-use non-recursive functions where beneficial; respects `inline` and `noinline`.
4. **Strength Reduction**: Replaces `* 2^n`, unsigned `/ 2^n`, and unsigned `% 2^n` with `ASL`/`LSR`/`AND` (avoiding emitting runtime math helpers altogether).
5. **Dead Code & Dead Function Elimination**: Removes unreachable statements, constant-false branches, and uncalled functions.
6. **Automatic Zero-Page Promotion**: Automatically places hot 1–2 byte variables and pointers in safe zero page (`$02–$8F`).
7. **On-Demand Runtime Helpers**: 8/16-bit multiply and divide routines (`__rt_mul8`, `__rt_mul16`, `__rt_udiv8`, `__rt_udiv16`, `__rt_sdiv16`) are emitted **only** when actually needed.
8. **Peephole & Tail-Call Optimization**: Eliminates redundant `STA X; LDA X`, `PHA; PLA`, `CMP #$00` before `BEQ`/`BNE`, `JMP L; L:`, and rewrites `JSR fn; RTS` into `JMP fn` (never touching `volatile` instructions).
9. **Long-Branch Relaxation**: Automatically rewrites out-of-range relative branches (> 127 bytes) into inverted-branch + `JMP`.

---

## 4. Zero-Overhead Hardware & Game API

All hardware intrinsics compile **directly inline** to the minimal 6502/6510/8502 instructions (or fold to compile-time constants when given constant arguments). Unused API functions emit **0 bytes**.

### 4.1 Core CPU & Memory Bank Switching

| Function | Description | Hardware Effect |
|---|---|---|
| `byte peek(ushort addr)` | Read memory byte (`$0000–$FFFF`) | `LDA addr` (or `(zp),Y`) |
| `void poke(ushort addr, byte val)` | Write memory byte (`$0000–$FFFF`) | `STA addr` (or `(zp),Y`) |
| `ushort peek16(ushort addr)` | Read 16-bit little-endian word (`$0000–$FFFF`) | `LDA addr; LDX addr+1` |
| `void poke16(ushort addr, ushort val)` | Write 16-bit little-endian word (`$0000–$FFFF`) | `STA addr; STX addr+1` |
| `void memset(ushort dst, byte val, ushort count)` | Fill `count` bytes anywhere in `$0000–$FFFF` | Fast page-loop fill |
| `void memcpy(ushort dst, ushort src, ushort count)` | Copy `count` bytes anywhere in `$0000–$FFFF` | Fast page-loop copy |
| `byte peek_bank(byte bank, ushort addr)` | Read any byte across all **128KB** (Bank 0 or 1) *(C128 only)* | Atomic `PHP/SEI`, `$FF00` `$3F`/`$7F`, read, restore |
| `void poke_bank(byte bank, ushort addr, byte val)` | Write any byte across all **128KB** (Bank 0 or 1) *(C128 only)* | Atomic `PHP/SEI`, `$FF00` `$3F`/`$7F`, write, restore |
| `ushort peek16_bank(byte bank, ushort addr)` | Read 16-bit word from Bank 0 or 1 *(C128 only)* | Atomic banked 16-bit read |
| `void poke16_bank(byte bank, ushort addr, ushort val)` | Write 16-bit word to Bank 0 or 1 *(C128 only)* | Atomic banked 16-bit write |
| `byte peek_ram(ushort addr)` | Read underlying 64KB RAM under BASIC/I/O/KERNAL *(C64 only)* | Atomic `PHP/SEI`, `$01 = $30`, read, restore |
| `void poke_ram(ushort addr, byte val)` | Write underlying 64KB RAM under BASIC/I/O/KERNAL *(C64 only)* | Atomic `PHP/SEI`, `$01 = $30`, write, restore |
| `void set_bank(byte cfg)` | Target-aware bank switch | `STA $FF00` (C128) / `STA $01` (C64) |
| `void c64_set_pla(byte cfg)` | C64 6510 PLA bank config *(C64 only)* | `STA $01` |
| `void c128_set_ram_bank(byte bank)` | C128 RAM bank 0 or 1 *(C128 only)* | `STA $FF00` (`$3E` / `$7E`) |
| `void c128_set_common_ram(byte rcr)` | C128 MMU common RAM config *(C128 only)* | `STA $D506` |
| `void sei()` / `void cli()` / `void nop()` | CPU interrupt control / NOP | `SEI` / `CLI` / `NOP` |
| `void kernal_chrout(byte ch)` | Output PETSCII character via KERNAL | `LDA ch; JSR $FFD2` |

### 4.2 VIC-II / VIC-IIe Video & Raster

| Function | Description | Registers |
|---|---|---|
| `void vic_set_bank(byte bank)` | Select 16K VIC bank `0..3` (`$0000`, `$4000`, `$8000`, `$C000`) | CIA2 `$DD00` bits 0–1 (inverted) |
| `void vic_set_screen_char(byte screenSlot, byte charSlot)` | Set screen (0–15) & charset (0–7) pointers | `$D018` (constant-folded when constant!) |
| `void vic_set_border(byte color)` | Set border color (`0..15`) | `$D020` |
| `void vic_set_bg(byte color)` | Set background color 0 | `$D021` |
| `void vic_set_bg_color(byte index, byte color)` | Set background color `0..3` | `$D021 + index` |
| `void vic_set_scroll_x(byte px)` | Fine X scroll (`0..7`) | `$D016` bits 0–2 |
| `void vic_set_scroll_y(byte py)` | Fine Y scroll (`0..7`) | `$D011` bits 0–2 |
| `byte vic_raster()` | Read current raster line (low 8 bits) | `$D012` |
| `void vic_wait_raster(byte line)` | Busy-wait until raster reaches `line` | Polls `$D012` |
| `void vic_set_bitmap_mode(bool on)` | Toggle standard bitmap mode | `$D011` bit 5 |
| `void vic_set_multicolor(bool on)` | Toggle multicolor mode | `$D016` bit 4 |

### 4.3 Sprites, Sprite Banks, Pointers & Swapping

| Function | Description | Registers / Notes |
|---|---|---|
| `void sprite_enable(byte index, bool on)` | Enable/disable sprite `0..7` | `$D015` bit `index` |
| `void sprite_enable_mask(byte mask)` | Set all 8 sprite enable bits at once | `$D015` |
| `void sprite_set_pos(byte index, ushort x, byte y)` | Set 9-bit X and 8-bit Y position | `$D000+2*i`, `$D001+2*i`, `$D010` MSB |
| `void sprite_set_color(byte index, byte color)` | Set sprite primary color | `$D027 + index` |
| `void sprite_set_multicolor(byte index, bool on)` | Toggle sprite multicolor | `$D01C` |
| `void sprite_set_mc_colors(byte c1, byte c2)` | Set shared sprite multicolor 0 & 1 | `$D025`, `$D026` |
| `void sprite_set_expand(byte index, bool expX, bool expY)` | Toggle double-width / double-height | `$D01D`, `$D017` |
| `void sprite_set_priority(byte index, bool behindBg)` | Set sprite behind background | `$D01B` |
| `void sprite_set_pointer(ushort screenBase, byte index, byte block)` | Set sprite data pointer | `screenBase + $03F8 + index` |
| `void sprite_swap(ushort screenBase, byte index, byte frameBlock)` | Zero-overhead sprite frame swap | Single `STA` when `screenBase`/`index` constant |
| `byte sprite_bank_ptr(ushort vicBankBase, ushort spriteAddr)` | Compute 64-byte sprite block index | **Compile-time constant** `(addr - bank) >> 6` |
| `byte sprite_collisions()` | Read & clear sprite-sprite collisions | `$D01E` |
| `byte sprite_bg_collisions()` | Read & clear sprite-background collisions | `$D01F` |

### 4.4 Charmaps, Pointers & Screen Drawing

| Function | Description | Notes |
|---|---|---|
| `void charmap_set_ptr(byte screenSlot, byte charSlot)` | Configure screen & character memory | Writes `$D018` |
| `byte char_ptr(ushort vicBankBase, ushort charAddr)` | Compute 2K character slot (`0..7`) | **Compile-time constant** `(addr - bank) >> 11` |
| `byte screen_ptr(ushort vicBankBase, ushort screenAddr)` | Compute 1K screen slot (`0..15`) | **Compile-time constant** `(addr - bank) >> 10` |
| `void screen_put(byte x, byte y, byte screencode)` | Draw screen code at `(x, y)` on `$0400` | Constant `(x,y)` folds to single `STA $0400+y*40+x` |
| `void screen_put_at(ushort screenBase, byte x, byte y, byte ch)` | Draw on custom screen base | Constant args fold to single `STA` |
| `void screen_color(byte x, byte y, byte color)` | Set color RAM at `(x, y)` (`$D800`) | Constant `(x,y)` folds to single `STA` |
| `void screen_clear(byte fillCode, byte color)` | Fast 4-page clear of screen & color RAM | `$0400–$07E7` & `$D800–$DBE7` |

### 4.5 SID 6581 Sound & Sound Banks

| Function | Description | Registers |
|---|---|---|
| `void sid_set_volume(byte vol)` | Set master volume / filter mode | `$D418` |
| `void sid_voice_freq(byte voice, ushort freq)` | Set 16-bit frequency for voice `0..2` | `$D400 + voice*7` (lo/hi) |
| `void sid_voice_pw(byte voice, ushort pw)` | Set 12-bit pulse width for voice `0..2` | `$D402 + voice*7` (lo/hi) |
| `void sid_voice_ctrl(byte voice, byte ctrl)` | Set waveform & gate (`SID_WAVE_* \| SID_GATE`) | `$D404 + voice*7` |
| `void sid_voice_adsr(byte voice, byte ad, byte sr)` | Set Attack/Decay and Sustain/Release | `$D405/$D406 + voice*7` |
| `void sid_filter(ushort cutoff, byte resFilt, byte modeVol)` | Configure SID filter | `$D415–$D418` |
| `void sid_silence()` | Silence all 3 voices & volume | Clears `$D404/$D40B/$D412/$D418` |

### 4.6 Joysticks & Keyboard Matrix

| Function | Description | Hardware |
|---|---|---|
| `byte joy_read(byte port)` | Read active-high 5-bit joystick state (`JOY_PORT1`/`2`) | `$DC01` / `$DC00` (`EOR #$FF; AND #$1F`) |
| `bool joy_up(byte port)` / `joy_down` / `joy_left` / `joy_right` / `joy_fire` | Single direction / fire check | Direct bit test on `$DC01` / `$DC00` |
| `byte key_scan_row(byte rowMask)` | Drive CIA1 PRA row mask, read active-high columns | `STA $DC00; LDA $DC01; EOR #$FF` |
| `bool key_pressed(byte row, byte col)` | Check specific key (e.g. `KEY_SPACE_ROW, KEY_SPACE_COL`) | Constant args fold row/col masks at compile time |

### 4.7 C128-Only Extensions (2 MHz & 80-Column VDC)

| Function | Description | Hardware |
|---|---|---|
| `void fast_mode()` | Switch 8502 to 2 MHz mode | `LDA #$01; STA $D030` |
| `void slow_mode()` | Switch 8502 to 1 MHz mode | `LDA #$00; STA $D030` |
| `void vdc_write(byte reg, byte val)` | Write 8563 VDC register (with status bit-7 poll) | `$D600` / `$D601` |
| `byte vdc_read(byte reg)` | Read 8563 VDC register (with status bit-7 poll) | `$D600` / `$D601` |

---

## 5. Virtual Hardware Events (`on ...`)

Declare hardware interrupt handlers at top level with **zero overhead when unused** (0 bytes emitted unless at least one `on` handler is declared):

```csharp
volatile byte frameCount @ 0x3000;

on raster(100) {
    vic_set_border(COLOR_RED);
}

on raster(200) {
    vic_set_border(COLOR_BLACK);
    frameCount++;
}

on sprite_collision {
    vic_set_bg(COLOR_YELLOW);
}

void main() {
    frameCount = 0;
}
```

Supported events:
- `on raster(line)` — VIC raster interrupt (`0..311`). Multiple `on raster(...)` handlers are automatically sorted and chained (`$D012` / `$D011` bit 7 reprogrammed at the end of each split).
- `on sprite_collision` — VIC sprite-to-sprite collision IRQ (`$D019` bit 2).
- `on sprite_bg_collision` — VIC sprite-to-background collision IRQ (`$D019` bit 1).
- `on cia1_timer` — CIA1 Timer IRQ (`BIT $DC0D`).
- `on irq` — Generic IRQ hook.
- `on nmi` — Non-maskable interrupt hook (`$0318/$0319` or `$FFFA/$FFFB`).

By default (`CompilerOptions.UseRamIrqVector = true`), vectors are installed into `$0314/$0315` (IRQ) and `$0318/$0319` (NMI). Set `UseRamIrqVector = false` when banking out KERNAL ROM to install directly into `$FFFE/$FFFF` and `$FFFA/$FFFB`.

---

## 6. Inline Assembler (`Tedd.Commodore.Assembler`)

Inline assembly is assembled by the full multi-pass **`Tedd.Commodore.Assembler`** engine, supporting all 6502/6510/8502 opcodes, addressing modes, labels, `.for`, `.macro`, `.byte`/`.word`/`.text`, and `.include <c64.inc>` / `<c128.inc>`.

Three forms are supported:
1. **Block form** inside functions or event handlers:
   ```csharp
   const byte STEP = 4;
   zeropage byte counter = 0;

   void main() {
       asm {
           ; C locals, params, globals, zero-page vars, constants & arrays are directly visible!
           ldx #$00
       loop:
           lda counter
           clc
           adc #STEP
           sta counter
           inx
           cpx #$04
           bne loop
       }
   }
   ```
2. **String form**: `asm("lda #$42", "sta $0400");`
3. **Top-level assembly blocks**: labels defined in top-level `asm { my_sub: ... rts }` are exported so function `asm { jsr my_sub }` blocks can call them (and C functions can likewise be called via `jsr my_c_func`).

---

## 7. Static Analysis & Diagnostic Codes

Diagnostics format with source snippets, caret underlines (`^^^^^`), and `"Did you mean '...'?"` typo hints via `CompilerResult.FormatDiagnostics(source)`.

### Key Error Codes
| Code | Description |
|---|---|
| `C128E001–E021` | Preprocessor & lexer errors (unknown header, unterminated string/comment/`asm { ... }`, bad literal) |
| `C128E100–E108` | Syntax & parser errors |
| `C128E200` | Missing `main()` / `Main()` entry point |
| `C128E234 / E245` | Undefined identifier or function (with edit-distance suggestion) |
| `C128E241` | Compile-time division or modulo by zero |
| `C128E249` | Constant array index out of bounds |
| `C128E254` | Attempt to modify `const` / `final` / `readonly` value |
| `C128E260` | Missing `return` statement on a non-`void` control-flow path |
| `C128E270` | Target mismatch (e.g. C128-only intrinsic used on `TargetPlatform.C64`) |
| `C128E271–E276` | Invalid or duplicate `on <event>` declaration or raster line out of range (`0..311`) |
| `C128E404` | Inline assembler error from `Tedd.Commodore.Assembler` |

### Key Static Analysis Warnings
| Code | Description |
|---|---|
| `C128W300–W304` | Unused global, function, parameter, or local variable (prefix with `_` to silence) |
| `C128W305` | Unreachable code after `return`, `break`, or `continue` |
| `C128W306` | Pure expression statement with discarded result |
| `C128W307` | Assignment `=` used inside a condition (`if (x = 5)`) |
| `C128W308` | Constant condition warning |
| `C128W309` | Local variable read before definite initialization |
| `C128W310` | Redundant self-assignment (`x = x`) |
| `C128W311` | Tautological unsigned comparison (`byte < 0` or `byte >= 0`) |
| `C128W312` | Signed / unsigned comparison mismatch |
| `C128W313` | Shift count out of range for operand bit width |
| `C128W314 / W315` | Constant overflow truncation / implicit 16-bit to 8-bit narrowing |
| `C128W316` | Hardware I/O address (`$D000–$DFFF` / `$FF00–$FF04`) accessed without `volatile` |
| `C128W317` | Write targeting KERNAL ROM space (`$E000–$FFFF`) under default banking |
| `C128W400 / W401` | Zero-page capacity overflow / compiled image crossing BASIC ROM boundary |

Set `CompilerOptions.WarningsAsErrors = true` to enforce warning-free builds.

---

## 8. .NET Compiler API

```csharp
var options = new CompilerOptions
{
    Target = TargetPlatform.C64,                // C128 or C64
    Profile = OptimizationProfile.Fast,         // Compact, Balanced, or Fast
    EmitBasicStub = true,                       // 10 SYS <entry> at $0801 / $1C01
    BaseAddress = null,                         // null => target default
    EnableOptimizations = true,
    EnablePeepholeOptimizations = true,
    EnableAutoZeroPage = true,
    EnableStaticAnalysis = true,
    WarningsAsErrors = false,
    ZeroPageStart = 0x02,
    ZeroPageEnd = 0x8F,
    UseRamIrqVector = true,
    SourceName = "game.c128"
};

CompilerResult result = C128Compiler.Compile(source, options);
// result.Success          -> bool
// result.PrgBytes         -> Commodore .PRG file bytes (ready for emulator / disk)
// result.MachineCode      -> Raw machine code bytes starting at result.EntryPoint
// result.LoadAddress      -> Load address ($0801 / $1C01 / custom)
// result.EntryPoint       -> Machine code entry point address
// result.AssemblyListing  -> Annotated 6502/6510/8502 disassembly listing
// result.Symbols          -> Dictionary<string, ushort> of emitted labels
// result.Stats            -> OptimizationStats (ConstantsFolded, ConstantCallsFolded,
//                            BranchesFolded, FunctionsInlined, LoopsUnrolled,
//                            StrengthReductions, ZeroPageVariablesAllocated,
//                            PeepholeOptimizations, TailCallsOptimized, HardwareEventsCompiled, ...)
// result.Diagnostics      -> IReadOnlyList<CompilerDiagnostic>
```

---

## 9. Command-Line Compiler (`c128c`) & NuGet Packages

Both the library (`Tedd.Commodore.C128Compiler`) and the .NET CLI tool (`Tedd.Commodore.C128Compiler.Cli`, command `c128c`) are packaged as NuGet packages:

```bash
# Install CLI tool
dotnet tool install -g Tedd.Commodore.C128Compiler.Cli

# Compile for C128 (default) or C64
c128c game.c128 -o game.prg
c128c game.c128 -t c64 -p fast -D DEBUG=0 -o game.prg -l game.lst -s game.sym --vice-labels game.vs -v
```

