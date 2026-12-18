using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Bonk.Elf;
using Bonk.Il2Cpp;
using Bonk.Translator;
using Bonk.Translator.X86;

namespace Bonk.Cli;

/// <summary>
/// The shared part of the builds that run the translated code on a natively compiled IL2CPP runtime: the Linux
/// re-host (x86-64) and the iOS app (arm64). Loads the game's inputs once, then builds the native runtime for a
/// target, writes the data image, and generates and compiles the glue between translated and native code.
/// </summary>
internal sealed class PortBuild
{
    /// <summary>C++ ABI imports implemented by runtime/bridge/bonk_eh.cpp instead of being bridged.</summary>
    private static readonly HashSet<string> EhShims =
    [
        "__cxa_begin_catch", "__cxa_end_catch", "_Unwind_Resume", "__cxa_rethrow", "__cxa_allocate_exception",
        "__cxa_free_exception", "__cxa_throw",
    ];

    public required GameInstall Game { get; init; }
    public required ElfFile Elf { get; init; }
    public required RelocationIndex Relocs { get; init; }
    public required Dictionary<ulong, string> RuntimeNames { get; init; }
    public required ulong Boundary { get; init; }
    public required List<FunctionFde> Fdes { get; init; }
    public required CodeRegistration Registration { get; init; }
    public required List<(ulong Va, ulong Size, string Name)> Functions { get; init; }
    public required string XlatDir { get; init; }
    public required string UnityEditor { get; init; }
    public required string Il2CppRoot { get; init; }
    public required bool WriteBarriers { get; init; }
    public required string RuntimeDir { get; init; }
    public required string Work { get; init; }
    public required int Jobs { get; init; }

    public string PlaybackEngines => Path.Combine(Path.GetDirectoryName(UnityEditor)!, "Data", "PlaybackEngines");
    public string LibIl2CppDir => Path.Combine(Il2CppRoot, "libil2cpp");
    public IEnumerable<string> ShardSources => Directory.EnumerateFiles(XlatDir, "shard_*.cpp").Order(StringComparer.Ordinal);

