using Bonk.Translator.X86;
using Iced.Intel;

namespace Bonk.Tests.Diff;

/// <summary>One generated instruction, or a forward branch to snippet item <see cref="BranchTo"/>.</summary>
public sealed record SnippetItem(Instruction Ins, int BranchTo = -1)
{
    /// <summary>False for the 2nd+ instruction of a setup sequence (e.g. "mov ecx, n; shl eax, cl"): not a branch target.</summary>
    public bool CanTarget { get; init; } = true;
}

/// <summary>A random straight-line (forward branches only) x86-64 snippet plus the flags still defined at its end.</summary>
public sealed record Snippet(List<SnippetItem> Items, Fl DefinedFlagsAtEnd);

/// <summary>
/// Generates random snippets from Iced's opcode tables, restricted to the mnemonics the game uses. The snippet only
/// reads memory through r15 (scratch base) or RIP-relative operands into the data area, never writes rsp/r15, and
/// only consumes flags that are architecturally defined, so native and translated runs must agree exactly.
/// </summary>
public sealed class SnippetGenerator
{
    public const int ScratchSize = 0x4000;

    private static readonly Register[] Gpr64 =
    [
        Register.RAX, Register.RCX, Register.RDX, Register.RBX, Register.RBP, Register.RSI, Register.RDI,
        Register.R8, Register.R9, Register.R10, Register.R11, Register.R12, Register.R13, Register.R14,
    ];

    private static readonly HashSet<Mnemonic> Excluded =
    [
        Mnemonic.Call, Mnemonic.Ret, Mnemonic.Jmp, Mnemonic.Push, Mnemonic.Pop, Mnemonic.Div, Mnemonic.Idiv,
        Mnemonic.Movsq, Mnemonic.Movsd /* string form; SSE movsd is added back below */,
    ];

    private readonly Random _rng;
    private readonly ulong _dataArea;
    private readonly int _dataSize;
    private readonly List<Code> _codes;
    private Fl _defined;

    /// <param name="mnemonics">Allowed mnemonics (lowercase, as printed by the instruction survey).</param>
    public SnippetGenerator(int seed, ulong dataArea, int dataSize, IReadOnlySet<string> mnemonics)
    {
        _rng = new Random(seed);
        _dataArea = dataArea;
        _dataSize = dataSize;
        _codes = new List<Code>();
        foreach (var c in Enum.GetValues<Code>())
        {
            var oc = c.ToOpCode();
            if (!oc.IsInstruction || oc.Encoding != EncodingKind.Legacy || !oc.Mode64) continue;
            var m = c.Mnemonic();
            if (!mnemonics.Contains(m.ToString().ToLowerInvariant())) continue;
            if (Excluded.Contains(m) && !(m == Mnemonic.Movsd && IsSseMovsd(oc))) continue;
            if (m.ToString().StartsWith('J') || c == Code.Bswap_r16) continue;
            if (c.ConditionCode() != ConditionCode.None) continue; // cmov/setcc come from EmitConditionConsumer
            if (!Enumerable.Range(0, oc.OpCount).All(i => Supported(oc.GetOpKind(i)))) continue;
            _codes.Add(c);
        }
    }

    public int CodeCount => _codes.Count;

    private static bool IsSseMovsd(OpCodeInfo oc) =>
        Enumerable.Range(0, oc.OpCount).Any(i => oc.GetOpKind(i) is OpCodeOperandKind.xmm_reg or OpCodeOperandKind.xmm_or_mem);

