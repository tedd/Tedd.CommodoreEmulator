using System;

namespace Tedd.Commodore.Assembler;

/// <summary>
/// PETSCII and Commodore 64/128 VIC-II screen code encoding helpers.
/// </summary>
public static class CommodoreEncoding
{
    /// <summary>Encodes a single Unicode/ASCII character using the requested <see cref="TextEncoding"/>.</summary>
    public static byte EncodeChar(char c, TextEncoding encoding) => encoding switch
    {
        TextEncoding.Ascii => c <= 0xFF ? (byte)c : (byte)'?',
        TextEncoding.Petscii => AsciiToPetscii(c, upperMode: false),
        TextEncoding.PetsciiUpper => AsciiToPetscii(c, upperMode: true),
        TextEncoding.ScreenCode => PetsciiToScreenCode(AsciiToPetscii(c, upperMode: false)),
        TextEncoding.ScreenCodeUpper => PetsciiToScreenCode(AsciiToPetscii(c, upperMode: true)),
        _ => (byte)c,
    };

    /// <summary>Encodes a string into bytes using <paramref name="encoding"/>.</summary>
    public static byte[] EncodeString(string text, TextEncoding encoding)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        var result = new byte[text.Length];
        for (int i = 0; i < text.Length; i++)
            result[i] = EncodeChar(text[i], encoding);
        return result;
    }

    /// <summary>Converts an ASCII/Unicode character to PETSCII.</summary>
    public static byte AsciiToPetscii(char c, bool upperMode = false)
    {
        switch (c)
        {
            case '\n':
            case '\r':
                return 0x0D;
            case '£':
                return 0x5C;
            case '↑':
            case '^':
                return 0x5E;
            case '←':
                return 0x5F;
            case 'π':
                return 0xFF;
            case '[':
            case ']':
                return (byte)c;
        }

        if (c >= 'a' && c <= 'z')
            return (byte)(c - 0x20); // $41-$5A
        if (c >= 'A' && c <= 'Z')
            return upperMode ? (byte)c : (byte)(c + 0x80); // $41-$5A in upper mode, $C1-$DA in mixed mode
        if (c >= 0x20 && c <= 0x40)
            return (byte)c;
        if (c < 0x20)
            return (byte)c;
        return (byte)'?';
    }

    /// <summary>Converts a PETSCII byte to a VIC-II screen code.</summary>
    public static byte PetsciiToScreenCode(byte petscii)
    {
        if (petscii == 0xFF)
            return 0x5E;
        return (petscii >> 5) switch
        {
            0 => (byte)(petscii | 0x80),
            1 => petscii,
            2 => (byte)(petscii & 0x1F),
            3 => (byte)(petscii - 0x20),
            4 => petscii,
            5 => (byte)(petscii - 0x40),
            6 => (byte)(petscii - 0x80),
            _ => (byte)(petscii - 0x80),
        };
    }

    /// <summary>Parses an encoding name string (e.g. "ascii", "petscii", "petscii_upper", "screencode", "screencode_upper").</summary>
    public static bool TryParseEncoding(string name, out TextEncoding encoding)
    {
        switch (name.Trim().ToLowerInvariant().Replace("-", "_"))
        {
            case "ascii":
                encoding = TextEncoding.Ascii;
                return true;
            case "petscii":
            case "petscii_mixed":
                encoding = TextEncoding.Petscii;
                return true;
            case "petscii_upper":
            case "petsciiupper":
                encoding = TextEncoding.PetsciiUpper;
                return true;
            case "screencode":
            case "screencode_mixed":
            case "scr":
                encoding = TextEncoding.ScreenCode;
                return true;
            case "screencode_upper":
            case "screencodeupper":
            case "scrupper":
                encoding = TextEncoding.ScreenCodeUpper;
                return true;
            default:
                encoding = TextEncoding.Ascii;
                return false;
        }
    }
}
