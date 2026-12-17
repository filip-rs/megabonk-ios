using System.Globalization;
using System.Text;
using Bonk.Elf;
using Iced.Intel;

namespace Bonk.Translator.X86;

/// <summary>What the emitter needs to know about the world outside the function being translated.</summary>
public interface ITranslationEnv
{
    /// <summary>C++ expression (u64) for the host address of guest virtual address <paramref name="va"/>.</summary>
    string Address(ulong va);

    /// <summary>C++ function (taking BonkCpu*) for a direct call/jump target outside the function; null = dispatch by address.</summary>
    string? DirectTarget(ulong va);

    /// <summary>C++ function for a call/jump through the GOT slot at <paramref name="slot"/>; null = load the slot and dispatch.</summary>
    string? GotTarget(ulong slot);

    /// <summary>C++ catch-clause declaration for a std::type_info name (e.g. "Il2CppExceptionWrapper&amp;"); null = unsupported.</summary>
    string? CatchType(string typeInfo);
}

public sealed record TranslateOptions
{
    /// <summary>
    /// Test mode: every register is loaded at entry and stored at exit, flags are stored to cpu->rflags at exit, and
    /// calls exchange every register through the BonkCpu. Used by the differential tests.
    /// </summary>
    public bool TestMode { get; init; }

    /// <summary>Emit the original instruction as a comment above its translation.</summary>
    public bool Comments { get; init; } = true;
}

public sealed record TranslatedFunction(string Name, string Code, IReadOnlyCollection<string> Callees);

public static class CppEmitter
{
    public static string NameOf(ulong va) => "f_" + va.ToString("x", CultureInfo.InvariantCulture);

    public static TranslatedFunction Translate(GuestFunction fn, ITranslationEnv env, TranslateOptions? options = null) =>
        new FnEmitter(fn, env, options ?? new TranslateOptions()).Run();
}

internal sealed class FnEmitter
{
    private static readonly string[] GprNames =
        ["rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15"];

    private readonly GuestFunction _fn;
    private readonly ITranslationEnv _env;
    private readonly TranslateOptions _opt;
    private readonly StringBuilder _b = new();
    private readonly HashSet<string> _callees = new(StringComparer.Ordinal);
    private readonly SortedDictionary<int, string> _temps = new();
    private readonly Formatter _fmt;
    private FunctionAnalysis _an = null!;
    private uint _usedRegs;
    private Fl _usedFlags;
    private int _i;
    private Instruction _ins;

    public FnEmitter(GuestFunction fn, ITranslationEnv env, TranslateOptions opt)
    {
        _fn = fn;
        _env = env;
        _opt = opt;
        _fmt = new IntelFormatter();
        _fmt.Options.FirstOperandCharIndex = 0;
        _fmt.Options.HexPrefix = "0x";
        _fmt.Options.HexSuffix = "";
    }

    public TranslatedFunction Run()
    {
        _an = FunctionAnalysis.Run(_fn, _opt.TestMode);
        var name = CppEmitter.NameOf(_fn.Start);

        foreach (var blk in _fn.Blocks)
        {
            L($"L_{blk.Address:x}:;");
            for (_i = blk.First; _i <= blk.Last; _i++)
            {
                _ins = _fn.Insns[_i];
                if (_opt.Comments)
                {
                    var o = new StringOutput();
                    _fmt.Format(_ins, o);
                    L($"  // {_ins.IP:x}: {o.ToStringAndReset()}");
                }
                EmitInstruction();
            }
            // Falling off the end of the last block (no ret/jmp) cannot happen in compiler output.
            var last = _fn.Insns[blk.Last];
            if (blk.Index == _fn.Blocks.Count - 1 && FallsThrough(last))
                L($"  bonk_bad_jump(cpu, 0x{last.IP:x}ull, {_env.Address(last.NextIP)});");
        }

        var head = new StringBuilder();
        head.Append("extern \"C\" void ").Append(name).Append("(BonkCpu* cpu)\n{\n");
        var gprDecl = Enumerable.Range(0, 16).Where(r => (_usedRegs & (1u << r)) != 0).Select(r => GprNames[r] + " = 0").ToList();
        if (gprDecl.Count > 0) head.Append("  u64 ").Append(string.Join(", ", gprDecl)).Append(";\n");
        var xmmDecl = Enumerable.Range(0, 16).Where(r => (_usedRegs & RegMask.Xmm(r)) != 0).Select(r => $"x{r} = {{}}").ToList();
        if (xmmDecl.Count > 0) head.Append("  u32x4 ").Append(string.Join(", ", xmmDecl)).Append(";\n");
        var flagDecl = new[] { (Fl.CF, "cf"), (Fl.PF, "pf"), (Fl.ZF, "zf"), (Fl.SF, "sf"), (Fl.OF, "of") }
            .Where(f => (_usedFlags & f.Item1) != 0).Select(f => f.Item2 + " = 0").ToList();
        if (flagDecl.Count > 0) head.Append("  bool ").Append(string.Join(", ", flagDecl)).Append(";\n");
        foreach (var (_, decl) in _temps) head.Append("  ").Append(decl).Append('\n');

        // Entry: load live-in registers. Callee-saved registers keep their (irrelevant) zero: the caller holds its own
        // copies, so a callee only ever saves and restores them.
        uint load = _opt.TestMode ? RegMask.All : _an.LiveIn & (RegMask.CallerSaved | RegMask.Rsp);
        load |= RegMask.Rsp;
        load &= _usedRegs | RegMask.Rsp;
        if ((_usedRegs & RegMask.Rsp) == 0) load &= ~RegMask.Rsp;
        for (int r = 0; r < 16; r++)
            if ((load & (1u << r)) != 0) head.Append($"  {GprNames[r]} = cpu->gpr[{r}];\n");
        for (int r = 0; r < 16; r++)
            if ((load & RegMask.Xmm(r)) != 0) head.Append($"  x{r} = cpu->xmm[{r}];\n");
        if (_opt.TestMode)
        {
            foreach (var (bit, fl, pos) in new[] { (Fl.CF, "cf", 0), (Fl.PF, "pf", 2), (Fl.ZF, "zf", 6), (Fl.SF, "sf", 7), (Fl.OF, "of", 11) })
                if ((_usedFlags & bit) != 0) head.Append($"  {fl} = (cpu->rflags >> {pos}) & 1;\n");
        }

        head.Append(_b).Append("}\n");
        return new TranslatedFunction(name, head.ToString(), _callees);
    }

    private static bool FallsThrough(in Instruction ins) => ins.FlowControl is not (FlowControl.UnconditionalBranch or
        FlowControl.IndirectBranch or FlowControl.Return or FlowControl.Interrupt or FlowControl.Exception);

    // =============================================================================================================
    // Output helpers
    // =============================================================================================================
    private void L(string s) => _b.Append(s).Append('\n');
    private void S(string s) => _b.Append("  ").Append(s).Append('\n');

    private UnsupportedInstructionException Unsupported(string why = "unsupported instruction")
    {
        var o = new StringOutput();
        _fmt.Format(_ins, o);
        return new UnsupportedInstructionException(_ins.IP, $"{why}: {o.ToStringAndReset()}");
    }

    private static string U(int w) => w switch { 8 => "u8", 16 => "u16", 32 => "u32", 64 => "u64", _ => throw new ArgumentException($"width {w}") };
    private static string I(int w) => w switch { 8 => "i8", 16 => "i16", 32 => "i32", 64 => "i64", _ => throw new ArgumentException($"width {w}") };
    private static string Hex(ulong v) => "0x" + v.ToString("x", CultureInfo.InvariantCulture) + "ull";
    private static string SignBit(int w) => Hex(1UL << (w - 1));

    private string Gpr(int idx) { _usedRegs |= 1u << idx; return GprNames[idx]; }
    private string Gpr(Register r) => Gpr(r.GetFullRegister() - Register.RAX);
    private string Xmm(Register r) { int n = r - Register.XMM0; _usedRegs |= RegMask.Xmm(n); return "x" + n; }
    private string Xmm(int n) { _usedRegs |= RegMask.Xmm(n); return "x" + n; }

    private static bool IsHigh8(Register r) => r is Register.AH or Register.CH or Register.DH or Register.BH;

