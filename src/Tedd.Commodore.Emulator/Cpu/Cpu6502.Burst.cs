using System;
using System.Runtime.CompilerServices;
#if NET5_0_OR_GREATER
using System.Buffers.Binary;
using System.Runtime.InteropServices;
#endif
using Tedd.Commodore.Emulator.Bus;

namespace Tedd.Commodore.Emulator.Cpu;

public sealed partial class Cpu6502
{
    // Maximum cycle length of any single NMOS 6502 instruction (illegal RMW (zp,X)/(zp),Y = 8 cycles).
    private const int MaxInstructionCycles = 8;

    private bool _inFastBurst;
    private bool _burstExitRequested;
    private bool _mapOrIoTouched;
    private long _foldCyclesDelta;

    /// <summary>True while the CPU is executing inside a multi-instruction fast burst.</summary>
    internal bool InFastBurst => _inFastBurst;

    /// <summary>Requests that an active fast burst exit cleanly at the end of the current instruction.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RequestBurstExit() => _burstExitRequested = true;

    /// <summary>
    /// Advances the CPU by <paramref name="cycleCount"/> bus/stall cycles, using a register-resident
    /// whole-instruction fast path on paged buses whenever no mid-instruction stall, access tracker,
    /// or unmasked interrupt transition is active, and falling back to cycle-exact <see cref="Clock"/>
    /// for remaining tail cycles or special hardware states.
    /// </summary>
    public void RunCycles(long cycleCount)
    {
        if (cycleCount <= 0)
            return;

        long targetTotal = Cycles + StallCycles + cycleCount;
        _burstExitRequested = false;
        _inFastBurst = true;
        try
        {
            while (Cycles + StallCycles < targetTotal)
            {
                long remaining = targetTotal - (Cycles + StallCycles);
                if (remaining >= MaxInstructionCycles && CanEnterFastBurst())
                {
                    RunFastPagedBurst(Cycles + remaining - MaxInstructionCycles, targetTotal, exactBudget: true);
                    if (_burstExitRequested || Cycles + StallCycles >= targetTotal)
                        break;
                    continue;
                }

                Clock();
                if (_burstExitRequested && _fetch)
                    break;
            }
        }
        finally
        {
            _inFastBurst = false;
        }
    }

