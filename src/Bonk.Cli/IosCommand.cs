using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Bonk.Cli;

/// <summary>
/// Builds the iOS app (unsigned .ipa): the translated code compiled for arm64, the IL2CPP runtime and Unity's iOS
/// player library from the user's Unity installation, Unity's Trampoline sources as configured by an iOS export of
/// our own test project, the data image, and an iOS Data folder. Everything is cross-compiled and linked on Linux
/// with clang and ld64.lld against the iPhoneOS SDK (fetched by the ios-sdk GitHub Actions workflow).
/// </summary>
internal static partial class IosCommand
{
    private static readonly string[] Frameworks =
    [
        "AudioToolbox", "AVFoundation", "AVKit", "CFNetwork", "CoreGraphics", "CoreLocation", "CoreMedia", "CoreText", "CoreVideo",
        "Foundation", "GameController", "MediaToolbox", "Metal", "OpenAL", "QuartzCore", "Security", "SystemConfiguration", "UIKit",
    ];

    public static async Task<int> RunAsync(Options opts)
    {
        var sw = Stopwatch.StartNew();
        var repo = ReferenceCommand.FindRepoRoot();
        var sdk = Path.GetFullPath(opts.Get("sdk") ?? Path.Combine(opts.Work, "ios-sdk", "iPhoneOS.sdk"));
        if (!Directory.Exists(sdk))
            throw new DirectoryNotFoundException($"no iPhoneOS SDK at {sdk}: run the ios-sdk workflow (gh workflow run ios-sdk.yml), download it and unpack it there");
        var clangRt = Path.Combine(Path.GetDirectoryName(sdk)!, "libclang_rt.ios.a");
        var iosRef = Path.GetFullPath(opts.Get("ios-ref") ?? Path.Combine(opts.Work, "testproj", "ios-xcode"));
        if (!File.Exists(Path.Combine(iosRef, "Classes", "UnityAppController.mm")))
            throw new DirectoryNotFoundException($"no iOS export of testproj at {iosRef}: run Unity with -executeMethod BonkBuild.IosXcode -bonkOut {iosRef}");
        var dataSrc = opts.Get("data"); // an iOS Data folder made by Unity (testproj); otherwise converted from the game's

        var pb = PortBuild.Load(opts);
        var target = NativeTarget.IosArm64(sdk);
        string name = Sanitize(opts.Get("name") ?? pb.Game.ProductName ?? "Game");
        string bundleId = opts.Get("bundle-id") ?? "dev.bonkport." + name.ToLowerInvariant();
        var outDir = Path.Combine(opts.Work, "ios");
        var appDir = Path.Combine(outDir, "Payload", name + ".app");
        Directory.CreateDirectory(appDir);

        // ---- Native runtime, translated code, glue ----
        var runtime = await pb.BuildRuntimeAsync(target, Path.Combine(outDir, "runtime-obj"));
        var shards = await pb.CompileShardsAsync(target, Path.Combine(outDir, "xlat-obj"));
        var genDir = Path.Combine(outDir, "gen");
        var glue = await pb.GenerateGlueAsync(target, runtime, genDir, Path.Combine(appDir, "bonk-image.bin"), opts.Get("ref"), false,
            Path.Combine(pb.PlaybackEngines, "iOSSupport", "Variations", "il2cpp", "Managed"));
        await pb.CompileGlueAsync(target, runtime, glue);

        // ---- Unity player: Trampoline sources + registration + our main ----
        var playerLib = Path.Combine(pb.PlaybackEngines, "iOSSupport", "Trampoline", "Libraries", "libiPhone-lib-il2cpp.a");
        var trampoline = await BuildTrampolineAsync(pb, target, runtime, iosRef, playerLib, Path.Combine(outDir, "player"));

        // ---- Link ----
        var exe = Path.Combine(appDir, name);
        var rsp = Path.Combine(outDir, "link.rsp");
        var inputs = trampoline.Concat(glue.Units.Select(u => u.Obj)).Concat(runtime.Objects).Concat(shards).Append(playerLib);
        await File.WriteAllLinesAsync(rsp, inputs.Select(p => $"\"{p}\""));
        var linkArgs = new List<string>
        {
            // -adhoc_codesign: a signature slot that on-device signers replace with the real signature.
            "--target=" + target.Triple, "-isysroot", sdk, "-fuse-ld=lld", "-o", exe, "@" + rsp, "-ObjC", "-Wl,-dead_strip", "-Wl,-adhoc_codesign",
            "-weak_framework", "CoreMotion", "-liconv", "-lz", "-lc++",
        };
        foreach (var f in Frameworks) linkArgs.AddRange(["-framework", f]);
        if (File.Exists(clangRt)) linkArgs.Add(clangRt);
        var lsw = Stopwatch.StartNew();
        var (lrc, lerr) = await Tool.Run("clang++", linkArgs);
        if (lrc != 0)
        {
            var lines = lerr.Split('\n');
            Console.Error.WriteLine(string.Join('\n', lines.Where(l => l.Contains("error") || l.Contains(">>>")).Take(60)));
            return 4;
        }
        Console.WriteLine($"linked {exe} ({new FileInfo(exe).Length / 1e6:F0} MB, {lsw.Elapsed.TotalSeconds:F0}s)");
        // Keep each build's executable by UUID: crash traces in player.log name the UUID (tools/symbolize-ios-log.sh).
        var uuid = Regex.Match(await Tool.Output("llvm-objdump", "--macho", "--private-headers", exe), @"uuid ([0-9A-F-]{36})").Groups[1].Value;
        if (uuid.Length > 0)
        {
            var symbols = Path.Combine(outDir, "symbols");
            Directory.CreateDirectory(symbols);
            File.Copy(exe, Path.Combine(symbols, uuid), true);
            foreach (var old in new DirectoryInfo(symbols).EnumerateFiles().OrderByDescending(f => f.LastWriteTimeUtc).Skip(5)) old.Delete();
            Console.WriteLine($"executable uuid {uuid} (symbols kept in {symbols})");
        }

        // ---- Bundle: Info.plist, Data ----
        var sdkVersion = Regex.Match(Path.GetFileName(sdk.TrimEnd('/')), @"\d+(\.\d+)*").Value is { Length: > 0 } v ? v
            : File.Exists(Path.Combine(sdk, "SDKSettings.json")) ? Regex.Match(await File.ReadAllTextAsync(Path.Combine(sdk, "SDKSettings.json")), "\"Version\"\\s*:\\s*\"([0-9.]+)\"").Groups[1].Value : "";
        await WriteInfoPlistAsync(Path.Combine(iosRef, "Info.plist"), Path.Combine(appDir, "Info.plist"), name, bundleId, opts.Get("orientation") ?? "landscape", sdkVersion,
            pb.Game, opts.Get("icon"), appDir);
        if (dataSrc is not null) CopyData(dataSrc, Path.Combine(appDir, "Data"), pb.Game.DataDir);
        else
        {
            var builtinExtra = Path.Combine(iosRef, "Data", "Resources", "unity_builtin_extra");
            var refDir = Path.Combine(opts.Work, "testproj", "ref-bundles");
            var trees = Bonk.Assets.TypeTreeDatabase.FromBundles(Directory.Exists(refDir)
                ? Directory.EnumerateFiles(refDir, "reference", SearchOption.AllDirectories) : []);
            Bonk.Assets.IosDataBuilder.Build(new(pb.Game.DataDir, Path.Combine(appDir, "Data"), Path.Combine(Path.GetDirectoryName(pb.UnityEditor)!, "Data"),
                File.Exists(builtinExtra) ? builtinExtra : null, trees, Console.WriteLine, pb.Jobs));
        }

        // ---- Unsigned IPA ----
        var ipa = Path.Combine(outDir, name + ".ipa");
        File.Delete(ipa);
        var (zrc, zerr) = await Tool.Run("zip", ["-qr", "-y", ipa, "Payload"], outDir);
        if (zrc != 0) { Console.Error.WriteLine(zerr); return 4; }
        Console.WriteLine($"built {ipa} ({new FileInfo(ipa).Length / 1e6:F0} MB, unsigned; {sw.Elapsed.TotalMinutes:F1} min)");
        return 0;
    }

