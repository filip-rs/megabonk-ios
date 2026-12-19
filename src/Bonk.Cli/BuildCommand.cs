using System.Diagnostics;
using System.IO.Compression;
using Bonk.Il2Cpp;

namespace Bonk.Cli;

/// <summary>
/// bonkport build: everything from a game install to an unsigned IPA in one command. Checks the prerequisites first,
/// unpacks a downloaded iOS SDK, then runs reference → match-runtime → translate → ios. Steps whose output exists for
/// this game build are skipped; a game update (different GameAssembly/metadata) redoes the game-specific ones.
/// </summary>
internal static class BuildCommand
{
    private static readonly (string Tool, string Why)[] Tools =
    [
        ("clang", "C compiler"), ("clang++", "C++ compiler"), ("ld64.lld", "LLVM Mach-O linker (lld)"),
        ("llvm-nm", "LLVM tools"), ("llvm-objdump", "LLVM tools"), ("llvm-cxxfilt", "LLVM tools"),
        ("glslangValidator", "OpenGL shader compiler (glslang)"), ("zip", "IPA packaging"), ("tar", "SDK unpacking"), ("xz", "SDK unpacking"),
    ];

    public static async Task<int> RunAsync(Options opts)
    {
        var sw = Stopwatch.StartNew();
        // ---- Prerequisites ----
        var problems = new List<string>();
        var missingTools = Tools.Where(t => !OnPath(t.Tool)).ToList();
        foreach (var t in missingTools) problems.Add($"'{t.Tool}' is not on PATH ({t.Why})");

        GameInstall? game = null;
        try { game = GameInstall.Open(opts.ResolveGame()); }
        catch (Exception e) when (e is ArgumentException or DirectoryNotFoundException or FileNotFoundException or InvalidDataException)
        { problems.Add($"game: {e.Message}"); }

        string? unity = null;
        if (game is not null)
        {
            Console.WriteLine($"game: {game.Root} (Unity {game.UnityVersion})");
            unity = opts.Get("unity") ?? ReferenceCommand.FindUnityEditor(game.UnityVersion);
            if (unity is null) problems.Add($"Unity {game.UnityVersion} is not installed (Unity Hub → Installs → Install Editor → Archive; or pass --unity <path to Editor/Unity>)");
            else
            {
                var engines = Path.Combine(Path.GetDirectoryName(unity)!, "Data", "PlaybackEngines");
                if (!Directory.Exists(Path.Combine(engines, "LinuxStandaloneSupport", "Variations", "linux64_player_nondevelopment_il2cpp")))
                    problems.Add($"Unity {game.UnityVersion} lacks the \"Linux Build Support (IL2CPP)\" module (Unity Hub → Installs → ⚙ → Add modules)");
                if (!Directory.Exists(Path.Combine(engines, "iOSSupport")))
                    problems.Add($"Unity {game.UnityVersion} lacks the \"iOS Build Support\" module (Unity Hub → Installs → ⚙ → Add modules)");
            }
        }

        var sdkDir = Path.Combine(opts.Work, "ios-sdk");
        if (opts.Get("sdk") is null)
        {
            try { UnpackSdk(sdkDir); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException) { problems.Add($"iOS SDK: {e.Message}"); }
            if (!Directory.Exists(Path.Combine(sdkDir, "iPhoneOS.sdk")) || !File.Exists(Path.Combine(sdkDir, "libclang_rt.ios.a")))
                problems.Add($"no iPhoneOS SDK in {sdkDir}: run the ios-sdk GitHub workflow (see README) and put its download (the .zip, or the files in it) there");
        }

        if (problems.Count > 0)
        {
            Console.Error.WriteLine("cannot build yet:");
            foreach (var p in problems) Console.Error.WriteLine("  - " + p);
            if (missingTools.Count > 0)
                Console.Error.WriteLine("  Arch: sudo pacman -S clang lld llvm glslang zip xz   ·   Debian/Ubuntu: sudo apt install clang lld llvm glslang-tools zip xz-utils");
            return 3;
        }
        if (unity is not null && opts.Get("unity") is null) opts.Values["unity"] = unity;

        // ---- Has the game changed since the last build? ----
        var stampPath = Path.Combine(opts.Work, "build-stamp.txt");
        var stamp = Stamp(game!);
        // Without a stamp (first build, or a work folder from before stamps), outputs newer than the game's code count.
        var gameTime = new[] { game!.GameAssemblyPath, game.MetadataPath }.Max(f => File.GetLastWriteTimeUtc(f));
        bool gameChanged = File.Exists(stampPath)
            ? (await File.ReadAllTextAsync(stampPath)).Trim() != stamp
            : new[] { Path.Combine(opts.Work, "runtime-map", "runtime-names.tsv"), Path.Combine(opts.Work, "translated", "functions.tsv") }
                .Any(f => !File.Exists(f) || File.GetLastWriteTimeUtc(f) < gameTime);
        bool force = opts.Flags.Contains("force");
        if (gameChanged && File.Exists(stampPath)) Console.WriteLine("the game was updated since the last build: redoing the game-specific steps");

        // ---- Steps ----
        Console.WriteLine("\n== 1/4 reference (Unity builds of our test project) ==");
        int rc = await ReferenceCommand.RunAsync(opts);
        if (rc != 0) return rc;

        Console.WriteLine("\n== 2/4 match-runtime ==");
        if (force || gameChanged || !File.Exists(Path.Combine(opts.Work, "runtime-map", "runtime-names.tsv")))
        {
            rc = await MatchRuntimeCommand.RunAsync(opts);
            if (rc != 0) return rc;
        }
        else Console.WriteLine("up to date");

        Console.WriteLine("\n== 3/4 translate ==");
        if (force || gameChanged || !File.Exists(Path.Combine(opts.Work, "translated", "functions.tsv")))
        {
            rc = await TranslateCommand.RunAsync(opts);
            if (rc != 0) return rc;
        }
        else Console.WriteLine("up to date");
        await File.WriteAllTextAsync(stampPath, stamp + "\n");

        Console.WriteLine("\n== 4/4 ios ==");
        rc = await IosCommand.RunAsync(opts);
        if (rc == 0) Console.WriteLine($"\ndone in {sw.Elapsed.TotalMinutes:F0} min. Install the .ipa above with AltStore/SideStore (see README).");
        return rc;
    }

