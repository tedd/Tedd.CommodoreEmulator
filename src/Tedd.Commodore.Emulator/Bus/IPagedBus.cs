using System;

namespace Tedd.Commodore.Emulator.Bus;

/// <summary>
/// Fast 256-page direct-mapped view of a 64 KiB CPU address space.
/// For any page <c>p = address &gt;&gt; 8</c>, when <see cref="ReadPages"/><c>[p]</c> is non-null, reading
/// <c>address</c> has no hardware side effects and returns <c>ReadPages[p]![ReadBiases[p] + address]</c>.
/// Likewise, when <see cref="WritePages"/><c>[p]</c> is non-null, writing <c>address</c> stores directly into
/// <c>WritePages[p]![WriteBiases[p] + address]</c>.
/// Null entries fall back to <see cref="ReadSpecial"/> and <see cref="WriteSpecial"/>.
/// </summary>
internal interface IPagedBus : IBus
{
    byte[]?[] ReadPages { get; }
    int[] ReadBiases { get; }
    byte[]?[] WritePages { get; }
    int[] WriteBiases { get; }

    /// <summary>Backing RAM array for CPU page 0 addresses $0002-$00FF.</summary>
    byte[] ZeroPageRam { get; }

    /// <summary>Starting offset of CPU page 0 inside <see cref="ZeroPageRam"/>.</summary>
    int ZeroPageOffset { get; }

    /// <summary>Monotonically incremented whenever the memory map (page tables) changes.</summary>
    int MapVersion { get; }

    /// <summary>Last byte driven onto the data bus (used by open-bus and color-RAM high-nibble reads).</summary>
    byte LastBusValue { get; set; }

    /// <summary>Optional callback invoked after non-peek hardware I/O or MMU register accesses.</summary>
    Action? IoAccessed { get; set; }

    /// <summary>Reads an address whose <see cref="ReadPages"/> entry is null and updates <see cref="LastBusValue"/>.</summary>
    byte ReadSpecial(ushort address);

    /// <summary>Writes an address whose <see cref="WritePages"/> entry is null and updates <see cref="LastBusValue"/>.</summary>
    void WriteSpecial(ushort address, byte value);
}
