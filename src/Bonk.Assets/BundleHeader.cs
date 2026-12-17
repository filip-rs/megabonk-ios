using System.Buffers.Binary;
using System.Text;

namespace Bonk.Assets;

/// <summary>Header of a UnityFS asset bundle (block/directory info is compressed and not parsed here).</summary>
public sealed record BundleHeader(
    string Signature, uint FormatVersion, string PlayerVersion, string EngineRevision,
    long Size, uint CompressedBlocksInfoSize, uint UncompressedBlocksInfoSize, uint Flags)
{
    /// <summary>0 none, 1 LZMA, 2 LZ4, 3 LZ4HC.</summary>
    public int BlocksInfoCompression => (int)(Flags & 0x3F);

    public static BundleHeader? TryRead(string path)
    {
        using var fs = File.OpenRead(path);
        var buf = new byte[128];
        int n = fs.Read(buf);
        int pos = 0;
        string Str()
        {
            int end = Array.IndexOf(buf, (byte)0, pos, n - pos);
            if (end < 0) throw new InvalidDataException("unterminated string");
            var s = Encoding.ASCII.GetString(buf, pos, end - pos);
            pos = end + 1;
            return s;
        }
        try
        {
            var sig = Str();
            if (sig != "UnityFS") return null;
            uint ver = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos)); pos += 4;
            var player = Str();
            var engine = Str();
            long size = BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(pos)); pos += 8;
            uint csize = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos)); pos += 4;
            uint usize = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos)); pos += 4;
            uint flags = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos));
            return new BundleHeader(sig, ver, player, engine, size, csize, usize, flags);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
