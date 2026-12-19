using System.Diagnostics;
using Bonk.Il2Cpp;

namespace Bonk.Cli;

/// <summary>
/// Builds everything bonkport needs from Unity, all from our own testproj (no game content) with the game's Unity version:
///   - work/testproj/linux-release: testproj as a Linux IL2CPP player, and reference-full: a relink that keeps every
///     libil2cpp function (match-runtime names the game's runtime functions against these);
///   - work/testproj/ref-bundles: the same small assets built for Linux and iOS, which teach the asset converter this
///     Unity version's serialized layouts and each platform's shader/texture encodings;
///   - work/testproj/ios-xcode: an iOS (Xcode) export, for Unity's Trampoline sources, Info.plist and the iOS
///     unity_builtin_extra, which includes the built-in shaders the game uses (their names are read from the game).
/// Outputs that already exist are kept; --force rebuilds them.
/// </summary>
internal static class ReferenceCommand
{
    public static async Task<int> RunAsync(Options opts)
    {
        var game = GameInstall.Open(opts.ResolveGame());
        var unity = opts.Get("unity") ?? FindUnityEditor(game.UnityVersion)
            ?? throw new FileNotFoundException($"Unity {game.UnityVersion} not found; install it with Unity Hub or pass --unity <path to Editor/Unity>");
        var repo = FindRepoRoot();
        var testproj = Path.Combine(repo, "testproj");
        bool force = opts.Flags.Contains("force");

        var projVersion = File.ReadLines(Path.Combine(testproj, "ProjectSettings", "ProjectVersion.txt"))
            .FirstOrDefault(l => l.StartsWith("m_EditorVersion:"))?.Split(':', 2)[1].Trim();
        if (projVersion != game.UnityVersion)
            throw new NotSupportedException($"testproj targets Unity {projVersion} but the game uses {game.UnityVersion}; update testproj/ProjectSettings/ProjectVersion.txt");
        var outRoot = Path.Combine(opts.Work, "testproj");
        Directory.CreateDirectory(outRoot);
        Console.WriteLine($"unity: {unity}");

        // ---- Linux IL2CPP player + full-runtime relink ----
        var linux = Path.Combine(outRoot, "linux-release");
        var full = Path.Combine(outRoot, "reference-full");
        if (force || !File.Exists(Path.Combine(linux, "GameAssembly.so")) || !File.Exists(Path.Combine(full, "GameAssembly.so")))
        {
            Console.WriteLine($"building testproj for Linux (IL2CPP) → {linux}");
            // -buildTarget: the Linux toolchain package only takes effect when the editor starts with Linux as the active
            // target (its scripts compile against UNITY_STANDALONE_LINUX_API); otherwise IL2CPP falls back to the system
            // compiler, and the reference no longer matches the game's code.
            if (!await RunUnity(unity, testproj, "BonkBuild.LinuxIl2Cpp", "Linux64", linux, Path.Combine(outRoot, "build-linux-release.log"),
                    "-bonkConfig", opts.Get("config") ?? "Release") || !File.Exists(Path.Combine(linux, "GameAssembly.so")))
                return 4;
            if (!LinkedWithUnityToolchain(testproj))
            {
                Console.Error.WriteLine("Unity linked the reference with the system compiler instead of its Linux toolchain (com.unity.toolchain.linux-x86_64); " +
                                        "see the log above, then retry with --force");
                return 4;
            }
            Console.WriteLine("relinking full runtime reference…");
            if (await Run(Path.Combine(repo, "tools", "relink-full-reference.sh"), repo, testproj, full) != 0) return 4;
        }
        else Console.WriteLine($"Linux reference: up to date ({linux})");

        // ---- Reference bundles (Linux + iOS) ----
        var bundles = Path.Combine(outRoot, "ref-bundles");
        if (force || !File.Exists(Path.Combine(bundles, "linux", "reference")) || !File.Exists(Path.Combine(bundles, "ios", "reference")))
        {
            Console.WriteLine($"building reference bundles → {bundles}");
            if (!await RunUnity(unity, testproj, "BonkBuild.ReferenceBundles", "Linux64", bundles, Path.Combine(outRoot, "build-ref-bundles.log"))) return 4;
        }
        else Console.WriteLine($"reference bundles: up to date ({bundles})");

        // ---- iOS export with the game's built-in shaders ----
        var ios = Path.Combine(outRoot, "ios-xcode");
        if (force || !File.Exists(Path.Combine(ios, "Classes", "UnityAppController.mm")))
        {
            var trees = Bonk.Assets.TypeTreeDatabase.FromBundles(Directory.EnumerateFiles(bundles, "reference", SearchOption.AllDirectories));
            var builtinExtra = Path.Combine(game.DataDir, "Resources", "unity_builtin_extra");
            var shaders = File.Exists(builtinExtra) ? Bonk.Assets.IosDataBuilder.ShaderNames(builtinExtra, trees) : [];
            Console.WriteLine($"exporting testproj for iOS with the game's {shaders.Count} built-in shaders → {ios}");
            if (Directory.Exists(ios)) Directory.Delete(ios, true);
            string[] extra = shaders.Count > 0 ? ["-bonkAlwaysInclude", string.Join('|', shaders)] : [];
            if (!await RunUnity(unity, testproj, "BonkBuild.IosXcode", "iOS", ios, Path.Combine(outRoot, "build-ios.log"), extra)) return 4;
        }
        else Console.WriteLine($"iOS export: up to date ({ios})");

        Console.WriteLine("reference ready; next: bonkport match-runtime");
        return 0;
    }

