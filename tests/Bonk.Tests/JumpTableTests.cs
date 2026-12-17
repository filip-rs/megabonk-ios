using Bonk.Translator.X86;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Bonk.Tests;

/// <summary>Recognition of clang's PIC switch lowering, including bases that are not computed next to the jump.</summary>
public class JumpTableTests
{
    private sealed class Memory(ulong table, int[] entries) : IGuestMemory
    {
        public bool TryReadI32(ulong va, out int value)
        {
            value = 0;
            long i = (long)(va - table) / 4;
            if (va < table || i >= entries.Length) return false;
            value = entries[i];
            return true;
        }
    }

    private const ulong Code = 0x10000, Table = 0x80000;

    private static (GuestFunction Fn, ulong[] Cases) Build(Action<Assembler, Label[]> emit, int cases)
    {
        var a = new Assembler(64);
        var labels = Enumerable.Range(0, cases).Select(_ => a.CreateLabel()).ToArray();
        emit(a, labels);
        for (int i = 0; i < cases; i++)
        {
            a.Label(ref labels[i]);
            a.mov(eax, i);
            a.ret();
        }
        var w = new Writer();
        var res = a.Assemble(w, Code, BlockEncoderOptions.ReturnNewInstructionOffsets);
        var caseAddrs = labels.Select(l => res.GetLabelRIP(l)).ToArray();
        var memory = new Memory(Table, caseAddrs.Select(c => (int)((long)c - (long)Table)).ToArray());
        return (GuestFunction.Build(Code, w.Bytes.ToArray(), null, memory), caseAddrs);
    }

    private static Instruction RipLea(Register r) => Instruction.Create(Iced.Intel.Code.Lea_r64_m, r, new MemoryOperand(Register.RIP, (long)Table));

    private sealed class Writer : CodeWriter
    {
        public List<byte> Bytes { get; } = new();
        public override void WriteByte(byte value) => Bytes.Add(value);
    }

    [Fact]
    public void RecognizesAdjacentPattern()
    {
        var (fn, cases) = Build((a, _) =>
        {
            var def = a.CreateLabel();
            a.cmp(edi, 3);
            a.ja(def);
            a.mov(eax, edi);
            a.AddInstruction(RipLea(Register.RCX));
            a.movsxd(rax, __dword_ptr[rcx + rax * 4]);
            a.add(rax, rcx);
            a.jmp(rax);
            a.Label(ref def);
            a.xor(eax, eax);
            a.ret();
        }, 4);
        var jt = Assert.Single(fn.JumpTables).Value;
        Assert.Equal(cases.Order(), jt.Targets.Order());
    }

    [Fact]
    public void RecognizesBaseHoistedOutOfALoopAndCopiedThroughARegister()
    {
        // The table base lives in a callee-saved register set before the loop; the register is reused for other
        // values elsewhere in the function, so its value is unknown at the jump and every lea of it is a candidate.
        var (fn, cases) = Build((a, _) =>
        {
            var loop = a.CreateLabel();
            var done = a.CreateLabel();
            var other = a.CreateLabel();
            a.test(esi, esi);
            a.je(other);
            a.AddInstruction(RipLea(Register.R13));
            a.Label(ref loop);
            a.cmp(edi, 4);
            a.ja(done);
            a.movzx(edx, di);
            a.mov(rbx, r13);
            a.movsxd(rdx, __dword_ptr[rbx + rdx * 4]);
            a.add(rdx, r13);
            a.jmp(rdx);
            a.Label(ref other);
            a.mov(r13, rsi); // unrelated reuse of r13
            a.jmp(loop);
            a.Label(ref done);
            a.xor(eax, eax);
            a.ret();
        }, 5);
        var jt = Assert.Single(fn.JumpTables).Value;
        Assert.Equal(cases.Order(), jt.Targets.Distinct().Order());
    }
}
