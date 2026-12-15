using System;
using System.Runtime.CompilerServices;
#if NET5_0_OR_GREATER
using System.Runtime.InteropServices;
#endif
using Tedd.Commodore.Emulator.Audio;
using Tedd.Commodore.Emulator.Bus;
using Tedd.Commodore.Emulator.IO;
using Tedd.Commodore.Emulator.Video;

namespace Tedd.Commodore.Emulator.C64;

/// <summary>
/// The C64 address space as seen by the CPU (PLA, 6510 I/O port, I/O chips, color RAM, expansion port) and by the
/// VIC-II (16K banks with the character ROM shadow). See docs/ARCHITECTURE.md, "C64 memory map" and "Expansion port".
/// </summary>
public sealed class C64Memory : IPagedBus, IVicMemory
{
    // Region mapping (recomputed whenever the 6510 port or the cartridge lines change)
    private enum Map : byte { Ram, Open, RomL, RomH, Basic, Char, Io, Kernal }

    public readonly byte[] Ram = new byte[65536];
    public readonly byte[] ColorRam = new byte[1024];

    private readonly byte[] _basic;
    private readonly byte[] _kernal;
    private readonly byte[] _char;

    // 256-page biased lookup tables for direct O(1) memory access without region switches or offset masking
    private readonly byte[]?[] _rd = new byte[256][];
    private readonly int[] _rdBias = new int[256];
    private readonly byte[]?[] _wr = new byte[256][];
    private readonly int[] _wrBias = new int[256];
    private int _mapVersion;

    private ExpansionDevice? _expansion;
    private readonly Action _expansionChanged;
    // The expansion device's ROM windows, taken when the map is computed
    private byte[]? _romL, _romH;
    private int _romLOffset, _romHOffset;
    private Map _map8000 = Map.Ram, _mapA000 = Map.Basic, _mapD000 = Map.Io, _mapE000 = Map.Kernal;
    private bool _ultimax;

    // 6510 on-chip port ($0000 = DDR, $0001 = data)
    private byte _portDdr;
    private byte _portData;
    private byte _portFloating;    // bits 3, 6 and 7 float: as inputs they read the level last driven on the pin

    /// <summary>Cassette sense input (bit 4): true = no key pressed on the datasette (line high).</summary>
    public bool CassetteSense = true;

    /// <summary>Last value seen on the data bus; returned for open/unmapped reads.</summary>
    public byte LastBusValue;

    /// <summary>Last value written to any SID register (write-only SID registers read this back).</summary>
    public byte LastSidWrite;

    /// <summary>VIC bank (0..3) selected through CIA2 port A (inverted bits 0-1). Bank 0 = $0000-$3FFF.</summary>
    public int VicBank;

    /// <summary>Optional hook invoked after non-peek hardware I/O chip reads or writes.</summary>
    internal Action? IoAccessed;

    byte[]?[] IPagedBus.ReadPages => _rd;
    int[] IPagedBus.ReadBiases => _rdBias;
    byte[]?[] IPagedBus.WritePages => _wr;
    int[] IPagedBus.WriteBiases => _wrBias;
    byte[] IPagedBus.ZeroPageRam => Ram;
    int IPagedBus.ZeroPageOffset => 0;
    int IPagedBus.MapVersion => _mapVersion;
    byte IPagedBus.LastBusValue { get => LastBusValue; set => LastBusValue = value; }
    Action? IPagedBus.IoAccessed { get => IoAccessed; set => IoAccessed = value; }

    // Chips (attached by the machine after construction)
    public VicII? Vic;
    public Sid6581? Sid;
    public Cia6526? Cia1;
    public Cia6526? Cia2;

    public C64Memory(RomSet roms)
    {
        _basic = roms.Basic;
        _kernal = roms.Kernal;
        _char = roms.Char;
        _expansionChanged = UpdateMap;
        Reset(hard: true);
    }

