using Bonk.Elf;
using Iced.Intel;
using Decoder = Iced.Intel.Decoder;

namespace Bonk.Translator;

/// <summary>
/// Finds mutable runtime globals that generated code reads (for example il2cpp_defaults) so the native runtime's own
/// copy can be put in their place. Generated code reaches such globals through GOT slots; a slot is shared when its
/// target is writable data that runtime code also references. The runtime symbol behind a slot is named through the
/// reference build: the matched reference function reads the same global at the same instruction.
/// </summary>
public static class SharedDataResolver
{
    public sealed record SharedSlot(ulong Slot, ulong Target, string? Name, int Votes, int Readers);

    public sealed record Result(IReadOnlyList<SharedSlot> Slots, int GotSlotsRead, IReadOnlyList<ulong> DirectSharedRefs);

    public static Result Find(ElfFile game, RelocationIndex relocs, IEnumerable<(ulong Start, ulong Size)> translated,
        IReadOnlyList<(ulong Start, ulong Size, string? Name)> runtime, ElfFile? reference)
    {
        var got = game.Section(".got");
        bool IsGot(ulong a) => got is not null && got.Contains(a);
        bool IsMutable(ulong a) => game.SectionAt(a) is { } s && s.IsWritable && !s.IsExecutable &&
                                    !s.Name.StartsWith(".data.rel.ro", StringComparison.Ordinal) && !s.Name.StartsWith(".got", StringComparison.Ordinal);
        ulong GotTarget(ulong slot) => relocs.TryGet(slot, out var r) && r.Type == RelocType.Relative ? (ulong)r.Addend : 0;

        var gotReads = new HashSet<ulong>();
        var directReads = new HashSet<ulong>();
        foreach (var (start, size) in translated)
            foreach (var (_, a) in RipRefs(game, start, size))
            {
                if (IsGot(a)) gotReads.Add(a);
                else if (IsMutable(a)) directReads.Add(a);
            }

        // address -> (runtime function index, instruction index)
        var rtRefs = new Dictionary<ulong, List<(int Fn, int Index)>>();
        for (int f = 0; f < runtime.Count; f++)
            foreach (var (idx, a) in RipRefs(game, runtime[f].Start, runtime[f].Size))
            {
                if (!rtRefs.TryGetValue(a, out var l)) rtRefs[a] = l = [];
                l.Add((f, idx));
            }

        var refNames = reference is null ? null : new ReferenceIndex(reference);
        var slots = new List<SharedSlot>();
        foreach (var slot in gotReads.Order())
        {
            ulong target = GotTarget(slot);
            if (target == 0 || !IsMutable(target)) continue;
            var readers = rtRefs.GetValueOrDefault(slot, []).Concat(rtRefs.GetValueOrDefault(target, [])).ToList();
            if (readers.Count == 0) continue;
            var votes = new Dictionary<string, int>(StringComparer.Ordinal);
            if (refNames is not null)
                foreach (var (fn, idx) in readers)
                    if (runtime[fn].Name is { } name && refNames.DataSymbolReadBy(name, idx) is { } sym)
                        votes[sym] = votes.GetValueOrDefault(sym) + 1;
            var best = votes.OrderByDescending(kv => kv.Value).FirstOrDefault();
            slots.Add(new SharedSlot(slot, target, best.Key, best.Value, readers.Count));
        }
        var directShared = directReads.Where(rtRefs.ContainsKey).Order().ToList();
        return new Result(slots, gotReads.Count, directShared);
    }

    /// <summary>RIP-relative memory operands of a function: (instruction index, absolute address).</summary>
    private static IEnumerable<(int Index, ulong Address)> RipRefs(ElfFile elf, ulong start, ulong size)
    {
        if (size == 0 || !elf.TryVaToOffset(start, out _)) yield break;
        var bytes = elf.SpanAt(start, (int)size).ToArray();
        var dec = Decoder.Create(64, new ByteArrayCodeReader(bytes), start);
        int i = 0;
        while (dec.IP < start + size)
        {
            dec.Decode(out var ins);
            if (ins.IsInvalid) yield break;
            if (ins.IsIPRelativeMemoryOperand) yield return (i, ins.IPRelativeMemoryAddress);
            i++;
        }
    }

    /// <summary>Function and data symbols of the reference build (which has a full symbol table).</summary>
    private sealed class ReferenceIndex
    {
        private readonly ElfFile _elf;
        private readonly RelocationIndex _relocs;
        private readonly Dictionary<string, (ulong Start, ulong Size)> _functions = new(StringComparer.Ordinal);
        private readonly (ulong Start, ulong Size, string Name)[] _data;
        private readonly ulong[] _dataStarts;

        public ReferenceIndex(ElfFile elf)
        {
            _elf = elf;
            _relocs = new RelocationIndex(elf);
            foreach (var s in elf.Symbols.Where(s => s.IsDefined && s.IsFunction && s.Size > 0))
                _functions.TryAdd(s.Name, (s.Value, s.Size));
            _data = elf.Symbols.Where(s => s.IsDefined && s.Type == ElfSymbol.STT_OBJECT && s.Size > 0)
                .Select(s => (s.Value, s.Size, s.Name)).OrderBy(s => s.Value).ToArray();
            _dataStarts = _data.Select(d => d.Start).ToArray();
        }

        public string? DataSymbolReadBy(string function, int index)
        {
            if (!_functions.TryGetValue(function, out var f)) return null;
            foreach (var (i, a) in RipRefs(_elf, f.Start, f.Size))
            {
                if (i < index) continue;
                if (i > index) return null;
                ulong target = a;
                if (_elf.SectionAt(a) is { Name: ".got" } && _relocs.TryGet(a, out var r))
                    target = r.Type == RelocType.Relative ? (ulong)r.Addend
                        : r.Symbol != 0 ? _elf.DynamicSymbols[(int)r.Symbol].Value + (ulong)r.Addend : 0;
                int k = Array.BinarySearch(_dataStarts, target);
                if (k < 0) k = ~k - 1;
                return k >= 0 && target < _data[k].Start + _data[k].Size ? _data[k].Name : null;
            }
            return null;
        }
    }
}
