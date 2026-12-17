using Bonk.Tests.Diff;
using Xunit;
using Xunit.Abstractions;

namespace Bonk.Tests;

/// <summary>
/// Differential tests: random x86-64 snippets run natively and as translated C++ must end in the same register,
/// flag and memory state.
/// </summary>
public class X86DiffTests(ITestOutputHelper output)
{
    /// <summary>Instruction mnemonics the translator must handle (the set compiled IL2CPP code uses, plus a few neighbours).</summary>
    public static readonly HashSet<string> Mnemonics =
    [
        "adc", "add", "addpd", "addps", "addsd", "addss", "and", "andnpd", "andnps", "andpd", "andps", "bswap", "bt",
        "btr", "bts", "cdq", "cdqe", "cmova", "cmovae", "cmovb", "cmovbe", "cmove", "cmovg", "cmovge",
        "cmovl", "cmovle", "cmovne", "cmovns", "cmovp", "cmovs", "cmp", "cmppd", "cmpps", "cmpsd", "cmpss", "cqo",
        "cvtdq2pd", "cvtdq2ps", "cvtpd2ps", "cvtps2pd", "cvtsd2ss", "cvtsi2sd", "cvtsi2ss", "cvtss2sd", "cvttpd2dq",
        "cvttps2dq", "cvttsd2si", "cvttss2si", "cwde", "divpd", "divps", "divsd", "divss", "imul",
        "inc", "lea", "maxpd", "maxps", "maxsd", "maxss", "minps", "minsd", "minss", "mov", "movapd", "movaps",
        "movd", "movdqa", "movdqu", "movhlps", "movhpd", "movhps", "movlhps", "movlpd", "movlps", "movmskpd",
        "movmskps", "movq", "movsd", "movss", "movsx", "movsxd", "movupd", "movups", "movzx", "mul",
        "mulpd", "mulps", "mulsd", "mulss", "neg", "nop", "not", "or", "orpd", "orps", "packuswb", "paddd", "paddq",
        "pand", "pandn", "pcmpeqb", "pcmpeqd", "pcmpeqw", "pcmpgtd", "pinsrw", "pmuludq", "por", "pshufd",
        "pshuflw", "pslld", "psllq", "psrad", "psrlq", "psubd", "psubq", "punpckhbw", "punpckhqdq", "punpckhwd",
        "punpcklbw", "punpckldq", "punpcklqdq", "punpcklwd", "pxor", "rol", "ror", "sar", "sbb",
        "seta", "setae", "setb", "setbe", "sete", "setg", "setge", "setl", "setle", "setne", "setnp", "setns",
        "setp", "sets", "shl", "shld", "shr", "shrd", "shufpd", "shufps", "sqrtsd", "sqrtss", "sub", "subpd",
        "subps", "subsd", "subss", "test", "ucomisd", "ucomiss", "unpckhpd", "unpcklpd", "unpcklps", "xor", "xorpd",
        "xorps",
        // not seen in the game, cheap to cover
        "dec", "unpckhps", "punpckhdq", "psrld", "comiss", "comisd", "cmovo", "cmovno", "cmovnp", "seto", "setno",
        "btc", "minpd",
    ];

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "bonkport.slnx"))) return d.FullName;
        throw new DirectoryNotFoundException("repo root");
    }

    [Theory]
    [InlineData(1, 1500, 24)]
    [InlineData(2, 1500, 24)]
    [InlineData(3, 600, 60)]
    public void RandomSnippetsMatchNative(int seed, int count, int length)
    {
        var h = new DiffHarness();
        var gen = new SnippetGenerator(seed, h.DataArea, DiffHarness.DataSize, Mnemonics);
        output.WriteLine($"{gen.CodeCount} instruction forms");
        for (int i = 0; i < count; i++) h.Add(gen.Generate(length));
        var work = Path.Combine(Path.GetTempPath(), "bonk-diff-tests", $"seed{seed}");
        h.Build(work, Path.Combine(RepoRoot(), "runtime"));
        var failures = h.Run(seed);
        foreach (var f in failures.Take(6)) output.WriteLine(f);
        Assert.True(failures.Count == 0, $"{failures.Count}/{count} snippets differ; first:\n{failures.FirstOrDefault()}");
    }

    /// <summary>The same translated C++ compiled for arm64 (run under qemu-aarch64) must match the native x86 results.</summary>
    [Theory]
    [InlineData(11, 1500, 24)]
    [InlineData(12, 600, 60)]
    public void RandomSnippetsMatchNativeOnArm64(int seed, int count, int length)
    {
        if (!OnPath("qemu-aarch64") || !OnPath("ld.lld"))
        {
            output.WriteLine("skipped: qemu-aarch64 and ld.lld are required");
            return;
        }
        var h = new DiffHarness();
        var gen = new SnippetGenerator(seed, h.DataArea, DiffHarness.DataSize, Mnemonics);
        for (int i = 0; i < count; i++) h.Add(gen.Generate(length));
        var work = Path.Combine(Path.GetTempPath(), "bonk-diff-tests", $"arm-seed{seed}");
        h.Build(work, Path.Combine(RepoRoot(), "runtime"));
        var x86 = h.Run(seed);
        Assert.True(x86.Count == 0, $"x86 run already differs ({x86.Count}); first:\n{x86.FirstOrDefault()}");
        h.BuildArm64();
        var failures = h.RunArm64();
        foreach (var f in failures.Take(6)) output.WriteLine(f);
        Assert.True(failures.Count == 0, $"{failures.Count}/{count} snippets differ on arm64; first:\n{failures.FirstOrDefault()}");
    }

    private static bool OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(d => File.Exists(Path.Combine(d, exe)));
}
