namespace Bonk.Elf;

/// <summary>What a code address resolves to, from the point of view of a caller.</summary>
public enum CodeTargetKind
{
    Unknown,
    /// <summary>Defined function with a symbol (e.g. libil2cpp runtime in .text).</summary>
    Symbol,
    /// <summary>PLT stub that jumps through a GOT slot to an imported (or interposable) symbol.</summary>
    Plt,
    /// <summary>Inside an executable section but not covered by a symbol.</summary>
    Anonymous,
}

public readonly record struct CodeTarget(CodeTargetKind Kind, string? Name, ulong Address, ulong SymbolStart);

/// <summary>
/// Address → symbol lookup (sorted function symbols from .symtab and .dynsym), plus PLT stub → import name.
/// </summary>
public sealed class SymbolMap
{
    private readonly ulong[] _starts;
    private readonly ElfSymbol[] _syms;
    private readonly Dictionary<ulong, string> _pltStubs = new();
    private readonly Dictionary<ulong, string> _gotSlots = new();
    private readonly ElfFile _elf;

    public IReadOnlyDictionary<ulong, string> PltStubs => _pltStubs;
    /// <summary>GOT slot VA → symbol name (GLOB_DAT / JUMP_SLOT / R64 with symbol).</summary>
    public IReadOnlyDictionary<ulong, string> GotSlots => _gotSlots;

    public SymbolMap(ElfFile elf)
    {
        _elf = elf;
        var funcs = elf.Symbols.Concat(elf.DynamicSymbols)
            .Where(s => s.IsDefined && s.Value != 0 && (s.IsFunction || s.Type == ElfSymbol.STT_NOTYPE) && s.Name.Length > 0)
            .GroupBy(s => s.Value)
            // Prefer global names over local ones, then the longest (mangled) name.
            .Select(g => g.OrderByDescending(s => s.Bind != ElfSymbol.STB_LOCAL).ThenByDescending(s => s.Size).ThenByDescending(s => s.Name.Length).First())
            .OrderBy(s => s.Value)
            .ToArray();
        _syms = funcs;
        _starts = funcs.Select(s => s.Value).ToArray();

        foreach (var rel in elf.Relocations)
        {
            if (rel.Symbol == 0) continue;
            if (rel.Type is RelocType.GlobDat or RelocType.JumpSlot or RelocType.R64)
            {
                var sym = elf.DynamicSymbols[(int)rel.Symbol];
                _gotSlots[rel.Offset] = sym.Name;
            }
        }

        foreach (var plt in elf.Sections.Where(s => s.IsExecutable && s.Name.StartsWith(".plt")))
            IndexPlt(plt);
    }

    private void IndexPlt(ElfSection plt)
    {
        // Lazy-binding PLT: 16-byte entries; each starts with `jmp qword ptr [rip+disp32]` (FF 25 disp32),
        // optionally preceded by endbr64 (F3 0F 1E FA) in .plt.sec / IBT layouts.
        var data = _elf.SectionData(plt);
        for (int off = 0; off + 6 <= data.Length; off += 16)
        {
            int p = off;
            if (data[p] == 0xF3 && data[p + 1] == 0x0F && data[p + 2] == 0x1E && data[p + 3] == 0xFA) p += 4;
            if (p + 6 > data.Length) break;
            if (data[p] == 0xFF && data[p + 1] == 0x25)
            {
                int disp = BitConverter.ToInt32(data.Slice(p + 2, 4));
                ulong slot = plt.Address + (ulong)p + 6 + (ulong)(long)disp;
                if (_gotSlots.TryGetValue(slot, out var name))
                    _pltStubs[plt.Address + (ulong)off] = name;
            }
        }
    }

    /// <summary>Finds the function symbol whose [Value, Value+Size) contains the address (or exact start match for size-0 symbols).</summary>
    public ElfSymbol? FindContaining(ulong va)
    {
        int idx = Array.BinarySearch(_starts, va);
        if (idx < 0) idx = ~idx - 1;
        if (idx < 0) return null;
        var s = _syms[idx];
        if (s.Value == va || va < s.Value + Math.Max(s.Size, 1)) return s;
        return null;
    }

    public CodeTarget Classify(ulong va)
    {
        if (_pltStubs.TryGetValue(va, out var import))
            return new CodeTarget(CodeTargetKind.Plt, import, va, va);
        var sym = FindContaining(va);
        if (sym is { } s)
            return new CodeTarget(CodeTargetKind.Symbol, s.Name, va, s.Value);
        var sec = _elf.SectionAt(va);
        return sec is { IsExecutable: true }
            ? new CodeTarget(CodeTargetKind.Anonymous, null, va, 0)
            : new CodeTarget(CodeTargetKind.Unknown, null, va, 0);
    }
}
