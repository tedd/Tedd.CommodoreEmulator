# Tedd.Commodore.C128Compiler.Cli (`c128c`)

Command-line optimizing **Commodore 128** & **Commodore 64** (MOS 8502 / 6510) C#/Java/C-like compiler tool, powered by `Tedd.Commodore.C128Compiler` and `Tedd.Commodore.Assembler`.

## Install

```bash
dotnet tool install -g Tedd.Commodore.C128Compiler.Cli
```

## Usage

```bash
c128c game.c128 -o game.prg
c128c game.c128 -t c64 -p fast -o game.prg -l game.lst --vice-labels game.vs -v
c128c demo.c128 -t c128 -Os -D DEBUG=0 -Werror -o demo.prg
```

Run `c128c --help` for the complete list of options.
