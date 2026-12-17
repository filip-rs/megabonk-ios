using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bonk.Assets;
using Bonk.Elf;
using Bonk.Il2Cpp;
using Bonk.Translator;

namespace Bonk.Cli;

internal static partial class InspectCommand
{
    public static Task<int> RunAsync(Options opts)
    {
        var sw = Stopwatch.StartNew();
        var outDir = Path.Combine(opts.Work, "inspect");
        Directory.CreateDirectory(outDir);
        var report = new Dictionary<string, object?>();
        var problems = new List<string>();

        // ---- Install ---------------------------------------------------------------------------
        var game = GameInstall.Open(opts.ResolveGame());
        Section("Install");
        Kv("root", game.Root);
        Kv("product", $"{game.CompanyName} / {game.ProductName}");
        Kv("unity", game.UnityVersion);
        Kv("platform", PlatformName(game.SerializedTargetPlatform));
        Kv("build-guid", game.BuildGuid ?? "?");
        Kv("assemblies", game.ScriptingAssemblies.Count.ToString());
        report["install"] = new
        {
            game.Root, game.DataDir, game.CompanyName, game.ProductName, game.UnityVersion,
            Platform = PlatformName(game.SerializedTargetPlatform), game.BuildGuid, game.ScriptingAssemblies,
        };
        if (game.SerializedTargetPlatform != GameInstall.PlatformStandaloneLinux64)
            problems.Add($"expected a StandaloneLinux64 build, got {PlatformName(game.SerializedTargetPlatform)}");

        // ---- GameAssembly.so -------------------------------------------------------------------
        var elf = ElfFile.Load(game.GameAssemblyPath);
        if (elf.Machine != ElfFile.EM_X86_64) problems.Add($"GameAssembly machine {elf.Machine}, expected x86-64");
        var symbols = new SymbolMap(elf);
        var il2cppSec = elf.Section("il2cpp");
        var textSec = elf.RequireSection(".text");
        Section("GameAssembly.so");
        foreach (var s in elf.Sections.Where(s => s.IsAlloc && s.Size > 0x10000))
            Kv(s.Name, $"{s.Size / 1024.0 / 1024.0,8:F2} MB  @0x{s.Address:x}{(s.IsExecutable ? "  [code]" : "")}");
        var relocKinds = elf.Relocations.GroupBy(r => r.Type).ToDictionary(g => g.Key.ToString(), g => g.Count());
        Kv("relocations", string.Join(", ", relocKinds.Select(kv => $"{kv.Key}={kv.Value}")));
        Kv("symbols", $"{elf.Symbols.Count} (.symtab), {elf.DynamicSymbols.Count} (.dynsym), {symbols.PltStubs.Count} PLT stubs");
        if (il2cppSec is null) problems.Add("no 'il2cpp' section: managed code is mixed with runtime code (unsupported layout)");

        var fdes = EhFrameParser.ParseFromHeader(elf);
        int fdeManaged = il2cppSec is null ? 0 : fdes.Count(f => il2cppSec.Contains(f.Start));
        int fdeText = fdes.Count(f => textSec.Contains(f.Start));
        Kv("functions (FDE)", $"{fdes.Count} total, {fdeManaged} managed (il2cpp), {fdeText} runtime (.text), {fdes.Count(f => f.Lsda is not null)} with LSDA");

        // ---- Exception tables (LSDA) of managed code ------------------------------------------------
        if (il2cppSec is not null)
        {
            var relocIndex = new RelocationIndex(elf);
            int lsdaOk = 0, lsdaFail = 0, sites = 0, pads = 0, cleanupOnly = 0;
            var catchTypes = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var f in fdes.Where(f => f.Lsda is not null && il2cppSec.Contains(f.Start)))
            {
                try
                {
                    var lsda = Lsda.Parse(elf, relocIndex, f.Lsda!.Value, f.Start);
                    lsdaOk++;
                    foreach (var cs in lsda.CallSites)
                    {
                        sites++;
                        if (cs.LandingPad != 0) pads++;
                        if (cs.LandingPad != 0 && cs.IsCleanupOnly) cleanupOnly++;
                        if (cs.LandingPad != 0 && (cs.Start < f.Start || cs.LandingPad >= f.End))
                            throw new InvalidDataException($"call site outside function 0x{f.Start:x}");
                        foreach (var a in cs.Actions)
                        {
                            var key = a.Filter > 0 ? a.TypeInfo ?? "?" : a.Filter < 0 ? "<exception-spec>" : "<cleanup>";
                            catchTypes[key] = catchTypes.GetValueOrDefault(key) + 1;
                        }
                    }
                }
                catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException)
                {
                    if (lsdaFail++ < 3) problems.Add($"LSDA of 0x{f.Start:x}: {e.Message}");
                }
            }
            Kv("managed LSDAs", $"{lsdaOk} parsed, {lsdaFail} failed; {sites:N0} call sites, {pads:N0} with landing pads ({cleanupOnly:N0} cleanup-only)");
            Kv("catch types", string.Join(", ", catchTypes.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value:N0}")));
            report["lsda"] = new { Parsed = lsdaOk, Failed = lsdaFail, CallSites = sites, LandingPads = pads, CleanupOnly = cleanupOnly, CatchTypes = catchTypes };
        }