    private int OpWidth(int op)
    {
        var k = _ins.GetOpKind(op);
        if (k == OpKind.Register) return _ins.GetOpRegister(op).GetSize() * 8;
        if (k == OpKind.Memory) return _ins.MemorySize.GetSize() * 8;
        return FlagModel.Width(_ins);
    }

    private string Addr()
    {
        if (_ins.MemorySegment is Register.FS or Register.GS) throw Unsupported("fs/gs segment");
        if (_ins.IsIPRelativeMemoryOperand) return _env.Address(_ins.IPRelativeMemoryAddress);
        var parts = new List<string>(3);
        bool addr32 = false;
        if (_ins.MemoryBase != Register.None)
        {
            parts.Add(Gpr(_ins.MemoryBase));
            addr32 |= _ins.MemoryBase.GetSize() == 4;
        }
        if (_ins.MemoryIndex != Register.None)
        {
            if (!_ins.MemoryIndex.IsGPR()) throw Unsupported("vector index");
            var idx = Gpr(_ins.MemoryIndex);
            parts.Add(_ins.MemoryIndexScale == 1 ? idx : $"{idx} * {_ins.MemoryIndexScale}");
            addr32 |= _ins.MemoryIndex.GetSize() == 4;
        }
        long disp = (long)_ins.MemoryDisplacement64;
        string s = parts.Count == 0 ? Hex((ulong)disp) : string.Join(" + ", parts);
        if (parts.Count > 0 && disp != 0)
            s += disp < 0 ? $" - {Hex((ulong)(-disp))}" : $" + {Hex((ulong)disp)}";
        return addr32 ? $"(u64)(u32)({s})" : (parts.Count == 1 && disp == 0 ? s : $"({s})");
    }

    /// <summary>Reads integer operand <paramref name="op"/> as an expression of type u{w}.</summary>
    private string Rd(int op, int w = 0)
    {
        if (w == 0) w = OpWidth(op);
        switch (_ins.GetOpKind(op))
        {
            case OpKind.Register:
            {
                var r = _ins.GetOpRegister(op);
                if (r.IsXMM()) throw Unsupported("xmm operand in integer context");
                var full = Gpr(r);
                if (IsHigh8(r)) return $"(u8)({full} >> 8)";
                int rw = r.GetSize() * 8;
                return rw == 64 && w == 64 ? full : $"({U(Math.Min(w, rw))}){full}";
            }
            case OpKind.Memory:
                return w switch { 8 => $"ld8({Addr()})", 16 => $"ld16({Addr()})", 32 => $"ld32({Addr()})", 64 => $"ld64({Addr()})", _ => throw Unsupported("memory width") };
            default:
                if (GuestFunction.IsImmediate(_ins.GetOpKind(op)))
                {
                    ulong v = _ins.GetImmediate(op);
                    if (w < 64) v &= (1UL << w) - 1;
                    return $"({U(w)}){Hex(v)}";
                }
                throw Unsupported("operand kind " + _ins.GetOpKind(op));
        }
    }

    /// <summary>Statement writing <paramref name="value"/> to integer operand <paramref name="op"/>.</summary>
    private string Wr(int op, string value)
    {
        switch (_ins.GetOpKind(op))
        {
            case OpKind.Register:
            {
                var r = _ins.GetOpRegister(op);
                var full = Gpr(r);
                if (IsHigh8(r)) return $"{full} = ({full} & ~0xff00ull) | ((u64)(u8)({value}) << 8);";
                return (r.GetSize() * 8) switch
                {
                    64 => $"{full} = (u64)({value});",
                    32 => $"{full} = (u32)({value});",
                    16 => $"{full} = ({full} & ~0xffffull) | (u16)({value});",
                    _ => $"{full} = ({full} & ~0xffull) | (u8)({value});",
                };
            }
            case OpKind.Memory:
            {
                int w = _ins.MemorySize.GetSize() * 8;
                return $"st{w}({Addr()}, ({U(w)})({value}));";
            }
            default:
                throw Unsupported("write to operand kind " + _ins.GetOpKind(op));
        }
    }

    // =============================================================================================================
    // Flags
    // =============================================================================================================
    private static readonly (Fl Flag, string Name)[] FlagNames = [(Fl.CF, "cf"), (Fl.PF, "pf"), (Fl.ZF, "zf"), (Fl.SF, "sf"), (Fl.OF, "of")];

    private string FlagLocal(Fl f)
    {
        _usedFlags |= f;
        return FlagNames.First(x => x.Flag == f).Name;
    }

    /// <summary>Writes the flags the analysis says must be materialized at this instruction.</summary>
    private void Materialize(Func<Fl, string> expr)
    {
        var m = _an.MaterializeFlags[_i];
        foreach (var (f, _) in FlagNames)
            if ((m & f) != 0) S($"{FlagLocal(f)} = {expr(f)};");
    }

    /// <summary>Per-flag expression of a fusible producer kind, in terms of operand expressions a, b and result r.</summary>
    private static string KindFlag(FlagKind kind, Fl f, int w, string a, string b, string r)
    {
        string u = U(w), s = I(w);
        switch (kind)
        {
            case FlagKind.Sub:
                return f switch
                {
                    Fl.CF => $"{a} < {b}",
                    Fl.ZF => $"{a} == {b}",
                    Fl.SF => $"({s}){r} < 0",
                    Fl.OF => $"({s})(({a} ^ {b}) & ({a} ^ {r})) < 0",
                    _ => $"bonk_pf({r})",
                };
            case FlagKind.Add:
                return f switch
                {
                    Fl.CF => $"{r} < {a}",
                    Fl.ZF => $"{r} == 0",
                    Fl.SF => $"({s}){r} < 0",
                    Fl.OF => $"({s})(({a} ^ {r}) & ({b} ^ {r})) < 0",
                    _ => $"bonk_pf({r})",
                };
            case FlagKind.Logic:
                return f switch
                {
                    Fl.CF or Fl.OF => "false",
                    Fl.ZF => $"{r} == 0",
                    Fl.SF => $"({s}){r} < 0",
                    _ => $"bonk_pf({r})",
                };
            case FlagKind.Inc:
            case FlagKind.Dec:
                return f switch
                {
                    Fl.OF => kind == FlagKind.Inc ? $"{r} == ({u}){SignBit(w)}" : $"{r} == ({u})({SignBit(w)} - 1)",
                    Fl.ZF => $"{r} == 0",
                    Fl.SF => $"({s}){r} < 0",
                    Fl.PF => $"bonk_pf({r})",
                    _ => throw new InvalidOperationException("inc/dec do not define CF"),
                };
            case FlagKind.Neg:
                return f switch
                {
                    Fl.CF => $"{a} != 0",
                    Fl.OF => $"{a} == ({u}){SignBit(w)}",
                    Fl.ZF => $"{a} == 0",
                    Fl.SF => $"({s}){r} < 0",
                    _ => $"bonk_pf({r})",
                };
            case FlagKind.UcomiF32:
            case FlagKind.UcomiF64:
                return f switch
                {
                    Fl.ZF => $"!({a} < {b} || {a} > {b})",
                    Fl.PF => $"__builtin_isunordered({a}, {b})",
                    Fl.CF => $"!({a} >= {b})",
                    _ => "false",
                };
            default:
                throw new InvalidOperationException("opaque producer");
        }
    }

    /// <summary>Saved-operand expressions of fused producer p: (a, b, r).</summary>
    private (string a, string b, string r) ProducerOperands(int p)
    {
        var fe = _an.Flags[p];
        string u = U(fe.Width);
        string ta = $"ta_{p}", tb = $"tb_{p}";
        switch (fe.Kind)
        {
            case FlagKind.Sub: return ($"({u}){ta}", $"({u}){tb}", $"({u})({ta} - {tb})");
            case FlagKind.Add: return ($"({u}){ta}", $"({u}){tb}", $"({u})({ta} + {tb})");
            case FlagKind.Logic or FlagKind.Inc or FlagKind.Dec: return ("", "", $"({u}){ta}");
            case FlagKind.Neg: return ($"({u}){ta}", "", $"({u})(0 - {ta})");
            case FlagKind.UcomiF32 or FlagKind.UcomiF64: return (ta, tb, "");
            default: throw new InvalidOperationException();
        }
    }

