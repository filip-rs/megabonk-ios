using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Bonk.Cli;

/// <summary>A compile target for the native runtime (libil2cpp + Boehm GC + zlib + brotli).</summary>
/// <param name="BaselibArchive">Unity's prebuilt baselib for the platform, relative to Editor/Data/PlaybackEngines.</param>
internal sealed record NativeTarget(string Name, string Triple, string BaselibPlatform, string BaselibArchive, string[] PlatformFlags, string[] CxxFlags)
{
    public static NativeTarget LinuxX64 { get; } = new("linux-x64", "x86_64-linux-gnu", "Linux",
        "LinuxStandaloneSupport/Variations/linux64_player_nondevelopment_il2cpp/baselib.a",
        ["-D_GNU_SOURCE", "-DLINUX", "-D_FILE_OFFSET_BITS=64", "-fPIC", "-msse2", "-mcx16"], ["-D_GLIBCXX_USE_CXX11_ABI=0"]);

    public const string IosMinVersion = "15.0";

    /// <summary>iPhone (arm64), cross-compiled with the iPhoneOS SDK. libil2cpp detects iOS from TargetConditionals.h.</summary>
    public static NativeTarget IosArm64(string sdk) => new("ios-arm64", "arm64-apple-ios" + IosMinVersion, "IOS",
        "iOSSupport/Trampoline/Libraries/baselib.a",
        ["-isysroot", sdk, "-fno-common"], []);

    public bool IsApple => Triple.Contains("-apple-", StringComparison.Ordinal);
}

/// <summary>
/// Compiles the IL2CPP runtime from the Unity installation's own sources (Editor/Data/il2cpp), with the defines Unity's
/// player build uses (taken from its build graph for a Linux IL2CPP player). Objects are cached per target.
/// </summary>
internal static class NativeRuntimeBuild
{
    /// <param name="Overrides">libil2cpp source (path relative to libil2cpp) → our file compiled instead, which includes the original.</param>
    public sealed record Options(string Il2CppRoot, NativeTarget Target, string ObjDir, int Jobs, bool WriteBarriers,
        IReadOnlyDictionary<string, string>? Overrides = null);

    /// <summary>Our wrappers around libil2cpp sources (runtime/il2cpp-overrides): unmodified source plus accessors.</summary>
    public static IReadOnlyDictionary<string, string> DefaultOverrides(string repoRuntimeDir) => new Dictionary<string, string>
    {
        ["metadata/GenericMethod.cpp"] = Path.Combine(repoRuntimeDir, "il2cpp-overrides", "bonk_GenericMethod.cpp"),
        ["il2cpp-api.cpp"] = Path.Combine(repoRuntimeDir, "il2cpp-overrides", "bonk_il2cpp-api.cpp"),
    };

    private sealed record Unit(string Group, string Source, string Object, IReadOnlyList<string> Args, bool IsC);

