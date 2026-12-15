using System;
using System.Collections.Generic;

namespace Tedd.Commodore.Assembler;

/// <summary>One contiguous emitted block of bytes in a named segment and optional C128 memory bank.</summary>
public readonly record struct OutputSegment(
    string Name,
    ushort Address,
    int Bank,
    bool IsVirtual,
    byte[] Bytes)
{
    /// <summary>Exclusive end address of the segment (may be 0x10000).</summary>
    public int End => Address + Bytes.Length;
}

/// <summary>A named binary payload captured during assembly (inline, relocated, or loaded from file/memory).</summary>
public sealed record PayloadInfo(
    string Name,
    ushort LogicalAddress,
    ushort PhysicalAddress,
    int Bank,
    byte[] Bytes)
{
    /// <summary>Length of the payload in bytes.</summary>
    public int Length => Bytes.Length;

    /// <summary>Exclusive logical end address.</summary>
    public int LogicalEnd => LogicalAddress + Bytes.Length;
}

/// <summary>One line of assembly listing output mapping source lines to addresses and emitted bytes.</summary>
public readonly record struct ListingEntry(
    string File,
    int Line,
    ushort Address,
    int Bank,
    byte[] Bytes,
    string SourceText);

/// <summary>Metadata for an exported symbol or label.</summary>
public readonly record struct SymbolInfo(
    string Name,
    long Value,
    int Bank,
    bool IsLabel,
    bool IsConstant,
    string File,
    int Line);

/// <summary>
/// Complete output of assembling a Commodore 64 / Commodore 128 program with <see cref="CommodoreAssembler"/>.
/// </summary>
public sealed class AssemblerResult
{
    /// <summary>Target machine the program was assembled for.</summary>
    public TargetMachine Target { get; }

    /// <summary>Lowest emitted address (<c>Bytes[0]</c>), or the default origin if nothing was emitted.</summary>
    public ushort Origin { get; }

    /// <summary>First emitted address in source order.</summary>
    public ushort StartAddress { get; }

    /// <summary>Exclusive end address of <see cref="Bytes"/>.</summary>
    public int EndAddress => Origin + Bytes.Length;

    /// <summary>Contiguous memory image from <see cref="Origin"/> to the highest emitted address (gaps zero-filled).</summary>
    public byte[] Bytes { get; }

    /// <summary>Non-virtual and virtual segments emitted during assembly, in source order.</summary>
    public IReadOnlyList<OutputSegment> Segments { get; }

    /// <summary>Named payloads defined via <c>.payload</c> or injected via <see cref="AssemblerOptions.ExternalPayloads"/>.</summary>
    public IReadOnlyDictionary<string, PayloadInfo> Payloads { get; }

    /// <summary>All labels and constants truncated to 16 bits.</summary>
    public IReadOnlyDictionary<string, ushort> Labels { get; }

    /// <summary>All symbols with full 64-bit integer values.</summary>
    public IReadOnlyDictionary<string, long> Symbols { get; }

    /// <summary>Detailed symbol metadata (file, line, bank, label vs constant).</summary>
    public IReadOnlyList<SymbolInfo> SymbolDetails { get; }

    /// <summary>Source-to-byte listing entries.</summary>
    public IReadOnlyList<ListingEntry> Listing { get; }

    /// <summary>Warnings and info diagnostics emitted during assembly.</summary>
    public IReadOnlyList<AssemblerDiagnostic> Diagnostics { get; }

    /// <summary>Messages emitted by <c>.print</c> directives.</summary>
    public IReadOnlyList<string> Messages { get; }

    /// <summary>Number of passes performed until symbol convergence.</summary>
    public int PassCount { get; }

    internal AssemblerResult(
        TargetMachine target,
        ushort origin,
        ushort startAddress,
        byte[] bytes,
        IReadOnlyList<OutputSegment> segments,
        IReadOnlyDictionary<string, PayloadInfo> payloads,
        IReadOnlyDictionary<string, ushort> labels,
        IReadOnlyDictionary<string, long> symbols,
        IReadOnlyList<SymbolInfo> symbolDetails,
        IReadOnlyList<ListingEntry> listing,
        IReadOnlyList<AssemblerDiagnostic> diagnostics,
        IReadOnlyList<string> messages,
        int passCount)
    {
        Target = target;
        Origin = origin;
        StartAddress = startAddress;
        Bytes = bytes;
        Segments = segments;
        Payloads = payloads;
        Labels = labels;
        Symbols = symbols;
        SymbolDetails = symbolDetails;
        Listing = listing;
        Diagnostics = diagnostics;
        Messages = messages;
        PassCount = passCount;
    }

    /// <summary>Copies every non-virtual emitted segment into a flat memory buffer, leaving gaps untouched.</summary>
    public void CopyTo(byte[] memory)
    {
        if (memory is null) throw new ArgumentNullException(nameof(memory));
        foreach (var seg in Segments)
        {
            if (seg.IsVirtual || seg.Bytes.Length == 0) continue;
            if (seg.End > memory.Length)
                throw new ArgumentException($"Segment '{seg.Name}' at ${seg.Address:X4} ({seg.Bytes.Length} bytes) exceeds memory length {memory.Length}.", nameof(memory));
            Array.Copy(seg.Bytes, 0, memory, seg.Address, seg.Bytes.Length);
        }
    }

    /// <summary>Writes every non-virtual emitted byte through <paramref name="write"/>.</summary>
    public void CopyTo(Action<ushort, byte> write)
    {
        if (write is null) throw new ArgumentNullException(nameof(write));
        foreach (var seg in Segments)
        {
            if (seg.IsVirtual) continue;
            for (int i = 0; i < seg.Bytes.Length; i++)
                write((ushort)(seg.Address + i), seg.Bytes[i]);
        }
    }

    /// <summary>Serializes the assembled output as a Commodore PRG image (2-byte little-endian load address + bytes).</summary>
    public byte[] ToPrg() => OutputWriters.ToPrg(this);

    /// <summary>Returns a copy of the flat binary image without load address header.</summary>
    public byte[] ToBin() => OutputWriters.ToBin(this);

    /// <summary>Serializes the assembled output as a Commodore 64 .CRT cartridge image (type 0 normal 8K/16K).</summary>
    public byte[] ToCrt(string cartridgeName = "C64 CARTRIDGE", bool exrom = false, bool game = true)
        => OutputWriters.ToCrt(this, cartridgeName, exrom, game);

    /// <summary>Serializes the assembled output in Intel HEX format.</summary>
    public string ToIntelHex() => OutputWriters.ToIntelHex(this);

    /// <summary>Formats labels in VICE monitor label format (<c>al C:0810 .main</c>).</summary>
    public string ToViceLabels() => OutputWriters.ToViceLabels(this);

    /// <summary>Formats a human-readable symbol table.</summary>
    public string ToSymbolTable() => OutputWriters.ToSymbolTable(this);

    /// <summary>Formats a human-readable assembly listing (<c>.lst</c>).</summary>
    public string ToListing() => OutputWriters.ToListing(this);
}
