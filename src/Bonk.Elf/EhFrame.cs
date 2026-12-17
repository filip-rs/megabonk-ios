namespace Bonk.Elf;

/// <summary>One function described by an FDE in .eh_frame.</summary>
/// <param name="Start">First instruction address.</param>
/// <param name="Size">Length in bytes (pc_range).</param>
/// <param name="Lsda">Address of the language-specific data area (C++ try/catch table), if any.</param>
/// <param name="Personality">Personality routine address from the CIE, if any.</param>
/// <param name="FdeAddress">Address of the FDE record itself.</param>
public readonly record struct FunctionFde(ulong Start, ulong Size, ulong? Lsda, ulong? Personality, ulong FdeAddress)
{
    public ulong End => Start + Size;
}

/// <summary>DWARF exception-handling pointer encodings (DW_EH_PE_*).</summary>
public static class DwEhPe
{
    public const byte Absptr = 0x00, Uleb128 = 0x01, Udata2 = 0x02, Udata4 = 0x03, Udata8 = 0x04,
        Sleb128 = 0x09, Sdata2 = 0x0A, Sdata4 = 0x0B, Sdata8 = 0x0C;
    public const byte Pcrel = 0x10, Textrel = 0x20, Datarel = 0x30, Funcrel = 0x40, Aligned = 0x50;
    public const byte Indirect = 0x80, Omit = 0xFF;
}

/// <summary>
/// Sequential reader over the virtual address space of an <see cref="ElfFile"/>, with DWARF primitives.
/// </summary>
public sealed class VaReader(ElfFile elf, ulong position)
{
    public ulong Position { get; set; } = position;
    public ElfFile Elf { get; } = elf;

    public byte U8() => Elf.ReadU8(Position++);
    public ushort U16() { var v = Elf.ReadU16(Position); Position += 2; return v; }
    public uint U32() { var v = Elf.ReadU32(Position); Position += 4; return v; }
    public ulong U64() { var v = Elf.ReadU64(Position); Position += 8; return v; }

    public ulong Uleb()
    {
        ulong result = 0; int shift = 0;
        while (true)
        {
            byte b = U8();
            result |= (ulong)(b & 0x7F) << shift;
            shift += 7;
            if ((b & 0x80) == 0) return result;
        }
    }

    public long Sleb()
    {
        long result = 0; int shift = 0; byte b;
        do
        {
            b = U8();
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        if (shift < 64 && (b & 0x40) != 0) result |= -1L << shift;
        return result;
    }

    public string CString()
    {
        var s = Elf.ReadCString(Position);
        Position += (ulong)System.Text.Encoding.UTF8.GetByteCount(s) + 1;
        return s;
    }

    /// <summary>Reads a DW_EH_PE-encoded pointer. Returns null for DW_EH_PE_omit.</summary>
    /// <param name="dataRelBase">Base used for DW_EH_PE_datarel (e.g. the .eh_frame_hdr address).</param>
    /// <param name="funcBase">Base used for DW_EH_PE_funcrel.</param>
    public ulong? Encoded(byte encoding, ulong dataRelBase = 0, ulong funcBase = 0)
    {
        if (encoding == DwEhPe.Omit) return null;
        ulong fieldAddr = Position;
        if ((encoding & 0x70) == DwEhPe.Aligned)
        {
            Position = (Position + 7) & ~7UL;
            fieldAddr = Position;
        }
        ulong value = (encoding & 0x0F) switch
        {
            DwEhPe.Absptr => U64(),
            DwEhPe.Uleb128 => Uleb(),
            DwEhPe.Udata2 => U16(),
            DwEhPe.Udata4 => U32(),
            DwEhPe.Udata8 => U64(),
            DwEhPe.Sleb128 => (ulong)Sleb(),
            DwEhPe.Sdata2 => (ulong)(long)(short)U16(),
            DwEhPe.Sdata4 => (ulong)(long)(int)U32(),
            DwEhPe.Sdata8 => U64(),
            _ => throw new InvalidDataException($"unsupported DW_EH_PE value format 0x{encoding:x2} at 0x{fieldAddr:x}"),
        };
        value += (encoding & 0x70) switch
        {
            0 or DwEhPe.Aligned => 0UL,
            DwEhPe.Pcrel => fieldAddr,
            DwEhPe.Datarel => dataRelBase,
            DwEhPe.Funcrel => funcBase,
            _ => throw new InvalidDataException($"unsupported DW_EH_PE application 0x{encoding:x2} at 0x{fieldAddr:x}"),
        };
        if ((encoding & DwEhPe.Indirect) != 0) value = Elf.ReadU64(value);
        return value;
    }
}

/// <summary>Parses .eh_frame_hdr / .eh_frame to enumerate every function with unwind info.</summary>
public static class EhFrameParser
{
    public sealed record Cie(string Augmentation, byte FdeEncoding, byte LsdaEncoding, ulong? Personality, bool HasAugData);

