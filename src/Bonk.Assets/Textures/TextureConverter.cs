using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Bonk.Assets.Textures;

/// <summary>
/// Converts desktop-only compressed textures (DXT1/DXT5/BC7, and crunched DXT1/DXT5) into ASTC (6x6 for DXT1, 4x4
/// otherwise, matching Unity's own iOS choice), appending new streamed data to .resS files and updating the metadata.
/// Texture2D and Cubemap objects are converted. A cubemap's data is its six faces one after the other, each with its
/// own mip chain, and m_CompleteImageSize is the size of one face. A crunched cubemap is a single CRN file holding all
/// six faces (padded out to six images). Left as DXT, iOS would decrunch and decompress these on the device, which
/// for cubemaps (the skyboxes) shows up as stripes.
/// </summary>
public sealed class TextureConverter : IDisposable
{
    private const int Alpha8 = 1, DXT1 = 10, DXT5 = 12, BC7 = 25, DXT1Crunched = 28, DXT5Crunched = 29;
    private const int ClassTexture2D = 28, ClassCubemap = 89;
    private const int Astc4x4 = 48, Astc6x6 = 50;

    private readonly Action<string> _log;
    private readonly float _quality;
    private readonly string _toolsDir;
    private readonly BcnDecoder _bcn;
    private readonly CrunchDecoder _crunch;
    private readonly ThreadLocal<AstcEncoder> _astc4;
    private readonly ThreadLocal<AstcEncoder> _astc6;

    public TextureConverter(string unityToolsDir, Action<string>? log = null, float quality = 30f)
    {
        _toolsDir = unityToolsDir;
        _log = log ?? (_ => { });
        _quality = quality;
        _bcn = new BcnDecoder();
        _crunch = new CrunchDecoder();
        _astc4 = new ThreadLocal<AstcEncoder>(() => new AstcEncoder(_toolsDir, 4, 4, _quality), trackAllValues: true);
        _astc6 = new ThreadLocal<AstcEncoder>(() => new AstcEncoder(_toolsDir, 6, 6, _quality), trackAllValues: true);
    }

    private sealed record Job(AssetFileInfo Info, AssetTypeValueField Field, string Label, int Format, int Width, int Height, int MipCount,
        int ImageCount, long StreamOffset, uint StreamSize, string StreamPath, byte[] SourceData, bool Inline);

    private sealed record Result(Job Job, byte[] NewData, int NewFormat, int ImageSize);