    /// <summary>
    /// The device in the expansion port (a <see cref="Cartridge"/> or any other <see cref="ExpansionDevice"/>),
    /// null = nothing. The map follows the device's lines and ROM windows from then on.
    /// </summary>
    public ExpansionDevice? Expansion
    {
        get => _expansion;
        set
        {
            if (!ReferenceEquals(value, _expansion))
            {
                _expansion?.Disconnect(_expansionChanged);
                _expansion = value;
                value?.Connect(_expansionChanged);
            }
            UpdateMap();
        }
    }

    /// <summary>6510 port data direction register ($0000).</summary>
    public byte PortDdr => _portDdr;
    /// <summary>6510 port data register as written ($0001).</summary>
    public byte PortData => _portData;
    /// <summary>Datasette motor control (bit 5 of $01, active low): true = motor on.</summary>
    public bool CassetteMotor => (PortLevels() & 0x20) == 0;

    /// <summary>
    /// Resets the memory subsystem. A hard reset also re-initialises RAM with the power-on pattern
    /// (64 bytes $00 / 64 bytes $FF alternating, as on real hardware).
    /// </summary>
    public void Reset(bool hard)
    {
        if (hard)
        {
            for (int i = 0; i < Ram.Length; i++)
                Ram[i] = ((i >> 6) & 1) != 0 ? (byte)0xFF : (byte)0x00;
            Array.Clear(ColorRam, 0, ColorRam.Length);
            for (int i = 0; i < ColorRam.Length; i++)
                ColorRam[i] = (byte)(((i >> 6) & 1) != 0 ? 0x0F : 0x00);
        }
        // Power-on state of the 6510 port: DDR = $2F (bits 0-3,5 output), data = $37 -> LORAM/HIRAM/CHAREN high.
        _portDdr = 0x2F;
        _portData = 0x37;
        _portFloating = 0;
        UpdateFloating();
        VicBank = 0;
        LastBusValue = 0;
        UpdateMap();
    }

    /// <summary>The three PLA input lines from the 6510 port (bit 0 LORAM, 1 HIRAM, 2 CHAREN) taking pull-ups into account.</summary>
    public int PlaLines => PortLevels() & 7;

    private byte PortLevels()
    {
        // Output bits show the data register; input bits show the external level: bits 0-2 have pull-ups
        // (read 1), bit 4 is the cassette sense line, bit 5 (motor control) reads 0, and bits 3, 6 and 7 are not
        // driven by anything else, so as inputs they keep the level that was last driven on the pin (no decay
        // modelled). Verified with the Lorenz "cpuport" test.
        int inputs = 0x07 | (CassetteSense ? 0x10 : 0) | (_portFloating & 0xC8);
        return (byte)((_portData & _portDdr) | (inputs & ~_portDdr));
    }

    /// <summary>Pins that are outputs take the data register level; that level stays on the floating pins when they become inputs.</summary>
    private void UpdateFloating()
    {
        _portFloating = (byte)(((_portFloating & ~_portDdr) | (_portData & _portDdr)) & 0xC8);
    }

    private void UpdateMap()
    {
        _mapVersion++;
        int lines = PlaLines;
        bool loram = (lines & 1) != 0, hiram = (lines & 2) != 0, charen = (lines & 4) != 0;
        var x = _expansion;
        bool exrom = x?.Exrom ?? true;
        bool game = x?.Game ?? true;
        _romL = x?.RomL;
        _romLOffset = x?.RomLOffset ?? 0;
        _romH = x?.RomH;
        _romHOffset = x?.RomHOffset ?? 0;
        // Where the PLA selects a ROM window the device does not fill, nothing drives the bus.
        var romL = _romL is null ? Map.Open : Map.RomL;
        var romH = _romH is null ? Map.Open : Map.RomH;

        _ultimax = exrom && !game;
        if (_ultimax)
        {
            _map8000 = romL;
            _mapA000 = Map.Open;
            _mapD000 = Map.Io;
            _mapE000 = romH;
            RebuildPageTables();
            return;
        }

        // $8000: ROML when a cartridge asserts EXROM and LORAM=HIRAM=1
        _map8000 = (!exrom && loram && hiram) ? romL : Map.Ram;
        // $A000: ROMH for 16K cartridges (GAME low) when HIRAM=1; BASIC when LORAM=HIRAM=1 without cartridge
        if (!game && !exrom && hiram)
            _mapA000 = romH;
        else if (loram && hiram && game)
            _mapA000 = Map.Basic;
        else
            _mapA000 = Map.Ram;
        // $D000
        if (!loram && !hiram)
            _mapD000 = Map.Ram;
        else
            _mapD000 = charen ? Map.Io : Map.Char;
        // $E000
        _mapE000 = hiram ? Map.Kernal : Map.Ram;
        RebuildPageTables();
    }