    public static PortBuild Load(Options opts)
    {
        var game = GameInstall.Open(opts.ResolveGame());
        var xlatDir = Path.Combine(opts.Work, "translated");
        var functionsTsv = Path.Combine(xlatDir, "functions.tsv");
        if (!File.Exists(functionsTsv)) throw new FileNotFoundException("run 'bonkport translate' first", functionsTsv);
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
        var unity = opts.Get("unity") ?? ReferenceCommand.FindUnityEditor(game.UnityVersion)
            ?? throw new FileNotFoundException($"Unity {game.UnityVersion} not found; install it with Unity Hub or pass --unity <path to Editor/Unity>");
        return new PortBuild
        {
            Game = game, Elf = elf, Relocs = relocs, RuntimeNames = runtimeNames, Boundary = boundary, Fdes = fdes, Registration = reg,
            Functions = functions, XlatDir = xlatDir, UnityEditor = unity,
            Il2CppRoot = Path.Combine(Path.GetDirectoryName(unity)!, "Data", "il2cpp"),
            WriteBarriers = runtimeNames.Values.Any(n => n.StartsWith("_Z25Il2CppCodeGenWriteBarrier", StringComparison.Ordinal)),
            RuntimeDir = TranslateCommand.RepoRuntimeDir(), Work = opts.Work,
            Jobs = int.Parse(opts.Get("jobs") ?? Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
        };
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Native runtime
    // ---------------------------------------------------------------------------------------------------------------
    public sealed record Runtime(NativeRuntimeBuild.Options Options, List<string> Objects, HashSet<string> Symbols);

    /// <summary>libil2cpp & co. from the Unity installation's sources, plus Unity's prebuilt baselib for the platform.</summary>
    public async Task<Runtime> BuildRuntimeAsync(NativeTarget target, string objDir)
    {
        var options = new NativeRuntimeBuild.Options(Il2CppRoot, target, objDir, Jobs, WriteBarriers, NativeRuntimeBuild.DefaultOverrides(RuntimeDir));
        var objects = await NativeRuntimeBuild.BuildAsync(options);
        var baselib = Path.Combine(PlaybackEngines, target.BaselibArchive);
        if (!File.Exists(baselib)) throw new FileNotFoundException($"Unity's baselib for {target.Name} is missing; install the matching build support module", baselib);
        objects.Add(baselib);
        return new Runtime(options, objects, await DefinedSymbols(objects, target.IsApple));
    }

    /// <summary>Global symbols the given objects define, without Mach-O's leading underscore.</summary>
    public static async Task<HashSet<string>> DefinedSymbols(IReadOnlyList<string> objects, bool machO)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in objects.Chunk(200))
        {
            var text = await Tool.Output("llvm-nm", ["--defined-only", "--extern-only", "--format=just-symbols", .. chunk]);
            foreach (var line in text.Split('\n'))
            {
                var s = line.Trim();
                if (s.Length == 0 || s.EndsWith(':')) continue;
                set.Add(machO && s.StartsWith('_') ? s[1..] : s);
            }
        }
        return set;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Compile flags
    // ---------------------------------------------------------------------------------------------------------------
    /// <summary>Flags for translated code and our runtime (no libil2cpp headers).</summary>
    public IEnumerable<string> GuestFlags(NativeTarget target) =>
        [.. TranslateCommand.CompileFlags(target.Triple), .. Sysroot(target), "-I" + RuntimeDir];

    public static IEnumerable<string> Sysroot(NativeTarget target)
    {
        int i = Array.IndexOf(target.PlatformFlags, "-isysroot");
        return i >= 0 ? target.PlatformFlags[i..(i + 2)] : [];
    }

    /// <summary>Compiles the translated shards for a target into objDir (skips shards whose object is newer).</summary>
    public async Task<List<string>> CompileShardsAsync(NativeTarget target, string objDir)
    {
        Directory.CreateDirectory(objDir);
        var shards = ShardSources.ToList();
        var objects = shards.Select(s => Path.Combine(objDir, Path.ChangeExtension(Path.GetFileName(s), ".o"))).ToList();
        var todo = shards.Zip(objects).Where(p => !File.Exists(p.Second) || File.GetLastWriteTimeUtc(p.Second) < File.GetLastWriteTimeUtc(p.First)).ToList();
        var errors = new ConcurrentBag<string>();
        int done = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = Jobs }, async (p, ct) =>
        {
            var (rc, err) = await Tool.Run("clang++", [.. GuestFlags(target), "-c", p.First, "-o", p.Second]);
            if (rc != 0) errors.Add($"{Path.GetFileName(p.First)}: {string.Join('\n', err.Split('\n').Take(10))}");
            int n = Interlocked.Increment(ref done);
            if (n % 25 == 0) Console.WriteLine($"  translated code ({target.Name}): {n}/{todo.Count} ({sw.Elapsed.TotalSeconds:F0}s)");
        });
        if (!errors.IsEmpty) { foreach (var e in errors.Take(3)) Console.Error.WriteLine(e); throw new InvalidOperationException($"{errors.Count} shards failed to compile"); }
        Console.WriteLine($"translated code ({target.Name}): {shards.Count} shards, {todo.Count} compiled ({sw.Elapsed.TotalSeconds:F0}s)");
        return objects;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Data image + glue
    // ---------------------------------------------------------------------------------------------------------------
    public sealed record Glue(List<(string Src, string Obj, bool UsesRuntimeHeaders)> Units);