    /// <summary>Runs one of testproj's BonkBuild methods in batch mode. Explains the common failures.</summary>
    private static async Task<bool> RunUnity(string unity, string testproj, string method, string buildTarget, string outDir, string log, params string[] extra)
    {
        int rc = await Run(unity, testproj, ["-batchmode", "-nographics", "-quit", "-projectPath", testproj, "-buildTarget", buildTarget,
            "-executeMethod", method, "-bonkOut", outDir, .. extra, "-logFile", log]);
        if (rc == 0) return true;
        var text = File.Exists(log) ? await File.ReadAllTextAsync(log) : "";
        Console.Error.WriteLine($"Unity {method} failed (exit {rc}); see {log}");
        if (text.Contains("No valid Unity Editor license", StringComparison.Ordinal) || text.Contains("No ULF license found", StringComparison.Ordinal) && !text.Contains("Serial number assigned", StringComparison.Ordinal))
            Console.Error.WriteLine("  Unity has no license: open Unity Hub, sign in, and add a (free) Personal license under Preferences → Licenses.");
        if (text.Contains("is not supported", StringComparison.Ordinal) || text.Contains("Build target", StringComparison.Ordinal) && text.Contains("not installed", StringComparison.Ordinal))
            Console.Error.WriteLine("  A build support module may be missing: add \"Linux Build Support (IL2CPP)\" and \"iOS Build Support\" to this Unity version in Unity Hub.");
        return false;
    }

    /// <summary>True when the last GameAssembly link of testproj used Unity's toolchain (its rsp names a -fuse-ld).</summary>
    private static bool LinkedWithUnityToolchain(string testproj)
    {
        var rspDir = Path.Combine(testproj, "Library", "Bee", "artifacts", "rsp");
        if (!Directory.Exists(rspDir)) return false;
        var rsp = new DirectoryInfo(rspDir).EnumerateFiles("*.rsp").OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault(f => File.ReadAllText(f.FullName).Contains("linker-output/GameAssembly.so", StringComparison.Ordinal));
        return rsp is not null && File.ReadAllText(rsp.FullName).Contains("-fuse-ld=", StringComparison.Ordinal);
    }

    private static async Task<int> Run(string exe, string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = cwd };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start {exe}");
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    internal static string? FindUnityEditor(string version)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(home, "Unity", "Hub", "Editor", version, "Editor", "Unity"),
            Path.Combine("/opt", "unity", "editors", version, "Editor", "Unity"),
            Path.Combine("/Applications", "Unity", "Hub", "Editor", version, "Unity.app", "Contents", "MacOS", "Unity"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    internal static string FindRepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "bonkport.slnx")) && Directory.Exists(Path.Combine(d.FullName, "testproj")))
                    return d.FullName;
        }
        throw new DirectoryNotFoundException("cannot locate the bonkport repository (bonkport.slnx + testproj/)");
    }
}