    /// <summary>
    /// Enumerates all FDEs via the sorted binary-search table in .eh_frame_hdr (the same table the unwinder uses).
    /// The result is sorted by start address.
    /// </summary>
    public static List<FunctionFde> ParseFromHeader(ElfFile elf)
    {
        var hdr = elf.RequireSection(".eh_frame_hdr");
        var r = new VaReader(elf, hdr.Address);
        byte version = r.U8();
        if (version != 1) throw new InvalidDataException($".eh_frame_hdr version {version} unsupported");
        byte ehFramePtrEnc = r.U8(), fdeCountEnc = r.U8(), tableEnc = r.U8();
        r.Encoded(ehFramePtrEnc, hdr.Address);
        ulong count = r.Encoded(fdeCountEnc, hdr.Address) ?? 0;
        if (tableEnc == DwEhPe.Omit || count == 0)
            throw new InvalidDataException(".eh_frame_hdr has no search table");

        var cies = new Dictionary<ulong, Cie>();
        var result = new List<FunctionFde>(checked((int)count));
        for (ulong i = 0; i < count; i++)
        {
            ulong initial = r.Encoded(tableEnc, hdr.Address)!.Value;
            ulong fdeAddr = r.Encoded(tableEnc, hdr.Address)!.Value;
            var fde = ParseFde(elf, fdeAddr, cies);
            if (fde.Start != initial)
                throw new InvalidDataException($"FDE at 0x{fdeAddr:x} starts at 0x{fde.Start:x}, table says 0x{initial:x}");
            result.Add(fde);
        }
        return result;
    }

    public static FunctionFde ParseFde(ElfFile elf, ulong fdeAddr, Dictionary<ulong, Cie>? cieCache = null)
    {
        cieCache ??= new();
        var r = new VaReader(elf, fdeAddr);
        ulong length = r.U32();
        if (length == 0xFFFFFFFF) length = r.U64();
        if (length == 0) throw new InvalidDataException($"zero-length FDE at 0x{fdeAddr:x}");
        ulong idFieldAddr = r.Position;
        uint ciePtr = r.U32();
        if (ciePtr == 0) throw new InvalidDataException($"0x{fdeAddr:x} is a CIE, not an FDE");
        ulong cieAddr = idFieldAddr - ciePtr;
        if (!cieCache.TryGetValue(cieAddr, out var cie))
            cieCache[cieAddr] = cie = ParseCie(elf, cieAddr);

        ulong start = r.Encoded(cie.FdeEncoding)!.Value;
        ulong size = r.Encoded((byte)(cie.FdeEncoding & 0x0F))!.Value;
        ulong? lsda = null;
        if (cie.HasAugData)
        {
            ulong augLen = r.Uleb();
            ulong augEnd = r.Position + augLen;
            if (cie.LsdaEncoding != DwEhPe.Omit && augLen > 0)
            {
                var v = r.Encoded(cie.LsdaEncoding);
                if (v is { } val && val != 0) lsda = val;
            }
            r.Position = augEnd;
        }
        return new FunctionFde(start, size, lsda, cie.Personality, fdeAddr);
    }

    private static Cie ParseCie(ElfFile elf, ulong cieAddr)
    {
        var r = new VaReader(elf, cieAddr);
        ulong length = r.U32();
        if (length == 0xFFFFFFFF) length = r.U64();
        uint id = r.U32();
        if (id != 0) throw new InvalidDataException($"expected CIE at 0x{cieAddr:x}");
        byte version = r.U8();
        string aug = r.CString();
        if (aug.Contains("eh")) r.U64();
        r.Uleb(); // code alignment
        r.Sleb(); // data alignment
        if (version == 1) r.U8(); else r.Uleb(); // return address register

        byte fdeEnc = DwEhPe.Absptr, lsdaEnc = DwEhPe.Omit;
        ulong? personality = null;
        bool hasAugData = aug.StartsWith('z');
        if (hasAugData)
        {
            ulong augLen = r.Uleb();
            ulong augEnd = r.Position + augLen;
            for (int i = 1; i < aug.Length; i++)
            {
                switch (aug[i])
                {
                    case 'L': lsdaEnc = r.U8(); break;
                    case 'R': fdeEnc = r.U8(); break;
                    case 'P':
                        byte penc = r.U8();
                        personality = r.Encoded(penc);
                        break;
                    case 'S': case 'B': break;
                    default: i = aug.Length; break; // unknown: rely on augLen to skip
                }
            }
            r.Position = augEnd;
        }
        return new Cie(aug, fdeEnc, lsdaEnc, personality, hasAugData);
    }
}
