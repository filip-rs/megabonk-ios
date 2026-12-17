using System.Buffers.Binary;
using Bonk.Elf;

namespace Bonk.Il2Cpp;

/// <summary>
/// The data half of GameAssembly.so as a file the native runtime maps at an arbitrary base: every non-code
/// allocated section (.rodata, .data.rel.ro, .got, .data, .bss, ...) at its original virtual address, plus the list of
/// pointer slots that hold image-relative addresses. Code ranges are only reserved; translated code never reads them.
///
/// Format (little-endian):
///   header   { char magic[8] = "BONKIMG1"; u64 vaEnd; u32 sectionCount; u32 relocCount; u64 dataOffset; }
///   sections { u64 va; u64 size; u64 fileOffset; u32 flags; u32 reserved; } * sectionCount   (fileOffset 0 = zero-filled)
///   relocs   u32 va * relocCount     (slot += base when loading; the slot already holds the target va)
///   data     section contents, each 16-byte aligned
/// </summary>
public static class DataImage
{
    public const uint FlagWritable = 1;

    private static readonly string[] SectionPrefixes =
        [".rodata", ".data", ".got", ".bss", ".init_array", ".fini_array", ".ctors", ".dtors", ".tm_clone_table"];

    public sealed record Summary(ulong VaEnd, int Sections, long DataBytes, long ZeroBytes, int Relocations, int SymbolRelocations,
        IReadOnlyList<(ulong Slot, string Symbol)> UnresolvedSymbols);

    public static bool IsImageSection(ElfSection s) =>
        s.IsAlloc && !s.IsExecutable && s.Size > 0 && (s.Flags & 0x400) == 0 /* SHF_TLS */ &&
        SectionPrefixes.Any(p => s.Name == p || s.Name.StartsWith(p + ".", StringComparison.Ordinal));

    /// <summary>Writes the image. Pointer slots listed in <paramref name="overrides"/> are left zero (the loader fills them).</summary>
    public static Summary Write(ElfFile elf, string path, IReadOnlySet<ulong>? overrides = null)
    {
        var sections = elf.Sections.Where(IsImageSection).OrderBy(s => s.Address).ToList();
        ulong vaEnd = elf.Sections.Where(s => s.IsAlloc).Max(s => s.End);
        vaEnd = (vaEnd + 0xFFFF) & ~0xFFFFul;
        if (vaEnd > uint.MaxValue) throw new NotSupportedException("image larger than 4 GB");

        var contents = sections.Select(s => s.HasFileData ? elf.SectionData(s).ToArray() : null).ToList();
        var relocs = new List<uint>();
        var unresolved = new List<(ulong, string)>();
        int symbolic = 0;
        foreach (var r in elf.Relocations)
        {
            int si = sections.FindIndex(s => s.Contains(r.Offset));
            if (si < 0 || contents[si] is not { } bytes) continue;
            var slot = bytes.AsSpan((int)(r.Offset - sections[si].Address), 8);
            if (overrides?.Contains(r.Offset) == true) { slot.Clear(); continue; }
            if (r.Type == RelocType.Relative)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(slot, (ulong)r.Addend);
                relocs.Add((uint)r.Offset);
                continue;
            }
            symbolic++;
            var sym = r.Symbol != 0 ? elf.DynamicSymbols[(int)r.Symbol] : default;
            if (r.Symbol != 0 && sym.IsDefined && r.Type is RelocType.R64 or RelocType.GlobDat)
            {
                // A symbol this image defines itself: same as a relative relocation.
                BinaryPrimitives.WriteUInt64LittleEndian(slot, sym.Value + (ulong)r.Addend);
                relocs.Add((uint)r.Offset);
                continue;
            }
            slot.Clear(); // imports (libc, libstdc++): translated code calls them through bridges, never through these slots
            if (r.Type != RelocType.JumpSlot) unresolved.Add((r.Offset, r.Symbol != 0 ? sym.Name : r.Type.ToString()));
        }
        relocs.Sort();

        using var f = File.Create(path);
        using var w = new BinaryWriter(f);
        long headerSize = 32 + sections.Count * 32L + relocs.Count * 4L;
        long dataOffset = (headerSize + 15) & ~15L;
        w.Write("BONKIMG1"u8);
        w.Write(vaEnd);
        w.Write(sections.Count);
        w.Write(relocs.Count);
        w.Write((ulong)dataOffset);
        long off = dataOffset, dataBytes = 0, zeroBytes = 0;
        var offsets = new long[sections.Count];
        for (int i = 0; i < sections.Count; i++)
        {
            var s = sections[i];
            offsets[i] = contents[i] is null ? 0 : off;
            w.Write(s.Address);
            w.Write(s.Size);
            w.Write((ulong)offsets[i]);
            w.Write(s.IsWritable ? FlagWritable : 0u);
            w.Write(0u);
            if (contents[i] is { } c) { off = (off + c.Length + 15) & ~15L; dataBytes += c.Length; }
            else zeroBytes += (long)s.Size;
        }
        foreach (var r in relocs) w.Write(r);
        for (int i = 0; i < sections.Count; i++)
        {
            if (contents[i] is not { } c) continue;
            w.Write(new byte[offsets[i] - f.Position]);
            w.Write(c);
        }
        return new Summary(vaEnd, sections.Count, dataBytes, zeroBytes, relocs.Count, symbolic, unresolved);
    }
}