    /// <summary>
    /// Advances the CPU by at least <paramref name="minCycles"/> bus/stall cycles, stopping cleanly on an
    /// instruction boundary when possible (used by CPU-only frequency scaling so instructions are not split
    /// across system clock ticks unless halted by RDY or switching CPUs). Returns total bus+stall cycles advanced.
    /// </summary>
    public long RunCyclesAtLeast(long minCycles)
    {
        if (minCycles <= 0)
            return 0;

        long startTotal = Cycles + StallCycles;
        long targetTotal = startTotal + minCycles;
        _burstExitRequested = false;
        _inFastBurst = true;
        try
        {
            while (Cycles + StallCycles < targetTotal)
            {
                long remaining = targetTotal - (Cycles + StallCycles);
                if (CanEnterFastBurst())
                {
                    RunFastPagedBurst(Cycles + remaining - 1, targetTotal, exactBudget: false);
                    if (_burstExitRequested || Cycles + StallCycles >= targetTotal)
                        break;
                    continue;
                }

                Clock();
                if (_burstExitRequested && _fetch)
                    break;
            }
        }
        finally
        {
            _inFastBurst = false;
        }

        return (Cycles + StallCycles) - startTotal;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanEnterFastBurst()
    {
        if (_pagedBus is null || AccessTracker is not null || !_fetch || !Rdy || Jammed || _burstExitRequested)
            return false;
        if (Nmi && !_nmiLinePrev)
            return false;
        if (_nmiTake || _irqTake || _nmiLatched || _nmiDet1 || _nmiDet2 || _irqDet1 || _irqDet2)
            return false;
        if (Irq && (_p & FlagI) == 0)
            return false;
        return true;
    }

    /// <summary>
    /// Register-resident whole-instruction execution loop.
    /// Zero locals are passed by <c>ref</c> to any helper call so RyuJIT keeps all 6502 architectural
    /// registers (<c>pc, a, x, y, s, p, cycles, lastBus</c>) enregistered in x64 GPRs, and shared
    /// addressing/RMW blocks keep native code compact inside the L1 instruction cache.
    /// </summary>
    private void RunFastPagedBurst(long cycleLimit, long targetTotal, bool exactBudget)
    {
        IPagedBus bus = _pagedBus!;
        byte[]?[] readPages = bus.ReadPages;
        int[] readBiases = bus.ReadBiases;
        byte[]?[] writePages = bus.WritePages;
        int[] writeBiases = bus.WriteBiases;
        byte[] zpRam = bus.ZeroPageRam;
        int zpOff = bus.ZeroPageOffset;

        if (readPages.Length < 256 || readBiases.Length < 256 || writePages.Length < 256 || writeBiases.Length < 256)
            return;

        int pc = PC;
        int a = A;
        int x = X;
        int y = Y;
        int s = S;
        int p = _p;
        long cycles = Cycles;
        int lastBus = bus.LastBusValue;
        int opcode = _opcode;

        int codePage = -1;
        byte[]? codeArr = null;
        int codeBias = 0;
        bool executedFast = false;
#if NET5_0_OR_GREATER
        int jitCheckMode = JitSupported ? 1 : 0; // 0=none, 1=lookup-only, 2=allow-compile
#endif

        _mapOrIoTouched = false;

        // Shared scratch locals for multi-opcode addressing & RMW blocks
        int addr;
        int val;
        int zpAddr;
        bool branchTaken;

        while (cycles <= cycleLimit)
        {
#if NET5_0_OR_GREATER
            if (jitCheckMode != 0)
            {
                bool allowCompile = jitCheckMode == 2;
                jitCheckMode = 0;
                if (pc >= 0x0200 && cycles + 16 <= cycleLimit)
                {
                    CompiledBlock? jitBlock = (allowCompile || _jitMapVersion != bus.MapVersion)
                        ? TryGetOrCompileJitBlock(pc, readPages, readBiases, bus.MapVersion, allowCompile)
                        : (TryLookupValidJitBlockFast(pc) ?? TryGetOrCompileJitBlock(pc, readPages, readBiases, bus.MapVersion, allowCompile: false));
                    if (jitBlock is not null && cycles + jitBlock.MaxPathCycles <= cycleLimit)
                    {
                        var jitState = new JitState
                        {
                            Pc = pc,
                            A = a,
                            X = x,
                            Y = y,
                            S = s,
                            P = p,
                            LastBus = lastBus,
                            Cycles = cycles,
                            CycleLimit = cycleLimit - jitBlock.MaxPathCycles,
                            ZpRam = zpRam,
                            ZpOff = zpOff,
                            ReadPages = readPages,
                            ReadBiases = readBiases,
                            WritePages = writePages,
                            WriteBiases = writeBiases,
                            PageHasCode = _jitPageHasCode!,
                            SmcPage = -1
                        };

                        // Direct-threaded JIT block chaining loop (zero struct repack between JSR/RTS/region exits)
                        while (true)
                        {
                            int entryPc = jitBlock.StartPc;
                            jitState.CycleLimit = cycleLimit - jitBlock.MaxPathCycles;
                            jitBlock.Execute(ref jitState);
                            if (jitState.SmcPage >= 0)
                            {
                                InvalidateJitPage(jitState.SmcPage);
                                break;
                            }
                            if (jitState.Pc == entryPc || jitState.Cycles > cycleLimit)
                                break;

                            CompiledBlock? next = TryLookupValidJitBlockFast(jitState.Pc);
                            if (next is null)
                            {
                                // Lookup-only: never trigger cold compilation on arbitrary JIT exits
                                next = TryGetOrCompileJitBlock(jitState.Pc, readPages, readBiases, bus.MapVersion, allowCompile: false);
                            }
                            if (next is null || jitState.Cycles + next.MaxPathCycles > cycleLimit)
                                break;
                            jitBlock = next;
                        }

                        pc = jitState.Pc;
                        a = jitState.A;
                        x = jitState.X;
                        y = jitState.Y;
                        s = jitState.S;
                        p = jitState.P;
                        cycles = jitState.Cycles;
                        executedFast = true;
                        codePage = -1;
                        continue;
                    }
                }
            }
#endif
            int pPage = pc >> 8;
            bool fast3BytePage;
            if (pPage == codePage)
            {
#if NET5_0_OR_GREATER
                opcode = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(codeArr!), codeBias + pc);
#else
                opcode = codeArr![codeBias + pc];
#endif
                fast3BytePage = (pc & 0xFF) <= 0xFD;
                pc = (pc + 1) & 0xFFFF;
            }
            else if (pPage == 0 && pc >= 2)
            {
#if NET5_0_OR_GREATER
                opcode = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(zpRam), zpOff + pc);
#else
                opcode = zpRam[zpOff + pc];
#endif
                fast3BytePage = false;
                pc = (pc + 1) & 0xFFFF;
            }
            else
            {
#if NET5_0_OR_GREATER
                byte[]? pageArr = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(readPages), pPage);
#else
                byte[]? pageArr = readPages[pPage];
#endif
                if (pageArr is not null)
                {
                    codePage = pPage;
                    codeArr = pageArr;
#if NET5_0_OR_GREATER
                    codeBias = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(readBiases), pPage);
                    opcode = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(pageArr), codeBias + pc);
#else
                    codeBias = readBiases[pPage];
                    opcode = pageArr[codeBias + pc];
#endif
                    fast3BytePage = (pc & 0xFF) <= 0xFD;
                    pc = (pc + 1) & 0xFFFF;
                }
                else
                {
                    goto ExecuteOneViaClockBeforeFetch;
                }
            }

            lastBus = opcode;

            switch (opcode)
            {
                // =====================================================================
                // Immediate Read Opcodes (2 cycles)
                // =====================================================================
                case 0xA9: // LDA #imm
                case 0xA2: // LDX #imm
                case 0xA0: // LDY #imm
                case 0x09: // ORA #imm
                case 0x29: // AND #imm
                case 0x49: // EOR #imm
                case 0x69: // ADC #imm
                case 0xE9: // SBC #imm
                case 0xEB: // SBC #imm (illegal)
                case 0xC9: // CMP #imm
                case 0xE0: // CPX #imm
                case 0xC0: // CPY #imm
                case 0x80: case 0x82: case 0x89: case 0xC2: case 0xE2: // NOP #imm
                case 0x0B: case 0x2B: // ANC #imm
                case 0x4B: // ALR #imm
                case 0xCB: // SBX #imm
                {
                    if (fast3BytePage)
                    {
                        val = ReadBounded(codeArr!, codeBias + pc);
                        pc++;
                    }
                    else
                    {
                        val = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    lastBus = val;
                    cycles += 2;
                    goto ApplyReadOp;
                }

                // =====================================================================
                // Zero-Page Read Opcodes (3 cycles)
                // =====================================================================
                case 0xA5: // LDA zp
                case 0xA6: // LDX zp
                case 0xA4: // LDY zp
                case 0x05: // ORA zp
                case 0x25: // AND zp
                case 0x45: // EOR zp
                case 0x65: // ADC zp
                case 0xE5: // SBC zp
                case 0xC5: // CMP zp
                case 0xE4: // CPX zp
                case 0xC4: // CPY zp
                case 0x24: // BIT zp
                case 0xA7: // LAX zp
                case 0x04: case 0x44: case 0x64: // NOP zp
                {
                    if (fast3BytePage)
                    {
                        zpAddr = ReadBounded(codeArr!, codeBias + pc);
                        pc++;
                    }
                    else
                    {
                        zpAddr = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    val = zpAddr >= 2
                        ? ReadBounded(zpRam, zpOff + zpAddr)
                        : ReadSpecialSlow(bus, (ushort)zpAddr, (byte)zpAddr);
                    lastBus = val;
                    cycles += 3;
                    goto ApplyReadOp;
                }

                // =====================================================================
                // Zero-Page,X / Zero-Page,Y Read Opcodes (4 cycles)
                // =====================================================================
                case 0xB5: case 0xB4: case 0x15: case 0x35: case 0x55: case 0x75: case 0xF5: case 0xD5:
                case 0x14: case 0x34: case 0x54: case 0x74: case 0xD4: case 0xF4:
                    zpAddr = x;
                    goto ReadZpIndexedCommon;
                case 0xB6: // LDX zp,Y
                case 0xB7: // LAX zp,Y
                    zpAddr = y;
                    goto ReadZpIndexedCommon;
                ReadZpIndexedCommon:
                {
                    int baseZp;
                    if (fast3BytePage)
                    {
                        baseZp = ReadBounded(codeArr!, codeBias + pc);
                        pc++;
                    }
                    else
                    {
                        baseZp = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    int dummy = baseZp >= 2
                        ? ReadBounded(zpRam, zpOff + baseZp)
                        : ReadSpecialSlow(bus, (ushort)baseZp, (byte)baseZp);
                    zpAddr = (baseZp + zpAddr) & 0xFF;
                    val = zpAddr >= 2
                        ? ReadBounded(zpRam, zpOff + zpAddr)
                        : ReadSpecialSlow(bus, (ushort)zpAddr, (byte)dummy);
                    lastBus = val;
                    cycles += 4;
                    goto ApplyReadOp;
                }

                // =====================================================================
                // Absolute Read Opcodes (4 cycles)
                // =====================================================================
                case 0xAD: // LDA abs
                case 0xAE: // LDX abs
                case 0xAC: // LDY abs
                case 0x0D: // ORA abs
                case 0x2D: // AND abs
                case 0x4D: // EOR abs
                case 0x6D: // ADC abs
                case 0xED: // SBC abs
                case 0xCD: // CMP abs
                case 0xEC: // CPX abs
                case 0xCC: // CPY abs
                case 0x2C: // BIT abs
                case 0xAF: // LAX abs
                case 0x0C: // NOP abs
                {
                    if (fast3BytePage)
                    {
                        addr = ReadBoundedU16(codeArr!, codeBias + pc);
                        pc += 2;
                        lastBus = addr >> 8;
                    }
                    else
                    {
                        addr = FetchU16CrossPageSlow((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 2) & 0xFFFF;
                        lastBus = addr >> 8;
                    }
                    cycles += 4;
                    goto ReadMemAtAddrAndApply;
                }

                // =====================================================================
                // Absolute,X / Absolute,Y Read Opcodes (4 or 5 cycles)
                // =====================================================================
                case 0xBD: case 0xBC: case 0x1D: case 0x3D: case 0x5D: case 0x7D: case 0xFD: case 0xDD:
                case 0x1C: case 0x3C: case 0x5C: case 0x7C: case 0xDC: case 0xFC:
                    zpAddr = x;
                    goto ReadAbsIndexedCommon;
                case 0xB9: case 0xBE: case 0x19: case 0x39: case 0x59: case 0x79: case 0xF9: case 0xD9: case 0xBF:
                    zpAddr = y;
                    goto ReadAbsIndexedCommon;
                ReadAbsIndexedCommon:
                {
                    int baseAddr;
                    if (fast3BytePage)
                    {
                        baseAddr = ReadBoundedU16(codeArr!, codeBias + pc);
                        pc += 2;
                        lastBus = baseAddr >> 8;
                    }
                    else
                    {
                        baseAddr = FetchU16CrossPageSlow((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 2) & 0xFFFF;
                        lastBus = baseAddr >> 8;
                    }
                    int lowSum = (baseAddr & 0xFF) + zpAddr;
                    addr = (baseAddr + zpAddr) & 0xFFFF;
                    if (lowSum > 0xFF)
                    {
                        lastBus = ReadMemOutline((ushort)((baseAddr & 0xFF00) | (lowSum & 0xFF)), readPages, readBiases, bus, (byte)lastBus);
                        cycles += 5;
                    }
                    else
                    {
                        cycles += 4;
                    }
                    goto ReadMemAtAddrAndApply;
                }

                // =====================================================================
                // (zp,X) Read Opcodes (6 cycles)
                // =====================================================================
                case 0xA1: case 0x01: case 0x21: case 0x41: case 0x61: case 0xE1: case 0xC1: case 0xA3:
                {
                    int ptr0;
                    if (fast3BytePage)
                    {
#if NET5_0_OR_GREATER
                        ptr0 = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(codeArr!), codeBias + pc);
#else
                        ptr0 = codeArr![codeBias + pc];
#endif
                        pc++;
                    }
                    else
                    {
                        ptr0 = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    lastBus = ptr0 >= 2
#if NET5_0_OR_GREATER
                        ? Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(zpRam), zpOff + ptr0)
#else
                        ? zpRam[zpOff + ptr0]
#endif
                        : ReadSpecialSlow(bus, (ushort)ptr0, (byte)ptr0);
                    int ptr = (ptr0 + x) & 0xFF;
                    if ((uint)(ptr - 2) < 253u)
                    {
                        addr = ReadBoundedU16(zpRam, zpOff + ptr);
                    }
                    else
                    {
                        addr = ReadZpPtrSlow((byte)ptr, zpRam, zpOff, bus, (byte)lastBus);
                    }
                    lastBus = addr >> 8;
                    cycles += 6;
                    goto ReadMemAtAddrAndApply;
                }

                // =====================================================================
                // (zp),Y Read Opcodes (5 or 6 cycles)
                // =====================================================================
                case 0xB1: case 0x11: case 0x31: case 0x51: case 0x71: case 0xF1: case 0xD1: case 0xB3:
                {
                    int ptr;
                    if (fast3BytePage)
                    {
#if NET5_0_OR_GREATER
                        ptr = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(codeArr!), codeBias + pc);
#else
                        ptr = codeArr![codeBias + pc];
#endif
                        pc++;
                    }
                    else
                    {
                        ptr = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    int baseAddr;
                    if ((uint)(ptr - 2) < 253u)
                    {
                        baseAddr = ReadBoundedU16(zpRam, zpOff + ptr);
                    }
                    else
                    {
                        baseAddr = ReadZpPtrSlow((byte)ptr, zpRam, zpOff, bus, (byte)ptr);
                    }
                    lastBus = baseAddr >> 8;
                    int lowSum = (baseAddr & 0xFF) + y;
                    addr = (baseAddr + y) & 0xFFFF;
                    if (lowSum > 0xFF)
                    {
                        lastBus = ReadMemOutline((ushort)((baseAddr & 0xFF00) | (lowSum & 0xFF)), readPages, readBiases, bus, (byte)lastBus);
                        cycles += 6;
                    }
                    else
                    {
                        cycles += 5;
                    }
                    goto ReadMemAtAddrAndApply;
                }

                // =====================================================================
                // Store Opcodes (STA, STX, STY, SAX)
                // =====================================================================
                case 0x85: val = a; goto StoreZp;
                case 0x86: val = x; goto StoreZp;
                case 0x84: val = y; goto StoreZp;
                case 0x87: val = a & x; goto StoreZp;
                StoreZp:
                {
                    if (fast3BytePage)
                    {
#if NET5_0_OR_GREATER
                        zpAddr = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(codeArr!), codeBias + pc);
#else
                        zpAddr = codeArr![codeBias + pc];
#endif
                        pc++;
                    }
                    else
                    {
                        zpAddr = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    lastBus = val;
                    if (zpAddr >= 2)
                    {
#if NET5_0_OR_GREATER
                        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(zpRam), zpOff + zpAddr) = (byte)val;
#else
                        zpRam[zpOff + zpAddr] = (byte)val;
#endif
                    }
                    else
                    {
                        WriteSpecialSlow(bus, (ushort)zpAddr, (byte)val);
                    }
                    cycles += 3;
                    break;
                }

                case 0x95: val = a; zpAddr = x; goto StoreZpIndexed;
                case 0x94: val = y; zpAddr = x; goto StoreZpIndexed;
                case 0x96: val = x; zpAddr = y; goto StoreZpIndexed;
                case 0x97: val = a & x; zpAddr = y; goto StoreZpIndexed;
                StoreZpIndexed:
                {
                    int baseZp;
                    if (fast3BytePage)
                    {
#if NET5_0_OR_GREATER
                        baseZp = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(codeArr!), codeBias + pc);
#else
                        baseZp = codeArr![codeBias + pc];
#endif
                        pc++;
                    }
                    else
                    {
                        baseZp = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    if (baseZp < 2)
                        ReadSpecialSlow(bus, (ushort)baseZp, (byte)baseZp);
                    int targetZp = (baseZp + zpAddr) & 0xFF;
                    lastBus = val;
                    if (targetZp >= 2)
                    {
#if NET5_0_OR_GREATER
                        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(zpRam), zpOff + targetZp) = (byte)val;
#else
                        zpRam[zpOff + targetZp] = (byte)val;
#endif
                    }
                    else
                    {
                        WriteSpecialSlow(bus, (ushort)targetZp, (byte)val);
                    }
                    cycles += 4;
                    break;
                }

                case 0x8D: val = a; goto StoreAbs;
                case 0x8E: val = x; goto StoreAbs;
                case 0x8C: val = y; goto StoreAbs;
                case 0x8F: val = a & x; goto StoreAbs;
                StoreAbs:
                {
                    if (fast3BytePage)
                    {
                        addr = ReadBoundedU16(codeArr!, codeBias + pc);
                        pc += 2;
                    }
                    else
                    {
                        addr = FetchU16CrossPageSlow((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 2) & 0xFFFF;
                    }
                    cycles += 4;
                    goto WriteValToAddr;
                }

                case 0x9D: // STA abs,X
                case 0x99: // STA abs,Y
                {
                    int idx = opcode == 0x9D ? x : y;
                    int baseAddr;
                    if (fast3BytePage)
                    {
                        baseAddr = ReadBoundedU16(codeArr!, codeBias + pc);
                        pc += 2;
                        lastBus = baseAddr >> 8;
                    }
                    else
                    {
                        baseAddr = FetchU16CrossPageSlow((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 2) & 0xFFFF;
                        lastBus = baseAddr >> 8;
                    }
                    int lowSum = (baseAddr & 0xFF) + idx;
                    int wrongAddr = (baseAddr & 0xFF00) | (lowSum & 0xFF);
#if NET5_0_OR_GREATER
                    if (Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(readPages), wrongAddr >> 8) is null)
#else
                    if (readPages[wrongAddr >> 8] is null)
#endif
                    {
                        ReadSpecialSlow(bus, (ushort)wrongAddr, (byte)lastBus);
                    }
                    addr = (baseAddr + idx) & 0xFFFF;
                    val = a;
                    cycles += 5;
                    goto WriteValToAddr;
                }

                case 0x81: // STA (zp,X)
                case 0x83: // SAX (zp,X)
                {
                    int ptr0;
                    if (fast3BytePage)
                    {
#if NET5_0_OR_GREATER
                        ptr0 = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(codeArr!), codeBias + pc);
#else
                        ptr0 = codeArr![codeBias + pc];
#endif
                        pc++;
                    }
                    else
                    {
                        ptr0 = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    lastBus = ptr0 >= 2
#if NET5_0_OR_GREATER
                        ? Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(zpRam), zpOff + ptr0)
#else
                        ? zpRam[zpOff + ptr0]
#endif
                        : ReadSpecialSlow(bus, (ushort)ptr0, (byte)ptr0);
                    int ptr = (ptr0 + x) & 0xFF;
                    addr = (uint)(ptr - 2) < 253u
                        ? ReadBoundedU16(zpRam, zpOff + ptr)
                        : ReadZpPtrSlow((byte)ptr, zpRam, zpOff, bus, (byte)lastBus);
                    val = opcode == 0x81 ? a : (a & x);
                    cycles += 6;
                    goto WriteValToAddr;
                }

                case 0x91: // STA (zp),Y
                {
                    int ptr;
                    if (fast3BytePage)
                    {
#if NET5_0_OR_GREATER
                        ptr = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(codeArr!), codeBias + pc);
#else
                        ptr = codeArr![codeBias + pc];
#endif
                        pc++;
                    }
                    else
                    {
                        ptr = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    int baseAddr = (uint)(ptr - 2) < 253u
                        ? ReadBoundedU16(zpRam, zpOff + ptr)
                        : ReadZpPtrSlow((byte)ptr, zpRam, zpOff, bus, (byte)ptr);
                    lastBus = baseAddr >> 8;
                    int lowSum = (baseAddr & 0xFF) + y;
                    int wrongAddr = (baseAddr & 0xFF00) | (lowSum & 0xFF);
#if NET5_0_OR_GREATER
                    if (Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(readPages), wrongAddr >> 8) is null)
#else
                    if (readPages[wrongAddr >> 8] is null)
#endif
                    {
                        ReadSpecialSlow(bus, (ushort)wrongAddr, (byte)lastBus);
                    }
                    addr = (baseAddr + y) & 0xFFFF;
                    val = a;
                    cycles += 6;
                    goto WriteValToAddr;
                }

                // =====================================================================
                // Accumulator Shifts & RMW Memory Opcodes (ASL, ROL, LSR, ROR, DEC, INC, DCP)
                // =====================================================================
                case 0x0A: // ASL A
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    p = (p & ~FlagC) | ((a >> 7) & FlagC);
                    a = (a << 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0x4A: // LSR A
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    p = (p & ~FlagC) | (a & FlagC);
                    a >>= 1;
                    p = (p & ~(FlagN | FlagZ)) | (((a - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0x2A: // ROL A
                {
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    int c = p & FlagC;
                    p = (p & ~FlagC) | ((a >> 7) & FlagC);
                    a = ((a << 1) | c) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                }
                case 0x6A: // ROR A
                {
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    int c = p & FlagC;
                    p = (p & ~FlagC) | (a & FlagC);
                    a = (a >> 1) | (c << 7);
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                }

                // RMW Zero-Page (5 cycles)
                case 0x06: case 0x26: case 0x46: case 0x66: case 0xC6: case 0xE6: case 0xC7:
                {
                    if (fast3BytePage)
                    {
                        zpAddr = ReadBounded(codeArr!, codeBias + pc);
                        pc++;
                    }
                    else
                    {
                        zpAddr = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    cycles += 5;
                    goto ExecuteRmwZp;
                }

                // RMW Zero-Page,X (6 cycles)
                case 0x16: case 0x36: case 0x56: case 0x76: case 0xD6: case 0xF6: case 0xD7:
                {
                    int baseZp;
                    if (fast3BytePage)
                    {
                        baseZp = ReadBounded(codeArr!, codeBias + pc);
                        pc++;
                    }
                    else
                    {
                        baseZp = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    if (baseZp < 2)
                        lastBus = ReadSpecialSlow(bus, (ushort)baseZp, (byte)baseZp);
                    else
                        lastBus = ReadBounded(zpRam, zpOff + baseZp);
                    zpAddr = (baseZp + x) & 0xFF;
                    cycles += 6;
                    goto ExecuteRmwZp;
                }
                ExecuteRmwZp:
                {
                    if (zpAddr >= 2)
                    {
                        val = ReadBounded(zpRam, zpOff + zpAddr);
                    }
                    else
                    {
                        val = ReadSpecialSlow(bus, (ushort)zpAddr, (byte)lastBus);
                        WriteSpecialSlow(bus, (ushort)zpAddr, (byte)val);
                    }
                    goto ModifyRmwValZp;
                }

                // RMW Absolute (6 cycles)
                case 0x0E: case 0x2E: case 0x4E: case 0x6E: case 0xCE: case 0xEE: case 0xCF:
                {
                    if (fast3BytePage)
                    {
                        addr = ReadBoundedU16(codeArr!, codeBias + pc);
                        pc += 2;
                        lastBus = addr >> 8;
                    }
                    else
                    {
                        addr = FetchU16CrossPageSlow((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 2) & 0xFFFF;
                        lastBus = addr >> 8;
                    }
                    cycles += 6;
                    goto ExecuteRmwAbs;
                }

                // RMW Absolute,X / Absolute,Y (7 cycles)
                case 0x1E: case 0x3E: case 0x5E: case 0x7E: case 0xDE: case 0xFE: case 0xDF: case 0xDB:
                {
                    int idx = opcode == 0xDB ? y : x;
                    int baseAddr;
                    if (fast3BytePage)
                    {
                        baseAddr = ReadBoundedU16(codeArr!, codeBias + pc);
                        pc += 2;
                        lastBus = baseAddr >> 8;
                    }
                    else
                    {
                        baseAddr = FetchU16CrossPageSlow((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 2) & 0xFFFF;
                        lastBus = baseAddr >> 8;
                    }
                    int lowSum = (baseAddr & 0xFF) + idx;
                    lastBus = ReadMemOutline((ushort)((baseAddr & 0xFF00) | (lowSum & 0xFF)), readPages, readBiases, bus, (byte)lastBus);
                    addr = (baseAddr + idx) & 0xFFFF;
                    cycles += 7;
                    goto ExecuteRmwAbs;
                }
                ExecuteRmwAbs:
                {
                    int rmwPage = addr >> 8;
                    byte[]? rArr = GetPageArray(readPages, rmwPage);
                    byte[]? wArr = GetPageArray(writePages, rmwPage);
                    val = rArr is not null
                        ? ReadBounded(rArr, GetPageBias(readBiases, rmwPage) + addr)
                        : ReadSpecialSlow(bus, (ushort)addr, (byte)lastBus);
                    if (wArr is null)
                    {
                        WriteSpecialSlow(bus, (ushort)addr, (byte)val);
                    }
                    goto ModifyRmwValAbs;
                }

                // =====================================================================
                // Implied Register & Flag Opcodes (2 cycles)
                // =====================================================================
                case 0x18: lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus); p &= ~FlagC; cycles += 2; break;
                case 0x38: lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus); p |= FlagC; cycles += 2; break;
                case 0x58: // CLI
                    if (Irq || Nmi || _nmiLatched) { pc = (pc - 1) & 0xFFFF; goto ExecuteOneViaClockBeforeFetch; }
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    p &= ~FlagI;
                    cycles += 2;
                    break;
                case 0x78: lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus); p |= FlagI; cycles += 2; break;
                case 0xB8: lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus); p &= ~FlagV; cycles += 2; break;
                case 0xD8: lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus); p &= ~FlagD; cycles += 2; break;
                case 0xF8: lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus); p |= FlagD; cycles += 2; break;

                case 0xCA: // DEX
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    x = (x - 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (x & FlagN) | (((x - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0x88: // DEY
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    y = (y - 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (y & FlagN) | (((y - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0xE8: // INX
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    x = (x + 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (x & FlagN) | (((x - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0xC8: // INY
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    y = (y + 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (y & FlagN) | (((y - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0xAA: // TAX
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    x = a;
                    p = (p & ~(FlagN | FlagZ)) | (x & FlagN) | (((x - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0xA8: // TAY
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    y = a;
                    p = (p & ~(FlagN | FlagZ)) | (y & FlagN) | (((y - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0x8A: // TXA
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    a = x;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0x98: // TYA
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    a = y;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0xBA: // TSX
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    x = s;
                    p = (p & ~(FlagN | FlagZ)) | (x & FlagN) | (((x - 1) >> 8) & FlagZ);
                    cycles += 2;
                    break;
                case 0x9A: // TXS
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    s = x;
                    cycles += 2;
                    break;
                case 0xEA:
                case 0x1A: case 0x3A: case 0x5A: case 0x7A: case 0xDA: case 0xFA: // NOP
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    cycles += 2;
                    break;

                // =====================================================================
                // Branches (2 / 3 / 4 cycles)
                // =====================================================================
                case 0x10: branchTaken = (p & FlagN) == 0; goto DoBranch;
                case 0x30: branchTaken = (p & FlagN) != 0; goto DoBranch;
                case 0x50: branchTaken = (p & FlagV) == 0; goto DoBranch;
                case 0x70: branchTaken = (p & FlagV) != 0; goto DoBranch;
                case 0x90: branchTaken = (p & FlagC) == 0; goto DoBranch;
                case 0xB0: branchTaken = (p & FlagC) != 0; goto DoBranch;
                case 0xD0: branchTaken = (p & FlagZ) == 0; goto DoBranch;
                case 0xF0: branchTaken = (p & FlagZ) != 0; goto DoBranch;
                DoBranch:
                {
                    sbyte rel;
                    if (fast3BytePage)
                    {
                        rel = (sbyte)ReadBounded(codeArr!, codeBias + pc);
                        pc++;
                    }
                    else
                    {
                        rel = (sbyte)ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    lastBus = (byte)rel;
                    if (!branchTaken)
                    {
                        cycles += 2;
                        break;
                    }
                    lastBus = fast3BytePage ? ReadBounded(codeArr!, codeBias + pc) : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    int target = (pc + rel) & 0xFFFF;
                    if ((target & 0xFF00) == (pc & 0xFF00))
                    {
                        pc = target;
                        cycles += 3;
                        if (((opcode - 0xD0) & ~0x20) == 0 && fast3BytePage && (uint)(rel + 9) <= 6u && cycles <= cycleLimit)
                        {
                            ulong packed = TryFoldBackwardBranchLoop(
                                opcode, target, rel, a, x, y, p, lastBus, codePage, codeArr!, codeBias,
                                zpRam, zpOff, readPages, readBiases, writePages, writeBiases,
                                cycles, cycleLimit, targetTotal, exactBudget);
                            if ((packed & (1UL << 63)) != 0)
                            {
                                pc = (int)(packed & 0xFFFF);
                                x = (int)((packed >> 16) & 0xFF);
                                y = (int)((packed >> 24) & 0xFF);
                                p = (int)((packed >> 32) & 0xFF);
                                lastBus = (int)((packed >> 40) & 0xFF);
                                a = (int)((packed >> 48) & 0xFF);
                                cycles += _foldCyclesDelta;
                            }
                        }
                    }
                    else
                    {
                        lastBus = ReadMemOutline((ushort)((pc & 0xFF00) | (target & 0xFF)), readPages, readBiases, bus, (byte)lastBus);
                        pc = target;
                        cycles += 4;
                    }
#if NET5_0_OR_GREATER
                    if (JitSupported)
                        jitCheckMode = rel < 0 ? 2 : 1;
#endif
                    break;
                }

                // =====================================================================
                // Jumps, Subroutines, Stack
                // =====================================================================
                case 0x4C: // JMP abs
                {
                    int oldPc = (pc - 1) & 0xFFFF;
                    if (fast3BytePage)
                    {
                        pc = ReadBoundedU16(codeArr!, codeBias + pc);
                        lastBus = pc >> 8;
                    }
                    else
                    {
                        pc = FetchU16CrossPageSlow((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        lastBus = pc >> 8;
                    }
                    cycles += 3;
                    if (pc == oldPc && cycles <= cycleLimit)
                    {
                        long extraIters = (cycleLimit - cycles) / 3 + 1;
                        cycles += extraIters * 3;
                    }
#if NET5_0_OR_GREATER
                    if (JitSupported)
                        jitCheckMode = pc < oldPc ? 2 : 1;
#endif
                    break;
                }

                case 0x6C: // JMP (ind)
                {
                    int ptr;
                    if (fast3BytePage)
                    {
                        ptr = ReadBoundedU16(codeArr!, codeBias + pc);
                    }
                    else
                    {
                        ptr = FetchU16CrossPageSlow((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    }
                    byte lo = ReadMemOutline((ushort)ptr, readPages, readBiases, bus, (byte)(ptr >> 8));
                    byte hi = ReadMemOutline((ushort)((ptr & 0xFF00) | ((ptr + 1) & 0xFF)), readPages, readBiases, bus, lo);
                    lastBus = hi;
                    pc = lo | (hi << 8);
                    cycles += 5;
                    break;
                }

                case 0x20: // JSR abs
                {
                    int lo;
                    if (fast3BytePage)
                    {
                        lo = ReadBounded(codeArr!, codeBias + pc);
                        pc++;
                    }
                    else
                    {
                        lo = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                        pc = (pc + 1) & 0xFFFF;
                    }
                    byte[]? stkW = GetPageArray(writePages, 1);
                    if (stkW is not null)
                    {
                        int stkWBias = GetPageBias(writeBiases, 1);
                        WriteBounded(stkW, stkWBias + (0x0100 | s), (byte)(pc >> 8));
                        s = (s - 1) & 0xFF;
                        WriteBounded(stkW, stkWBias + (0x0100 | s), (byte)pc);
                        s = (s - 1) & 0xFF;
                    }
                    else
                    {
                        WriteSpecialSlow(bus, (ushort)(0x0100 | s), (byte)(pc >> 8));
                        s = (s - 1) & 0xFF;
                        WriteSpecialSlow(bus, (ushort)(0x0100 | s), (byte)pc);
                        s = (s - 1) & 0xFF;
                    }
                    int hi = fast3BytePage && (pc >> 8) == codePage
                        ? ReadBounded(codeArr!, codeBias + pc)
                        : ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)pc);
                    lastBus = hi;
                    pc = lo | (hi << 8);
                    cycles += 6;
#if NET5_0_OR_GREATER
                    if (JitSupported)
                        jitCheckMode = 2;
#endif
                    break;
                }

                case 0x60: // RTS
                {
                    byte[]? stkR = GetPageArray(readPages, 1);
                    int lo, hi;
                    if (stkR is not null)
                    {
                        int stkRBias = GetPageBias(readBiases, 1);
                        s = (s + 1) & 0xFF;
                        lo = ReadBounded(stkR, stkRBias + (0x0100 | s));
                        s = (s + 1) & 0xFF;
                        hi = ReadBounded(stkR, stkRBias + (0x0100 | s));
                    }
                    else
                    {
                        lastBus = ReadSpecialSlow(bus, (ushort)(0x0100 | s), (byte)lastBus);
                        s = (s + 1) & 0xFF;
                        lo = ReadSpecialSlow(bus, (ushort)(0x0100 | s), (byte)lastBus);
                        s = (s + 1) & 0xFF;
                        hi = ReadSpecialSlow(bus, (ushort)(0x0100 | s), (byte)lo);
                    }
                    int retPc = lo | (hi << 8);
                    byte[]? retArr = GetPageArray(readPages, retPc >> 8);
                    lastBus = retArr is not null
                        ? ReadBounded(retArr, GetPageBias(readBiases, retPc >> 8) + retPc)
                        : ReadMemOutline((ushort)retPc, readPages, readBiases, bus, (byte)hi);
                    pc = (retPc + 1) & 0xFFFF;
                    cycles += 6;
#if NET5_0_OR_GREATER
                    if (JitSupported)
                        jitCheckMode = 1;
#endif
                    break;
                }

                case 0x40: // RTI
                {
                    if (Irq || Nmi || _nmiLatched) { pc = (pc - 1) & 0xFFFF; goto ExecuteOneViaClockBeforeFetch; }
                    byte[]? stkR = GetPageArray(readPages, 1);
                    if (stkR is not null)
                    {
                        int stkRBias = GetPageBias(readBiases, 1);
                        s = (s + 1) & 0xFF;
                        p = (ReadBounded(stkR, stkRBias + (0x0100 | s)) | FlagU) & ~FlagB;
                        s = (s + 1) & 0xFF;
                        int lo = ReadBounded(stkR, stkRBias + (0x0100 | s));
                        s = (s + 1) & 0xFF;
                        int hi = ReadBounded(stkR, stkRBias + (0x0100 | s));
                        lastBus = hi;
                        pc = lo | (hi << 8);
                    }
                    else
                    {
                        pc = (pc - 1) & 0xFFFF;
                        goto ExecuteOneViaClockBeforeFetch;
                    }
                    cycles += 6;
                    break;
                }

                case 0x48: // PHA
                case 0x08: // PHP
                {
                    int pushVal = opcode == 0x48 ? a : (p | FlagB | FlagU);
                    if (!fast3BytePage)
                        ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    byte[]? stkW = GetPageArray(writePages, 1);
                    if (stkW is not null)
                        WriteBounded(stkW, GetPageBias(writeBiases, 1) + (0x0100 | s), (byte)pushVal);
                    else
                        WriteSpecialSlow(bus, (ushort)(0x0100 | s), (byte)pushVal);
                    s = (s - 1) & 0xFF;
                    lastBus = pushVal;
                    cycles += 3;
                    break;
                }

                case 0x68: // PLA
                {
                    if (!fast3BytePage)
                        lastBus = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    byte[]? stkR = GetPageArray(readPages, 1);
                    s = (s + 1) & 0xFF;
                    a = stkR is not null
                        ? ReadBounded(stkR, GetPageBias(readBiases, 1) + (0x0100 | s))
                        : ReadSpecialSlow(bus, (ushort)(0x0100 | s), (byte)lastBus);
                    lastBus = a;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    cycles += 4;
                    break;
                }

                case 0x28: // PLP
                {
                    if (Irq || Nmi || _nmiLatched) { pc = (pc - 1) & 0xFFFF; goto ExecuteOneViaClockBeforeFetch; }
                    if (!fast3BytePage)
                        lastBus = ReadMemOutline((ushort)pc, readPages, readBiases, bus, (byte)lastBus);
                    byte[]? stkR = GetPageArray(readPages, 1);
                    s = (s + 1) & 0xFF;
                    int popped = stkR is not null
                        ? ReadBounded(stkR, GetPageBias(readBiases, 1) + (0x0100 | s))
                        : ReadSpecialSlow(bus, (ushort)(0x0100 | s), (byte)lastBus);
                    lastBus = popped;
                    p = (popped | FlagU) & ~FlagB;
                    cycles += 4;
                    break;
                }

                default:
                    pc = (pc - 1) & 0xFFFF;
                    goto ExecuteOneViaClockBeforeFetch;
            }

            goto EndOfInstruction;

        // =====================================================================
        // Shared Memory Read + Read-Op Application
        // =====================================================================
        ReadMemAtAddrAndApply:
            {
                int rPage = addr >> 8;
                byte[]? rArr = GetPageArray(readPages, rPage);
                if (rArr is not null)
                {
                    val = ReadBounded(rArr, GetPageBias(readBiases, rPage) + addr);
                }
                else
                {
                    val = ReadSpecialSlow(bus, (ushort)addr, (byte)lastBus);
                }
                lastBus = val;
            }

        ApplyReadOp:
            switch (opcode)
            {
                case 0xA9: case 0xA5: case 0xB5: case 0xAD: case 0xBD: case 0xB9: case 0xA1: case 0xB1: // LDA
                    a = val;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    break;
                case 0xA2: case 0xA6: case 0xB6: case 0xAE: case 0xBE: // LDX
                    x = val;
                    p = (p & ~(FlagN | FlagZ)) | (x & FlagN) | (((x - 1) >> 8) & FlagZ);
                    break;
                case 0xA0: case 0xA4: case 0xB4: case 0xAC: case 0xBC: // LDY
                    y = val;
                    p = (p & ~(FlagN | FlagZ)) | (y & FlagN) | (((y - 1) >> 8) & FlagZ);
                    break;
                case 0x09: case 0x05: case 0x15: case 0x0D: case 0x1D: case 0x19: case 0x01: case 0x11: // ORA
                    a |= val;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    break;
                case 0x29: case 0x25: case 0x35: case 0x2D: case 0x3D: case 0x39: case 0x21: case 0x31: // AND
                    a &= val;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    break;
                case 0x49: case 0x45: case 0x55: case 0x4D: case 0x5D: case 0x59: case 0x41: case 0x51: // EOR
                    a ^= val;
                    p = (p & ~(FlagN | FlagZ)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    break;
                case 0x69: case 0x65: case 0x75: case 0x6D: case 0x7D: case 0x79: case 0x61: case 0x71: // ADC
                    if ((p & FlagD) == 0)
                    {
                        int sum = a + val + (p & FlagC);
                        p = (p & ~(FlagC | FlagV | FlagN | FlagZ))
                            | (sum > 0xFF ? FlagC : 0)
                            | (((~(a ^ val) & (a ^ sum)) & 0x80) != 0 ? FlagV : 0);
                        a = sum & 0xFF;
                        p |= (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    }
                    else
                    {
                        int packed = AdcDecimalSlow((byte)a, (byte)val, (byte)p);
                        a = packed & 0xFF;
                        p = (packed >> 8) & 0xFF;
                    }
                    break;
                case 0xE9: case 0xEB: case 0xE5: case 0xF5: case 0xED: case 0xFD: case 0xF9: case 0xE1: case 0xF1: // SBC
                    if ((p & FlagD) == 0)
                    {
                        int inv = val ^ 0xFF;
                        int sum = a + inv + (p & FlagC);
                        p = (p & ~(FlagC | FlagV | FlagN | FlagZ))
                            | (sum > 0xFF ? FlagC : 0)
                            | (((~(a ^ inv) & (a ^ sum)) & 0x80) != 0 ? FlagV : 0);
                        a = sum & 0xFF;
                        p |= (a & FlagN) | (((a - 1) >> 8) & FlagZ);
                    }
                    else
                    {
                        int packed = SbcDecimalSlow((byte)a, (byte)val, (byte)p);
                        a = packed & 0xFF;
                        p = (packed >> 8) & 0xFF;
                    }
                    break;
                case 0xC9: case 0xC5: case 0xD5: case 0xCD: case 0xDD: case 0xD9: case 0xC1: case 0xD1: // CMP
                {
                    int diff = a - val;
                    int r = diff & 0xFF;
                    p = (p & ~(FlagC | FlagN | FlagZ)) | (diff >= 0 ? FlagC : 0) | (r & FlagN) | (((r - 1) >> 8) & FlagZ);
                    break;
                }
                case 0xE0: case 0xE4: case 0xEC: // CPX
                {
                    int diff = x - val;
                    int r = diff & 0xFF;
                    p = (p & ~(FlagC | FlagN | FlagZ)) | (diff >= 0 ? FlagC : 0) | (r & FlagN) | (((r - 1) >> 8) & FlagZ);
                    break;
                }
                case 0xC0: case 0xC4: case 0xCC: // CPY
                {
                    int diff = y - val;
                    int r = diff & 0xFF;
                    p = (p & ~(FlagC | FlagN | FlagZ)) | (diff >= 0 ? FlagC : 0) | (r & FlagN) | (((r - 1) >> 8) & FlagZ);
                    break;
                }
                case 0x24: case 0x2C: // BIT
                    p = (p & ~(FlagN | FlagV | FlagZ)) | (val & (FlagN | FlagV)) | ((val & a) == 0 ? FlagZ : 0);
                    break;
                case 0xA7: case 0xB7: case 0xAF: case 0xBF: case 0xA3: case 0xB3: // LAX
                    a = x = val;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                case 0x0B: case 0x2B: // ANC
                    a &= val;
                    p = (p & ~(FlagN | FlagZ | FlagC)) | (a & FlagN) | (((a - 1) >> 8) & FlagZ) | ((a >> 7) & FlagC);
                    break;
                case 0x4B: // ALR
                    a &= val;
                    p = (p & ~(FlagC | FlagN | FlagZ)) | (a & FlagC);
                    a >>= 1;
                    p |= ((a - 1) >> 8) & FlagZ;
                    break;
                case 0xCB: // SBX
                {
                    int diff = (a & x) - val;
                    x = diff & 0xFF;
                    p = (p & ~(FlagC | FlagN | FlagZ)) | (diff >= 0 ? FlagC : 0) | (x & FlagN) | (((x - 1) >> 8) & FlagZ);
                    break;
                }
                // NOPs do nothing with val
            }
            goto EndOfInstruction;

        // =====================================================================
        // Shared Memory Write
        // =====================================================================
        WriteValToAddr:
            {
                lastBus = val;
                int wPage = addr >> 8;
                byte[]? wArr = GetPageArray(writePages, wPage);
                if (wArr is not null)
                {
                    WriteBounded(wArr, GetPageBias(writeBiases, wPage) + addr, (byte)val);
#if NET5_0_OR_GREATER
                    if (_jitAnyCompiled)
                        InvalidateJitPage(wPage);
#endif
                }
                else
                {
                    WriteSpecialSlow(bus, (ushort)addr, (byte)val);
                }
                goto EndOfInstruction;
            }

        // =====================================================================
        // Shared RMW Operations (Zp and Abs)
        // =====================================================================
        ModifyRmwValZp:
            switch (opcode & 0xE1)
            {
                case 0x00: // ASL
                    p = (p & ~FlagC) | ((val >> 7) & FlagC);
                    val = (val << 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                case 0x20: // ROL
                {
                    int c = p & FlagC;
                    p = (p & ~FlagC) | ((val >> 7) & FlagC);
                    val = ((val << 1) | c) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                }
                case 0x40: // LSR
                    p = (p & ~FlagC) | (val & FlagC);
                    val >>= 1;
                    p = (p & ~(FlagN | FlagZ)) | (((val - 1) >> 8) & FlagZ);
                    break;
                case 0x60: // ROR
                {
                    int c = p & FlagC;
                    p = (p & ~FlagC) | (val & FlagC);
                    val = (val >> 1) | (c << 7);
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                }
                case 0xC0: // DEC
                    val = (val - 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                case 0xE0: // INC
                    val = (val + 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                default: // 0xC1 -> DCP
                {
                    val = (val - 1) & 0xFF;
                    int diff = a - val;
                    int r = diff & 0xFF;
                    p = (p & ~(FlagC | FlagN | FlagZ)) | (diff >= 0 ? FlagC : 0) | (r & FlagN) | (((r - 1) >> 8) & FlagZ);
                    break;
                }
            }
            lastBus = val;
            if (zpAddr >= 2)
                WriteBounded(zpRam, zpOff + zpAddr, (byte)val);
            else
                WriteSpecialSlow(bus, (ushort)zpAddr, (byte)val);
            goto EndOfInstruction;

        ModifyRmwValAbs:
            switch (opcode & 0xE1)
            {
                case 0x00: // ASL
                    p = (p & ~FlagC) | ((val >> 7) & FlagC);
                    val = (val << 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                case 0x20: // ROL
                {
                    int c = p & FlagC;
                    p = (p & ~FlagC) | ((val >> 7) & FlagC);
                    val = ((val << 1) | c) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                }
                case 0x40: // LSR
                    p = (p & ~FlagC) | (val & FlagC);
                    val >>= 1;
                    p = (p & ~(FlagN | FlagZ)) | (((val - 1) >> 8) & FlagZ);
                    break;
                case 0x60: // ROR
                {
                    int c = p & FlagC;
                    p = (p & ~FlagC) | (val & FlagC);
                    val = (val >> 1) | (c << 7);
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                }
                case 0xC0: // DEC
                    val = (val - 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                case 0xE0: // INC
                    val = (val + 1) & 0xFF;
                    p = (p & ~(FlagN | FlagZ)) | (val & FlagN) | (((val - 1) >> 8) & FlagZ);
                    break;
                default: // 0xC1 -> DCP
                {
                    val = (val - 1) & 0xFF;
                    int diff = a - val;
                    int r = diff & 0xFF;
                    p = (p & ~(FlagC | FlagN | FlagZ)) | (diff >= 0 ? FlagC : 0) | (r & FlagN) | (((r - 1) >> 8) & FlagZ);
                    break;
                }
            }
            goto WriteValToAddr;

        EndOfInstruction:
            executedFast = true;

            if (_mapOrIoTouched)
            {
                _mapOrIoTouched = false;
                codePage = -1;
                zpOff = bus.ZeroPageOffset;
                if (Nmi && !_nmiLinePrev)
                    _nmiLatched = true;
                _nmiLinePrev = Nmi;
                _irqDet2 = false;
                _irqDet1 = Irq && (p & FlagI) == 0;
                _nmiDet2 = false;
                _nmiDet1 = _nmiLatched;
                executedFast = false;
                if (!Rdy || _burstExitRequested || _nmiLatched || _irqDet1)
                    break;
            }
            continue;

        ExecuteOneViaClockBeforeFetch:
            PC = (ushort)pc;
            A = (byte)a;
            X = (byte)x;
            Y = (byte)y;
            S = (byte)s;
            _p = (byte)p;
            Cycles = cycles;
            _opcode = (byte)opcode;
            bus.LastBusValue = (byte)lastBus;
            if (executedFast)
            {
                _irqDet1 = _irqDet2 = _nmiDet1 = _nmiDet2 = _pollTwoBack = false;
                executedFast = false;
            }

            do
            {
                Clock();
            } while (!_fetch && !Jammed && (!exactBudget || Cycles + StallCycles < targetTotal));

            pc = PC;
            a = A;
            x = X;
            y = Y;
            s = S;
            p = _p;
            cycles = Cycles;
            opcode = _opcode;
            lastBus = bus.LastBusValue;
            codePage = -1;
            zpOff = bus.ZeroPageOffset;

            if (!CanEnterFastBurst())
                return;
        }

        PC = (ushort)pc;
        A = (byte)a;
        X = (byte)x;
        Y = (byte)y;
        S = (byte)s;
        _p = (byte)p;
        Cycles = cycles;
        _opcode = (byte)opcode;
        bus.LastBusValue = (byte)lastBus;
        if (executedFast)
        {
            _irqDet1 = _irqDet2 = _nmiDet1 = _nmiDet2 = _pollTwoBack = false;
        }
    }

    #region Cold & Intrinsic Helpers

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ulong TryFoldBackwardBranchLoop(
        int opcode, int target, int rel, int a, int x, int y, int p, int lastBus,
        int codePage, byte[] codeArr, int codeBias,
        byte[] zpRam, int zpOff, byte[]?[] readPages, int[] readBiases, byte[]?[] writePages, int[] writeBiases,
        long cycles, long cycleLimit, long targetTotal, bool exactBudget)
    {
        int afterBne = target - rel;
        int op0 = ReadBounded(codeArr, codeBias + target);

        if (opcode == 0xD0 && rel == -3)
        {
            // DEX ($CA), DEY ($88), INX ($E8), INY ($C8) + BNE -3
            if (op0 != 0xCA && op0 != 0x88 && op0 != 0xE8 && op0 != 0xC8)
                return 0;
            bool useY = op0 == 0x88 || op0 == 0xC8;
            bool inc = op0 == 0xE8 || op0 == 0xC8;
            int reg = useY ? y : x;
            int remIters = inc ? (reg == 0 ? 256 : (256 - reg)) : (reg == 0 ? 256 : reg);
            long fullCycles = remIters * 5L - 1;
            if (cycles + fullCycles <= cycleLimit + 4)
            {
                _foldCyclesDelta = fullCycles;
                int newX = useY ? x : 0;
                int newY = useY ? 0 : y;
                int newP = (p & ~FlagN) | FlagZ;
                return (1UL << 63) | (uint)afterBne | ((ulong)newX << 16) | ((ulong)newY << 24) | ((ulong)newP << 32) | (0xFDUL << 40) | ((ulong)a << 48);
            }
            int k = (int)((cycleLimit - cycles) / 5) + 1;
            int nextReg = (inc ? (reg + k) : (reg - k)) & 0xFF;
            _foldCyclesDelta = k * 5L;
            int midX = useY ? x : nextReg;
            int midY = useY ? nextReg : y;
            int midP = (p & ~(FlagN | FlagZ)) | (nextReg & FlagN);
            return (1UL << 63) | (uint)target | ((ulong)midX << 16) | ((ulong)midY << 24) | ((ulong)midP << 32) | ((ulong)lastBus << 40) | ((ulong)a << 48);
        }

        if (rel == -4)
        {
            if (op0 == 0xA5 || op0 == 0xA6 || op0 == 0xA4)
            {
                // Pure zero-page RAM wait loop: LDA/LDX/LDY zp + BEQ/BNE -4 (6 cycles/iter)
                int zp = ReadBounded(codeArr, codeBias + target + 1);
                if (zp < 2)
                    return 0;
                int v = ReadBounded(zpRam, zpOff + zp);
                bool stays = opcode == 0xF0 ? (v == 0) : (v != 0);
                if (!stays)
                    return 0;
                long k = (cycleLimit - cycles) / 6 + 1;
                _foldCyclesDelta = k * 6L;
                int newA = op0 == 0xA5 ? v : a;
                int newX = op0 == 0xA6 ? v : x;
                int newY = op0 == 0xA4 ? v : y;
                int newP = (p & ~(FlagN | FlagZ)) | (v & FlagN) | (v == 0 ? FlagZ : 0);
                return (1UL << 63) | (uint)target | ((ulong)newX << 16) | ((ulong)newY << 24) | ((ulong)newP << 32) | ((ulong)lastBus << 40) | ((ulong)newA << 48);
            }

            // DEC zp ($C6 zp) / INC zp ($E6 zp) + BNE -4
            if (opcode != 0xD0 || (op0 != 0xC6 && op0 != 0xE6) || codePage == 0)
                return 0;
            int rmwZp = ReadBounded(codeArr, codeBias + target + 1);
            if (rmwZp < 2)
                return 0;
            bool inc = op0 == 0xE6;
            int cur = ReadBounded(zpRam, zpOff + rmwZp);
            int remIters = inc ? (cur == 0 ? 256 : (256 - cur)) : (cur == 0 ? 256 : cur);
            long fullCycles = remIters * 8L - 1;
            if (cycles + fullCycles <= cycleLimit + 7)
            {
                WriteBounded(zpRam, zpOff + rmwZp, 0);
                _foldCyclesDelta = fullCycles;
                int newP = (p & ~FlagN) | FlagZ;
                return (1UL << 63) | (uint)afterBne | ((ulong)x << 16) | ((ulong)y << 24) | ((ulong)newP << 32) | (0xFCUL << 40) | ((ulong)a << 48);
            }
            int kRmw = (int)((cycleLimit - cycles) / 8) + 1;
            int nextVal = (inc ? (cur + kRmw) : (cur - kRmw)) & 0xFF;
            WriteBounded(zpRam, zpOff + rmwZp, (byte)nextVal);
            _foldCyclesDelta = kRmw * 8L;
            int midP = (p & ~(FlagN | FlagZ)) | (nextVal & FlagN);
            return (1UL << 63) | (uint)target | ((ulong)x << 16) | ((ulong)y << 24) | ((ulong)midP << 32) | ((ulong)lastBus << 40) | ((ulong)a << 48);
        }

        if (rel == -5 && (op0 == 0xAD || op0 == 0xAE || op0 == 0xAC))
        {
            // Pure non-I/O memory wait loop: LDA/LDX/LDY abs + BEQ/BNE -5 (7 cycles/iter)
            int pollAddr = ReadBoundedU16(codeArr, codeBias + target + 1);
            int pollPage = pollAddr >> 8;
            if (pollPage == 0 && pollAddr < 2)
                return 0;
            byte[]? rArr = GetPageArray(readPages, pollPage);
            if (rArr is null)
                return 0;
            int v = ReadBounded(rArr, GetPageBias(readBiases, pollPage) + pollAddr);
            bool stays = opcode == 0xF0 ? (v == 0) : (v != 0);
            if (!stays)
                return 0;
            long k = (cycleLimit - cycles) / 7 + 1;
            _foldCyclesDelta = k * 7L;
            int newA = op0 == 0xAD ? v : a;
            int newX = op0 == 0xAE ? v : x;
            int newY = op0 == 0xAC ? v : y;
            int newP = (p & ~(FlagN | FlagZ)) | (v & FlagN) | (v == 0 ? FlagZ : 0);
            return (1UL << 63) | (uint)target | ((ulong)newX << 16) | ((ulong)newY << 24) | ((ulong)newP << 32) | ((ulong)lastBus << 40) | ((ulong)newA << 48);
        }

        if (opcode == 0xD0 && rel == -6 && op0 == 0x9D)
        {
            // STA $xx00,X ($9D 00 hi) + INX/DEX ($E8/$CA) + BNE -6 ($D0 $FA)
            int baseAddr = ReadBoundedU16(codeArr, codeBias + target + 1);
            int nextOp = ReadBounded(codeArr, codeBias + target + 3);
            if ((baseAddr & 0xFF) != 0 || (nextOp != 0xE8 && !(nextOp == 0xCA && x > 0)))
                return 0;
            int tPage = baseAddr >> 8;
            byte[]? wArr = GetPageArray(writePages, tPage);
            if (tPage == codePage || wArr is null || GetPageArray(readPages, tPage) is null)
                return 0;

            int remIters = nextOp == 0xE8 ? (256 - x) : x;
            long fullCycles = remIters * 10L - 1;
            long maxAllowed = exactBudget ? (targetTotal - cycles) : (cycleLimit - cycles + 10);
            int wBase = GetPageBias(writeBiases, tPage) + baseAddr;
            if (fullCycles <= maxAllowed)
            {
                int fillStart = nextOp == 0xE8 ? x : 1;
                wArr.AsSpan(wBase + fillStart, remIters).Fill((byte)a);
#if NET5_0_OR_GREATER
                if (_jitAnyCompiled) InvalidateJitPage(tPage);
#endif
                _foldCyclesDelta = fullCycles;
                int newP = (p & ~FlagN) | FlagZ;
                return (1UL << 63) | (uint)afterBne | ((ulong)y << 24) | ((ulong)newP << 32) | (0xFAUL << 40) | ((ulong)a << 48);
            }
            if (maxAllowed >= 10)
            {
                int k = (int)Math.Min(remIters - 1, maxAllowed / 10);
                int fillStart = nextOp == 0xE8 ? x : (x - k + 1);
                wArr.AsSpan(wBase + fillStart, k).Fill((byte)a);
#if NET5_0_OR_GREATER
                if (_jitAnyCompiled) InvalidateJitPage(tPage);
#endif
                int nextX = (nextOp == 0xE8 ? (x + k) : (x - k)) & 0xFF;
                _foldCyclesDelta = k * 10L;
                int midP = (p & ~(FlagN | FlagZ)) | (nextX & FlagN);
                return (1UL << 63) | (uint)target | ((ulong)nextX << 16) | ((ulong)y << 24) | ((ulong)midP << 32) | ((ulong)lastBus << 40) | ((ulong)a << 48);
            }
            return 0;
        }

        if (opcode == 0xF0 && rel == -9 && op0 == 0xA5 && codePage != 0)
        {
            // KERNAL keyboard idle loop ($E5CD): LDA zp1; STA zp2; STA abs; BEQ -9 (13 cycles/iter)
            if (ReadBounded(codeArr, codeBias + target + 2) != 0x85 || ReadBounded(codeArr, codeBias + target + 4) != 0x8D)
                return 0;
            int zp1 = ReadBounded(codeArr, codeBias + target + 1);
            int zp2 = ReadBounded(codeArr, codeBias + target + 3);
            int stAddr = ReadBoundedU16(codeArr, codeBias + target + 5);
            int stPage = stAddr >> 8;
            if (zp1 < 2 || zp2 < 2 || (stPage == 0 && stAddr < 2) || stPage == codePage)
                return 0;
            byte[]? wArr = GetPageArray(writePages, stPage);
            if (wArr is null || GetPageArray(readPages, stPage) is null || ReadBounded(zpRam, zpOff + zp1) != 0)
                return 0;
            long avail = exactBudget ? (targetTotal - cycles) : (cycleLimit - cycles + 13);
            if (avail < 13)
                return 0;
            long k = avail / 13;
            WriteBounded(zpRam, zpOff + zp2, 0);
            WriteBounded(wArr, GetPageBias(writeBiases, stPage) + stAddr, 0);
            _foldCyclesDelta = k * 13L;
            int newP = (p & ~FlagN) | FlagZ;
            return (1UL << 63) | (uint)target | ((ulong)x << 16) | ((ulong)y << 24) | ((ulong)newP << 32) | ((ulong)lastBus << 40);
        }

        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[]? GetPageArray(byte[]?[] pages, int page)
    {
#if NET5_0_OR_GREATER
        return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(pages), (nuint)(uint)page);
#else
        return pages[page];
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetPageBias(int[] biases, int page)
    {
#if NET5_0_OR_GREATER
        return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(biases), (nuint)(uint)page);
#else
        return biases[page];
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ReadBounded(byte[] arr, int index)
    {
#if NET5_0_OR_GREATER
        return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(arr), (nuint)(uint)index);
#else
        return arr[index];
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteBounded(byte[] arr, int index, byte value)
    {
#if NET5_0_OR_GREATER
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(arr), (nuint)(uint)index) = value;
#else
        arr[index] = value;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ReadBoundedU16(byte[] arr, int index)
    {
#if NET5_0_OR_GREATER
        ushort v = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(arr), (nuint)(uint)index));
        return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
#else
        return (ushort)(arr[index] | (arr[index + 1] << 8));
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ushort FetchU16CrossPageSlow(ushort pc, byte[]?[] readPages, int[] readBiases, IPagedBus bus, byte currentLastBus)
    {
        byte lo = ReadMemOutline(pc, readPages, readBiases, bus, currentLastBus);
        byte hi = ReadMemOutline((ushort)(pc + 1), readPages, readBiases, bus, lo);
        return (ushort)(lo | (hi << 8));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte ReadMemOutline(ushort addr, byte[]?[] readPages, int[] readBiases, IPagedBus bus, byte currentLastBus)
    {
        int page = addr >> 8;
        byte[]? arr = GetPageArray(readPages, page);
        if (arr is not null)
            return ReadBounded(arr, GetPageBias(readBiases, page) + addr);
        return ReadSpecialSlow(bus, addr, currentLastBus);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte ReadSpecialSlow(IPagedBus bus, ushort addr, byte currentLastBus)
    {
        _mapOrIoTouched = true;
        bus.LastBusValue = currentLastBus;
        return bus.ReadSpecial(addr);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteSpecialSlow(IPagedBus bus, ushort addr, byte value)
    {
#if NET5_0_OR_GREATER
        if (_jitAnyCompiled)
            InvalidateJitPage(addr >> 8);
#endif
        _mapOrIoTouched = true;
        bus.WriteSpecial(addr, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ushort ReadZpPtrSlow(byte ptr, byte[] zpRam, int zpOff, IPagedBus bus, byte currentLastBus)
    {
        byte lo = ptr >= 2 ? ReadBounded(zpRam, zpOff + ptr) : ReadSpecialSlow(bus, ptr, currentLastBus);
        byte next = (byte)(ptr + 1);
        byte hi = next >= 2 ? ReadBounded(zpRam, zpOff + next) : ReadSpecialSlow(bus, next, lo);
        return (ushort)(lo | (hi << 8));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AdcDecimalSlow(byte a, byte v, byte p)
    {
        int c = p & FlagC;
        int tmp = (a & 0x0F) + (v & 0x0F) + c;
        if (tmp > 0x9) tmp += 0x6;
        if (tmp <= 0x0F)
            tmp = (tmp & 0x0F) + (a & 0xF0) + (v & 0xF0);
        else
            tmp = (tmp & 0x0F) + (a & 0xF0) + (v & 0xF0) + 0x10;
        int binary = (a + v + c) & 0xFF;
        p = (byte)(p & ~(FlagN | FlagV | FlagZ | FlagC));
        if (binary == 0) p |= FlagZ;
        if ((tmp & 0x80) != 0) p |= FlagN;
        if (((a ^ tmp) & 0x80) != 0 && ((a ^ v) & 0x80) == 0) p |= FlagV;
        if ((tmp & 0x1F0) > 0x90) tmp += 0x60;
        if ((tmp & 0xFF0) > 0xF0) p |= FlagC;
        return (byte)tmp | (p << 8);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SbcDecimalSlow(byte a, byte v, byte p)
    {
        int borrow = (p & FlagC) != 0 ? 0 : 1;
        int bin = a - v - borrow;
        int tmp = (a & 0x0F) - (v & 0x0F) - borrow;
        if ((tmp & 0x10) != 0)
            tmp = ((tmp - 6) & 0x0F) | ((a & 0xF0) - (v & 0xF0) - 0x10);
        else
            tmp = (tmp & 0x0F) | ((a & 0xF0) - (v & 0xF0));
        if ((tmp & 0x100) != 0) tmp -= 0x60;
        p = (byte)(p & ~(FlagN | FlagV | FlagZ | FlagC));
        if ((bin & 0x100) == 0) p |= FlagC;
        if (((a ^ bin) & 0x80) != 0 && ((a ^ v) & 0x80) != 0) p |= FlagV;
        p = (byte)((p & ~(FlagN | FlagZ)) | (bin & FlagN) | (((bin & 0xFF) == 0) ? FlagZ : 0));
        return (byte)tmp | (p << 8);
    }

    #endregion
}
