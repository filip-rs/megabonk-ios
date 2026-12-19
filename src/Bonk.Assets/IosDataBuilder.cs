using System.Buffers.Binary;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using Bonk.Assets.Shaders;
using Bonk.Assets.Textures;

namespace Bonk.Assets;

/// <summary>
/// Turns a desktop player's Data folder into an iOS app's Data folder:
///   - serialized files and asset bundles are marked as built for iOS (target platform 9);
///   - shaders and compute shaders are converted to Metal, DXT/BC textures to ASTC;
///   - built-in resources come from the user's Unity install (iOS Build Support) and an iOS build of our test project;
///   - IL2CPP metadata/resources move to Managed/, StreamingAssets to Raw/;
///   - desktop-only pieces (native plugins, the window icon) are left out.
/// </summary>
public sealed class IosDataBuilder
{
    public const uint PlatformIos = 9;

    public sealed record Options(
        string GameDataDir,
        string OutDataDir,
        string UnityDataDir,          // <Unity>/Editor/Data
        string? BuiltinExtra,         // unity_builtin_extra from an iOS build of our test project
        TypeTreeDatabase? Trees,
        Action<string>? Log = null,
        int Jobs = 0,
        float AstcQuality = 30f);

    public sealed record Report(int SerializedFiles, int Bundles, int CopiedFiles, long Bytes, int ShadersConverted,
        int ComputeShadersConverted, int TexturesConverted, List<string> Skipped);

