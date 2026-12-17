using System.Buffers.Binary;
using System.Text;

namespace Bonk.Elf;

public sealed class ElfSection
{
    public const uint SHT_PROGBITS = 1, SHT_SYMTAB = 2, SHT_STRTAB = 3, SHT_RELA = 4, SHT_NOBITS = 8, SHT_DYNSYM = 11;
    public const ulong SHF_WRITE = 1, SHF_ALLOC = 2, SHF_EXECINSTR = 4;

    public required int Index { get; init; }
    public required string Name { get; init; }
    public required uint Type { get; init; }
    public required ulong Flags { get; init; }
    public required ulong Address { get; init; }
    public required ulong Offset { get; init; }
    public required ulong Size { get; init; }
    public required uint Link { get; init; }
    public required uint Info { get; init; }
    public required ulong AddrAlign { get; init; }
    public required ulong EntSize { get; init; }

    public ulong End => Address + Size;
    public bool IsExecutable => (Flags & SHF_EXECINSTR) != 0;
    public bool IsWritable => (Flags & SHF_WRITE) != 0;
    public bool IsAlloc => (Flags & SHF_ALLOC) != 0;
    public bool HasFileData => Type != SHT_NOBITS;
    public bool Contains(ulong va) => va >= Address && va < End;

    public override string ToString() => $"{Name} [{Address:x}..{End:x})";
}

public readonly record struct ElfSymbol(
    string Name, ulong Value, ulong Size, byte Info, byte Other, ushort SectionIndex, bool IsDynamic)
{
    public const byte STT_NOTYPE = 0, STT_OBJECT = 1, STT_FUNC = 2, STT_SECTION = 3, STT_FILE = 4, STT_TLS = 6;
    public const byte STB_LOCAL = 0, STB_GLOBAL = 1, STB_WEAK = 2;

    public byte Type => (byte)(Info & 0xF);
    public byte Bind => (byte)(Info >> 4);
    public bool IsDefined => SectionIndex != 0;
    public bool IsFunction => Type == STT_FUNC;
}

public enum RelocType : uint
{
    None = 0,
    R64 = 1,
    PC32 = 2,
    GlobDat = 6,
    JumpSlot = 7,
    Relative = 8,
    DtpMod64 = 16,
    DtpOff64 = 17,
    TpOff64 = 18,
    IRelative = 37,
}

/// <param name="Offset">Virtual address patched by the relocation.</param>
/// <param name="Symbol">Index into <see cref="ElfFile.DynamicSymbols"/> (0 = none).</param>
public readonly record struct ElfRelocation(ulong Offset, RelocType Type, uint Symbol, long Addend, bool FromPlt);

/// <summary>
/// Minimal, read-only ELF64 little-endian loader (x86-64 shared objects). Holds the whole file in memory.
/// </summary>
public sealed class ElfFile
{
    public const ushort EM_X86_64 = 62, EM_AARCH64 = 183;

    public string Path { get; }
    public byte[] Data { get; }
    public ushort Machine { get; }
    public ushort ElfType { get; }
    public IReadOnlyList<ElfSection> Sections { get; }
    public IReadOnlyList<ElfSymbol> Symbols { get; }
    public IReadOnlyList<ElfSymbol> DynamicSymbols { get; }
    public IReadOnlyList<ElfRelocation> Relocations { get; }

    private readonly ElfSection[] _allocSorted;

    private ElfFile(string path, byte[] data)
    {
        Path = path;
        Data = data;
        var s = data.AsSpan();
        if (s.Length < 64 || s[0] != 0x7F || s[1] != (byte)'E' || s[2] != (byte)'L' || s[3] != (byte)'F')
            throw new InvalidDataException($"{path}: not an ELF file");
        if (s[4] != 2) throw new InvalidDataException($"{path}: only ELF64 is supported");
        if (s[5] != 1) throw new InvalidDataException($"{path}: only little-endian ELF is supported");

        ElfType = U16(s, 16);
        Machine = U16(s, 18);
        ulong shoff = U64(s, 40);
        ushort shentsize = U16(s, 58), shnum = U16(s, 60), shstrndx = U16(s, 62);
        if (shentsize != 64) throw new InvalidDataException($"{path}: unexpected section header size {shentsize}");

        var raw = new (uint name, uint type, ulong flags, ulong addr, ulong off, ulong size, uint link, uint info, ulong align, ulong entsize)[shnum];
        for (int i = 0; i < shnum; i++)
        {
            var h = s.Slice(checked((int)(shoff + (ulong)i * 64)), 64);
            raw[i] = (U32(h, 0), U32(h, 4), U64(h, 8), U64(h, 16), U64(h, 24), U64(h, 32), U32(h, 40), U32(h, 44), U64(h, 48), U64(h, 56));
        }

        var shstr = raw[shstrndx];
        var sections = new ElfSection[shnum];
        for (int i = 0; i < shnum; i++)
        {
            var r = raw[i];
            sections[i] = new ElfSection
            {
                Index = i,
                Name = CStr(s, (long)(shstr.off + r.name)),
                Type = r.type, Flags = r.flags, Address = r.addr, Offset = r.off, Size = r.size,
                Link = r.link, Info = r.info, AddrAlign = r.align, EntSize = r.entsize,
            };
        }
        Sections = sections;
        _allocSorted = sections.Where(x => x.IsAlloc && x.Size > 0).OrderBy(x => x.Address).ToArray();

        Symbols = ReadSymbols(sections.FirstOrDefault(x => x.Type == ElfSection.SHT_SYMTAB), dynamic: false);
        DynamicSymbols = ReadSymbols(sections.FirstOrDefault(x => x.Type == ElfSection.SHT_DYNSYM), dynamic: true);

        var relocs = new List<ElfRelocation>();
        foreach (var sec in sections.Where(x => x.Type == ElfSection.SHT_RELA))
        {
            bool plt = sec.Name == ".rela.plt";
            int n = (int)(sec.Size / 24);
            relocs.Capacity = relocs.Count + n;
            for (int i = 0; i < n; i++)
            {
                var r = s.Slice((int)sec.Offset + i * 24, 24);
                ulong info = U64(r, 8);
                relocs.Add(new ElfRelocation(U64(r, 0), (RelocType)(uint)(info & 0xFFFFFFFF), (uint)(info >> 32), (long)U64(r, 16), plt));
            }
        }
        Relocations = relocs;
    }

