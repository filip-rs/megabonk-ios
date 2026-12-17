using Bonk.Elf;
using Iced.Intel;
using Decoder = Iced.Intel.Decoder;

namespace Bonk.Translator.X86;

/// <summary>A basic block: instructions [First, Last] (indices into <see cref="GuestFunction.Insns"/>).</summary>
public sealed class Block
{
    public required int Index { get; init; }
    public required int First { get; init; }
    public int Last { get; set; }
    public ulong Address { get; init; }
    public List<int> Succs { get; } = new();
    public List<int> Preds { get; } = new();
    /// <summary>Exceptional successor: the landing pad block a call ending this block unwinds to, or -1.</summary>
    public int LandingPadSucc { get; set; } = -1;
}

/// <summary>A clang PIC jump table: <c>jmp reg</c> where reg = table + sext(table[i]).</summary>
public sealed record JumpTable(ulong TableAddress, IReadOnlyList<ulong> Targets);

/// <summary>Exception landing pad for one call instruction (from the function's LSDA).</summary>
public sealed record CallLandingPad(ulong LandingPad, IReadOnlyList<LsdaAction> Actions);

/// <summary>Bytes of guest memory the translator may read at translation time (jump tables).</summary>
public interface IGuestMemory
{
    bool TryReadI32(ulong va, out int value);
}

public sealed class ElfGuestMemory(ElfFile elf) : IGuestMemory
{
    public bool TryReadI32(ulong va, out int value)
    {
        value = 0;
        var sec = elf.SectionAt(va);
        if (sec is null || !sec.HasFileData || va + 4 > sec.End || sec.IsWritable) return false;
        value = elf.ReadI32(va);
        return true;
    }
}

/// <summary>A decoded guest function with its control-flow graph.</summary>
public sealed class GuestFunction
{
    public required ulong Start { get; init; }
    public required ulong End { get; init; }
    public required Instruction[] Insns { get; init; }
    public required List<Block> Blocks { get; init; }
    /// <summary>Instruction index → block index (only for block leaders).</summary>
    public required Dictionary<ulong, int> BlockAt { get; init; }
    public required Dictionary<int, JumpTable> JumpTables { get; init; }
    public required Dictionary<int, CallLandingPad> LandingPads { get; init; }

    public bool Contains(ulong va) => va >= Start && va < End;

