using System.Diagnostics;
using Bonk.Elf;
using Bonk.Il2Cpp;
using Bonk.Translator;

namespace Bonk.Cli;

/// <summary>
/// Names the stripped libil2cpp runtime functions in the game's GameAssembly.so by matching them against a
/// reference IL2CPP build of our own test project (same Unity version + toolchain) that has debug symbols.
/// </summary>
internal static class MatchRuntimeCommand
{
    public static Task<int> RunAsync(Options opts)
    {
        var sw = Stopwatch.StartNew();
        var game = GameInstall.Open(opts.ResolveGame());
        var refDirs = (opts.Get("ref") ?? string.Join(",",
                Path.Combine(opts.Work, "testproj", "linux-release"), Path.Combine(opts.Work, "testproj", "reference-full")))
            .Split(',', StringSplitOptions.RemoveEmptyEntries).Where(Directory.Exists).ToList();
        if (refDirs.Count == 0) throw new FileNotFoundException("no reference build found (build testproj and run tools/relink-full-reference.sh)");
        var outDir = Path.Combine(opts.Work, "runtime-map");
        Directory.CreateDirectory(outDir);

        var targetElf = ElfFile.Load(game.GameAssemblyPath);
        var target = MatchSide.Build(targetElf, ".text");
        Dictionary<ulong, RuntimeMatch>? matches = null;
        var nameIsGenerated = new Dictionary<string, bool>(StringComparer.Ordinal);
        int unitCount = 0, generatedUnitCount = 0;
        foreach (var refDir in refDirs)
        {
            var refSo = Directory.EnumerateFiles(refDir, "GameAssembly.so", SearchOption.AllDirectories).FirstOrDefault()
                        ?? throw new FileNotFoundException($"no GameAssembly.so under {refDir}");
            var refElf = ElfFile.Load(refSo);
            var debugPath = FindDebugFile(refElf, refDir);
            var symElf = debugPath is null ? refElf : ElfFile.Load(debugPath);
            var refNames = LoadFunctionNames(symElf);
            var reference = MatchSide.Build(refElf, ".text");
            int before = matches?.Count ?? 0;
            matches = RuntimeMatcher.Match(target, reference, refNames, matches);
            if (symElf.Section(".debug_info") is not null)
            {
                var units = DwarfUnits.Read(symElf);
                unitCount = Math.Max(unitCount, units.Count);
                generatedUnitCount = Math.Max(generatedUnitCount, units.Count(IsGeneratedUnit));
                var ranges = units.SelectMany(u => u.Ranges.Select(r => (r.Start, r.End, Generated: IsGeneratedUnit(u))))
                    .OrderBy(r => r.Start).ToArray();
                var starts = ranges.Select(r => r.Start).ToArray();
                foreach (var (addr, name) in refNames)
                {
                    int i = Array.BinarySearch(starts, addr);
                    if (i < 0) i = ~i - 1;
                    // No compile unit = prebuilt static library code (libstdc++, libc pieces): runtime.
                    bool gen = i >= 0 && addr < ranges[i].End && ranges[i].Generated;
                    nameIsGenerated.TryAdd(name, gen);
                }
            }
            Console.WriteLine($"reference {Path.GetFileName(refDir)}: {reference.Functions.Count} .text functions, {refNames.Count} names, " +
                              $"debug={(debugPath is null ? "embedded" : Path.GetFileName(debugPath))} → +{matches.Count - before} matches");
        }
        var byMethod = matches!.Values.GroupBy(m => m.Method).ToDictionary(g => g.Key, g => g.Count());
        Console.WriteLine($"matched:   {matches.Count} of {target.Functions.Count} ({string.Join(", ", byMethod.Select(kv => $"{kv.Key}={kv.Value}"))})");

        // What actually matters: the runtime functions that managed code calls directly.
        var fdes = EhFrameParser.ParseFromHeader(targetElf);
        var il2cpp = targetElf.RequireSection("il2cpp");
        var calls = CodeSurvey.CollectExternalCallTargets(targetElf, il2cpp, fdes);
        var symbols = target.Symbols;
        var plt = calls.Where(kv => symbols.PltStubs.ContainsKey(kv.Key)).ToList();
        var runtime = calls.Where(kv => !symbols.PltStubs.ContainsKey(kv.Key)).ToList();
        long totalCalls = runtime.Sum(kv => kv.Value);
        long matchedCalls = runtime.Where(kv => matches.ContainsKey(kv.Key)).Sum(kv => kv.Value);
        int matchedTargets = runtime.Count(kv => matches.ContainsKey(kv.Key));
        Console.WriteLine($"managed → runtime targets: {matchedTargets}/{runtime.Count} named, covering {matchedCalls * 100.0 / Math.Max(1, totalCalls):F2}% of {totalCalls:N0} call sites");
        Console.WriteLine($"managed → PLT imports:     {plt.Count} (named by relocation)");

        using (var w = new StreamWriter(Path.Combine(outDir, "runtime-names.tsv")))
        {
            w.WriteLine("target_addr\tmethod\treference_addr\tname");
            foreach (var m in matches.Values.OrderBy(m => m.TargetAddress))
                w.WriteLine($"0x{m.TargetAddress:x}\t{m.Method}\t0x{m.ReferenceAddress:x}\t{m.Name}");
        }
        using (var w = new StreamWriter(Path.Combine(outDir, "managed-callees.tsv")))
        {
            w.WriteLine("calls\ttarget_addr\tname\tmethod");
            foreach (var (addr, n) in runtime.OrderByDescending(kv => kv.Value))
            {
                var name = matches.TryGetValue(addr, out var m) ? m.Name : "?";
                w.WriteLine($"{n}\t0x{addr:x}\t{name}\t{(m.Name is null ? "UNMATCHED" : m.Method.ToString())}");
            }
        }

        // ---- Region classification: generated code (translate) vs runtime (bridge to native iOS libil2cpp) ----
        int blockers = -1; // unknown until classified
        if (nameIsGenerated.Count > 0)
        {
            var textSec = targetElf.RequireSection(".text");
            var genAddrs = new List<ulong>();
            var rtAddrs = new List<ulong>();
            foreach (var m in matches.Values)
            {
                if (m.Method == MatchMethod.Symbol || !textSec.Contains(m.TargetAddress)) continue;
                if (!nameIsGenerated.TryGetValue(m.Name, out var gen)) continue;
                if (gen) genAddrs.Add(m.TargetAddress);
                else rtAddrs.Add(m.TargetAddress);
            }
            // Linker COMDAT folding can keep an inline header function's copy from either kind of compile unit, so a
            // few outliers are expected on both sides. Choose the split minimizing misclassified matches.
            var labelled = genAddrs.Select(a => (Addr: a, Gen: true)).Concat(rtAddrs.Select(a => (Addr: a, Gen: false)))
                .OrderBy(x => x.Addr).ToArray();
            int rtBelow = 0, genAboveCount = genAddrs.Count, bestCost = int.MaxValue, bestIdx = 0;
            for (int i = 0; i <= labelled.Length; i++)
            {
                int cost = rtBelow + genAboveCount; // split before labelled[i]
                if (cost < bestCost) { bestCost = cost; bestIdx = i; }
                if (i < labelled.Length) { if (labelled[i].Gen) genAboveCount--; else rtBelow++; }
            }
            ulong boundary = bestIdx < labelled.Length ? labelled[bestIdx].Addr : textSec.End;
            int genAbove = genAddrs.Count(a => a >= boundary);
            int rtBelowFinal = rtAddrs.Count(a => a < boundary);
            Console.WriteLine($"compile units: {unitCount} ({generatedUnitCount} generated)");
            Console.WriteLine($"region split:  generated code [0x{textSec.Address:x}, 0x{boundary:x}), runtime [0x{boundary:x}, 0x{textSec.End:x})");
            Console.WriteLine($"               outliers: {rtBelowFinal} runtime-attributed matches in generated region, {genAbove} generated-attributed in runtime region");
            foreach (var a in rtAddrs.Where(a => a < boundary).Take(5))
                Console.WriteLine($"                 below: 0x{a:x} {Short(matches[a].Name)}");
            foreach (var a in genAddrs.Where(a => a >= boundary).Take(5))
                Console.WriteLine($"                 above: 0x{a:x} {Short(matches[a].Name)}");

            var textFuncs = target.Functions.Values.Where(f => textSec.Contains(f.Start)).OrderBy(f => f.Start).ToList();
            var runtimeUnnamed = textFuncs.Where(f => f.Start >= boundary && !matches.ContainsKey(f.Start)).Select(f => f.Start).ToHashSet();

            // Which unnamed runtime functions are reachable from code we will translate (il2cpp section + generated .text)?
            var translateSet = target.Functions.Values.Where(f => f.Start < boundary).ToList();
            var managedFdes = fdes.Where(f => il2cpp.Contains(f.Start)).ToList();
            var reach = new Dictionary<ulong, long>();
            foreach (var (addr, n) in calls) if (runtimeUnnamed.Contains(addr)) reach[addr] = reach.GetValueOrDefault(addr) + n;
            foreach (var f in translateSet)
                foreach (var c in f.OutgoingCalls)
                    if (runtimeUnnamed.Contains(c)) reach[c] = reach.GetValueOrDefault(c) + 1;

            using (var w = new StreamWriter(Path.Combine(outDir, "text-classification.tsv")))
            {
                w.WriteLine("addr\tregion\tname\tmethod");
                foreach (var f in textFuncs)
                {
                    var region = f.Start < boundary ? "translate" : "bridge";
                    var hasName = matches.TryGetValue(f.Start, out var mm);
                    w.WriteLine($"0x{f.Start:x}\t{region}\t{(hasName ? mm.Name : "?")}\t{(hasName ? mm.Method.ToString() : "-")}");
                }
            }
            Console.WriteLine($"translate:     {textFuncs.Count(f => f.Start < boundary):N0} generated .text functions (+ {managedFdes.Count:N0} in il2cpp section)");
            Console.WriteLine($"bridge:        {textFuncs.Count(f => f.Start >= boundary):N0} runtime functions, {runtimeUnnamed.Count} unnamed");
            Console.WriteLine($"BLOCKERS:      {reach.Count} unnamed runtime functions are called from translated code ({reach.Values.Sum():N0} call sites)");
            foreach (var (addr, n) in reach.OrderByDescending(kv => kv.Value).Take(12))
            {
                var fp = target.Functions[addr];
                Console.WriteLine($"  {n,7:N0}  0x{addr:x}  {fp.Size} bytes, {fp.InstructionCount} insns, calls → {string.Join(", ", fp.OutgoingCalls.Take(3).Select(c => matches.TryGetValue(c, out var cm) ? Short(cm.Name) : $"0x{c:x}"))}");
            }
            blockers = reach.Count;
            File.WriteAllLines(Path.Combine(outDir, "blockers.tsv"),
                reach.OrderByDescending(kv => kv.Value).Select(kv => $"0x{kv.Key:x}\t{kv.Value}"));
        }

        Console.WriteLine("top unmatched managed callees:");
        foreach (var (addr, n) in runtime.Where(kv => !matches.ContainsKey(kv.Key)).OrderByDescending(kv => kv.Value).Take(15))
        {
            var fp = target.Functions.GetValueOrDefault(addr);
            Console.WriteLine($"  {n,9:N0} calls  0x{addr:x}  {(fp is null ? "(no FDE)" : $"{fp.Size} bytes, {fp.InstructionCount} insns")}");
        }
        Console.WriteLine($"wrote {outDir}  ({sw.Elapsed.TotalSeconds:F1}s)");
        // Unnamed callees that translated code never calls through the bridge are harmless; blockers are not.
        return Task.FromResult(blockers == 0 ? 0 : 3);
    }

