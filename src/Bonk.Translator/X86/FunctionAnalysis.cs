using Iced.Intel;

namespace Bonk.Translator.X86;

/// <summary>Guest register sets as bit masks: bits 0..15 = GPRs (x86 encoding order), 16..31 = xmm0..15.</summary>
public static class RegMask
{
    public const uint Rax = 1u << 0, Rcx = 1u << 1, Rdx = 1u << 2, Rbx = 1u << 3, Rsp = 1u << 4, Rbp = 1u << 5,
        Rsi = 1u << 6, Rdi = 1u << 7, R8 = 1u << 8, R9 = 1u << 9, R10 = 1u << 10, R11 = 1u << 11;
    public static uint Xmm(int n) => 1u << (16 + n);
    public const uint AllGpr = 0xFFFF, AllXmm = 0xFFFF0000, All = 0xFFFFFFFF;
    /// <summary>SysV argument registers, plus rax (al = vector register count for varargs).</summary>
    public const uint Args = Rdi | Rsi | Rdx | Rcx | R8 | R9 | Rax | 0x00FF0000;
    public const uint CallerSaved = Rax | Rcx | Rdx | Rsi | Rdi | R8 | R9 | R10 | R11 | AllXmm;
    public const uint Returns = Rax | Rdx | (1u << 16) | (1u << 17);

    public static int IndexOf(Register r)
    {
        if (r == Register.None) return -1;
        if (r.IsXMM()) return 16 + (r - Register.XMM0);
        if (r.IsGPR())
        {
            var full = r.GetFullRegister();
            return full >= Register.RAX && full <= Register.R15 ? full - Register.RAX : -1;
        }
        return -1;
    }
}

/// <summary>Per-instruction results of the dataflow analyses needed by the C++ emitter.</summary>
public sealed class FunctionAnalysis
{
    public required FlagEffect[] Flags { get; init; }
    /// <summary>For a flag consumer fused with a unique producer: the producer's instruction index, else -1.</summary>
    public required int[] FusedProducer { get; init; }
    /// <summary>Producers whose operands must be saved for fused consumers.</summary>
    public required bool[] SaveOperands { get; init; }
    /// <summary>Flags live after each instruction that the instruction must write to the flag locals.</summary>
    public required Fl[] MaterializeFlags { get; init; }
    /// <summary>Registers live after each instruction.</summary>
    public required uint[] LiveOut { get; init; }
    /// <summary>Registers possibly written since entry or the last call, before each instruction.</summary>
    public required uint[] DirtyIn { get; init; }
    public required uint LiveIn { get; init; }

    public static FunctionAnalysis Run(GuestFunction fn, bool testMode)
    {
        var insns = fn.Insns;
        int n = insns.Length;
        var flags = new FlagEffect[n];
        for (int i = 0; i < n; i++) flags[i] = FlagModel.Of(insns[i]);

        var (fused, save) = FuseConditions(fn, flags);
        var materialize = FlagLiveness(fn, flags, fused, testMode);

        var use = new uint[n];
        var def = new uint[n];
        var info = new InstructionInfoFactory();
        for (int i = 0; i < n; i++) (use[i], def[i]) = RegEffects(fn, i, info, testMode);
        var (liveOut, liveIn) = RegLiveness(fn, use, def);
        var dirty = Dirty(fn, def);

        return new FunctionAnalysis
        {
            Flags = flags, FusedProducer = fused, SaveOperands = save, MaterializeFlags = materialize,
            LiveOut = liveOut, DirtyIn = dirty, LiveIn = liveIn,
        };
    }

    // ---------------------------------------------------------------------------------------------------------
    // Flags: reaching producers (forward) → fusion decisions; liveness of the flag locals (backward).
    // ---------------------------------------------------------------------------------------------------------
    private const int Unreached = int.MinValue, Multi = -1, Entry = -2;

    private static int Join(int a, int b) => a == Unreached ? b : b == Unreached ? a : a == b ? a : Multi;

