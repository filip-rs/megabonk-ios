using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Bonk.Assets.Textures;

/// <summary>
/// Converts desktop-only compressed Texture2D objects (DXT1/DXT5/BC7) into ASTC (6x6 for DXT1, 4x4 otherwise,
/// matching Unity's own iOS choice), appending new streamed data to .resS files and updating the metadata.
/// </summary>
public sealed class TextureConverter : IDisposable
{
    private const int Alpha8 = 1, DXT1 = 10, DXT5 = 12, BC7 = 25;
    private const int Astc4x4 = 48, Astc6x6 = 50;

    private readonly Action<string> _log;
    private readonly float _quality;
    private readonly string _toolsDir;
    private readonly BcnDecoder _bcn;
    private readonly ThreadLocal<AstcEncoder> _astc4;
    private readonly ThreadLocal<AstcEncoder> _astc6;

    public TextureConverter(string unityToolsDir, Action<string>? log = null, float quality = 30f)
    {
        _toolsDir = unityToolsDir;
        _log = log ?? (_ => { });
        _quality = quality;
        _bcn = new BcnDecoder();
        _astc4 = new ThreadLocal<AstcEncoder>(() => new AstcEncoder(_toolsDir, 4, 4, _quality), trackAllValues: true);
        _astc6 = new ThreadLocal<AstcEncoder>(() => new AstcEncoder(_toolsDir, 6, 6, _quality), trackAllValues: true);
    }

    private sealed record Job(AssetFileInfo Info, AssetTypeValueField Field, string Label, int Format, int Width, int Height, int MipCount,
        long StreamOffset, uint StreamSize, string StreamPath, byte[] SourceData, bool Inline);

    private sealed record Result(Job Job, byte[] NewData, int NewFormat);

    public int Convert(AssetsManager manager, AssetsFileInstance file, TypeTreeDatabase db, string dataDir, int jobs)
    {
        var list = new List<Job>();
        var meta = file.file.Metadata;
        foreach (var info in file.file.AssetInfos)
        {
            if (info.TypeId != 28) continue;
            AssetTypeValueField? bf;
            if (meta.TypeTreeEnabled) bf = manager.GetBaseField(file, info);
            else
            {
                var type = db.Find(28, meta.FindTypeTreeTypeByID(28)?.TypeHash ?? new Hash128());
                if (type is null) continue;
                bf = TypeTreeDatabase.Read(file, info, type);
            }
            int format = bf["m_TextureFormat"].AsInt;
            if (format is not (DXT1 or DXT5 or BC7)) continue;
            string label = $"{file.name} #{info.PathId} [{bf["m_Name"].AsString}]";
            int w = bf["m_Width"].AsInt, h = bf["m_Height"].AsInt, mips = bf["m_MipCount"].AsInt;
            var img = bf["image data"].AsByteArray;
            var sd = bf["m_StreamData"];
            long off = sd["offset"].AsLong;
            uint sz = sd["size"].AsUInt;
            string path = sd["path"].AsString;
            byte[] data;
            bool inline;
            if (img.Length > 0)
            {
                data = img; inline = true;
            }
            else if (sz > 0)
            {
                if (path.StartsWith("archive:", StringComparison.Ordinal))
                {
                    _log($"texture {label}: archive stream {path} not supported, skipped");
                    continue;
                }
                var resPath = Path.Combine(dataDir, path);
                if (!File.Exists(resPath))
                {
                    _log($"texture {label}: stream file {path} missing, skipped");
                    continue;
                }
                using var fs = File.OpenRead(resPath);
                fs.Position = off;
                data = new byte[sz];
                fs.ReadExactly(data);
                inline = false;
            }
            else
            {
                // CompleteImageSize > 0 with no data would be a stripped texture; leave it alone.
                continue;
            }
            list.Add(new Job(info, bf, label, format, w, h, mips, off, sz, path, data, inline));
        }
        if (list.Count == 0) return 0;

        var results = new Result[list.Count];
        Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, jobs) }, i =>
        {
            results[i] = Process(list[i]);
        });

        int converted = 0;
        foreach (var r in results)
        {
            if (r is null) continue;
            var bf = r.Job.Field;
            if (r.Job.Inline)
            {
                bf["image data"].AsByteArray = r.NewData;
            }
            else
            {
                var resPath = Path.Combine(dataDir, r.Job.StreamPath);
                long offset;
                using (var fs = new FileStream(resPath, FileMode.Open, FileAccess.ReadWrite))
                {
                    fs.Seek(0, SeekOrigin.End);
                    offset = fs.Position;
                    fs.Write(r.NewData, 0, r.NewData.Length);
                }
                bf["m_StreamData"]["offset"].AsLong = offset;
                bf["m_StreamData"]["size"].AsUInt = (uint)r.NewData.Length;
            }
            bf["m_CompleteImageSize"].AsUInt = (uint)r.NewData.Length;
            bf["m_TextureFormat"].AsInt = r.NewFormat;
            r.Job.Info.SetNewData(bf);
            converted++;
        }
        return converted;
    }

    private Result? Process(Job j)
    {
        int bcFormat = j.Format == DXT1 ? 1 : j.Format == DXT5 ? 3 : 7;
        int srcBlockBytes = j.Format == DXT1 ? 8 : 16;
        int astcBlock = j.Format == DXT1 ? 6 : 4;
        int outFormat = j.Format == DXT1 ? Astc6x6 : Astc4x4;
        var astc = (astcBlock == 6 ? _astc6 : _astc4).Value;

        int totalOut = 0;
        var mips = new List<(int W, int H, int SrcOff, int SrcLen, int OutOff, int OutLen)>();
        int srcOff = 0;
        for (int m = 0; m < j.MipCount; m++)
        {
            int w = Math.Max(1, j.Width >> m);
            int h = Math.Max(1, j.Height >> m);
            int bw = (w + 3) / 4, bh = (h + 3) / 4;
            int srcLen = bw * bh * srcBlockBytes;
            if (srcOff + srcLen > j.SourceData.Length)
            {
                _log($"texture {j.Label}: source data {j.SourceData.Length} bytes is short for mip {m} (need {srcOff + srcLen}), skipped");
                return null;
            }
            int outLen = astc.OutputSize(w, h);
            mips.Add((w, h, srcOff, srcLen, totalOut, outLen));
            srcOff += srcLen;
            totalOut += outLen;
        }
        var output = new byte[totalOut];
        foreach (var mip in mips)
        {
            var rgba = _bcn.Decode(bcFormat, j.SourceData, mip.SrcOff, mip.SrcLen, mip.W, mip.H);
            astc.Encode(rgba, mip.W, mip.H, output, mip.OutOff);
        }
        return new Result(j, output, outFormat);
    }

    public void Dispose()
    {
        foreach (var e in _astc4.Values) e.Dispose();
        foreach (var e in _astc6.Values) e.Dispose();
        _astc4.Dispose();
        _astc6.Dispose();
    }
}
