using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using Bonk.Elf;
using Iced.Intel;
using Decoder = Iced.Intel.Decoder;

namespace Bonk.Translator;

/// <summary>
/// Position-independent fingerprint of one function. Identical source compiled with the same toolchain and flags
/// yields the same fingerprint even when it is linked at a different address in a different binary.
/// </summary>
public sealed class FunctionFingerprint
{
    public required ulong Start { get; init; }
    public required ulong Size { get; init; }
    /// <summary>Hash of masked instruction bytes plus content tokens.</summary>
    public required ulong Hash { get; init; }
    /// <summary>Hash of the mnemonic sequence only (coarser; tolerant of register allocation changes).</summary>
    public required ulong ShapeHash { get; init; }
    public required int InstructionCount { get; init; }
    /// <summary>Targets of calls / tail jumps leaving the function, in instruction order.</summary>
    public required ulong[] OutgoingCalls { get; init; }
    /// <summary>Tokens for referenced data that are stable across binaries (strings, GOT symbols).</summary>
    public required string[] DataTokens { get; init; }

    public static FunctionFingerprint Compute(ElfFile elf, SymbolMap symbols, FunctionFde fde)
    {
        var start = fde.Start;
        var end = fde.End;
        if (!elf.TryVaToOffset(start, out long off))
            throw new InvalidDataException($"function 0x{start:x} not backed by file data");

        var code = elf.Data.AsSpan((int)off, (int)fde.Size);
        var reader = new ByteArrayCodeReader(elf.Data, (int)off, (int)fde.Size);
        var decoder = Decoder.Create(64, reader, start, DecoderOptions.None);

        var hash = new XxHash64();
        var shape = new XxHash64();
        var calls = new List<ulong>();
        var tokens = new List<string>();
        Span<byte> buf = stackalloc byte[16];
        Span<byte> four = stackalloc byte[4];
        int count = 0;

        while (decoder.IP < end)
        {
            decoder.Decode(out var ins);
            count++;
            int pos = (int)(ins.IP - start);
            int len = ins.Length;
            if (pos + len > code.Length) break;
            code.Slice(pos, len).CopyTo(buf);
            var insBytes = buf[..len];

            BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)ins.Mnemonic);
            shape.Append(four);

            if (ins.Code == Code.INVALID)
            {
                hash.Append(insBytes);
                continue;
            }

            var co = decoder.GetConstantOffsets(ins);

            // Branches/calls whose target leaves the function: mask the relative displacement, record the edge.
            if (IsNearBranch(ins))
            {
                ulong target = ins.NearBranchTarget;
                bool inside = target >= start && target < end;
                if (!inside)
                {
                    if (co.HasImmediate) insBytes.Slice(co.ImmediateOffset, co.ImmediateSize).Clear();
                    else MaskTrailing(insBytes, ins);
                    if (ins.FlowControl is FlowControl.Call or FlowControl.UnconditionalBranch)
                        calls.Add(target);
                    var plt = symbols.Classify(target);
                    if (plt.Kind == CodeTargetKind.Plt) tokens.Add("P:" + plt.Name);
                }
            }

            // RIP-relative memory operands: mask the displacement, add a token describing what it points at.
            if (ins.IsIPRelativeMemoryOperand)
            {
                if (co.HasDisplacement) insBytes.Slice(co.DisplacementOffset, co.DisplacementSize).Clear();
                var tok = DescribeData(elf, symbols, ins.IPRelativeMemoryAddress);
                tokens.Add(tok);
                var tb = Encoding.UTF8.GetBytes(tok);
                hash.Append(tb);
                if (ins.Mnemonic == Mnemonic.Lea)
                {
                    // `lea reg, [rip+func]` takes a function address: treat as an edge for propagation.
                    var sec = elf.SectionAt(ins.IPRelativeMemoryAddress);
                    if (sec is { IsExecutable: true }) calls.Add(ins.IPRelativeMemoryAddress);
                }
            }

            hash.Append(insBytes);
        }

        return new FunctionFingerprint
        {
            Start = start, Size = fde.Size, Hash = hash.GetCurrentHashAsUInt64(), ShapeHash = shape.GetCurrentHashAsUInt64(),
            InstructionCount = count, OutgoingCalls = calls.ToArray(), DataTokens = tokens.ToArray(),
        };
    }

    private static bool IsNearBranch(in Instruction ins)
    {
        for (int i = 0; i < ins.OpCount; i++)
            if (ins.GetOpKind(i) is OpKind.NearBranch64 or OpKind.NearBranch32 or OpKind.NearBranch16) return true;
        return false;
    }

    private static void MaskTrailing(Span<byte> bytes, in Instruction ins)
    {
        // Near branch encodings end with their rel8/rel32 displacement.
        int rel = ins.Code.ToString().Contains("rel8") ? 1 : 4;
        bytes[^rel..].Clear();
    }

    private static string DescribeData(ElfFile elf, SymbolMap symbols, ulong va)
    {
        if (symbols.GotSlots.TryGetValue(va, out var gotName)) return "G:" + gotName;
        var sec = elf.SectionAt(va);
        if (sec is null) return "U";
        if (sec.IsExecutable)
        {
            var t = symbols.Classify(va);
            return t.Kind == CodeTargetKind.Symbol && t.Address == t.SymbolStart ? "F:" + t.Name : "F";
        }
        if (sec.Name == ".rodata" && sec.HasFileData)
        {
            var s = TryCString(elf, va);
            if (s is not null) return "S:" + s;
            return "R";
        }
        return "D:" + sec.Name;
    }

    private static string? TryCString(ElfFile elf, ulong va)
    {
        var span = elf.SpanAt(va, 128);
        int end = span.IndexOf((byte)0);
        if (end < 4) return null;
        foreach (var b in span[..end])
            if (b is < 0x20 or > 0x7E) return null;
        return Encoding.ASCII.GetString(span[..end]);
    }
}
