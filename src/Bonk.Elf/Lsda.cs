namespace Bonk.Elf;

/// <summary>One catch clause in an action chain. Filter &gt; 0 = catch(type), &lt; 0 = exception spec, 0 = cleanup.</summary>
/// <param name="TypeInfo">Resolved std::type_info symbol name (e.g. _ZTI23Il2CppExceptionWrapper), "*" for catch(...).</param>
public readonly record struct LsdaAction(long Filter, string? TypeInfo);

/// <summary>A call-site record: calls in [Start, Start+Length) unwind to LandingPad (0 = none) running Actions.</summary>
public readonly record struct LsdaCallSite(ulong Start, ulong Length, ulong LandingPad, IReadOnlyList<LsdaAction> Actions)
{
    public bool IsCleanupOnly => Actions.Count == 0;
}

/// <summary>Itanium C++ ABI language-specific data area (as emitted by GCC/Clang into .gcc_except_table).</summary>
public sealed class Lsda
{
    public required ulong Address { get; init; }
    public required ulong LandingPadBase { get; init; }
    public required IReadOnlyList<LsdaCallSite> CallSites { get; init; }

    public static Lsda Parse(ElfFile elf, RelocationIndex relocs, ulong lsdaAddress, ulong functionStart)
    {
        var r = new VaReader(elf, lsdaAddress);
        byte lpStartEnc = r.U8();
        ulong lpStart = lpStartEnc == DwEhPe.Omit ? functionStart : r.Encoded(lpStartEnc)!.Value;

        byte ttypeEnc = r.U8();
        ulong? ttypeBase = null;
        if (ttypeEnc != DwEhPe.Omit)
        {
            ulong off = r.Uleb();
            ttypeBase = r.Position + off;
        }

        byte csEnc = r.U8();
        ulong csLen = r.Uleb();
        ulong csEnd = r.Position + csLen;
        ulong actionTable = csEnd;

        var raw = new List<(ulong start, ulong len, ulong lp, ulong action)>();
        while (r.Position < csEnd)
        {
            ulong start = r.Encoded(csEnc)!.Value;
            ulong len = r.Encoded(csEnc)!.Value;
            ulong lp = r.Encoded(csEnc)!.Value;
            ulong action = r.Uleb();
            raw.Add((start, len, lp, action));
        }

        var sites = new List<LsdaCallSite>(raw.Count);
        foreach (var (start, len, lp, action) in raw)
        {
            var actions = new List<LsdaAction>();
            if (action != 0)
            {
                ulong pos = actionTable + action - 1;
                for (int guard = 0; guard < 64; guard++)
                {
                    var ar = new VaReader(elf, pos);
                    long filter = ar.Sleb();
                    ulong nextField = ar.Position;
                    long next = ar.Sleb();
                    actions.Add(new LsdaAction(filter, filter > 0 ? ResolveType(elf, relocs, ttypeEnc, ttypeBase, filter) : null));
                    if (next == 0) break;
                    pos = (ulong)((long)nextField + next);
                }
            }
            sites.Add(new LsdaCallSite(lpStart + start, len, lp == 0 ? 0 : lpStart + lp, actions));
        }
        return new Lsda { Address = lsdaAddress, LandingPadBase = lpStart, CallSites = sites };
    }

    private static string ResolveType(ElfFile elf, RelocationIndex relocs, byte enc, ulong? ttypeBase, long filter)
    {
        if (ttypeBase is null) return "?";
        int size = (enc & 0x0F) switch
        {
            DwEhPe.Udata2 or DwEhPe.Sdata2 => 2,
            DwEhPe.Udata4 or DwEhPe.Sdata4 => 4,
            _ => 8,
        };
        ulong entry = ttypeBase.Value - (ulong)filter * (ulong)size;
        // A null entry (catch (...)) is stored as raw 0 even when the encoding is pc-relative.
        if (new VaReader(elf, entry).Encoded((byte)(enc & 0x0F)) == 0) return "*";
        // Read without the indirect bit, then resolve the slot through relocations ourselves.
        ulong slotOrValue = new VaReader(elf, entry).Encoded((byte)(enc & 0x7F))!.Value;
        if ((enc & DwEhPe.Indirect) != 0)
            return relocs.DescribePointer(slotOrValue);
        return relocs.NameOrTypeInfo(slotOrValue);
    }
}

/// <summary>Relocation lookup by patched address, for resolving pointers that are 0 in the file and filled at load time.</summary>
public sealed class RelocationIndex
{
    private readonly ElfFile _elf;
    private readonly Dictionary<ulong, ElfRelocation> _byOffset = new();
    private readonly Dictionary<ulong, string> _symbolAt = new();

    public RelocationIndex(ElfFile elf)
    {
        _elf = elf;
        foreach (var rel in elf.Relocations) _byOffset[rel.Offset] = rel;
        foreach (var s in elf.Symbols.Concat(elf.DynamicSymbols))
            if (s.IsDefined && s.Value != 0 && s.Name.Length > 0) _symbolAt.TryAdd(s.Value, s.Name);
    }

    public bool TryGet(ulong address, out ElfRelocation reloc) => _byOffset.TryGetValue(address, out reloc);

    public string? NameOf(ulong address) => _symbolAt.TryGetValue(address, out var n) ? n : null;

    /// <summary>Describes what a pointer-sized slot will contain after relocation.</summary>
    public string DescribePointer(ulong slot)
    {
        if (_byOffset.TryGetValue(slot, out var rel))
        {
            if (rel.Symbol != 0) return _elf.DynamicSymbols[(int)rel.Symbol].Name;
            if (rel.Type == RelocType.Relative)
                return NameOrTypeInfo((ulong)rel.Addend);
        }
        var raw = _elf.ReadU64(slot);
        return NameOf(raw) ?? $"0x{raw:x}";
    }

    /// <summary>
    /// Names a pointer target: a symbol if there is one, otherwise, if it looks like an Itanium std::type_info
    /// (vtable pointer, then pointer to the mangled name), "typeinfo:&lt;mangled name&gt;".
    /// </summary>
    public string NameOrTypeInfo(ulong address)
    {
        var name = NameOf(address);
        if (name is not null) return name;
        if (_byOffset.TryGetValue(address + 8, out var nameRel) && nameRel.Type == RelocType.Relative)
        {
            try
            {
                var s = _elf.ReadCString((ulong)nameRel.Addend, 256);
                if (s.Length > 0 && s.All(c => c is >= ' ' and <= '~')) return "typeinfo:" + s;
            }
            catch (ArgumentOutOfRangeException) { }
        }
        return $"0x{address:x}";
    }
}
