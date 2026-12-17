using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Bonk.Translator.X86;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace Bonk.Tests.Diff;

/// <summary>Layout-compatible with BonkCpu in runtime/xlat/bonk_xlat.h.</summary>
[StructLayout(LayoutKind.Sequential, Size = 400)]
public unsafe struct TestCpu
{
    public fixed ulong Gpr[16];
    public ulong Rflags;
    public ulong Target;
    public fixed ulong Xmm[32];
}

/// <summary>
/// Differential test harness. Snippets are assembled (wrapped so they load/store a BonkCpu) for a fixed address,
/// translated, and compiled together with a generated C++ runner. The runner maps the code at that address, runs
/// every case natively and translated (recovering from faults), and reports differences in registers, defined flags
/// and memory.
/// </summary>
public sealed unsafe class DiffHarness
{
    public const ulong Base = 0x1000_0000_0000;
    public const int CodeSize = 32 << 20;
    public const int DataSize = 0x4000, StackSize = 0x8000, ScratchSize = SnippetGenerator.ScratchSize;
    public const ulong FlagMaskAll = (1 << 0) | (1 << 2) | (1 << 6) | (1 << 7) | (1 << 11);

    private const uint StartMarker = 0x11223344, EndMarker = 0x55667788;
    private readonly byte[] _code = new byte[CodeSize];
    private ulong _codeUsed;
    private readonly List<Case> _cases = new();
    private string? _runner;
    private string? _armRunner;
    private string? _workDir;
    private string? _runtimeDir;

    public ulong DataArea => Base + CodeSize;
    public ulong StackArea => DataArea + DataSize;
    public ulong ScratchArea => StackArea + StackSize;

    private sealed class Case
    {
        public required Snippet Snippet;
        public required ulong Wrapper;
        public required ulong Start;
        public required Instruction[] Decoded;
        public string? TranslateError;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Building
    // ---------------------------------------------------------------------------------------------------------
    public int Add(Snippet snippet)
    {
        var a = new Assembler(64);
        var savedCpu = a.CreateLabel();
        var savedRsp = a.CreateLabel();
        var savedRax = a.CreateLabel();
        var end = a.CreateLabel();
        AssemblerRegister64[] gprs = [rax, rcx, rdx, rbx, rsp, rbp, rsi, rdi, r8, r9, r10, r11, r12, r13, r14, r15];
        AssemblerRegisterXMM[] xmms = [xmm0, xmm1, xmm2, xmm3, xmm4, xmm5, xmm6, xmm7, xmm8, xmm9, xmm10, xmm11, xmm12, xmm13, xmm14, xmm15];

        a.push(rbx); a.push(rbp); a.push(r12); a.push(r13); a.push(r14); a.push(r15);
        a.mov(__qword_ptr[savedCpu], rdi);
        a.mov(__qword_ptr[savedRsp], rsp);
        for (int i = 0; i < 16; i++) a.movdqu(xmms[i], __xmmword_ptr[rdi + 144 + 16 * i]);
        a.push(__qword_ptr[rdi + 128]);
        a.popfq();
        for (int i = 0; i < 16; i++)
            if (i is not (4 or 7)) a.mov(gprs[i], __qword_ptr[rdi + 8 * i]);
        a.mov(rsp, __qword_ptr[rdi + 32]);
        a.mov(rdi, __qword_ptr[rdi + 56]);
        a.nop(__dword_ptr[rax + StartMarker]);

        // Snippet, with labels for forward branch targets (Iced allows one label per instruction).
        var labels = new Label[snippet.Items.Count];
        for (int i = 0; i < labels.Length; i++) labels[i] = a.CreateLabel();
        for (int i = 0; i < snippet.Items.Count; i++)
        {
            a.Label(ref labels[i]);
            var item = snippet.Items[i];
            var ins = item.Ins;
            if (item.BranchTo >= 0)
                ins = Instruction.CreateBranch(ins.Code, item.BranchTo >= snippet.Items.Count ? end.Id : labels[item.BranchTo].Id);
            a.AddInstruction(ins);
        }
        a.Label(ref end);
        a.nop(__dword_ptr[rax + EndMarker]);
        a.mov(__qword_ptr[savedRax], rax);
        a.mov(rax, __qword_ptr[savedCpu]);
        for (int i = 1; i < 16; i++)
            if (i != 4) a.mov(__qword_ptr[rax + 8 * i], gprs[i]);
        a.mov(__qword_ptr[rax + 32], rsp);
        a.mov(rsp, __qword_ptr[savedRsp]);
        a.pushfq();
        a.pop(__qword_ptr[rax + 128]);
        a.mov(rcx, __qword_ptr[savedRax]);
        a.mov(__qword_ptr[rax], rcx);
        for (int i = 0; i < 16; i++) a.movdqu(__xmmword_ptr[rax + 144 + 16 * i], xmms[i]);
        a.pop(r15); a.pop(r14); a.pop(r13); a.pop(r12); a.pop(rbp); a.pop(rbx);
        a.ret();
        a.Label(ref savedCpu); a.dq(0UL);
        a.Label(ref savedRsp); a.dq(0UL);
        a.Label(ref savedRax); a.dq(0UL);

        var writer = new ListWriter();
        ulong offset = (_codeUsed + 63) & ~63UL;
        ulong rip = Base + offset;
        var res = a.Assemble(writer, rip, BlockEncoderOptions.ReturnNewInstructionOffsets);
        if (offset + (ulong)writer.Bytes.Count > CodeSize) throw new InvalidOperationException("code area full");
        writer.Bytes.CopyTo(_code, (int)offset);
        _codeUsed = offset + (ulong)writer.Bytes.Count;

        // Find the snippet between the two marker NOPs (more robust than label RIPs).
        var decoded = new List<Instruction>();
        var dec = Iced.Intel.Decoder.Create(64, new ByteArrayCodeReader(_code, (int)offset, writer.Bytes.Count), rip);
        ulong s = 0, e = 0;
        while (e == 0)
        {
            dec.Decode(out var di);
            bool marker = di.Mnemonic == Mnemonic.Nop && di.Op0Kind == OpKind.Memory && di.MemoryBase == Register.RAX;
            if (marker && di.MemoryDisplacement32 == StartMarker) s = di.NextIP;
            else if (marker && di.MemoryDisplacement32 == EndMarker) e = di.IP;
            else if (s != 0) decoded.Add(di);
        }
        var ret = Instruction.Create(Code.Retnq);
        ret.Length = 1; // Iced stores the next IP: set Length before IP
        ret.IP = e;
        decoded.Add(ret);
        _cases.Add(new Case { Snippet = snippet, Wrapper = rip, Start = s, Decoded = decoded.ToArray() });
        return _cases.Count - 1;
    }