    private static (int[] fused, bool[] save) FuseConditions(GuestFunction fn, FlagEffect[] flags)
    {
        var insns = fn.Insns;
        int nb = fn.Blocks.Count;
        // State per block entry: reaching producer for each of the 5 flags.
        var inState = new int[nb][];
        for (int b = 0; b < nb; b++) { inState[b] = new int[5]; Array.Fill(inState[b], Unreached); }
        Array.Fill(inState[0], Entry);

        var work = new Queue<int>();
        var queued = new bool[nb];
        work.Enqueue(0); queued[0] = true;
        var st = new int[5];
        while (work.Count > 0)
        {
            int b = work.Dequeue(); queued[b] = false;
            var blk = fn.Blocks[b];
            Array.Copy(inState[b], st, 5);
            for (int i = blk.First; i <= blk.Last; i++) Transfer(st, flags[i], i);
            foreach (var s in blk.Succs.Append(blk.LandingPadSucc))
            {
                if (s < 0) continue;
                bool changed = false;
                var dst = inState[s];
                for (int f = 0; f < 5; f++)
                {
                    int j = Join(dst[f], st[f]);
                    if (j != dst[f]) { dst[f] = j; changed = true; }
                }
                if (changed && !queued[s]) { work.Enqueue(s); queued[s] = true; }
            }
        }

        var fused = new int[insns.Length];
        Array.Fill(fused, -1);
        var save = new bool[insns.Length];
        foreach (var blk in fn.Blocks)
        {
            Array.Copy(inState[blk.Index], st, 5);
            for (int i = blk.First; i <= blk.Last; i++)
            {
                var fe = flags[i];
                if (fe.Uses != Fl.None)
                {
                    int producer = Unreached;
                    for (int f = 0; f < 5; f++)
                        if (((int)fe.Uses & (1 << f)) != 0)
                            producer = producer == Unreached ? st[f] : (producer == st[f] ? producer : Multi);
                    if (producer >= 0 && FlagModel.IsFusible(flags[producer].Kind) &&
                        (flags[producer].Defs & fe.Uses) == fe.Uses)
                    {
                        fused[i] = producer;
                        save[producer] = true;
                    }
                }
                Transfer(st, fe, i);
            }
        }
        return (fused, save);
    }

    private static void Transfer(int[] st, in FlagEffect fe, int i)
    {
        if (fe.Defs == Fl.None) return;
        for (int f = 0; f < 5; f++)
            if (((int)fe.Defs & (1 << f)) != 0)
                st[f] = fe.MayDef ? Join(st[f], i) : i;
    }

