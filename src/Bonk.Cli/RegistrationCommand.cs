using Bonk.Elf;
using Bonk.Il2Cpp;

namespace Bonk.Cli;

/// <summary>
/// Reads the IL2CPP code registration (method pointers, invokers, generic methods, ...) and checks that every
/// code address the native runtime can call is a translated function. Writes work/registration/entry-points.tsv.
/// </summary>
internal static class RegistrationCommand
{
    public static Task<int> RunAsync(Options opts)
    {
        var game = GameInstall.Open(opts.ResolveGame());
        var elf = ElfFile.Load(game.GameAssemblyPath);
        var relocs = new RelocationIndex(elf);
        var mapDir = Path.Combine(opts.Work, "runtime-map");
        var names = File.ReadLines(Path.Combine(mapDir, "runtime-names.tsv")).Skip(1).Select(l => l.Split('\t'))
            .ToDictionary(p => Convert.ToUInt64(p[0], 16), p => p[3]);
        var register = names.FirstOrDefault(kv => kv.Value.StartsWith("_Z23il2cpp_codegen_register", StringComparison.Ordinal)).Key;
        if (register == 0) throw new InvalidDataException("il2cpp_codegen_register is not in the runtime map");
        var fdes = EhFrameParser.ParseFromHeader(elf).GroupBy(f => f.Start).Select(g => g.MaxBy(f => f.Size)!).ToList();
        var reg = CodeRegistration.Find(elf, relocs, register, fdes.Select(f => (f.Start, f.Size)));
        var metadata = Il2CppMetadata.Load(game.MetadataPath);

        Console.WriteLine($"g_CodeRegistration 0x{reg.Address:x}, g_MetadataRegistration 0x{reg.MetadataRegistration:x}, options 0x{reg.CodeGenOptions:x}");
        Console.WriteLine($"codegen modules: {reg.Modules.Count} (metadata images: {metadata.Images.Length})");
        Console.WriteLine($"method pointers: {reg.Modules.Sum(m => m.MethodPointers.Length):N0} slots, {reg.Modules.Sum(m => m.MethodPointers.Count(p => p != 0)):N0} non-null " +
                          $"(metadata methods: {metadata.Methods.Length:N0})");
        Console.WriteLine($"generic methods: {reg.GenericMethodPointers.Length:N0}, invokers: {reg.InvokerPointers.Length:N0}, " +
                          $"reverse P/Invoke: {reg.ReversePInvokeWrappers.Length}, unresolved-call stubs: {reg.UnresolvedVirtualCallPointers.Length:N0}, " +
                          $"interop: {reg.InteropDataCount}");

        // Every native entry point should be a translated function.
        var classification = Path.Combine(mapDir, "text-classification.tsv");
        ulong boundary = File.ReadLines(classification).Skip(1).Select(l => l.Split('\t')).First(p => p[1] == "bridge")[0] is var b ? Convert.ToUInt64(b, 16) : 0;
        var il2cpp = elf.RequireSection("il2cpp");
        var text = elf.RequireSection(".text");
        var translate = fdes.Where(f => il2cpp.Contains(f.Start) || (text.Contains(f.Start) && f.Start < boundary)).Select(f => f.Start).ToHashSet();
        var entries = reg.NativeEntryPoints(elf, relocs).ToList();
        var byTarget = entries.GroupBy(e => e.Target).ToList();
        var notTranslated = byTarget.Where(g => !translate.Contains(g.Key)).ToList();
        Console.WriteLine($"native entry points: {entries.Count:N0} references to {byTarget.Count:N0} distinct functions; " +
                          $"{byTarget.Count - notTranslated.Count:N0} translated, {notTranslated.Count} not");
        foreach (var g in notTranslated.Take(10))
            Console.WriteLine($"  0x{g.Key:x} ({string.Join(",", g.Select(e => e.Kind).Distinct())}) {names.GetValueOrDefault(g.Key, "?")}");

        var outDir = Path.Combine(opts.Work, "registration");
        Directory.CreateDirectory(outDir);
        File.WriteAllLines(Path.Combine(outDir, "entry-points.tsv"),
            byTarget.OrderBy(g => g.Key).Select(g => $"0x{g.Key:x}\t{string.Join(",", g.Select(e => e.Kind).Distinct().Order())}\t{(translate.Contains(g.Key) ? "translated" : names.GetValueOrDefault(g.Key, "?"))}"));
        Console.WriteLine($"wrote {outDir}");
        return Task.FromResult(notTranslated.Count == 0 ? 0 : 3);
    }
}