    private sealed class ListWriter : CodeWriter
    {
        public List<byte> Bytes { get; } = new();
        public override void WriteByte(byte value) => Bytes.Add(value);
    }

    private sealed class TestEnv : ITranslationEnv
    {
        public string Address(ulong va) => $"0x{va:x}ull";
        public string? DirectTarget(ulong va) => null;
        public string? GotTarget(ulong slot) => null;
        public string? CatchType(string typeInfo) => null;
    }

    /// <summary>Translates every case and builds the x86-64 runner with the host clang++.</summary>
    public void Build(string workDir, string runtimeDir)
    {
        _workDir = workDir;
        _runtimeDir = runtimeDir;
        Directory.CreateDirectory(workDir);
        var sb = new StringBuilder();
        sb.Append("// Generated by DiffHarness: translated test cases + shared runner helpers.\n");
        sb.Append("#define BONK_IMG(va) ((u64)(va))\n#define BONK_EXACT_NAN 1\n#include \"xlat/bonk_xlat.h\"\n\n");
        var env = new TestEnv();
        var opts = new TranslateOptions { TestMode = true, Comments = true };
        var names = new string?[_cases.Count];
        for (int i = 0; i < _cases.Count; i++)
        {
            var c = _cases[i];
            try
            {
                var fn = GuestFunction.Build(c.Start, c.Decoded[^1].IP + 1, c.Decoded, null, null);
                var t = CppEmitter.Translate(fn, env, opts);
                sb.Append(t.Code).Append('\n');
                names[i] = t.Name;
            }
            catch (UnsupportedInstructionException ex) { c.TranslateError = ex.Message; }
        }
        sb.Append("struct CaseDef { u64 wrapper; BonkFn xlat; };\nstatic const CaseDef kCases[] = {\n");
        for (int i = 0; i < _cases.Count; i++)
            sb.Append($"  {{0x{_cases[i].Wrapper:x}ull, {names[i] ?? "nullptr"}}},\n");
        sb.Append("};\n");
        sb.Append($"static const u64 kBase = 0x{Base:x}ull, kCodeSize = {CodeSize}, kAreaLen = {DataSize + StackSize + ScratchSize};\n");
        sb.Append(RunnerShared);
        File.WriteAllText(Path.Combine(workDir, "diff_cases.inc"), sb.ToString());

        var src = Path.Combine(workDir, "diff_runner.cpp");
        _runner = Path.Combine(workDir, "diff_runner");
        File.WriteAllText(src, RunnerHosted);
        Clang(["-I" + runtimeDir, "-I" + workDir, src, "-o", _runner]);
    }