    private static bool Supported(OpCodeOperandKind k) => k is
        OpCodeOperandKind.r8_reg or OpCodeOperandKind.r16_reg or OpCodeOperandKind.r32_reg or OpCodeOperandKind.r64_reg or
        OpCodeOperandKind.r8_or_mem or OpCodeOperandKind.r16_or_mem or OpCodeOperandKind.r32_or_mem or OpCodeOperandKind.r64_or_mem or
        OpCodeOperandKind.r8_opcode or OpCodeOperandKind.r16_opcode or OpCodeOperandKind.r32_opcode or OpCodeOperandKind.r64_opcode or
        OpCodeOperandKind.r64_rm or OpCodeOperandKind.mem or
        OpCodeOperandKind.xmm_reg or OpCodeOperandKind.xmm_rm or OpCodeOperandKind.xmm_or_mem or
        OpCodeOperandKind.imm8 or OpCodeOperandKind.imm8sex16 or OpCodeOperandKind.imm8sex32 or OpCodeOperandKind.imm8sex64 or
        OpCodeOperandKind.imm16 or OpCodeOperandKind.imm32 or OpCodeOperandKind.imm32sex64 or OpCodeOperandKind.imm64 or
        OpCodeOperandKind.imm8_const_1 or OpCodeOperandKind.al or OpCodeOperandKind.ax or OpCodeOperandKind.eax or
        OpCodeOperandKind.rax or OpCodeOperandKind.cl;

    public Snippet Generate(int length)
    {
        var items = new List<SnippetItem>();
        _pending.Clear();
        _defined = Fl.All; // flags are loaded from the initial state in both runs
        while (items.Count < length)
        {
            int groupStart = items.Count;
            // Branches whose target has been reached land here; the flags defined at this point are only those
            // defined on every incoming path.
            for (int k = _pending.Count - 1; k >= 0; k--)
            {
                var (target, snapshot, branch) = _pending[k];
                if (target > groupStart) continue;
                items[branch] = items[branch] with { BranchTo = groupStart };
                _defined &= snapshot;
                _pending.RemoveAt(k);
            }
            int roll = _rng.Next(100);
            if (roll < 6) EmitDivision(items);
            else if (roll < 10) EmitPushPop(items);
            else if (roll < 16) EmitConditionConsumer(items);
            else if (roll < 18) EmitRepMovsq(items);
            else if (roll < 19) EmitJmp(items);
            else EmitRandom(items);
            for (int k = groupStart + 1; k < items.Count; k++) items[k] = items[k] with { CanTarget = false };
        }
        foreach (var (_, snapshot, branch) in _pending)
        {
            items[branch] = items[branch] with { BranchTo = items.Count };
            _defined &= snapshot;
        }
        return new Snippet(items, _defined);
    }

    private readonly List<(int Target, Fl Snapshot, int Branch)> _pending = new();

    private void AddBranch(List<SnippetItem> items, Code code)
    {
        _pending.Add((items.Count + 1 + _rng.Next(1, 6), _defined, items.Count));
        Add(items, Instruction.CreateBranch(code, 0));
    }

    // ---------------------------------------------------------------------------------------------------------
    private void Add(List<SnippetItem> items, Instruction ins) => items.Add(new SnippetItem(ins));

    private Register RandGpr(int bits)
    {
        var r = Gpr64[_rng.Next(Gpr64.Length)];
        return bits switch
        {
            64 => r,
            32 => r - Register.RAX + Register.EAX,
            16 => r - Register.RAX + Register.AX,
            _ => _rng.Next(8) == 0 && r <= Register.RBX ? r - Register.RAX + Register.AH : ToLow8(r),
        };
    }

    private static Register ToLow8(Register r64)
    {
        int n = r64 - Register.RAX;
        return n < 4 ? Register.AL + n : n < 8 ? Register.SPL + (n - 4) : Register.R8L + (n - 8);
    }

    private Register RandXmm() => Register.XMM0 + _rng.Next(16);

    private long RandImm(int bits, bool signExtended)
    {
        long v = _rng.Next(10) switch
        {
            0 => 0,
            1 => 1,
            2 => -1,
            3 => _rng.Next(-8, 9),
            4 => 1L << _rng.Next(bits - 1),
            5 => (1L << (bits - 1)) - 1,
            6 => -(1L << (bits - 1)),
            _ => _rng.NextInt64(),
        };
        if (bits >= 64) return v;
        long min = signExtended ? -(1L << (bits - 1)) : 0, max = signExtended ? (1L << (bits - 1)) - 1 : (1L << bits) - 1;
        if (!signExtended && v < 0) v &= max;
        if (v < min || v > max) v = min + (long)((ulong)v % (ulong)(max - min + 1));
        return v;
    }