    public static ElfFile Load(string path) => new(path, File.ReadAllBytes(path));

    public ElfSection? Section(string name) => Sections.FirstOrDefault(x => x.Name == name);

    public ElfSection RequireSection(string name) =>
        Section(name) ?? throw new InvalidDataException($"{Path}: missing section '{name}'");

    /// <summary>Finds the allocated section containing <paramref name="va"/>.</summary>
    public ElfSection? SectionAt(ulong va)
    {
        int lo = 0, hi = _allocSorted.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            var sec = _allocSorted[mid];
            if (va < sec.Address) hi = mid - 1;
            else if (va >= sec.End) lo = mid + 1;
            else return sec;
        }
        return null;
    }

    public bool TryVaToOffset(ulong va, out long offset)
    {
        var sec = SectionAt(va);
        if (sec is null || !sec.HasFileData) { offset = -1; return false; }
        offset = (long)(sec.Offset + (va - sec.Address));
        return true;
    }

    public ReadOnlySpan<byte> SpanAt(ulong va, int length)
    {
        var sec = SectionAt(va) ?? throw new ArgumentOutOfRangeException(nameof(va), $"0x{va:x} is not mapped");
        if (!sec.HasFileData) throw new ArgumentOutOfRangeException(nameof(va), $"0x{va:x} is in NOBITS section {sec.Name}");
        ulong avail = sec.End - va;
        if ((ulong)length > avail) length = (int)avail;
        return Data.AsSpan((int)(sec.Offset + (va - sec.Address)), length);
    }

    public ReadOnlySpan<byte> SectionData(ElfSection sec) =>
        sec.HasFileData ? Data.AsSpan((int)sec.Offset, (int)sec.Size) : ReadOnlySpan<byte>.Empty;

    public byte ReadU8(ulong va) => SpanAt(va, 1)[0];
    public ushort ReadU16(ulong va) => BinaryPrimitives.ReadUInt16LittleEndian(SpanAt(va, 2));
    public uint ReadU32(ulong va) => BinaryPrimitives.ReadUInt32LittleEndian(SpanAt(va, 4));
    public int ReadI32(ulong va) => BinaryPrimitives.ReadInt32LittleEndian(SpanAt(va, 4));
    public ulong ReadU64(ulong va) => BinaryPrimitives.ReadUInt64LittleEndian(SpanAt(va, 8));

    public string ReadCString(ulong va, int max = 4096)
    {
        var span = SpanAt(va, max);
        int end = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? span : span[..end]);
    }

    private IReadOnlyList<ElfSymbol> ReadSymbols(ElfSection? symtab, bool dynamic)
    {
        if (symtab is null) return Array.Empty<ElfSymbol>();
        var s = Data.AsSpan();
        var strtab = Sections[(int)symtab.Link];
        int n = (int)(symtab.Size / 24);
        var list = new ElfSymbol[n];
        for (int i = 0; i < n; i++)
        {
            var e = s.Slice((int)symtab.Offset + i * 24, 24);
            uint nameOff = U32(e, 0);
            list[i] = new ElfSymbol(
                Name: CStr(s, (long)(strtab.Offset + nameOff)),
                Value: U64(e, 8), Size: U64(e, 16), Info: e[4], Other: e[5], SectionIndex: U16(e, 6), IsDynamic: dynamic);
        }
        return list;
    }

    private static string CStr(ReadOnlySpan<byte> s, long off)
    {
        var tail = s[(int)off..];
        int end = tail.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? tail : tail[..end]);
    }

    private static ushort U16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16LittleEndian(s[o..]);
    private static uint U32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
    private static ulong U64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s[o..]);
}