    private void RebuildPageTables()
    {
        // Page 0 has the 6510 port at $0000/$0001, so it uses ReadSpecial/WriteSpecial (with fast ZP RAM path for >= 2).
        _rd[0] = null;
        _rdBias[0] = 0;
        _wr[0] = null;
        _wrBias[0] = 0;

        // $0100-$0FFF is always internal RAM (including in Ultimax mode).
        SetReadRange(0x01, 0x0F, Ram, 0x0100);
        SetWriteRange(0x01, 0x0F, Ram, 0x0100);

        // $1000-$7FFF: internal RAM, or open bus in Ultimax mode.
        if (_ultimax)
        {
            SetReadRange(0x10, 0x70, null, 0);
            SetWriteRange(0x10, 0x70, null, 0);
        }
        else
        {
            SetReadRange(0x10, 0x70, Ram, 0x1000);
            SetWriteRange(0x10, 0x70, Ram, 0x1000);
        }

        // $8000-$9FFF: RAM under ROML is always written (even in Ultimax mode).
        switch (_map8000)
        {
            case Map.Ram: SetReadRange(0x80, 0x20, Ram, 0x8000); break;
            case Map.RomL: SetReadRange(0x80, 0x20, _romL, _romLOffset); break;
            default: SetReadRange(0x80, 0x20, null, 0); break;
        }
        SetWriteRange(0x80, 0x20, Ram, 0x8000);

        // $A000-$BFFF
        switch (_mapA000)
        {
            case Map.Basic: SetReadRange(0xA0, 0x20, _basic, 0); break;
            case Map.RomH: SetReadRange(0xA0, 0x20, _romH, _romHOffset); break;
            case Map.Open: SetReadRange(0xA0, 0x20, null, 0); break;
            default: SetReadRange(0xA0, 0x20, Ram, 0xA000); break;
        }
        if (_ultimax) SetWriteRange(0xA0, 0x20, null, 0);
        else SetWriteRange(0xA0, 0x20, Ram, 0xA000);

        // $C000-$CFFF
        if (_ultimax)
        {
            SetReadRange(0xC0, 0x10, null, 0);
            SetWriteRange(0xC0, 0x10, null, 0);
        }
        else
        {
            SetReadRange(0xC0, 0x10, Ram, 0xC000);
            SetWriteRange(0xC0, 0x10, Ram, 0xC000);
        }

        // $D000-$DFFF
        switch (_mapD000)
        {
            case Map.Io:
                SetReadRange(0xD0, 0x10, null, 0);
                SetWriteRange(0xD0, 0x10, null, 0);
                break;
            case Map.Char:
                SetReadRange(0xD0, 0x10, _char, 0);
                SetWriteRange(0xD0, 0x10, Ram, 0xD000);
                break;
            default:
                SetReadRange(0xD0, 0x10, Ram, 0xD000);
                SetWriteRange(0xD0, 0x10, Ram, 0xD000);
                break;
        }

        // $E000-$FFFF
        switch (_mapE000)
        {
            case Map.Kernal: SetReadRange(0xE0, 0x20, _kernal, 0); break;
            case Map.RomH: SetReadRange(0xE0, 0x20, _romH, _romHOffset); break;
            case Map.Open: SetReadRange(0xE0, 0x20, null, 0); break;
            default: SetReadRange(0xE0, 0x20, Ram, 0xE000); break;
        }
        if (_ultimax) SetWriteRange(0xE0, 0x20, null, 0);
        else SetWriteRange(0xE0, 0x20, Ram, 0xE000);
    }