    /// <summary>Builds the freestanding arm64 Linux runner (translated code only) for qemu-aarch64.</summary>
    public void BuildArm64()
    {
        if (_workDir is null || _runtimeDir is null) throw new InvalidOperationException("Build first");
        var src = Path.Combine(_workDir, "diff_runner_arm64.cpp");
        _armRunner = Path.Combine(_workDir, "diff_runner_arm64");
        File.WriteAllText(src, RunnerFreestandingArm64);
        Clang(["--target=aarch64-linux-gnu", "-ffreestanding", "-fno-builtin", "-nostdlib", "-static", "-fno-exceptions",
               "-fno-rtti", "-fno-stack-protector", "-fuse-ld=lld", "-Wl,-e,_start",
               "-I" + _runtimeDir, "-I" + _workDir, src, "-o", _armRunner]);
    }

    private static void Clang(string[] args)
    {
        var psi = new ProcessStartInfo("clang++") { RedirectStandardError = true };
        foreach (var arg in new[] { "-std=c++20", "-O2", "-fno-strict-aliasing", "-fwrapv", "-ffp-contract=off", "-fno-math-errno",
                     "-Wno-unused-label", "-Wno-unused-variable", "-Wno-unused-but-set-variable", "-Wno-parentheses-equality" })
            psi.ArgumentList.Add(arg);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException("clang++ failed:\n" + string.Join('\n', err.Split('\n').Take(40)));
    }

    /// <summary>Helpers shared by both runners; each runner provides put_s/put_d/put_x before including the cases.</summary>
    private const string RunnerShared = """

        static void fill(u8* p, u64 n, u64 seed)
        {
            for (u64 i = 0; i < n; i += 8)
            {
                u64 z = (seed += 0x9e3779b97f4a7c15ull);
                z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9ull; z = (z ^ (z >> 27)) * 0x94d049bb133111ebull; z ^= z >> 31;
                __builtin_memcpy(p + i, &z, 8);
            }
        }
        static u64 fnv(const u8* p, u64 n) { u64 h = 0xcbf29ce484222325ull; for (u64 i = 0; i < n; i++) h = (h ^ p[i]) * 0x100000001b3ull; return h; }
        // Translated code is built with BONK_EXACT_NAN, so results must match bit for bit (NaN payloads included).
        struct Input { BonkCpu cpu; u64 flagMask; u64 seed; };
        struct Expected { u64 status; u64 areaHash; BonkCpu cpu; };

        static void line(int i, const char* what) { put_s("case "); put_d(i); put_s(" "); put_s(what); }

        /// Compares a translated run with the expected (native) state; areaN is the native memory if available.
        static bool compare_case(int i, const Input& inp, const Expected& e, const BonkCpu& t, const u8* areaN, const u8* area)
        {
            bool diff = false;
            for (int r = 0; r < 16; r++)
                if (e.cpu.gpr[r] != t.gpr[r]) { line(i, "gpr "); put_d(r); put_s(" "); put_x(e.cpu.gpr[r]); put_s(" "); put_x(t.gpr[r]); put_s("\n"); diff = true; }
            for (int x = 0; x < 16; x++)
            {
                u64 a[2], b[2];
                __builtin_memcpy(a, &e.cpu.xmm[x], 16); __builtin_memcpy(b, &t.xmm[x], 16);
                for (int l = 0; l < 2; l++)
                    if (a[l] != b[l])
                    { line(i, "xmm "); put_d(x); put_s("."); put_d(l); put_s(" "); put_x(a[l]); put_s(" "); put_x(b[l]); put_s("\n"); diff = true; }
            }
            if ((e.cpu.rflags & inp.flagMask) != (t.rflags & inp.flagMask))
            { line(i, "flags "); put_x(inp.flagMask); put_s(" "); put_x(e.cpu.rflags); put_s(" "); put_x(t.rflags); put_s("\n"); diff = true; }
            if (areaN)
            {
                int shown = 0;
                for (u64 k = 0; k < kAreaLen && shown < 8; k++)
                    if (areaN[k] != area[k])
                    { line(i, "mem "); put_x(k); put_s(" "); put_x(areaN[k]); put_s(" "); put_x(area[k]); put_s("\n"); shown++; diff = true; }
            }
            else if (fnv(area, kAreaLen) != e.areaHash) { line(i, "memhash\n"); diff = true; }
            return diff;
        }
        """;