    private void DeclareTemps(int p)
    {
        var fe = _an.Flags[p];
        _temps[p] = fe.Kind switch
        {
            FlagKind.UcomiF32 => $"float ta_{p} = 0, tb_{p} = 0;",
            FlagKind.UcomiF64 => $"double ta_{p} = 0, tb_{p} = 0;",
            FlagKind.Sub or FlagKind.Add => $"u64 ta_{p} = 0, tb_{p} = 0;",
            _ => $"u64 ta_{p} = 0;",
        };
    }

    /// <summary>Flag bookkeeping for a fusible producer: save operands for fused consumers, materialize live flags.</summary>
    private void Produce(string a, string b, string r)
    {
        var fe = _an.Flags[_i];
        if (_an.SaveOperands[_i])
        {
            DeclareTemps(_i);
            switch (fe.Kind)
            {
                case FlagKind.Sub or FlagKind.Add or FlagKind.UcomiF32 or FlagKind.UcomiF64:
                    S($"ta_{_i} = {a}; tb_{_i} = {b};");
                    break;
                case FlagKind.Neg:
                    S($"ta_{_i} = {a};");
                    break;
                default:
                    S($"ta_{_i} = {r};");
                    break;
            }
        }
        Materialize(f => KindFlag(fe.Kind, f, fe.Width, a, b, r));
    }

    /// <summary>C++ boolean expression for condition <paramref name="cc"/> as seen by the current instruction.</summary>
    private string Cond(ConditionCode cc)
    {
        int p = _an.FusedProducer[_i];
        if (p >= 0) return FusedCond(p, cc);
        string F(Fl f) => FlagLocal(f);
        return cc switch
        {
            ConditionCode.o => F(Fl.OF),
            ConditionCode.no => $"!{F(Fl.OF)}",
            ConditionCode.b => F(Fl.CF),
            ConditionCode.ae => $"!{F(Fl.CF)}",
            ConditionCode.e => F(Fl.ZF),
            ConditionCode.ne => $"!{F(Fl.ZF)}",
            ConditionCode.be => $"({F(Fl.CF)} || {F(Fl.ZF)})",
            ConditionCode.a => $"(!{F(Fl.CF)} && !{F(Fl.ZF)})",
            ConditionCode.s => F(Fl.SF),
            ConditionCode.ns => $"!{F(Fl.SF)}",
            ConditionCode.p => F(Fl.PF),
            ConditionCode.np => $"!{F(Fl.PF)}",
            ConditionCode.l => $"({F(Fl.SF)} != {F(Fl.OF)})",
            ConditionCode.ge => $"({F(Fl.SF)} == {F(Fl.OF)})",
            ConditionCode.le => $"({F(Fl.ZF)} || {F(Fl.SF)} != {F(Fl.OF)})",
            ConditionCode.g => $"(!{F(Fl.ZF)} && {F(Fl.SF)} == {F(Fl.OF)})",
            _ => throw Unsupported("condition"),
        };
    }

    private string FusedCond(int p, ConditionCode cc)
    {
        var fe = _an.Flags[p];
        var (a, b, r) = ProducerOperands(p);
        string s = I(fe.Width);
        if (fe.Kind == FlagKind.Sub)
        {
            switch (cc)
            {
                case ConditionCode.e: return $"({a} == {b})";
                case ConditionCode.ne: return $"({a} != {b})";
                case ConditionCode.b: return $"({a} < {b})";
                case ConditionCode.ae: return $"({a} >= {b})";
                case ConditionCode.be: return $"({a} <= {b})";
                case ConditionCode.a: return $"({a} > {b})";
                case ConditionCode.l: return $"(({s}){a} < ({s}){b})";
                case ConditionCode.ge: return $"(({s}){a} >= ({s}){b})";
                case ConditionCode.le: return $"(({s}){a} <= ({s}){b})";
                case ConditionCode.g: return $"(({s}){a} > ({s}){b})";
            }
        }
        else if (fe.Kind == FlagKind.Logic)
        {
            switch (cc)
            {
                case ConditionCode.e or ConditionCode.be: return $"({r} == 0)";
                case ConditionCode.ne or ConditionCode.a: return $"({r} != 0)";
                case ConditionCode.s or ConditionCode.l: return $"(({s}){r} < 0)";
                case ConditionCode.ns or ConditionCode.ge: return $"(({s}){r} >= 0)";
                case ConditionCode.le: return $"(({s}){r} <= 0)";
                case ConditionCode.g: return $"(({s}){r} > 0)";
                case ConditionCode.b or ConditionCode.o: return "false";
                case ConditionCode.ae or ConditionCode.no: return "true";
            }
        }
        else if (fe.Kind is FlagKind.UcomiF32 or FlagKind.UcomiF64)
        {
            switch (cc)
            {
                case ConditionCode.a: return $"({a} > {b})";
                case ConditionCode.ae: return $"({a} >= {b})";
                case ConditionCode.b: return $"!({a} >= {b})";
                case ConditionCode.be: return $"!({a} > {b})";
            }
        }
        string K(Fl f) => "(" + KindFlag(fe.Kind, f, fe.Width, a, b, r) + ")";
        return cc switch
        {
            ConditionCode.o => K(Fl.OF),
            ConditionCode.no => $"!{K(Fl.OF)}",
            ConditionCode.b => K(Fl.CF),
            ConditionCode.ae => $"!{K(Fl.CF)}",
            ConditionCode.e => K(Fl.ZF),
            ConditionCode.ne => $"!{K(Fl.ZF)}",
            ConditionCode.be => $"({K(Fl.CF)} || {K(Fl.ZF)})",
            ConditionCode.a => $"(!{K(Fl.CF)} && !{K(Fl.ZF)})",
            ConditionCode.s => K(Fl.SF),
            ConditionCode.ns => $"!{K(Fl.SF)}",
            ConditionCode.p => K(Fl.PF),
            ConditionCode.np => $"!{K(Fl.PF)}",
            ConditionCode.l => $"({K(Fl.SF)} != {K(Fl.OF)})",
            ConditionCode.ge => $"({K(Fl.SF)} == {K(Fl.OF)})",
            ConditionCode.le => $"({K(Fl.ZF)} || {K(Fl.SF)} != {K(Fl.OF)})",
            ConditionCode.g => $"(!{K(Fl.ZF)} && {K(Fl.SF)} == {K(Fl.OF)})",
            _ => throw Unsupported("condition"),
        };
    }

