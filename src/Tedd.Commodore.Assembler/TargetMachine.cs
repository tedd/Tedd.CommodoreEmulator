namespace Tedd.Commodore.Assembler;

/// <summary>
/// Target machine architecture for assembly.
/// </summary>
public enum TargetMachine
{
    /// <summary>Commodore 64 (MOS 6510 CPU, BASIC start $0801).</summary>
    C64 = 0,

    /// <summary>Commodore 128 (MOS 8502 CPU, BASIC 7 start $1C01, MMU banking).</summary>
    C128 = 1,

    /// <summary>Generic NMOS 6502 (default origin $1000).</summary>
    Generic6502 = 2,
}

/// <summary>
/// String encoding mode for <c>.text</c> / <c>.byte</c> string literals.
/// </summary>
public enum TextEncoding
{
    /// <summary>Raw ASCII / ISO-8859-1 byte values.</summary>
    Ascii = 0,

    /// <summary>PETSCII mixed case ('a'-'z' -> $41-$5A, 'A'-'Z' -> $C1-$DA).</summary>
    Petscii = 1,

    /// <summary>PETSCII upper-case/graphics mode ('a'-'z' and 'A'-'Z' -> $41-$5A).</summary>
    PetsciiUpper = 2,

    /// <summary>C64/C128 VIC-II screen codes (mixed case).</summary>
    ScreenCode = 3,

    /// <summary>C64/C128 VIC-II screen codes (upper-case/graphics mode).</summary>
    ScreenCodeUpper = 4,
}