    private const string RunnerHosted = """
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <signal.h>
        #include <setjmp.h>
        #include <sys/mman.h>
        static void put_s(const char* s) { fputs(s, stdout); }
        static void put_d(long long v) { printf("%lld", v); }
        static void put_x(unsigned long long v) { printf("%llx", v); }
        #include "diff_cases.inc"

        extern "C" void bonk_call(BonkCpu*, u64) { abort(); }
        extern "C" void bonk_jump(BonkCpu*) { abort(); }
        extern "C" u64 bonk_eh_landing() { abort(); }
        extern "C" void bonk_bad_jump(BonkCpu*, u64, u64) { abort(); }

        static sigjmp_buf g_jb;
        static volatile sig_atomic_t g_sig;
        static void on_signal(int s, siginfo_t*, void*) { g_sig = s; siglongjmp(g_jb, 1); }
        static int guarded(BonkFn fn, BonkCpu* c)
        {
            g_sig = 0;
            if (sigsetjmp(g_jb, 1) == 0) { fn(c); return 0; }
            return g_sig ? (int)g_sig : -1;
        }

        int main(int argc, char** argv)
        {
            if (argc < 4) { fprintf(stderr, "usage: runner both|xlat cases.bin expected.bin [code.bin]\n"); return 2; }
            bool both = strcmp(argv[1], "both") == 0;
            u64 total = kCodeSize + kAreaLen;
            void* m = mmap((void*)kBase, total, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
            if (m != (void*)kBase) { perror("mmap"); return 2; }
            if (both)
            {
                FILE* cf = fopen(argv[4], "rb");
                if (!cf) { perror("code.bin"); return 2; }
                if (fread((void*)kBase, 1, kCodeSize, cf) != kCodeSize) { fprintf(stderr, "short code.bin\n"); return 2; }
                fclose(cf);
            }
            static u8 altstack[1 << 16];
            stack_t ss = {}; ss.ss_sp = altstack; ss.ss_size = sizeof altstack; sigaltstack(&ss, nullptr);
            struct sigaction sa = {}; sa.sa_sigaction = on_signal; sa.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
            static const int kSigs[] = {SIGSEGV, SIGBUS, SIGFPE, SIGILL, SIGTRAP, SIGABRT};
            for (int s : kSigs) sigaction(s, &sa, nullptr);

            FILE* in = fopen(argv[2], "rb");
            FILE* ex = fopen(argv[3], both ? "wb" : "rb");
            if (!in || !ex) { perror("open"); return 2; }
            u8* area = (u8*)(kBase + kCodeSize);
            static u8 areaN[1 << 20];
            int n = (int)(sizeof kCases / sizeof kCases[0]);
            int bad = 0;
            for (int i = 0; i < n; i++)
            {
                Input inp;
                if (fread(&inp, sizeof inp, 1, in) != 1) { fprintf(stderr, "short input\n"); return 2; }
                Expected e = {};
                if (both)
                {
                    fill(area, kAreaLen, inp.seed);
                    e.cpu = inp.cpu;
                    e.status = (u64)guarded((BonkFn)kCases[i].wrapper, &e.cpu);
                    memcpy(areaN, area, kAreaLen);
                    e.areaHash = fnv(areaN, kAreaLen);
                    fwrite(&e, sizeof e, 1, ex);
                }
                else if (fread(&e, sizeof e, 1, ex) != 1) { fprintf(stderr, "short expected\n"); return 2; }

                if (e.status != 0) { printf("case %d native-signal %d\n", i, (int)e.status); bad++; continue; }
                if (!kCases[i].xlat) { printf("case %d untranslated\n", i); bad++; continue; }
                fill(area, kAreaLen, inp.seed);
                BonkCpu t = inp.cpu;
                int st = guarded(kCases[i].xlat, &t);
                if (st != 0) { printf("case %d translated-signal %d\n", i, st); bad++; continue; }
                if (compare_case(i, inp, e, t, both ? areaN : nullptr, area)) bad++;
            }
            printf("done %d %d\n", n, bad);
            return 0;
        }
        """;