    // =============================================================================================================
    // Instructions
    // =============================================================================================================
    private void EmitInstruction()
    {
        if (_ins.HasLockPrefix) throw Unsupported("lock prefix");
        if (_ins.HasRepPrefix || _ins.HasRepnePrefix)
        {
            if (_ins.Code == Code.Movsq_m64_m64 && _ins.HasRepPrefix)
            {
                Gpr(6); Gpr(7); Gpr(1);
                S("bonk_rep_movsq(rdi, rsi, rcx);");
                return;
            }
            throw Unsupported("rep prefix");
        }

        if (_ins.ConditionCode != ConditionCode.None && _ins.Mnemonic != Mnemonic.Cmpsd)
        {
            EmitConditional();
            return;
        }

        switch (_ins.Mnemonic)
        {
            case Mnemonic.Nop:
            case Mnemonic.Endbr64:
            case Mnemonic.Pause:
                return;
            case Mnemonic.Int3:
            case Mnemonic.Ud2:
            case Mnemonic.Hlt:
                S("__builtin_trap();");
                return;

            case Mnemonic.Mov:
                S(Wr(0, Rd(1, OpWidth(0))));
                return;
            case Mnemonic.Movzx:
                S(Wr(0, $"({U(OpWidth(0))}){Rd(1)}"));
                return;
            case Mnemonic.Movsx:
            case Mnemonic.Movsxd:
            {
                int wd = OpWidth(0), ws = OpWidth(1);
                S(Wr(0, $"({U(wd)})({I(wd)})({I(ws)}){Rd(1)}"));
                return;
            }
            case Mnemonic.Lea:
                S(Wr(0, Addr()));
                return;
            case Mnemonic.Push:
            {
                if (OpWidth(0) != 64 && _ins.Op0Kind != OpKind.Immediate8to64 && _ins.Op0Kind != OpKind.Immediate32to64)
                    throw Unsupported("non-64-bit push");
                var rsp = Gpr(4);
                S($"{{ u64 t = {Rd(0, 64)}; {rsp} -= 8; st64({rsp}, t); }}");
                return;
            }
            case Mnemonic.Pop:
            {
                if (OpWidth(0) != 64) throw Unsupported("non-64-bit pop");
                var rsp = Gpr(4);
                S($"{{ u64 t = ld64({rsp}); {rsp} += 8; {Wr(0, "t")} }}");
                return;
            }
            case Mnemonic.Cdqe:
                S($"{Gpr(0)} = (u64)(i64)(i32)(u32){Gpr(0)};");
                return;
            case Mnemonic.Cwde:
                S($"{Gpr(0)} = (u32)(i32)(i16)(u16){Gpr(0)};");
                return;
            case Mnemonic.Cdq:
                S($"{Gpr(2)} = (u32)((i32)(u32){Gpr(0)} >> 31);");
                return;
            case Mnemonic.Cqo:
                S($"{Gpr(2)} = (u64)((i64){Gpr(0)} >> 63);");
                return;
            case Mnemonic.Bswap:
            {
                int w = OpWidth(0);
                S(Wr(0, $"bonk_bswap{w}({Rd(0)})"));
                return;
            }
            case Mnemonic.Not:
            {
                int w = OpWidth(0);
                S(Wr(0, $"({U(w)})~{Rd(0)}"));
                return;
            }

            case Mnemonic.Add:
            case Mnemonic.Sub:
            case Mnemonic.And:
            case Mnemonic.Or:
            case Mnemonic.Xor:
            case Mnemonic.Cmp:
            case Mnemonic.Test:
                EmitAlu();
                return;
            case Mnemonic.Adc:
            case Mnemonic.Sbb:
                EmitAdcSbb();
                return;
            case Mnemonic.Inc:
            case Mnemonic.Dec:
            case Mnemonic.Neg:
                EmitUnary();
                return;

            case Mnemonic.Shl:
            case Mnemonic.Shr:
            case Mnemonic.Sar:
            case Mnemonic.Rol:
            case Mnemonic.Ror:
                EmitShift();
                return;
            case Mnemonic.Shld:
            case Mnemonic.Shrd:
                EmitDoubleShift();
                return;
            case Mnemonic.Bt:
            case Mnemonic.Bts:
            case Mnemonic.Btr:
            case Mnemonic.Btc:
                EmitBitTest();
                return;
            case Mnemonic.Mul:
            case Mnemonic.Imul:
                EmitMul();
                return;
            case Mnemonic.Div:
            case Mnemonic.Idiv:
                EmitDiv();
                return;

            case Mnemonic.Jmp:
                EmitJmp();
                return;
            case Mnemonic.Call:
                EmitCall();
                return;
            case Mnemonic.Ret:
                if (_ins.OpCount != 0) throw Unsupported("ret imm16");
                EmitReturn();
                return;
        }

        if (TryEmitSse()) return;
        throw Unsupported();
    }

    private void EmitConditional()
    {
        var cc = _ins.ConditionCode;
        switch (_ins.Mnemonic)
        {
            case Mnemonic.Seta: case Mnemonic.Setae: case Mnemonic.Setb: case Mnemonic.Setbe: case Mnemonic.Sete:
            case Mnemonic.Setg: case Mnemonic.Setge: case Mnemonic.Setl: case Mnemonic.Setle: case Mnemonic.Setne:
            case Mnemonic.Setno: case Mnemonic.Setnp: case Mnemonic.Setns: case Mnemonic.Seto: case Mnemonic.Setp:
            case Mnemonic.Sets:
                S(Wr(0, $"(u8){Cond(cc)}"));
                return;
            case Mnemonic.Cmova: case Mnemonic.Cmovae: case Mnemonic.Cmovb: case Mnemonic.Cmovbe: case Mnemonic.Cmove:
            case Mnemonic.Cmovg: case Mnemonic.Cmovge: case Mnemonic.Cmovl: case Mnemonic.Cmovle: case Mnemonic.Cmovne:
            case Mnemonic.Cmovno: case Mnemonic.Cmovnp: case Mnemonic.Cmovns: case Mnemonic.Cmovo: case Mnemonic.Cmovp:
            case Mnemonic.Cmovs:
            {
                // The source is read even when the condition is false, and a 32-bit destination is always
                // zero-extended.
                int w = OpWidth(0);
                S($"{{ {U(w)} s = {Rd(1)}; {U(w)} d = {Rd(0)}; {Wr(0, $"{Cond(cc)} ? s : d")} }}");
                return;
            }
        }
        if (_ins.FlowControl == FlowControl.ConditionalBranch && _ins.Op0Kind == OpKind.NearBranch64)
        {
            ulong t = _ins.NearBranchTarget;
            if (_fn.Contains(t))
            {
                S($"if ({Cond(cc)}) goto L_{t:x};");
            }
            else
            {
                S($"if ({Cond(cc)}) {{");
                EmitTailCallDirect(t);
                S("}");
            }
            return;
        }
        throw Unsupported();
    }

    private void EmitAlu()
    {
        int w = OpWidth(0);
        string u = U(w);
        var m = _ins.Mnemonic;
        string op = m switch
        {
            Mnemonic.Add => "+",
            Mnemonic.Sub or Mnemonic.Cmp => "-",
            Mnemonic.And or Mnemonic.Test => "&",
            Mnemonic.Or => "|",
            _ => "^",
        };
        bool zeroIdiom = m is Mnemonic.Xor or Mnemonic.Sub && _ins.Op0Kind == OpKind.Register &&
                         _ins.Op1Kind == OpKind.Register && _ins.Op0Register == _ins.Op1Register;
        S("{");
        if (zeroIdiom) S($"  {u} a = 0, b = 0, r = 0;");
        else S($"  {u} a = {Rd(0)}, b = {Rd(1, w)}, r = ({u})(a {op} b);");
        if (m is not (Mnemonic.Cmp or Mnemonic.Test)) S("  " + Wr(0, "r"));
        Produce("a", "b", "r");
        S("}");
    }

    private void EmitAdcSbb()
    {
        int w = OpWidth(0);
        string u = U(w), s = I(w);
        bool adc = _ins.Mnemonic == Mnemonic.Adc;
        S("{");
        S($"  {u} a = {Rd(0)}, b = {Rd(1, w)}; bool c = {Cond(ConditionCode.b)};");
        S(adc ? $"  {u} r = ({u})(a + b + c);" : $"  {u} r = ({u})(a - b - c);");
        S("  " + Wr(0, "r"));
        Materialize(f => f switch
        {
            Fl.CF => adc ? "(r < a) || (c && r == a)" : "(a < b) || (c && a == b)",
            Fl.OF => adc ? $"({s})((a ^ r) & (b ^ r)) < 0" : $"({s})((a ^ b) & (a ^ r)) < 0",
            Fl.ZF => "r == 0",
            Fl.SF => $"({s})r < 0",
            _ => "bonk_pf(r)",
        });
        S("}");
    }

    private void EmitUnary()
    {
        int w = OpWidth(0);
        string u = U(w);
        S("{");
        switch (_ins.Mnemonic)
        {
            case Mnemonic.Inc: S($"  {u} a = {Rd(0)}, r = ({u})(a + 1);"); break;
            case Mnemonic.Dec: S($"  {u} a = {Rd(0)}, r = ({u})(a - 1);"); break;
            default: S($"  {u} a = {Rd(0)}, r = ({u})(0 - a);"); break;
        }
        S("  " + Wr(0, "r"));
        Produce("a", "", "r");
        S("}");
    }