    /// <summary>IL2CPP output (il2cppOutput/*.cpp) and native source plugins compiled with it count as generated code.</summary>
    private static bool IsGeneratedUnit(CompileUnit u) =>
        u.Name.Contains("il2cppOutput", StringComparison.Ordinal) ||
        (u.CompDir?.Contains("il2cppOutput", StringComparison.Ordinal) ?? false) ||
        u.Name.EndsWith("bonk_native.c", StringComparison.Ordinal);

    private static string Short(string mangled) => mangled.Length > 60 ? mangled[..60] + "…" : mangled;

    /// <summary>Locates the separate debug file named by .gnu_debuglink anywhere under the build output.</summary>
    private static string? FindDebugFile(ElfFile elf, string buildDir)
    {
        var link = elf.Section(".gnu_debuglink");
        if (link is null) return null;
        var data = elf.SectionData(link);
        int end = data.IndexOf((byte)0);
        var name = System.Text.Encoding.UTF8.GetString(end < 0 ? data : data[..end]);
        var parent = Path.GetDirectoryName(Path.GetFullPath(buildDir)) ?? buildDir;
        return Directory.EnumerateFiles(parent, name, SearchOption.AllDirectories).FirstOrDefault();
    }

    private static Dictionary<ulong, string> LoadFunctionNames(ElfFile symbolsFile)
    {
        // Several symbols can share an address: a function whose body is unreachable (IL2CPP_UNREACHABLE after a
        // not-implemented icall) compiles to nothing and lands on the next function. The name that belongs to the code
        // there is the one with a size; after that prefer functions, global symbols, then the longer (mangled) name.
        var best = new Dictionary<ulong, ElfSymbol>();
        static (bool, bool, bool, int) Rank(ElfSymbol s) => (s.Size > 0, s.IsFunction, s.Bind != ElfSymbol.STB_LOCAL, s.Name.Length);
        foreach (var s in symbolsFile.Symbols.Concat(symbolsFile.DynamicSymbols))
        {
            if (!s.IsDefined || s.Value == 0 || s.Name.Length == 0) continue;
            if (!s.IsFunction && s.Type != ElfSymbol.STT_NOTYPE) continue;
            if (!best.TryGetValue(s.Value, out var existing) || Rank(s).CompareTo(Rank(existing)) > 0) best[s.Value] = s;
        }
        return best.ToDictionary(kv => kv.Key, kv => kv.Value.Name);
    }
}