    private void SetReadRange(int firstPage, int pageCount, byte[]? arr, int targetOffset)
    {
        if (arr is not null && (uint)targetOffset > (uint)(arr.Length - (pageCount << 8)))
            throw new ArgumentOutOfRangeException(nameof(targetOffset));
        int bias = arr is not null ? targetOffset - (firstPage << 8) : 0;
        for (int i = 0; i < pageCount; i++)
        {
            _rd[firstPage + i] = arr;
            _rdBias[firstPage + i] = bias;
        }
    }

    private void SetWriteRange(int firstPage, int pageCount, byte[]? arr, int targetOffset)
    {
        if (arr is not null && (uint)targetOffset > (uint)(arr.Length - (pageCount << 8)))
            throw new ArgumentOutOfRangeException(nameof(targetOffset));
        int bias = arr is not null ? targetOffset - (firstPage << 8) : 0;
        for (int i = 0; i < pageCount; i++)
        {
            _wr[firstPage + i] = arr;
            _wrBias[firstPage + i] = bias;
        }
    }

    #region CPU bus

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Read(ushort address)
    {
        int page = address >> 8;
#if NET5_0_OR_GREATER
        byte[]? arr = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_rd), (nuint)page);
        byte v = arr is not null
            ? Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(arr), (nuint)(uint)(Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_rdBias), (nuint)page) + address))
            : ReadSpecialInternal(address, peek: false);
#else
        byte[]? arr = _rd[page];
        byte v = arr is not null ? arr[_rdBias[page] + address] : ReadSpecialInternal(address, peek: false);
#endif
        LastBusValue = v;
        return v;
    }

    /// <summary>Reads without side effects (chip registers use Peek). For debuggers.</summary>
    public byte Peek(ushort address)
    {
        int page = address >> 8;
        byte[]? arr = _rd[page];
        return arr is not null ? arr[_rdBias[page] + address] : ReadSpecialInternal(address, peek: true);
    }

    byte IPagedBus.ReadSpecial(ushort address)
    {
        byte v = ReadSpecialInternal(address, peek: false);
        LastBusValue = v;
        return v;
    }

    void IPagedBus.WriteSpecial(ushort address, byte value) => WriteSpecial(address, value);

    private byte ReadSpecialInternal(ushort address, bool peek)
    {
        if ((address >> 8) == 0)
        {
            if (address == 0) return _portDdr;
            if (address == 1) return PortLevels();
            return Ram[address];
        }
        if ((address & 0xF000) == 0xD000 && _mapD000 == Map.Io)
            return ReadIo(address, peek);
        return LastBusValue;
    }

    private byte ReadIo(ushort address, bool peek)
    {
        byte v;
        switch (address >> 8)
        {
            case 0xD0: case 0xD1: case 0xD2: case 0xD3:
                v = Vic is null ? LastBusValue : (peek ? Vic.Peek(address & 0x3F) : Vic.Read(address & 0x3F));
                if (!peek) IoAccessed?.Invoke();
                return v;
            case 0xD4: case 0xD5: case 0xD6: case 0xD7:
            {
                int reg = address & 0x1F;
                if (Sid is null) return LastBusValue;
                if (reg < 0x19) return LastSidWrite; // write-only registers return the SID's internal bus latch
                v = peek ? Sid.Peek(reg) : Sid.Read(reg);
                if (!peek) IoAccessed?.Invoke();
                return v;
            }
            case 0xD8: case 0xD9: case 0xDA: case 0xDB:
                return (byte)((LastBusValue & 0xF0) | (ColorRam[address & 0x3FF] & 0x0F));
            case 0xDC:
                v = Cia1 is null ? LastBusValue : (peek ? Cia1.Peek(address & 0x0F) : Cia1.Read(address & 0x0F));
                if (!peek) IoAccessed?.Invoke();
                return v;
            case 0xDD:
                v = Cia2 is null ? LastBusValue : (peek ? Cia2.Peek(address & 0x0F) : Cia2.Read(address & 0x0F));
                if (!peek) IoAccessed?.Invoke();
                return v;
            default: // $DE00-$DFFF: I/O 1 and I/O 2 on the expansion port
                if (_expansion is { } x)
                {
                    v = (peek ? x.PeekIo(address) : x.ReadIo(address)) ?? LastBusValue;
                    if (!peek) IoAccessed?.Invoke();
                    return v;
                }
                return LastBusValue;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ushort address, byte value)
    {
        LastBusValue = value;
        int page = address >> 8;
#if NET5_0_OR_GREATER
        byte[]? arr = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_wr), (nuint)page);
        if (arr is not null)
        {
            Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(arr), (nuint)(uint)(Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_wrBias), (nuint)page) + address)) = value;
            return;
        }
