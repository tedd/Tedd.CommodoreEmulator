using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tedd.Commodore.Assembler;

/// <summary>
/// Serializers for Commodore output formats (PRG, BIN, CRT, Intel HEX, VICE labels, symbol table, listing).
/// </summary>
public static class OutputWriters
{
    /// <summary>Serializes <paramref name="result"/> as a Commodore PRG file (2-byte little-endian load address + image).</summary>
    public static byte[] ToPrg(AssemblerResult result)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));
        var prg = new byte[result.Bytes.Length + 2];
        prg[0] = (byte)(result.Origin & 0xFF);
        prg[1] = (byte)(result.Origin >> 8);
        Buffer.BlockCopy(result.Bytes, 0, prg, 2, result.Bytes.Length);
        return prg;
    }

    /// <summary>Returns a copy of the flat binary image.</summary>
    public static byte[] ToBin(AssemblerResult result)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));
        var copy = new byte[result.Bytes.Length];
        Buffer.BlockCopy(result.Bytes, 0, copy, 0, result.Bytes.Length);
        return copy;
    }

    /// <summary>
    /// Serializes <paramref name="result"/> as a Commodore 64 CRT cartridge image (hardware type 0: normal 8K/16K).
    /// Automatically pads to 8 KiB (for &lt;= 8192 bytes) or 16 KiB (for &lt;= 16384 bytes).
    /// </summary>
    public static byte[] ToCrt(AssemblerResult result, string cartridgeName = "C64 CARTRIDGE", bool exrom = false, bool game = true)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));
        if (result.Bytes.Length > 16384)
            throw new InvalidOperationException($"Normal C64 CRT cartridge supports at most 16384 bytes, got {result.Bytes.Length}.");

        int romSize = result.Bytes.Length <= 8192 ? 8192 : 16384;
        if (romSize == 16384 && game)
            game = false; // 16K normal cartridge uses EXROM=0, GAME=0

        var rom = new byte[romSize];
        Array.Fill(rom, (byte)0xFF);
        Buffer.BlockCopy(result.Bytes, 0, rom, 0, result.Bytes.Length);

        var buf = new List<byte>(64 + 16 + romSize);

        // 64-byte CRT header
        buf.AddRange(Encoding.ASCII.GetBytes("C64 CARTRIDGE   ")); // 16 bytes signature
        AddBigEndian32(buf, 0x00000040);                            // header length = 64
        AddBigEndian16(buf, 0x0100);                                // version 1.0
        AddBigEndian16(buf, 0x0000);                                // hardware type 0 = Normal cartridge
        buf.Add((byte)(exrom ? 1 : 0));                             // EXROM line (0 = active low)
        buf.Add((byte)(game ? 1 : 0));                              // GAME line (0 = active low)
        for (int i = 0; i < 6; i++) buf.Add(0);                     // reserved

        var nameBytes = Encoding.ASCII.GetBytes(cartridgeName ?? "");
        for (int i = 0; i < 32; i++)
            buf.Add(i < nameBytes.Length ? nameBytes[i] : (byte)0);

        // CHIP packet
        buf.AddRange(Encoding.ASCII.GetBytes("CHIP"));
        AddBigEndian32(buf, 16 + romSize);                          // total packet length
        AddBigEndian16(buf, 0x0000);                                // chip type 0 = ROM
        AddBigEndian16(buf, 0x0000);                                // bank 0
        AddBigEndian16(buf, result.Origin);                         // starting load address (typically $8000)
        AddBigEndian16(buf, (ushort)romSize);                       // ROM image size
        buf.AddRange(rom);

        return buf.ToArray();
    }

    /// <summary>Serializes <paramref name="result"/> in Intel HEX format.</summary>
    public static string ToIntelHex(AssemblerResult result)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));
        var sb = new StringBuilder();
        foreach (var seg in result.Segments)
        {
            if (seg.IsVirtual || seg.Bytes.Length == 0) continue;
            int offset = 0;
            while (offset < seg.Bytes.Length)
            {
                int chunk = Math.Min(16, seg.Bytes.Length - offset);
                int addr = seg.Address + offset;
                int sum = chunk + ((addr >> 8) & 0xFF) + (addr & 0xFF);
                sb.Append(':');
                sb.Append(chunk.ToString("X2", CultureInfo.InvariantCulture));
                sb.Append(addr.ToString("X4", CultureInfo.InvariantCulture));
                sb.Append("00");
                for (int i = 0; i < chunk; i++)
                {
                    byte b = seg.Bytes[offset + i];
                    sum += b;
                    sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
                byte checksum = (byte)((-sum) & 0xFF);
                sb.Append(checksum.ToString("X2", CultureInfo.InvariantCulture));
                sb.AppendLine();
                offset += chunk;
            }
        }
        sb.AppendLine(":00000001FF");
        return sb.ToString();
    }

    /// <summary>Formats labels in VICE monitor label format (<c>al C:0810 .main</c>).</summary>
    public static string ToViceLabels(AssemblerResult result)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));
        var sb = new StringBuilder();
        foreach (var sym in result.SymbolDetails.OrderBy(s => s.Value).ThenBy(s => s.Name, StringComparer.Ordinal))
        {
            if (sym.Value < 0 || sym.Value > 0xFFFF) continue;
            string safeName = sym.Name.Replace('.', '_');
            sb.AppendFormat(CultureInfo.InvariantCulture, "al C:{0:x4} .{1}", sym.Value, safeName);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Formats a human-readable symbol table.</summary>
    public static string ToSymbolTable(AssemblerResult result)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));
        var sb = new StringBuilder();
        sb.AppendLine("Symbol                         Hex       Dec      Bank  Kind");
        sb.AppendLine("---------------------------------------------------------------");
        foreach (var sym in result.SymbolDetails.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            string kind = sym.IsLabel ? "label" : "const";
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0,-30} ${1,-8:X4} {2,-8} {3,-5} {4}",
                sym.Name,
                sym.Value & 0xFFFF,
                sym.Value,
                sym.Bank,
                kind);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Formats an assembly listing showing addresses, hex bytes, and original source lines.</summary>
    public static string ToListing(AssemblerResult result)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));
        var sb = new StringBuilder();
        foreach (var entry in result.Listing)
        {
            int offset = 0;
            bool firstLine = true;
            while (offset < entry.Bytes.Length)
            {
                int take = Math.Min(6, entry.Bytes.Length - offset);
                ushort addr = (ushort)(entry.Address + offset);
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:X2}:${1:X4}  ", entry.Bank, addr);
                for (int i = 0; i < 6; i++)
                {
                    if (i < take)
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:X2} ", entry.Bytes[offset + i]);
                    else
                        sb.Append("   ");
                }
                if (firstLine)
                {
                    sb.Append("  ");
                    sb.Append(entry.SourceText);
                    firstLine = false;
                }
                sb.AppendLine();
                offset += take;
            }
        }
        return sb.ToString();
    }

    private static void AddBigEndian16(List<byte> buf, ushort v)
    {
        buf.Add((byte)(v >> 8));
        buf.Add((byte)(v & 0xFF));
    }

    private static void AddBigEndian32(List<byte> buf, int v)
    {
        buf.Add((byte)((v >> 24) & 0xFF));
        buf.Add((byte)((v >> 16) & 0xFF));
        buf.Add((byte)((v >> 8) & 0xFF));
        buf.Add((byte)(v & 0xFF));
    }
}
