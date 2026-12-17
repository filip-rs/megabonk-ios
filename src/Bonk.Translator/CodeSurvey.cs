using Bonk.Elf;
using Iced.Intel;

namespace Bonk.Translator;

/// <summary>Aggregate facts about a code region that determine what the translator must support.</summary>
public sealed class CodeSurveyResult
{
    public string Section { get; set; } = "";
    public ulong SectionStart { get; set; }
    public ulong SectionSize { get; set; }
    public int Functions { get; set; }
    public int FunctionsWithLsda { get; set; }
    public ulong BytesCoveredByFdes { get; set; }
    /// <summary>Bytes inside the section, outside any FDE, that are not int3/nop padding.</summary>
    public ulong UncoveredNonPaddingBytes { get; set; }
    public long Instructions { get; set; }
    public long InvalidInstructions { get; set; }
    public long LockPrefixed { get; set; }
    public long XchgWithMemory { get; set; }
    public long RepPrefixed { get; set; }
    public long FsSegment { get; set; }
    public long GsSegment { get; set; }
    public long DirectCallsInternal { get; set; }
    public long DirectCallsExternal { get; set; }
    public long TailJumpsExternal { get; set; }
    public long IndirectCallsViaGot { get; set; }
    public long IndirectCallsViaRegister { get; set; }
    public long IndirectCallsViaMemory { get; set; }
    public long IndirectJumps { get; set; }
    public long IndirectJumpsViaGot { get; set; }
    public SortedDictionary<string, long> Mnemonics { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, long> CpuidFeatures { get; } = new(StringComparer.Ordinal);
    /// <summary>Calls/tail-jumps leaving the region, keyed by "kind:name" (symbol, plt import or got import).</summary>
    public SortedDictionary<string, long> ExternalTargets { get; } = new(StringComparer.Ordinal);
    /// <summary>RIP-relative memory operand targets by section name.</summary>
    public SortedDictionary<string, long> RipRelativeBySection { get; } = new(StringComparer.Ordinal);
    public List<string> SampleInvalid { get; } = new();
}

public static class CodeSurvey
{
    /// <param name="fdes">All FDEs of the binary (sorted); only those inside <paramref name="section"/> are surveyed.</param>
    public static CodeSurveyResult Run(ElfFile elf, SymbolMap symbols, ElfSection section, IReadOnlyList<FunctionFde> fdes)
    {
        var res = new CodeSurveyResult { Section = section.Name, SectionStart = section.Address, SectionSize = section.Size };
        var funcs = fdes.Where(f => section.Contains(f.Start)).ToList();
        res.Functions = funcs.Count;
        res.FunctionsWithLsda = funcs.Count(f => f.Lsda is not null);

        // Coverage / gap analysis.
        ulong cursor = section.Address, covered = 0, uncovered = 0;
        var secData = elf.SectionData(section);
        foreach (var f in funcs)
        {
            if (f.Start > cursor) uncovered += CountNonPadding(secData, cursor - section.Address, f.Start - cursor);
            ulong s = Math.Max(f.Start, cursor), e = Math.Min(f.End, section.End);
            if (e > s) covered += e - s;
            cursor = Math.Max(cursor, f.End);
        }
        if (section.End > cursor) uncovered += CountNonPadding(secData, cursor - section.Address, section.End - cursor);
        res.BytesCoveredByFdes = covered;
        res.UncoveredNonPaddingBytes = uncovered;

        var mnemonics = new long[Enum.GetValues<Mnemonic>().Length + 1];
        var features = new Dictionary<CpuidFeature, long>();

        foreach (var f in funcs)
        {
            if (!elf.TryVaToOffset(f.Start, out long off)) continue;
            var reader = new ByteArrayCodeReader(elf.Data, (int)off, (int)f.Size);
            var decoder = Decoder.Create(64, reader, f.Start, DecoderOptions.None);
            while (decoder.IP < f.End)
            {
                decoder.Decode(out var ins);
                res.Instructions++;
                if (ins.Code == Code.INVALID)
                {
                    res.InvalidInstructions++;
                    if (res.SampleInvalid.Count < 20) res.SampleInvalid.Add($"0x{ins.IP:x}");
                    continue;
                }
                mnemonics[(int)ins.Mnemonic]++;
                foreach (var cf in ins.CpuidFeatures)
                    features[cf] = features.GetValueOrDefault(cf) + 1;

                if (ins.HasLockPrefix) res.LockPrefixed++;
                if (ins.HasRepPrefix || ins.HasRepnePrefix) res.RepPrefixed++;
                if (ins.Mnemonic == Mnemonic.Xchg && (ins.Op0Kind == OpKind.Memory || ins.Op1Kind == OpKind.Memory))
                    res.XchgWithMemory++;
                if (HasMemoryOperand(ins))
                {
                    if (ins.MemorySegment == Register.FS) res.FsSegment++;
                    else if (ins.MemorySegment == Register.GS) res.GsSegment++;
                }

                if (ins.IsIPRelativeMemoryOperand)
                {
                    var target = ins.IPRelativeMemoryAddress;
                    var sec = elf.SectionAt(target);
                    Bump(res.RipRelativeBySection, sec?.Name ?? "<unmapped>");
                }

                switch (ins.FlowControl)
                {
                    case FlowControl.Call:
                        if (section.Contains(ins.NearBranchTarget)) res.DirectCallsInternal++;
                        else
                        {
                            res.DirectCallsExternal++;
                            Bump(res.ExternalTargets, Describe(symbols.Classify(ins.NearBranchTarget)));
                        }
                        break;
                    case FlowControl.UnconditionalBranch when ins.Op0Kind == OpKind.NearBranch64:
                        if (ins.NearBranchTarget < f.Start || ins.NearBranchTarget >= f.End)
                        {
                            if (!section.Contains(ins.NearBranchTarget))
                            {
                                res.TailJumpsExternal++;
                                Bump(res.ExternalTargets, Describe(symbols.Classify(ins.NearBranchTarget)));
                            }
                        }
                        break;
                    case FlowControl.IndirectCall:
                        if (ins.IsIPRelativeMemoryOperand && symbols.GotSlots.TryGetValue(ins.IPRelativeMemoryAddress, out var gotName))
                        {
                            res.IndirectCallsViaGot++;
                            Bump(res.ExternalTargets, "got:" + gotName);
                        }
                        else if (ins.Op0Kind == OpKind.Register) res.IndirectCallsViaRegister++;
                        else res.IndirectCallsViaMemory++;
                        break;
                    case FlowControl.IndirectBranch:
                        if (ins.IsIPRelativeMemoryOperand && symbols.GotSlots.TryGetValue(ins.IPRelativeMemoryAddress, out var gotJ))
                        {
                            res.IndirectJumpsViaGot++;
                            Bump(res.ExternalTargets, "got:" + gotJ);
                        }
                        else res.IndirectJumps++;
                        break;
                }
            }
        }

        var names = Enum.GetValues<Mnemonic>();
        foreach (var m in names)
            if (mnemonics[(int)m] > 0) res.Mnemonics[m.ToString().ToLowerInvariant()] = mnemonics[(int)m];
        foreach (var (k, v) in features) res.CpuidFeatures[k.ToString()] = v;
        return res;
    }