    private void EmitShift()
    {
        int w = OpWidth(0);
        string u = U(w), s = I(w);
        uint mask = w == 64 ? 63u : 31u;
        var m = _ins.Mnemonic;
        bool immCount = GuestFunction.IsImmediate(_ins.Op1Kind);
        string count;
        if (immCount)
        {
            uint c = (uint)_ins.GetImmediate(1) & mask;
            count = c.ToString(CultureInfo.InvariantCulture) + "u";
            if (c == 0) { S("{ " + Wr(0, Rd(0)) + " }"); return; }
        }
        else
        {
            if (_ins.Op1Register != Register.CL) throw Unsupported("shift count register");
            count = "c";
        }
        string result = m switch
        {
            Mnemonic.Shl => w == 64 ? "a << c" : $"({u})((u64)a << c)",
            Mnemonic.Shr => $"({u})(a >> c)",
            Mnemonic.Sar => $"({u})(({s})a >> c)",
            Mnemonic.Rol => $"bonk_rol{w}(a, c)",
            _ => $"bonk_ror{w}(a, c)",
        };
        S("{");
        S($"  {u} a = {Rd(0)}; unsigned c = {(immCount ? count : $"(unsigned)(u8){Gpr(1)} & {mask}u")};");
        S($"  {u} r = {(immCount ? "" : "c == 0 ? a : ")}{result};");
        S("  " + Wr(0, "r"));
        var mat = _an.MaterializeFlags[_i];
        if (mat != Fl.None)
        {
            if (!immCount) S("  if (c != 0) {");
            Materialize(f => (m, f) switch
            {
                (Mnemonic.Shl, Fl.CF) => $"bonk_shl_cf(a, {w}, c)",
                (Mnemonic.Shl, Fl.OF) => $"(bool)((r >> {w - 1}) & 1) != bonk_shl_cf(a, {w}, c)",
                (Mnemonic.Shr, Fl.CF) => "bonk_shr_cf(a, c)",
                (Mnemonic.Shr, Fl.OF) => $"(bool)((a >> {w - 1}) & 1)",
                (Mnemonic.Sar, Fl.CF) => $"bonk_sar_cf((i64)({s})a, c)",
                (Mnemonic.Sar, Fl.OF) => "false",
                (Mnemonic.Rol, Fl.CF) => "(bool)(r & 1)",
                (Mnemonic.Rol, Fl.OF) => $"(bool)(((r >> {w - 1}) ^ r) & 1)",
                (Mnemonic.Ror, Fl.CF) => $"(bool)((r >> {w - 1}) & 1)",
                (Mnemonic.Ror, Fl.OF) => $"(bool)(((r >> {w - 1}) ^ (r >> {w - 2})) & 1)",
                (_, Fl.ZF) => "r == 0",
                (_, Fl.SF) => $"({s})r < 0",
                (_, Fl.PF) => "bonk_pf(r)",
                _ => throw Unsupported("shift flag"),
            });
            if (!immCount) S("  }");
        }
        S("}");
    }

    private void EmitDoubleShift()
    {
        int w = OpWidth(0);
        if (w is not (16 or 32 or 64)) throw Unsupported("shld/shrd width");
        string u = U(w), s = I(w);
        uint mask = w == 64 ? 63u : 31u;
        bool shld = _ins.Mnemonic == Mnemonic.Shld;
        bool immCount = GuestFunction.IsImmediate(_ins.Op2Kind);
        string count;
        if (immCount)
        {
            uint c = (uint)_ins.GetImmediate(2) & mask;
            if (c == 0) { S("{ " + Wr(0, Rd(0)) + " }"); return; }
            count = c + "u";
        }
        else
        {
            if (_ins.Op2Register != Register.CL) throw Unsupported("shift count register");
            count = $"(unsigned)(u8){Gpr(1)} & {mask}u";
        }
        // Counts above the operand width (16-bit only) give undefined results; clamp to keep the C++ defined.
        string result = (w, shld) switch
        {
            (64, true) => "(a << c) | (b >> (64 - c))",
            (64, false) => "(a >> c) | (b << (64 - c))",
            (_, true) => $"({u})(((((u64)a << {w}) | b) << (c > {w} ? {w} : c)) >> {w})",
            (_, false) => $"({u})(((((u64)b << {w}) | a) >> (c > {w} ? {w} : c)))",
        };
        S("{");
        S($"  {u} a = {Rd(0)}, b = {Rd(1)}; unsigned c = {count};");
        S($"  {u} r = c == 0 ? a : ({u})({result});");
        S("  " + Wr(0, "r"));
        if (_an.MaterializeFlags[_i] != Fl.None)
        {
            if (!immCount) S("  if (c != 0) {");
            Materialize(f => f switch
            {
                Fl.CF => shld ? $"c <= {w} && ((a >> ({w} - c)) & 1)" : "c <= 64 && ((a >> (c - 1)) & 1)",
                Fl.OF => $"(bool)(((r ^ a) >> {w - 1}) & 1)",
                Fl.ZF => "r == 0",
                Fl.SF => $"({s})r < 0",
                _ => "bonk_pf(r)",
            });
            if (!immCount) S("  }");
        }
        S("}");
    }

    private void EmitBitTest()
    {
        int w = OpWidth(0);
        if (_ins.Op0Kind == OpKind.Memory && _ins.Op1Kind == OpKind.Register)
            throw Unsupported("bit test on memory with register offset (bit-string semantics)");
        string u = U(w);
        S("{");
        S($"  {u} a = {Rd(0)}; unsigned bit = (unsigned)({Rd(1, w)}) & {w - 1}u;");
        switch (_ins.Mnemonic)
        {
            case Mnemonic.Bts: S("  " + Wr(0, $"a | (({u})1 << bit)")); break;
            case Mnemonic.Btr: S("  " + Wr(0, $"a & ~(({u})1 << bit)")); break;
            case Mnemonic.Btc: S("  " + Wr(0, $"a ^ (({u})1 << bit)")); break;
        }
        Materialize(f => f == Fl.CF ? "(bool)((a >> bit) & 1)" : "false");
        S("}");
    }

    private void EmitMul()
    {
        int w = OpWidth(0);
        string u = U(w), s = I(w);
        S("{");
        if (_ins.OpCount == 1)
        {
            string rax = Gpr(0), rdx = Gpr(2);
            bool signed = _ins.Mnemonic == Mnemonic.Imul;
            string src = Rd(0);
            switch (w)
            {
                case 8:
                    S(signed ? $"  i16 p = (i16)((i8)(u8){rax} * (i8){src}); bool ovf = p != (i8)p;"
                             : $"  u16 p = (u16)((u8){rax} * (u16){src}); bool ovf = (p >> 8) != 0;");
                    S($"  {rax} = ({rax} & ~0xffffull) | (u16)p;");
                    break;
                case 16:
                    S(signed ? $"  i32 p = (i32)(i16)(u16){rax} * (i16){src}; bool ovf = p != (i16)p;"
                             : $"  u32 p = (u32)(u16){rax} * (u16){src}; bool ovf = (p >> 16) != 0;");
                    S($"  {rax} = ({rax} & ~0xffffull) | (u16)p; {rdx} = ({rdx} & ~0xffffull) | (u16)((u32)p >> 16);");
                    break;
                case 32:
                    S(signed ? $"  i64 p = (i64)(i32)(u32){rax} * (i32){src}; bool ovf = p != (i32)p;"
                             : $"  u64 p = (u64)(u32){rax} * (u32){src}; bool ovf = (p >> 32) != 0;");
                    S($"  {rax} = (u32)p; {rdx} = (u32)((u64)p >> 32);");
                    break;
                default:
                    S(signed ? $"  i128 p = (i128)(i64){rax} * (i64){src}; bool ovf = p != (i64)p;"
                             : $"  u128 p = (u128){rax} * {src}; bool ovf = (u64)(p >> 64) != 0;");
                    S($"  {rax} = (u64)p; {rdx} = (u64)((u128)p >> 64);");
                    break;
            }
            Materialize(f => f is Fl.CF or Fl.OF ? "ovf" : f == Fl.ZF ? $"({u}){rax} == 0" : f == Fl.SF ? $"({s})({u}){rax} < 0" : $"bonk_pf({rax})");
            S("}");
            return;
        }
        // Two/three operand imul: truncated signed product.
        string a = Rd(_ins.OpCount == 2 ? 0 : 1), b = _ins.OpCount == 2 ? Rd(1, w) : Rd(2, w);
        S($"  {s} r; bool ovf = __builtin_mul_overflow(({s}){a}, ({s}){b}, &r);");
        S("  " + Wr(0, $"({u})r"));
        Materialize(f => f is Fl.CF or Fl.OF ? "ovf" : f == Fl.ZF ? "r == 0" : f == Fl.SF ? "r < 0" : $"bonk_pf(({u})r)");
        S("}");
    }

    private void EmitDiv()
    {
        int w = OpWidth(0);
        string fn = (_ins.Mnemonic == Mnemonic.Idiv ? "bonk_idiv" : "bonk_div") + w;
        string src = Rd(0);
        S(w == 8 ? $"{fn}({Gpr(0)}, {src});" : $"{fn}({Gpr(0)}, {Gpr(2)}, {src});");
        Materialize(_ => "false");
    }

