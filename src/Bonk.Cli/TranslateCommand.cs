using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Bonk.Elf;
using Bonk.Il2Cpp;
using Bonk.Translator.X86;

namespace Bonk.Cli;

/// <summary>
/// Translates the game's generated code (il2cpp section + generated part of .text) from x86-64 to C++.
/// Output goes to work/translated (never commit it: it is derived from the game).
/// </summary>
internal static class TranslateCommand
{
    public static async Task<int> RunAsync(Options opts)
    {
        var sw = Stopwatch.StartNew();
        var game = GameInstall.Open(opts.ResolveGame());
        var mapDir = Path.Combine(opts.Work, "runtime-map");
        var classification = Path.Combine(mapDir, "text-classification.tsv");
        if (!File.Exists(classification)) throw new FileNotFoundException("run 'bonkport match-runtime' first", classification);

        var elf = ElfFile.Load(game.GameAssemblyPath);
        var symbols = new SymbolMap(elf);
        var relocs = new RelocationIndex(elf);
        var fdes = EhFrameParser.ParseFromHeader(elf).GroupBy(f => f.Start).Select(g => g.MaxBy(f => f.Size)!)
            .OrderBy(f => f.Start).ToList();
        var il2cpp = elf.RequireSection("il2cpp");
        var text = elf.RequireSection(".text");

        ulong boundary = 0;
        foreach (var line in File.ReadLines(classification).Skip(1))
        {
            var p = line.Split('\t');
            if (p[1] == "bridge") { boundary = Convert.ToUInt64(p[0], 16); break; }
        }
        if (boundary == 0) throw new InvalidDataException("text-classification.tsv has no runtime region");

        var runtimeNames = new Dictionary<ulong, string>();
        foreach (var line in File.ReadLines(Path.Combine(mapDir, "runtime-names.tsv")).Skip(1))
        {
            var p = line.Split('\t');
            runtimeNames[Convert.ToUInt64(p[0], 16)] = p[3];
        }

        var all = fdes.Where(f => il2cpp.Contains(f.Start) || (text.Contains(f.Start) && f.Start < boundary)).ToList();
        var translateSet = all.Select(f => f.Start).ToHashSet();
        var work = all;
        if (opts.Get("sample") is { } sampleStr)
        {
            int n = int.Parse(sampleStr, CultureInfo.InvariantCulture);
            var rng = new Random(int.Parse(opts.Get("seed") ?? "1", CultureInfo.InvariantCulture));
            work = all.OrderBy(_ => rng.Next()).Take(n).OrderBy(f => f.Start).ToList();
        }
        if (opts.Get("only") is { } only)
        {
            var wanted = only.Split(',').Select(s => Convert.ToUInt64(s, 16)).ToHashSet();
            work = all.Where(f => wanted.Contains(f.Start)).ToList();
        }

        var env = new GameEnv(translateSet, symbols, runtimeNames);
        var memory = new ElfGuestMemory(elf);
        var options = new TranslateOptions { Comments = !opts.Flags.Contains("no-comments") };
        // Partial runs (--sample/--only) get their own folder so they never replace a full translation.
        bool partial = opts.Get("sample") is not null || opts.Get("only") is not null;
        var outDir = Path.Combine(opts.Work, partial ? "translated-sample" : "translated");
        Directory.CreateDirectory(outDir);
        foreach (var old in Directory.EnumerateFiles(outDir, "shard_*.cpp")) File.Delete(old);

        Console.WriteLine($"translate set: {all.Count:N0} functions (il2cpp + .text below 0x{boundary:x}); translating {work.Count:N0}");
        var results = new TranslatedFunction?[work.Count];
        var failures = new ConcurrentBag<(ulong Addr, string Message)>();
        Parallel.For(0, work.Count, i =>
        {
            var f = work[i];
            try
            {
                Lsda? lsda = f.Lsda is { } la ? Lsda.Parse(elf, relocs, la, f.Start) : null;
                var fn = GuestFunction.Build(f.Start, elf.SpanAt(f.Start, (int)f.Size), lsda, memory);
                results[i] = CppEmitter.Translate(fn, env, options);
            }
            catch (UnsupportedInstructionException e) { failures.Add((f.Start, e.Message)); }
        });
        Console.WriteLine($"translated:    {results.Count(r => r is not null):N0} ok, {failures.Count:N0} failed ({sw.Elapsed.TotalSeconds:F1}s)");
        foreach (var g in failures.GroupBy(x => Normalize(x.Message)).OrderByDescending(g => g.Count()).Take(25))
            Console.WriteLine($"  {g.Count(),7:N0}  {g.Key}   e.g. 0x{g.First().Addr:x}");
        File.WriteAllLines(Path.Combine(outDir, "failures.tsv"), failures.OrderBy(x => x.Addr).Select(x => $"0x{x.Addr:x}\t{x.Message}"));

        // ---- Shards ----
        WriteEnvHeader(outDir);
        int shardSize = int.Parse(opts.Get("shard-size") ?? "500", CultureInfo.InvariantCulture);
        var ok = results.Where(r => r is not null).Select(r => r!).ToList();
        var shards = new List<string>();
        long bytes = 0;
        for (int s = 0; s * shardSize < ok.Count; s++)
        {
            var part = ok.Skip(s * shardSize).Take(shardSize).ToList();
            var sb = new StringBuilder();
            sb.Append("// Generated by bonkport from the user's own game files. Do not commit or distribute.\n");
            sb.Append("#include \"bonk_env.h\"\n\n");
            var defined = part.Select(p => p.Name).ToHashSet();
            foreach (var callee in part.SelectMany(p => p.Callees).Distinct().Where(c => !defined.Contains(c)).Order(StringComparer.Ordinal))
                sb.Append("extern \"C\" void ").Append(callee).Append("(BonkCpu*);\n");
            foreach (var p in part) sb.Append("extern \"C\" void ").Append(p.Name).Append("(BonkCpu*);\n");
            sb.Append('\n');
            foreach (var p in part) sb.Append(p.Code).Append('\n');
            var path = Path.Combine(outDir, $"shard_{s:D5}.cpp");
            await File.WriteAllTextAsync(path, sb.ToString());
            bytes += sb.Length;
            shards.Add(path);
        }
        Console.WriteLine($"wrote {shards.Count} shards, {bytes / 1e6:F1} MB of C++ → {outDir}");

        // Tables for the runtimes that host translated code (loopback, iOS): every translated function, and every
        // external target the code calls with what it resolves to.
        var okStarts = ok.Select(r => r.Name).ToHashSet();
        File.WriteAllLines(Path.Combine(outDir, "functions.tsv"),
            work.Where(f => okStarts.Contains(CppEmitter.NameOf(f.Start))).Select(f => $"0x{f.Start:x}\t{f.Size}\t{CppEmitter.NameOf(f.Start)}"));
        var pltByName = symbols.PltStubs.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.Min(kv => kv.Key));
        var gotByName = symbols.GotSlots.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.Min(kv => kv.Key));
        var bridgeLines = new List<string>();
        foreach (var callee in ok.SelectMany(r => r.Callees).Distinct().Order(StringComparer.Ordinal))
        {
            if (callee.StartsWith("bonk_rt_", StringComparison.Ordinal))
            {
                ulong va = Convert.ToUInt64(callee["bonk_rt_".Length..], 16);
                bridgeLines.Add($"{callee}\trt\t0x{va:x}\t{runtimeNames[va]}");
            }
            else if (callee.StartsWith("bonk_plt_", StringComparison.Ordinal))
            {
                var name = env.ImportName(callee);
                if (pltByName.TryGetValue(name, out var plt)) bridgeLines.Add($"{callee}\tplt\t0x{plt:x}\t{name}");
                else bridgeLines.Add($"{callee}\tgot\t0x{gotByName[name]:x}\t{name}");
            }
        }
        File.WriteAllLines(Path.Combine(outDir, "bridges.tsv"), bridgeLines);

        if (opts.Flags.Contains("compile"))
            return await CompileAsync(opts, outDir, shards) ? (failures.IsEmpty ? 0 : 3) : 4;
        return failures.IsEmpty ? 0 : 3;
    }

    private static string Normalize(string message)
    {
        // "0x1234: why: mnemonic operands" → "why: mnemonic"
        int colon = message.IndexOf(": ", StringComparison.Ordinal);
        var rest = colon >= 0 ? message[(colon + 2)..] : message;
        int c2 = rest.IndexOf(": ", StringComparison.Ordinal);
        if (c2 < 0) return rest;
        var insn = rest[(c2 + 2)..];
        int sp = insn.IndexOf(' ');
        return rest[..c2] + ": " + (sp < 0 ? insn : insn[..sp]);
    }

    internal static string RepoRuntimeDir() => Path.Combine(ReferenceCommand.FindRepoRoot(), "runtime");

    private static void WriteEnvHeader(string outDir)
    {
        File.WriteAllText(Path.Combine(outDir, "bonk_env.h"), """
            // Environment for translated game code (generated by bonkport).
            #pragma once
            #include "xlat/bonk_xlat.h"

            // libil2cpp's exception carrier. Only the name matters: catch clauses match on the std::type_info name.
            class Il2CppExceptionWrapper { public: void* ex; };

            """);
    }

    private static async Task<bool> CompileAsync(Options opts, string outDir, List<string> shards)
    {
        var sw = Stopwatch.StartNew();
        var cxx = opts.Get("cxx") ?? "clang++";
        var target = opts.Get("target");
        var objDir = Path.Combine(outDir, "obj");
        Directory.CreateDirectory(objDir);
        int jobs = int.Parse(opts.Get("jobs") ?? Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        var errors = new ConcurrentBag<string>();
        int done = 0;
        await Parallel.ForEachAsync(shards, new ParallelOptions { MaxDegreeOfParallelism = jobs }, async (shard, ct) =>
        {
            var psi = new ProcessStartInfo(cxx)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in CompileFlags(target)) psi.ArgumentList.Add(a);
            if (opts.Flags.Contains("exact-nan")) psi.ArgumentList.Add("-DBONK_EXACT_NAN=1");
            psi.ArgumentList.Add("-I" + RepoRuntimeDir());
            psi.ArgumentList.Add("-I" + outDir);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(shard);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(Path.Combine(objDir, Path.GetFileNameWithoutExtension(shard) + ".o"));
            using var p = Process.Start(psi)!;
            var errTask = p.StandardError.ReadToEndAsync(ct);
            await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            var err = await errTask;
            if (p.ExitCode != 0) errors.Add($"{Path.GetFileName(shard)}:\n{string.Join('\n', err.Split('\n').Take(30))}");
            int d = Interlocked.Increment(ref done);
            if (d % 50 == 0) Console.WriteLine($"  compiled {d}/{shards.Count} ({sw.Elapsed.TotalSeconds:F0}s)");
        });
        Console.WriteLine($"compile: {shards.Count - errors.Count}/{shards.Count} shards ok ({sw.Elapsed.TotalSeconds:F1}s)");
        foreach (var e in errors.Take(3)) Console.WriteLine(e);
        return errors.IsEmpty;
    }

    internal static IEnumerable<string> CompileFlags(string? target)
    {
        if (target is not null) yield return "--target=" + target;
        foreach (var f in new[] { "-std=c++20", "-O2", "-fno-strict-aliasing", "-fwrapv", "-ffp-contract=off", "-fno-math-errno",
                     "-fPIC", "-Wno-unused-label", "-Wno-unused-variable", "-Wno-unused-but-set-variable", "-Wno-parentheses-equality" })
            yield return f;
    }
}

