#if NET5_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tedd.Commodore.Emulator.Bus;

namespace Tedd.Commodore.Emulator.Cpu;

public sealed partial class Cpu6502
{
    private const int JitHotThreshold = 32;
    private const int JitMaxRegionInstructions = 128;
    private const int JitSmcPageBlacklistThreshold = 2;

    private static readonly bool JitSupported = RuntimeFeature.IsDynamicCodeCompiled;

    private static readonly MethodInfo MiGetArrayDataRefByte =
        typeof(MemoryMarshal).GetMethod(
            nameof(MemoryMarshal.GetArrayDataReference),
            genericParameterCount: 1,
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: new[] { Type.MakeGenericMethodParameter(0).MakeArrayType() },
            modifiers: null)!
            .MakeGenericMethod(typeof(byte));

    private static readonly FieldInfo FiPc = typeof(JitState).GetField(nameof(JitState.Pc))!;
    private static readonly FieldInfo FiA = typeof(JitState).GetField(nameof(JitState.A))!;
    private static readonly FieldInfo FiX = typeof(JitState).GetField(nameof(JitState.X))!;
    private static readonly FieldInfo FiY = typeof(JitState).GetField(nameof(JitState.Y))!;
    private static readonly FieldInfo FiS = typeof(JitState).GetField(nameof(JitState.S))!;
    private static readonly FieldInfo FiP = typeof(JitState).GetField(nameof(JitState.P))!;
    private static readonly FieldInfo FiCycles = typeof(JitState).GetField(nameof(JitState.Cycles))!;
    private static readonly FieldInfo FiCycleLimit = typeof(JitState).GetField(nameof(JitState.CycleLimit))!;
    private static readonly FieldInfo FiZpRam = typeof(JitState).GetField(nameof(JitState.ZpRam))!;
    private static readonly FieldInfo FiZpOff = typeof(JitState).GetField(nameof(JitState.ZpOff))!;
    private static readonly FieldInfo FiReadPages = typeof(JitState).GetField(nameof(JitState.ReadPages))!;
    private static readonly FieldInfo FiReadBiases = typeof(JitState).GetField(nameof(JitState.ReadBiases))!;
    private static readonly FieldInfo FiWritePages = typeof(JitState).GetField(nameof(JitState.WritePages))!;
    private static readonly FieldInfo FiWriteBiases = typeof(JitState).GetField(nameof(JitState.WriteBiases))!;
    private static readonly FieldInfo FiPageHasCode = typeof(JitState).GetField(nameof(JitState.PageHasCode))!;
    private static readonly FieldInfo FiSmcPage = typeof(JitState).GetField(nameof(JitState.SmcPage))!;

    private delegate void JitBlockDelegate(ref JitState state);

    private struct JitState
    {
        public int Pc;
        public int A;
        public int X;
        public int Y;
        public int S;
        public int P;
        public int LastBus;
        public long Cycles;
        public long CycleLimit;
        public byte[] ZpRam;
        public int ZpOff;
        public byte[]?[] ReadPages;
        public int[] ReadBiases;
        public byte[]?[] WritePages;
        public int[] WriteBiases;
        public byte[] PageHasCode;
        public int SmcPage;
    }

    private sealed class CompiledBlock
    {
        public readonly ushort StartPc;
        public readonly ushort MinAddr;
        public readonly byte[] Snapshot;
        public readonly int Page0;
        public readonly int Page1; // -1 if single page
        public readonly int MaxPathCycles;
        public readonly JitBlockDelegate Execute;
        public int ValidGlobalEpoch;
        public int ValidPage0Epoch;
        public int ValidPage1Epoch;

        public CompiledBlock(
            ushort startPc, ushort minAddr, byte[] snapshot,
            int page0, int page1, int maxPathCycles, JitBlockDelegate execute,
            int globalEpoch, int page0Epoch, int page1Epoch)
        {
            StartPc = startPc;
            MinAddr = minAddr;
            Snapshot = snapshot;
            Page0 = page0;
            Page1 = page1;
            MaxPathCycles = maxPathCycles;
            Execute = execute;
            ValidGlobalEpoch = globalEpoch;
            ValidPage0Epoch = page0Epoch;
            ValidPage1Epoch = page1Epoch;
        }
    }

    // Per-CPU JIT state (lazily initialized on first fast burst)
    private CompiledBlock?[]?[]? _jitPages;
    private byte[]?[]? _jitHotness;
    private byte[]? _jitPageHasCode;
    private int[]? _jitPageEpoch;
    private byte[]? _jitPageSmcCount;
    private int _jitGlobalEpoch = 1;
    private int _jitMapVersion = -1;
    private bool _jitAnyCompiled;