    // =============================================================================================================
    // Control flow
    // =============================================================================================================
    private void StoreRegs(uint mask)
    {
        for (int r = 0; r < 16; r++)
            if ((mask & (1u << r)) != 0) S($"cpu->gpr[{r}] = {Gpr(r)};");
        for (int r = 0; r < 16; r++)
            if ((mask & RegMask.Xmm(r)) != 0) S($"cpu->xmm[{r}] = {Xmm(r)};");
    }

    private void LoadRegs(uint mask)
    {
        for (int r = 0; r < 16; r++)
            if ((mask & (1u << r)) != 0) S($"{Gpr(r)} = cpu->gpr[{r}];");
        for (int r = 0; r < 16; r++)
            if ((mask & RegMask.Xmm(r)) != 0) S($"{Xmm(r)} = cpu->xmm[{r}];");
    }

    /// <summary>Registers handed to a callee: (in test mode every register) the argument registers written since entry or the last call.</summary>
    private uint OutgoingArgs() => _opt.TestMode ? RegMask.All & ~RegMask.Rsp : RegMask.Args & _an.DirtyIn[_i];

    private void StoreFlagsForTest()
    {
        if (!_opt.TestMode) return;
        S($"cpu->rflags = bonk_pack_flags({FlagLocal(Fl.CF)}, {FlagLocal(Fl.PF)}, {FlagLocal(Fl.ZF)}, {FlagLocal(Fl.SF)}, {FlagLocal(Fl.OF)});");
    }

    private void EmitReturn()
    {
        StoreRegs(_opt.TestMode ? RegMask.All : RegMask.Returns & _an.DirtyIn[_i]);
        StoreFlagsForTest();
        S("return;");
    }

    /// <summary>Call target expression for a direct call or jump to <paramref name="target"/>.</summary>
    private string DirectCallee(ulong target)
    {
        if (target == _fn.Start) return CppEmitter.NameOf(target);
        if (_fn.Contains(target)) throw Unsupported("call into the middle of the current function");
        var name = _env.DirectTarget(target);
        if (name is not null) { _callees.Add(name); return name; }
        return "";
    }

    private void EmitTailCallDirect(ulong target)
    {
        StoreRegs(OutgoingArgs());
        StoreFlagsForTest();
        S($"cpu->gpr[4] = {Gpr(4)};");
        var callee = DirectCallee(target);
        if (callee.Length > 0) S($"[[clang::musttail]] return {callee}(cpu);");
        else S($"cpu->target = {_env.Address(target)}; [[clang::musttail]] return bonk_jump(cpu);");
    }

    private void EmitJmp()
    {
        if (_ins.Op0Kind == OpKind.NearBranch64)
        {
            ulong t = _ins.NearBranchTarget;
            if (_fn.Contains(t)) S($"goto L_{t:x};");
            else EmitTailCallDirect(t);
            return;
        }
        // Indirect jump: a switch over the known targets, or a tail call through the dispatcher.
        string? gotCallee = _ins.IsIPRelativeMemoryOperand ? _env.GotTarget(_ins.IPRelativeMemoryAddress) : null;
        if (gotCallee is not null)
        {
            _callees.Add(gotCallee);
            StoreRegs(OutgoingArgs());
            S($"cpu->gpr[4] = {Gpr(4)};");
            S($"[[clang::musttail]] return {gotCallee}(cpu);");
            return;
        }
        S("{");
        S($"  u64 t = {Rd(0, 64)};");
        if (_fn.JumpTables.TryGetValue(_i, out var jt))
        {
            S($"  switch (t - {_env.Address(_fn.Start)}) {{");
            foreach (var target in jt.Targets.Distinct().OrderBy(x => x))
                S($"    case 0x{target - _fn.Start:x}: goto L_{target:x};");
            S("  }");
        }
        StoreRegs(OutgoingArgs());
        StoreFlagsForTest();
        S($"  cpu->gpr[4] = {Gpr(4)};");
        S("  cpu->target = t; [[clang::musttail]] return bonk_jump(cpu);");
        S("}");
    }

    private void EmitCall()
    {
        // Resolve the callee first: an indirect operand may read registers or stack slots.
        string invoke;
        bool indirect = false;
        if (_ins.Op0Kind == OpKind.NearBranch64)
        {
            var callee = DirectCallee(_ins.NearBranchTarget);
            invoke = callee.Length > 0 ? $"{callee}(cpu)" : $"bonk_call(cpu, {_env.Address(_ins.NearBranchTarget)})";
        }
        else if (_ins.IsIPRelativeMemoryOperand && _env.GotTarget(_ins.IPRelativeMemoryAddress) is { } gotCallee)
        {
            _callees.Add(gotCallee);
            invoke = $"{gotCallee}(cpu)";
        }
        else
        {
            S("{");
            S($"  u64 t = {Rd(0, 64)};");
            invoke = "bonk_call(cpu, t)";
            indirect = true;
        }

        var rsp = Gpr(4);
        StoreRegs(OutgoingArgs());
        StoreFlagsForTest();
        S($"st64({rsp} - 8, {_env.Address(_ins.NextIP)});");
        S($"cpu->gpr[4] = {rsp} - 8;");
        if (_fn.LandingPads.TryGetValue(_i, out var lp))
        {
            S($"try {{ {invoke}; }}");
            bool catchAll = false;
            foreach (var act in lp.Actions)
            {
                if (act.Filter < 0) throw Unsupported("exception specification in LSDA");
                if (act.Filter == 0) continue;
                if (act.TypeInfo == "*")
                {
                    S($"catch (...) {{ {Gpr(0)} = bonk_eh_landing(); {Gpr(2)} = {act.Filter}; goto L_{lp.LandingPad:x}; }}");
                    catchAll = true;
                    break;
                }
                var type = _env.CatchType(act.TypeInfo ?? "?") ?? throw Unsupported($"catch type {act.TypeInfo}");
                S($"catch ({type}) {{ {Gpr(0)} = bonk_eh_landing(); {Gpr(2)} = {act.Filter}; goto L_{lp.LandingPad:x}; }}");
            }
            // Cleanup (or a cleanup after typed catches): any other exception enters the pad with selector 0.
            if (!catchAll && (lp.Actions.Count == 0 || lp.Actions.Any(a => a.Filter == 0)))
                S($"catch (...) {{ {Gpr(0)} = bonk_eh_landing(); {Gpr(2)} = 0; goto L_{lp.LandingPad:x}; }}");
        }
        else
        {
            S(invoke + ";");
        }
        if (_opt.TestMode) LoadRegs(RegMask.CallerSaved);
        else LoadRegs(RegMask.Returns & _an.LiveOut[_i]);
        if (_opt.TestMode)
        {
            foreach (var (bit, fl, pos) in new[] { (Fl.CF, "cf", 0), (Fl.PF, "pf", 2), (Fl.ZF, "zf", 6), (Fl.SF, "sf", 7), (Fl.OF, "of", 11) })
                S($"{FlagLocal(bit)} = (cpu->rflags >> {pos}) & 1;");
        }
        if (indirect) S("}");
    }

    // =============================================================================================================
    // SSE
    // =============================================================================================================
    private string X(int op) => Xmm(_ins.GetOpRegister(op));
    private bool IsXmm(int op) => _ins.GetOpKind(op) == OpKind.Register && _ins.GetOpRegister(op).IsXMM();
    private string Src32(int op) => IsXmm(op) ? $"{X(op)}[0]" : _ins.GetOpKind(op) == OpKind.Memory ? $"ld32({Addr()})" : Rd(op, 32);
    private string Src64(int op) => IsXmm(op) ? $"lo64({X(op)})" : _ins.GetOpKind(op) == OpKind.Memory ? $"ld64({Addr()})" : Rd(op, 64);
    private string Src128(int op) => IsXmm(op) ? X(op) : $"ld128({Addr()})";

    private static string F4(string v) => $"BONK_BC(f32x4, {v})";
    private static string D2(string v) => $"BONK_BC(f64x2, {v})";
    private static string Q2(string v) => $"BONK_BC(u64x2, {v})";
    private static string AsX(string v) => $"BONK_BC(u32x4, {v})";

