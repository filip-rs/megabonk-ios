using AssetsTools.NET;
using AssetsTools.NET.Extra;
using Bonk.Assets;

namespace Bonk.Cli;

/// <summary>
/// Dumps objects of a serialized file or asset bundle, using the file's own type trees or, for player files that have
/// none, the layouts from our reference bundles (verified by type hash).
///   bonkport assets-dump &lt;file&gt; [--class Shader] [--max 3] [--array 8]
/// </summary>
internal static class AssetsDumpCommand
{
    public static Task<int> RunAsync(Options opts)
    {
        var path = opts.Positional.FirstOrDefault() ?? throw new ArgumentException("usage: assets-dump <file> [--class Name] [--max n]");
        var refDir = Path.Combine(opts.Work, "testproj", "ref-bundles");
        var db = TypeTreeDatabase.FromBundles(Directory.Exists(refDir)
            ? Directory.EnumerateFiles(refDir, "reference", SearchOption.AllDirectories) : []);
        var classFilter = opts.Get("class");
        int max = int.Parse(opts.Get("max") ?? "3");
        int maxArray = int.Parse(opts.Get("array") ?? "8");

        var manager = new AssetsManager();
        var files = new List<AssetsFileInstance>();
        if (AssetsFile.IsAssetsFile(path)) files.Add(manager.LoadAssetsFile(path, false));
        else
        {
            var bundle = manager.LoadBundleFile(path, true);
            for (int i = 0; i < bundle.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
                if (bundle.file.IsAssetsFile(i)) files.Add(manager.LoadAssetsFileFromBundle(bundle, i, false));
        }
        foreach (var inst in files)
        {
            var meta = inst.file.Metadata;
            Console.WriteLine($"== {inst.name}: platform {meta.TargetPlatform}, version {meta.UnityVersion}, type trees {meta.TypeTreeEnabled}, {inst.file.AssetInfos.Count} objects");
            var counts = new Dictionary<int, int>();
            foreach (var info in inst.file.AssetInfos)
            {
                int classId = info.GetTypeId(inst.file);
                var name = ((AssetClassID)classId).ToString();
                if (classFilter is not null && name != classFilter) continue;
                counts[classId] = counts.GetValueOrDefault(classId) + 1;
                if (counts[classId] > max) continue;
                var type = meta.TypeTreeEnabled ? null : db.Find(classId, meta.FindTypeTreeTypeByID(classId)?.TypeHash ?? new Hash128());
                AssetTypeValueField field;
                try
                {
                    field = meta.TypeTreeEnabled ? manager.GetBaseField(inst, info) : type is null ? null! : TypeTreeDatabase.Read(inst, info, type);
                }
                catch (Exception e) { Console.WriteLine($"-- {name} #{info.PathId}: cannot read ({e.Message})"); continue; }
                if (field is null) { Console.WriteLine($"-- {name} #{info.PathId}: no layout ({info.ByteSize} bytes)"); continue; }
                Console.WriteLine($"-- {name} #{info.PathId} ({info.ByteSize} bytes)");
                Console.Write(FieldDump.Dump(field, maxArray));
            }
            if (classFilter is null)
                Console.WriteLine("classes: " + string.Join(", ", counts.OrderByDescending(kv => kv.Value).Select(kv => $"{(AssetClassID)kv.Key} {kv.Value}")));
        }
        return Task.FromResult(0);
    }
}