#else
        byte[]? arr = _wr[page];
        if (arr is not null)
        {
            arr[_wrBias[page] + address] = value;
            return;
        }
#endif
        WriteSpecial(address, value);
    }

    private void WriteSpecial(ushort address, byte value)
    {
        LastBusValue = value;
        if ((address >> 8) == 0)
        {
            if (address == 0)
            {
                _portDdr = value;
                UpdateFloating();
                UpdateMap();
            }
            else if (address == 1)
            {
                _portData = value;
                UpdateFloating();
                UpdateMap();
            }
            else
            {
                Ram[address] = value;
            }
            return;
        }
        if ((address & 0xF000) == 0xD000 && _mapD000 == Map.Io)
            WriteIo(address, value);
    }

    private void WriteIo(ushort address, byte value)
    {
        switch (address >> 8)
        {
            case 0xD0: case 0xD1: case 0xD2: case 0xD3:
                Vic?.Write(address & 0x3F, value);
                IoAccessed?.Invoke();
                return;
            case 0xD4: case 0xD5: case 0xD6: case 0xD7:
                LastSidWrite = value;
                Sid?.Write(address & 0x1F, value);
                IoAccessed?.Invoke();
                return;
            case 0xD8: case 0xD9: case 0xDA: case 0xDB:
                ColorRam[address & 0x3FF] = (byte)(value & 0x0F);
                return;
            case 0xDC:
                Cia1?.Write(address & 0x0F, value);
                IoAccessed?.Invoke();
                return;
            case 0xDD:
                Cia2?.Write(address & 0x0F, value);
                IoAccessed?.Invoke();
                return;
            default: // $DE00-$DFFF: I/O 1 and I/O 2 on the expansion port
                _expansion?.WriteIo(address, value);
                IoAccessed?.Invoke();
                return;
        }
    }

    /// <summary>Writes RAM directly, bypassing the PLA (for program injection and the memory editor).</summary>
    public void PokeRam(int address, byte value) => Ram[address & 0xFFFF] = value;

    #endregion

    #region VIC bus

    /// <summary>
    /// VIC read of a 14-bit address in the current bank. The character ROM is visible at $1000-$1FFF in banks 0
    /// and 2; in Ultimax mode ROMH is visible at $3000-$3FFF of every bank (VICE: ultimax_romh_phi1).
    /// </summary>
    public byte ReadVic(int address14)
    {
        byte v = PeekVic(address14);
        LastBusValue = v;
        return v;
    }

    /// <summary>The same read without leaving the value on the bus, for debuggers and viewers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte PeekVic(int address14)
    {
        int a = address14 & 0x3FFF;
        if (_ultimax && a >= 0x3000 && _romH is { } h)
            return h[_romHOffset + ((a & 0x0FFF) | 0x1000)];
        if ((a & 0x3000) == 0x1000 && (VicBank & 1) == 0 && !_ultimax)
            return _char[a & 0x0FFF];
        return Ram[(VicBank << 14) | a];
    }

    public byte ReadColor(int address10) => (byte)(ColorRam[address10 & 0x3FF] & 0x0F);

    #endregion
}
