# Tedd.Commodore.Assembler.Cli (`c64asm`)

Command-line Commodore 64 and Commodore 128 (MOS 6502 / 6510 / 8502) assembler compiler, powered by `Tedd.Commodore.Assembler`.

## Install as a .NET Global Tool

```bash
dotnet tool install -g Tedd.Commodore.Assembler.Cli
```

## Usage

```bash
# Assemble a C64 PRG with VICE labels and listing
c64asm main.asm -o main.prg --vice-labels main.vs -l main.lst

# Assemble a C128 program with defines and include path
c64asm demo128.asm -t c128 -D DEBUG=1 -I ./inc -o demo128.prg -v

# Build an 8K/16K C64 cartridge (.crt) and dump named payloads
c64asm cart.asm -f crt --crt-name "MY CART" -o cart.crt --dump-payloads ./out/payloads
```