    /// <summary>
    /// Writes the data image to imagePath and generates the glue sources into genDir: the function table, native entry
    /// slots, bridges to native functions, internal-call bridges and the registration addresses.
    /// </summary>
    /// <param name="platformManagedDir">The target platform's managed engine assemblies (for engine callbacks the game's
    /// own assemblies lack), or null when the game's player is the target platform's.</param>
    public async Task<Glue> GenerateGlueAsync(NativeTarget target, Runtime runtime, string genDir, string imagePath, string? refPath, bool genericOnly,
        string? platformManagedDir = null)
    {
        Directory.CreateDirectory(genDir);
        bool sysv = target.Name == NativeTarget.LinuxX64.Name; // System V passthrough available (x86-64 hosts the original ABI)
        string Sym(string name) => target.IsApple ? "_" + name : name; // assembler symbol names
        var elf = Elf;
        var reg = Registration;
        var translated = Functions.Select(f => f.Va).ToHashSet();
        var systemSyms = sysv ? await SystemSymbols() : null;
        bool Available(string name) => runtime.Symbols.Contains(name) || (systemSyms?.Contains(name) ?? true);

        // ---- Slots the native runtime calls, and runtime globals generated code shares ----
        var nativeSlots = reg.NativeCallSlots(elf, Relocs).ToList();
        var untranslatedEntries = nativeSlots.Where(s => !translated.Contains(s.Target)).ToList();
        if (untranslatedEntries.Count > 0)
            throw new InvalidDataException($"{untranslatedEntries.Count} native entry points are not translated, e.g. 0x{untranslatedEntries[0].Target:x}");
        var runtimeFns = Fdes.Where(f => f.Start >= Boundary && elf.SectionAt(f.Start) is { Name: ".text" })
            .Select(f => (f.Start, f.Size, RuntimeNames.GetValueOrDefault(f.Start))).ToList();
        refPath ??= Path.Combine(Work, "testproj", "reference-full", "GameAssembly.so");
        var shared = SharedDataResolver.Find(elf, Relocs, Functions.Select(f => (f.Va, f.Size)), runtimeFns,
            File.Exists(refPath) ? ElfFile.Load(refPath) : null);
        Console.WriteLine($"native entry slots: {nativeSlots.Count:N0} ({string.Join(", ", nativeSlots.GroupBy(s => s.Kind).Select(g => $"{g.Key} {g.Count()}"))})");
        Console.WriteLine($"shared runtime data: {shared.GotSlotsRead:N0} GOT slots read by generated code, {shared.Slots.Count} point at runtime globals: " +
                          string.Join(", ", shared.Slots.Select(s => $"0x{s.Slot:x} -> {s.Name ?? "?"} ({s.Votes}/{s.Readers})")));
        if (shared.DirectSharedRefs.Count > 0)
            Console.WriteLine($"warning: generated code references {shared.DirectSharedRefs.Count} runtime globals directly (not through the GOT); " +
                              $"they will not be shared, e.g. 0x{shared.DirectSharedRefs[0]:x}");
        var unnamed = shared.Slots.Where(s => s.Name is null || !runtime.Symbols.Contains(s.Name)).ToList();
        if (unnamed.Count > 0)
            throw new InvalidDataException($"cannot name the runtime global behind GOT slot 0x{unnamed[0].Slot:x} " +
                                           (File.Exists(refPath) ? $"(reference says '{unnamed[0].Name}')" : $"(no reference build at {refPath}; run 'bonkport reference')"));

        // ---- Data image ----
        Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
        var image = DataImage.Write(elf, imagePath, nativeSlots.Select(s => s.Slot).Concat(shared.Slots.Select(s => s.Slot)).ToHashSet());
        Console.WriteLine($"data image: {image.Sections} sections, {image.DataBytes / 1e6:F1} MB data + {image.ZeroBytes / 1e6:F1} MB zero, " +
                          $"{image.Relocations:N0} relocations, {image.SymbolRelocations:N0} symbolic ({image.UnresolvedSymbols.Count} left empty)");

        // ---- Function table ----
        var gen = new StringBuilder();
        gen.Append("// Generated by bonkport. Do not commit or distribute.\n#include \"xlat/bonk_xlat.h\"\n#include \"bridge/bonk_abi.h\"\n");
        gen.Append("extern \"C\" void bonk_bridge(BonkCpu*, u64);\nextern \"C\" [[noreturn]] void bonk_missing(BonkCpu*, const char*);\n\n");
        foreach (var f in Functions) gen.Append("extern \"C\" void ").Append(f.Name).Append("(BonkCpu*);\n");
        gen.Append("struct BonkFnEntry { u64 va; u64 size; BonkFn fn; };\nextern \"C\" const BonkFnEntry bonk_fn_table[] = {\n");
        foreach (var f in Functions) gen.Append($"  {{0x{f.Va:x}ull, {f.Size}, {f.Name}}},\n");
        gen.Append($"}};\nextern \"C\" const u64 bonk_fn_count = {Functions.Count};\n\n");

        int nsCount = 0;
        string NativeSymbol(string name)
        {
            var id = $"bonk_ns_{nsCount++}";
            gen.Append($"extern \"C\" char {id} __asm__(\"{Sym(name)}\");\n");
            return id;
        }

        // ---- Translated → native: typed bridges (bonk_abi.h); the System V passthrough only on x86-64 ----
        var missing = new List<string>();
        var bridgeList = new List<BridgeGenerator.Bridge>();
        foreach (var p in File.ReadLines(Path.Combine(XlatDir, "bridges.tsv")).Select(l => l.Split('\t')))
        {
            string sym = p[0], kind = p[1], name = p[3];
            if (kind is "plt" or "got" && EhShims.Contains(name)) continue;
            // Runtime functions are named by address from the current runtime map (it may be newer than the translation).
            if (kind == "rt" && RuntimeNames.TryGetValue(Convert.ToUInt64(p[2], 16), out var current)) name = current;
            if (Available(name)) bridgeList.Add(new(sym, kind, name));
            else
            {
                gen.Append($"extern \"C\" void {sym}(BonkCpu* cpu) {{ bonk_missing(cpu, \"{name}\"); }}\n");
                missing.Add(name);
            }
        }
        genericOnly &= sysv;
        var typedBridges = await BridgeGenerator.GenerateAsync(genericOnly ? [] : bridgeList, LibIl2CppDir);
        var typedNames = genericOnly ? [] : bridgeList.Select(b => b.Name).Except(typedBridges.Skipped).ToHashSet(StringComparer.Ordinal);
        int untyped = 0;
        foreach (var b in bridgeList.Where(b => !typedNames.Contains(b.Name)))
        {
            gen.Append(sysv
                ? $"extern \"C\" void {b.Symbol}(BonkCpu* cpu) {{ bonk_bridge(cpu, (u64)&{NativeSymbol(b.Name)}); }} // untyped\n"
                : $"extern \"C\" void {b.Symbol}(BonkCpu* cpu) {{ bonk_missing(cpu, \"{b.Name} (no typed bridge)\"); }}\n");
            untyped++;
        }
        Console.WriteLine($"bridges: {typedBridges.Count} typed, {untyped} untyped, {missing.Count} missing from the native runtime");
        foreach (var m in typedBridges.Skipped.Take(8)) Console.WriteLine($"  untyped: {m}");
        foreach (var m in missing.Take(12)) Console.WriteLine($"  missing: {m}");
        await File.WriteAllLinesAsync(Path.Combine(genDir, "missing-runtime-functions.txt"), missing);
        var bridgesSrc = Path.Combine(genDir, "bonk_bridges.cpp");
        await File.WriteAllTextAsync(bridgesSrc, typedBridges.Source);

        // ---- Native → translated: typed entries (metadata signatures for reverse P/Invoke wrappers) ----
        var metadata = Il2CppMetadata.Load(Game.MetadataPath);
        var rtTypes = new RuntimeTypes(elf, Relocs, reg.MetadataRegistration, metadata);
        var rpwSignatures = ReversePInvokeSignatures(metadata, rtTypes);
        string? Entry(string kind, ulong slot, ulong targetVa)
        {
            var f = CppEmitter.NameOf(targetVa);
            if (genericOnly) return null;
            return kind switch
            {
                "invoker" => $"bonk::InvokerEntry<{f}>",
                "module-init" => $"bonk::ModuleInitializerEntry<{f}>",
                "marshal-to-native" or "marshal-from-native" => $"bonk::MarshalEntry<{f}>",
                "marshal-cleanup" => $"bonk::MarshalCleanupEntry<{f}>",
                "create-ccw" => $"bonk::CreateCcwEntry<{f}>",
                "reverse-pinvoke" when rpwSignatures.TryGetValue(slot, out var sig) => $"bonk::EntryOf<{f}, {sig}>::Call",
                _ => null,
            };
        }
        var asmTargets = nativeSlots.Where(s => Entry(s.Kind, s.Slot, s.Target) is null).Select(s => s.Target).Distinct().Order().ToList();
        string Wrapper(string kind, ulong slot, ulong targetVa) => Entry(kind, slot, targetVa) ?? $"bonk_w_{targetVa:x}";
        var asm = new StringBuilder();
        if (sysv)
        {
            asm.Append("// Generated by bonkport: System V entry stubs (r11 = translated function).\n    .text\n");
            foreach (var t in asmTargets)
            {
                gen.Append($"extern \"C\" void bonk_w_{t:x}();\n");
                asm.Append($"    .p2align 4\n    .globl bonk_w_{t:x}\n    .hidden bonk_w_{t:x}\nbonk_w_{t:x}:\n    lea {CppEmitter.NameOf(t)}(%rip), %r11\n    jmp bonk_entry\n");
            }
            asm.Append("    .section .note.GNU-stack, \"\", @progbits\n");
        }
        else
            foreach (var t in asmTargets) // no signature: an entry that stops with a diagnostic if native code ever calls it
                gen.Append($"extern \"C\" void bonk_w_{t:x}() {{ bonk_missing(nullptr, \"native call into 0x{t:x} without a known signature\"); }}\n");
        if (asmTargets.Count > 0) Console.WriteLine($"entries without a typed signature: {asmTargets.Count}");

        var sharedSyms = shared.Slots.Select(s => (s.Slot, Id: NativeSymbol(s.Name!), s.Name)).ToList();
        gen.Append("\nstruct BonkSlotPatch { u64 va; u64 value; };\nextern \"C\" const BonkSlotPatch bonk_slot_patches[] = {\n");
        foreach (var s in nativeSlots) gen.Append($"  {{0x{s.Slot:x}ull, (u64)&{Wrapper(s.Kind, s.Slot, s.Target)}}}, // {s.Kind}\n");
        foreach (var (slot, id, name) in sharedSyms) gen.Append($"  {{0x{slot:x}ull, (u64)&{id}}}, // {name}\n");
        gen.Append($"}};\nextern \"C\" const u64 bonk_slot_patch_count = {nativeSlots.Count + sharedSyms.Count};\n");
        var wrappers = nativeSlots.Select(s => (Expr: Wrapper(s.Kind, s.Slot, s.Target), s.Target)).Distinct().ToList();
        gen.Append("struct BonkWrapper { u64 native; u64 va; };\nextern \"C\" const BonkWrapper bonk_wrappers[] = {\n");
        foreach (var (expr, t) in wrappers) gen.Append($"  {{(u64)&{expr}, 0x{t:x}ull}},\n");
        gen.Append($"}};\nextern \"C\" const u64 bonk_wrapper_count = {wrappers.Count};\n");
        gen.Append($"extern \"C\" const u64 bonk_registration[3] = {{0x{reg.Address:x}ull, 0x{reg.MetadataRegistration:x}ull, 0x{reg.CodeGenOptions:x}ull}};\n");

        // ---- Internal calls: name -> typed bridge (registered when the runtime resolves the name) ----
        var icalls = IcallThunks.Build(InspectCommand.ScanIcallStrings(elf), metadata, rtTypes);
        gen.Append("typedef void (*BonkThunk)(BonkCpu*, u64);\nstruct BonkIcallThunk { const char* name; BonkThunk thunk; };\n");
        gen.Append("extern \"C\" const BonkIcallThunk bonk_icall_thunks[] = {\n");
        foreach (var (name, sig) in icalls.Thunks) gen.Append($"  {{\"{name}\", &bonk::Indirect<{sig}>}},\n");
        gen.Append($"}};\nextern \"C\" const u64 bonk_icall_thunk_count = {icalls.Thunks.Count};\n");
        Console.WriteLine($"internal calls: {icalls.Thunks.Count} typed, {icalls.Problems.Count} without a bridge" +
                          string.Concat(icalls.Problems.GroupBy(p => p.Problem.StartsWith("structure", StringComparison.Ordinal) ? "structure by value" : p.Problem)
                              .Select(g => $"; {g.Count()} {g.Key}")));
        await File.WriteAllLinesAsync(Path.Combine(genDir, "icalls-without-bridge.txt"), icalls.Problems.Select(p => $"{p.Name}\t{p.Problem}"));

        // ---- Engine callbacks the target's player expects but the game's assemblies lack ----
        var (callbacks, callbacksSkipped) = platformManagedDir is null ? ([], []) : PlatformCallbacks.Find(platformManagedDir, metadata);
        await File.WriteAllLinesAsync(Path.Combine(genDir, "engine-callbacks.txt"),
            callbacks.Select(c => $"stand-in\t{c.Type}::{c.Method}").Concat(callbacksSkipped.Select(s => $"none\t{s}")));
        gen.Append("struct BonkEngineCallback { const char* type; const char* method; int parameterCount; char ret; };\n");
        gen.Append("extern \"C\" const BonkEngineCallback bonk_engine_callbacks[] = {\n");
        foreach (var c in callbacks) gen.Append($"  {{\"{c.Type}\", \"{c.Method}\", {c.ParameterCount}, '{c.Return}'}},\n");
        gen.Append($"  {{nullptr, nullptr, 0, 0}},\n}};\nextern \"C\" const u64 bonk_engine_callback_count = {callbacks.Count};\n");
        if (platformManagedDir is not null)
            Console.WriteLine($"engine callbacks missing from the game's assemblies: {callbacks.Count} with stand-ins, {callbacksSkipped.Count} on stripped classes" +
                              (callbacks.Count > 0 ? $" ({string.Join(", ", callbacks.Take(6).Select(c => c.Type.Split('.')[^1] + "::" + c.Method))}{(callbacks.Count > 6 ? ", ..." : "")})" : ""));

        var genSrc = Path.Combine(genDir, "bonk_gen.cpp");
        await File.WriteAllTextAsync(genSrc, gen.ToString());
        var units = new List<(string, string, bool)>
        {
            (genSrc, Path.Combine(genDir, "bonk_gen.o"), false),
            (bridgesSrc, Path.Combine(genDir, "bonk_bridges.o"), true),
            (Path.Combine(RuntimeDir, "port", "bonk_runtime_natives.cpp"), Path.Combine(genDir, "bonk_runtime_natives.o"), true),
            (Path.Combine(RuntimeDir, "port", "bonk_port.cpp"), Path.Combine(genDir, "bonk_port.o"), false),
            (Path.Combine(RuntimeDir, "bridge", "bonk_eh.cpp"), Path.Combine(genDir, "bonk_eh.o"), false),
            (Path.Combine(RuntimeDir, "bridge", "bonk_pinvoke.cpp"), Path.Combine(genDir, "bonk_pinvoke.o"), false),
            (Path.Combine(RuntimeDir, "touch", "bonk_input.cpp"), Path.Combine(genDir, "bonk_input.o"), false),
        };
        if (sysv)
        {
            var asmSrc = Path.Combine(genDir, "bonk_entries.S");
            await File.WriteAllTextAsync(asmSrc, asm.ToString());
            units.Add((asmSrc, Path.Combine(genDir, "bonk_entries.o"), false));
            units.Add((Path.Combine(RuntimeDir, "loopback", "bonk_lb_asm.S"), Path.Combine(genDir, "bonk_lb_asm.o"), false));
        }
        return new Glue(units);
    }

