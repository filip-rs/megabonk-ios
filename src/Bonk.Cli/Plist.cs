using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Bonk.Cli;

/// <summary>
/// Property lists: read from XML, written as binary ("bplist00"), the format Xcode puts into app bundles.
/// Values are string, bool, long, double, byte[], DateTime, List&lt;object&gt; and PlistDict (ordered).
/// </summary>
internal sealed class PlistDict : List<KeyValuePair<string, object>>
{
    public object? this[string key]
    {
        get => this.FirstOrDefault(kv => kv.Key == key).Value;
        set
        {
            int i = FindIndex(kv => kv.Key == key);
            if (value is null) { if (i >= 0) RemoveAt(i); }
            else if (i >= 0) this[i] = new(key, value);
            else Add(new(key, value));
        }
    }

    public void Remove(string key) => RemoveAll(kv => kv.Key == key);
}

internal static class Plist
{
    public static PlistDict ReadXml(string path)
    {
        var root = XDocument.Load(path).Root ?? throw new InvalidDataException($"{path}: empty plist");
        return Parse(root.Elements().First()) as PlistDict ?? throw new InvalidDataException($"{path}: top level is not a dict");
    }

    private static object Parse(XElement e) => e.Name.LocalName switch
    {
        "dict" => ParseDict(e),
        "array" => e.Elements().Select(Parse).ToList(),
        "string" => e.Value,
        "true" => true,
        "false" => false,
        "integer" => long.Parse(e.Value.Trim(), CultureInfo.InvariantCulture),
        "real" => double.Parse(e.Value.Trim(), CultureInfo.InvariantCulture),
        "data" => Convert.FromBase64String(string.Concat(e.Value.Where(c => !char.IsWhiteSpace(c)))),
        "date" => DateTime.Parse(e.Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
        var n => throw new InvalidDataException($"unsupported plist element <{n}>"),
    };

    private static PlistDict ParseDict(XElement e)
    {
        var d = new PlistDict();
        var items = e.Elements().ToList();
        for (int i = 0; i + 1 < items.Count; i += 2)
        {
            if (items[i].Name.LocalName != "key") throw new InvalidDataException("plist dict: expected <key>");
            d[items[i].Value] = Parse(items[i + 1]);
        }
        return d;
    }

    public static void WriteBinary(object root, string path)
    {
        // Flatten into an object table; containers reference their children by index.
        var objects = new List<object>();
        var refs = new Dictionary<object, int[]>(ReferenceEqualityComparer.Instance);
        int Add(object o)
        {
            int index = objects.Count;
            objects.Add(o);
            switch (o)
            {
                case PlistDict d:
                {
                    var keys = d.Select(kv => Add(kv.Key)).ToList(); // keys first, then values (one object per entry)
                    var values = d.Select(kv => Add(kv.Value)).ToList();
                    refs[o] = [.. keys, .. values];
                    break;
                }
                case List<object> a:
                    refs[o] = a.Select(Add).ToArray();
                    break;
            }
            return index;
        }
        Add(root);
        int refSize = objects.Count < 256 ? 1 : objects.Count < 65536 ? 2 : 4;

        var body = new MemoryStream();
        body.Write("bplist00"u8);
        var offsets = new long[objects.Count];
        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i] = body.Position;
            WriteObject(body, objects[i], refs, refSize);
        }
        long tableOffset = body.Position;
        int offsetSize = tableOffset < 256 ? 1 : tableOffset < 65536 ? 2 : tableOffset < (1L << 32) ? 4 : 8;
        foreach (var o in offsets) WriteBE(body, (ulong)o, offsetSize);
        var trailer = new byte[32];
        trailer[6] = (byte)offsetSize;
        trailer[7] = (byte)refSize;
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(8), (ulong)objects.Count);
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(16), 0);
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(24), (ulong)tableOffset);
        body.Write(trailer);
        File.WriteAllBytes(path, body.ToArray());
    }

    private static void WriteObject(Stream s, object o, Dictionary<object, int[]> refs, int refSize)
    {
        switch (o)
        {
            case bool b:
                s.WriteByte(b ? (byte)0x09 : (byte)0x08);
                break;
            case long or int:
            {
                long v = Convert.ToInt64(o, CultureInfo.InvariantCulture);
                if (v < 0) { s.WriteByte(0x13); WriteBE(s, (ulong)v, 8); }
                else if (v < 0x100) { s.WriteByte(0x10); WriteBE(s, (ulong)v, 1); }
                else if (v < 0x10000) { s.WriteByte(0x11); WriteBE(s, (ulong)v, 2); }
                else if (v < 0x100000000) { s.WriteByte(0x12); WriteBE(s, (ulong)v, 4); }
                else { s.WriteByte(0x13); WriteBE(s, (ulong)v, 8); }
                break;
            }
            case double d:
                s.WriteByte(0x23);
                WriteBE(s, (ulong)BitConverter.DoubleToInt64Bits(d), 8);
                break;
            case DateTime t:
                s.WriteByte(0x33);
                WriteBE(s, (ulong)BitConverter.DoubleToInt64Bits((t.ToUniversalTime() - new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds), 8);
                break;
            case byte[] data:
                WriteHeader(s, 0x40, data.Length);
                s.Write(data);
                break;
            case string str when str.All(c => c < 0x80):
                WriteHeader(s, 0x50, str.Length);
                s.Write(Encoding.ASCII.GetBytes(str));
                break;
            case string str:
                WriteHeader(s, 0x60, str.Length);
                s.Write(Encoding.BigEndianUnicode.GetBytes(str));
                break;
            case PlistDict d:
                WriteHeader(s, 0xD0, d.Count);
                foreach (var r in refs[o]) WriteBE(s, (ulong)r, refSize);
                break;
            case List<object> a:
                WriteHeader(s, 0xA0, a.Count);
                foreach (var r in refs[o]) WriteBE(s, (ulong)r, refSize);
                break;
            default:
                throw new NotSupportedException($"plist value of type {o.GetType().Name}");
        }
    }

    private static void WriteHeader(Stream s, byte marker, int count)
    {
        if (count < 15) { s.WriteByte((byte)(marker | count)); return; }
        s.WriteByte((byte)(marker | 0xF));
        WriteObject(s, (long)count, [], 0);
    }

    private static void WriteBE(Stream s, ulong v, int size)
    {
        for (int i = size - 1; i >= 0; i--) s.WriteByte((byte)(v >> (8 * i)));
    }
}