    /// <summary>
    /// arm64 Linux runner without a libc (none is installed for cross builds): raw syscalls, its own setjmp, and the
    /// 128-bit division helpers clang calls for div/idiv with a non-trivial high half.
    /// </summary>
    private const string RunnerFreestandingArm64 = """
        typedef unsigned char u8_t;
        static long sys6(long n, long a, long b, long c, long d, long e, long f)
        {
            register long x8 asm("x8") = n; register long x0 asm("x0") = a; register long x1 asm("x1") = b;
            register long x2 asm("x2") = c; register long x3 asm("x3") = d; register long x4 asm("x4") = e; register long x5 asm("x5") = f;
            asm volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
            return x0;
        }
        static long sys(long n, long a = 0, long b = 0, long c = 0) { return sys6(n, a, b, c, 0, 0, 0); }
        enum { SYS_openat = 56, SYS_close = 57, SYS_lseek = 62, SYS_read = 63, SYS_write = 64, SYS_exit_group = 94,
               SYS_sigaltstack = 132, SYS_rt_sigaction = 134, SYS_mmap = 222 };

        extern "C" void* memcpy(void* d, const void* s, unsigned long n) { u8_t* o = (u8_t*)d; const u8_t* i = (const u8_t*)s; while (n--) *o++ = *i++; return d; }
        extern "C" void* memmove(void* d, const void* s, unsigned long n)
        {
            u8_t* o = (u8_t*)d; const u8_t* i = (const u8_t*)s;
            if (o < i) while (n--) *o++ = *i++; else { o += n; i += n; while (n--) *--o = *--i; }
            return d;
        }
        extern "C" void* memset(void* d, int c, unsigned long n) { u8_t* o = (u8_t*)d; while (n--) *o++ = (u8_t)c; return d; }

        static char g_out[1 << 20];
        static unsigned long g_outn;
        static void flush() { if (g_outn) sys(SYS_write, 1, (long)g_out, (long)g_outn); g_outn = 0; }
        static void put_c(char c) { if (g_outn == sizeof g_out) flush(); g_out[g_outn++] = c; }
        static void put_s(const char* s) { while (*s) put_c(*s++); }
        static void put_d(long long v) { char b[24]; int n = 0; bool neg = v < 0; unsigned long long u = neg ? 0 - (unsigned long long)v : (unsigned long long)v;
            do b[n++] = (char)('0' + u % 10); while (u /= 10); if (neg) put_c('-'); while (n) put_c(b[--n]); }
        static void put_x(unsigned long long v) { char b[16]; int n = 0; do b[n++] = "0123456789abcdef"[v & 15]; while (v >>= 4); while (n) put_c(b[--n]); }

        #include "diff_cases.inc"

        // 128-bit division (shift-subtract): only reached by div64/idiv64 when the high half is significant.
        extern "C" u128 __udivmodti4(u128 a, u128 b, u128* rem)
        {
            u128 q = 0, r = 0;
            for (int i = 127; i >= 0; i--)
            {
                r = (r << 1) | ((a >> i) & 1);
                if (r >= b) { r -= b; q |= (u128)1 << i; }
            }
            if (rem) *rem = r;
            return q;
        }
        extern "C" u128 __udivti3(u128 a, u128 b) { return __udivmodti4(a, b, nullptr); }
        extern "C" u128 __umodti3(u128 a, u128 b) { u128 r; __udivmodti4(a, b, &r); return r; }
        extern "C" i128 __divti3(i128 a, i128 b)
        {
            bool neg = (a < 0) != (b < 0);
            u128 q = __udivmodti4(a < 0 ? -(u128)a : (u128)a, b < 0 ? -(u128)b : (u128)b, nullptr);
            return neg ? -(i128)q : (i128)q;
        }
        extern "C" i128 __modti3(i128 a, i128 b)
        {
            u128 r;
            __udivmodti4(a < 0 ? -(u128)a : (u128)a, b < 0 ? -(u128)b : (u128)b, &r);
            return a < 0 ? -(i128)r : (i128)r;
        }

        extern "C" void bonk_call(BonkCpu*, u64) { __builtin_trap(); }
        extern "C" void bonk_jump(BonkCpu*) { __builtin_trap(); }
        extern "C" u64 bonk_eh_landing() { __builtin_trap(); }
        extern "C" void bonk_bad_jump(BonkCpu*, u64, u64) { __builtin_trap(); }

        // setjmp/longjmp saving the AAPCS64 callee-saved state.
        asm(R"(
            .text
            .globl bonk_setjmp
            bonk_setjmp:
              stp x19, x20, [x0, #0]
              stp x21, x22, [x0, #16]
              stp x23, x24, [x0, #32]
              stp x25, x26, [x0, #48]
              stp x27, x28, [x0, #64]
              stp x29, x30, [x0, #80]
              mov x2, sp
              str x2, [x0, #96]
              stp d8, d9, [x0, #104]
              stp d10, d11, [x0, #120]
              stp d12, d13, [x0, #136]
              stp d14, d15, [x0, #152]
              mov w0, #0
              ret
            .globl bonk_longjmp
            bonk_longjmp:
              ldp x19, x20, [x0, #0]
              ldp x21, x22, [x0, #16]
              ldp x23, x24, [x0, #32]
              ldp x25, x26, [x0, #48]
              ldp x27, x28, [x0, #64]
              ldp x29, x30, [x0, #80]
              ldr x2, [x0, #96]
              mov sp, x2
              ldp d8, d9, [x0, #104]
              ldp d10, d11, [x0, #120]
              ldp d12, d13, [x0, #136]
              ldp d14, d15, [x0, #152]
              mov w0, w1
              ret
            .globl _start
            _start:
              mov x0, sp
              bl bonk_start
        )");
        extern "C" int bonk_setjmp(u64* buf) __attribute__((returns_twice));
        extern "C" [[noreturn]] void bonk_longjmp(u64* buf, int v);

        struct KSigaction { void (*handler)(int, void*, void*); unsigned long flags; void (*restorer)(); u64 mask; };
        struct KStack { void* sp; int flags; unsigned long size; };
        static u64 g_jb[22];
        static volatile int g_sig;
        static void on_signal(int s, void*, void*) { g_sig = s; bonk_longjmp(g_jb, 1); }
        static int guarded(BonkFn fn, BonkCpu* c)
        {
            g_sig = 0;
            if (bonk_setjmp(g_jb) == 0) { fn(c); return 0; }
            return g_sig ? g_sig : -1;
        }

        static u8* read_file(const char* path, u64* size)
        {
            long fd = sys(SYS_openat, -100, (long)path, 0);
            if (fd < 0) return nullptr;
            long n = sys(SYS_lseek, fd, 0, 2);
            sys(SYS_lseek, fd, 0, 0);
            u8* buf = (u8*)sys6(SYS_mmap, 0, n + 1, 3, 0x22, -1, 0);
            long got = 0;
            while (got < n) { long r = sys(SYS_read, fd, (long)(buf + got), n - got); if (r <= 0) break; got += r; }
            sys(SYS_close, fd);
            *size = (u64)got;
            return buf;
        }

        static int run(int argc, char** argv)
        {
            if (argc < 4) { put_s("usage: runner xlat cases.bin expected.bin\n"); return 2; }
            u64 total = kCodeSize + kAreaLen;
            long m = sys6(SYS_mmap, (long)kBase, (long)total, 3, 0x22 | 0x100000, -1, 0);
            if (m != (long)kBase) { put_s("mmap failed\n"); return 2; }
            static u8 altstack[1 << 16];
            KStack ss = {altstack, 0, sizeof altstack};
            sys(SYS_sigaltstack, (long)&ss, 0);
            KSigaction sa = {on_signal, 4 | 0x08000000 | 0x40000000, nullptr, 0};
            static const int kSigs[] = {11, 7, 8, 4, 5, 6};
            for (int s : kSigs) sys6(SYS_rt_sigaction, s, (long)&sa, 0, 8, 0, 0);

            u64 inSize = 0, exSize = 0;
            u8* in = read_file(argv[2], &inSize);
            u8* ex = read_file(argv[3], &exSize);
            if (!in || !ex) { put_s("cannot read inputs\n"); return 2; }
            u8* area = (u8*)(kBase + kCodeSize);
            int n = (int)(sizeof kCases / sizeof kCases[0]);
            if (inSize < n * sizeof(Input) || exSize < n * sizeof(Expected)) { put_s("short input\n"); return 2; }
            int bad = 0;
            for (int i = 0; i < n; i++)
            {
                Input inp; Expected e;
                memcpy(&inp, in + i * sizeof(Input), sizeof inp);
                memcpy(&e, ex + i * sizeof(Expected), sizeof e);
                if (e.status != 0) { line(i, "native-signal "); put_d((long long)e.status); put_s("\n"); bad++; continue; }
                if (!kCases[i].xlat) { line(i, "untranslated\n"); bad++; continue; }
                fill(area, kAreaLen, inp.seed);
                BonkCpu t;
                memcpy(&t, &inp.cpu, sizeof t);
                int st = guarded(kCases[i].xlat, &t);
                if (st != 0) { line(i, "translated-signal "); put_d(st); put_s("\n"); bad++; continue; }
                if (compare_case(i, inp, e, t, nullptr, area)) bad++;
            }
            put_s("done "); put_d(n); put_s(" "); put_d(bad); put_s("\n");
            return 0;
        }

        extern "C" [[noreturn]] void bonk_start(u64* sp)
        {
            int r = run((int)sp[0], (char**)(sp + 1));
            flush();
            sys(SYS_exit_group, r);
            __builtin_unreachable();
        }
        """;

