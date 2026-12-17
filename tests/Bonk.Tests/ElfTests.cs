using Bonk.Elf;
using Bonk.Translator;
using Xunit;

namespace Bonk.Tests;

public class ElfTests
{
    private static (ElfFile elf, SymbolMap syms, List<FunctionFde> fdes) Load()
    {
        var elf = ElfFile.Load(NativeFixture.BuildSharedObject("eh.cpp"));
        return (elf, new SymbolMap(elf), EhFrameParser.ParseFromHeader(elf));
    }

    private static ElfSymbol Sym(ElfFile elf, string name) =>
        elf.Symbols.Concat(elf.DynamicSymbols).First(s => s.Name == name && s.IsDefined);

    [Fact]
    public void FdesCoverEveryExportedFunctionExactly()
    {
        var (elf, _, fdes) = Load();
        foreach (var name in new[] { "may_throw", "catch_typed", "cleanup_only", "leaf_add" })
        {
            var sym = Sym(elf, name);
            var fde = fdes.Single(f => f.Start == sym.Value);
            Assert.Equal(sym.Size, fde.Size);
        }
        Assert.True(fdes.SequenceEqual(fdes.OrderBy(f => f.Start)), "eh_frame_hdr table must be sorted");
    }

    [Fact]
    public void LsdaDescribesTypedCatchAndCatchAll()
    {
        var (elf, _, fdes) = Load();
        var relocs = new RelocationIndex(elf);
        var fde = fdes.Single(f => f.Start == Sym(elf, "catch_typed").Value);
        Assert.NotNull(fde.Lsda);
        var lsda = Lsda.Parse(elf, relocs, fde.Lsda!.Value, fde.Start);
        var withPad = lsda.CallSites.Where(c => c.LandingPad != 0).ToList();
        Assert.NotEmpty(withPad);
        Assert.All(withPad, c => Assert.InRange(c.LandingPad, fde.Start, fde.End - 1));
        var types = withPad.SelectMany(c => c.Actions).Where(a => a.Filter > 0).Select(a => a.TypeInfo).ToHashSet();
        Assert.Contains(types, t => t != null && t.Contains("FixtureError"));
        Assert.Contains("*", types);
    }

    [Fact]
    public void LsdaOfCleanupOnlyFunctionHasNoCatchClauses()
    {
        var (elf, _, fdes) = Load();
        var fde = fdes.Single(f => f.Start == Sym(elf, "cleanup_only").Value);
        Assert.NotNull(fde.Lsda);
        var lsda = Lsda.Parse(elf, new RelocationIndex(elf), fde.Lsda!.Value, fde.Start);
        Assert.Contains(lsda.CallSites, c => c.LandingPad != 0 && c.IsCleanupOnly);
        Assert.DoesNotContain(lsda.CallSites.SelectMany(c => c.Actions), a => a.Filter > 0);
    }

    [Fact]
    public void LeafFunctionHasNoLsda()
    {
        var (elf, _, fdes) = Load();
        Assert.Null(fdes.Single(f => f.Start == Sym(elf, "leaf_add").Value).Lsda);
    }

    [Fact]
    public void SymbolMapResolvesPltImports()
    {
        var (elf, syms, _) = Load();
        // The fixture throws, so it must import __cxa_throw through the PLT.
        Assert.Contains(syms.PltStubs.Values, n => n == "__cxa_throw");
    }

    [Fact]
    public void FingerprintsAreIdenticalAcrossDifferentLinkLayouts()
    {
        // Same code compiled into two binaries at different addresses (extra padding function shifts layout).
        var a = ElfFile.Load(NativeFixture.BuildSharedObject("eh.cpp", "-O2"));
        var b = ElfFile.Load(NativeFixture.BuildSharedObject("eh.cpp", "-O2 -falign-functions=64"));
        FunctionFingerprint Fp(ElfFile elf, string name)
        {
            var sym = elf.Symbols.Concat(elf.DynamicSymbols).First(s => s.Name == name && s.IsDefined);
            var fde = EhFrameParser.ParseFromHeader(elf).Single(f => f.Start == sym.Value);
            return FunctionFingerprint.Compute(elf, new SymbolMap(elf), fde);
        }
        Assert.NotEqual(Sym(a, "catch_typed").Value, Sym(b, "catch_typed").Value);
        Assert.Equal(Fp(a, "catch_typed").Hash, Fp(b, "catch_typed").Hash);
        Assert.Equal(Fp(a, "leaf_add").Hash, Fp(b, "leaf_add").Hash);
        Assert.NotEqual(Fp(a, "leaf_add").Hash, Fp(a, "catch_typed").Hash);
    }
}
