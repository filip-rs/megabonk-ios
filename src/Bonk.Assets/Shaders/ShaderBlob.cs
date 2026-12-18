using System.Buffers.Binary;
using System.Text;
using AssetsTools.NET;

namespace Bonk.Assets.Shaders;

/// <summary>
/// One graphics platform's compiled shader blob: a table of entries (offset, length, segment) followed by the
/// entries in LZ4-compressed segments. Entries are compiled programs or their parameter tables;
/// SerializedPlayerSubProgram.m_BlobIndex and m_ParameterBlobIndices point into this table.
/// </summary>
public sealed class ShaderBlob
{
    public List<byte[]> Entries { get; } = [];

    public static ShaderBlob Parse(IReadOnlyList<byte[]> segments)
    {
        if (segments.Count == 0) throw new InvalidDataException("shader blob has no segments");
        var table = segments[0];
        int n = BinaryPrimitives.ReadInt32LittleEndian(table);
        var b = new ShaderBlob();
        for (int i = 0; i < n; i++)
        {
            int at = 4 + i * 12;
            int off = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(at));
            int len = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(at + 4));
            int seg = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(at + 8));
            if ((uint)seg >= (uint)segments.Count) throw new InvalidDataException($"shader blob entry {i} is in segment {seg} of {segments.Count}");
            var data = segments[seg];
            b.Entries.Add(data.AsSpan(off, len).ToArray());
        }
        return b;
    }

    /// <summary>Writes the blob as one segment: the entry table and every entry, with segment 0.</summary>
    public byte[] Write()
    {
        int header = 4 + Entries.Count * 12;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Entries.Count);
        int off = header;
        foreach (var e in Entries)
        {
            w.Write(off);
            w.Write(e.Length);
            w.Write(0); // segment
            off += e.Length;
        }
        foreach (var e in Entries) w.Write(e);
        return ms.ToArray();
    }

    /// <summary>The per-platform blobs of a Shader object, decompressing all segments of each platform.</summary>
    public static Dictionary<uint, ShaderBlob> ReadAll(AssetTypeValueField shader)
    {
        var result = new Dictionary<uint, ShaderBlob>();
        var list = shader["m_ParsedForm"]; // nothing; keep field access below explicit
        var blob = shader["compressedBlob"]["Array"].AsByteArray;
        var platforms = shader["platforms"]["Array"].Children;
        var offsets = shader["offsets"]["Array"].Children;
        var clens = shader["compressedLengths"]["Array"].Children;
        var dlens = shader["decompressedLengths"]["Array"].Children;
        for (int p = 0; p < platforms.Count; p++)
        {
            var offs = offsets[p]["Array"].Children;
            var cl = clens[p]["Array"].Children;
            var dl = dlens[p]["Array"].Children;
            var segments = new byte[offs.Count][];
            for (int s = 0; s < offs.Count; s++)
            {
                int o = (int)offs[s].AsUInt, c = (int)cl[s].AsUInt, d = (int)dl[s].AsUInt;
                var output = new byte[d];
                int decoded = LZ4ps.LZ4Codec.Decode32(blob, o, c, output, 0, d, true);
                if (decoded != d) throw new InvalidDataException($"shader blob: LZ4 segment {s} decoded {decoded} of {d} bytes");
                segments[s] = output;
            }
            result[platforms[p].AsUInt] = Parse(segments);
        }
        return result;
    }

    /// <summary>
    /// Replaces all platforms of a Shader object with the given blobs (each LZ4-compressed, one segment).
    /// Updates platforms, offsets, compressedLengths, decompressedLengths, compressedBlob and stageCounts.
    /// </summary>
    public static void WriteAll(AssetTypeValueField shader, IReadOnlyList<(uint Platform, ShaderBlob Blob)> blobs, IReadOnlyList<uint>? stageCounts = null)
    {
        var all = new MemoryStream();
        var plat = shader["platforms"]["Array"];
        var offs = shader["offsets"]["Array"];
        var clens = shader["compressedLengths"]["Array"];
        var dlens = shader["decompressedLengths"]["Array"];
        var platTemplate = plat.Children[0];
        var offTemplate = offs.Children[0];
        var clenTemplate = clens.Children[0];
        var dlenTemplate = dlens.Children[0];
        plat.Children.Clear();
        offs.Children.Clear();
        clens.Children.Clear();
        dlens.Children.Clear();
        foreach (var (platform, b) in blobs)
        {
            var raw = b.Write();
            var comp = LZ4ps.LZ4Codec.Encode32(raw, 0, raw.Length);
            long offset = all.Position;
            all.Write(comp);
            var p = ValueBuilder.Clone(platTemplate);
            p.AsUInt = platform;
            plat.Children.Add(p);
            offs.Children.Add(Segments(offTemplate, (uint)offset));
            clens.Children.Add(Segments(clenTemplate, (uint)comp.Length));
            dlens.Children.Add(Segments(dlenTemplate, (uint)raw.Length));
        }
        shader["compressedBlob"]["Array"].AsByteArray = all.ToArray();
        var sc = shader["stageCounts"];
        if (sc is not null && sc.IsDummy == false && sc["Array"].Children.Count > 0)
        {
            var arr = sc["Array"];
            var template = arr.Children[0];
            arr.Children.Clear();
            if (stageCounts is not null)
                foreach (var n in stageCounts)
                {
                    var v = ValueBuilder.Clone(template);
                    v.AsUInt = n;
                    arr.Children.Add(v);
                }
            else
                for (int i = 0; i < blobs.Count; i++)
                {
                    var v = ValueBuilder.Clone(template);
                    arr.Children.Add(v);
                }
        }
    }

    private static AssetTypeValueField Segments(AssetTypeValueField template, uint value)
    {
        var v = ValueBuilder.Clone(template);
        var arr = v["Array"];
        var item = arr.Children[0];
        arr.Children.Clear();
        item.AsUInt = value;
        arr.Children.Add(item);
        return v;
    }
}