    private bool TryEmitSse()
    {
        var m = _ins.Mnemonic;
        switch (m)
        {
            // ---- moves ----
            case Mnemonic.Movss when _ins.Op0Kind == OpKind.Memory: S($"st32({Addr()}, {X(1)}[0]);"); return true;
            case Mnemonic.Movss when _ins.Op1Kind == OpKind.Memory: S($"{X(0)} = mk32(ld32({Addr()}));"); return true;
            case Mnemonic.Movss: S($"{X(0)}[0] = {X(1)}[0];"); return true;
            case Mnemonic.Movsd when IsXmm(0) || IsXmm(1):
                if (_ins.Op0Kind == OpKind.Memory) S($"st64({Addr()}, lo64({X(1)}));");
                else if (_ins.Op1Kind == OpKind.Memory) S($"{X(0)} = mk64(ld64({Addr()}), 0);");
                else S($"{X(0)} = set_lo64({X(0)}, lo64({X(1)}));");
                return true;
            case Mnemonic.Movaps: case Mnemonic.Movups: case Mnemonic.Movapd: case Mnemonic.Movupd:
            case Mnemonic.Movdqa: case Mnemonic.Movdqu:
                if (_ins.Op0Kind == OpKind.Memory) S($"st128({Addr()}, {X(1)});");
                else S($"{X(0)} = {Src128(1)};");
                return true;
            case Mnemonic.Movd:
                if (IsXmm(0)) S($"{X(0)} = mk32({Src32(1)});");
                else S(Wr(0, $"{X(1)}[0]"));
                return true;
            case Mnemonic.Movq:
                if (IsXmm(0)) S($"{X(0)} = mk64({Src64(1)}, 0);");
                else S(Wr(0, $"lo64({X(1)})"));
                return true;
            case Mnemonic.Movlps: case Mnemonic.Movlpd:
                if (_ins.Op0Kind == OpKind.Memory) S($"st64({Addr()}, lo64({X(1)}));");
                else S($"{X(0)} = set_lo64({X(0)}, ld64({Addr()}));");
                return true;
            case Mnemonic.Movhps: case Mnemonic.Movhpd:
                if (_ins.Op0Kind == OpKind.Memory) S($"st64({Addr()}, hi64({X(1)}));");
                else S($"{X(0)} = set_hi64({X(0)}, ld64({Addr()}));");
                return true;
            case Mnemonic.Movlhps: S($"{X(0)} = set_hi64({X(0)}, lo64({X(1)}));"); return true;
            case Mnemonic.Movhlps: S($"{X(0)} = set_lo64({X(0)}, hi64({X(1)}));"); return true;

            // ---- scalar float ----
            case Mnemonic.Addss: ScalarF32("+"); return true;
            case Mnemonic.Subss: ScalarF32("-"); return true;
            case Mnemonic.Mulss: ScalarF32("*"); return true;
            case Mnemonic.Divss: ScalarF32("/"); return true;
            case Mnemonic.Minss: S($"{{ u32 b = {Src32(1)}; {X(0)}[0] = bonk_min32({X(0)}[0], b); }}"); return true;
            case Mnemonic.Maxss: S($"{{ u32 b = {Src32(1)}; {X(0)}[0] = bonk_max32({X(0)}[0], b); }}"); return true;
            case Mnemonic.Sqrtss: S($"{{ u32 b = {Src32(1)}; {X(0)}[0] = bonk_fix32(__builtin_sqrtf(f32(b)), b, b); }}"); return true;
            case Mnemonic.Addsd: ScalarF64("+"); return true;
            case Mnemonic.Subsd: ScalarF64("-"); return true;
            case Mnemonic.Mulsd: ScalarF64("*"); return true;
            case Mnemonic.Divsd: ScalarF64("/"); return true;
            case Mnemonic.Minsd: S($"{{ u64 b = {Src64(1)}; {X(0)} = set_lo64({X(0)}, bonk_min64(lo64({X(0)}), b)); }}"); return true;
            case Mnemonic.Maxsd: S($"{{ u64 b = {Src64(1)}; {X(0)} = set_lo64({X(0)}, bonk_max64(lo64({X(0)}), b)); }}"); return true;
            case Mnemonic.Sqrtsd: S($"{{ u64 b = {Src64(1)}; {X(0)} = set_lo64({X(0)}, bonk_fix64(__builtin_sqrt(f64(b)), b, b)); }}"); return true;

            // ---- packed float ----
            case Mnemonic.Addps: PackedF32("+"); return true;
            case Mnemonic.Subps: PackedF32("-"); return true;
            case Mnemonic.Mulps: PackedF32("*"); return true;
            case Mnemonic.Divps: PackedF32("/"); return true;
            case Mnemonic.Addpd: PackedF64("+"); return true;
            case Mnemonic.Subpd: PackedF64("-"); return true;
            case Mnemonic.Mulpd: PackedF64("*"); return true;
            case Mnemonic.Divpd: PackedF64("/"); return true;
            case Mnemonic.Minps: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = bonk_minps({X(0)}, b); }}"); return true;
            case Mnemonic.Maxps: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = bonk_maxps({X(0)}, b); }}"); return true;
            case Mnemonic.Minpd: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = bonk_minpd({X(0)}, b); }}"); return true;
            case Mnemonic.Maxpd: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = bonk_maxpd({X(0)}, b); }}"); return true;

            // ---- bitwise ----
            case Mnemonic.Andps: case Mnemonic.Andpd: case Mnemonic.Pand: Bitwise("&", false); return true;
            case Mnemonic.Orps: case Mnemonic.Orpd: case Mnemonic.Por: Bitwise("|", false); return true;
            case Mnemonic.Xorps: case Mnemonic.Xorpd: case Mnemonic.Pxor: Bitwise("^", false); return true;
            case Mnemonic.Andnps: case Mnemonic.Andnpd: case Mnemonic.Pandn: Bitwise("&", true); return true;

            // ---- compares ----
            case Mnemonic.Cmpss:
                S($"{{ u32 b = {Src32(1)}; {X(0)}[0] = bonk_fcmp(f32({X(0)}[0]), f32(b), {Imm(2)}) ? 0xffffffffu : 0u; }}");
                return true;
            case Mnemonic.Cmpsd when IsXmm(0):
                S($"{{ u64 b = {Src64(1)}; {X(0)} = set_lo64({X(0)}, bonk_fcmp(f64(lo64({X(0)})), f64(b), {Imm(2)}) ? ~0ull : 0ull); }}");
                return true;
            case Mnemonic.Cmpps: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = bonk_cmpps({X(0)}, b, {Imm(2)}); }}"); return true;
            case Mnemonic.Cmppd: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = bonk_cmppd({X(0)}, b, {Imm(2)}); }}"); return true;
            case Mnemonic.Ucomiss: case Mnemonic.Comiss:
                S("{");
                S($"  float a = f32({X(0)}[0]), b = f32({Src32(1)});");
                Produce("a", "b", "");
                S("}");
                return true;
            case Mnemonic.Ucomisd: case Mnemonic.Comisd:
                S("{");
                S($"  double a = f64(lo64({X(0)})), b = f64({Src64(1)});");
                Produce("a", "b", "");
                S("}");
                return true;

            // ---- conversions ----
            case Mnemonic.Cvtsi2ss:
            {
                int w = OpWidth(1);
                S($"{X(0)}[0] = b32((float)({I(w)}){Rd(1, w)});");
                return true;
            }
            case Mnemonic.Cvtsi2sd:
            {
                int w = OpWidth(1);
                S($"{X(0)} = set_lo64({X(0)}, b64((double)({I(w)}){Rd(1, w)}));");
                return true;
            }
            case Mnemonic.Cvttss2si:
            {
                int w = OpWidth(0);
                S(Wr(0, $"bonk_cvtt_f32_i{w}(f32({Src32(1)}))"));
                return true;
            }
            case Mnemonic.Cvttsd2si:
            {
                int w = OpWidth(0);
                S(Wr(0, $"bonk_cvtt_f64_i{w}(f64({Src64(1)}))"));
                return true;
            }
            case Mnemonic.Cvtss2sd: S($"{{ u32 b = {Src32(1)}; {X(0)} = set_lo64({X(0)}, b64((double)f32(b))); }}"); return true;
            case Mnemonic.Cvtsd2ss: S($"{{ u64 b = {Src64(1)}; {X(0)}[0] = b32((float)f64(b)); }}"); return true;
            case Mnemonic.Cvtps2pd:
                S($"{{ u64 s = {Src64(1)}; {X(0)} = mk64(b64((double)f32((u32)s)), b64((double)f32((u32)(s >> 32)))); }}");
                return true;
            case Mnemonic.Cvtpd2ps:
                S($"{{ u32x4 s = {Src128(1)}; {X(0)} = (u32x4){{b32((float)f64(lo64(s))), b32((float)f64(hi64(s))), 0, 0}}; }}");
                return true;
            case Mnemonic.Cvttps2dq: S($"{X(0)} = bonk_cvttps2dq({Src128(1)});"); return true;
            case Mnemonic.Cvttpd2dq: S($"{X(0)} = bonk_cvttpd2dq({Src128(1)});"); return true;
            case Mnemonic.Cvtdq2ps: S($"{X(0)} = {AsX($"__builtin_convertvector(BONK_BC(i32x4, {Src128(1)}), f32x4)")};"); return true;
            case Mnemonic.Cvtdq2pd:
                S($"{{ u64 s = {Src64(1)}; {X(0)} = mk64(b64((double)(i32)(u32)s), b64((double)(i32)(u32)(s >> 32))); }}");
                return true;

            // ---- shuffles / unpacks ----
            case Mnemonic.Unpcklps: Shuffle2("BONK_SHUF32", "0, 4, 1, 5"); return true;
            case Mnemonic.Unpckhps: Shuffle2("BONK_SHUF32", "2, 6, 3, 7"); return true;
            case Mnemonic.Unpcklpd: case Mnemonic.Punpcklqdq: Shuffle2("BONK_SHUF64", "0, 2"); return true;
            case Mnemonic.Unpckhpd: case Mnemonic.Punpckhqdq: Shuffle2("BONK_SHUF64", "1, 3"); return true;
            case Mnemonic.Punpckldq: Shuffle2("BONK_SHUF32", "0, 4, 1, 5"); return true;
            case Mnemonic.Punpckhdq: Shuffle2("BONK_SHUF32", "2, 6, 3, 7"); return true;
            case Mnemonic.Punpcklwd: Shuffle2("BONK_SHUF16", "0, 8, 1, 9, 2, 10, 3, 11"); return true;
            case Mnemonic.Punpckhwd: Shuffle2("BONK_SHUF16", "4, 12, 5, 13, 6, 14, 7, 15"); return true;
            case Mnemonic.Punpcklbw: Shuffle2("BONK_SHUF8", "0, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23"); return true;
            case Mnemonic.Punpckhbw: Shuffle2("BONK_SHUF8", "8, 24, 9, 25, 10, 26, 11, 27, 12, 28, 13, 29, 14, 30, 15, 31"); return true;
            case Mnemonic.Shufps:
            {
                uint i = (uint)_ins.GetImmediate(2);
                Shuffle2("BONK_SHUF32", $"{i & 3}, {(i >> 2) & 3}, {4 + ((i >> 4) & 3)}, {4 + ((i >> 6) & 3)}");
                return true;
            }
            case Mnemonic.Shufpd:
            {
                uint i = (uint)_ins.GetImmediate(2);
                Shuffle2("BONK_SHUF64", $"{i & 1}, {2 + ((i >> 1) & 1)}");
                return true;
            }
            case Mnemonic.Pshufd:
            {
                uint i = (uint)_ins.GetImmediate(2);
                S($"{{ u32x4 s = {Src128(1)}; {X(0)} = BONK_SHUF32(s, s, {i & 3}, {(i >> 2) & 3}, {(i >> 4) & 3}, {(i >> 6) & 3}); }}");
                return true;
            }
            case Mnemonic.Pshuflw:
            {
                uint i = (uint)_ins.GetImmediate(2);
                S($"{{ u32x4 s = {Src128(1)}; {X(0)} = BONK_SHUF16(s, s, {i & 3}, {(i >> 2) & 3}, {(i >> 4) & 3}, {(i >> 6) & 3}, 4, 5, 6, 7); }}");
                return true;
            }

            // ---- packed integer ----
            case Mnemonic.Paddd: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = {X(0)} + b; }}"); return true;
            case Mnemonic.Psubd: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = {X(0)} - b; }}"); return true;
            case Mnemonic.Paddq: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = {AsX($"{Q2(X(0))} + {Q2("b")}")}; }}"); return true;
            case Mnemonic.Psubq: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = {AsX($"{Q2(X(0))} - {Q2("b")}")}; }}"); return true;
            case Mnemonic.Pmuludq: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = bonk_pmuludq({X(0)}, b); }}"); return true;
            case Mnemonic.Psllq: case Mnemonic.Psrlq: case Mnemonic.Pslld: case Mnemonic.Psrld: case Mnemonic.Psrad:
            {
                string fn = "bonk_" + m.ToString().ToLowerInvariant();
                string count = GuestFunction.IsImmediate(_ins.Op1Kind) ? Hex(_ins.GetImmediate(1) & 0xff) : $"lo64({Src128(1)})";
                S($"{X(0)} = {fn}({X(0)}, {count});");
                return true;
            }
            case Mnemonic.Pcmpeqb: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = {AsX($"(u8x16)(BONK_BC(u8x16, {X(0)}) == BONK_BC(u8x16, b))")}; }}"); return true;
            case Mnemonic.Pcmpeqw: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = {AsX($"(u16x8)(BONK_BC(u16x8, {X(0)}) == BONK_BC(u16x8, b))")}; }}"); return true;
            case Mnemonic.Pcmpeqd: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = (u32x4)({X(0)} == b); }}"); return true;
            case Mnemonic.Pcmpgtd: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = (u32x4)(BONK_BC(i32x4, {X(0)}) > BONK_BC(i32x4, b)); }}"); return true;
            case Mnemonic.Pinsrw:
            {
                uint lane = (uint)_ins.GetImmediate(2) & 7;
                string src = _ins.Op1Kind == OpKind.Memory ? $"ld16({Addr()})" : $"(u16){Gpr(_ins.Op1Register)}";
                S($"{{ u16x8 t = BONK_BC(u16x8, {X(0)}); t[{lane}] = {src}; {X(0)} = BONK_BC(u32x4, t); }}");
                return true;
            }
            case Mnemonic.Packuswb: S($"{{ u32x4 b = {Src128(1)}; {X(0)} = bonk_packuswb({X(0)}, b); }}"); return true;
            case Mnemonic.Movmskps: S(Wr(0, $"bonk_movmskps({X(1)})")); return true;
            case Mnemonic.Movmskpd: S(Wr(0, $"bonk_movmskpd({X(1)})")); return true;
        }
        return false;
    }

    private string Imm(int op) => ((uint)_ins.GetImmediate(op) & 0xff).ToString(CultureInfo.InvariantCulture);

    private void ScalarF32(string op) => S($"{{ u32 b = {Src32(1)}, a = {X(0)}[0]; {X(0)}[0] = bonk_fix32(f32(a) {op} f32(b), a, b); }}");
    private void ScalarF64(string op) => S($"{{ u64 b = {Src64(1)}, a = lo64({X(0)}); {X(0)} = set_lo64({X(0)}, bonk_fix64(f64(a) {op} f64(b), a, b)); }}");
    private void PackedF32(string op) => S($"{{ u32x4 b = {Src128(1)}, a = {X(0)}; {X(0)} = bonk_fixps({F4("a")} {op} {F4("b")}, a, b); }}");
    private void PackedF64(string op) => S($"{{ u32x4 b = {Src128(1)}, a = {X(0)}; {X(0)} = bonk_fixpd({D2("a")} {op} {D2("b")}, a, b); }}");
    private void Bitwise(string op, bool notDest)
    {
        bool same = IsXmm(1) && _ins.Op0Register == _ins.Op1Register;
        if (same && op == "^" && !notDest) { S($"{X(0)} = (u32x4){{0, 0, 0, 0}};"); return; }
        S($"{{ u32x4 b = {Src128(1)}; {X(0)} = {(notDest ? $"~{X(0)}" : X(0))} {op} b; }}");
    }
    private void Shuffle2(string macro, string idx) => S($"{{ u32x4 b = {Src128(1)}; {X(0)} = {macro}({X(0)}, b, {idx}); }}");
}