    /// <summary>Direct call / tail-jump targets outside <paramref name="section"/>, with how often each is used.</summary>
    public static Dictionary<ulong, long> CollectExternalCallTargets(ElfFile elf, ElfSection section, IReadOnlyList<FunctionFde> fdes)
    {
        var counts = new Dictionary<ulong, long>();
        foreach (var f in fdes)
        {
            if (!section.Contains(f.Start) || !elf.TryVaToOffset(f.Start, out long off)) continue;
            var decoder = Decoder.Create(64, new ByteArrayCodeReader(elf.Data, (int)off, (int)f.Size), f.Start, DecoderOptions.None);
            while (decoder.IP < f.End)
            {
                decoder.Decode(out var ins);
                bool isCall = ins.FlowControl == FlowControl.Call;
                bool isTail = ins.FlowControl == FlowControl.UnconditionalBranch && ins.Op0Kind == OpKind.NearBranch64 &&
                              (ins.NearBranchTarget < f.Start || ins.NearBranchTarget >= f.End);
                if ((isCall || isTail) && !section.Contains(ins.NearBranchTarget))
                    counts[ins.NearBranchTarget] = counts.GetValueOrDefault(ins.NearBranchTarget) + 1;
            }
        }
        return counts;
    }

    private static bool HasMemoryOperand(in Instruction ins)
    {
        for (int i = 0; i < ins.OpCount; i++)
            if (ins.GetOpKind(i) is OpKind.Memory) return true;
        return false;
    }

    private static string Describe(CodeTarget t) => t.Kind switch
    {
        CodeTargetKind.Plt => "plt:" + t.Name,
        CodeTargetKind.Symbol => "sym:" + t.Name + (t.Address != t.SymbolStart ? $"+0x{t.Address - t.SymbolStart:x}" : ""),
        CodeTargetKind.Anonymous => "anon:0x" + t.Address.ToString("x"),
        _ => "unknown:0x" + t.Address.ToString("x"),
    };

    private static void Bump(IDictionary<string, long> d, string key) => d[key] = d.TryGetValue(key, out var v) ? v + 1 : 1;

    private static ulong CountNonPadding(ReadOnlySpan<byte> data, ulong offset, ulong length)
    {
        ulong n = 0;
        var span = data.Slice((int)offset, (int)length);
        // int3 (CC) and the bytes of multi-byte NOPs (66 2E 0F 1F 84 00 ..., 0F 1F 40 00, 90) count as padding.
        foreach (var b in span)
            if (b is not (0xCC or 0x90 or 0x00 or 0x66 or 0x2E or 0x0F or 0x1F or 0x84 or 0x40 or 0x44)) n++;
        return n;
    }
}
