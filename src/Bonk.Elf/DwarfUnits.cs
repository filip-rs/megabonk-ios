using System.Buffers.Binary;
using System.Text;

namespace Bonk.Elf;

/// <summary>A DWARF compile unit and the code address ranges it covers.</summary>
public sealed record CompileUnit(string Name, string? CompDir, IReadOnlyList<(ulong Start, ulong End)> Ranges);

/// <summary>
/// Minimal DWARF (v2–v4) reader: decodes only the top-level DW_TAG_compile_unit DIE of every unit to get its name
/// and address ranges (DW_AT_low_pc/high_pc or DW_AT_ranges). Enough to attribute functions to source files.
/// </summary>
public static class DwarfUnits
{
    private const ulong DW_AT_name = 0x03, DW_AT_low_pc = 0x11, DW_AT_high_pc = 0x12, DW_AT_comp_dir = 0x1b, DW_AT_ranges = 0x55;

    public static List<CompileUnit> Read(ElfFile elf)
    {
        var info = elf.Section(".debug_info") ?? throw new InvalidDataException($"{elf.Path}: no .debug_info");
        var abbrevSec = elf.RequireSection(".debug_abbrev");
        var strSec = elf.Section(".debug_str");
        var rangesSec = elf.Section(".debug_ranges");
        var infoData = elf.SectionData(info).ToArray();
        var abbrevData = elf.SectionData(abbrevSec).ToArray();
        var strData = strSec is null ? Array.Empty<byte>() : elf.SectionData(strSec).ToArray();
        var rangesData = rangesSec is null ? Array.Empty<byte>() : elf.SectionData(rangesSec).ToArray();

        var abbrevCache = new Dictionary<ulong, Dictionary<ulong, (ulong Tag, List<(ulong Attr, ulong Form, long Implicit)> Attrs)>>();
        var units = new List<CompileUnit>();
        int pos = 0;
        while (pos + 11 <= infoData.Length)
        {
            int unitStart = pos;
            ulong unitLength = BinaryPrimitives.ReadUInt32LittleEndian(infoData.AsSpan(pos));
            pos += 4;
            if (unitLength == 0xFFFFFFFF) throw new NotSupportedException("64-bit DWARF is not supported");
            int unitEnd = pos + (int)unitLength;
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(infoData.AsSpan(pos));
            pos += 2;
            if (version is < 2 or > 4) throw new NotSupportedException($"DWARF version {version} is not supported");
            ulong abbrevOffset = BinaryPrimitives.ReadUInt32LittleEndian(infoData.AsSpan(pos));
            pos += 4;
            byte addrSize = infoData[pos++];

            if (!abbrevCache.TryGetValue(abbrevOffset, out var abbrevs))
                abbrevCache[abbrevOffset] = abbrevs = ParseAbbrevs(abbrevData, (int)abbrevOffset);

            ulong code = Uleb(infoData, ref pos);
            if (code != 0 && abbrevs.TryGetValue(code, out var abbrev))
            {
                string? name = null, compDir = null;
                ulong? lowPc = null, highPc = null, rangesOff = null;
                bool highIsOffset = false;
                foreach (var (attr, form, _) in abbrev.Attrs)
                {
                    var v = ReadForm(infoData, ref pos, form, addrSize, version, strData);
                    switch (attr)
                    {
                        case DW_AT_name: name = v.Str; break;
                        case DW_AT_comp_dir: compDir = v.Str; break;
                        case DW_AT_low_pc: lowPc = v.Num; break;
                        case DW_AT_high_pc: highPc = v.Num; highIsOffset = form != 0x01; break; // not DW_FORM_addr → offset
                        case DW_AT_ranges: rangesOff = v.Num; break;
                    }
                }

                var ranges = new List<(ulong, ulong)>();
                if (rangesOff is { } ro)
                    ReadRanges(rangesData, (int)ro, lowPc ?? 0, ranges);
                else if (lowPc is { } lo && highPc is { } hi)
                    ranges.Add((lo, highIsOffset ? lo + hi : hi));
                units.Add(new CompileUnit(name ?? $"<unit@{unitStart:x}>", compDir, ranges));
            }
            pos = unitEnd;
        }
        return units;
    }

