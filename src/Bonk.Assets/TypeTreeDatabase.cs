using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Bonk.Assets;

/// <summary>
/// Serialized layouts (type trees) of engine classes for one Unity version, taken from asset bundles we build from our
/// own test project with the user's Unity install. Player builds strip type trees, but every serialized file still
/// records each type's hash, so a layout is only applied to a game object whose type hash matches exactly.
/// </summary>
public sealed class TypeTreeDatabase
{
    private readonly Dictionary<int, TypeTreeType> _byClass = new();

    public IReadOnlyCollection<int> ClassIds => _byClass.Keys;

    public static TypeTreeDatabase FromBundles(IEnumerable<string> bundlePaths)
    {
        var db = new TypeTreeDatabase();
        var manager = new AssetsManager();
        foreach (var path in bundlePaths)
        {
            var bundle = manager.LoadBundleFile(path, true);
            for (int i = 0; i < bundle.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
            {
                if (!bundle.file.IsAssetsFile(i)) continue;
                var inst = manager.LoadAssetsFileFromBundle(bundle, i, false);
                if (!inst.file.Metadata.TypeTreeEnabled) continue;
                foreach (var t in inst.file.Metadata.TypeTreeTypes)
                    if (t.ScriptTypeIndex == 0xFFFF && t.Nodes.Count > 0) db._byClass.TryAdd(t.TypeId, t);
            }
        }
        manager.UnloadAll(true);
        return db;
    }

    /// <summary>The layout for a class, if its hash matches the one the game's file records.</summary>
    public TypeTreeType? Find(int classId, Hash128 typeHash)
    {
        if (!_byClass.TryGetValue(classId, out var t)) return null;
        return t.TypeHash.data.AsSpan().SequenceEqual(typeHash.data) ? t : null;
    }

    public TypeTreeType? Find(int classId) => _byClass.GetValueOrDefault(classId);

    /// <summary>Reads an object with an explicit layout (for files that carry no type trees).</summary>
    public static AssetTypeValueField Read(AssetsFileInstance inst, AssetFileInfo info, TypeTreeType type)
    {
        var template = new AssetTypeTemplateField();
        template.FromTypeTree(type);
        return template.MakeValue(inst.file.Reader, info.GetAbsoluteByteOffset(inst.file), null);
    }
}