    public int Convert(AssetsManager manager, AssetsFileInstance file, TypeTreeDatabase db, string dataDir, int jobs)
    {
        var list = new List<Job>();
        var meta = file.file.Metadata;
        foreach (var info in file.file.AssetInfos)
        {
            int classId = info.TypeId;
            if (classId is not (ClassTexture2D or ClassCubemap)) continue;
            AssetTypeValueField? bf;
            if (meta.TypeTreeEnabled) bf = manager.GetBaseField(file, info);
            else
            {
                var type = db.Find(classId, meta.FindTypeTreeTypeByID(classId)?.TypeHash ?? new Hash128());
                if (type is null)
                {
                    if (classId == ClassCubemap) _log($"{file.name} #{info.PathId}: no Cubemap layout, left unchanged");
                    continue;
                }
                bf = TypeTreeDatabase.Read(file, info, type);
            }
            int format = bf["m_TextureFormat"].AsInt;
            if (format is not (DXT1 or DXT5 or BC7 or DXT1Crunched or DXT5Crunched)) continue;
            string label = $"{file.name} #{info.PathId} [{bf["m_Name"].AsString}]";
            int w = bf["m_Width"].AsInt, h = bf["m_Height"].AsInt, mips = bf["m_MipCount"].AsInt;
            int images = classId == ClassCubemap ? 6 : 1;
            if (bf["m_ImageCount"] is { IsDummy: false } ic && ic.AsInt != images)
            {
                _log($"texture {label}: {ic.AsInt} images, expected {images}, skipped");
                continue;
            }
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
            list.Add(new Job(info, bf, label, format, w, h, mips, images, off, sz, path, data, inline));
        }
        if (list.Count == 0) return 0;

        var results = new Result?[list.Count];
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
            bf["m_CompleteImageSize"].AsUInt = (uint)r.ImageSize;
            bf["m_TextureFormat"].AsInt = r.NewFormat;
            r.Job.Info.SetNewData(bf);
            converted++;
        }
        return converted;
    }

    private Result? Process(Job j)
    {
        // Where each image's mips are in the source: (data, offset) of image i, mip m.
        int bcFormat;
        Func<int, int, (byte[] Data, int Offset)> source;
        var levelSize = (int w, int h, int blockBytes) => ((w + 3) / 4) * ((h + 3) / 4) * blockBytes;
        if (j.Format is DXT1Crunched or DXT5Crunched)
        {
            if (_crunch.GetInfo(j.SourceData) is not { } ci)
            {
                _log($"texture {j.Label}: not a readable CRN stream, skipped");
                return null;
            }
            if (ci.Width != j.Width || ci.Height != j.Height || ci.Faces != j.ImageCount || ci.Levels < j.MipCount || ci.BcFormat == 0)
            {
                _log($"texture {j.Label}: CRN is {ci.Width}x{ci.Height}, {ci.Faces} faces, {ci.Levels} levels, format {ci.Format}; expected {j.Width}x{j.Height}, {j.ImageCount} images, {j.MipCount} mips; skipped");
                return null;
            }
            bcFormat = ci.BcFormat;
            var levels = Enumerable.Range(0, j.MipCount).Select(m => _crunch.UnpackLevel(j.SourceData, ci, m)).ToArray();
            source = (i, m) => (levels[m], i * levelSize(Math.Max(1, j.Width >> m), Math.Max(1, j.Height >> m), ci.BytesPerBlock));
        }
        else
        {
            bcFormat = j.Format == DXT1 ? 1 : j.Format == DXT5 ? 3 : 7;
            int blockBytes = bcFormat == 1 ? 8 : 16;
            var mipOffsets = new int[j.MipCount];
            int imageSize = 0;
            for (int m = 0; m < j.MipCount; m++)
            {
                mipOffsets[m] = imageSize;
                imageSize += levelSize(Math.Max(1, j.Width >> m), Math.Max(1, j.Height >> m), blockBytes);
            }
            if ((long)imageSize * j.ImageCount > j.SourceData.Length)
            {
                _log($"texture {j.Label}: source data {j.SourceData.Length} bytes is short for {j.ImageCount} x {imageSize}, skipped");
                return null;
            }
            source = (i, m) => (j.SourceData, i * imageSize + mipOffsets[m]);
        }

        int astcBlock = bcFormat == 1 ? 6 : 4;
        int outFormat = bcFormat == 1 ? Astc6x6 : Astc4x4;
        var astc = (astcBlock == 6 ? _astc6 : _astc4).Value!;
        var outOffsets = new int[j.MipCount];
        int outImage = 0;
        for (int m = 0; m < j.MipCount; m++)
        {
            outOffsets[m] = outImage;
            outImage += astc.OutputSize(Math.Max(1, j.Width >> m), Math.Max(1, j.Height >> m));
        }
        var output = new byte[outImage * j.ImageCount];
        for (int i = 0; i < j.ImageCount; i++)
            for (int m = 0; m < j.MipCount; m++)
            {
                int w = Math.Max(1, j.Width >> m), h = Math.Max(1, j.Height >> m);
                var (data, offset) = source(i, m);
                var rgba = _bcn.Decode(bcFormat, data, offset, data.Length - offset, w, h);
                astc.Encode(rgba, w, h, output, i * outImage + outOffsets[m]);
            }
        return new Result(j, output, outFormat, outImage);
    }

    public void Dispose()
    {
        foreach (var e in _astc4.Values) e.Dispose();
        foreach (var e in _astc6.Values) e.Dispose();
        _astc4.Dispose();
        _astc6.Dispose();
    }
}