    private static void ReadRanges(byte[] data, int offset, ulong baseAddress, List<(ulong, ulong)> into)
    {
        int p = offset;
        while (p + 16 <= data.Length)
        {
            ulong begin = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(p));
            ulong end = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(p + 8));
            p += 16;
            if (begin == 0 && end == 0) break;
            if (begin == ulong.MaxValue) { baseAddress = end; continue; }
            if (end > begin) into.Add((baseAddress + begin, baseAddress + end));
        }
    }

    private static Dictionary<ulong, (ulong, List<(ulong, ulong, long)>)> ParseAbbrevs(byte[] data, int offset)
    {
        var result = new Dictionary<ulong, (ulong, List<(ulong, ulong, long)>)>();
        int p = offset;
        while (true)
        {
            ulong code = Uleb(data, ref p);
            if (code == 0) break;
            ulong tag = Uleb(data, ref p);
            p++; // has_children
            var attrs = new List<(ulong, ulong, long)>();
            while (true)
            {
                ulong attr = Uleb(data, ref p);
                ulong form = Uleb(data, ref p);
                long implicitConst = 0;
                if (form == 0x21) implicitConst = Sleb(data, ref p); // DW_FORM_implicit_const (DWARF 5)
                if (attr == 0 && form == 0) break;
                attrs.Add((attr, form, implicitConst));
            }
            result[code] = (tag, attrs);
        }
        return result;
    }

    private readonly record struct FormValue(ulong Num, string? Str);

    private static FormValue ReadForm(byte[] d, ref int p, ulong form, byte addrSize, int version, byte[] str)
    {
        switch (form)
        {
            case 0x01: { ulong v = addrSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p)) : BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p)); p += addrSize; return new(v, null); } // addr
            case 0x0b: return new(d[p++], null);                                                                        // data1
            case 0x05: { var v = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p)); p += 2; return new(v, null); }    // data2
            case 0x06: { var v = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p)); p += 4; return new(v, null); }    // data4
            case 0x07: { var v = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p)); p += 8; return new(v, null); }    // data8
            case 0x0d: return new((ulong)Sleb(d, ref p), null);                                                          // sdata
            case 0x0f: return new(Uleb(d, ref p), null);                                                                 // udata
            case 0x08: { int s = p; while (d[p] != 0) p++; var v = Encoding.UTF8.GetString(d, s, p - s); p++; return new(0, v); } // string
            case 0x0e: { uint off = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p)); p += 4; return new(off, CStr(str, (int)off)); } // strp
            case 0x17: case 0x10: case 0x13: { var v = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p)); p += 4; return new(v, null); } // sec_offset, ref_addr(v3+), ref4
            case 0x11: return new(d[p++], null);                                                                         // ref1
            case 0x12: { var v = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p)); p += 2; return new(v, null); }    // ref2
            case 0x14: { var v = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p)); p += 8; return new(v, null); }    // ref8
            case 0x15: return new(Uleb(d, ref p), null);                                                                 // ref_udata
            case 0x0c: return new(d[p++], null);                                                                         // flag
            case 0x19: return new(1, null);                                                                              // flag_present
            case 0x0a: { int n = d[p++]; p += n; return new(0, null); }                                                  // block1
            case 0x03: { int n = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p)); p += 2 + n; return new(0, null); } // block2
            case 0x04: { int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p)); p += 4 + n; return new(0, null); } // block4
            case 0x09: case 0x18: { int n = (int)Uleb(d, ref p); p += n; return new(0, null); }                          // block, exprloc
            case 0x20: { var v = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p)); p += 8; return new(v, null); }    // ref_sig8
            default: throw new NotSupportedException($"DWARF form 0x{form:x} (version {version}) not supported");
        }
    }

    private static string CStr(byte[] data, int off)
    {
        int end = Array.IndexOf(data, (byte)0, off);
        return Encoding.UTF8.GetString(data, off, (end < 0 ? data.Length : end) - off);
    }

    private static ulong Uleb(byte[] d, ref int p)
    {
        ulong r = 0; int shift = 0;
        while (true)
        {
            byte b = d[p++];
            r |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return r;
            shift += 7;
        }
    }

    private static long Sleb(byte[] d, ref int p)
    {
        long r = 0; int shift = 0; byte b;
        do { b = d[p++]; r |= (long)(b & 0x7F) << shift; shift += 7; } while ((b & 0x80) != 0);
        if (shift < 64 && (b & 0x40) != 0) r |= -1L << shift;
        return r;
    }
}