    /// <summary>Identifies the game build: the code, metadata and Unity version the translation depends on.</summary>
    private static string Stamp(GameInstall game)
    {
        var asm = new FileInfo(game.GameAssemblyPath);
        var meta = new FileInfo(game.MetadataPath);
        return $"{game.UnityVersion} {asm.Length} {asm.LastWriteTimeUtc.Ticks} {meta.Length} {meta.LastWriteTimeUtc.Ticks}";
    }

    /// <summary>
    /// Accepts the ios-sdk workflow's download in work/ios-sdk as it comes (the artifact .zip, or the files in it) and
    /// unpacks it to work/ios-sdk/iPhoneOS.sdk + libclang_rt.ios.a.
    /// </summary>
    private static void UnpackSdk(string dir)
    {
        if (!Directory.Exists(dir) || Directory.Exists(Path.Combine(dir, "iPhoneOS.sdk"))) return;
        foreach (var zip in Directory.EnumerateFiles(dir, "*.zip"))
        {
            Console.WriteLine($"unpacking {Path.GetFileName(zip)}");
            ZipFile.ExtractToDirectory(zip, dir, overwriteFiles: true);
        }
        var tarball = Directory.EnumerateFiles(dir, "iPhoneOS*.sdk.tar.xz", SearchOption.AllDirectories).OrderDescending().FirstOrDefault();
        if (tarball is null) return;
        if (Path.GetDirectoryName(tarball) != dir)
            foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(tarball)!)) File.Move(f, Path.Combine(dir, Path.GetFileName(f)), true);
        tarball = Path.Combine(dir, Path.GetFileName(tarball));
        Console.WriteLine($"unpacking {Path.GetFileName(tarball)}");
        var psi = new ProcessStartInfo("tar") { WorkingDirectory = dir, RedirectStandardError = true };
        foreach (var a in new[] { "--warning=no-unknown-keyword", "-xJf", tarball }) psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi) ?? throw new InvalidOperationException("cannot run tar"))
        {
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidDataException($"tar failed on {tarball}: {err.Trim()}");
        }
        if (Directory.Exists(Path.Combine(dir, "iPhoneOS.sdk"))) return;
        var unpacked = Directory.EnumerateDirectories(dir, "iPhoneOS*.sdk").FirstOrDefault()
            ?? throw new InvalidDataException($"{tarball} has no iPhoneOS*.sdk folder");
        Directory.Move(unpacked, Path.Combine(dir, "iPhoneOS.sdk"));
    }

    private static bool OnPath(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(d => File.Exists(Path.Combine(d, tool)));
}