    /// <param name="code">Bytes of the function, starting at <paramref name="start"/>.</param>
    /// <param name="lsda">Parsed LSDA of the function, if any.</param>
    public static GuestFunction Build(ulong start, ReadOnlySpan<byte> code, Lsda? lsda, IGuestMemory? memory)
    {
        ulong end = start + (ulong)code.Length;
        var insns = new List<Instruction>(code.Length / 4);
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(code.ToArray()), start, DecoderOptions.None);
        while (decoder.IP < end)
        {
            decoder.Decode(out var ins);
            if (ins.Code == Code.INVALID)
                throw new UnsupportedInstructionException(ins.IP, "invalid instruction");
            insns.Add(ins);
        }
        return Build(start, end, insns.ToArray(), lsda, memory);
    }

    public static GuestFunction Build(ulong start, ulong end, Instruction[] insns, Lsda? lsda, IGuestMemory? memory)
    {
        var indexOf = new Dictionary<ulong, int>(insns.Length);
        for (int i = 0; i < insns.Length; i++) indexOf[insns[i].IP] = i;

        // ---- Landing pads per call instruction ----
        var landingPads = new Dictionary<int, CallLandingPad>();
        if (lsda is not null)
        {
            foreach (var cs in lsda.CallSites)
            {
                if (cs.LandingPad == 0) continue;
                if (!indexOf.ContainsKey(cs.LandingPad))
                    throw new UnsupportedInstructionException(cs.LandingPad, "landing pad is not an instruction boundary");
                for (int i = 0; i < insns.Length; i++)
                {
                    var ins = insns[i];
                    if (ins.IP < cs.Start || ins.IP >= cs.Start + cs.Length) continue;
                    if (ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
                        landingPads[i] = new CallLandingPad(cs.LandingPad, cs.Actions);
                }
            }
        }

        // ---- Jump tables ----
        var jumpTables = new Dictionary<int, JumpTable>();
        if (memory is not null)
        {
            var shapes = new List<(int Jmp, List<ulong> Tables, int? Count)>();
            for (int i = 0; i < insns.Length; i++)
            {
                var ins = insns[i];
                if (ins.Mnemonic == Mnemonic.Jmp && ins.Op0Kind == OpKind.Register && FindJumpTableShape(insns, i) is { } shape)
                    shapes.Add((i, shape.Tables, shape.Count));
            }
            var tableStarts = shapes.SelectMany(x => x.Tables).Distinct().Order().ToArray();
            foreach (var (jmp, tables, count) in shapes)
            {
                // Prefer the exact bound. Otherwise scan, stopping at the next table of this function, at an entry
                // outside the function or at one that is not an instruction boundary. With several candidate tables
                // (base register value unknown at the jump) take the union: the emitted switch is keyed on the
                // computed target, so a candidate that is never used only adds dead cases.
                var all = new List<ulong>();
                foreach (var table in tables)
                {
                    List<ulong>? targets = null;
                    if (count is > 0 and <= 65536) targets = ReadTargets(table, count.Value, start, end, indexOf, memory, exact: true);
                    if (targets is null)
                    {
                        int next = Array.BinarySearch(tableStarts, table + 1);
                        if (next < 0) next = ~next;
                        ulong limit = next < tableStarts.Length ? tableStarts[next] : ulong.MaxValue;
                        int max = (int)Math.Min(4096UL, (limit - table) / 4);
                        targets = ReadTargets(table, max, start, end, indexOf, memory, exact: false);
                    }
                    if (targets is not null) all.AddRange(targets);
                }
                if (all.Count > 0) jumpTables[jmp] = new JumpTable(tables[0], all.Distinct().ToList());
            }
        }

        // ---- Leaders ----
        var leaders = new SortedSet<int> { 0 };
        void Leader(ulong va)
        {
            if (va >= start && va < end)
            {
                if (!indexOf.TryGetValue(va, out int idx))
                    throw new UnsupportedInstructionException(va, "branch into the middle of an instruction");
                leaders.Add(idx);
            }
        }
        for (int i = 0; i < insns.Length; i++)
        {
            var ins = insns[i];
            switch (ins.FlowControl)
            {
                case FlowControl.ConditionalBranch:
                case FlowControl.UnconditionalBranch:
                    if (ins.Op0Kind == OpKind.NearBranch64) Leader(ins.NearBranchTarget);
                    if (i + 1 < insns.Length) leaders.Add(i + 1);
                    break;
                case FlowControl.IndirectBranch:
                case FlowControl.Return:
                case FlowControl.Interrupt:
                case FlowControl.Exception:
                    if (i + 1 < insns.Length) leaders.Add(i + 1);
                    break;
                case FlowControl.Call:
                case FlowControl.IndirectCall:
                    if (landingPads.ContainsKey(i) && i + 1 < insns.Length) leaders.Add(i + 1);
                    break;
            }
        }
        foreach (var lp in landingPads.Values) Leader(lp.LandingPad);
        foreach (var jt in jumpTables.Values) foreach (var t in jt.Targets) Leader(t);

        // ---- Blocks ----
        var blocks = new List<Block>(leaders.Count);
        var blockAt = new Dictionary<ulong, int>(leaders.Count);
        var leaderList = leaders.ToArray();
        for (int b = 0; b < leaderList.Length; b++)
        {
            int first = leaderList[b];
            int last = (b + 1 < leaderList.Length ? leaderList[b + 1] : insns.Length) - 1;
            blocks.Add(new Block { Index = b, First = first, Last = last, Address = insns[first].IP });
            blockAt[insns[first].IP] = b;
        }

        foreach (var blk in blocks)
        {
            var ins = insns[blk.Last];
            bool fallsThrough = true;
            switch (ins.FlowControl)
            {
                case FlowControl.ConditionalBranch:
                    if (ins.Op0Kind == OpKind.NearBranch64 && blockAt.TryGetValue(ins.NearBranchTarget, out var t1))
                        blk.Succs.Add(t1);
                    break;
                case FlowControl.UnconditionalBranch:
                    fallsThrough = false;
                    if (ins.Op0Kind == OpKind.NearBranch64 && blockAt.TryGetValue(ins.NearBranchTarget, out var t2))
                        blk.Succs.Add(t2);
                    break;
                case FlowControl.IndirectBranch:
                    fallsThrough = false;
                    if (jumpTables.TryGetValue(blk.Last, out var jt))
                        foreach (var t in jt.Targets.Distinct())
                            blk.Succs.Add(blockAt[t]);
                    break;
                case FlowControl.Return:
                case FlowControl.Interrupt:
                case FlowControl.Exception:
                    fallsThrough = false;
                    break;
                case FlowControl.Call:
                case FlowControl.IndirectCall:
                    if (landingPads.TryGetValue(blk.Last, out var lp)) blk.LandingPadSucc = blockAt[lp.LandingPad];
                    break;
            }
            if (fallsThrough && blk.Index + 1 < blocks.Count && !blk.Succs.Contains(blk.Index + 1))
                blk.Succs.Add(blk.Index + 1);
        }
        foreach (var blk in blocks)
        {
            foreach (var s in blk.Succs) blocks[s].Preds.Add(blk.Index);
            if (blk.LandingPadSucc >= 0) blocks[blk.LandingPadSucc].Preds.Add(blk.Index);
        }

        return new GuestFunction
        {
            Start = start, End = end, Insns = insns, Blocks = blocks, BlockAt = blockAt,
            JumpTables = jumpTables, LandingPads = landingPads,
        };
    }

    /// <summary>
    /// Recognizes clang's x86-64 PIC switch lowering:
    /// <code>
    ///   cmp idx, N-1 ; ja default          (bound)
    ///   lea base, [rip + table]
    ///   movsxd off, dword [base + idx*4]
    ///   add off, base
    ///   jmp off
    /// </code>
    /// by simulating the straight-line code before the jump symbolically, so register copies and unrelated
    /// instructions in between are handled.
    /// </summary>
    private static (List<ulong> Tables, int? Count)? FindJumpTableShape(Instruction[] insns, int jmpIdx)
    {
        int from = jmpIdx;
        while (from > 0 && jmpIdx - from < 24 && insns[from - 1].FlowControl == FlowControl.Next) from--;

        // Symbolic register values. Kinds: 1 = table base, 2 = table entry, 3 = jump target; Table = 0 means the base
        // came from register Reg whose value is not known here (e.g. a base hoisted out of a loop).
        var sym = new Dictionary<int, (int Kind, ulong Table, int Reg)>();
        var factory = new InstructionInfoFactory();
        for (int i = from; i < jmpIdx; i++)
        {
            var ins = insns[i];
            int dst = ins.Op0Kind == OpKind.Register ? RegMask.IndexOf(ins.Op0Register) : -1;
            (int Kind, ulong Table, int Reg)? value = null;
            if (ins.Mnemonic == Mnemonic.Lea && ins.IsIPRelativeMemoryOperand && ins.Op0Register.IsGPR64())
                value = (1, ins.IPRelativeMemoryAddress, -1);
            else if (ins.Mnemonic == Mnemonic.Mov && ins.Op1Kind == OpKind.Register && ins.Op0Register.IsGPR64())
            {
                int src = RegMask.IndexOf(ins.Op1Register);
                value = sym.TryGetValue(src, out var v) ? v : (1, 0, src);
            }
            else if (ins.Mnemonic == Mnemonic.Movsxd && ins.Op1Kind == OpKind.Memory && ins.MemoryIndexScale == 4 &&
                     ins.MemoryDisplacement64 == 0 && ins.MemoryBase.IsGPR64())
            {
                int b = RegMask.IndexOf(ins.MemoryBase);
                value = sym.TryGetValue(b, out var bv) ? (bv.Kind == 1 ? (2, bv.Table, bv.Reg) : null) : (2, 0, b);
            }
            else if (ins.Mnemonic == Mnemonic.Add && ins.Op1Kind == OpKind.Register && ins.Op0Register.IsGPR64())
            {
                int a = dst, b = RegMask.IndexOf(ins.Op1Register);
                (int Kind, ulong Table, int Reg) x = sym.TryGetValue(a, out var xv) ? xv : (1, 0UL, a);
                (int Kind, ulong Table, int Reg) y = sym.TryGetValue(b, out var yv) ? yv : (1, 0UL, b);
                if (x.Kind == 2 && y.Kind == 1 && x.Table == y.Table && x.Reg == y.Reg) value = (3, x.Table, x.Reg);
                else if (x.Kind == 1 && y.Kind == 2 && x.Table == y.Table && x.Reg == y.Reg) value = (3, y.Table, y.Reg);
            }

            foreach (var ur in factory.GetInfo(ins).GetUsedRegisters())
                if (ur.Access is not (OpAccess.Read or OpAccess.CondRead or OpAccess.NoMemAccess))
                {
                    int w = RegMask.IndexOf(ur.Register);
                    sym.Remove(w);
                    // An unknown register that is overwritten here is no longer "the value it had on entry".
                    foreach (var k in sym.Where(kv => kv.Value.Table == 0 && kv.Value.Reg == w).Select(kv => kv.Key).ToList()) sym.Remove(k);
                    if (w >= 0) sym[w] = (0, 0, -2); // clobbered: neither known nor "entry value"
                }
            if (value is { } val && dst >= 0) sym[dst] = val;
        }
        if (!sym.TryGetValue(RegMask.IndexOf(insns[jmpIdx].Op0Register), out var t) || t.Kind != 3) return null;
        var tables = new List<ulong>();
        if (t.Table != 0) tables.Add(t.Table);
        else
            foreach (var ins in insns)
                if (ins.Mnemonic == Mnemonic.Lea && ins.IsIPRelativeMemoryOperand && ins.Op0Register.IsGPR64() &&
                    RegMask.IndexOf(ins.Op0Register) == t.Reg)
                    tables.Add(ins.IPRelativeMemoryAddress);
        if (tables.Count == 0) return null;

        // Bound: the nearest preceding ja/jae, and the flag producer before it if that is "cmp reg, imm".
        int? count = null;
        for (int i = jmpIdx - 1; i > 0 && i >= jmpIdx - 24; i--)
        {
            var ins = insns[i];
            if (ins.Mnemonic is not (Mnemonic.Ja or Mnemonic.Jae)) continue;
            for (int k = i - 1; k >= 0 && k >= i - 6; k--)
            {
                var cmp = insns[k];
                if (FlagModel.Of(cmp).Defs == Fl.None) continue;
                if (cmp.Mnemonic == Mnemonic.Cmp && cmp.Op0Kind == OpKind.Register && IsImmediate(cmp.Op1Kind))
                {
                    long imm = (long)cmp.GetImmediate(1);
                    count = (int)(ins.Mnemonic == Mnemonic.Ja ? imm + 1 : imm);
                }
                break;
            }
            break;
        }
        return (tables.Distinct().ToList(), count);
    }

    private static List<ulong>? ReadTargets(ulong table, int max, ulong fStart, ulong fEnd, Dictionary<ulong, int> indexOf,
        IGuestMemory memory, bool exact)
    {
        var targets = new List<ulong>(Math.Min(max, 256));
        for (int k = 0; k < max; k++)
        {
            if (!memory.TryReadI32(table + (ulong)(k * 4), out int rel)) return exact ? null : targets;
            ulong t = (ulong)((long)table + rel);
            if (t < fStart || t >= fEnd || !indexOf.ContainsKey(t)) return exact ? null : targets;
            targets.Add(t);
        }
        return targets;
    }

    internal static bool IsImmediate(OpKind k) => k is OpKind.Immediate8 or OpKind.Immediate16 or OpKind.Immediate32 or
        OpKind.Immediate64 or OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64;
}

public sealed class UnsupportedInstructionException(ulong address, string message)
    : Exception($"0x{address:x}: {message}")
{
    public ulong Address { get; } = address;
}