    public static Report Build(Options o)
    {
        var log = o.Log ?? (_ => { });
        int jobs = o.Jobs > 0 ? o.Jobs : Environment.ProcessorCount;
        if (Directory.Exists(o.OutDataDir)) Directory.Delete(o.OutDataDir, true);
        Directory.CreateDirectory(o.OutDataDir);
        int copied = 0;
        long bytes = 0;
        var skipped = new List<string>();

        // ---- Copy every file to its iOS place first (streamed resource files must exist before converting textures) ----
        foreach (var src in Directory.EnumerateFiles(o.GameDataDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(o.GameDataDir, src).Replace('\\', '/');
            string? dstRel = MapPath(rel);
            if (dstRel is null) { skipped.Add(rel); continue; }
            var dst = Path.Combine(o.OutDataDir, dstRel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

            if (rel == "Resources/unity default resources")
            {
                var unityDefault = Path.Combine(o.UnityDataDir, "PlaybackEngines", "iOSSupport", "Data", "Resources", "unity default resources");
                if (File.Exists(unityDefault)) File.Copy(unityDefault, dst);
                else { File.Copy(src, dst); log($"warning: {unityDefault} missing, using the desktop unity default resources"); }
                copied++;
            }
            else if (rel == "Resources/unity_builtin_extra" && o.BuiltinExtra is not null && File.Exists(o.BuiltinExtra))
            {
                File.Copy(o.BuiltinExtra, dst);
                copied++;
            }
            else if (rel == "boot.config")
            {
                var lines = File.ReadAllLines(src).Where(l => !l.StartsWith("gfx-enable-", StringComparison.Ordinal));
                File.WriteAllLines(dst, lines);
                copied++;
            }
            else
            {
                File.Copy(src, dst);
                copied++;
            }
            bytes += new FileInfo(dst).Length;
        }

        var machineConfig = Path.Combine(o.UnityDataDir, "MonoBleedingEdge", "etc", "mono", "4.0", "machine.config");
        if (File.Exists(machineConfig))
        {
            var dst = Path.Combine(o.OutDataDir, "Managed", "mono", "4.0", "machine.config");
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(machineConfig, dst, true);
        }

        // ---- Convert assets in place in the output folder ----
        int serialized = 0, bundles = 0, shaders = 0, computes = 0, textures = 0;
        if (o.Trees is not null)
        {
            var tools = Path.Combine(o.UnityDataDir, "Tools");
            UnityShaderCompiler compiler;
            try { compiler = new UnityShaderCompiler(tools); }
            catch (Exception e)
            {
                throw new InvalidOperationException($"cannot load Unity's shader compiler from {tools}: {e.Message}", e);
            }
            var shaderConv = new ShaderConverter(compiler, log);
            var computeConv = new ComputeShaderConverter(compiler, log);
            using var textureConv = new TextureConverter(tools, log, o.AstcQuality);

            foreach (var dst in Directory.EnumerateFiles(o.OutDataDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList())
            {
                if (IsBundle(dst))
                {
                    RetargetBundle(dst);
                    bundles++;
                    continue;
                }
                if (!IsSerializedFile(dst)) continue;
                serialized++;
                var manager = new AssetsManager();
                AssetsFileInstance inst;
                try { inst = manager.LoadAssetsFile(dst, false); }
                catch (Exception e) { log($"warning: {dst}: {e.Message}"); continue; }
                bool changed = false;
                var shaderList = inst.file.AssetInfos.Where(i => i.TypeId == 48).ToList();
                foreach (var info in shaderList)
                {
                    var bf = ShaderConverter.ReadField(manager, inst, info, o.Trees);
                    if (bf is null) continue;
                    try
                    {
                        if (shaderConv.ConvertShader(bf, $"{Path.GetFileName(dst)} #{info.PathId}"))
                        {
                            info.SetNewData(bf);
                            changed = true;
                            shaders++;
                        }
                    }
                    catch (Exception e)
                    {
                        throw new InvalidOperationException($"shader conversion failed for {dst} #{info.PathId}: {e.Message}", e);
                    }
                }
                foreach (var info in inst.file.AssetInfos.Where(i => i.TypeId == 72).ToList())
                {
                    AssetTypeValueField? bf;
                    var meta = inst.file.Metadata;
                    if (meta.TypeTreeEnabled) bf = manager.GetBaseField(inst, info);
                    else
                    {
                        var type = o.Trees.Find(72, meta.FindTypeTreeTypeByID(72)?.TypeHash ?? new Hash128());
                        bf = type is null ? null : TypeTreeDatabase.Read(inst, info, type);
                    }
                    if (bf is null) continue;
                    try
                    {
                        if (computeConv.ConvertCompute(bf, $"{Path.GetFileName(dst)} #{info.PathId}"))
                        {
                            info.SetNewData(bf);
                            changed = true;
                            computes++;
                        }
                    }
                    catch (Exception e)
                    {
                        throw new InvalidOperationException($"compute shader conversion failed for {dst} #{info.PathId}: {e.Message}", e);
                    }
                }
                int tx;
                try { tx = textureConv.Convert(manager, inst, o.Trees, o.OutDataDir, jobs); }
                catch (Exception e) { throw new InvalidOperationException($"texture conversion failed in {dst}: {e.Message}", e); }
                if (tx > 0) { changed = true; textures += tx; }

                if (changed)
                {
                    inst.file.Metadata.TargetPlatform = PlatformIos;
                    var tmp = dst + ".tmp";
                    using (var w = new AssetsFileWriter(tmp)) inst.file.Write(w);
                    manager.UnloadAll(true);
                    File.Move(tmp, dst, true);
                }
                else
                {
                    manager.UnloadAll(true);
                    PatchPlatform(dst);
                }
            }
            log($"converted: {shaders} shaders, {computes} compute shaders, {textures} textures");
        }
        else
        {
            foreach (var dst in Directory.EnumerateFiles(o.OutDataDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                if (IsBundle(dst)) { RetargetBundle(dst); bundles++; }
                else if (IsSerializedFile(dst)) { serialized++; PatchPlatform(dst); }
            }
        }

        // Retargeted bundles no longer match the CRCs their Addressables catalog was built with.
        foreach (var catalog in Directory.EnumerateFiles(o.OutDataDir, "catalog*.json", SearchOption.AllDirectories))
        {
            int n = AddressablesCatalog.ClearBundleCrcs(catalog);
            if (n > 0) log($"{Path.GetRelativePath(o.OutDataDir, catalog)}: cleared {n} bundle CRCs");
        }

        bytes = Directory.EnumerateFiles(o.OutDataDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        log($"iOS data: {serialized} serialized files, {bundles} bundles, {copied} copied files, {bytes / 1e6:F0} MB; {shaders} shaders, {computes} compute shaders, {textures} textures converted; skipped {skipped.Count}");
        return new Report(serialized, bundles, copied, bytes, shaders, computes, textures, skipped);
    }

    /// <summary>
    /// The names of the shaders in a serialized file (for the game's unity_builtin_extra: the built-in shaders the game
    /// uses, which the iOS export of our test project must include so its unity_builtin_extra has their iOS versions).
    /// </summary>
    public static List<string> ShaderNames(string path, TypeTreeDatabase trees)
    {
        var manager = new AssetsManager();
        try
        {
            var inst = manager.LoadAssetsFile(path, false);
            var names = new List<string>();
            foreach (var info in inst.file.AssetInfos.Where(i => i.TypeId == 48))
                if (ShaderConverter.ReadField(manager, inst, info, trees)?["m_ParsedForm"]["m_Name"].AsString is { Length: > 0 } name)
                    names.Add(name);
            return names.Distinct(StringComparer.Ordinal).ToList();
        }
        finally { manager.UnloadAll(true); }
    }

    /// <summary>Where a desktop Data file goes in the iOS Data folder, or null to leave it out.</summary>
    private static string? MapPath(string rel)
    {
        if (rel.StartsWith("Plugins/", StringComparison.Ordinal)) return null;            // desktop native libraries
        if (rel == "Resources/UnityPlayer.png") return null;                               // desktop window icon
        if (rel.StartsWith("il2cpp_data/", StringComparison.Ordinal)) return "Managed/" + rel["il2cpp_data/".Length..];
        if (rel.StartsWith("StreamingAssets/", StringComparison.Ordinal)) return "Raw/" + rel["StreamingAssets/".Length..];
        if (rel.StartsWith("MonoBleedingEdge/", StringComparison.Ordinal)) return null;
        return rel;
    }

    public static bool IsSerializedFile(string path)
    {
        if (path.EndsWith(".resS", StringComparison.Ordinal) || path.EndsWith(".resource", StringComparison.Ordinal) ||
            path.EndsWith(".json", StringComparison.Ordinal) || path.EndsWith(".dat", StringComparison.Ordinal)) return false;
        if (IsBundle(path)) return false;
        try { return AssetsFile.IsAssetsFile(path); } catch { return false; }
    }

    private static bool IsBundle(string path)
    {
        Span<byte> sig = stackalloc byte[7];
        using var f = File.OpenRead(path);
        return f.Read(sig) == 7 && Encoding.ASCII.GetString(sig) == "UnityFS";
    }

    /// <summary>
    /// Sets the target platform in a serialized file's metadata without rewriting it: after the 48-byte header
    /// (format 22+) comes the Unity version string, then the platform as a 32-bit value in the file's byte order.
    /// </summary>
    public static void PatchPlatform(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var head = new byte[0x80];
        int n = f.Read(head);
        uint format = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(8));
        if (format < 22) throw new NotSupportedException($"serialized file format {format}");
        bool bigEndian = head[0x10] != 0;
        int end = Array.IndexOf(head, (byte)0, 0x30, n - 0x30);
        if (end < 0) throw new InvalidDataException("no version string in serialized file header");
        var platform = new byte[4];
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(platform, PlatformIos);
        else BinaryPrimitives.WriteUInt32LittleEndian(platform, PlatformIos);
        f.Position = end + 1;
        f.Write(platform);
    }

    /// <summary>Marks an asset bundle's serialized files as iOS and writes the bundle uncompressed (in place when src == dst).</summary>
    private static void RetargetBundle(string src, string? dstOut = null)
    {
        var dst = dstOut ?? src;
        var manager = new AssetsManager();
        var bundle = manager.LoadBundleFile(src, true); // decompresses into memory
        var dirs = bundle.file.BlockAndDirInfo.DirectoryInfos;
        for (int i = 0; i < dirs.Count; i++)
        {
            if (!bundle.file.IsAssetsFile(i)) continue;
            var inst = manager.LoadAssetsFileFromBundle(bundle, i, false);
            inst.file.Metadata.TargetPlatform = PlatformIos;
            dirs[i].SetNewData(inst.file);
        }
        var tmp = dst + ".tmp";
        using (var w = new AssetsFileWriter(tmp)) bundle.file.Write(w);
        manager.UnloadAll(true);
        File.Move(tmp, dst, true);
    }
}