    public async Task CompileGlueAsync(NativeTarget target, Runtime runtime, Glue glue)
    {
        var errors = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(glue.Units, async (u, ct) =>
        {
            List<string> args = u.Src.EndsWith(".S", StringComparison.Ordinal) ? ["-fPIC", "-c", u.Src, "-o", u.Obj]
                : u.UsesRuntimeHeaders ? [.. NativeRuntimeBuild.ConsumerFlags(runtime.Options), "-std=c++20", "-I" + RuntimeDir, "-c", u.Src, "-o", u.Obj]
                : [.. GuestFlags(target), "-fvisibility=hidden", "-c", u.Src, "-o", u.Obj];
            var (rc, err) = await Tool.Run("clang++", args);
            if (rc != 0) errors.Add($"{Path.GetFileName(u.Src)}:\n{string.Join('\n', err.Split('\n').Where(l => l.Contains("error")).Take(40))}");
        });
        if (!errors.IsEmpty)
        {
            foreach (var e in errors) Console.Error.WriteLine(e);
            throw new InvalidOperationException("glue failed to compile");
        }
    }

    /// <summary>
    /// The C function type of each reverse P/Invoke wrapper (slot → type), from the managed callback method it wraps.
    /// </summary>
    private Dictionary<ulong, string> ReversePInvokeSignatures(Il2CppMetadata metadata, RuntimeTypes types)
    {
        var result = new Dictionary<ulong, string>();
        var imageByName = metadata.Images.ToDictionary(i => metadata.GetString(i.NameIndex), StringComparer.Ordinal);
        foreach (var module in Registration.Modules)
        {
            if (module.ReversePInvokeWrapperIndices.Length == 0 || !imageByName.TryGetValue(module.Name, out var image)) continue;
            var byToken = new Dictionary<uint, int>();
            for (int t = image.TypeStart; t < image.TypeStart + image.TypeCount; t++)
            {
                var td = metadata.Types[t];
                for (int m = td.MethodStart; m < td.MethodStart + td.MethodCount; m++) byToken.TryAdd(metadata.Methods[m].Token, m);
            }
            foreach (var (token, index) in module.ReversePInvokeWrapperIndices)
                if (byToken.TryGetValue(token, out var method) && types.CFunctionType(method, out _) is { } sig)
                    result[Registration.ReversePInvokeWrappersAddress + (ulong)index * 8] = sig;
        }
        return result;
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