    // ---------------------------------------------------------------------------------------------------------
    // Running
    // ---------------------------------------------------------------------------------------------------------
    private static readonly uint[] SpecialF32 =
    [
        0x00000000, 0x80000000, 0x3f800000, 0xbf800000, 0x3f000000, 0x3fc00000, 0xc0200000, 0x40400000, 0x501502f9,
        0xd01502f9, 0x4f000000, 0xcf000000, 0x4effffff, 0x5f000000, 0xdf000001, 0x7f800000, 0xff800000, 0x7fc00000,
        0xffc00000, 0x7f800001, 0x000116c2, 0x7f7fffff, 0x00800000, 0x42f6e979, 0x3effffff, 0xbf000001,
    ];
    private static readonly ulong[] SpecialF64 =
    [
        0, 0x8000000000000000, 0x3ff0000000000000, 0xbff0000000000000, 0x3fe0000000000000, 0x41e0000000000000,
        0xc1e0000000000000, 0x41dfffffffc00000, 0xc1e0000000200000, 0x43e0000000000000, 0xc3e0000000000001,
        0x7ff0000000000000, 0xfff0000000000000, 0x7ff8000000000000, 0xfff8000000000000, 0x7ff0000000000001,
        0x0000000000000001, 0x7fefffffffffffff, 0x405edd2f1a9fbe77, 0x4330000000000000,
    ];