        var imports = elf.DynamicSymbols.Where(s => !s.IsDefined && s.Name.Length > 0).Select(s => s.Name).Distinct().OrderBy(s => s).ToList();
        report["binary"] = new
        {
            Sections = elf.Sections.Where(s => s.Size > 0).Select(s => new { s.Name, Address = $"0x{s.Address:x}", s.Size, s.IsExecutable, s.IsWritable }),
            Relocations = relocKinds,
            Fdes = new { Total = fdes.Count, Managed = fdeManaged, Runtime = fdeText, WithLsda = fdes.Count(f => f.Lsda is not null) },
            Imports = imports,
        };
        File.WriteAllLines(Path.Combine(outDir, "imports.txt"), imports);

        // ---- Code survey ------------------------------------------------------------------------
        if (il2cppSec is not null)
        {
            var survey = CodeSurvey.Run(elf, symbols, il2cppSec, fdes);
            PrintSurvey(survey);
            report["survey_il2cpp"] = survey;
            WriteHistogram(Path.Combine(outDir, "il2cpp-mnemonics.txt"), survey.Mnemonics);
            WriteHistogram(Path.Combine(outDir, "il2cpp-external-targets.txt"), survey.ExternalTargets);
            if (survey.InvalidInstructions > 0) problems.Add($"{survey.InvalidInstructions} undecodable instructions in il2cpp section");
            if (survey.CpuidFeatures.Keys.Any(k => k.StartsWith("AVX"))) problems.Add("managed code uses AVX instructions");
        }
        if (opts.Flags.Contains("survey-text"))
        {
            var survey = CodeSurvey.Run(elf, symbols, textSec, fdes);
            report["survey_text"] = survey;
            WriteHistogram(Path.Combine(outDir, "text-mnemonics.txt"), survey.Mnemonics);
        }

        // ---- Metadata ---------------------------------------------------------------------------
        var meta = Il2CppMetadata.Load(game.MetadataPath);
        var icalls = new List<string>();
        var pinvokes = new List<string>();
        for (int i = 0; i < meta.Methods.Length; i++)
        {
            var m = meta.Methods[i];
            if (m.IsInternalCall) icalls.Add($"{meta.ImageOfType(m.DeclaringType)}\t{meta.MethodFullName(i)}");
            if (m.IsPInvoke) pinvokes.Add($"{meta.ImageOfType(m.DeclaringType)}\t{meta.MethodFullName(i)}");
        }
        icalls.Sort(StringComparer.Ordinal);
        pinvokes.Sort(StringComparer.Ordinal);
        File.WriteAllLines(Path.Combine(outDir, "icall-methods.txt"), icalls);
        File.WriteAllLines(Path.Combine(outDir, "pinvoke-methods.txt"), pinvokes);

        Section("global-metadata.dat");
        Kv("version", meta.Version.ToString());
        Kv("images", meta.Images.Length.ToString());
        Kv("types / methods", $"{meta.Types.Length} / {meta.Methods.Length}");
        Kv("icall methods", icalls.Count.ToString());
        var pinvByImage = pinvokes.GroupBy(p => p.Split('\t')[0]).OrderByDescending(g => g.Count()).ToList();
        Kv("p/invoke methods", $"{pinvokes.Count}  ({string.Join(", ", pinvByImage.Select(g => $"{g.Key}={g.Count()}"))})");
        report["metadata"] = new
        {
            meta.Version,
            Images = meta.Images.Select(img => new { Name = meta.GetString(img.NameIndex), img.TypeCount }),
            Types = meta.Types.Length, Methods = meta.Methods.Length,
            ICalls = icalls.Count, PInvokesByImage = pinvByImage.ToDictionary(g => g.Key, g => g.Count()),
        };