/// <summary>
/// One program or parameter entry of a shader blob. Version 202012090 (Unity 2021.2+):
///   u32 version, u32 gpuProgramType (or buffer count + 1 for parameter entries), u32[4] stats/zeros;
///   for program entries: u32 keywordCount, {u32 length, keyword bytes, pad to 4}*,
///   u32 codeLength, code[codeLength], pad to 4, u32 sourceMap, u32 channelCount, (u32 source, u32 target)[];
///   for parameter entries the payload starts at offset 24 (see ShaderParameterBlob).
/// </summary>
public sealed class ProgramEntry
{
    public const uint Version = 202012090;

    public uint GpuProgramType;
    public uint[] Stats = new uint[4];
    public List<string> Keywords = [];
    public byte[] Code = [];
    public uint SourceMap;
    public List<(uint Source, uint Target)> Channels = [];

    public static bool IsProgram(byte[] entry, out uint gpuProgramType)
    {
        gpuProgramType = entry.Length >= 8 ? BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(4)) : 0;
        return entry.Length >= 24 && BinaryPrimitives.ReadUInt32LittleEndian(entry) == Version &&
               (gpuProgramType >= 23 || gpuProgramType == 25 || gpuProgramType == 6);
    }

    public static ProgramEntry Parse(byte[] e)
    {
        if (e.Length < 24 || BinaryPrimitives.ReadUInt32LittleEndian(e) != Version) throw new NotSupportedException("shader program entry version");
        var p = new ProgramEntry { GpuProgramType = BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(4)) };
        for (int i = 0; i < 4; i++) p.Stats[i] = BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(8 + i * 4));
        int o = 24;
        int kc = BinaryPrimitives.ReadInt32LittleEndian(e.AsSpan(o)); o += 4;
        for (int k = 0; k < kc; k++)
        {
            int len = BinaryPrimitives.ReadInt32LittleEndian(e.AsSpan(o)); o += 4;
            p.Keywords.Add(Encoding.ASCII.GetString(e, o, len)); o += len;
            o = (o + 3) & ~3;
        }
        int cl = BinaryPrimitives.ReadInt32LittleEndian(e.AsSpan(o)); o += 4;
        p.Code = e.AsSpan(o, cl).ToArray(); o += cl;
        o = (o + 3) & ~3;
        p.SourceMap = BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(o)); o += 4;
        int n = BinaryPrimitives.ReadInt32LittleEndian(e.AsSpan(o)); o += 4;
        for (int i = 0; i < n; i++)
        {
            uint s = BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(o));
            uint t = BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(o + 4));
            p.Channels.Add((s, t)); o += 8;
        }
        return p;
    }

    public byte[] Write()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Version);
        w.Write(GpuProgramType);
        foreach (var s in Stats) w.Write(s);
        w.Write(Keywords.Count);
        foreach (var k in Keywords)
        {
            var b = Encoding.ASCII.GetBytes(k);
            w.Write(b.Length); w.Write(b);
            while (ms.Position % 4 != 0) w.Write((byte)0);
        }
        w.Write(Code.Length);
        w.Write(Code);
        while (ms.Position % 4 != 0) w.Write((byte)0);
        w.Write(SourceMap);
        w.Write(Channels.Count);
        foreach (var (s, t) in Channels) { w.Write(s); w.Write(t); }
        return ms.ToArray();
    }

    /// <summary>The MSL source of a Metal program entry's code (0xF00DCAFE payload).</summary>
    public static string ReadMetalSource(byte[] code)
    {
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(code);
        if (magic != 0xF00DCAFE) throw new InvalidDataException($"Metal program code has magic {magic:X8}");
        int nameOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(4));
        int srcOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(12));
        int nameEnd = Array.IndexOf(code, (byte)0, nameOff);
        string name = Encoding.ASCII.GetString(code, nameOff, nameEnd - nameOff);
        return Encoding.UTF8.GetString(code, srcOff, code.Length - srcOff);
    }

    /// <summary>Builds the 0xF00DCAFE Metal program payload for MSL source with entry point xlatMtlMain.</summary>
    public static byte[] BuildMetalCode(string mslSource, string entryName = "xlatMtlMain")
    {
        const int headerSize = 48;
        const int srcOffset = 60;
        var src = Encoding.UTF8.GetBytes(mslSource);
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(0xF00DCAFE);
        w.Write((uint)headerSize);
        w.Write(6u);
        w.Write((uint)srcOffset);
        w.Write(0u); w.Write(0u); w.Write(0u); w.Write(0u); w.Write(0u);
        w.Write(0x25u);
        w.Write(0xFFFFFFFFu);
        w.Write(0u);
        if (ms.Position != headerSize) throw new InvalidOperationException();
        var name = Encoding.ASCII.GetBytes(entryName);
        w.Write(name); w.Write((byte)0);
        if (ms.Position != srcOffset) throw new InvalidOperationException();
        w.Write(src);
        return ms.ToArray();
    }

    /// <summary>
    /// Decodes the Vulkan code container (code entry type 25): a 176-byte header describing two SMOL-V compressed
    /// SPIR-V modules (word 1/2 = offset/length of module 2, word 3/4 = offset/length of module 1; word 3 is
    /// normally the header size 0xb0).
    /// </summary>
    public static List<byte[]> ReadVulkanSmolvSections(byte[] code)
    {
        if (code.Length < 0xb0) throw new InvalidDataException("Vulkan program code is too short");
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(code);
        if ((magic & 0xFFFF0000) != 0x02000000) throw new InvalidDataException($"Vulkan program code has magic {magic:X8}");
        int off2 = (int)BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(4));
        int len2 = (int)BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(8));
        int off1 = (int)BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(12));
        int len1 = (int)BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(16));
        var result = new List<byte[]>();
        if (len1 > 0) result.Add(code.AsSpan(off1, len1).ToArray());
        if (len2 > 0) result.Add(code.AsSpan(off2, len2).ToArray());
        return result;
    }

    /// <summary>The MSL module of a compute shader kernel (0xDEADCAFE header, source at offset 20).</summary>
    public static byte[] BuildComputeMetalCode(string mslSource, uint x, uint y, uint z)
    {
        var src = Encoding.UTF8.GetBytes(mslSource);
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(0xDEADCAFE);
        w.Write(2u);
        w.Write(20u);
        w.Write((x & 0xFFFF) | ((y & 0xFFFF) << 16));
        w.Write((z & 0xFFFF) | (1u << 16));
        w.Write(src);
        w.Write((byte)0);
        return ms.ToArray();
    }
}

/// <summary>Helpers for editing AssetsTools value trees.</summary>
public static class ValueBuilder
{
    public static AssetTypeValueField Clone(AssetTypeValueField f)
    {
        var c = new AssetTypeValueField
        {
            TemplateField = f.TemplateField,
            Value = f.Value is null ? null : new AssetTypeValue(f.Value.ValueType, f.Value.AsObject),
            Children = f.Children.Select(Clone).ToList(),
        };
        return c;
    }
}