    private void RandomState(Random rng, TestCpu* cpu)
    {
        for (int i = 0; i < 16; i++)
        {
            cpu->Gpr[i] = rng.Next(6) switch
            {
                0 => (ulong)rng.Next(0, 16),
                1 => ulong.MaxValue - (ulong)rng.Next(0, 4),
                2 => 0x8000000000000000UL >> rng.Next(0, 64),
                3 => (ulong)(uint)rng.Next() | (rng.Next(2) == 0 ? 0x80000000UL : 0),
                _ => (ulong)rng.NextInt64() ^ ((ulong)rng.NextInt64() << 1),
            };
        }
        cpu->Gpr[15] = ScratchArea;
        cpu->Gpr[4] = StackArea + StackSize / 2;
        cpu->Rflags = 0x202 | ((ulong)rng.Next(0, 4096) & FlagMaskAll);
        cpu->Target = 0;
        for (int x = 0; x < 16; x++)
        {
            int mode = rng.Next(4);
            for (int lane = 0; lane < 2; lane++)
            {
                cpu->Xmm[x * 2 + lane] = mode switch
                {
                    0 => SpecialF32[rng.Next(SpecialF32.Length)] | ((ulong)SpecialF32[rng.Next(SpecialF32.Length)] << 32),
                    1 => SpecialF64[rng.Next(SpecialF64.Length)],
                    2 => ((ulong)rng.Next(-100, 100) & 0xffffffffUL) | ((ulong)(uint)rng.Next(-100, 100) << 32),
                    _ => (ulong)rng.NextInt64() ^ ((ulong)rng.NextInt64() << 3),
                };
            }
        }
    }

    private static ulong FlagMask(Fl defined)
    {
        ulong mask = 0;
        if ((defined & Fl.CF) != 0) mask |= 1 << 0;
        if ((defined & Fl.PF) != 0) mask |= 1 << 2;
        if ((defined & Fl.ZF) != 0) mask |= 1 << 6;
        if ((defined & Fl.SF) != 0) mask |= 1 << 7;
        if ((defined & Fl.OF) != 0) mask |= 1 << 11;
        return mask;
    }

