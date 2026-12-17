using System.Diagnostics;
using Bonk.Elf;

namespace Bonk.Cli;

/// <summary>
/// Builds a replacement GameAssembly.so for the Linux player in which the translated code runs on a natively compiled
/// IL2CPP runtime (the architecture of the iOS build): work/rehost/player/ is a player folder with the build, the data
/// image and links to the game's data. The game install itself is never modified.
/// </summary>
internal static class RehostCommand
{
    public static async Task<int> RunAsync(Options opts)
    {
        var sw = Stopwatch.StartNew();
        var pb = PortBuild.Load(opts);
        var objDir = Path.Combine(pb.XlatDir, "obj");
        var shardObjs = Directory.Exists(objDir) ? Directory.EnumerateFiles(objDir, "shard_*.o").Order(StringComparer.Ordinal).ToList() : [];
        if (shardObjs.Count == 0 || shardObjs.Count != pb.ShardSources.Count())
            throw new InvalidDataException("translated shards and objects differ; run 'bonkport translate --compile' again");

        var outDir = Path.Combine(opts.Work, "rehost");
        var genDir = Path.Combine(outDir, "gen");
        var playerDir = Path.Combine(outDir, "player");
        Directory.CreateDirectory(playerDir);
        var target = NativeTarget.LinuxX64;

        var runtime = await pb.BuildRuntimeAsync(target, Path.Combine(outDir, "runtime-obj", target.Name));
        Console.WriteLine($"native symbols: {runtime.Symbols.Count:N0} in the runtime");
        var glue = await pb.GenerateGlueAsync(target, runtime, genDir, Path.Combine(playerDir, "bonk-image.bin"), opts.Get("ref"),
            opts.Flags.Contains("generic-bridges"));
        await pb.CompileGlueAsync(target, runtime, glue);

        // ---- Link: export the IL2CPP API the player loads from GameAssembly.so ----
        var exports = pb.Elf.DynamicSymbols.Where(s => s.IsDefined && s.Bind != ElfSymbol.STB_LOCAL && runtime.Symbols.Contains(s.Name))
            .Select(s => s.Name).Distinct().Order(StringComparer.Ordinal).ToList();
        var versionScript = Path.Combine(genDir, "exports.map");
        await File.WriteAllTextAsync(versionScript, "{\n  global:\n" + string.Concat(exports.Select(e => $"    \"{e}\";\n")) + "  local: *;\n};\n");
        var lib = Path.Combine(playerDir, "GameAssembly.so");
        var rsp = Path.Combine(genDir, "link.rsp");
        await File.WriteAllLinesAsync(rsp, glue.Units.Select(u => u.Obj).Concat(runtime.Objects).Concat(shardObjs).Select(p => $"\"{p}\""));
        var (lrc, lerr) = await Tool.Run("clang++", ["-shared", "-fuse-ld=lld", "-Wl,--no-undefined", "-Wl,-soname=GameAssembly.so",
            "-Wl,--version-script=" + versionScript, "-Wl,--gc-sections", "-o", lib, "@" + rsp, "-ldl", "-lpthread"]);
        if (lrc != 0) { Console.Error.WriteLine(string.Join('\n', lerr.Split('\n').Take(40))); return 4; }
        Console.WriteLine($"built {lib} ({new FileInfo(lib).Length / 1e6:F0} MB, {exports.Count} exports)");

        PreparePlayer(pb.Game.Root, playerDir);
        Console.WriteLine($"player: {playerDir} ({sw.Elapsed.TotalSeconds:F0}s)");
        Console.WriteLine("run it with: tools/run-rehost.sh");
        return 0;
    }

    /// <summary>The game's player binaries (copied) and data folders (linked), next to our GameAssembly.so.</summary>
    private static void PreparePlayer(string gameRoot, string playerDir)
    {
        foreach (var entry in new DirectoryInfo(gameRoot).EnumerateFileSystemInfos())
        {
            var dest = Path.Combine(playerDir, entry.Name);
            if (entry.Name == "GameAssembly.so") continue;
            if (entry is DirectoryInfo)
            {
                if (!Directory.Exists(dest) && !File.Exists(dest)) Directory.CreateSymbolicLink(dest, entry.FullName);
            }
            else if (entry is FileInfo f && (!File.Exists(dest) || new FileInfo(dest).Length != f.Length))
                f.CopyTo(dest, overwrite: true);
        }
    }
}
