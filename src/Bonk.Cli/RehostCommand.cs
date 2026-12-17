using System.Diagnostics;
using System.Globalization;
using System.Text;
using Bonk.Elf;
using Bonk.Il2Cpp;
using Bonk.Translator;
using Bonk.Translator.X86;

namespace Bonk.Cli;

/// <summary>
/// Builds a replacement GameAssembly.so for the Linux player in which the translated code runs on a natively compiled
/// IL2CPP runtime (the architecture of the iOS build): work/rehost/player/ is a player folder with the build, the data
/// image and links to the game's data. The game install itself is never modified.
/// </summary>
internal static class RehostCommand
{
    /// <summary>C++ ABI imports implemented by runtime/bridge/bonk_eh.cpp instead of being bridged.</summary>
    private static readonly HashSet<string> EhShims =
    [
        "__cxa_begin_catch", "__cxa_end_catch", "_Unwind_Resume", "__cxa_rethrow", "__cxa_allocate_exception",
        "__cxa_free_exception", "__cxa_throw",
    ];

    public static async Task<int> RunAsync(Options opts)
    {
        var sw = Stopwatch.StartNew();
        var game = GameInstall.Open(opts.ResolveGame());
        int jobs = int.Parse(opts.Get("jobs") ?? Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        var xlatDir = Path.Combine(opts.Work, "translated");
        var functionsTsv = Path.Combine(xlatDir, "functions.tsv");
        var objDir = Path.Combine(xlatDir, "obj");
        if (!File.Exists(functionsTsv) || !Directory.Exists(objDir))
            throw new FileNotFoundException("run 'bonkport translate --compile' first", functionsTsv);
        var shardObjs = Directory.EnumerateFiles(objDir, "shard_*.o").Order(StringComparer.Ordinal).ToList();
        if (shardObjs.Count != Directory.EnumerateFiles(xlatDir, "shard_*.cpp").Count())
            throw new InvalidDataException("translated shards and objects differ; run 'bonkport translate --compile' again");

        var outDir = Path.Combine(opts.Work, "rehost");
        var genDir = Path.Combine(outDir, "gen");
        var playerDir = Path.Combine(outDir, "player");
        Directory.CreateDirectory(genDir);
        Directory.CreateDirectory(playerDir);
        var runtimeDir = TranslateCommand.RepoRuntimeDir();

        // ---- Game image, runtime map, registration ----
        var elf = ElfFile.Load(game.GameAssemblyPath);
        var relocs = new RelocationIndex(elf);
        var mapDir = Path.Combine(opts.Work, "runtime-map");
        var runtimeNames = File.ReadLines(Path.Combine(mapDir, "runtime-names.tsv")).Skip(1).Select(l => l.Split('\t'))
            .ToDictionary(p => Convert.ToUInt64(p[0], 16), p => p[3]);
        ulong boundary = File.ReadLines(Path.Combine(mapDir, "text-classification.tsv")).Skip(1).Select(l => l.Split('\t'))
            .Where(p => p[1] == "bridge").Select(p => Convert.ToUInt64(p[0], 16)).Min();
        var fdes = EhFrameParser.ParseFromHeader(elf).GroupBy(f => f.Start).Select(g => g.MaxBy(f => f.Size)!).OrderBy(f => f.Start).ToList();
        var register = runtimeNames.FirstOrDefault(kv => kv.Value.StartsWith("_Z23il2cpp_codegen_register", StringComparison.Ordinal)).Key;
        if (register == 0) throw new InvalidDataException("il2cpp_codegen_register is not in the runtime map");
        var reg = CodeRegistration.Find(elf, relocs, register, fdes.Select(f => (f.Start, f.Size)));
        var functions = File.ReadLines(functionsTsv).Select(l => l.Split('\t'))
            .Select(p => (Va: Convert.ToUInt64(p[0], 16), Size: ulong.Parse(p[1], CultureInfo.InvariantCulture), Name: p[2]))
            .OrderBy(f => f.Va).ToList();
        var translated = functions.Select(f => f.Va).ToHashSet();

        // ---- Native runtime from the Unity installation's sources ----
        var unity = opts.Get("unity") ?? ReferenceCommand.FindUnityEditor(game.UnityVersion)
            ?? throw new FileNotFoundException($"Unity {game.UnityVersion} not found; install it with Unity Hub or pass --unity <path to Editor/Unity>");
        var il2cppRoot = Path.Combine(Path.GetDirectoryName(unity)!, "Data", "il2cpp");
        bool writeBarriers = runtimeNames.Values.Any(n => n.StartsWith("_Z25Il2CppCodeGenWriteBarrier", StringComparison.Ordinal));
        var target = NativeTarget.LinuxX64;
        var runtimeOptions = new NativeRuntimeBuild.Options(il2cppRoot, target, Path.Combine(outDir, "runtime-obj", target.Name), jobs, writeBarriers,
            NativeRuntimeBuild.DefaultOverrides(runtimeDir));
        var runtimeObjs = await NativeRuntimeBuild.BuildAsync(runtimeOptions);
        var baselib = Path.Combine(Path.GetDirectoryName(unity)!, "Data", "PlaybackEngines", target.BaselibArchive);
        if (!File.Exists(baselib)) throw new FileNotFoundException($"Unity's baselib for {target.Name} is missing; install the matching build support module", baselib);
        runtimeObjs.Add(baselib);
        var runtimeSyms = await DefinedSymbols(runtimeObjs);
        var systemSyms = await SystemSymbols();
        Console.WriteLine($"native symbols: {runtimeSyms.Count:N0} in the runtime, {systemSyms.Count:N0} in system libraries");

        // ---- Slots the native runtime calls, and runtime globals generated code shares ----
        var nativeSlots = reg.NativeCallSlots(elf, relocs).ToList();
        var untranslatedEntries = nativeSlots.Where(s => !translated.Contains(s.Target)).ToList();
        if (untranslatedEntries.Count > 0)
            throw new InvalidDataException($"{untranslatedEntries.Count} native entry points are not translated, e.g. 0x{untranslatedEntries[0].Target:x}");
        var runtimeFns = fdes.Where(f => f.Start >= boundary && elf.SectionAt(f.Start) is { Name: ".text" })
            .Select(f => (f.Start, f.Size, runtimeNames.GetValueOrDefault(f.Start))).ToList();
        var refPath = opts.Get("ref") ?? Path.Combine(opts.Work, "testproj", "reference-full", "GameAssembly.so");
        var shared = SharedDataResolver.Find(elf, relocs, functions.Select(f => (f.Va, f.Size)), runtimeFns,
            File.Exists(refPath) ? ElfFile.Load(refPath) : null);
        Console.WriteLine($"native entry slots: {nativeSlots.Count:N0} ({string.Join(", ", nativeSlots.GroupBy(s => s.Kind).Select(g => $"{g.Key} {g.Count()}"))}), " +
                          $"{nativeSlots.Select(s => s.Target).Distinct().Count():N0} distinct functions");
        Console.WriteLine($"shared runtime data: {shared.GotSlotsRead:N0} GOT slots read by generated code, {shared.Slots.Count} point at runtime globals: " +
                          string.Join(", ", shared.Slots.Select(s => $"0x{s.Slot:x} -> {s.Name ?? "?"} ({s.Votes}/{s.Readers})")));
        if (shared.DirectSharedRefs.Count > 0)
            Console.WriteLine($"warning: generated code references {shared.DirectSharedRefs.Count} runtime globals directly (not through the GOT); " +
                              $"they will not be shared, e.g. 0x{shared.DirectSharedRefs[0]:x}");
        var unnamed = shared.Slots.Where(s => s.Name is null || !runtimeSyms.Contains(s.Name)).ToList();
        if (unnamed.Count > 0)
            throw new InvalidDataException($"cannot name the runtime global behind GOT slot 0x{unnamed[0].Slot:x} " +
                                           (File.Exists(refPath) ? $"(reference says '{unnamed[0].Name}')" : $"(no reference build at {refPath}; run 'bonkport reference')"));

        // ---- Data image ----
        var overrides = nativeSlots.Select(s => s.Slot).Concat(shared.Slots.Select(s => s.Slot)).ToHashSet();
        var imagePath = Path.Combine(playerDir, "bonk-image.bin");
        var image = DataImage.Write(elf, imagePath, overrides);
        Console.WriteLine($"data image: {image.Sections} sections, {image.DataBytes / 1e6:F1} MB data + {image.ZeroBytes / 1e6:F1} MB zero, " +
                          $"{image.Relocations:N0} relocations, {image.SymbolRelocations:N0} symbolic ({image.UnresolvedSymbols.Count} left empty)");

        // ---- Generated glue ----
        var gen = new StringBuilder();
        gen.Append("// Generated by bonkport rehost. Do not commit or distribute.\n#include \"xlat/bonk_xlat.h\"\n#include \"bridge/bonk_abi.h\"\n");
        gen.Append("extern \"C\" void bonk_bridge(BonkCpu*, u64);\nextern \"C\" [[noreturn]] void bonk_missing(BonkCpu*, const char*);\n\n");
        foreach (var f in functions) gen.Append("extern \"C\" void ").Append(f.Name).Append("(BonkCpu*);\n");
        gen.Append("struct BonkFnEntry { u64 va; u64 size; BonkFn fn; };\nextern \"C\" const BonkFnEntry bonk_fn_table[] = {\n");
        foreach (var f in functions) gen.Append($"  {{0x{f.Va:x}ull, {f.Size}, {f.Name}}},\n");
        gen.Append($"}};\nextern \"C\" const u64 bonk_fn_count = {functions.Count};\n\n");

        int nsCount = 0;
        string NativeSymbol(string name)
        {
            var id = $"bonk_ns_{nsCount++}";
            gen.Append($"extern \"C\" char {id} __asm__(\"{name}\");\n");
            return id;
        }

        // ---- Translated → native: typed bridges (bonk_abi.h); the generic System V passthrough only where that fails ----
        bool genericOnly = opts.Flags.Contains("generic-bridges");
        var missing = new List<string>();
        var bridgeList = new List<BridgeGenerator.Bridge>();
        foreach (var p in File.ReadLines(Path.Combine(xlatDir, "bridges.tsv")).Select(l => l.Split('\t')))
        {
            string sym = p[0], kind = p[1], name = p[3];
            if (kind is "plt" or "got" && EhShims.Contains(name)) continue;
            // Runtime functions are named by address from the current runtime map (it may be newer than the translation).
            if (kind == "rt" && runtimeNames.TryGetValue(Convert.ToUInt64(p[2], 16), out var current)) name = current;
            if (runtimeSyms.Contains(name) || systemSyms.Contains(name)) bridgeList.Add(new(sym, kind, name));
            else
            {
                gen.Append($"extern \"C\" void {sym}(BonkCpu* cpu) {{ bonk_missing(cpu, \"{name}\"); }}\n");
                missing.Add(name);
            }
        }
        var libil2cppDir = Path.Combine(il2cppRoot, "libil2cpp");
        var typedBridges = await BridgeGenerator.GenerateAsync(genericOnly ? [] : bridgeList, libil2cppDir);
        var typedNames = genericOnly ? [] : bridgeList.Select(b => b.Name).Except(typedBridges.Skipped).ToHashSet(StringComparer.Ordinal);
        int generic = 0;
        foreach (var b in bridgeList.Where(b => !typedNames.Contains(b.Name)))
        {
            gen.Append($"extern \"C\" void {b.Symbol}(BonkCpu* cpu) {{ bonk_bridge(cpu, (u64)&{NativeSymbol(b.Name)}); }} // untyped\n");
            generic++;
        }
        Console.WriteLine($"bridges: {typedBridges.Count} typed, {generic} untyped (System V passthrough, not portable), {missing.Count} missing from the native runtime");
        foreach (var m in typedBridges.Skipped.Take(8)) Console.WriteLine($"  untyped: {m}");
        foreach (var m in missing.Take(12)) Console.WriteLine($"  missing: {m}");
        await File.WriteAllLinesAsync(Path.Combine(outDir, "missing-runtime-functions.txt"), missing);
        var bridgesSrc = Path.Combine(genDir, "bonk_rehost_bridges.cpp");
        await File.WriteAllTextAsync(bridgesSrc, typedBridges.Source);

        // ---- Native → translated: typed entries for the fixed signatures, a System V stub for reverse P/Invoke ----
        static string? EntryTemplate(string kind) => kind switch
        {
            "invoker" => "bonk::InvokerEntry",
            "module-init" => "bonk::ModuleInitializerEntry",
            "marshal-to-native" or "marshal-from-native" => "bonk::MarshalEntry",
            "marshal-cleanup" => "bonk::MarshalCleanupEntry",
            "create-ccw" => "bonk::CreateCcwEntry",
            _ => null,
        };
        string Wrapper(string kind, ulong target) =>
            EntryTemplate(kind) is { } t && !genericOnly ? $"{t}<{CppEmitter.NameOf(target)}>" : $"bonk_w_{target:x}";
        var asmTargets = nativeSlots.Where(s => EntryTemplate(s.Kind) is null || genericOnly).Select(s => s.Target).Distinct().Order().ToList();
        var asm = new StringBuilder("// Generated by bonkport rehost: System V entry stubs (r11 = translated function).\n    .text\n");
        foreach (var t in asmTargets)
        {
            gen.Append($"extern \"C\" void bonk_w_{t:x}();\n");
            asm.Append($"    .p2align 4\n    .globl bonk_w_{t:x}\n    .hidden bonk_w_{t:x}\nbonk_w_{t:x}:\n    lea {CppEmitter.NameOf(t)}(%rip), %r11\n    jmp bonk_entry\n");
        }
        asm.Append("    .section .note.GNU-stack, \"\", @progbits\n");
        var sharedSyms = shared.Slots.Select(s => (s.Slot, Id: NativeSymbol(s.Name!), s.Name)).ToList();
        gen.Append("\nstruct BonkSlotPatch { u64 va; u64 value; };\nextern \"C\" const BonkSlotPatch bonk_slot_patches[] = {\n");
        foreach (var s in nativeSlots) gen.Append($"  {{0x{s.Slot:x}ull, (u64)&{Wrapper(s.Kind, s.Target)}}}, // {s.Kind}\n");
        foreach (var (slot, id, name) in sharedSyms) gen.Append($"  {{0x{slot:x}ull, (u64)&{id}}}, // {name}\n");
        gen.Append($"}};\nextern \"C\" const u64 bonk_slot_patch_count = {nativeSlots.Count + sharedSyms.Count};\n");
        var wrappers = nativeSlots.Select(s => (Expr: Wrapper(s.Kind, s.Target), s.Target)).Distinct().ToList();
        gen.Append("struct BonkWrapper { u64 native; u64 va; };\nextern \"C\" const BonkWrapper bonk_wrappers[] = {\n");
        foreach (var (expr, t) in wrappers) gen.Append($"  {{(u64)&{expr}, 0x{t:x}ull}},\n");
        gen.Append($"}};\nextern \"C\" const u64 bonk_wrapper_count = {wrappers.Count};\n");
        gen.Append($"extern \"C\" const u64 bonk_registration[3] = {{0x{reg.Address:x}ull, 0x{reg.MetadataRegistration:x}ull, 0x{reg.CodeGenOptions:x}ull}};\n");

        // ---- Internal calls: name -> typed bridge (registered when the runtime resolves the name) ----
        var metadata = Il2CppMetadata.Load(game.MetadataPath);
        var rtTypes = new RuntimeTypes(elf, relocs, reg.MetadataRegistration, metadata);
        var icalls = IcallThunks.Build(InspectCommand.ScanIcallStrings(elf), metadata, rtTypes);
        gen.Append("typedef void (*BonkThunk)(BonkCpu*, u64);\nstruct BonkIcallThunk { const char* name; BonkThunk thunk; };\n");
        gen.Append("extern \"C\" const BonkIcallThunk bonk_icall_thunks[] = {\n");
        foreach (var (name, sig) in icalls.Thunks) gen.Append($"  {{\"{name}\", &bonk::Indirect<{sig}>}},\n");
        gen.Append($"}};\nextern \"C\" const u64 bonk_icall_thunk_count = {icalls.Thunks.Count};\n");
        Console.WriteLine($"internal calls: {icalls.Thunks.Count} typed, {icalls.Problems.Count} without a bridge" +
                          string.Concat(icalls.Problems.GroupBy(p => p.Problem.StartsWith("structure", StringComparison.Ordinal) ? "structure by value" : p.Problem)
                              .Select(g => $"; {g.Count()} {g.Key}")));
        await File.WriteAllLinesAsync(Path.Combine(outDir, "icalls-without-bridge.txt"), icalls.Problems.Select(p => $"{p.Name}\t{p.Problem}"));
        var genSrc = Path.Combine(genDir, "bonk_rehost_gen.cpp");
        var asmSrc = Path.Combine(genDir, "bonk_rehost_entries.S");
        await File.WriteAllTextAsync(genSrc, gen.ToString());
        await File.WriteAllTextAsync(asmSrc, asm.ToString());

        // ---- Compile glue + runtime bridge ----
        var units = new (string Src, string Obj)[]
        {
            (genSrc, Path.Combine(genDir, "bonk_rehost_gen.o")),
            (bridgesSrc, Path.Combine(genDir, "bonk_rehost_bridges.o")),
            (Path.Combine(runtimeDir, "rehost", "bonk_runtime_natives.cpp"), Path.Combine(genDir, "bonk_runtime_natives.o")),
            (asmSrc, Path.Combine(genDir, "bonk_rehost_entries.o")),
            (Path.Combine(runtimeDir, "rehost", "bonk_rehost.cpp"), Path.Combine(genDir, "bonk_rehost.o")),
            (Path.Combine(runtimeDir, "bridge", "bonk_eh.cpp"), Path.Combine(genDir, "bonk_eh.o")),
            (Path.Combine(runtimeDir, "bridge", "bonk_pinvoke.cpp"), Path.Combine(genDir, "bonk_pinvoke.o")),
            (Path.Combine(runtimeDir, "loopback", "bonk_lb_asm.S"), Path.Combine(genDir, "bonk_lb_asm.o")),
        };
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(units, async (u, ct) =>
        {
            List<string> args = u.Src.EndsWith(".S", StringComparison.Ordinal) ? ["-fPIC", "-c", u.Src, "-o", u.Obj]
                : u.Src == bridgesSrc || u.Src.EndsWith("bonk_runtime_natives.cpp", StringComparison.Ordinal)
                    ? [.. NativeRuntimeBuild.ConsumerFlags(runtimeOptions), "-std=c++20", "-I" + runtimeDir, "-c", u.Src, "-o", u.Obj]
                : [.. TranslateCommand.CompileFlags(null), "-fvisibility=hidden", "-I" + runtimeDir, "-c", u.Src, "-o", u.Obj];
            var (rc, err) = await Tool.Run("clang++", args);
            if (rc != 0) errors.Add($"{Path.GetFileName(u.Src)}:\n{string.Join('\n', err.Split('\n').Where(l => l.Contains("error")).Take(40))}");
        });
        if (!errors.IsEmpty) { foreach (var e in errors) Console.Error.WriteLine(e); return 4; }

        // ---- Link ----
        var exports = elf.DynamicSymbols.Where(s => s.IsDefined && s.Bind != ElfSymbol.STB_LOCAL && runtimeSyms.Contains(s.Name))
            .Select(s => s.Name).Distinct().Order(StringComparer.Ordinal).ToList();
        var versionScript = Path.Combine(genDir, "exports.map");
        await File.WriteAllTextAsync(versionScript, "{\n  global:\n" + string.Concat(exports.Select(e => $"    \"{e}\";\n")) + "  local: *;\n};\n");
        var lib = Path.Combine(playerDir, "GameAssembly.so");
        var rsp = Path.Combine(genDir, "link.rsp");
        await File.WriteAllLinesAsync(rsp, units.Select(u => u.Obj).Concat(runtimeObjs).Concat(shardObjs).Select(p => $"\"{p}\""));
        var (lrc, lerr) = await Tool.Run("clang++", ["-shared", "-fuse-ld=lld", "-Wl,--no-undefined", "-Wl,-soname=GameAssembly.so",
            "-Wl,--version-script=" + versionScript, "-Wl,--gc-sections", "-o", lib, "@" + rsp, "-ldl", "-lpthread"]);
        if (lrc != 0) { Console.Error.WriteLine(string.Join('\n', lerr.Split('\n').Take(40))); return 4; }
        Console.WriteLine($"built {lib} ({new FileInfo(lib).Length / 1e6:F0} MB, {exports.Count} exports)");

        // ---- Player folder: the game's player binaries, links to its data, our GameAssembly.so ----
        PreparePlayer(game.Root, playerDir);
        Console.WriteLine($"player: {playerDir} ({sw.Elapsed.TotalSeconds:F0}s)");
        Console.WriteLine("run it with: tools/run-rehost.sh");
        return 0;
    }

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

    /// <summary>Global symbols the given objects define (what the generated glue can link against).</summary>
    private static async Task<HashSet<string>> DefinedSymbols(IReadOnlyList<string> objects)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in objects.Chunk(200))
        {
            var text = await Tool.Output("llvm-nm", ["--defined-only", "--extern-only", "--format=just-symbols", .. chunk]);
            foreach (var line in text.Split('\n'))
                if (line.Length > 0 && !line.EndsWith(':')) set.Add(line.Trim());
        }
        return set;
    }

    private static async Task<HashSet<string>> SystemSymbols()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in new[] { "libstdc++.so.6", "libc.so.6", "libm.so.6", "libgcc_s.so.1" })
        {
            var path = (await Tool.Output("clang++", "-print-file-name=" + name)).Trim();
            if (!File.Exists(path)) continue;
            var text = await Tool.Output("llvm-nm", "-D", "--defined-only", "--format=just-symbols", path);
            foreach (var line in text.Split('\n'))
            {
                var s = line.Trim();
                int at = s.IndexOf('@');
                if (s.Length > 0) set.Add(at > 0 ? s[..at] : s);
            }
        }
        return set;
    }
}