    /// <summary>Runs every case natively and translated; returns one description per differing case.</summary>
    public List<string> Run(int seed)
    {
        if (_runner is null || _workDir is null) throw new InvalidOperationException("Build first");
        var casesPath = Path.Combine(_workDir, "cases.bin");
        var codePath = Path.Combine(_workDir, "code.bin");
        var expectedPath = Path.Combine(_workDir, "expected.bin");
        File.WriteAllBytes(codePath, _code);
        var inits = new TestCpu[_cases.Count];
        using (var f = File.Create(casesPath))
        {
            var buf = new byte[sizeof(TestCpu) + 16];
            for (int i = 0; i < _cases.Count; i++)
            {
                var rng = new Random(seed * 7919 + i);
                fixed (TestCpu* pc = &inits[i]) RandomState(rng, pc);
                fixed (byte* b = buf)
                {
                    *(TestCpu*)b = inits[i];
                    *(ulong*)(b + sizeof(TestCpu)) = FlagMask(_cases[i].Snippet.DefinedFlagsAtEnd);
                    *(ulong*)(b + sizeof(TestCpu) + 8) = (ulong)rng.NextInt64();
                }
                f.Write(buf);
            }
        }

        _inits = inits;
        return Collect(Exec(_runner, ["both", casesPath, expectedPath, codePath]));
    }

    /// <summary>
    /// Runs the translated cases as arm64 code under qemu-aarch64 and compares them with the native results recorded
    /// by <see cref="Run"/> (memory is compared by hash).
    /// </summary>
    public List<string> RunArm64(string qemu = "qemu-aarch64")
    {
        if (_armRunner is null || _workDir is null || _inits is null) throw new InvalidOperationException("Run and BuildArm64 first");
        return Collect(Exec(qemu, [_armRunner, "xlat", Path.Combine(_workDir, "cases.bin"), Path.Combine(_workDir, "expected.bin")]));
    }

    private TestCpu[]? _inits;

    private static string[] Exec(string exe, string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        var lines = stdout.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (p.ExitCode != 0 || !lines.Any(l => l.StartsWith("done ")))
            throw new InvalidOperationException($"runner failed ({p.ExitCode}): {stderr}\n{string.Join('\n', lines.TakeLast(5))}");
        return lines;
    }

    private List<string> Collect(string[] lines)
    {
        var byCase = new SortedDictionary<int, List<string>>();
        foreach (var l in lines.Where(l => l.StartsWith("case ")))
        {
            var parts = l.Split(' ', 3);
            int ci = int.Parse(parts[1]);
            if (!byCase.TryGetValue(ci, out var list)) byCase[ci] = list = new List<string>();
            list.Add(parts[2]);
        }
        var failures = new List<string>();
        foreach (var (ci, details) in byCase)
        {
            var c = _cases[ci];
            var sb = new StringBuilder($"case {ci}:\n");
            if (c.TranslateError is not null) sb.Append($"  translate error: {c.TranslateError}\n");
            foreach (var d in details) sb.Append("  ").Append(Explain(d)).Append('\n');
            fixed (TestCpu* ip = &_inits![ci]) sb.Append("  initial: ").Append(Dump(ip)).Append('\n');
            sb.Append(Disasm(c));
            failures.Add(sb.ToString());
        }
        return failures;
    }

    private static readonly string[] GprNames = ["rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15"];

    private static string Explain(string d)
    {
        var p = d.Split(' ');
        return p[0] switch
        {
            "gpr" => $"{GprNames[int.Parse(p[1])]}: native {p[2]} translated {p[3]}",
            "xmm" => $"xmm{p[1]}: native {p[2]} translated {p[3]}",
            "flags" => $"flags (mask {p[1]}): native {p[2]} translated {p[3]}",
            "mem" => $"mem {AreaName(Convert.ToInt32(p[1], 16))}: native {p[2]} translated {p[3]}",
            _ => d,
        };
    }

    private static string AreaName(int off) => off < DataSize ? $"data+0x{off:x}" :
        off < DataSize + StackSize ? $"stack+0x{off - DataSize:x}" : $"scratch+0x{off - DataSize - StackSize:x}";

    private static string Dump(TestCpu* c)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 16; i++) sb.Append($"{GprNames[i]}=0x{c->Gpr[i]:x} ");
        sb.Append($"flags=0x{c->Rflags:x}");
        for (int i = 0; i < 16; i++) sb.Append($" x{i}=0x{c->Xmm[2 * i + 1]:x16}{c->Xmm[2 * i]:x16}");
        return sb.ToString();
    }

    private static string Disasm(Case c)
    {
        var sb = new StringBuilder();
        var f = new IntelFormatter();
        var o = new StringOutput();
        foreach (var ins in c.Decoded)
        {
            f.Format(ins, o);
            var text = o.ToStringAndReset();
            if (ins.Op0Kind == OpKind.NearBranch64) text = $"{ins.Mnemonic.ToString().ToLowerInvariant()} -> {ins.NearBranchTarget - c.Start:x}";
            sb.Append($"    {ins.IP - c.Start,4:x}: {text}\n");
        }
        return sb.ToString();
    }
}