    public static async Task<List<string>> BuildAsync(Options o)
    {
        var units = Plan(o);
        Directory.CreateDirectory(o.ObjDir);
        var sw = Stopwatch.StartNew();
        // Rebuild everything in a group when its flags change.
        var stale = new HashSet<string>();
        foreach (var g in units.GroupBy(u => u.Group))
        {
            var stamp = Path.Combine(o.ObjDir, g.Key + ".flags");
            var flags = string.Join('\n', g.First().Args);
            if (!File.Exists(stamp) || await File.ReadAllTextAsync(stamp) != flags) { stale.Add(g.Key); await File.WriteAllTextAsync(stamp, flags); }
        }
        var todo = units.Where(u => stale.Contains(u.Group) || !File.Exists(u.Object) ||
                                    File.GetLastWriteTimeUtc(u.Object) < File.GetLastWriteTimeUtc(u.Source)).ToList();
        var errors = new ConcurrentBag<string>();
        int done = 0;
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = o.Jobs }, async (u, ct) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(u.Object)!);
            var args = new List<string>(u.Args) { "-c", u.Source, "-o", u.Object };
            var (rc, err) = await Tool.Run(u.IsC ? "clang" : "clang++", args);
            if (rc != 0) { errors.Add($"{u.Source}:\n{string.Join('\n', err.Split('\n').Take(12))}"); File.Delete(u.Object); }
            int n = Interlocked.Increment(ref done);
            if (n % 50 == 0) Console.WriteLine($"  runtime: {n}/{todo.Count}");
        });
        if (!errors.IsEmpty)
        {
            foreach (var e in errors.Take(5)) Console.Error.WriteLine(e);
            throw new InvalidOperationException($"{errors.Count} runtime sources failed to compile");
        }
        Console.WriteLine($"runtime ({o.Target.Name}): {units.Count} objects, {todo.Count} compiled ({sw.Elapsed.TotalSeconds:F1}s)");
        return units.Select(u => u.Object).ToList();
    }

    /// <summary>Flags for our own C++ that includes libil2cpp headers (the language standard is left to the caller).</summary>
    public static string[] ConsumerFlags(Options o)
    {
        var (common, runtimeDefs, _) = Flags(o);
        return [.. common, "-fno-rtti", .. o.Target.CxxFlags, .. runtimeDefs];
    }

    private static (string[] Common, string[] RuntimeDefs, string[] GcDefs) Flags(Options o)
    {
        string root = o.Il2CppRoot, lib = Path.Combine(root, "libil2cpp");
        var t = o.Target;
        string[] common = ["--target=" + t.Triple, "-O2", "-g0", "-fexceptions", "-fvisibility=hidden", "-fno-strict-overflow",
            "-ffunction-sections", "-fdata-sections", "-w", "-DNDEBUG", "-D__STDC_FORMAT_MACROS", .. t.PlatformFlags];
        string[] gcConfig = o.WriteBarriers ? ["-DIL2CPP_ENABLE_WRITE_BARRIERS=1", "-DIL2CPP_INCREMENTAL_TIME_SLICE=3"] : [];
        string[] runtimeDefs =
        [
            "-DBASELIB_INLINE_NAMESPACE=il2cpp_baselib", "-DIL2CPP_MONO_DEBUGGER_DISABLED", "-DRUNTIME_IL2CPP", .. gcConfig,
            "-DGC_NOT_DLL", "-DIL2CPP_DEFAULT_DATA_DIR_PATH=Data",
            "-I" + Path.Combine(root, "external", "bdwgc", "include"), "-I" + Path.Combine(lib, "pch"), "-I" + lib,
            "-I" + Path.Combine(root, "external", "baselib", "Include"),
            "-I" + Path.Combine(lib, "os", "ClassLibraryPAL", "brotli", "include"),
            "-I" + Path.Combine(root, "external", "baselib", "Platforms", t.BaselibPlatform, "Include"),
        ];
        string[] gcDefs =
        [
            "-DGC_NOT_DLL", .. gcConfig, "-DHAVE_BOEHM_GC", "-DDEFAULT_GC_NAME=BDWGC", "-DALL_INTERIOR_POINTERS=1",
            "-DGC_GCJ_SUPPORT=1", "-DJAVA_FINALIZATION=1", "-DNO_EXECUTE_PERMISSION=1", "-DGC_NO_THREADS_DISCOVERY=1",
            "-DIGNORE_DYNAMIC_LOADING=1", "-DGC_DONT_REGISTER_MAIN_STATIC_DATA=1", "-DGC_VERSION_MAJOR=7", "-DGC_VERSION_MINOR=7",
            "-DGC_VERSION_MICRO=0", "-DGC_THREADS=1", "-DUSE_MMAP=1", "-DUSE_MUNMAP=1",
            "-I" + Path.Combine(root, "external", "bdwgc", "libatomic_ops", "src"), "-I" + Path.Combine(root, "external", "bdwgc", "include"),
        ];
        return (common, runtimeDefs, gcDefs);
    }

    private static List<Unit> Plan(Options o)
    {
        string root = o.Il2CppRoot, lib = Path.Combine(root, "libil2cpp");
        var t = o.Target;
        var (common, runtimeDefs, gcDefs) = Flags(o);

        var units = new List<Unit>();
        void Add(string group, string src, string[] args, bool isC)
        {
            var rel = Path.GetRelativePath(root, src).Replace('/', '_').Replace('\\', '_');
            units.Add(new Unit(group, src, Path.Combine(o.ObjDir, group, Path.ChangeExtension(rel, ".o")), args, isC));
        }
        foreach (var src in Directory.EnumerateFiles(lib, "*.cpp", SearchOption.AllDirectories).Where(p => !p.Contains($"{Path.DirectorySeparatorChar}pch{Path.DirectorySeparatorChar}")).Order(StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(lib, src).Replace('\\', '/');
            var actual = o.Overrides?.GetValueOrDefault(rel) ?? src;
            units.Add(new Unit("il2cpp", actual, Path.Combine(o.ObjDir, "il2cpp", Path.ChangeExtension(Path.GetRelativePath(root, src).Replace('/', '_').Replace('\\', '_'), ".o")),
                [.. common, "-std=c++11", "-fno-rtti", .. t.CxxFlags, .. runtimeDefs], false));
        }
        foreach (var src in Directory.EnumerateFiles(lib, "*.c", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            Add("il2cpp-c", src, [.. common, .. runtimeDefs], true);
        foreach (var name in new[] { "gc.c", "krait_signal_handler.c" })
            Add("bdwgc", Path.Combine(root, "external", "bdwgc", "extra", name), [.. common, .. gcDefs], true);
        foreach (var src in Directory.EnumerateFiles(Path.Combine(root, "external", "zlib"), "*.c").Order(StringComparer.Ordinal))
            Add("zlib", src, common, true);
        return units;
    }
}

internal static class Tool
{
    public static async Task<(int ExitCode, string StdErr)> Run(string exe, IEnumerable<string> args, string? cwd = null)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var outp = p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        var o = await outp;
        return (p.ExitCode, (await err) + (p.ExitCode != 0 ? o : ""));
    }

    public static async Task<string> Output(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return await o;
    }

    public static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();
}