    private void EnsureJitInitialized()
    {
        if (_jitPages is not null)
            return;
        _jitPages = new CompiledBlock?[256][];
        _jitHotness = new byte[256][];
        _jitPageHasCode = new byte[256];
        _jitPageEpoch = new int[256];
        _jitPageSmcCount = new byte[256];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateAllJit()
    {
        if (!_jitAnyCompiled)
            return;
        _jitGlobalEpoch++;
        Array.Clear(_jitPageHasCode!, 0, 256);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateJitPage(int page)
    {
        if (!_jitAnyCompiled)
            return;
        byte[] hasCode = _jitPageHasCode!;
        if (Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(hasCode), (nuint)page) != 0)
        {
            Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(hasCode), (nuint)page) = 0;
            Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_jitPageEpoch!), (nuint)page)++;
            ref byte smc = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_jitPageSmcCount!), (nuint)page);
            if (smc < 255)
                smc++;
        }
    }

    /// <summary>
    /// Ultra-fast O(1) lookup for an already-valid compiled block at <paramref name="pc"/>.
    /// Used inside the direct-threaded JIT chaining loop to avoid helper calls and struct packing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private CompiledBlock? TryLookupValidJitBlockFast(int pc)
    {
        CompiledBlock?[]?[]? pages = _jitPages;
        if (pages is null || pc < 0x0200)
            return null;
        CompiledBlock?[]? pageBlocks = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(pages), (nuint)(pc >> 8));
        if (pageBlocks is null)
            return null;
        CompiledBlock? block = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(pageBlocks), (nuint)(pc & 0xFF));
        if (block is null || block.ValidGlobalEpoch != _jitGlobalEpoch)
            return null;
        int[] pageEpochs = _jitPageEpoch!;
        if (block.ValidPage0Epoch != Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(pageEpochs), (nuint)block.Page0))
            return null;
        if (block.Page1 >= 0 && block.ValidPage1Epoch != Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(pageEpochs), (nuint)block.Page1))
            return null;
        return block;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private CompiledBlock? TryGetOrCompileJitBlock(
        int pc,
        byte[]?[] readPages,
        int[] readBiases,
        int mapVersion,
        bool allowCompile)
    {
        if (!JitSupported || pc < 0x0200)
            return null;

        EnsureJitInitialized();

        if (_jitMapVersion != mapVersion)
        {
            _jitMapVersion = mapVersion;
            InvalidateAllJit();
        }

        int page = pc >> 8;
        int offset = pc & 0xFF;

        // If this page is known to be self-modifying code, never recompile or run stale blocks on it
        if (_jitPageSmcCount![page] >= JitSmcPageBlacklistThreshold)
            return null;

        CompiledBlock?[]? pageBlocks = _jitPages![page];
        CompiledBlock? block = pageBlocks is not null ? pageBlocks[offset] : null;
        if (block is not null)
        {
            if (block.ValidGlobalEpoch == _jitGlobalEpoch
                && block.ValidPage0Epoch == _jitPageEpoch![block.Page0]
                && (block.Page1 < 0 || block.ValidPage1Epoch == _jitPageEpoch[block.Page1]))
            {
                return block;
            }

            // Re-verify snapshot bytes against current memory (avoids recompiling across Reset()!)
            if ((block.Page1 < 0 || _jitPageSmcCount[block.Page1] < JitSmcPageBlacklistThreshold)
                && VerifySnapshot(block, readPages, readBiases))
            {
                block.ValidGlobalEpoch = _jitGlobalEpoch;
                block.ValidPage0Epoch = _jitPageEpoch![block.Page0];
                _jitPageHasCode![block.Page0] = 1;
                if (block.Page1 >= 0)
                {
                    block.ValidPage1Epoch = _jitPageEpoch[block.Page1];
                    _jitPageHasCode[block.Page1] = 1;
                }
                return block;
            }

            // Bytes changed (SMC or new program): drop old block
            pageBlocks![offset] = null;
            if (!allowCompile)
                return null;
        }

        if (!allowCompile)
            return null;

        // Increment hotness counter for this PC
        byte[]? hotPage = _jitHotness![page];
        if (hotPage is null)
        {
            hotPage = new byte[256];
            _jitHotness[page] = hotPage;
        }

        byte count = hotPage[offset];
        if (count < JitHotThreshold)
        {
            hotPage[offset] = (byte)(count + 1);
            return null;
        }

        // Compile a new region starting at pc
        CompiledBlock? compiled = CompileRegion((ushort)pc, readPages, readBiases);
        if (compiled is null)
        {
            hotPage[offset] = 0;
            return null;
        }

        pageBlocks ??= (_jitPages[page] = new CompiledBlock?[256]);
        pageBlocks[offset] = compiled;
        _jitPageHasCode![compiled.Page0] = 1;
        if (compiled.Page1 >= 0)
            _jitPageHasCode[compiled.Page1] = 1;
        _jitAnyCompiled = true;
        return compiled;
    }

    private static bool VerifySnapshot(CompiledBlock block, byte[]?[] readPages, int[] readBiases)
    {
        byte[]? p0 = readPages[block.Page0];
        if (p0 is null)
            return false;
        int b0 = readBiases[block.Page0];
        byte[]? p1 = block.Page1 >= 0 ? readPages[block.Page1] : null;
        if (block.Page1 >= 0 && p1 is null)
            return false;
        int b1 = block.Page1 >= 0 ? readBiases[block.Page1] : 0;

        byte[] snap = block.Snapshot;
        int minAddr = block.MinAddr;
        for (int i = 0; i < snap.Length; i++)
        {
            int addr = minAddr + i;
            byte cur = (addr >> 8) == block.Page0
                ? p0[b0 + addr]
                : p1![b1 + addr];
            if (cur != snap[i])
                return false;
        }
        return true;
    }

    private readonly struct DecodedInsn
    {
        public readonly ushort Pc;
        public readonly byte Op;
        public readonly byte Len;
        public readonly byte BaseCycles;
        public readonly ushort Operand;
        public readonly byte WritesFlags;
        public readonly byte ReadsFlags;
        public readonly bool CanBail;
        public readonly bool IsBranch;
        public readonly bool IsJump;
        public readonly bool EndsBlock;
        public readonly ushort BranchTarget;

        public DecodedInsn(
            ushort pc, byte op, byte len, byte baseCycles, ushort operand,
            byte writesFlags, byte readsFlags, bool canBail,
            bool isBranch, bool isJump, bool endsBlock, ushort branchTarget)
        {
            Pc = pc;
            Op = op;
            Len = len;
            BaseCycles = baseCycles;
            Operand = operand;
            WritesFlags = writesFlags;
            ReadsFlags = readsFlags;
            CanBail = canBail;
            IsBranch = isBranch;
            IsJump = isJump;
            EndsBlock = endsBlock;
            BranchTarget = branchTarget;
        }
    }

    private static bool TryReadCodeByte(int addr, int page0, byte[] p0Arr, int p0Bias, int page1, byte[]? p1Arr, int p1Bias, out byte value)
    {
        int pg = addr >> 8;
        if (pg == page0)
        {
            value = p0Arr[p0Bias + addr];
            return true;
        }
        if (pg == page1 && p1Arr is not null)
        {
            value = p1Arr[p1Bias + addr];
            return true;
        }
        value = 0;
        return false;
    }

    private CompiledBlock? CompileRegion(ushort startPc, byte[]?[] readPages, int[] readBiases)
    {
        int page0 = startPc >> 8;
        byte[]? p0Arr = readPages[page0];
        if (p0Arr is null || page0 < 2 || _jitPageSmcCount![page0] >= JitSmcPageBlacklistThreshold)
            return null;
        int p0Bias = readBiases[page0];

        int page1 = (page0 < 255 && readPages[page0 + 1] is not null && _jitPageSmcCount[page0 + 1] < JitSmcPageBlacklistThreshold)
            ? (page0 + 1)
            : -1;
        byte[]? p1Arr = page1 >= 0 ? readPages[page1] : null;
        int p1Bias = page1 >= 0 ? readBiases[page1] : 0;

        int regionMinBound = page0 << 8;
        int regionMaxBound = page1 >= 0 ? (((page1 + 1) << 8) - 1) : (((page0 + 1) << 8) - 1);

        // Pass 1: CFG discovery via BFS worklist (including in-region JSR targets & return points)
        var insns = new Dictionary<ushort, DecodedInsn>(64);
        var queue = new Queue<ushort>();
        var branchTargets = new HashSet<ushort> { startPc };
        var jsrReturnPcs = new List<ushort>(4);
        queue.Enqueue(startPc);

        int minAddr = startPc;
        int maxAddr = startPc;
        bool usesStack = false;

        while (queue.Count > 0 && insns.Count < JitMaxRegionInstructions)
        {
            ushort pc = queue.Dequeue();
            while (insns.Count < JitMaxRegionInstructions)
            {
                if (insns.ContainsKey(pc))
                    break;
                if (pc < regionMinBound || pc > regionMaxBound)
                    break;
                if (!TryReadCodeByte(pc, page0, p0Arr, p0Bias, page1, p1Arr, p1Bias, out byte op))
                    break;

                if (!TryDecodeInstruction(pc, op, page0, p0Arr, p0Bias, page1, p1Arr, p1Bias, out DecodedInsn insn, out bool isStackOp))
                    break;

                int endByte = pc + insn.Len - 1;
                if (endByte > regionMaxBound)
                    break;

                insns[pc] = insn;
                if (pc < minAddr) minAddr = pc;
                if (endByte > maxAddr) maxAddr = endByte;
                if (isStackOp) usesStack = true;

                if (insn.IsBranch)
                {
                    ushort target = insn.BranchTarget;
                    if (target >= regionMinBound && target <= regionMaxBound)
                    {
                        branchTargets.Add(target);
                        if (!insns.ContainsKey(target))
                            queue.Enqueue(target);
                    }
                    ushort fallthrough = (ushort)(pc + insn.Len);
                    branchTargets.Add(fallthrough);
                    pc = fallthrough;
                }
                else if (insn.IsJump)
                {
                    ushort target = insn.BranchTarget;
                    if (target >= regionMinBound && target <= regionMaxBound)
                    {
                        branchTargets.Add(target);
                        if (!insns.ContainsKey(target))
                            queue.Enqueue(target);
                    }
                    break;
                }
                else if (insn.Op == 0x20) // JSR abs: follow both callee (if in region) and return fallthrough!
                {
                    ushort target = insn.BranchTarget;
                    ushort retPc = (ushort)(pc + 3);
                    if (target >= regionMinBound && target <= regionMaxBound)
                    {
                        branchTargets.Add(target);
                        if (!insns.ContainsKey(target))
                            queue.Enqueue(target);
                    }
                    if (retPc >= regionMinBound && retPc <= regionMaxBound)
                    {
                        branchTargets.Add(retPc);
                        if (jsrReturnPcs.Count < 4 && !jsrReturnPcs.Contains(retPc))
                            jsrReturnPcs.Add(retPc);
                        if (!insns.ContainsKey(retPc))
                            queue.Enqueue(retPc);
                    }
                    break;
                }
                else if (insn.EndsBlock)
                {
                    break;
                }
                else
                {
                    pc = (ushort)(pc + insn.Len);
                }
            }
        }

        if (insns.Count == 0 || !insns.ContainsKey(startPc))
            return null;

        var sortedPcs = new ushort[insns.Count];
        insns.Keys.CopyTo(sortedPcs, 0);
        Array.Sort(sortedPcs);

        // Pass 2: CFG-level fixed-point backward dead-flag liveness analysis
        const byte AllFlags = FlagN | FlagZ | FlagC | FlagV;
        var liveIn = new Dictionary<ushort, byte>(insns.Count);
        var liveOut = new Dictionary<ushort, byte>(insns.Count);
        foreach (ushort pc in sortedPcs)
        {
            liveIn[pc] = 0;
            liveOut[pc] = 0;
        }

        bool changed = true;
        int iter = 0;
        while (changed && iter++ < 16)
        {
            changed = false;
            for (int i = sortedPcs.Length - 1; i >= 0; i--)
            {
                ushort pc = sortedPcs[i];
                DecodedInsn insn = insns[pc];
                ushort nextPc = (ushort)(pc + insn.Len);

                byte outFlags = 0;
                if (insn.IsBranch)
                {
                    outFlags |= liveIn.TryGetValue(insn.BranchTarget, out byte tIn) ? tIn : AllFlags;
                    outFlags |= liveIn.TryGetValue(nextPc, out byte fIn) ? fIn : AllFlags;
                }
                else if (insn.IsJump)
                {
                    outFlags = liveIn.TryGetValue(insn.BranchTarget, out byte tIn) ? tIn : AllFlags;
                }
                else if (insn.EndsBlock)
                {
                    outFlags = AllFlags;
                }
                else
                {
                    outFlags = liveIn.TryGetValue(nextPc, out byte nIn) ? nIn : AllFlags;
                }

                byte inFlags = insn.CanBail
                    ? AllFlags
                    : (byte)((outFlags & ~insn.WritesFlags) | insn.ReadsFlags);

                if (outFlags != liveOut[pc] || inFlags != liveIn[pc])
                {
                    liveOut[pc] = outFlags;
                    liveIn[pc] = inFlags;
                    changed = true;
                }
            }
        }

        var neededFlags = new Dictionary<ushort, byte>(insns.Count);
        foreach (ushort pc in sortedPcs)
            neededFlags[pc] = (byte)(liveOut[pc] & insns[pc].WritesFlags);

        // Snapshot exact code bytes for SMC/Reset verification
        int snapLen = maxAddr - minAddr + 1;
        var snapshot = new byte[snapLen];
        for (int i = 0; i < snapLen; i++)
        {
            int addr = minAddr + i;
            TryReadCodeByte(addr, page0, p0Arr, p0Bias, page1, p1Arr, p1Bias, out snapshot[i]);
        }

        int actualPage0 = minAddr >> 8;
        int actualPage1 = (maxAddr >> 8) != actualPage0 ? (maxAddr >> 8) : -1;

        int maxPathCycles = 0;
        foreach (var insn in insns.Values)
            maxPathCycles += insn.BaseCycles + (insn.IsBranch ? 2 : 1);

        // Pass 3: Emit DynamicMethod IL with hoisted block cycles, fused loop tails, and in-region JSR/RTS
        JitBlockDelegate del = EmitRegionMethod(startPc, insns, sortedPcs, branchTargets, jsrReturnPcs, neededFlags, liveIn, usesStack);

        return new CompiledBlock(
            startPc,
            (ushort)minAddr,
            snapshot,
            actualPage0,
            actualPage1,
            maxPathCycles,
            del,
            _jitGlobalEpoch,
            _jitPageEpoch![actualPage0],
            actualPage1 >= 0 ? _jitPageEpoch[actualPage1] : 0);
    }

    private static bool TryDecodeInstruction(
        ushort pc, byte op,
        int page0, byte[] p0Arr, int p0Bias, int page1, byte[]? p1Arr, int p1Bias,
        out DecodedInsn insn, out bool isStackOp)
    {
        insn = default;
        isStackOp = false;

        byte b1 = 0, b2 = 0;
        byte len;
        byte baseCycles;
        byte writes = 0, reads = 0;
        bool canBail = false;
        bool isBranch = false;
        bool isJump = false;
        bool endsBlock = false;

        const byte NZ = FlagN | FlagZ;
        const byte NZC = FlagN | FlagZ | FlagC;
        const byte NZCV = FlagN | FlagZ | FlagC | FlagV;

        switch (op)
        {
            // Immediate loads / ALU
            case 0xA9: case 0xA2: case 0xA0:
            case 0x09: case 0x29: case 0x49:
                len = 2; baseCycles = 2; writes = NZ; break;
            case 0xC9: case 0xE0: case 0xC0:
                len = 2; baseCycles = 2; writes = NZC; break;
            case 0x69: case 0xE9:
                len = 2; baseCycles = 2; writes = NZCV; reads = FlagC | FlagD; canBail = true; break;

            // Zero-page loads / ALU / BIT
            case 0xA5: case 0xA6: case 0xA4:
            case 0x05: case 0x25: case 0x45:
                len = 2; baseCycles = 3; writes = NZ; break;
            case 0xC5: case 0xE4: case 0xC4:
                len = 2; baseCycles = 3; writes = NZC; break;
            case 0x65: case 0xE5:
                len = 2; baseCycles = 3; writes = NZCV; reads = FlagC | FlagD; canBail = true; break;
            case 0x24:
                len = 2; baseCycles = 3; writes = FlagN | FlagV | FlagZ; break;

            // Zero-page stores
            case 0x85: case 0x86: case 0x84:
                len = 2; baseCycles = 3; break;

            // Zero-page RMW
            case 0xE6: case 0xC6:
                len = 2; baseCycles = 5; writes = NZ; break;
            case 0x06: case 0x46:
                len = 2; baseCycles = 5; writes = NZC; break;
            case 0x26: case 0x66:
                len = 2; baseCycles = 5; writes = NZC; reads = FlagC; break;

            // Zero-page,X / Zero-page,Y loads / ALU
            case 0xB5: case 0xB4: case 0xB6:
            case 0x15: case 0x35: case 0x55:
                len = 2; baseCycles = 4; writes = NZ; canBail = true; break;
            case 0xD5:
                len = 2; baseCycles = 4; writes = NZC; canBail = true; break;
            case 0x75: case 0xF5:
                len = 2; baseCycles = 4; writes = NZCV; reads = FlagC | FlagD; canBail = true; break;

            // Zero-page,X / Zero-page,Y stores
            case 0x95: case 0x94: case 0x96:
                len = 2; baseCycles = 4; canBail = true; break;

            // Zero-page,X RMW
            case 0xF6: case 0xD6:
                len = 2; baseCycles = 6; writes = NZ; canBail = true; break;
            case 0x16: case 0x56:
                len = 2; baseCycles = 6; writes = NZC; canBail = true; break;
            case 0x36: case 0x76:
                len = 2; baseCycles = 6; writes = NZC; reads = FlagC; canBail = true; break;

            // Absolute loads / ALU / BIT
            case 0xAD: case 0xAE: case 0xAC:
            case 0x0D: case 0x2D: case 0x4D:
                len = 3; baseCycles = 4; writes = NZ; canBail = true; break;
            case 0xCD: case 0xEC: case 0xCC:
                len = 3; baseCycles = 4; writes = NZC; canBail = true; break;
            case 0x6D: case 0xED:
                len = 3; baseCycles = 4; writes = NZCV; reads = FlagC | FlagD; canBail = true; break;
            case 0x2C:
                len = 3; baseCycles = 4; writes = FlagN | FlagV | FlagZ; canBail = true; break;

            // Absolute stores
            case 0x8D: case 0x8E: case 0x8C:
                len = 3; baseCycles = 4; canBail = true; break;

            // Absolute RMW
            case 0xEE: case 0xCE:
                len = 3; baseCycles = 6; writes = NZ; canBail = true; break;
            case 0x0E: case 0x4E:
                len = 3; baseCycles = 6; writes = NZC; canBail = true; break;
            case 0x2E: case 0x6E:
                len = 3; baseCycles = 6; writes = NZC; reads = FlagC; canBail = true; break;

            // Absolute,X / Absolute,Y loads / ALU
            case 0xBD: case 0xBC: case 0xB9: case 0xBE:
            case 0x1D: case 0x3D: case 0x5D:
            case 0x19: case 0x39: case 0x59:
                len = 3; baseCycles = 4; writes = NZ; canBail = true; break;
            case 0xDD: case 0xD9:
                len = 3; baseCycles = 4; writes = NZC; canBail = true; break;
            case 0x7D: case 0xFD: case 0x79: case 0xF9:
                len = 3; baseCycles = 4; writes = NZCV; reads = FlagC | FlagD; canBail = true; break;

            // Absolute,X / Absolute,Y stores
            case 0x9D: case 0x99:
                len = 3; baseCycles = 5; canBail = true; break;

            // Absolute,X RMW
            case 0xFE: case 0xDE:
                len = 3; baseCycles = 7; writes = NZ; canBail = true; break;
            case 0x1E: case 0x5E:
                len = 3; baseCycles = 7; writes = NZC; canBail = true; break;
            case 0x3E: case 0x7E:
                len = 3; baseCycles = 7; writes = NZC; reads = FlagC; canBail = true; break;

            // (zp),Y loads / ALU / stores
            case 0xB1: case 0x11: case 0x31: case 0x51:
                len = 2; baseCycles = 5; writes = NZ; canBail = true; break;
            case 0xD1:
                len = 2; baseCycles = 5; writes = NZC; canBail = true; break;
            case 0x71: case 0xF1:
                len = 2; baseCycles = 5; writes = NZCV; reads = FlagC | FlagD; canBail = true; break;
            case 0x91:
                len = 2; baseCycles = 6; canBail = true; break;

            // Accumulator shifts / rotates
            case 0x0A: case 0x4A:
                len = 1; baseCycles = 2; writes = NZC; break;
            case 0x2A: case 0x6A:
                len = 1; baseCycles = 2; writes = NZC; reads = FlagC; break;

            // Register inc/dec/transfers
            case 0xE8: case 0xCA: case 0xC8: case 0x88:
            case 0xAA: case 0x8A: case 0xA8: case 0x98: case 0xBA:
                len = 1; baseCycles = 2; writes = NZ; break;
            case 0x9A:
                len = 1; baseCycles = 2; break;

            // Flags
            case 0x18: case 0x38:
                len = 1; baseCycles = 2; writes = FlagC; break;
            case 0x78:
                len = 1; baseCycles = 2; break;
            case 0xB8:
                len = 1; baseCycles = 2; writes = FlagV; break;
            case 0xD8: case 0xF8:
                len = 1; baseCycles = 2; break;
            case 0xEA:
                len = 1; baseCycles = 2; break;

            // Stack
            case 0x48:
                len = 1; baseCycles = 3; isStackOp = true; canBail = true; break;
            case 0x08:
                len = 1; baseCycles = 3; reads = FlagN | FlagZ | FlagC | FlagV; isStackOp = true; canBail = true; break;
            case 0x68:
                len = 1; baseCycles = 4; writes = NZ; isStackOp = true; canBail = true; break;

            // Branches
            case 0x10: case 0x30:
                len = 2; baseCycles = 2; reads = FlagN; isBranch = true; break;
            case 0x50: case 0x70:
                len = 2; baseCycles = 2; reads = FlagV; isBranch = true; break;
            case 0x90: case 0xB0:
                len = 2; baseCycles = 2; reads = FlagC; isBranch = true; break;
            case 0xD0: case 0xF0:
                len = 2; baseCycles = 2; reads = FlagZ; isBranch = true; break;

            // Control flow
            case 0x4C:
                len = 3; baseCycles = 3; isJump = true; break;
            case 0x20:
                len = 3; baseCycles = 6; endsBlock = true; isStackOp = true; canBail = true; break;
            case 0x60:
                len = 1; baseCycles = 6; endsBlock = true; isStackOp = true; canBail = true; break;

            default:
                return false;
        }

        if (len >= 2 && !TryReadCodeByte(pc + 1, page0, p0Arr, p0Bias, page1, p1Arr, p1Bias, out b1))
            return false;
        if (len == 3 && !TryReadCodeByte(pc + 2, page0, p0Arr, p0Bias, page1, p1Arr, p1Bias, out b2))
            return false;

        if (len == 2 && !isBranch && op != 0xA9 && op != 0xA2 && op != 0xA0 && op != 0x09 && op != 0x29 && op != 0x49
            && op != 0x69 && op != 0xE9 && op != 0xC9 && op != 0xE0 && op != 0xC0)
        {
            if (b1 < 2)
                return false;
        }

        ushort operand = len == 3 ? (ushort)(b1 | (b2 << 8)) : b1;
        ushort target = 0;
        if (isBranch)
            target = (ushort)(pc + 2 + (sbyte)b1);
        else if (isJump || op == 0x20)
            target = operand;

        insn = new DecodedInsn(pc, op, len, baseCycles, operand, writes, reads, canBail, isBranch, isJump, endsBlock, target);
        return true;
    }

    private static JitBlockDelegate EmitRegionMethod(
        ushort startPc,
        Dictionary<ushort, DecodedInsn> insns,
        ushort[] sortedPcs,
        HashSet<ushort> branchTargets,
        List<ushort> jsrReturnPcs,
        Dictionary<ushort, byte> neededFlags,
        Dictionary<ushort, byte> liveIn,
        bool usesStack)
    {
        var dm = new DynamicMethod(
            $"Jit6502_{startPc:X4}",
            typeof(void),
            new[] { typeof(JitState).MakeByRefType() },
            typeof(Cpu6502).Module,
            skipVisibility: true);

        ILGenerator il = dm.GetILGenerator();

        // Register locals (kept in x64 GPRs by RyuJIT Tier 1)
        LocalBuilder locA = il.DeclareLocal(typeof(int));
        LocalBuilder locX = il.DeclareLocal(typeof(int));
        LocalBuilder locY = il.DeclareLocal(typeof(int));
        LocalBuilder locS = il.DeclareLocal(typeof(int));
        LocalBuilder locP = il.DeclareLocal(typeof(int));
        LocalBuilder locCycles = il.DeclareLocal(typeof(long));
        LocalBuilder locLimit = il.DeclareLocal(typeof(long));
        LocalBuilder locZpRef = il.DeclareLocal(typeof(byte).MakeByRefType());
        LocalBuilder locTmp = il.DeclareLocal(typeof(int));
        LocalBuilder locAddr = il.DeclareLocal(typeof(int));
        LocalBuilder locPageArr = il.DeclareLocal(typeof(byte[]));
        LocalBuilder locExitPc = il.DeclareLocal(typeof(int));

        LocalBuilder? locStkReadRef = usesStack ? il.DeclareLocal(typeof(byte).MakeByRefType()) : null;
        LocalBuilder? locStkWriteRef = usesStack ? il.DeclareLocal(typeof(byte).MakeByRefType()) : null;

        var labels = new Dictionary<ushort, Label>(sortedPcs.Length);
        foreach (ushort pc in sortedPcs)
            labels[pc] = il.DefineLabel();
        Label lblExit = il.DefineLabel();

        // Load state into locals
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiA); il.Emit(OpCodes.Stloc, locA);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiX); il.Emit(OpCodes.Stloc, locX);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiY); il.Emit(OpCodes.Stloc, locY);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiS); il.Emit(OpCodes.Stloc, locS);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiP); il.Emit(OpCodes.Stloc, locP);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiCycles); il.Emit(OpCodes.Stloc, locCycles);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiCycleLimit); il.Emit(OpCodes.Stloc, locLimit);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, FiZpRam);
        il.Emit(OpCodes.Call, MiGetArrayDataRefByte);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, FiZpOff);
        il.Emit(OpCodes.Conv_U);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, locZpRef);

        if (usesStack)
        {
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiReadPages);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locPageArr);
            Label okR1 = il.DefineLabel();
            il.Emit(OpCodes.Brtrue_S, okR1);
            EmitExitToPc(il, startPc, locExitPc, lblExit);
            il.MarkLabel(okR1);
            il.Emit(OpCodes.Ldloc, locPageArr);
            il.Emit(OpCodes.Call, MiGetArrayDataRefByte);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiReadBiases);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldelem_I4);
            il.Emit(OpCodes.Ldc_I4, 0x100);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locStkReadRef!);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiWritePages);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locPageArr);
            Label okW1 = il.DefineLabel();
            il.Emit(OpCodes.Brtrue_S, okW1);
            EmitExitToPc(il, startPc, locExitPc, lblExit);
            il.MarkLabel(okW1);
            il.Emit(OpCodes.Ldloc, locPageArr);
            il.Emit(OpCodes.Call, MiGetArrayDataRefByte);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiWriteBiases);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldelem_I4);
            il.Emit(OpCodes.Ldc_I4, 0x100);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locStkWriteRef!);
        }

        if (sortedPcs[0] != startPc)
            il.Emit(OpCodes.Br, labels[startPc]);

        int pendingCycles = 0;

        void FlushPendingCycles(int extra = 0)
        {
            int total = pendingCycles + extra;
            pendingCycles = 0;
            if (total > 0)
            {
                il.Emit(OpCodes.Ldloc, locCycles);
                il.Emit(OpCodes.Ldc_I4, total);
                il.Emit(OpCodes.Conv_I8);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locCycles);
            }
        }

        for (int i = 0; i < sortedPcs.Length; i++)
        {
            ushort pc = sortedPcs[i];
            DecodedInsn insn = insns[pc];
            byte need = neededFlags[pc];
            ushort nextPc = (ushort)(pc + insn.Len);

            if (branchTargets.Contains(pc) && pendingCycles > 0)
                FlushPendingCycles();

            il.MarkLabel(labels[pc]);

            // If this instruction can bail before completing, flush pending cycles from prior instructions first
            if (insn.CanBail && pendingCycles > 0)
                FlushPendingCycles();

            void EmitSetNZ(LocalBuilder valLoc, byte flagsNeeded)
            {
                if ((flagsNeeded & (FlagN | FlagZ)) == 0)
                    return;
                il.Emit(OpCodes.Ldloc, locP);
                il.Emit(OpCodes.Ldc_I4, ~(int)(flagsNeeded & (FlagN | FlagZ)));
                il.Emit(OpCodes.And);
                if ((flagsNeeded & FlagN) != 0)
                {
                    il.Emit(OpCodes.Ldloc, valLoc);
                    il.Emit(OpCodes.Ldc_I4, (int)FlagN);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Or);
                }
                if ((flagsNeeded & FlagZ) != 0)
                {
                    il.Emit(OpCodes.Ldloc, valLoc);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Ldc_I4_8);
                    il.Emit(OpCodes.Shr);
                    il.Emit(OpCodes.Ldc_I4, (int)FlagZ);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Or);
                }
                il.Emit(OpCodes.Stloc, locP);
            }

            // Fast-path fusion: DEX/INX/DEY/INY immediately followed by BNE/BEQ/BPL/BMI!
            if ((insn.Op == 0xCA || insn.Op == 0xE8 || insn.Op == 0x88 || insn.Op == 0xC8)
                && i + 1 < sortedPcs.Length
                && sortedPcs[i + 1] == nextPc
                && !branchTargets.Contains(nextPc))
            {
                DecodedInsn br = insns[nextPc];
                if (br.Op == 0xD0 || br.Op == 0xF0 || br.Op == 0x10 || br.Op == 0x30)
                {
                    ushort target = br.BranchTarget;
                    ushort afterBr = (ushort)(nextPc + br.Len);
                    byte takenLive = liveIn.TryGetValue(target, out byte tIn) ? tIn : (byte)(FlagN | FlagZ | FlagC | FlagV);
                    byte notTakenLive = liveIn.TryGetValue(afterBr, out byte fIn) ? fIn : (byte)(FlagN | FlagZ | FlagC | FlagV);

                    if ((takenLive & (FlagN | FlagZ)) == 0)
                    {
                        // N and Z are DEAD on the taken edge (typical loop back-edge)!
                        // Branch directly on the register value without touching locP inside the loop!
                        LocalBuilder regLoc = (insn.Op == 0xCA || insn.Op == 0xE8) ? locX : locY;
                        bool isInc = insn.Op == 0xE8 || insn.Op == 0xC8;

                        il.Emit(OpCodes.Ldloc, regLoc);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(isInc ? OpCodes.Add : OpCodes.Sub);
                        il.Emit(OpCodes.Ldc_I4, 0xFF);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Stloc, regLoc);

                        int takenCycles = ((afterBr & 0xFF00) != (target & 0xFF00)) ? 4 : 3;
                        Label lblNotTaken = il.DefineLabel();

                        if (br.Op == 0xD0) // BNE -> branch if reg != 0
                        {
                            il.Emit(OpCodes.Ldloc, regLoc);
                            il.Emit(OpCodes.Brfalse, lblNotTaken);
                        }
                        else if (br.Op == 0xF0) // BEQ -> branch if reg == 0
                        {
                            il.Emit(OpCodes.Ldloc, regLoc);
                            il.Emit(OpCodes.Brtrue, lblNotTaken);
                        }
                        else if (br.Op == 0x10) // BPL -> branch if (reg & 0x80) == 0
                        {
                            il.Emit(OpCodes.Ldloc, regLoc);
                            il.Emit(OpCodes.Ldc_I4, 0x80);
                            il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Brtrue, lblNotTaken);
                        }
                        else // 0x30 BMI -> branch if (reg & 0x80) != 0
                        {
                            il.Emit(OpCodes.Ldloc, regLoc);
                            il.Emit(OpCodes.Ldc_I4, 0x80);
                            il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Brfalse, lblNotTaken);
                        }

                        // Taken path (NO flag materialization needed!)
                        int savedPending = pendingCycles;
                        FlushPendingCycles(2 + takenCycles);
                        if (labels.TryGetValue(target, out Label targetLabel))
                        {
                            if (target <= nextPc)
                            {
                                il.Emit(OpCodes.Ldloc, locCycles);
                                il.Emit(OpCodes.Ldloc, locLimit);
                                il.Emit(OpCodes.Ble, targetLabel);
                                // Exiting on budget: materialize N/Z if live at exit (all flags live on exit)
                                EmitSetNZ(regLoc, FlagN | FlagZ);
                                EmitExitToPc(il, target, locExitPc, lblExit);
                            }
                            else
                            {
                                il.Emit(OpCodes.Br, targetLabel);
                            }
                        }
                        else
                        {
                            EmitSetNZ(regLoc, FlagN | FlagZ);
                            EmitExitToPc(il, target, locExitPc, lblExit);
                        }

                        // Not-taken path
                        il.MarkLabel(lblNotTaken);
                        pendingCycles = savedPending;
                        FlushPendingCycles(4);
                        EmitSetNZ(regLoc, (byte)(notTakenLive & (FlagN | FlagZ)));
                        if (labels.TryGetValue(afterBr, out Label afterLabel))
                        {
                            if (i + 2 >= sortedPcs.Length || sortedPcs[i + 2] != afterBr)
                                il.Emit(OpCodes.Br, afterLabel);
                        }
                        else
                        {
                            EmitExitToPc(il, afterBr, locExitPc, lblExit);
                        }

                        i++; // Skip the fused branch instruction
                        continue;
                    }
                }
            }

            void EmitReadZpConst(int zp)
            {
                il.Emit(OpCodes.Ldloc, locZpRef);
                il.Emit(OpCodes.Ldc_I4, zp);
                il.Emit(OpCodes.Conv_U);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldind_U1);
            }

            void EmitWriteZpConst(int zp, LocalBuilder valLoc)
            {
                il.Emit(OpCodes.Ldloc, locZpRef);
                il.Emit(OpCodes.Ldc_I4, zp);
                il.Emit(OpCodes.Conv_U);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldloc, valLoc);
                il.Emit(OpCodes.Stind_I1);
            }

            void EmitComputeZpIndexed(int baseZp, LocalBuilder idxLoc)
            {
                il.Emit(OpCodes.Ldloc, idxLoc);
                il.Emit(OpCodes.Ldc_I4, baseZp);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldc_I4, 0xFF);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locAddr);
                il.Emit(OpCodes.Ldc_I4_2);
                Label ok = il.DefineLabel();
                il.Emit(OpCodes.Bge_S, ok);
                EmitExitToPc(il, pc, locExitPc, lblExit);
                il.MarkLabel(ok);
            }

            void EmitReadMemFromLocAddr()
            {
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiReadPages);
                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shr_Un);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locPageArr);
                Label ok = il.DefineLabel();
                il.Emit(OpCodes.Brtrue_S, ok);
                EmitExitToPc(il, pc, locExitPc, lblExit);
                il.MarkLabel(ok);

                il.Emit(OpCodes.Ldloc, locPageArr);
                il.Emit(OpCodes.Call, MiGetArrayDataRefByte);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiReadBiases);
                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shr_Un);
                il.Emit(OpCodes.Ldelem_I4);
                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Conv_U);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldind_U1);
                il.Emit(OpCodes.Stloc, locTmp);
            }

            void EmitWriteMemFromLocAddr(LocalBuilder valLoc, int cycAfter)
            {
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiWritePages);
                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shr_Un);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locPageArr);
                Label ok = il.DefineLabel();
                il.Emit(OpCodes.Brtrue_S, ok);
                EmitExitToPc(il, pc, locExitPc, lblExit);
                il.MarkLabel(ok);

                il.Emit(OpCodes.Ldloc, locPageArr);
                il.Emit(OpCodes.Call, MiGetArrayDataRefByte);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiWriteBiases);
                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shr_Un);
                il.Emit(OpCodes.Ldelem_I4);
                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Conv_U);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldloc, valLoc);
                il.Emit(OpCodes.Stind_I1);

                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiPageHasCode);
                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shr_Un);
                il.Emit(OpCodes.Ldelem_U1);
                Label noSmc = il.DefineLabel();
                il.Emit(OpCodes.Brfalse_S, noSmc);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shr_Un);
                il.Emit(OpCodes.Stfld, FiSmcPage);
                il.Emit(OpCodes.Ldloc, locCycles);
                il.Emit(OpCodes.Ldc_I4, cycAfter);
                il.Emit(OpCodes.Conv_I8);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locCycles);
                EmitExitToPc(il, nextPc, locExitPc, lblExit);
                il.MarkLabel(noSmc);
            }

            void EmitComputeIndirectY(int zp)
            {
                if (zp == 0xFF)
                {
                    EmitExitToPc(il, pc, locExitPc, lblExit);
                    return;
                }
                EmitReadZpConst(zp);
                il.Emit(OpCodes.Ldloc, locY);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locTmp);

                EmitReadZpConst(zp + 1);
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shl);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldc_I4, 0xFFFF);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Stloc, locAddr);
            }

            void EmitComputeAbsIndexed(ushort baseAddr, LocalBuilder idxLoc)
            {
                int lo = baseAddr & 0xFF;
                if (lo == 0)
                {
                    il.Emit(OpCodes.Ldc_I4, (int)baseAddr);
                    il.Emit(OpCodes.Ldloc, idxLoc);
                    il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Stloc, locAddr);
                }
                else
                {
                    il.Emit(OpCodes.Ldc_I4, (int)baseAddr);
                    il.Emit(OpCodes.Ldloc, idxLoc);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, 0xFFFF);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Stloc, locAddr);
                }
            }

            void EmitAdcOnTmp()
            {
                il.Emit(OpCodes.Ldloc, locP);
                il.Emit(OpCodes.Ldc_I4, (int)FlagD);
                il.Emit(OpCodes.And);
                Label binMode = il.DefineLabel();
                il.Emit(OpCodes.Brfalse_S, binMode);
                EmitExitToPc(il, pc, locExitPc, lblExit);
                il.MarkLabel(binMode);

                il.Emit(OpCodes.Ldloc, locA);
                il.Emit(OpCodes.Ldloc, locTmp);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldloc, locP);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locAddr);

                if ((need & (FlagC | FlagV)) != 0)
                {
                    il.Emit(OpCodes.Ldloc, locP);
                    il.Emit(OpCodes.Ldc_I4, ~(int)(need & (FlagC | FlagV)));
                    il.Emit(OpCodes.And);
                    if ((need & FlagC) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locAddr);
                        il.Emit(OpCodes.Ldc_I4_8);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Or);
                    }
                    if ((need & FlagV) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locA);
                        il.Emit(OpCodes.Ldloc, locTmp);
                        il.Emit(OpCodes.Xor);
                        il.Emit(OpCodes.Not);
                        il.Emit(OpCodes.Ldloc, locA);
                        il.Emit(OpCodes.Ldloc, locAddr);
                        il.Emit(OpCodes.Xor);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Ldc_I4, (int)FlagV);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Or);
                    }
                    il.Emit(OpCodes.Stloc, locP);
                }

                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Ldc_I4, 0xFF);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Stloc, locA);
                EmitSetNZ(locA, need);
            }

            void EmitSbcOnTmp()
            {
                il.Emit(OpCodes.Ldloc, locP);
                il.Emit(OpCodes.Ldc_I4, (int)FlagD);
                il.Emit(OpCodes.And);
                Label binMode = il.DefineLabel();
                il.Emit(OpCodes.Brfalse_S, binMode);
                EmitExitToPc(il, pc, locExitPc, lblExit);
                il.MarkLabel(binMode);

                il.Emit(OpCodes.Ldloc, locTmp);
                il.Emit(OpCodes.Ldc_I4, 0xFF);
                il.Emit(OpCodes.Xor);
                il.Emit(OpCodes.Stloc, locTmp);

                il.Emit(OpCodes.Ldloc, locA);
                il.Emit(OpCodes.Ldloc, locTmp);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldloc, locP);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, locAddr);

                if ((need & (FlagC | FlagV)) != 0)
                {
                    il.Emit(OpCodes.Ldloc, locP);
                    il.Emit(OpCodes.Ldc_I4, ~(int)(need & (FlagC | FlagV)));
                    il.Emit(OpCodes.And);
                    if ((need & FlagC) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locAddr);
                        il.Emit(OpCodes.Ldc_I4_8);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Or);
                    }
                    if ((need & FlagV) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locA);
                        il.Emit(OpCodes.Ldloc, locTmp);
                        il.Emit(OpCodes.Xor);
                        il.Emit(OpCodes.Not);
                        il.Emit(OpCodes.Ldloc, locA);
                        il.Emit(OpCodes.Ldloc, locAddr);
                        il.Emit(OpCodes.Xor);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Ldc_I4, (int)FlagV);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Or);
                    }
                    il.Emit(OpCodes.Stloc, locP);
                }

                il.Emit(OpCodes.Ldloc, locAddr);
                il.Emit(OpCodes.Ldc_I4, 0xFF);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Stloc, locA);
                EmitSetNZ(locA, need);
            }

            void EmitCompareOnTmp(LocalBuilder regLoc)
            {
                if ((need & (FlagN | FlagZ | FlagC)) == 0)
                    return;

                il.Emit(OpCodes.Ldloc, regLoc);
                il.Emit(OpCodes.Ldloc, locTmp);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Stloc, locAddr);

                il.Emit(OpCodes.Ldloc, locP);
                il.Emit(OpCodes.Ldc_I4, ~(int)(need & (FlagN | FlagZ | FlagC)));
                il.Emit(OpCodes.And);

                if ((need & FlagC) != 0)
                {
                    il.Emit(OpCodes.Ldloc, locAddr);
                    il.Emit(OpCodes.Not);
                    il.Emit(OpCodes.Ldc_I4, 31);
                    il.Emit(OpCodes.Shr_Un);
                    il.Emit(OpCodes.Or);
                }
                if ((need & FlagN) != 0)
                {
                    il.Emit(OpCodes.Ldloc, locAddr);
                    il.Emit(OpCodes.Ldc_I4, (int)FlagN);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Or);
                }
                if ((need & FlagZ) != 0)
                {
                    il.Emit(OpCodes.Ldloc, locAddr);
                    il.Emit(OpCodes.Ldc_I4, 0xFF);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Ldc_I4_8);
                    il.Emit(OpCodes.Shr);
                    il.Emit(OpCodes.Ldc_I4, (int)FlagZ);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Or);
                }
                il.Emit(OpCodes.Stloc, locP);
            }

            void EmitBitOnTmp()
            {
                il.Emit(OpCodes.Ldloc, locP);
                il.Emit(OpCodes.Ldc_I4, ~(FlagN | FlagV | FlagZ));
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Ldloc, locTmp);
                il.Emit(OpCodes.Ldc_I4, FlagN | FlagV);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Or);
                il.Emit(OpCodes.Ldloc, locA);
                il.Emit(OpCodes.Ldloc, locTmp);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Ldc_I4_8);
                il.Emit(OpCodes.Shr);
                il.Emit(OpCodes.Ldc_I4, (int)FlagZ);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Or);
                il.Emit(OpCodes.Stloc, locP);
            }

            void EmitReadOpAction(byte opCode)
            {
                switch (opCode)
                {
                    case 0xA9: case 0xA5: case 0xB5: case 0xAD: case 0xBD: case 0xB9: case 0xB1:
                        il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Stloc, locA); EmitSetNZ(locA, need); break;
                    case 0xA2: case 0xA6: case 0xB6: case 0xAE: case 0xBE:
                        il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Stloc, locX); EmitSetNZ(locX, need); break;
                    case 0xA0: case 0xA4: case 0xB4: case 0xAC: case 0xBC:
                        il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Stloc, locY); EmitSetNZ(locY, need); break;
                    case 0x09: case 0x05: case 0x15: case 0x0D: case 0x1D: case 0x19: case 0x11:
                        il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locA); EmitSetNZ(locA, need); break;
                    case 0x29: case 0x25: case 0x35: case 0x2D: case 0x3D: case 0x39: case 0x31:
                        il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locA); EmitSetNZ(locA, need); break;
                    case 0x49: case 0x45: case 0x55: case 0x4D: case 0x5D: case 0x59: case 0x51:
                        il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Xor); il.Emit(OpCodes.Stloc, locA); EmitSetNZ(locA, need); break;
                    case 0x69: case 0x65: case 0x75: case 0x6D: case 0x7D: case 0x79: case 0x71:
                        EmitAdcOnTmp(); break;
                    case 0xE9: case 0xE5: case 0xF5: case 0xED: case 0xFD: case 0xF9: case 0xF1:
                        EmitSbcOnTmp(); break;
                    case 0xC9: case 0xC5: case 0xD5: case 0xCD: case 0xDD: case 0xD9: case 0xD1:
                        EmitCompareOnTmp(locA); break;
                    case 0xE0: case 0xE4: case 0xEC:
                        EmitCompareOnTmp(locX); break;
                    case 0xC0: case 0xC4: case 0xCC:
                        EmitCompareOnTmp(locY); break;
                    case 0x24: case 0x2C:
                        EmitBitOnTmp(); break;
                }
            }

            void EmitRmwOnTmp(byte opCode)
            {
                switch (opCode)
                {
                    case 0xE6: case 0xF6: case 0xEE: case 0xFE:
                        il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locTmp);
                        EmitSetNZ(locTmp, need);
                        break;
                    case 0xC6: case 0xD6: case 0xCE: case 0xDE:
                        il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub);
                        il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locTmp);
                        EmitSetNZ(locTmp, need);
                        break;
                    case 0x06: case 0x16: case 0x0E: case 0x1E:
                        if ((need & FlagC) != 0)
                        {
                            il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Ldc_I4_7); il.Emit(OpCodes.Shr_Un);
                            il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP);
                        }
                        il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shl);
                        il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locTmp);
                        EmitSetNZ(locTmp, need);
                        break;
                    case 0x46: case 0x56: case 0x4E: case 0x5E:
                        if ((need & FlagC) != 0)
                        {
                            il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP);
                        }
                        il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Stloc, locTmp);
                        EmitSetNZ(locTmp, need);
                        break;
                    case 0x26: case 0x36: case 0x2E: case 0x3E:
                        il.Emit(OpCodes.Ldloc, locTmp);
                        il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shl);
                        il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Or);
                        if ((need & FlagC) != 0)
                        {
                            il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Ldc_I4_7); il.Emit(OpCodes.Shr_Un);
                            il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP);
                        }
                        il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locTmp);
                        EmitSetNZ(locTmp, need);
                        break;
                    case 0x66: case 0x76: case 0x6E: case 0x7E:
                        il.Emit(OpCodes.Ldloc, locTmp);
                        il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Ldc_I4_7); il.Emit(OpCodes.Shl);
                        il.Emit(OpCodes.Or);
                        if ((need & FlagC) != 0)
                        {
                            il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP);
                        }
                        il.Emit(OpCodes.Stloc, locTmp);
                        EmitSetNZ(locTmp, need);
                        break;
                }
            }

            byte op = insn.Op;
            switch (op)
            {
                case 0xA9: case 0xA2: case 0xA0:
                case 0x09: case 0x29: case 0x49:
                case 0x69: case 0xE9:
                case 0xC9: case 0xE0: case 0xC0:
                    il.Emit(OpCodes.Ldc_I4, (int)insn.Operand);
                    il.Emit(OpCodes.Stloc, locTmp);
                    EmitReadOpAction(op);
                    pendingCycles += 2;
                    break;

                case 0xA5: case 0xA6: case 0xA4:
                case 0x05: case 0x25: case 0x45:
                case 0x65: case 0xE5:
                case 0xC5: case 0xE4: case 0xC4:
                case 0x24:
                    EmitReadZpConst(insn.Operand);
                    il.Emit(OpCodes.Stloc, locTmp);
                    EmitReadOpAction(op);
                    pendingCycles += 3;
                    break;

                case 0x85: EmitWriteZpConst(insn.Operand, locA); pendingCycles += 3; break;
                case 0x86: EmitWriteZpConst(insn.Operand, locX); pendingCycles += 3; break;
                case 0x84: EmitWriteZpConst(insn.Operand, locY); pendingCycles += 3; break;

                case 0xE6: case 0xC6: case 0x06: case 0x46: case 0x26: case 0x66:
                    EmitReadZpConst(insn.Operand);
                    il.Emit(OpCodes.Stloc, locTmp);
                    EmitRmwOnTmp(op);
                    EmitWriteZpConst(insn.Operand, locTmp);
                    pendingCycles += 5;
                    break;

                case 0xB5: case 0xB4: case 0x15: case 0x35: case 0x55: case 0x75: case 0xF5: case 0xD5:
                    EmitComputeZpIndexed(insn.Operand, locX);
                    il.Emit(OpCodes.Ldloc, locZpRef); il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldind_U1);
                    il.Emit(OpCodes.Stloc, locTmp);
                    EmitReadOpAction(op);
                    pendingCycles += 4;
                    break;
                case 0xB6:
                    EmitComputeZpIndexed(insn.Operand, locY);
                    il.Emit(OpCodes.Ldloc, locZpRef); il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldind_U1);
                    il.Emit(OpCodes.Stloc, locTmp);
                    EmitReadOpAction(op);
                    pendingCycles += 4;
                    break;

                case 0x95: EmitComputeZpIndexed(insn.Operand, locX); il.Emit(OpCodes.Ldloc, locZpRef); il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Stind_I1); pendingCycles += 4; break;
                case 0x94: EmitComputeZpIndexed(insn.Operand, locX); il.Emit(OpCodes.Ldloc, locZpRef); il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Stind_I1); pendingCycles += 4; break;
                case 0x96: EmitComputeZpIndexed(insn.Operand, locY); il.Emit(OpCodes.Ldloc, locZpRef); il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Stind_I1); pendingCycles += 4; break;

                case 0xF6: case 0xD6: case 0x16: case 0x56: case 0x36: case 0x76:
                    EmitComputeZpIndexed(insn.Operand, locX);
                    il.Emit(OpCodes.Ldloc, locZpRef); il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldind_U1);
                    il.Emit(OpCodes.Stloc, locTmp);
                    EmitRmwOnTmp(op);
                    il.Emit(OpCodes.Ldloc, locZpRef); il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Stind_I1);
                    pendingCycles += 6;
                    break;

                case 0xAD: case 0xAE: case 0xAC:
                case 0x0D: case 0x2D: case 0x4D:
                case 0x6D: case 0xED:
                case 0xCD: case 0xEC: case 0xCC:
                case 0x2C:
                    il.Emit(OpCodes.Ldc_I4, (int)insn.Operand);
                    il.Emit(OpCodes.Stloc, locAddr);
                    EmitReadMemFromLocAddr();
                    EmitReadOpAction(op);
                    pendingCycles += 4;
                    break;

                case 0x8D: il.Emit(OpCodes.Ldc_I4, (int)insn.Operand); il.Emit(OpCodes.Stloc, locAddr); EmitWriteMemFromLocAddr(locA, 4); pendingCycles += 4; break;
                case 0x8E: il.Emit(OpCodes.Ldc_I4, (int)insn.Operand); il.Emit(OpCodes.Stloc, locAddr); EmitWriteMemFromLocAddr(locX, 4); pendingCycles += 4; break;
                case 0x8C: il.Emit(OpCodes.Ldc_I4, (int)insn.Operand); il.Emit(OpCodes.Stloc, locAddr); EmitWriteMemFromLocAddr(locY, 4); pendingCycles += 4; break;

                case 0xEE: case 0xCE: case 0x0E: case 0x4E: case 0x2E: case 0x6E:
                    il.Emit(OpCodes.Ldc_I4, (int)insn.Operand);
                    il.Emit(OpCodes.Stloc, locAddr);
                    EmitReadMemFromLocAddr();
                    il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiWritePages);
                    il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Ldc_I4_8); il.Emit(OpCodes.Shr_Un);
                    il.Emit(OpCodes.Ldelem_Ref);
                    {
                        Label okW = il.DefineLabel();
                        il.Emit(OpCodes.Brtrue_S, okW);
                        EmitExitToPc(il, pc, locExitPc, lblExit);
                        il.MarkLabel(okW);
                    }
                    EmitRmwOnTmp(op);
                    EmitWriteMemFromLocAddr(locTmp, 6);
                    pendingCycles += 6;
                    break;

                case 0xBD: case 0xBC: case 0x1D: case 0x3D: case 0x5D: case 0x7D: case 0xFD: case 0xDD:
                    EmitComputeAbsIndexed(insn.Operand, locX);
                    EmitReadMemFromLocAddr();
                    EmitReadOpAction(op);
                    if ((insn.Operand & 0xFF) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locCycles);
                        il.Emit(OpCodes.Ldc_I4, insn.Operand & 0xFF);
                        il.Emit(OpCodes.Ldloc, locX);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ldc_I4_8);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Ldc_I4_4);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Conv_I8);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Stloc, locCycles);
                    }
                    else
                    {
                        pendingCycles += 4;
                    }
                    break;

                case 0xB9: case 0xBE: case 0x19: case 0x39: case 0x59: case 0x79: case 0xF9: case 0xD9:
                    EmitComputeAbsIndexed(insn.Operand, locY);
                    EmitReadMemFromLocAddr();
                    EmitReadOpAction(op);
                    if ((insn.Operand & 0xFF) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locCycles);
                        il.Emit(OpCodes.Ldc_I4, insn.Operand & 0xFF);
                        il.Emit(OpCodes.Ldloc, locY);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ldc_I4_8);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Ldc_I4_4);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Conv_I8);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Stloc, locCycles);
                    }
                    else
                    {
                        pendingCycles += 4;
                    }
                    break;

                case 0x9D:
                    EmitComputeAbsIndexed(insn.Operand, locX);
                    EmitWriteMemFromLocAddr(locA, 5);
                    pendingCycles += 5;
                    break;
                case 0x99:
                    EmitComputeAbsIndexed(insn.Operand, locY);
                    EmitWriteMemFromLocAddr(locA, 5);
                    pendingCycles += 5;
                    break;

                case 0xFE: case 0xDE: case 0x1E: case 0x5E: case 0x3E: case 0x7E:
                    EmitComputeAbsIndexed(insn.Operand, locX);
                    EmitReadMemFromLocAddr();
                    il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, FiWritePages);
                    il.Emit(OpCodes.Ldloc, locAddr); il.Emit(OpCodes.Ldc_I4_8); il.Emit(OpCodes.Shr_Un);
                    il.Emit(OpCodes.Ldelem_Ref);
                    {
                        Label okW = il.DefineLabel();
                        il.Emit(OpCodes.Brtrue_S, okW);
                        EmitExitToPc(il, pc, locExitPc, lblExit);
                        il.MarkLabel(okW);
                    }
                    EmitRmwOnTmp(op);
                    EmitWriteMemFromLocAddr(locTmp, 7);
                    pendingCycles += 7;
                    break;

                case 0xB1: case 0x11: case 0x31: case 0x51: case 0x71: case 0xF1: case 0xD1:
                    EmitComputeIndirectY(insn.Operand);
                    if (insn.Operand != 0xFF)
                    {
                        EmitReadMemFromLocAddr();
                        EmitReadOpAction(op);
                        il.Emit(OpCodes.Ldloc, locCycles);
                        EmitReadZpConst(insn.Operand);
                        il.Emit(OpCodes.Ldloc, locY);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Ldc_I4_8);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Ldc_I4_5);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Conv_I8);
                        il.Emit(OpCodes.Add);
                        il.Emit(OpCodes.Stloc, locCycles);
                    }
                    break;

                case 0x91:
                    EmitComputeIndirectY(insn.Operand);
                    if (insn.Operand != 0xFF)
                    {
                        EmitWriteMemFromLocAddr(locA, 6);
                        pendingCycles += 6;
                    }
                    break;

                case 0x0A:
                    if ((need & FlagC) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldc_I4_7); il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP);
                    }
                    il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shl);
                    il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locA);
                    EmitSetNZ(locA, need);
                    pendingCycles += 2;
                    break;
                case 0x4A:
                    if ((need & FlagC) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP);
                    }
                    il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shr_Un);
                    il.Emit(OpCodes.Stloc, locA);
                    EmitSetNZ(locA, need);
                    pendingCycles += 2;
                    break;
                case 0x2A:
                    il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shl);
                    il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Or);
                    if ((need & FlagC) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldc_I4_7); il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP);
                    }
                    il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locA);
                    EmitSetNZ(locA, need);
                    pendingCycles += 2;
                    break;
                case 0x6A:
                    il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shr_Un);
                    il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Ldc_I4_7); il.Emit(OpCodes.Shl);
                    il.Emit(OpCodes.Or);
                    if ((need & FlagC) != 0)
                    {
                        il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP);
                    }
                    il.Emit(OpCodes.Stloc, locA);
                    EmitSetNZ(locA, need);
                    pendingCycles += 2;
                    break;

                case 0xE8: il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locX); EmitSetNZ(locX, need); pendingCycles += 2; break;
                case 0xCA: il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locX); EmitSetNZ(locX, need); pendingCycles += 2; break;
                case 0xC8: il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locY); EmitSetNZ(locY, need); pendingCycles += 2; break;
                case 0x88: il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locY); EmitSetNZ(locY, need); pendingCycles += 2; break;
                case 0xAA: il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Stloc, locX); EmitSetNZ(locX, need); pendingCycles += 2; break;
                case 0x8A: il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Stloc, locA); EmitSetNZ(locA, need); pendingCycles += 2; break;
                case 0xA8: il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Stloc, locY); EmitSetNZ(locY, need); pendingCycles += 2; break;
                case 0x98: il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Stloc, locA); EmitSetNZ(locA, need); pendingCycles += 2; break;
                case 0xBA: il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Stloc, locX); EmitSetNZ(locX, need); pendingCycles += 2; break;
                case 0x9A: il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Stloc, locS); pendingCycles += 2; break;

                case 0x18: il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagC); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locP); pendingCycles += 2; break;
                case 0x38: il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, (int)FlagC); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP); pendingCycles += 2; break;
                case 0x78: il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, (int)FlagI); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP); pendingCycles += 2; break;
                case 0xB8: il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagV); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locP); pendingCycles += 2; break;
                case 0xD8: il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, ~FlagD); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locP); pendingCycles += 2; break;
                case 0xF8: il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, (int)FlagD); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locP); pendingCycles += 2; break;
                case 0xEA: pendingCycles += 2; break;

                case 0x48:
                    il.Emit(OpCodes.Ldloc, locStkWriteRef!); il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locS);
                    pendingCycles += 3;
                    break;
                case 0x08:
                    il.Emit(OpCodes.Ldloc, locStkWriteRef!); il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Ldc_I4, FlagB | FlagU); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locS);
                    pendingCycles += 3;
                    break;
                case 0x68:
                    il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Dup); il.Emit(OpCodes.Stloc, locS);
                    il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Ldloc, locStkReadRef!); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldind_U1);
                    il.Emit(OpCodes.Stloc, locA);
                    EmitSetNZ(locA, need);
                    pendingCycles += 4;
                    break;

                case 0x10: case 0x30: case 0x50: case 0x70: case 0x90: case 0xB0: case 0xD0: case 0xF0:
                {
                    int flagMask = op switch
                    {
                        0x10 or 0x30 => FlagN,
                        0x50 or 0x70 => FlagV,
                        0x90 or 0xB0 => FlagC,
                        _ => FlagZ
                    };
                    bool branchOnSet = (op & 0x20) != 0;
                    ushort target = insn.BranchTarget;
                    int takenCycles = ((nextPc & 0xFF00) != (target & 0xFF00)) ? 4 : 3;
                    int savedPending = pendingCycles;

                    Label lblNotTaken = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, locP);
                    il.Emit(OpCodes.Ldc_I4, flagMask);
                    il.Emit(OpCodes.And);
                    il.Emit(branchOnSet ? OpCodes.Brfalse : OpCodes.Brtrue, lblNotTaken);

                    // Taken path
                    FlushPendingCycles(takenCycles);
                    if (labels.TryGetValue(target, out Label targetLabel))
                    {
                        if (target <= pc)
                        {
                            il.Emit(OpCodes.Ldloc, locCycles);
                            il.Emit(OpCodes.Ldloc, locLimit);
                            il.Emit(OpCodes.Ble, targetLabel);
                            EmitExitToPc(il, target, locExitPc, lblExit);
                        }
                        else
                        {
                            il.Emit(OpCodes.Br, targetLabel);
                        }
                    }
                    else
                    {
                        EmitExitToPc(il, target, locExitPc, lblExit);
                    }

                    // Not-taken path
                    il.MarkLabel(lblNotTaken);
                    pendingCycles = savedPending;
                    FlushPendingCycles(2);
                    if (labels.TryGetValue(nextPc, out Label nextLabel))
                    {
                        if (i + 1 >= sortedPcs.Length || sortedPcs[i + 1] != nextPc)
                            il.Emit(OpCodes.Br, nextLabel);
                    }
                    else
                    {
                        EmitExitToPc(il, nextPc, locExitPc, lblExit);
                    }
                    continue;
                }

                case 0x4C:
                {
                    ushort target = insn.BranchTarget;
                    FlushPendingCycles(3);
                    if (labels.TryGetValue(target, out Label targetLabel))
                    {
                        if (target <= pc)
                        {
                            il.Emit(OpCodes.Ldloc, locCycles);
                            il.Emit(OpCodes.Ldloc, locLimit);
                            il.Emit(OpCodes.Ble, targetLabel);
                            EmitExitToPc(il, target, locExitPc, lblExit);
                        }
                        else
                        {
                            il.Emit(OpCodes.Br, targetLabel);
                        }
                    }
                    else
                    {
                        EmitExitToPc(il, target, locExitPc, lblExit);
                    }
                    continue;
                }

                case 0x20:
                {
                    ushort retAddr = (ushort)(pc + 2);
                    il.Emit(OpCodes.Ldloc, locStkWriteRef!); il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, retAddr >> 8); il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Dup); il.Emit(OpCodes.Stloc, locS);
                    il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Ldloc, locStkWriteRef!); il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, retAddr & 0xFF); il.Emit(OpCodes.Stind_I1);
                    il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locS);
                    FlushPendingCycles(6);
                    ushort target = insn.BranchTarget;
                    if (labels.TryGetValue(target, out Label targetLabel))
                    {
                        if (target <= pc)
                        {
                            il.Emit(OpCodes.Ldloc, locCycles);
                            il.Emit(OpCodes.Ldloc, locLimit);
                            il.Emit(OpCodes.Ble, targetLabel);
                            EmitExitToPc(il, target, locExitPc, lblExit);
                        }
                        else
                        {
                            il.Emit(OpCodes.Br, targetLabel);
                        }
                    }
                    else
                    {
                        EmitExitToPc(il, target, locExitPc, lblExit);
                    }
                    continue;
                }

                case 0x60:
                {
                    il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Dup); il.Emit(OpCodes.Stloc, locS);
                    il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Ldloc, locStkReadRef!); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldind_U1);
                    il.Emit(OpCodes.Stloc, locTmp);

                    il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldc_I4, 0xFF); il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Dup); il.Emit(OpCodes.Stloc, locS);
                    il.Emit(OpCodes.Conv_U); il.Emit(OpCodes.Ldloc, locStkReadRef!); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldind_U1);
                    il.Emit(OpCodes.Ldc_I4_8); il.Emit(OpCodes.Shl);
                    il.Emit(OpCodes.Ldloc, locTmp); il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, 0xFFFF); il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Stloc, locExitPc);
                    FlushPendingCycles(6);
                    // Inline return-address prediction for in-region JSR call sites!
                    for (int r = 0; r < jsrReturnPcs.Count; r++)
                    {
                        ushort retPc = jsrReturnPcs[r];
                        if (labels.TryGetValue(retPc, out Label retLabel))
                        {
                            Label notThisRet = il.DefineLabel();
                            il.Emit(OpCodes.Ldloc, locExitPc);
                            il.Emit(OpCodes.Ldc_I4, (int)retPc);
                            il.Emit(OpCodes.Bne_Un_S, notThisRet);
                            il.Emit(OpCodes.Ldloc, locCycles);
                            il.Emit(OpCodes.Ldloc, locLimit);
                            il.Emit(OpCodes.Ble, retLabel);
                            il.Emit(OpCodes.Br, lblExit);
                            il.MarkLabel(notThisRet);
                        }
                    }
                    il.Emit(OpCodes.Br, lblExit);
                    continue;
                }
            }

            // Fallthrough to nextPc if it's in the region, else flush and exit
            if (labels.TryGetValue(nextPc, out Label fallLabel))
            {
                if (i + 1 >= sortedPcs.Length || sortedPcs[i + 1] != nextPc)
                {
                    FlushPendingCycles();
                    il.Emit(OpCodes.Br, fallLabel);
                }
            }
            else
            {
                FlushPendingCycles();
                EmitExitToPc(il, nextPc, locExitPc, lblExit);
            }
        }

        // Common exit: write back registers to JitState
        il.MarkLabel(lblExit);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locExitPc); il.Emit(OpCodes.Stfld, FiPc);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locA); il.Emit(OpCodes.Stfld, FiA);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locX); il.Emit(OpCodes.Stfld, FiX);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locY); il.Emit(OpCodes.Stfld, FiY);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locS); il.Emit(OpCodes.Stfld, FiS);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locP); il.Emit(OpCodes.Stfld, FiP);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, locCycles); il.Emit(OpCodes.Stfld, FiCycles);
        il.Emit(OpCodes.Ret);

        return (JitBlockDelegate)dm.CreateDelegate(typeof(JitBlockDelegate));
    }

    private static void EmitExitToPc(ILGenerator il, ushort exitPc, LocalBuilder locExitPc, Label lblExit)
    {
        il.Emit(OpCodes.Ldc_I4, (int)exitPc);
        il.Emit(OpCodes.Stloc, locExitPc);
        il.Emit(OpCodes.Br, lblExit);
    }
}
#endif