    private static Fl[] FlagLiveness(GuestFunction fn, FlagEffect[] flags, int[] fused, bool testMode)
    {
        var insns = fn.Insns;
        int nb = fn.Blocks.Count;
        var liveIn = new Fl[nb];
        var materialize = new Fl[insns.Length];

        Fl ExitLive(int i) => testMode && insns[i].FlowControl == FlowControl.Return ? Fl.All : Fl.None;
        Fl UsesOf(int i) => fused[i] >= 0 ? Fl.None : flags[i].Uses;

        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int b = nb - 1; b >= 0; b--)
            {
                var blk = fn.Blocks[b];
                Fl live = Fl.None;
                foreach (var s in blk.Succs) live |= liveIn[s];
                if (blk.LandingPadSucc >= 0) live |= liveIn[blk.LandingPadSucc];
                for (int i = blk.Last; i >= blk.First; i--)
                {
                    live |= ExitLive(i);
                    var fe = flags[i];
                    if (!fe.MayDef) live &= ~fe.Defs;
                    live |= UsesOf(i);
                }
                if (live != liveIn[b]) { liveIn[b] = live; changed = true; }
            }
        }
        foreach (var blk in fn.Blocks)
        {
            Fl live = Fl.None;
            foreach (var s in blk.Succs) live |= liveIn[s];
            if (blk.LandingPadSucc >= 0) live |= liveIn[blk.LandingPadSucc];
            for (int i = blk.Last; i >= blk.First; i--)
            {
                live |= ExitLive(i);
                var fe = flags[i];
                materialize[i] = live & fe.Defs;
                if (!fe.MayDef) live &= ~fe.Defs;
                live |= UsesOf(i);
            }
        }
        return materialize;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Registers
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Register uses/defs of one instruction. Conservative: a partial write (8/16-bit GPR, or an xmm write that
    /// keeps some lanes) counts as a use too, so liveness never misses a value that is merged into.
    /// </summary>
    private static (uint use, uint def) RegEffects(GuestFunction fn, int i, InstructionInfoFactory factory, bool testMode)
    {
        var ins = fn.Insns[i];
        switch (ins.FlowControl)
        {
            case FlowControl.Call:
            case FlowControl.IndirectCall:
            {
                uint u = RegMask.Args | RegMask.Rsp | MemRegs(ins);
                if (ins.Op0Kind == OpKind.Register) u |= Bit(ins.Op0Register);
                return (u, RegMask.CallerSaved);
            }
            case FlowControl.Return:
                return (testMode ? RegMask.All : RegMask.Returns | RegMask.Rsp, 0);
            case FlowControl.UnconditionalBranch when ins.Op0Kind == OpKind.NearBranch64 && !fn.Contains(ins.NearBranchTarget):
            case FlowControl.ConditionalBranch when ins.Op0Kind == OpKind.NearBranch64 && !fn.Contains(ins.NearBranchTarget):
                return (testMode ? RegMask.All : RegMask.Args | RegMask.Rsp, 0);
            case FlowControl.IndirectBranch:
            {
                uint u = MemRegs(ins) | (ins.Op0Kind == OpKind.Register ? Bit(ins.Op0Register) : 0);
                if (!fn.JumpTables.ContainsKey(i)) u |= testMode ? RegMask.All : RegMask.Args | RegMask.Rsp;
                return (u, 0);
            }
        }

        uint use = 0, def = 0;
        var info = factory.GetInfo(ins);
        foreach (var ur in info.GetUsedRegisters())
        {
            int idx = RegMask.IndexOf(ur.Register);
            if (idx < 0) continue;
            uint bit = 1u << idx;
            switch (ur.Access)
            {
                case OpAccess.Read:
                case OpAccess.CondRead:
                    use |= bit;
                    break;
                case OpAccess.Write:
                    def |= bit;
                    if (IsPartialWrite(ins, ur.Register)) use |= bit;
                    break;
                default: // ReadWrite, CondWrite, ReadCondWrite
                    use |= bit;
                    def |= bit;
                    break;
            }
        }
        return (use, def);
    }

    private static uint Bit(Register r) { int i = RegMask.IndexOf(r); return i < 0 ? 0 : 1u << i; }

    private static uint MemRegs(in Instruction ins)
    {
        uint m = 0;
        for (int k = 0; k < ins.OpCount; k++)
            if (ins.GetOpKind(k) == OpKind.Memory)
                m |= Bit(ins.MemoryBase) | Bit(ins.MemoryIndex);
        return m;
    }

    private static bool IsPartialWrite(in Instruction ins, Register r)
    {
        if (r.IsGPR8() || r.IsGPR16()) return true;
        if (!r.IsXMM()) return false;
        // xmm writes that replace all 128 bits without reading the destination.
        switch (ins.Mnemonic)
        {
            case Mnemonic.Movaps: case Mnemonic.Movups: case Mnemonic.Movapd: case Mnemonic.Movupd:
            case Mnemonic.Movdqa: case Mnemonic.Movdqu: case Mnemonic.Movd: case Mnemonic.Movq:
            case Mnemonic.Pshufd: case Mnemonic.Cvtps2pd: case Mnemonic.Cvtpd2ps: case Mnemonic.Cvttps2dq:
            case Mnemonic.Cvtdq2ps: case Mnemonic.Cvtdq2pd: case Mnemonic.Cvttpd2dq:
                return false;
            case Mnemonic.Movss: case Mnemonic.Movsd:
                return ins.Op1Kind != OpKind.Memory; // load form zeroes the upper lanes
            default:
                return true;
        }
    }

    private static (uint[] liveOut, uint liveIn) RegLiveness(GuestFunction fn, uint[] use, uint[] def)
    {
        int nb = fn.Blocks.Count;
        var blockIn = new uint[nb];
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int b = nb - 1; b >= 0; b--)
            {
                var blk = fn.Blocks[b];
                uint live = 0;
                foreach (var s in blk.Succs) live |= blockIn[s];
                if (blk.LandingPadSucc >= 0) live |= blockIn[blk.LandingPadSucc];
                for (int i = blk.Last; i >= blk.First; i--) live = (live & ~def[i]) | use[i];
                if (live != blockIn[b]) { blockIn[b] = live; changed = true; }
            }
        }
        var liveOut = new uint[fn.Insns.Length];
        foreach (var blk in fn.Blocks)
        {
            uint live = 0;
            foreach (var s in blk.Succs) live |= blockIn[s];
            if (blk.LandingPadSucc >= 0) live |= blockIn[blk.LandingPadSucc];
            for (int i = blk.Last; i >= blk.First; i--)
            {
                liveOut[i] = live;
                live = (live & ~def[i]) | use[i];
            }
        }
        return (liveOut, blockIn[0]);
    }

    /// <summary>Forward may-analysis: registers written since function entry or since the last call.</summary>
    private static uint[] Dirty(GuestFunction fn, uint[] def)
    {
        var insns = fn.Insns;
        int nb = fn.Blocks.Count;
        var blockIn = new uint[nb];
        var reached = new bool[nb];
        reached[0] = true;
        var dirtyIn = new uint[insns.Length];
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int b = 0; b < nb; b++)
            {
                if (!reached[b]) continue;
                var blk = fn.Blocks[b];
                uint d = blockIn[b];
                for (int i = blk.First; i <= blk.Last; i++)
                {
                    dirtyIn[i] = d;
                    d = IsCall(insns[i]) ? 0 : d | def[i];
                }
                void Flow(int s, uint v)
                {
                    if (s < 0) return;
                    uint merged = blockIn[s] | v;
                    if (!reached[s] || merged != blockIn[s]) { blockIn[s] = merged; reached[s] = true; changed = true; }
                }
                foreach (var s in blk.Succs) Flow(s, d);
                // The catch handler sets rax (exception token) and rdx (selector) before entering the landing pad.
                Flow(blk.LandingPadSucc, d | RegMask.Rax | RegMask.Rdx);
            }
        }
        return dirtyIn;
    }

    private static bool IsCall(in Instruction ins) => ins.FlowControl is FlowControl.Call or FlowControl.IndirectCall;
}