        // ---- icall name strings baked into the binary (resolved at runtime by name) --------------
        var icallStrings = ScanIcallStrings(elf);
        File.WriteAllLines(Path.Combine(outDir, "icall-strings.txt"), icallStrings);
        Kv("icall strings in .rodata", icallStrings.Count.ToString());
        report["icall_strings"] = icallStrings.Count;

        // ---- Serialized files & bundles -------------------------------------------------------
        Section("Data files");
        var files = new List<object>();
        var classTotals = new Dictionary<string, (long Count, long Bytes)>();
        var dataFiles = Directory.EnumerateFiles(game.DataDir)
            .Concat(Directory.EnumerateFiles(Path.Combine(game.DataDir, "Resources")))
            .Where(SerializedFileInfo.LooksLikeSerializedFile)
            .OrderBy(f => f, StringComparer.Ordinal);
        foreach (var path in dataFiles)
        {
            var rel = Path.GetRelativePath(game.DataDir, path);
            SerializedFileInfo sf;
            try { sf = SerializedFileInfo.Read(path); }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentOutOfRangeException or EndOfStreamException)
            {
                problems.Add($"{rel}: cannot parse serialized file header ({e.Message})");
                continue;
            }
            var hist = sf.Objects.GroupBy(o => UnityClassIds.Name(sf.ClassIdOf(o)))
                .Select(g => (Name: g.Key, Count: g.LongCount(), Bytes: g.Sum(o => (long)o.ByteSize)))
                .OrderByDescending(x => x.Bytes).ToList();
            foreach (var h in hist)
            {
                var cur = classTotals.GetValueOrDefault(h.Name);
                classTotals[h.Name] = (cur.Count + h.Count, cur.Bytes + h.Bytes);
            }
            // "unity default resources" ships with the engine's player runtime (not built from the project),
            // so its version stamp/platform legitimately differ from the game's own files.
            bool engineShipped = Path.GetFileName(path) == "unity default resources";
            if (!engineShipped && sf.UnityVersion != game.UnityVersion) problems.Add($"{rel}: Unity version {sf.UnityVersion} differs");
            if (!engineShipped && sf.TargetPlatform != game.SerializedTargetPlatform) problems.Add($"{rel}: platform {sf.TargetPlatform} differs");
            files.Add(new
            {
                File = rel, sf.FormatVersion, sf.TargetPlatform, sf.EnableTypeTree, Objects = sf.Objects.Count,
                Externals = sf.Externals.Select(e => e.PathName),
                Classes = hist.Select(h => new { h.Name, h.Count, h.Bytes }),
            });
            Console.WriteLine($"  {rel,-34} v{sf.FormatVersion} {sf.Objects.Count,6} objs  typetree={(sf.EnableTypeTree ? "yes" : "no")}  " +
                              string.Join(" ", hist.Take(4).Select(h => $"{h.Name}:{h.Count}")));
        }
        report["serialized_files"] = files;
        report["class_totals"] = classTotals.OrderByDescending(kv => kv.Value.Bytes)
            .ToDictionary(kv => kv.Key, kv => new { kv.Value.Count, kv.Value.Bytes });

        Section("Class totals (by bytes)");
        foreach (var (name, (count, bytes)) in classTotals.OrderByDescending(kv => kv.Value.Bytes).Take(15))
            Kv(name, $"{count,7} objs  {bytes / 1024.0 / 1024.0,8:F2} MB (+ .resS/.resource streams)");

        var bundles = new List<object>();
        var streaming = Path.Combine(game.DataDir, "StreamingAssets");
        if (Directory.Exists(streaming))
        {
            foreach (var path in Directory.EnumerateFiles(streaming, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var bh = BundleHeader.TryRead(path);
                if (bh is null) continue;
                bundles.Add(new
                {
                    File = Path.GetRelativePath(game.DataDir, path), bh.FormatVersion, bh.EngineRevision, bh.Size,
                    BlocksInfoCompression = bh.BlocksInfoCompression,
                });
                if (bh.EngineRevision != game.UnityVersion) problems.Add($"bundle {Path.GetFileName(path)} built with {bh.EngineRevision}");
            }
            var settings = Path.Combine(streaming, "aa", "settings.json");
            if (File.Exists(settings))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settings));
                if (doc.RootElement.TryGetProperty("m_buildTarget", out var bt)) Kv("addressables target", bt.GetString() ?? "?");
            }
        }
        Kv("asset bundles", bundles.Count.ToString());
        report["bundles"] = bundles;

        // ---- Summary ----------------------------------------------------------------------------
        report["problems"] = problems;
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(outDir, "report.json"), json);

        Section("Result");
        if (problems.Count == 0) Console.WriteLine("  no blocking problems found");
        foreach (var p in problems) Console.WriteLine($"  PROBLEM: {p}");
        Console.WriteLine($"  report: {Path.Combine(outDir, "report.json")}  ({sw.Elapsed.TotalSeconds:F1}s)");
        return Task.FromResult(problems.Count == 0 ? 0 : 3);
    }

    private static void PrintSurvey(CodeSurveyResult s)
    {
        Section($"Code survey: {s.Section}");
        Kv("functions", $"{s.Functions} ({s.FunctionsWithLsda} with try/catch tables)");
        Kv("coverage", $"{s.BytesCoveredByFdes * 100.0 / s.SectionSize:F2}% of section in FDEs, {s.UncoveredNonPaddingBytes} non-padding bytes outside");
        Kv("instructions", $"{s.Instructions:N0} ({s.Mnemonics.Count} distinct mnemonics, {s.InvalidInstructions} invalid)");
        Kv("cpuid features", string.Join(", ", s.CpuidFeatures.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
        Kv("atomics", $"lock={s.LockPrefixed} xchg-mem={s.XchgWithMemory} rep={s.RepPrefixed} fs:={s.FsSegment} gs:={s.GsSegment}");
        Kv("direct calls", $"internal={s.DirectCallsInternal:N0} external={s.DirectCallsExternal:N0} tail-jumps-out={s.TailJumpsExternal:N0}");
        Kv("indirect calls", $"got={s.IndirectCallsViaGot:N0} reg={s.IndirectCallsViaRegister:N0} mem={s.IndirectCallsViaMemory:N0}");
        Kv("indirect jumps", $"{s.IndirectJumps:N0} (+{s.IndirectJumpsViaGot} via GOT)");
        Kv("rip-relative refs", string.Join(", ", s.RipRelativeBySection.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value:N0}")));
        Kv("distinct external targets", s.ExternalTargets.Count.ToString());
        foreach (var (k, v) in s.ExternalTargets.OrderByDescending(kv => kv.Value).Take(12))
            Console.WriteLine($"      {v,9:N0}  {k}");
    }

    /// <summary>Null-terminated strings in .rodata shaped like IL2CPP icall names ("Ns.Type::Method(args)").</summary>
    internal static List<string> ScanIcallStrings(ElfFile elf)
    {
        var rodata = elf.RequireSection(".rodata");
        var data = elf.SectionData(rodata);
        var result = new SortedSet<string>(StringComparer.Ordinal);
        int start = 0;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != 0) continue;
            int len = i - start;
            if (len is > 6 and < 512)
            {
                var span = data.Slice(start, len);
                if (span.IndexOf("::"u8) > 0 && IsPrintable(span))
                {
                    var s = Encoding.ASCII.GetString(span);
                    if (IcallRegex().IsMatch(s)) result.Add(s);
                }
            }
            start = i + 1;
        }
        return result.ToList();
    }

    private static bool IsPrintable(ReadOnlySpan<byte> s)
    {
        foreach (var b in s) if (b is < 0x20 or > 0x7E) return false;
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z_][\w.`+/]*\.[\w`+/<>]+::[\w.<>`|]+(\(.*\))?$")]
    private static partial Regex IcallRegex();

    private static void WriteHistogram(string path, IDictionary<string, long> hist) =>
        File.WriteAllLines(path, hist.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Value,12}  {kv.Key}"));

    private static string PlatformName(int p) => p switch
    {
        GameInstall.PlatformStandaloneLinux64 => "StandaloneLinux64",
        GameInstall.PlatformStandaloneWindows64 => "StandaloneWindows64",
        GameInstall.PlatformiOS => "iOS",
        _ => $"platform#{p}",
    };

    private static void Section(string title) => Console.WriteLine($"\n== {title} ==");
    private static void Kv(string k, string v) => Console.WriteLine($"  {k,-26} {v}");
}