/// <summary>Names translated functions, runtime bridges and imports for the game build.</summary>
internal sealed class GameEnv(HashSet<ulong> translateSet, SymbolMap symbols, Dictionary<ulong, string> runtimeNames) : ITranslationEnv
{
    private readonly Dictionary<string, string> _imports = new(StringComparer.Ordinal);

    /// <summary>Original import name of a bonk_plt_* symbol.</summary>
    public string ImportName(string cxxName) { lock (_imports) return _imports[cxxName]; }

    private string Import(string name)
    {
        var cxx = "bonk_plt_" + Sanitize(name);
        lock (_imports) _imports[cxx] = name;
        return cxx;
    }

    public string Address(ulong va) => $"BONK_IMG(0x{va:x}ull)";

    public string? DirectTarget(ulong va)
    {
        if (translateSet.Contains(va)) return CppEmitter.NameOf(va);
        if (symbols.PltStubs.TryGetValue(va, out var imp)) return Import(imp);
        if (runtimeNames.ContainsKey(va)) return $"bonk_rt_{va:x}";
        return null;
    }

    public string? GotTarget(ulong slot) => symbols.GotSlots.TryGetValue(slot, out var name) ? Import(name) : null;

    public string? CatchType(string typeInfo) => typeInfo switch
    {
        "typeinfo:22Il2CppExceptionWrapper" or "_ZTI22Il2CppExceptionWrapper" => "Il2CppExceptionWrapper&",
        _ => null,
    };

    internal static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        return sb.ToString();
    }
}