    private MemoryOperand RandMem(int size, List<SnippetItem> items)
    {
        int align = size >= 16 ? 16 : 1;
        int r = _rng.Next(100);
        if (r < 15)
        {
            // RIP-relative into the data area.
            long off = _rng.Next(0, _dataSize - 64) & ~(align - 1);
            return new MemoryOperand(Register.RIP, (long)(_dataArea + (ulong)off));
        }
        if (r < 35)
        {
            // [r15 + idx*scale + disp] with a freshly loaded small index.
            var idx64 = Gpr64[_rng.Next(Gpr64.Length)];
            int scale = 1 << _rng.Next(4);
            int idxVal = _rng.Next(0, 64);
            Add(items, Instruction.Create(Code.Mov_r32_imm32, idx64 - Register.RAX + Register.EAX, (uint)(idxVal * (align == 16 ? 16 : 1))));
            long disp = _rng.Next(0, ScratchSize / 2) & ~(align - 1);
            return new MemoryOperand(Register.R15, idx64, align == 16 ? 1 : scale, disp, 8);
        }
        long d = _rng.Next(0, ScratchSize - 64) & ~(align - 1);
        return new MemoryOperand(Register.R15, d);
    }

    private void EmitRandom(List<SnippetItem> items)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var code = _codes[_rng.Next(_codes.Count)];
            var oc = code.ToOpCode();
            var m = code.Mnemonic();
            if (m is Mnemonic.Adc or Mnemonic.Sbb && (_defined & Fl.CF) == 0) continue;
            var pre = new List<SnippetItem>();
            int countValue = -1;
            var ops = new object[oc.OpCount];
            int memSize = MemSizeOf(code);
            bool bitTest = m is Mnemonic.Bt or Mnemonic.Bts or Mnemonic.Btr or Mnemonic.Btc;
            bool bad = false;
            for (int i = 0; i < oc.OpCount && !bad; i++)
            {
                var k = oc.GetOpKind(i);
                switch (k)
                {
                    case OpCodeOperandKind.r8_reg or OpCodeOperandKind.r8_opcode: ops[i] = RandGpr(8); break;
                    case OpCodeOperandKind.r16_reg or OpCodeOperandKind.r16_opcode: ops[i] = RandGpr(16); break;
                    case OpCodeOperandKind.r32_reg or OpCodeOperandKind.r32_opcode: ops[i] = RandGpr(32); break;
                    case OpCodeOperandKind.r64_reg or OpCodeOperandKind.r64_opcode or OpCodeOperandKind.r64_rm: ops[i] = RandGpr(64); break;
                    case OpCodeOperandKind.r8_or_mem or OpCodeOperandKind.r16_or_mem or OpCodeOperandKind.r32_or_mem or OpCodeOperandKind.r64_or_mem:
                    {
                        int bits = k switch { OpCodeOperandKind.r8_or_mem => 8, OpCodeOperandKind.r16_or_mem => 16, OpCodeOperandKind.r32_or_mem => 32, _ => 64 };
                        bool regBitOffset = bitTest && oc.OpCount > 1 && oc.GetOpKind(1) is not (OpCodeOperandKind.imm8);
                        ops[i] = _rng.Next(3) == 0 && !regBitOffset ? RandMem(memSize, pre) : RandGpr(bits);
                        break;
                    }
                    case OpCodeOperandKind.mem: ops[i] = RandMem(memSize, pre); break;
                    case OpCodeOperandKind.xmm_reg or OpCodeOperandKind.xmm_rm: ops[i] = RandXmm(); break;
                    case OpCodeOperandKind.xmm_or_mem: ops[i] = _rng.Next(3) == 0 ? RandMem(memSize, pre) : RandXmm(); break;
                    case OpCodeOperandKind.al: ops[i] = Register.AL; break;
                    case OpCodeOperandKind.ax: ops[i] = Register.AX; break;
                    case OpCodeOperandKind.eax: ops[i] = Register.EAX; break;
                    case OpCodeOperandKind.rax: ops[i] = Register.RAX; break;
                    case OpCodeOperandKind.cl:
                        countValue = _rng.Next(0, 40);
                        if (m is Mnemonic.Shld or Mnemonic.Shrd && OperandBits(oc, 0) == 16) countValue = _rng.Next(0, 17);
                        pre.Add(new SnippetItem(Instruction.Create(Code.Mov_r32_imm32, Register.ECX, (uint)countValue)));
                        ops[i] = Register.CL;
                        break;
                    case OpCodeOperandKind.imm8_const_1: ops[i] = 1L; countValue = 1; break;
                    case OpCodeOperandKind.imm8:
                    {
                        long v = m is Mnemonic.Shl or Mnemonic.Shr or Mnemonic.Sar or Mnemonic.Rol or Mnemonic.Ror or Mnemonic.Shld or Mnemonic.Shrd
                            ? _rng.Next(0, 40) : _rng.Next(0, 256);
                        if (m is Mnemonic.Shld or Mnemonic.Shrd && OperandBits(oc, 0) == 16) v = _rng.Next(0, 17);
                        if (m is Mnemonic.Shl or Mnemonic.Shr or Mnemonic.Sar or Mnemonic.Rol or Mnemonic.Ror or Mnemonic.Shld or Mnemonic.Shrd) countValue = (int)v;
                        ops[i] = v;
                        break;
                    }
                    case OpCodeOperandKind.imm8sex16 or OpCodeOperandKind.imm8sex32 or OpCodeOperandKind.imm8sex64: ops[i] = RandImm(8, true); break;
                    case OpCodeOperandKind.imm16: ops[i] = RandImm(16, false); break;
                    case OpCodeOperandKind.imm32: ops[i] = RandImm(32, false); break;
                    case OpCodeOperandKind.imm32sex64: ops[i] = RandImm(32, true); break;
                    case OpCodeOperandKind.imm64: ops[i] = RandImm(64, true); break;
                    default: bad = true; break;
                }
            }
            if (bad) continue;
            Instruction ins;
            try { ins = Create(code, ops); }
            catch (ArgumentException) { continue; }
            if (!Encodable(ins)) continue;
            foreach (var p in pre) items.Add(p);
            Add(items, ins);
            UpdateFlags(ins, countValue);
            return;
        }
    }

    private static int OperandBits(OpCodeInfo oc, int i) => oc.GetOpKind(i) switch
    {
        OpCodeOperandKind.r16_reg or OpCodeOperandKind.r16_or_mem or OpCodeOperandKind.r16_opcode => 16,
        OpCodeOperandKind.r32_reg or OpCodeOperandKind.r32_or_mem or OpCodeOperandKind.r32_opcode => 32,
        OpCodeOperandKind.r8_reg or OpCodeOperandKind.r8_or_mem => 8,
        _ => 64,
    };

    private static int MemSizeOf(Code code)
    {
        int s = code.ToOpCode().MemorySize.GetSize();
        return s > 0 ? s : InferMemSize(code);
    }

    private static int InferMemSize(Code code)
    {
        var name = code.ToString();
        if (name.Contains("m128") || name.Contains("xmmm128")) return 16;
        if (name.Contains("m64")) return 8;
        if (name.Contains("m32")) return 4;
        if (name.Contains("m16")) return 2;
        if (name.Contains("m8")) return 1;
        return 8;
    }

    private static bool Encodable(in Instruction ins)
    {
        var w = new CodeWriterImpl();
        var enc = Encoder.Create(64, w);
        return enc.TryEncode(ins, 0x10000, out _, out _);
    }

    private static Instruction Create(Code code, object[] ops)
    {
        // Iced has int/uint immediate overloads for most shapes (long only for "reg, imm").
        static Instruction WithImm(long v, Func<int, Instruction> asInt, Func<uint, Instruction> asUInt) =>
            v is >= int.MinValue and <= int.MaxValue ? asInt((int)v) : v is >= 0 and <= uint.MaxValue ? asUInt((uint)v) : throw new ArgumentException();
        return ops.Length switch
        {
            0 => Instruction.Create(code),
            1 => ops[0] switch
            {
                Register r => Instruction.Create(code, r),
                MemoryOperand mo => Instruction.Create(code, mo),
                long v => WithImm(v, i => Instruction.Create(code, i), u => Instruction.Create(code, u)),
                _ => throw new ArgumentException(),
            },
            2 => (ops[0], ops[1]) switch
            {
                (Register a, Register b) => Instruction.Create(code, a, b),
                (Register a, MemoryOperand b) => Instruction.Create(code, a, b),
                (MemoryOperand a, Register b) => Instruction.Create(code, a, b),
                (Register a, long v) => Instruction.Create(code, a, v),
                (MemoryOperand a, long v) => WithImm(v, i => Instruction.Create(code, a, i), u => Instruction.Create(code, a, u)),
                _ => throw new ArgumentException(),
            },
            3 => (ops[0], ops[1], ops[2]) switch
            {
                (Register a, Register b, long v) => WithImm(v, i => Instruction.Create(code, a, b, i), u => Instruction.Create(code, a, b, u)),
                (Register a, MemoryOperand b, long v) => WithImm(v, i => Instruction.Create(code, a, b, i), u => Instruction.Create(code, a, b, u)),
                (MemoryOperand a, Register b, long v) => WithImm(v, i => Instruction.Create(code, a, b, i), u => Instruction.Create(code, a, b, u)),
                (Register a, Register b, Register c) => Instruction.Create(code, a, b, c),
                (MemoryOperand a, Register b, Register c) => Instruction.Create(code, a, b, c),
                _ => throw new ArgumentException(),
            },
            _ => throw new ArgumentException(),
        };
    }

    private void UpdateFlags(in Instruction ins, int count)
    {
        var m = ins.Mnemonic;
        int w = FlagModel.Width(ins);
        switch (m)
        {
            case Mnemonic.Add or Mnemonic.Sub or Mnemonic.Cmp or Mnemonic.Adc or Mnemonic.Sbb or Mnemonic.Neg or
                Mnemonic.And or Mnemonic.Or or Mnemonic.Xor or Mnemonic.Test or
                Mnemonic.Ucomiss or Mnemonic.Ucomisd or Mnemonic.Comiss or Mnemonic.Comisd:
                _defined = Fl.All;
                break;
            case Mnemonic.Inc or Mnemonic.Dec:
                _defined |= Fl.All & ~Fl.CF;
                break;
            case Mnemonic.Shl or Mnemonic.Shr or Mnemonic.Sar:
            {
                int c = count & (w == 64 ? 63 : 31);
                if (c == 0) break;
                _defined = Fl.All;
                if (c != 1) _defined &= ~Fl.OF;
                if (w <= 16 && c >= w) _defined &= ~Fl.CF;
                break;
            }
            case Mnemonic.Rol or Mnemonic.Ror:
            {
                int c = count & (w == 64 ? 63 : 31);
                if (c == 0) break;
                _defined |= Fl.CF;
                if (c == 1) _defined |= Fl.OF; else _defined &= ~Fl.OF;
                break;
            }
            case Mnemonic.Shld or Mnemonic.Shrd:
            {
                int c = count & (w == 64 ? 63 : 31);
                if (c == 0) break;
                _defined = Fl.All;
                if (c != 1) _defined &= ~Fl.OF;
                break;
            }
            case Mnemonic.Mul or Mnemonic.Imul:
                _defined = Fl.CF | Fl.OF;
                break;
            case Mnemonic.Bt or Mnemonic.Bts or Mnemonic.Btr or Mnemonic.Btc:
                _defined = (_defined & Fl.ZF) | Fl.CF;
                break;
        }
    }

    private void EmitConditionConsumer(List<SnippetItem> items)
    {
        var ccs = Enum.GetValues<ConditionCode>().Where(c => c != ConditionCode.None && (FlagModel.FlagsOf(c) & ~_defined) == 0).ToList();
        if (ccs.Count == 0) { EmitRandom(items); return; }
        var cc = ccs[_rng.Next(ccs.Count)];
        int kind = _rng.Next(3);
        if (kind == 0)
        {
            var code = SetccCode(cc);
            Add(items, _rng.Next(3) == 0 ? Instruction.Create(code, RandMem(1, items)) : Instruction.Create(code, RandGpr(8)));
        }
        else if (kind == 1)
        {
            int bits = _rng.Next(4) == 0 ? 16 : _rng.Next(2) == 0 ? 32 : 64;
            var code = CmovCode(cc, bits);
            var dst = RandGpr(bits);
            Add(items, _rng.Next(3) == 0 ? Instruction.Create(code, dst, RandMem(bits / 8, items)) : Instruction.Create(code, dst, RandGpr(bits)));
        }
        else
        {
            AddBranch(items, JccCode(cc));
        }
    }

    private void EmitJmp(List<SnippetItem> items) => AddBranch(items, Code.Jmp_rel32_64);

    private void EmitPushPop(List<SnippetItem> items)
    {
        switch (_rng.Next(5))
        {
            case 0: Add(items, Instruction.Create(Code.Push_r64, RandGpr(64))); break;
            case 1: Add(items, Instruction.Create(Code.Push_rm64, RandMem(8, items))); break;
            case 2: Add(items, Instruction.Create(Code.Pushq_imm32, (int)RandImm(32, true))); break;
            case 3: Add(items, Instruction.Create(Code.Pop_r64, RandGpr(64))); break;
            default: Add(items, Instruction.Create(Code.Pop_rm64, RandMem(8, items))); break;
        }
    }

    private void EmitRepMovsq(List<SnippetItem> items)
    {
        int src = _rng.Next(0, 0x800) & ~7, dst = 0x1000 + (_rng.Next(0, 0x800) & ~7);
        Add(items, Instruction.Create(Code.Lea_r64_m, Register.RSI, new MemoryOperand(Register.R15, src)));
        Add(items, Instruction.Create(Code.Lea_r64_m, Register.RDI, new MemoryOperand(Register.R15, dst)));
        Add(items, Instruction.Create(Code.Mov_r32_imm32, Register.ECX, (uint)_rng.Next(0, 17)));
        Add(items, Instruction.CreateRepMovsq(64));
    }

    private void EmitDivision(List<SnippetItem> items)
    {
        bool signed = _rng.Next(2) == 0;
        int bits = _rng.Next(6) switch { 0 => 8, 1 => 16, 2 or 3 => 32, _ => 64 };
        if (signed && bits < 32) bits = 32; // no cbw/cwd in the game; idiv8/16 need them
        bool mem = _rng.Next(4) == 0;
        var divisorReg = bits switch { 8 => Register.BL, 16 => Register.BX, 32 => Register.EBX, _ => Register.RBX };
        ulong d;
        do d = (ulong)RandImm(bits == 64 ? 64 : bits, signed); while (d == 0 || (signed && (long)d == -1) || (bits < 64 && (d & ((1UL << bits) - 1)) == 0));
        if (bits == 64) Add(items, Instruction.Create(Code.Mov_r64_imm64, Register.RBX, d));
        else Add(items, Instruction.Create(Code.Mov_r32_imm32, Register.EBX, (uint)(d & (bits == 32 ? 0xffffffffUL : (1UL << bits) - 1))));
        if (signed)
        {
            Add(items, Instruction.Create(bits == 64 ? Code.Cqo : Code.Cdq));
        }
        else
        {
            switch (bits)
            {
                case 8: Add(items, Instruction.Create(Code.Movzx_r32_rm8, Register.EAX, Register.AL)); break;
                case 16: Add(items, Instruction.Create(Code.Xor_r32_rm32, Register.EDX, Register.EDX)); break;
                default:
                {
                    // High half below the divisor so the quotient fits.
                    ulong mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
                    ulong dv = d & mask;
                    ulong hi = (ulong)_rng.NextInt64() % dv;
                    if (bits == 64) Add(items, Instruction.Create(Code.Mov_r64_imm64, Register.RDX, hi));
                    else Add(items, Instruction.Create(Code.Mov_r32_imm32, Register.EDX, (uint)hi));
                    break;
                }
            }
        }
        var code = (signed, bits) switch
        {
            (false, 8) => Code.Div_rm8, (false, 16) => Code.Div_rm16, (false, 32) => Code.Div_rm32, (false, _) => Code.Div_rm64,
            (true, 32) => Code.Idiv_rm32, (true, _) => Code.Idiv_rm64,
        };
        if (mem)
        {
            var slot = new MemoryOperand(Register.R15, ScratchSize - 32);
            var store = bits switch { 8 => Code.Mov_rm8_r8, 16 => Code.Mov_rm16_r16, 32 => Code.Mov_rm32_r32, _ => Code.Mov_rm64_r64 };
            Add(items, Instruction.Create(store, slot, divisorReg));
            Add(items, Instruction.Create(code, slot));
        }
        else Add(items, Instruction.Create(code, divisorReg));
        _defined = Fl.None;
    }

    private static Code SetccCode(ConditionCode cc) => cc switch
    {
        ConditionCode.o => Code.Seto_rm8, ConditionCode.no => Code.Setno_rm8, ConditionCode.b => Code.Setb_rm8,
        ConditionCode.ae => Code.Setae_rm8, ConditionCode.e => Code.Sete_rm8, ConditionCode.ne => Code.Setne_rm8,
        ConditionCode.be => Code.Setbe_rm8, ConditionCode.a => Code.Seta_rm8, ConditionCode.s => Code.Sets_rm8,
        ConditionCode.ns => Code.Setns_rm8, ConditionCode.p => Code.Setp_rm8, ConditionCode.np => Code.Setnp_rm8,
        ConditionCode.l => Code.Setl_rm8, ConditionCode.ge => Code.Setge_rm8, ConditionCode.le => Code.Setle_rm8,
        _ => Code.Setg_rm8,
    };

    private static Code JccCode(ConditionCode cc) => cc switch
    {
        ConditionCode.o => Code.Jo_rel32_64, ConditionCode.no => Code.Jno_rel32_64, ConditionCode.b => Code.Jb_rel32_64,
        ConditionCode.ae => Code.Jae_rel32_64, ConditionCode.e => Code.Je_rel32_64, ConditionCode.ne => Code.Jne_rel32_64,
        ConditionCode.be => Code.Jbe_rel32_64, ConditionCode.a => Code.Ja_rel32_64, ConditionCode.s => Code.Js_rel32_64,
        ConditionCode.ns => Code.Jns_rel32_64, ConditionCode.p => Code.Jp_rel32_64, ConditionCode.np => Code.Jnp_rel32_64,
        ConditionCode.l => Code.Jl_rel32_64, ConditionCode.ge => Code.Jge_rel32_64, ConditionCode.le => Code.Jle_rel32_64,
        _ => Code.Jg_rel32_64,
    };

    private static Code CmovCode(ConditionCode cc, int bits)
    {
        var name = "Cmov" + cc switch
        {
            ConditionCode.o => "o", ConditionCode.no => "no", ConditionCode.b => "b", ConditionCode.ae => "ae",
            ConditionCode.e => "e", ConditionCode.ne => "ne", ConditionCode.be => "be", ConditionCode.a => "a",
            ConditionCode.s => "s", ConditionCode.ns => "ns", ConditionCode.p => "p", ConditionCode.np => "np",
            ConditionCode.l => "l", ConditionCode.ge => "ge", ConditionCode.le => "le", _ => "g",
        } + $"_r{bits}_rm{bits}";
        return Enum.Parse<Code>(name);
    }

    private sealed class CodeWriterImpl : CodeWriter
    {
        public override void WriteByte(byte value) { }
    }
}
