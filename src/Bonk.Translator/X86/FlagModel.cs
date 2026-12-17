using Iced.Intel;

namespace Bonk.Translator.X86;

[Flags]
public enum Fl : byte
{
    None = 0,
    CF = 1,
    PF = 2,
    ZF = 4,
    SF = 8,
    OF = 16,
    All = CF | PF | ZF | SF | OF,
}

/// <summary>How a flag producer's flags can be recomputed later from saved operands (for fused conditions).</summary>
public enum FlagKind : byte
{
    /// <summary>Flags are only ever materialized into the per-flag locals at the producer.</summary>
    Opaque,
    Sub,
    Add,
    Logic,
    Inc,
    Dec,
    Neg,
    UcomiF32,
    UcomiF64,
}

public readonly record struct FlagEffect(Fl Uses, Fl Defs, bool MayDef, FlagKind Kind, int Width);

public static class FlagModel
{
    public static Fl FlagsOf(ConditionCode cc) => cc switch
    {
        ConditionCode.o or ConditionCode.no => Fl.OF,
        ConditionCode.b or ConditionCode.ae => Fl.CF,
        ConditionCode.e or ConditionCode.ne => Fl.ZF,
        ConditionCode.be or ConditionCode.a => Fl.CF | Fl.ZF,
        ConditionCode.s or ConditionCode.ns => Fl.SF,
        ConditionCode.p or ConditionCode.np => Fl.PF,
        ConditionCode.l or ConditionCode.ge => Fl.SF | Fl.OF,
        ConditionCode.le or ConditionCode.g => Fl.ZF | Fl.SF | Fl.OF,
        _ => Fl.None,
    };

    /// <summary>Operand width in bits of operand 0 (register or memory).</summary>
    public static int Width(in Instruction ins)
    {
        if (ins.OpCount == 0) return 64;
        return ins.Op0Kind switch
        {
            OpKind.Register => ins.Op0Register.GetSize() * 8,
            OpKind.Memory => ins.MemorySize.GetSize() * 8,
            _ => 64,
        };
    }

    public static FlagEffect Of(in Instruction ins)
    {
        int w = Width(ins);
        switch (ins.Mnemonic)
        {
            case Mnemonic.Cmp:
            case Mnemonic.Sub:
                return new(Fl.None, Fl.All, false, FlagKind.Sub, w);
            case Mnemonic.Add:
                return new(Fl.None, Fl.All, false, FlagKind.Add, w);
            case Mnemonic.And:
            case Mnemonic.Or:
            case Mnemonic.Xor:
            case Mnemonic.Test:
                return new(Fl.None, Fl.All, false, FlagKind.Logic, w);
            case Mnemonic.Inc:
                return new(Fl.None, Fl.All & ~Fl.CF, false, FlagKind.Inc, w);
            case Mnemonic.Dec:
                return new(Fl.None, Fl.All & ~Fl.CF, false, FlagKind.Dec, w);
            case Mnemonic.Neg:
                return new(Fl.None, Fl.All, false, FlagKind.Neg, w);
            case Mnemonic.Adc:
            case Mnemonic.Sbb:
                return new(Fl.CF, Fl.All, false, FlagKind.Opaque, w);
            case Mnemonic.Ucomiss:
            case Mnemonic.Comiss:
                return new(Fl.None, Fl.All, false, FlagKind.UcomiF32, 32);
            case Mnemonic.Ucomisd:
            case Mnemonic.Comisd:
                return new(Fl.None, Fl.All, false, FlagKind.UcomiF64, 64);
            case Mnemonic.Mul:
            case Mnemonic.Imul:
            case Mnemonic.Div:
            case Mnemonic.Idiv:
                return new(Fl.None, Fl.All, false, FlagKind.Opaque, w);
            case Mnemonic.Bt:
            case Mnemonic.Bts:
            case Mnemonic.Btr:
            case Mnemonic.Btc:
                // ZF is left unchanged; OF/SF/PF are undefined.
                return new(Fl.None, Fl.CF | Fl.OF | Fl.SF | Fl.PF, false, FlagKind.Opaque, w);
            case Mnemonic.Shl:
            case Mnemonic.Shr:
            case Mnemonic.Sar:
            case Mnemonic.Rol:
            case Mnemonic.Ror:
            case Mnemonic.Shld:
            case Mnemonic.Shrd:
            {
                var defs = ins.Mnemonic is Mnemonic.Rol or Mnemonic.Ror ? Fl.CF | Fl.OF : Fl.All;
                int countOp = ins.Mnemonic is Mnemonic.Shld or Mnemonic.Shrd ? 2 : 1;
                if (GuestFunction.IsImmediate(ins.GetOpKind(countOp)))
                {
                    int masked = (int)(ins.GetImmediate(countOp) & (w == 64 ? 63u : 31u));
                    return masked == 0 ? default : new(Fl.None, defs, false, FlagKind.Opaque, w);
                }
                // Count in CL: a zero count leaves the flags unchanged.
                return new(Fl.None, defs, true, FlagKind.Opaque, w);
            }
            case Mnemonic.Call:
                // Flags are not preserved across calls; model as an opaque definition.
                return new(Fl.None, Fl.All, false, FlagKind.Opaque, 64);
        }
        if (ins.ConditionCode != ConditionCode.None)
            return new(FlagsOf(ins.ConditionCode), Fl.None, false, FlagKind.Opaque, w);
        return default;
    }

    public static bool IsFusible(FlagKind k) => k != FlagKind.Opaque;
}