    private static string Sanitize(string s) => Regex.Replace(s, "[^A-Za-z0-9_-]", "");

    /// <summary>Compiles Unity's Trampoline (as configured by the export) plus the generated registration and our main.</summary>
    private static async Task<List<string>> BuildTrampolineAsync(PortBuild pb, NativeTarget target, PortBuild.Runtime runtime, string iosRef,
        string playerLib, string objDir)
    {
        Directory.CreateDirectory(objDir);
        // Framework-style includes (<UnityFramework/...>) resolve to the Trampoline's headers.
        var include = Path.Combine(objDir, "include", "UnityFramework");
        Directory.CreateDirectory(include);
        await File.WriteAllTextAsync(Path.Combine(include, "UnityFramework.h"), $"#include \"{Path.Combine(iosRef, "UnityFramework", "UnityFramework.h")}\"\n");
        await File.WriteAllTextAsync(Path.Combine(include, "UnityAppController.h"), $"#include \"{Path.Combine(iosRef, "Classes", "UnityAppController.h")}\"\n");

        // Registration of every engine module and internal call the player library provides (Unity generates the same
        // lists for a project; with engine code stripping off it registers all modules).
        var symbols = (await Tool.Output("llvm-nm", "--defined-only", "--format=just-symbols", playerLib)).Split('\n').Select(s => s.Trim()).ToHashSet(StringComparer.Ordinal);
        var modules = symbols.Select(s => ModuleSymbol().Match(s)).Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToList();
        var icalls = symbols.Select(s => IcallSymbol().Match(s)).Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToList();
        var classReg = new StringBuilder("// Generated by bonkport from libiPhone-lib's symbols.\nextern \"C\" void RegisterStaticallyLinkedModulesGranular()\n{\n");
        foreach (var m in modules) classReg.Append($"    void RegisterModule_{m}();\n    RegisterModule_{m}();\n");
        classReg.Append("}\n\nvoid InvokeRegisterStaticallyLinkedModuleClasses()\n{\n    void RegisterStaticallyLinkedModuleClasses();\n    RegisterStaticallyLinkedModuleClasses();\n}\n\n");
        classReg.Append("void RegisterAllClasses()\n{\n    void RegisterAllClassesGranular();\n    RegisterAllClassesGranular();\n}\n");
        var icallReg = new StringBuilder("// Generated by bonkport from libiPhone-lib's symbols.\nvoid RegisterAllStrippedInternalCalls()\n{\n");
        foreach (var i in icalls) icallReg.Append($"    void {i}();\n    {i}();\n");
        icallReg.Append("}\n");
        var classRegSrc = Path.Combine(objDir, "UnityClassRegistration.cpp");
        var icallRegSrc = Path.Combine(objDir, "UnityICallRegistration.cpp");
        await File.WriteAllTextAsync(classRegSrc, classReg.ToString());
        await File.WriteAllTextAsync(icallRegSrc, icallReg.ToString());
        Console.WriteLine($"player: {modules.Count} engine modules, {icalls.Count} internal calls registered");

        var sources = Directory.EnumerateFiles(Path.Combine(iosRef, "Classes"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".mm") || f.EndsWith(".m") || f.EndsWith(".cpp") || f.EndsWith(".c"))
            .Concat([Path.Combine(iosRef, "Libraries", "Il2CppOptions.cpp"), Path.Combine(iosRef, "Libraries", "RegisterFeatures.cpp"),
                classRegSrc, icallRegSrc, Path.Combine(pb.RuntimeDir, "ios", "bonk_main.mm"),
                Path.Combine(pb.RuntimeDir, "touch", "bonk_touch.mm")])
            .ToList();
        var ver = pb.Game.UnityVersion.Split('.');
        string[] common =
        [
            "--target=" + target.Triple, .. PortBuild.Sysroot(target), "-O2", "-w", "-fexceptions", "-fno-strict-overflow",
            $"-DUNITY_VERSION_VER={ver[0]}", $"-DUNITY_VERSION_MAJ={ver[1]}", $"-DUNITY_VERSION_MIN={Regex.Match(ver[2], @"^\d+").Value}",
            "-I" + Path.Combine(iosRef, "Classes"), "-I" + iosRef, "-I" + Path.Combine(iosRef, "Classes", "Native"), "-I" + Path.Combine(objDir, "include"),
            "-I" + Path.Combine(iosRef, "Libraries"),
            "-I" + Path.Combine(pb.Il2CppRoot, "libil2cpp"), "-I" + Path.Combine(pb.Il2CppRoot, "libil2cpp", "pch"),
            "-I" + Path.Combine(pb.Il2CppRoot, "external", "baselib", "Include"), "-I" + Path.Combine(pb.Il2CppRoot, "external", "baselib", "Platforms", "IOS", "Include"),
        ];
        // Xcode's header map lets every header in the project be included by its bare name.
        common = [.. common, .. Directory.EnumerateDirectories(Path.Combine(iosRef, "Classes"), "*", SearchOption.AllDirectories).Order().Select(d => "-I" + d)];
        var objects = new ConcurrentBag<string>();
        var errors = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(sources, new ParallelOptions { MaxDegreeOfParallelism = pb.Jobs }, async (src, ct) =>
        {
            var obj = Path.Combine(objDir, Path.GetFileName(src) + ".o");
            string ext = Path.GetExtension(src);
            List<string> args = [.. common];
            if (ext is ".mm" or ".m") args.Add("-fobjc-arc");
            if (ext is ".mm" or ".cpp") args.AddRange(["-std=gnu++17", "-fno-rtti"]);
            else args.Add("-std=gnu11");
            if (src.StartsWith(Path.Combine(iosRef, "Classes"), StringComparison.Ordinal) || ext == ".mm")
                args.AddRange(["-include", Path.Combine(iosRef, "Classes", "Prefix.pch")]);
            args.AddRange(["-c", src, "-o", obj]);
            var (rc, err) = await Tool.Run(ext is ".c" or ".m" ? "clang" : "clang++", args);
            if (rc != 0) errors.Add($"{src}:\n{string.Join('\n', err.Split('\n').Where(l => l.Contains("error")).Take(10))}");
            else objects.Add(obj);
        });
        if (!errors.IsEmpty)
        {
            foreach (var e in errors.Take(6)) Console.Error.WriteLine(e);
            throw new InvalidOperationException($"{errors.Count} Trampoline sources failed to compile");
        }
        return objects.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The exported Info.plist with names filled in, a plain launch screen (no storyboard) and the orientation, written
    /// as a binary plist like Xcode does.
    /// </summary>
    private static async Task WriteInfoPlistAsync(string template, string output, string name, string bundleId, string orientation, string sdkVersion,
        Bonk.Il2Cpp.GameInstall game, string? icon, string appDir)
    {
        var d = Plist.ReadXml(template);
        d["CFBundleExecutable"] = name;
        d["CFBundleIdentifier"] = bundleId;
        d["CFBundleName"] = name;
        d["CFBundleDisplayName"] = name;
        d["CFBundleVersion"] = "1";
        foreach (var key in d.Select(kv => kv.Key).Where(k => k.StartsWith("UILaunchStoryboardName", StringComparison.Ordinal)).ToList()) d.Remove(key);
        d["UILaunchScreen"] = new PlistDict();
        d["MinimumOSVersion"] = NativeTarget.IosMinVersion;
        d["CFBundleSupportedPlatforms"] = new List<object> { "iPhoneOS" };
        d["DTPlatformName"] = "iphoneos";
        d["DTPlatformVersion"] = sdkVersion;
        d["DTSDKName"] = "iphoneos" + sdkVersion;
        d["UIDeviceFamily"] = new List<object> { 1L, 2L };
        d["UIFileSharingEnabled"] = true;
        d["LSSupportsOpeningDocumentsInPlace"] = true;
        d["UISupportedInterfaceOrientations"] = orientation == "portrait"
            ? new List<object> { "UIInterfaceOrientationPortrait" }
            : new List<object> { "UIInterfaceOrientationLandscapeRight", "UIInterfaceOrientationLandscapeLeft" };
        var iconSource = await AppIcon.WriteAsync(game, icon, appDir, d);
        Console.WriteLine(iconSource is null ? "icon: none found (pass --icon <image>)" : $"icon: {iconSource}");
        foreach (var kv in d.ToList())
            if (kv.Value is string v && v.Contains("$(") || kv.Value is string w && w.Contains("${"))
                throw new InvalidDataException($"Info.plist: {kv.Key} still has an unexpanded variable ({kv.Value})");
        Plist.WriteBinary(d, output);
    }

    /// <summary>
    /// Copies an iOS Data folder into the bundle. The IL2CPP metadata and script lists come from the game's own build,
    /// because they must match the translated code.
    /// </summary>
    private static void CopyData(string source, string dest, string gameData)
    {
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        foreach (var rel in new[] { Path.Combine("il2cpp_data", "Metadata", "global-metadata.dat") })
        {
            var src = Path.Combine(gameData, rel);
            var dst = Path.Combine(dest, "Managed", "Metadata", "global-metadata.dat");
            if (File.Exists(src)) { Directory.CreateDirectory(Path.GetDirectoryName(dst)!); File.Copy(src, dst, true); }
        }
        foreach (var rel in new[] { "RuntimeInitializeOnLoads.json", "ScriptingAssemblies.json" })
            if (File.Exists(Path.Combine(gameData, rel))) File.Copy(Path.Combine(gameData, rel), Path.Combine(dest, rel), true);
    }

    [GeneratedRegex(@"^_RegisterModule_(\w+)$")]
    private static partial Regex ModuleSymbol();

    [GeneratedRegex(@"^__Z\d+(Register_\w+)v$")]
    private static partial Regex IcallSymbol();
}
