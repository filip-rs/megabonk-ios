using System.Buffers.Binary;
using System.Text;

namespace Bonk.Assets.Shaders;

public sealed class ParamField
{
    public string Name = "";
    public uint Kind;
    public uint Rows;
    public uint Columns;
    public uint Matrix; // 0 vector, 1 matrix
    public uint ArraySize;
    public uint Offset;
}

public sealed class ParamStruct
{
    public string Name = "";
    public uint Offset;
    public uint ArraySize;
    public uint Size;
    public List<ParamField> Members = [];
}

public sealed class ParamConstantBuffer
{
    public string Name = "";
    public uint Size;
    public List<ParamField> Fields = [];
    public List<ParamStruct> Structs = [];
}

public sealed class ParamEntry
{
    public const uint KindTexture = 0;
    public const uint KindBufferBinding = 1;
    public const uint KindStructuredBuffer = 2;
    public const uint KindSampler = 4;

    public string Name = "";
    public uint Kind;
    public uint Slot;
    public uint Sampler = 0xFFFFFFFF; // kind 0: sampler slot, 0xFFFFFFFF for none
    public uint Dim;                   // kind 0: texture dimension code
    public uint Extra;                 // kind 1: unused (0); kind 4: packed sampler state
}

/// <summary>
/// A shader program's parameter table in a player blob (2021.2+):
/// magic 0x0C0A75BA, u32 (constant buffer count + 1), 4 zero words, constant buffers (name, size, fields,
/// structs), then entries (name, kind, slot; kind 0 adds sampler and dimension, kind 1/4 add one word).
/// </summary>
public sealed class ShaderParameterBlob
{
    public const uint Magic = 0x0C0A75BA;

    public uint[] Header = new uint[4];
    public string ExtraName = "";
    public List<byte[]> ExtraRecords = [];
    public List<ParamConstantBuffer> Buffers = [];
    public List<ParamEntry> Entries = [];

    public static ShaderParameterBlob Parse(byte[] b)
    {
        if (b.Length < 24 || BinaryPrimitives.ReadUInt32LittleEndian(b) != Magic) throw new NotSupportedException("shader parameter blob magic");
        var p = new ShaderParameterBlob();
        int bufferCount = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4));
        for (int i = 0; i < 2; i++) p.Header[i] = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(8 + i * 4));
        int extraCount = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(16));
        p.Header[2] = (uint)extraCount;
        int o = 20;
        p.ExtraName = ReadString(b, ref o);
        p.Header[3] = (uint)p.ExtraName.Length;
        for (int i = 0; i < extraCount; i++)
        {
            if (o + 28 > b.Length) throw new InvalidDataException("shader parameter blob extra record is short");
            p.ExtraRecords.Add(b.AsSpan(o, 28).ToArray());
            o += 28;
        }
        if (p.Header[0] != 0 || p.Header[1] != 0) throw new InvalidDataException("shader parameter blob header prefix is not zero");
        for (int i = 1; i < bufferCount; i++)
        {
            var cb = new ParamConstantBuffer { Name = ReadString(b, ref o), Size = ReadU32(b, ref o) };
            int nf = ReadInt(b, ref o);
            for (int f = 0; f < nf; f++) cb.Fields.Add(ReadField(b, ref o));
            int ns = ReadInt(b, ref o);
            for (int s = 0; s < ns; s++)
            {
                var st = new ParamStruct
                {
                    Name = ReadString(b, ref o), Offset = ReadU32(b, ref o), ArraySize = ReadU32(b, ref o), Size = ReadU32(b, ref o)
                };
                int nm = ReadInt(b, ref o);
                for (int m = 0; m < nm; m++) st.Members.Add(ReadField(b, ref o));
                cb.Structs.Add(st);
            }
            p.Buffers.Add(cb);
        }
        int ne = ReadInt(b, ref o);
        for (int i = 0; i < ne; i++)
        {
            var e = new ParamEntry { Name = ReadString(b, ref o), Kind = ReadU32(b, ref o), Slot = ReadU32(b, ref o) };
            switch (e.Kind)
            {
                case ParamEntry.KindTexture:
                    e.Sampler = ReadU32(b, ref o);
                    e.Dim = ReadU32(b, ref o);
                    break;
                case ParamEntry.KindBufferBinding:
                case ParamEntry.KindStructuredBuffer:
                case ParamEntry.KindSampler:
                    e.Extra = ReadU32(b, ref o);
                    break;
                default:
                    throw new NotSupportedException($"shader parameter blob entry kind {e.Kind}");
            }
            p.Entries.Add(e);
        }
        if (o != b.Length) throw new InvalidDataException($"shader parameter blob has {b.Length - o} trailing bytes");
        return p;
    }

    public byte[] Write()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Magic);
        w.Write((uint)(Buffers.Count + 1));
        w.Write(Header[0]); w.Write(Header[1]);
        w.Write((uint)ExtraRecords.Count);
        WriteString(w, ms, ExtraName);
        foreach (var r in ExtraRecords) w.Write(r);
        foreach (var cb in Buffers)
        {
            WriteString(w, ms, cb.Name);
            w.Write(cb.Size);
            w.Write((uint)cb.Fields.Count);
            foreach (var f in cb.Fields) WriteField(w, ms, f);
            w.Write((uint)cb.Structs.Count);
            foreach (var s in cb.Structs)
            {
                WriteString(w, ms, s.Name);
                w.Write(s.Offset); w.Write(s.ArraySize); w.Write(s.Size);
                w.Write((uint)s.Members.Count);
                foreach (var m in s.Members) WriteField(w, ms, m);
            }
        }
        w.Write((uint)Entries.Count);
        foreach (var e in Entries)
        {
            WriteString(w, ms, e.Name);
            w.Write(e.Kind);
            w.Write(e.Slot);
            switch (e.Kind)
            {
                case ParamEntry.KindTexture: w.Write(e.Sampler); w.Write(e.Dim); break;
                case ParamEntry.KindBufferBinding:
                case ParamEntry.KindStructuredBuffer:
                case ParamEntry.KindSampler: w.Write(e.Extra); break;
                default: throw new NotSupportedException($"shader parameter blob entry kind {e.Kind}");
            }
        }
        return ms.ToArray();
    }

    private static uint ReadU32(byte[] b, ref int o) { uint v = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o)); o += 4; return v; }
    private static int ReadInt(byte[] b, ref int o) { int v = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o)); o += 4; return v; }
    private static string ReadString(byte[] b, ref int o)
    {
        int n = ReadInt(b, ref o);
        var s = Encoding.UTF8.GetString(b, o, n);
        o = (o + n + 3) & ~3;
        return s;
    }
    private static ParamField ReadField(byte[] b, ref int o) => new()
    {
        Name = ReadString(b, ref o), Kind = ReadU32(b, ref o), Rows = ReadU32(b, ref o), Columns = ReadU32(b, ref o),
        Matrix = ReadU32(b, ref o), ArraySize = ReadU32(b, ref o), Offset = ReadU32(b, ref o)
    };
    private static void WriteString(BinaryWriter w, MemoryStream ms, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        w.Write(b.Length); w.Write(b);
        while (ms.Position % 4 != 0) w.Write((byte)0);
    }
    private static void WriteField(BinaryWriter w, MemoryStream ms, ParamField f)
    {
        WriteString(w, ms, f.Name);
        w.Write(f.Kind); w.Write(f.Rows); w.Write(f.Columns); w.Write(f.Matrix); w.Write(f.ArraySize); w.Write(f.Offset);
    }
}
